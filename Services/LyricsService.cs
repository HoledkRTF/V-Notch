using System.Collections.Concurrent;
using System.Text.Json;
using VNotch.Interop;

namespace VNotch.Services;

/// <summary>
/// Thin async facade over Rust ABI 2.2 <c>LyricsSessionSafeHandle</c> and <c>M10SessionChannel</c>.
/// </summary>
internal sealed class LyricsService : IDisposable
{
    private const uint DefaultCacheCapacity = 64;

    private readonly object _handleLock = new();
    private readonly IDisposable _subscription;
    private readonly ConcurrentDictionary<ulong, PendingFetch> _pendingJobs = new();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<AudioAlignOutcome?>> _pendingAlignJobs = new();
    private LyricsSessionSafeHandle _handle;
    private bool _disposed;

    public LyricsService(int cacheCapacity = (int)DefaultCacheCapacity)
    {
        uint cap = cacheCapacity > 0 ? (uint)cacheCapacity : DefaultCacheCapacity;
        _handle = LyricsSessionSafeHandle.Create(M10SessionChannel.Shared.SessionHandle, cap);
        _subscription = M10SessionChannel.Shared.Subscribe(OnSessionEvent);
    }

    public async Task<LyricsResult?> FetchSyncedLyricsAsync(
        string trackName,
        string artistName,
        int durationSeconds,
        string? providerOrder = null,
        string? spotifyTrackId = null,
        Action<LyricsResult>? onLyricsAvailable = null,
        CancellationToken cancellationToken = default,
        string? album = null,
        string? youtubeVideoId = null,
        bool findWordTiming = true,
        IReadOnlyList<string>? excludeProviders = null)
    {
        if (string.IsNullOrWhiteSpace(trackName) ||
            cancellationToken.IsCancellationRequested ||
            !NetworkPrivacy.Current.IsAllowed(NetworkFeature.Lyrics))
        {
            return null;
        }

        var tcs = new TaskCompletionSource<LyricsResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong jobId = M10SessionChannel.Shared.SubmitJob(
            () =>
            {
                lock (_handleLock)
                {
                    if (_disposed)
                    {
                        return 0;
                    }

                    return _handle.FetchLyricsAsync(
                        trackName,
                        artistName ?? string.Empty,
                        album: album ?? string.Empty,
                        durationSeconds,
                        providerOrder,
                        spotifyTrackId,
                        findWordTiming: findWordTiming,
                        youtubeVideoId: youtubeVideoId,
                        excludeProviders: excludeProviders is { Count: > 0 }
                            ? string.Join(",", excludeProviders)
                            : null);
                }
            },
            id => _pendingJobs[id] = new PendingFetch(tcs, onLyricsAvailable));

        if (jobId == 0)
        {
            return null;
        }

        M10SessionChannel.Shared.DrainEvents();
        using CancellationTokenRegistration reg = cancellationToken.Register(() =>
        {
            if (_pendingJobs.TryRemove(jobId, out PendingFetch pending))
            {
                pending.Tcs.TrySetCanceled(cancellationToken);
            }
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingJobs.TryRemove(jobId, out _);
        }
    }

    public async Task<AudioAlignOutcome?> StartAudioAlignAsync(
        string videoId,
        string trackKey,
        string title,
        string artist,
        int durationSeconds,
        double playbackPositionSec,
        string sourceAppId,
        double playbackRate = 1.0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) ||
            string.IsNullOrWhiteSpace(title) ||
            cancellationToken.IsCancellationRequested ||
            !NetworkPrivacy.Current.IsAllowed(NetworkFeature.Lyrics))
        {
            return null;
        }

        var tcs = new TaskCompletionSource<AudioAlignOutcome?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong jobId = M10SessionChannel.Shared.SubmitJob(
            () =>
            {
                lock (_handleLock)
                {
                    if (_disposed)
                    {
                        return 0;
                    }

                    return _handle.StartAudioAlignAsync(
                        videoId,
                        trackKey,
                        title,
                        artist,
                        durationSeconds,
                        playbackPositionSec,
                        sourceAppId,
                        playbackRate);
                }
            },
            id => _pendingAlignJobs[id] = tcs);

        if (jobId == 0)
        {
            return null;
        }

        M10SessionChannel.Shared.DrainEvents();
        using CancellationTokenRegistration reg = cancellationToken.Register(() =>
        {
            if (_pendingAlignJobs.TryRemove(jobId, out TaskCompletionSource<AudioAlignOutcome?>? pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingAlignJobs.TryRemove(jobId, out _);
        }
    }

    public void Reset()
    {
        LyricsSessionSafeHandle? oldHandle;
        lock (_handleLock)
        {
            if (_disposed)
            {
                return;
            }

            CancelAllPending();
            CancelAllAlignJobs();
            oldHandle = _handle;
            _handle = LyricsSessionSafeHandle.Create(M10SessionChannel.Shared.SessionHandle, DefaultCacheCapacity);
        }

        oldHandle.Dispose();
    }

    public void Dispose()
    {
        LyricsSessionSafeHandle? oldHandle;
        lock (_handleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelAllPending();
            CancelAllAlignJobs();
            oldHandle = _handle;
        }

        _subscription.Dispose();
        oldHandle.Dispose();
    }

    private void CancelAllPending()
    {
        foreach (KeyValuePair<ulong, PendingFetch> entry in _pendingJobs)
        {
            if (_pendingJobs.TryRemove(entry.Key, out PendingFetch pending))
            {
                pending.Tcs.TrySetResult(null);
            }
        }
    }

    private void CancelAllAlignJobs()
    {
        foreach (KeyValuePair<ulong, TaskCompletionSource<AudioAlignOutcome?>> entry in _pendingAlignJobs)
        {
            if (_pendingAlignJobs.TryRemove(entry.Key, out TaskCompletionSource<AudioAlignOutcome?>? pending))
            {
                pending.TrySetResult(null);
            }
        }
    }

    private static double ReadDouble(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double value)
            ? value
            : fallback;

    private static ulong ReadUInt64(JsonElement root, string name, ulong fallback) =>
        root.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt64(out ulong value)
            ? value
            : fallback;

    private void OnSessionEvent(string kind, JsonElement root)
    {
        if (string.Equals(kind, "audioAlignCompleted", StringComparison.Ordinal))
        {
            if (!root.TryGetProperty("job_id", out JsonElement alignJobProp) || !alignJobProp.TryGetUInt64(out ulong alignJobId))
            {
                return;
            }

            if (!_pendingAlignJobs.TryRemove(alignJobId, out TaskCompletionSource<AudioAlignOutcome?>? alignTcs))
            {
                return;
            }

            bool ok = root.TryGetProperty("ok", out JsonElement okProp) && okProp.ValueKind == JsonValueKind.True;
            string reason = root.TryGetProperty("reason", out JsonElement reasonProp) && reasonProp.ValueKind == JsonValueKind.String
                ? reasonProp.GetString() ?? string.Empty
                : string.Empty;
            string studioVideoId = root.TryGetProperty("studio_video_id", out JsonElement refProp) && refProp.ValueKind == JsonValueKind.String
                ? refProp.GetString() ?? string.Empty
                : string.Empty;
            alignTcs.TrySetResult(new AudioAlignOutcome(
                ok,
                ReadDouble(root, "speed", 1.0),
                ReadDouble(root, "intercept", 0.0),
                ReadDouble(root, "confidence", 0.0),
                ReadDouble(root, "shift_sec", 0.0),
                ReadDouble(root, "playback_position_sec", 0.0),
                reason,
                studioVideoId,
                ReadUInt64(root, "capture_delay_ms", 0),
                ReadUInt64(root, "first_audible_delay_ms", 0),
                ReadDouble(root, "reference_duration_secs", 0.0),
                ReadDouble(root, "captured_duration_sec", 0.0),
                ReadUInt64(root, "captured_end_unix_ms", 0)));
            return;
        }

        bool isPreview = string.Equals(kind, "lyricsPreview", StringComparison.Ordinal);
        bool isCompleted = string.Equals(kind, "lyricsCompleted", StringComparison.Ordinal);
        if (!isPreview && !isCompleted)
        {
            return;
        }

        if (!root.TryGetProperty("job_id", out JsonElement jobProp) || !jobProp.TryGetUInt64(out ulong jobId))
        {
            return;
        }

        PendingFetch pending;
        if (isPreview)
        {
            if (!_pendingJobs.TryGetValue(jobId, out pending))
            {
                return;
            }
        }
        else if (!_pendingJobs.TryRemove(jobId, out pending))
        {
            return;
        }

        LyricsResult? result = null;
        if (root.TryGetProperty("lyrics", out JsonElement lyricsProp) && lyricsProp.ValueKind == JsonValueKind.Object)
        {
            List<LyricLine> lines = M10Native.ConvertParsedLyricsJson(lyricsProp);
            if (lines.Count > 0)
            {
                string provider = root.TryGetProperty("provider", out JsonElement provProp) && provProp.ValueKind == JsonValueKind.String
                    ? provProp.GetString() ?? string.Empty
                    : string.Empty;
                result = new LyricsResult(lines, provider);
                pending.OnAvailable?.Invoke(result);
            }
        }

        if (isCompleted)
        {
            pending.Tcs.TrySetResult(result);
        }
    }

    private readonly record struct PendingFetch(
        TaskCompletionSource<LyricsResult?> Tcs,
        Action<LyricsResult>? OnAvailable);
}

internal sealed record AudioAlignOutcome(
    bool Ok,
    double Speed,
    double Intercept,
    double Confidence,
    double ShiftSec,
    double PlaybackPositionSec,
    string Reason,
    string StudioVideoId = "",
    ulong CaptureDelayMs = 0,
    ulong FirstAudibleDelayMs = 0,
    double ReferenceDurationSec = 0,
    double CapturedDurationSec = 0,
    ulong CapturedEndUnixMs = 0);
