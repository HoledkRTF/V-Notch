using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using VNotch.Controllers;
using VNotch.Interop;
using VNotch.Models;
using VNotch.Presenters;
using VNotch.Services;
using static VNotch.Services.AnimationPrimitives;

namespace VNotch;

public partial class MainWindow
{
    private readonly LyricsService _lyricsService = new();
    private readonly KaraokeLyricsPresenter _lyricWords = new();
    private (string Track, string Artist, int Duration, string Priority)? _lyricsPrefetchKey;
    private readonly YouTubeSubtitleService _youtubeSubtitleService = new();

    private SpotifyCanvasPresenter? _spotifyCanvasPresenter;
    private SpotifyCanvasController? _spotifyCanvasController;
    private SpotifyCanvasController SpotifyCanvasController
    {
        get
        {
            if (_spotifyCanvasController == null)
            {
                var (video, videoAlt) = CreateSpotifyCanvasPlayers();
                var refs = new SpotifyCanvasViewRefs
                {
                    Background = LyricsCanvasBackground,
                    Viewport = LyricsCanvasViewport,
                    Video = video,
                    VideoAlt = videoAlt,
                    BrightnessOverlay = LyricsCanvasBrightnessOverlay,
                    BlurFallbackBackground = LyricsBlurBackground,
                    BlurFallbackImage = LyricsBlurImage
                };
                _spotifyCanvasPresenter = new SpotifyCanvasPresenter(refs, Dispatcher);
                _spotifyCanvasController = new SpotifyCanvasController(
                    new SpotifyCanvasService(),
                    _spotifyCanvasPresenter,
                    action =>
                    {
                        if (Dispatcher.CheckAccess()) action();
                        else Dispatcher.BeginInvoke(action);
                    });
                _spotifyCanvasController.UpdateSettings(_settings);
                _spotifyCanvasController.UpdatePresentationContext(
                    canFadeIn: _isLyricsActive && _isExpanded && !_isAnimating,
                    blurFallbackEnabled: _settings.EnableBlurEffects && !IsLiquidGlassEnabled,
                    isLyricsActive: _isLyricsActive);
            }
            return _spotifyCanvasController;
        }
    }

    private bool _isSpotifyCanvasMediaOpen => _spotifyCanvasPresenter?.IsMediaOpen ?? false;

    private List<LyricLine>? _currentLyrics;
    private List<LyricLine>? _cachedLyricsTimelineRef;
    private long[] _cachedLyricTimestampsTicks = [];
    private int _currentLyricIndex = -1;
    private string _lyricsTrackKey = "";
    private string _lyricsProvider = "";
    private DateTime _lastSubtitleFetchFailureTime = DateTime.MinValue;
    private int _subtitleFetchFailureCount;
    private Storyboard? _lyricsSearchShimmerStoryboard;
    private bool _isLyricsSearchVisible;
    private int _lyricsSearchTransitionVersion;
    private Brush? _lyricsLayerFadeMask;
    private int _lyricsLineTransitionVersion;
    private TextBlock? _activeLyricText;
    private int _lyricsPlaceholderTransitionVersion;
    private bool _isLyricsPlaceholderActive;
    private int _lyricsFetchGeneration;
    private readonly SubtitleSearchController _subtitleSearchController = new();
    private bool _isLyricsActive;
    private string _lastKnownYouTubeVideoId = "";
    private string _resolvedSubtitleTrackIdentity = "";

    private bool IsSpotifyCanvasSurfaceVisible =>
        _isExpanded &&
        _isLyricsActive &&
        !_isSecondaryView &&
        !_isTimerView &&
        !_isAudioView &&
        ExpandedContent?.Visibility == Visibility.Visible;

    private enum SyncedTextSource { None, SpotifyLyrics, YouTubeSubtitles }
    private SyncedTextSource _syncedTextSource = SyncedTextSource.None;
    private string? _subtitleRequestKey;
    private static readonly System.Net.Http.HttpClient _sponsorBlockHttp = new() { Timeout = TimeSpan.FromSeconds(2.5) };
    private readonly VNotch.UI.LyricTimeMap _lyricTimeMap = new();
    private string _audioAlignStartedKey = "";
    private string _audioAlignAttemptKey = "";
    private int _audioAlignAttemptCount;
    private const int MaxLyricRepairAttempts = 2;
    private string _lyricRepairTrackKey = "";
    private int _lyricRepairAttemptCount;
    private bool _lyricRepairTriedDurationGuess;
    private bool _lyricRepairTriedNextProvider;
    private string _lyricRepairInFlightKey = "";
    private bool _applyingLyricRepair;
    private bool _audioAlignFailedPendingRepair;
    private double _audioAlignReferenceDurationSec;
    private string _captionMismatchProvider = "";
    private bool _lyricRepairForCaptionMismatch;
    private CancellationTokenSource? _audioAlignRetryCts;
    private long _rawPlaybackEpoch;
    private double _rawPlaybackLastRate = 1.0;
    private string? _lastLoggedMapConflict;
    private SubtitleFetchResult? _cachedAlignSubtitles;
    private string? _cachedVersionedTitle;
    private string? _cachedVersionedArtist;
    private bool _cachedVersionedEdit;
    private System.Collections.Generic.IReadOnlyList<LyricLine>? _cachedSpanLyrics;
    private double _cachedLyricSpanEndSec;
    private string _cachedAlignSubtitlesVideoId = "";
    private string _lyricsDurationRetryKey = "";
    private int _lyricsDurationRetryCount;
    private string _introDetectTrackKey = "";
    private bool _introDetectArmed;
    private int _introSilentFrames;
    private int _introLoudFrames;
    private double? _introFirstLoudSec;
    private DateTime _introLastSampleUtc = DateTime.MinValue;
    private IAudioMeterInformation? _introAudioMeter;

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumeratorLite
    {
        [System.Runtime.InteropServices.PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDeviceLite endpoint);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceLite
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.IUnknown)] out object interfacePtr);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float peak);
    }
    private string? _sponsorBlockVideoId;
    private string _introHintProbeVideoId = "";
    private bool CanFetchSyncedText => !_cleanedUp &&
        !_isTimerView && !_isAudioView && !_isSecondaryView && !_isCameraView && !_isAiUsageView;
    private bool _hasCompactLyricLine;
    private bool _lyricsHaveSecondary;
    private bool _lyricsSyncUnreliable;

    // Passive note shown only when automatic audio alignment failed for the
    // current track. It has no buttons or other user actions.
    private void SetLyricsSyncUnreliable(bool unreliable)
    {
        if (Dispatcher.CheckAccess()) ApplyLyricsSyncUnreliable(unreliable);
        else Dispatcher.BeginInvoke(new Action(() => ApplyLyricsSyncUnreliable(unreliable)));
    }

    private void ApplyLyricsSyncUnreliable(bool unreliable)
    {
        _lyricsSyncUnreliable = unreliable;
        if (LyricsSyncNote == null) return;
        if (!unreliable || _currentLyrics == null || _currentLyrics.Count == 0)
        {
            LyricsSyncNote.Visibility = Visibility.Collapsed;
            return;
        }
        LyricsSyncNote.Text = Loc.Get("lyrics.sync.unreliable");
        LyricsSyncNote.Visibility = Visibility.Visible;
    }

    private static string ComposeSecondaryText(LyricLine? line)
    {
        if (line is not { } value) return "";
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(value.Translation)) parts.Add(value.Translation.Trim());
        if (!string.IsNullOrWhiteSpace(value.Romanization)) parts.Add(value.Romanization.Trim());
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(value.Background)) parts.Add(value.Background.Trim());
        return string.Join("\n", parts);
    }

    private void UpdateLyricSecondaryText(LyricLine? line)
    {
        if (LyricSecondaryHost == null || LyricSecondaryText == null) return;
        LyricSecondaryText.BeginAnimation(OpacityProperty, null);
        if (!_lyricsHaveSecondary)
        {
            LyricSecondaryHost.Visibility = Visibility.Collapsed;
            LyricSecondaryText.Text = "";
            LyricSecondaryText.Opacity = 0;
            return;
        }

        // The row keeps a fixed height for the whole song, so showing or hiding
        // this text never moves the main lyric.
        LyricSecondaryHost.Visibility = Visibility.Visible;
        string text = ComposeSecondaryText(line);
        if (text.Length == 0)
        {
            LyricSecondaryText.Text = "";
            LyricSecondaryText.Opacity = 0;
            return;
        }

        bool changed = !string.Equals(LyricSecondaryText.Text, text, StringComparison.Ordinal);
        LyricSecondaryText.Text = text;
        if (!changed || VNotch.Services.AnimationConfig.ReduceMotion)
        {
            LyricSecondaryText.Opacity = 1;
            return;
        }

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = _easeExpOut5,
            FillBehavior = FillBehavior.HoldEnd
        };
        Timeline.SetDesiredFrameRate(fade, VNotch.Services.AnimationConfig.TargetFps);
        LyricSecondaryText.BeginAnimation(OpacityProperty, fade);
    }

    // Called when the extra-text setting changes. Recomputes whether the
    // secondary row is shown and refreshes the current line.
    private void RefreshLyricsSecondaryVisibility()
    {
        if (Dispatcher.CheckAccess()) ApplyLyricsSecondarySetting();
        else Dispatcher.BeginInvoke(new Action(ApplyLyricsSecondarySetting));
    }

    private void ApplyLyricsSecondarySetting()
    {
        _lyricsHaveSecondary = _settings.EnableLyricExtraText && _currentLyrics != null &&
            _currentLyrics.Any(l =>
                !string.IsNullOrWhiteSpace(l.Translation) ||
                !string.IsNullOrWhiteSpace(l.Romanization) ||
                !string.IsNullOrWhiteSpace(l.Background));
        int index = _currentLyricIndex;
        LyricLine? line = _currentLyrics != null && index >= 0 && index < _currentLyrics.Count
            ? _currentLyrics[index]
            : null;
        UpdateLyricSecondaryText(line);
    }

    private void SetCompactLyricLine(string? text)
    {
        bool hasLine = !string.IsNullOrWhiteSpace(text);
        if (CompactLyricText != null)
        {
            CompactLyricText.Text = hasLine ? text!.Trim() : "";
            CompactLyricText.Visibility = hasLine ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_hasCompactLyricLine != hasLine)
        {
            _hasCompactLyricLine = hasLine;
            if (!_isExpanded && _isMusicCompactMode && NotchBorder != null)
            {
                if (_fullscreenController?.IsFullscreenAppActive == true)
                {
                    // Compact lyrics lift the fullscreen shrink state: restore the
                    // normal height and the wider lyric pill, but keep it click-through
                    // so the mouse and clicks still reach the game.
                    ApplyFullscreenPresentation();
                    ApplyDynamicIslandContentAlignment(_settings.EnableDynamicIslandMode);
                }
                else
                {
                    _collapsedWidth = GetCollapsedWidth();
                    _collapsedHeight = GetCollapsedHeight();
                    ApplyDynamicIslandContentAlignment(_settings.EnableDynamicIslandMode);
                    var duration = TimeSpan.FromMilliseconds(320);
                    var ease = _easeExpOut6;
                    var widthAnim = new DoubleAnimation(_collapsedWidth, duration) { EasingFunction = ease };
                    var heightAnim = new DoubleAnimation(_collapsedHeight, duration) { EasingFunction = ease };
                    System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(widthAnim, VNotch.Services.AnimationConfig.TargetFps);
                    System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(heightAnim, VNotch.Services.AnimationConfig.TargetFps);
                    NotchBorder.BeginAnimation(WidthProperty, widthAnim);
                    NotchBorder.BeginAnimation(HeightProperty, heightAnim);
                    AnimateCornerRadius(GetCollapsedCornerRadius(), duration);
                }
            }
        }
    }

    private static readonly string[] VersionKeywords =
    [
        "remix", "live", "acoustic", "slowed", "reverb", "sped up", "nightcore",
        "instrumental", "radio edit", "clean", "explicit", "extended", "remaster", "version",
        "alternate", "intro", "spanish", "español", "japanese", "korean", "french", "portuguese"
    ];

    private static readonly string[] UploadKeywords =
    [
        "official", "video", "music video", "audio", "mv", "visualizer",
        "sub", "english", "lyric", "hd", "4k", "feat", "ft"
    ];

    private static string CleanBracketTags(string s, bool keepVersions)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c is '(' or '[')
            {
                char close = c == '(' ? ')' : ']';
                int end = s.IndexOf(close, i + 1);
                if (end > i)
                {
                    string inner = s.Substring(i + 1, end - i - 1).ToLowerInvariant();
                    bool isVersion = Array.Exists(VersionKeywords, k => inner.Contains(k, StringComparison.Ordinal));
                    bool isUpload = Array.Exists(UploadKeywords, k => inner.Contains(k, StringComparison.Ordinal));
                    if ((isUpload || isVersion) && !(keepVersions && isVersion))
                    {
                        i = end + 1;
                        continue;
                    }
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static string TrimFluff(string s) =>
        s.Trim(' ', '\t', '\r', '\n', '-', '|');

    private static (string BaseTrack, string VersionedTrack, string Artist) ExtractGlobalTrackAndArtist(
        string? rawTitle, string? rawArtist)
    {
        string title = (rawTitle ?? string.Empty).Trim();
        string artist = (rawArtist ?? string.Empty).Trim();

        int sep = -1;
        int sepLen = 3;
        bool sepIsWideDash = false;
        foreach (var (token, wide) in new[] { (" - ", false), (" \u2013 ", true), (" \u2014 ", true) })
        {
            int idx = title.IndexOf(token, StringComparison.Ordinal);
            if (idx > 0 && (sep < 0 || idx < sep))
            {
                sep = idx;
                sepLen = token.Length;
                sepIsWideDash = wide;
            }
        }
        if (sep <= 0)
        {
            sep = title.IndexOf("- ", StringComparison.Ordinal);
            sepLen = 2;
            sepIsWideDash = false;
        }
        if (sep > 0)
        {
            string candArtist = title[..sep].Trim();
            string candTitle = title[(sep + sepLen)..].Trim();
            if (!string.IsNullOrEmpty(candArtist) && !string.IsNullOrEmpty(candTitle))
            {
                string al = artist.ToLowerInvariant();
                if (string.IsNullOrEmpty(artist) ||
                    al.Contains("vevo", StringComparison.Ordinal) ||
                    al.Contains("topic", StringComparison.Ordinal) ||
                    al.Contains("channel", StringComparison.Ordinal) ||
                    al.Contains("youtube", StringComparison.Ordinal) ||
                    candArtist.Length < 35)
                {
                    artist = candArtist;
                    title = candTitle;
                    // YouTube titles like `Artist – Song - Alt Title (Official Video)`:
                    // drop the alt-title tail after the second dash unless it names
                    // a different recording (live, remix, extended, ...).
                    if (sepIsWideDash)
                    {
                        int tail = title.IndexOf(" - ", StringComparison.Ordinal);
                        if (tail > 0)
                        {
                            string tailText = title[(tail + 3)..].Trim();
                            bool isVersion = Array.Exists(VersionKeywords, k =>
                                tailText.Contains(k, StringComparison.OrdinalIgnoreCase));
                            if (!string.IsNullOrEmpty(tailText) && !isVersion)
                                title = title[..tail].Trim();
                        }
                    }
                }
            }
        }

        string versioned = TrimFluff(CleanBracketTags(title, keepVersions: true));
        string baseTrack = TrimFluff(CleanBracketTags(title, keepVersions: false));
        if (string.IsNullOrEmpty(versioned)) versioned = title;
        if (string.IsNullOrEmpty(baseTrack)) baseTrack = versioned;

        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            artist = artist[..^" - Topic".Length];
        else if (artist.EndsWith("VEVO", StringComparison.OrdinalIgnoreCase) && artist.Length > 4)
            artist = artist[..^4];
        artist = TrimFluff(artist);

        return (baseTrack, versioned, artist);
    }

    private void PrefetchSpotifyLyrics(MediaInfo info)
    {
        if (_cleanedUp || CanFetchSyncedText || !info.IsPlaying ||
            !_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode ||
            string.IsNullOrWhiteSpace(info.CurrentTrack))
            return;
        var (_, cleanTrack, cleanArtist) = ExtractGlobalTrackAndArtist(info.CurrentTrack, info.CurrentArtist);
        if (string.IsNullOrWhiteSpace(cleanTrack)) return;
        // Providers use duration to reject mismatched edits (for example a
        // truncated lyric version of an extended track). Wait for a valid
        // duration instead of fetching with an unknown or stale one.
        if (LyricsDurationAwaitingFreshTimeline(info, out _)) return;
        int dur = ResolveLyricsDurationSeconds(info);
        string? providerOrder = _settings.LyricsProviderPriority;
        var key = (Track: cleanTrack, Artist: cleanArtist, Duration: dur, Priority: providerOrder ?? "");
        if (_lyricsPrefetchKey == key) return;
        _lyricsPrefetchKey = key;
        // Start the selected provider on track changes; expansion shares this exact request/cache.
        _lyricsService.FetchSyncedLyricsAsync(
                key.Track,
                key.Artist,
                key.Duration,
                key.Priority,
                album: info.CurrentAlbum,
                youtubeVideoId: info.YouTubeVideoId)
            .SafeFireAndForget("LYRICS-PREFETCH");
    }

    internal static int ResolveLyricsDurationSeconds(MediaInfo info)
    {
        // Use only the current track metadata. A progress frame can still hold the
        // previous track's length while the new track's metadata is empty, so
        // return 0 and let the caller wait and retry instead of using that length.
        if (info.Duration > TimeSpan.Zero)
            return (int)Math.Round(info.Duration.TotalSeconds);
        return 0;
    }

    internal static bool IsDurationAwaitingFreshTimeline(TimeSpan infoDuration, TimeSpan frameDuration, TimeSpan framePosition)
    {
        if (infoDuration <= TimeSpan.Zero) return true;
        if (frameDuration <= TimeSpan.Zero) return false;
        // After a browser video switch the progress frame can still show the old
        // video's last timeline (position at its end) or an old length.
        if (framePosition >= frameDuration - TimeSpan.FromSeconds(1.0)) return true;
        return Math.Abs((frameDuration - infoDuration).TotalSeconds) >= 0.5;
    }

    private bool LyricsDurationAwaitingFreshTimeline(MediaInfo info, out bool missing)
    {
        missing = ResolveLyricsDurationSeconds(info) <= 0;
        var frame = MediaPlayback.GetCurrentProgressFrame();
        return IsDurationAwaitingFreshTimeline(info.Duration, frame.Duration, frame.Position);
    }

    private bool DelayLyricsFetchForDuration(MediaInfo info, string trackKey)
    {
        bool awaiting = LyricsDurationAwaitingFreshTimeline(info, out bool missing);
        if (!awaiting)
        {
            _lyricsDurationRetryKey = "";
            _lyricsDurationRetryCount = 0;
            return false;
        }
        if (string.Equals(_lyricsDurationRetryKey, trackKey, StringComparison.Ordinal))
        {
            // Browser metadata can take several seconds to report the real
            // length. Fetching with 0 makes providers skip duration checks and
            // can save a cut-off record that rejects the correct match. A stale
            // length from the previous video gets a shorter wait.
            int maxRetries = missing ? 40 : 12;
            if (_lyricsDurationRetryCount >= maxRetries) return false;
            _lyricsDurationRetryCount++;
        }
        else
        {
            _lyricsDurationRetryKey = trackKey;
            _lyricsDurationRetryCount = 0;
        }
        _ = RetryLyricsFetchAfterDurationAsync(trackKey);
        return true;
    }

    private async Task RetryLyricsFetchAfterDurationAsync(string trackKey)
    {
        try
        {
            await Task.Delay(500);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                var current = _currentMediaInfo;
                if (current == null) return;
                var (_, curTrack, curArtist) = ExtractGlobalTrackAndArtist(current.CurrentTrack, current.CurrentArtist);
                if (!string.Equals($"{curTrack}|{curArtist}", trackKey, StringComparison.Ordinal)) return;
                FetchLyricsForTrack(current).SafeFireAndForget("LYRICS-DURATION-RETRY");
            }));
        }
        catch
        {
            // Window closed or dispatcher shut down: nothing to retry.
        }
    }

    private async Task FetchLyricsForTrack(MediaInfo info, bool forceRefetch = false)
    {
        if (!CanFetchSyncedText) return;
        _subtitleSearchController.Invalidate();
        if (!_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode)
        {
            ResetSpotifyCanvas();
            HideLyricsWidget();
            return;
        }

        var (baseTrack, cleanTrack, cleanArtist) = ExtractGlobalTrackAndArtist(info.CurrentTrack, info.CurrentArtist);
        if (string.IsNullOrWhiteSpace(cleanTrack)) return;

        string trackKey = $"{cleanTrack}|{cleanArtist}";

        if (!forceRefetch && trackKey == _lyricsTrackKey && (_currentLyrics != null && _currentLyrics.Count > 0 || !_isLyricsActive)) return;
        if (DelayLyricsFetchForDuration(info, trackKey)) return;
        if (!string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal)) ResetAudioAlignment();
        int generation = ++_lyricsFetchGeneration;
        _lyricsTrackKey = trackKey;
        _syncedTextSource = SyncedTextSource.SpotifyLyrics;
        _subtitleRequestKey = null;

        if (info.Platform == MediaPlatform.Spotify)
            SpotifyCanvasController.UpdateTrack(info);
        else
            ResetSpotifyCanvas();

        if (_isLyricsActive || _isExpanded)
        {
            _currentLyrics = null;
            _currentLyricIndex = -1;
            _lyricsProvider = "";
            ShowLyricsSearchState(isYouTube: false);
        }

        int durationSec = ResolveLyricsDurationSeconds(info);

        LyricsResult? presented = null;
        bool IsActiveTrackScope() => generation == _lyricsFetchGeneration && trackKey == _lyricsTrackKey &&
            _settings.EnableSpotifyLyrics && _settings.EnableOnlineLyrics && !_settings.EnableLocalOnlyMode;
        bool IsCurrentRequest() => IsActiveTrackScope() && CanFetchSyncedText;
        void PresentAvailable(LyricsResult result, bool isFinal = false)
        {
            if (!IsCurrentRequest() || ReferenceEquals(presented, result)) return;
            // A queued line preview must never replace a completed word result.
            // The final race winner always applies, even when it is a line-synced
            // record that outranks a saved word-timed preview.
            if (!isFinal)
            {
                if (presented != null && HasWordSyncedLines(presented.Lines) && !HasWordSyncedLines(result.Lines)) return;
                if (presented != null && !HasWordSyncedLines(result.Lines) && string.Equals(presented.Provider, result.Provider, StringComparison.Ordinal)) return;
            }
            presented = result;
            ApplySyncedLines(result.Lines, info, provider: result.Provider);
        }

        EnsureVideoIntroAlignment(info);

        string? providerOrder = _settings.LyricsProviderPriority;

        LyricsResult? lyrics = await _lyricsService.FetchSyncedLyricsAsync(
            cleanTrack,
            cleanArtist,
            durationSec,
            providerOrder,
            onLyricsAvailable: result => Dispatcher.BeginInvoke(new Action(() => PresentAvailable(result))),
            album: info.CurrentAlbum,
            youtubeVideoId: info.YouTubeVideoId);

        if (!IsActiveTrackScope()) return;
        if (!CanFetchSyncedText) { _lyricsTrackKey = ""; return; }

        if (lyrics == null && presented == null && !string.Equals(baseTrack, cleanTrack, StringComparison.Ordinal))
        {
            lyrics = await _lyricsService.FetchSyncedLyricsAsync(
                baseTrack,
                cleanArtist,
                durationSec,
                _settings.LyricsProviderPriority,
                onLyricsAvailable: result => Dispatcher.BeginInvoke(new Action(() => PresentAvailable(result))),
                album: info.CurrentAlbum,
                youtubeVideoId: info.YouTubeVideoId);
            if (!IsActiveTrackScope()) return;
            if (!CanFetchSyncedText) { _lyricsTrackKey = ""; return; }
        }

        if (lyrics != null) PresentAvailable(lyrics, isFinal: true);
        else if (presented == null)
        {
            LogLyricsDiag($"FETCH track=\"{_lyricsTrackKey}\" status=miss reason=\"no provider returned synced lyrics\"");
            if (IsCurrentTrackYouTube(info) && !string.IsNullOrEmpty(info.YouTubeVideoId))
                await FetchSubtitlesForTrack(info);
            else
                ApplySyncedLines(null, info);
        }
    }

    private const int MaxAudioAlignAttempts = 10;

    private void EnsureVideoIntroAlignment(MediaInfo info)
    {
        if (_syncedTextSource != SyncedTextSource.SpotifyLyrics) return;
        if (!_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode) return;
        string rawVideoId = info.YouTubeVideoId?.Trim() ?? "";
        if (string.IsNullOrEmpty(_lyricsTrackKey)) return;
        // Audio alignment also works for local files and non-YouTube players.
        // Use a stable synthetic ID when there is no YouTube video ID.
        string videoId = rawVideoId.Length > 0 ? rawVideoId : "track:" + _lyricsTrackKey;
        SyncLyricTimeMapIdentity(videoId);
        if (rawVideoId.Length > 0 && !string.Equals(_sponsorBlockVideoId, rawVideoId, StringComparison.Ordinal))
        {
            _sponsorBlockVideoId = rawVideoId;
            _introHintProbeVideoId = "";
            _cachedAlignSubtitles = null;
            _cachedAlignSubtitlesVideoId = "";
            _ = FetchSponsorBlockIntroOffsetAsync(rawVideoId, _lyricsFetchGeneration, _lyricsTrackKey);
        }
        if (rawVideoId.Length == 0) _introHintProbeVideoId = videoId;
        StartAudioAlignmentIfNeeded(info, videoId);
    }

    private void SyncLyricTimeMapIdentity(string videoId)
    {
        string hash = _currentLyrics is { Count: > 0 }
            ? VNotch.UI.LyricTimeMap.ComputeLyricHash(_currentLyrics)
            : string.Empty;
        _lyricTimeMap.SetIdentity(_lyricsTrackKey, videoId, _lyricsProvider, hash);
    }

    private void ResetAudioAlignment()
    {
        _lyricTimeMap.Clear();
        _audioAlignStartedKey = "";
        _audioAlignAttemptKey = "";
        _audioAlignAttemptCount = 0;
        _lastLoggedMapConflict = null;
        _cachedAlignSubtitles = null;
        _cachedAlignSubtitlesVideoId = "";
        CancelAudioAlignRetry();
        ResetLyricRepairState();
        SetLyricsSyncUnreliable(false);
    }

    private void ResetLyricRepairState()
    {
        _lyricRepairTrackKey = "";
        _lyricRepairAttemptCount = 0;
        _lyricRepairTriedDurationGuess = false;
        _lyricRepairTriedNextProvider = false;
        _lyricRepairInFlightKey = "";
        _applyingLyricRepair = false;
        _audioAlignFailedPendingRepair = false;
        _audioAlignReferenceDurationSec = 0;
        _captionMismatchProvider = "";
        _lyricRepairForCaptionMismatch = false;
    }

    private void CancelAudioAlignRetry()
    {
        var cts = _audioAlignRetryCts;
        _audioAlignRetryCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void StartAudioAlignmentIfNeeded(MediaInfo info, string videoId)
    {
        if (_syncedTextSource != SyncedTextSource.SpotifyLyrics) return;
        if (!_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode) return;
        string trackKey = _lyricsTrackKey;
        if (string.IsNullOrEmpty(trackKey)) return;
        string startedKey = videoId + "|" + trackKey;
        if (string.Equals(_audioAlignStartedKey, startedKey, StringComparison.Ordinal)) return;
        var (baseTrack, cleanTrack, cleanArtist) = ExtractGlobalTrackAndArtist(info.CurrentTrack, info.CurrentArtist);
        if (string.IsNullOrWhiteSpace(cleanTrack)) return;
        // Align against the base studio song, not a versioned fan-edit title.
        string alignTrack = !string.IsNullOrWhiteSpace(baseTrack) ? baseTrack : cleanTrack;

        // Directly after a track switch the progress frame can still be empty and
        // the lyric clock can still hold the previous track's position. Wait for a
        // valid frame before spending an alignment attempt.
        var frame = MediaPlayback.GetCurrentProgressFrame();
        if (frame.Duration <= TimeSpan.Zero || frame.Position > frame.Duration + TimeSpan.FromSeconds(1))
        {
            ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, TimeSpan.FromMilliseconds(800), countAttempt: false);
            return;
        }

        RawPlayback raw = GetRawPlayback();
        if (!raw.Playing)
        {
            ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, TimeSpan.FromSeconds(2), countAttempt: false);
            return;
        }
        if (IsNearTrackEndForAudioAlign(raw.Position.TotalSeconds, info.Duration.TotalSeconds))
        {
            LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} status=skipped reason=\"near end of track\" rawPos={raw.Position.TotalSeconds:F2}s dur={info.Duration.TotalSeconds:F1}s");
            return;
        }

        // Give the SponsorBlock probe a moment so a long intro can be skipped
        // instead of spending attempts on non-song audio.
        double? introEnd = _lyricTimeMap.EstimatedIntroEndSec;
        if (introEnd == null && raw.Position.TotalSeconds < 6.0 &&
            !string.Equals(_introHintProbeVideoId, videoId, StringComparison.Ordinal))
        {
            ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, TimeSpan.FromMilliseconds(400), countAttempt: false);
            return;
        }
        if (introEnd is > 4.0 && raw.Position.TotalSeconds < introEnd.Value + 1.0)
        {
            double waitSec = Math.Clamp(introEnd.Value + 2.0 - raw.Position.TotalSeconds, 1.0, 20.0);
            ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, TimeSpan.FromSeconds(waitSec), countAttempt: false);
            return;
        }

        if (!string.Equals(_audioAlignAttemptKey, startedKey, StringComparison.Ordinal))
        {
            _audioAlignAttemptKey = startedKey;
            _audioAlignAttemptCount = 0;
        }
        if (_audioAlignAttemptCount >= MaxAudioAlignAttempts)
        {
            SetLyricsSyncUnreliable(true);
            return;
        }
        _audioAlignAttemptCount++;
        _audioAlignStartedKey = startedKey;

        int durationSec = info.Duration > TimeSpan.Zero ? (int)info.Duration.TotalSeconds : 0;
        double rawPos = Math.Max(0.0, raw.Position.TotalSeconds);
        double playbackRate = raw.PlaybackRate > 0 ? raw.PlaybackRate : 1.0;
        long startEpoch = raw.Epoch;
        int generation = _lyricsFetchGeneration;
        string sourceAppId = info.SourceAppId;
        _ = RunAudioAlignmentAsync(info, videoId, trackKey, startedKey, alignTrack, cleanArtist, durationSec, rawPos, playbackRate, startEpoch, sourceAppId, generation);
    }

    internal static bool IsNearTrackEndForAudioAlign(double positionSec, double durationSec)
    {
        if (durationSec <= 0 || double.IsNaN(positionSec) || double.IsNaN(durationSec)) return false;
        return durationSec - positionSec < VNotch.UI.LyricTimeMap.MinAudioRemainingSec;
    }

    internal static TimeSpan NextAudioAlignRetryDelay(double durationSec, double positionSec, int attemptsUsed, int maxAttempts)
    {
        if (!(durationSec > 0) || double.IsNaN(durationSec) || double.IsNaN(positionSec) || maxAttempts <= 0)
            return TimeSpan.FromSeconds(20);
        int remainingAttempts = Math.Max(1, maxAttempts - Math.Max(0, attemptsUsed));
        double remaining = Math.Max(0, durationSec - Math.Max(0, positionSec));
        // A capture runs up to 30 s. Spread the remaining attempts across the track
        // so long fan-made intros and outros still get a chance to match.
        double delay = remaining / remainingAttempts - 30.0;
        return TimeSpan.FromSeconds(Math.Clamp(delay, 8.0, 120.0));
    }

    internal static bool IsPlausibleStudioPlacement(double playbackPosSec, double shiftSec, double speed, double referenceDurationSec, double videoDurationSec)
    {
        if (!(referenceDurationSec > 0) || !(videoDurationSec > 0) ||
            double.IsNaN(playbackPosSec) || double.IsNaN(shiftSec) || double.IsNaN(speed) || !(speed > 0))
            return true;
        double studioStart = playbackPosSec - shiftSec / speed;
        return IsPlausibleStudioStart(studioStart, referenceDurationSec, videoDurationSec);
    }

    internal static bool IsPlausibleStudioStart(double studioStartSec, double referenceDurationSec, double videoDurationSec)
    {
        if (!(referenceDurationSec > 0) || !(videoDurationSec > 0) ||
            double.IsNaN(studioStartSec) || double.IsInfinity(studioStartSec))
            return true;
        double studioEnd = studioStartSec + referenceDurationSec;
        // A match cannot make the studio song run well past the end of the video.
        double tolerance = Math.Max(12.0, referenceDurationSec * 0.15);
        return studioEnd <= videoDurationSec + tolerance;
    }

    // The raw playback clock can be stale when a capture starts (for example
    // after a pause/resume), then catch up while audio is captured. Anchor the
    // lyric map at the end of the capture, where the raw clock is current, so
    // leading capture silence does not shift the song start.
    internal static double ComputeAnchoredIntercept(
        double shiftSec,
        double speed,
        double capturedDurationSec,
        double rawAtCaptureEndSec,
        double fallbackIntercept)
    {
        if (!(speed > 0) || !(capturedDurationSec > 0) ||
            double.IsNaN(shiftSec) || double.IsNaN(rawAtCaptureEndSec) ||
            double.IsInfinity(rawAtCaptureEndSec) || rawAtCaptureEndSec < 0)
            return fallbackIntercept;
        double studioAtEnd = shiftSec + speed * capturedDurationSec;
        double intercept = studioAtEnd - speed * rawAtCaptureEndSec;
        return double.IsFinite(intercept) ? intercept : fallbackIntercept;
    }

    internal static bool ShouldHideUnsyncedLyrics(double videoDurationSec, double lyricEndSec, VNotch.UI.TimeMapKind mapKind, bool versionedEdit = false)
    {
        // No time map yet. Keep alternate-version edits hidden until audio
        // alignment finds where the real song starts. Also hide any lyric file
        // that clearly belongs to a different cut of the song.
        if (mapKind != VNotch.UI.TimeMapKind.None) return false;
        if (versionedEdit) return true;
        if (videoDurationSec <= 0 || lyricEndSec <= 0) return false;
        double tolerance = Math.Max(25.0, videoDurationSec * 0.15);
        return Math.Abs(videoDurationSec - lyricEndSec) > tolerance;
    }

    internal static bool IsVersionedLyricEdit(string? title, string? artist)
    {
        var (baseTrack, versionedTrack, _) = ExtractGlobalTrackAndArtist(title, artist);
        return !string.Equals(baseTrack, versionedTrack, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsCurrentTrackVersionedEdit()
    {
        string? title = _currentMediaInfo?.CurrentTrack;
        string? artist = _currentMediaInfo?.CurrentArtist;
        if (!string.Equals(title, _cachedVersionedTitle, StringComparison.Ordinal) ||
            !string.Equals(artist, _cachedVersionedArtist, StringComparison.Ordinal))
        {
            _cachedVersionedTitle = title;
            _cachedVersionedArtist = artist;
            _cachedVersionedEdit = IsVersionedLyricEdit(title, artist);
        }
        return _cachedVersionedEdit;
    }

    private double CurrentLyricSpanEndSec()
    {
        var lyrics = _currentLyrics;
        if (ReferenceEquals(lyrics, _cachedSpanLyrics)) return _cachedLyricSpanEndSec;
        _cachedSpanLyrics = lyrics;
        _cachedLyricSpanEndSec = lyrics == null ? 0.0 : VNotch.UI.LyricRepairPolicy.SpanEndSec(lyrics);
        return _cachedLyricSpanEndSec;
    }

    private void ScheduleAudioAlignmentRetry(
        MediaInfo info,
        string videoId,
        string trackKey,
        string startedKey,
        TimeSpan delay,
        bool countAttempt)
    {
        if (countAttempt && _audioAlignAttemptCount >= MaxAudioAlignAttempts)
        {
            NoteAudioAlignmentFailure(info, "audio align attempts exhausted");
            return;
        }
        CancelAudioAlignRetry();
        var cts = new CancellationTokenSource();
        _audioAlignRetryCts = cts;
        int generation = _lyricsFetchGeneration;
        _ = RetryAudioAlignmentAsync(info, videoId, trackKey, startedKey, delay, generation, cts.Token);
    }

    private async Task RetryAudioAlignmentAsync(
        MediaInfo info,
        string videoId,
        string trackKey,
        string startedKey,
        TimeSpan delay,
        int generation,
        CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (token.IsCancellationRequested ||
                    generation != _lyricsFetchGeneration ||
                    !string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal)) return;
                if (string.Equals(_audioAlignStartedKey, startedKey, StringComparison.Ordinal))
                    _audioAlignStartedKey = "";
                MediaInfo latest = _currentMediaInfo ?? info;
                var (_, latestTrack, latestArtist) = ExtractGlobalTrackAndArtist(latest.CurrentTrack, latest.CurrentArtist);
                if (!string.Equals($"{latestTrack}|{latestArtist}", trackKey, StringComparison.Ordinal)) latest = info;
                StartAudioAlignmentIfNeeded(latest, videoId);
            }));
        }
        catch (OperationCanceledException) { }
        catch
        {
            // Window closed or dispatcher shut down: nothing to retry.
        }
    }

    private async Task RunAudioAlignmentAsync(
        MediaInfo info,
        string videoId,
        string trackKey,
        string startedKey,
        string track,
        string artist,
        int durationSec,
        double rawPos,
        double playbackRate,
        long startEpoch,
        string sourceAppId,
        int generation)
    {
        try
        {
            AudioAlignOutcome? outcome = await _lyricsService.StartAudioAlignAsync(
                videoId, trackKey, track, artist, durationSec, rawPos, sourceAppId, playbackRate);
            if (generation != _lyricsFetchGeneration ||
                !string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal))
            {
                return;
            }
            if (outcome == null)
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} status=skipped rawPos={rawPos:F2}s");
                return;
            }
            if (GetRawPlayback().Epoch != startEpoch)
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} ref={outcome.StudioVideoId} conf={outcome.Confidence:F2} rawPos={rawPos:F2}s delayMs={outcome.CaptureDelayMs} status=rejected reason=\"playback changed during capture\"");
                ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, TimeSpan.FromSeconds(10), countAttempt: true);
                return;
            }
            if (!outcome.Ok)
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} status=failed reason=\"{outcome.Reason}\"");
                if (string.Equals(outcome.Reason, "no confident audio match", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(outcome.Reason, "captured audio too short", StringComparison.OrdinalIgnoreCase))
                {
                    double currentPos = GetRawPlayback().Position.TotalSeconds;
                    TimeSpan retryDelay = NextAudioAlignRetryDelay(info.Duration.TotalSeconds, currentPos, _audioAlignAttemptCount, MaxAudioAlignAttempts);
                    ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, retryDelay, countAttempt: true);
                }
                else
                {
                    NoteAudioAlignmentFailure(info, $"audio align failed: {outcome.Reason}");
                }
                return;
            }

            RawPlayback endRaw = GetRawPlayback();
            double rawAtCaptureEnd = endRaw.Position.TotalSeconds;
            if (outcome.CapturedEndUnixMs > 0)
            {
                double receivedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                double sinceEndSec = Math.Clamp((receivedUnixMs - (double)outcome.CapturedEndUnixMs) / 1000.0, 0.0, 2.0);
                double rawRate = endRaw.PlaybackRate > 0 ? endRaw.PlaybackRate : 1.0;
                rawAtCaptureEnd = Math.Max(0.0, rawAtCaptureEnd - sinceEndSec * rawRate);
            }
            double intercept = ComputeAnchoredIntercept(
                outcome.ShiftSec,
                outcome.Speed,
                outcome.CapturedDurationSec,
                rawAtCaptureEnd,
                outcome.Intercept);
            double studioStartSec = outcome.Speed > 0 ? -intercept / outcome.Speed : outcome.PlaybackPositionSec - outcome.ShiftSec;
            if (!IsPlausibleStudioStart(studioStartSec, outcome.ReferenceDurationSec, info.Duration.TotalSeconds))
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} ref={outcome.StudioVideoId} speed={outcome.Speed:F5} shift={outcome.ShiftSec:F2}s intercept={intercept:F2}s start={studioStartSec:F2}s conf={outcome.Confidence:F2} rawPos={outcome.PlaybackPositionSec:F2}s rawEnd={rawAtCaptureEnd:F2}s capSec={outcome.CapturedDurationSec:F2}s refDur={outcome.ReferenceDurationSec:F1}s videoDur={info.Duration.TotalSeconds:F1}s status=rejected reason=\"match runs past end of video\"");
                double currentPos = GetRawPlayback().Position.TotalSeconds;
                TimeSpan retryDelay = NextAudioAlignRetryDelay(info.Duration.TotalSeconds, currentPos, _audioAlignAttemptCount, MaxAudioAlignAttempts);
                ScheduleAudioAlignmentRetry(info, videoId, trackKey, startedKey, retryDelay, countAttempt: true);
                return;
            }

            SyncLyricTimeMapIdentity(videoId);
            var evidence = new VNotch.UI.AudioAlignEvidence(
                outcome.Speed,
                intercept,
                outcome.Confidence,
                outcome.ShiftSec,
                outcome.PlaybackPositionSec,
                outcome.CaptureDelayMs,
                playbackRate,
                outcome.StudioVideoId);
            if (_lyricTimeMap.SetAudioEvidence(evidence, out string? rejectReason) == null)
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} ref={outcome.StudioVideoId} conf={outcome.Confidence:F2} rawPos={outcome.PlaybackPositionSec:F2}s delayMs={outcome.CaptureDelayMs} status=rejected reason=\"{rejectReason}\"");
                NoteAudioAlignmentFailure(info, $"audio align rejected: {rejectReason}");
                return;
            }
            SetLyricsSyncUnreliable(false);
            _audioAlignFailedPendingRepair = false;
            _audioAlignReferenceDurationSec = outcome.ReferenceDurationSec > 0 ? outcome.ReferenceDurationSec : 0;

            LogLyricsDiag(
                $"AUDIO-ALIGN videoId={videoId} ref={outcome.StudioVideoId} speed={outcome.Speed:F5} shift={outcome.ShiftSec:F2}s intercept={intercept:F2}s start={studioStartSec:F2}s conf={outcome.Confidence:F2} rawPos={outcome.PlaybackPositionSec:F2}s rawEnd={rawAtCaptureEnd:F2}s capSec={outcome.CapturedDurationSec:F2}s delayMs={outcome.CaptureDelayMs} audibleDelayMs={outcome.FirstAudibleDelayMs} refDur={outcome.ReferenceDurationSec:F1}s status=accepted");
            LogMapConflictIfNew(_lyricTimeMap.Resolve(playbackRate));
            TryStartLyricRepair(info, (int)Math.Round(outcome.ReferenceDurationSec), "audio align accepted with poor span", rerunAlignment: false);
        }
        catch (Exception ex)
        {
            LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} status=error reason=\"{ex.Message}\"");
        }
    }

    private void NoteAudioAlignmentFailure(MediaInfo info, string reason)
    {
        SetLyricsSyncUnreliable(true);
        _audioAlignFailedPendingRepair = true;
        TryStartLyricRepair(info, 0, reason, rerunAlignment: true);
    }

    private int ResolveAlternateLyricsDuration(int trackDurationSec, int durationHintSec)
    {
        int hint = durationHintSec;
        if (hint <= 0 && _audioAlignReferenceDurationSec > 0)
            hint = (int)Math.Round(_audioAlignReferenceDurationSec);
        if (hint <= 0) return 0;
        if (trackDurationSec > 0 && Math.Abs(hint - trackDurationSec) < 5) return 0;
        return hint;
    }

    private void TryStartLyricRepair(MediaInfo info, int durationHintSec, string reason, bool rerunAlignment)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => TryStartLyricRepair(info, durationHintSec, reason, rerunAlignment)));
            return;
        }
        if (!CanFetchSyncedText || _applyingLyricRepair) return;
        bool fromSubtitles = _syncedTextSource == SyncedTextSource.YouTubeSubtitles;
        if (_syncedTextSource != SyncedTextSource.SpotifyLyrics &&
            !(fromSubtitles && (_audioAlignReferenceDurationSec > 0 || durationHintSec > 0))) return;
        if (!_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode) return;
        bool hasLyrics = _currentLyrics != null && _currentLyrics.Count > 0;
        if (!hasLyrics && _audioAlignReferenceDurationSec <= 0 && durationHintSec <= 0) return;
        string trackKey = _lyricsTrackKey;
        if (string.IsNullOrEmpty(trackKey)) return;
        if (!string.Equals(_lyricRepairTrackKey, trackKey, StringComparison.Ordinal))
        {
            _lyricRepairTrackKey = trackKey;
            _lyricRepairAttemptCount = 0;
            _lyricRepairTriedDurationGuess = false;
            _lyricRepairTriedNextProvider = false;
            _lyricRepairInFlightKey = "";
        }
        if (!string.IsNullOrEmpty(_lyricRepairInFlightKey)) return;
        if (_lyricRepairAttemptCount >= MaxLyricRepairAttempts) return;
        int trackDurationSec = ResolveLyricsDurationSeconds(info);
        int alternateDuration = ResolveAlternateLyricsDuration(trackDurationSec, durationHintSec);
        bool captionMismatchRepair = hasLyrics
            && !string.IsNullOrEmpty(_captionMismatchProvider)
            && string.Equals(_captionMismatchProvider, _lyricsProvider, StringComparison.Ordinal);
        bool studioMismatchRepair = hasLyrics
            && alternateDuration > 0
            && VNotch.UI.LyricRepairPolicy.NeedsRepairForStudioDuration(
                _currentLyrics!, trackDurationSec, alternateDuration, _lyricTimeMap.HasCaptionEvidence);
        if (hasLyrics)
        {
            if (!studioMismatchRepair && !captionMismatchRepair &&
                VNotch.UI.LyricRepairPolicy.IsProtected(_currentLyrics!, trackDurationSec, out _)) return;
            if (!VNotch.UI.LyricRepairPolicy.HasPoorSpan(_currentLyrics!, trackDurationSec) &&
                !_audioAlignFailedPendingRepair &&
                !studioMismatchRepair &&
                !captionMismatchRepair) return;
        }
        else if (alternateDuration <= 0)
        {
            return;
        }
        int fetchDuration;
        string[]? excludes = null;
        string mode;
        bool forCaptionMismatch = false;
        if (!_lyricRepairTriedDurationGuess && alternateDuration > 0)
        {
            _lyricRepairTriedDurationGuess = true;
            fetchDuration = alternateDuration;
            mode = "duration_guess";
        }
        else if (!_lyricRepairTriedNextProvider)
        {
            _lyricRepairTriedNextProvider = true;
            fetchDuration = trackDurationSec > 0 ? trackDurationSec : alternateDuration;
            excludes = string.IsNullOrWhiteSpace(_lyricsProvider) ? null : new[] { _lyricsProvider };
            mode = "next_provider";
            forCaptionMismatch = captionMismatchRepair;
        }
        else
        {
            return;
        }

        _lyricRepairAttemptCount++;
        _lyricRepairInFlightKey = trackKey;
        _lyricRepairForCaptionMismatch = forCaptionMismatch;
        string oldProvider = _lyricsProvider;
        LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" old=\"{oldProvider}\" mode={mode} dur={fetchDuration}s attempt={_lyricRepairAttemptCount}/{MaxLyricRepairAttempts} reason=\"{reason}\" status=start");
        int generation = _lyricsFetchGeneration;
        bool rerunAlign = rerunAlignment || _audioAlignFailedPendingRepair;
        _ = RunLyricRepairAsync(info, trackKey, generation, fetchDuration, excludes, mode, oldProvider, rerunAlign);
    }

    private async Task RunLyricRepairAsync(
        MediaInfo info,
        string trackKey,
        int generation,
        int fetchDurationSec,
        string[]? excludes,
        string mode,
        string oldProvider,
        bool rerunAlignment)
    {
        LyricsResult? result = null;
        try
        {
            var (baseTrack, cleanTrack, cleanArtist) = ExtractGlobalTrackAndArtist(info.CurrentTrack, info.CurrentArtist);
            if (!string.IsNullOrWhiteSpace(cleanTrack))
            {
                string? providerOrder = _settings.LyricsProviderPriority;
                result = await _lyricsService.FetchSyncedLyricsAsync(
                    cleanTrack,
                    cleanArtist,
                    fetchDurationSec,
                    providerOrder,
                    album: info.CurrentAlbum,
                    youtubeVideoId: info.YouTubeVideoId,
                    excludeProviders: excludes);
                if (result == null && !string.Equals(baseTrack, cleanTrack, StringComparison.Ordinal))
                {
                    result = await _lyricsService.FetchSyncedLyricsAsync(
                        baseTrack,
                        cleanArtist,
                        fetchDurationSec,
                        providerOrder,
                        album: info.CurrentAlbum,
                        youtubeVideoId: info.YouTubeVideoId,
                        excludeProviders: excludes);
                }
            }
        }
        catch (Exception ex)
        {
            LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" mode={mode} status=error reason=\"{ex.Message}\"");
        }
        _ = Dispatcher.BeginInvoke(new Action(() => CompleteLyricRepair(
            info, trackKey, generation, fetchDurationSec, mode, oldProvider, rerunAlignment, result)));
    }

    private void CompleteLyricRepair(
        MediaInfo info,
        string trackKey,
        int generation,
        int fetchDurationSec,
        string mode,
        string oldProvider,
        bool rerunAlignment,
        LyricsResult? result)
    {
        if (generation != _lyricsFetchGeneration || !string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal))
        {
            if (string.Equals(_lyricRepairInFlightKey, trackKey, StringComparison.Ordinal)) _lyricRepairInFlightKey = "";
            return;
        }
        bool wasCaptionMismatchRepair = _lyricRepairForCaptionMismatch;
        _lyricRepairForCaptionMismatch = false;
        _lyricRepairInFlightKey = "";
        if (result == null || result.Lines.Count == 0)
        {
            LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" old=\"{oldProvider}\" mode={mode} status=miss");
            ScheduleFurtherLyricRepair(info, trackKey, generation, mode, "no candidate");
            return;
        }
        int trackDurationSec = ResolveLyricsDurationSeconds(info);
        if (wasCaptionMismatchRepair)
        {
            if (_cachedAlignSubtitles == null || _cachedAlignSubtitles.Lines.Count == 0)
            {
                LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" old=\"{oldProvider}\" new=\"{result.Provider}\" mode={mode} status=rejected reason=\"captions unavailable\"");
                ScheduleFurtherLyricRepair(info, trackKey, generation, mode, "captions unavailable");
                return;
            }
            VNotch.UI.CaptionAlignmentResult candAlign = VNotch.UI.LyricTimeMap.ComputeCaptionAlignment(
                result.Lines,
                _cachedAlignSubtitles.Lines,
                _cachedAlignSubtitles.IsAutoGenerated);
            if (candAlign.BestUniqueLines <= 0)
            {
                LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" old=\"{oldProvider}\" new=\"{result.Provider}\" mode={mode} status=rejected reason=\"still 0 caption matches\"");
                ScheduleFurtherLyricRepair(info, trackKey, generation, mode, "still 0 caption matches");
                return;
            }
        }
        else
        {
            bool studioDurationDiffers = string.Equals(mode, "duration_guess", StringComparison.Ordinal)
                && fetchDurationSec > 0
                && trackDurationSec > 0
                && Math.Abs(fetchDurationSec - trackDurationSec) >= 5;
            int compareDurationSec = studioDurationDiffers ? fetchDurationSec : trackDurationSec;
            if (!VNotch.UI.LyricRepairPolicy.IsBetterCandidate(_currentLyrics, compareDurationSec, result.Lines, fetchDurationSec))
            {
                VNotch.UI.LyricsFitGrade rejectedFit = VNotch.UI.LyricRepairPolicy.GradeFit(result.Lines, fetchDurationSec);
                LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" old=\"{oldProvider}\" new=\"{result.Provider}\" mode={mode} dur={fetchDurationSec}s fit={rejectedFit} status=rejected reason=\"not better than current record\"");
                ScheduleFurtherLyricRepair(info, trackKey, generation, mode, "not better");
                return;
            }
        }
        _captionMismatchProvider = "";
        _applyingLyricRepair = true;
        try
        {
            // A provider record fetched with the studio reference duration becomes
            // the main lyrics source, even when subtitles were the fallback before.
            if (_syncedTextSource == SyncedTextSource.YouTubeSubtitles)
                _syncedTextSource = SyncedTextSource.SpotifyLyrics;
            ApplySyncedLines(result.Lines, info, provider: result.Provider);
        }
        finally
        {
            _applyingLyricRepair = false;
        }
        VNotch.UI.LyricsFitGrade acceptedFit = VNotch.UI.LyricRepairPolicy.GradeFit(result.Lines, fetchDurationSec);
        LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" old=\"{oldProvider}\" new=\"{result.Provider}\" mode={mode} dur={fetchDurationSec}s fit={acceptedFit} status=accepted");
        if (rerunAlignment && _audioAlignFailedPendingRepair)
        {
            _audioAlignFailedPendingRepair = false;
            RestartAudioAlignmentAfterRepair(info, trackKey);
        }
        ScheduleFurtherLyricRepair(info, trackKey, generation, mode, "after accepted record");
    }

    private void ScheduleFurtherLyricRepair(MediaInfo info, string trackKey, int generation, string previousMode, string reason)
    {
        if (_lyricRepairAttemptCount >= MaxLyricRepairAttempts) return;
        bool hasLyrics = _currentLyrics != null && _currentLyrics.Count > 0;
        int trackDurationSec = ResolveLyricsDurationSeconds(info);
        int evalDurationSec = _audioAlignReferenceDurationSec > 0
            ? (int)Math.Round(_audioAlignReferenceDurationSec)
            : trackDurationSec;
        if (hasLyrics)
        {
            if (VNotch.UI.LyricRepairPolicy.IsProtected(_currentLyrics!, evalDurationSec, out _)) return;
            if (!VNotch.UI.LyricRepairPolicy.HasPoorSpan(_currentLyrics!, evalDurationSec) &&
                !_audioAlignFailedPendingRepair) return;
        }
        else if (_audioAlignReferenceDurationSec <= 0)
        {
            return;
        }
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (generation != _lyricsFetchGeneration || !string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal)) return;
            TryStartLyricRepair(info, 0, $"after {previousMode}: {reason}", rerunAlignment: _audioAlignFailedPendingRepair);
        }));
    }

    private void RestartAudioAlignmentAfterRepair(MediaInfo info, string trackKey)
    {
        if (_syncedTextSource != SyncedTextSource.SpotifyLyrics) return;
        if (!string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal)) return;
        string videoId = info.YouTubeVideoId?.Trim() ?? _currentMediaInfo?.YouTubeVideoId?.Trim() ?? "";
        if (videoId.Length == 0) videoId = "track:" + trackKey;
        _audioAlignStartedKey = "";
        _audioAlignAttemptKey = "";
        _audioAlignAttemptCount = Math.Max(0, MaxAudioAlignAttempts - 1);
        LogLyricsDiag($"AUTO-REPAIR track=\"{trackKey}\" status=realign videoId={videoId}");
        StartAudioAlignmentIfNeeded(info, videoId);
    }

    private void LogMapConflictIfNew(VNotch.UI.ResolvedTimeMap resolved)
    {
        if (string.IsNullOrEmpty(resolved.ConflictLog) ||
            string.Equals(resolved.ConflictLog, _lastLoggedMapConflict, StringComparison.Ordinal))
        {
            return;
        }
        _lastLoggedMapConflict = resolved.ConflictLog;
        LogLyricsDiag(resolved.ConflictLog);
    }

    private static bool HasWordSyncedLines(System.Collections.Generic.IReadOnlyList<LyricLine> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Words is { Length: > 0 }) return true;
        }
        return false;
    }

    private static string DescribeLyricsSyncKind(
        System.Collections.Generic.IReadOnlyList<LyricLine> lines,
        out double spanEndSec,
        out int wordedLines)
    {
        bool hasWords = false;
        bool hasSyllable = false;
        spanEndSec = 0;
        wordedLines = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            LyricLine line = lines[i];
            double lineEnd = line.Time.TotalSeconds;
            if (line.Words is { Length: > 0 } words)
            {
                hasWords = true;
                wordedLines++;
                lineEnd = Math.Max(lineEnd, words[^1].End.TotalSeconds);
                for (int w = 1; w < words.Length && !hasSyllable; w++)
                {
                    int boundary = words[w - 1].Offset + words[w - 1].Length;
                    if (boundary == words[w].Offset && boundary > 0 && boundary < line.Text.Length &&
                        char.IsLetterOrDigit(line.Text[boundary - 1]) &&
                        char.IsLetterOrDigit(line.Text[boundary]))
                    {
                        hasSyllable = true;
                    }
                }
            }
            if (lineEnd > spanEndSec)
            {
                spanEndSec = lineEnd;
            }
        }
        return hasSyllable ? "syllable" : hasWords ? "word" : "line";
    }


    private void ShowSpotifyCanvasBackgroundIfAvailable()
    {
        _spotifyCanvasController?.SetSurfaceVisibility(IsSpotifyCanvasSurfaceVisible);
    }

    private void SuspendSpotifyCanvasLifecycle()
    {
        _spotifyCanvasController?.SetSurfaceVisibility(false);
    }

    private void ResumeSpotifyCanvasLifecycle()
    {
        _spotifyCanvasController?.SetSurfaceVisibility(IsSpotifyCanvasSurfaceVisible);
    }

    private void DisposeSpotifyCanvasLifecycle()
    {
        _spotifyCanvasController?.Dispose();
        _spotifyCanvasController = null;
        _spotifyCanvasPresenter = null;
        for (int i = LyricsCanvasViewport.Children.Count - 1; i >= 0; i--)
            if (LyricsCanvasViewport.Children[i] is MediaElement)
                LyricsCanvasViewport.Children.RemoveAt(i);
    }

    internal void UpdateSpotifyCanvasPresentationContext()
    {
        if (_spotifyCanvasController == null) return;

        bool canFadeIn = _isLyricsActive &&
                         _isExpanded &&
                         !_isAnimating &&
                         !_isTimerView &&
                         !_isAudioView &&
                         !_isSecondaryView && !_isCameraView && !_isAiUsageView;

        bool blurFallbackEnabled = _settings.EnableBlurEffects && !IsLiquidGlassEnabled;

        _spotifyCanvasController.UpdatePresentationContext(
            canFadeIn: canFadeIn,
            blurFallbackEnabled: blurFallbackEnabled,
            isLyricsActive: _isLyricsActive);
    }

    private void ApplySpotifyCanvasBrightness()
    {
        _spotifyCanvasController?.UpdateSettings(_settings);
        UpdateSpotifyCanvasPresentationContext();
    }


    private void ResetSpotifyCanvas()
    {
        _spotifyCanvasController?.Reset();
    }

    private void UpdateSpotifyCanvasPlaybackState(MediaInfo info)
    {
        _spotifyCanvasController?.UpdatePlaybackState(info.IsPlaying);
    }

    private void FadeInSpotifyCanvasBackgroundIfReady()
    {
        UpdateSpotifyCanvasPresentationContext();
        _spotifyCanvasPresenter?.FadeInBackgroundIfReady();
    }

    private async Task FetchSubtitlesForTrack(MediaInfo info, bool force = false)
    {
        if (!CanFetchSyncedText) return;
        if (!_settings.EnableYouTubeSubtitles || _settings.EnableLocalOnlyMode)
        {
            HideLyricsWidget();
            return;
        }

        string videoId = info.YouTubeVideoId ?? "";
        string rawTrackIdentity = $"{info.CurrentTrack}|{info.CurrentArtist}";
        if (string.IsNullOrEmpty(videoId) &&
            !string.IsNullOrEmpty(info.CurrentTrack) &&
            !force &&
            string.Equals(rawTrackIdentity, _resolvedSubtitleTrackIdentity, StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(_lastKnownYouTubeVideoId))
        {
            videoId = _lastKnownYouTubeVideoId;
            info.YouTubeVideoId = videoId;
        }

        // Preserve resolved "yt:{id}" key and avoid overwriting with unresolved
        // fallback when MediaChanged fires with empty videoId while subtitles are already loaded.
        if (string.IsNullOrEmpty(videoId) && !string.IsNullOrEmpty(info.CurrentTrack)
            && !force && _lyricsTrackKey.StartsWith("yt:", StringComparison.Ordinal)
            && !_lyricsTrackKey.StartsWith("yt-lrc:", StringComparison.Ordinal)
            && _currentLyrics != null && _currentLyrics.Count > 0)
        {
            return;
        }

        string trackKey = !string.IsNullOrEmpty(videoId) ? $"yt:{videoId}" : $"yt-lrc:{info.CurrentTrack}|{info.CurrentArtist}";
        // MediaChanged can repeat without a track change, including after a
        // negative result. Retry only for new metadata or an explicit user retry.
        if (!force && trackKey == _subtitleRequestKey) return;
        _subtitleRequestKey = trackKey;

        if (trackKey != _lyricsTrackKey)
        {
            _subtitleFetchFailureCount = 0;
            _lastSubtitleFetchFailureTime = DateTime.MinValue;
        }
        else if (!force)
        {
            if (_currentLyrics != null && _currentLyrics.Count > 0)
            {
                return;
            }

            if (!_isLyricsActive)
            {
                bool cooldownExpired = (DateTime.UtcNow - _lastSubtitleFetchFailureTime) > TimeSpan.FromSeconds(5);
                if (!cooldownExpired || _subtitleFetchFailureCount >= 4)
                {
                    return;
                }
            }
        }

        _lyricsTrackKey = trackKey;
        _syncedTextSource = SyncedTextSource.YouTubeSubtitles;

        // Reset current lyrics immediately so UpdateLyricsDisplay won't run old subtitles for the new track
        _currentLyrics = null;
        _currentLyricIndex = -1;
        _lyricsProvider = "";

        await _subtitleSearchController.SearchAsync(
            () => ResolveSubtitleVideoIdAsync(info, videoId),
            id => _youtubeSubtitleService.FetchSubtitlesAsync(id, force: force),
            id =>
            {
                _lastKnownYouTubeVideoId = id;
                _resolvedSubtitleTrackIdentity = rawTrackIdentity;
                info.YouTubeVideoId = id;
                if (_currentMediaInfo != null && MediaUpdateQueue.SameTrack(info, _currentMediaInfo))
                    _currentMediaInfo.YouTubeVideoId = id;
                trackKey = $"yt:{id}";
                _lyricsTrackKey = trackKey;
                _subtitleRequestKey = trackKey;
                if (_isLyricsActive || _isExpanded)
                    ShowLyricsSearchState(isYouTube: true);
            },
            subtitles =>
            {
                if (trackKey != _lyricsTrackKey) return;

                if (subtitles == null || subtitles.Count == 0)
                {
                    _lastSubtitleFetchFailureTime = DateTime.UtcNow;
                    _subtitleFetchFailureCount++;
                }
                else
                {
                    _subtitleFetchFailureCount = 0;
                    _lastSubtitleFetchFailureTime = DateTime.MinValue;
                }

                ApplySyncedLines(subtitles, info, provider: "YouTube");
            }, searchKey: trackKey);
    }

    private async Task<string> ResolveSubtitleVideoIdAsync(MediaInfo info, string videoId)
    {
        if (!string.IsNullOrEmpty(videoId)) return videoId;

        if (!string.IsNullOrEmpty(info.CurrentTrack))
        {
            var lookup = await _mediaService.TryGetYouTubeVideoIdWithInfoAsync(
                info.CurrentTrack);
            if (!string.IsNullOrEmpty(lookup?.Id)) return lookup.Id;
        }

        string CurrentVideoId() =>
            string.Equals(info.CurrentTrack, _currentMediaInfo?.CurrentTrack, StringComparison.Ordinal)
                ? _currentMediaInfo?.YouTubeVideoId ?? ""
                : "";

        videoId = CurrentVideoId();
        if (!string.IsNullOrEmpty(videoId)) return videoId;

        // Allow the browser extension to deliver metadata without flashing the
        // search widget when no usable ID arrives during this grace period.
        await Task.Delay(350);
        return CurrentVideoId();
    }

    private void ApplySyncedLines(
        List<LyricLine>? lines,
        MediaInfo info,
        string? provider = null)
    {
        if (lines == null || lines.Count == 0)
        {
            ++_lyricsLineTransitionVersion;
            SetCompactLyricLine(null);
            if (AnimatedLyricsLayer != null) AnimatedLyricsLayer.OpacityMask = null;
            _currentLyrics = null;
            _currentLyricIndex = -1;
            _lyricsProvider = "";
            ApplyLyricsSyncUnreliable(_lyricsSyncUnreliable);
            ResetSpotifyCanvas();
            HideLyricsSearchState(immediate: true);
            if (_isLyricsActive)
                HideLyricsWidget();
            UpdateProgressTimerState();
            return;
        }

        _currentLyrics = lines;
        _currentLyricIndex = -1;
        ApplyLyricsSyncUnreliable(_lyricsSyncUnreliable);
        _lyricsHaveSecondary = _settings.EnableLyricExtraText && lines.Any(l =>
            !string.IsNullOrWhiteSpace(l.Translation) ||
            !string.IsNullOrWhiteSpace(l.Romanization) ||
            !string.IsNullOrWhiteSpace(l.Background));
        UpdateLyricSecondaryText(null);
        _lyricsProvider = provider?.Trim() ?? "";
        string syncKind = DescribeLyricsSyncKind(lines, out double spanEndSec, out int wordedLines);
        int sourceDurationSec = ResolveLyricsDurationSeconds(info);
        double coverage = sourceDurationSec > 0 ? spanEndSec / sourceDurationSec : -1;
        LogLyricsDiag(
            $"SOURCE provider=\"{_lyricsProvider}\" sync={syncKind} lines={lines.Count} worded={wordedLines} span={spanEndSec:F1}s dur={sourceDurationSec}s cov={coverage:F2} extras={(_lyricsHaveSecondary ? 1 : 0)}");
        string applyVideoId = !string.IsNullOrWhiteSpace(info.YouTubeVideoId)
            ? info.YouTubeVideoId.Trim()
            : !string.IsNullOrWhiteSpace(_currentMediaInfo?.YouTubeVideoId)
                ? _currentMediaInfo.YouTubeVideoId.Trim()
                : "track:" + _lyricsTrackKey;
        SyncLyricTimeMapIdentity(applyVideoId);
        if (_syncedTextSource == SyncedTextSource.SpotifyLyrics &&
            applyVideoId.Length > 0 &&
            _cachedAlignSubtitles != null &&
            string.Equals(_cachedAlignSubtitlesVideoId, applyVideoId, StringComparison.Ordinal))
        {
            ApplyCaptionAlignmentFromCache(applyVideoId);
        }

        var thumb = info.Thumbnail ?? _currentMediaInfo?.Thumbnail;
        if (thumb != null)
        {
            AnimateLyricsBlurImageSwitch(thumb);
        }

        // Always call ShowLyricsWidget — it now handles both the first-time and already-active cases,
        // ensuring CalendarWidget is collapsed and LyricsWidget is visible even after races.
        ShowLyricsWidget();

        bool transitionFromSearch =
            _isLyricsSearchVisible && LyricsSearchPanel.Visibility == Visibility.Visible;
        if (!transitionFromSearch)
        {
            HideLyricsSearchState(immediate: true);
        }

        int idx = FindCurrentLyricIndex();
        if (idx >= 0)
        {
            bool fromPlaceholder = LyricsPlaceholderPanel != null &&
                LyricsPlaceholderPanel.Visibility == Visibility.Visible &&
                LyricsPlaceholderPanel.Opacity > 0.05;

            _currentLyricIndex = idx;
            HideLyricsPlaceholder();
            SetCompactLyricLine(_currentLyrics[idx].Text);
            AnimateLyricLine(_currentLyrics[idx].Text, transitionFromSearch, transitionFromPlaceholder: fromPlaceholder);
        }
        else
        {
            SetCompactLyricLine(null);
            string placeholderTitle = !string.IsNullOrWhiteSpace(info.CurrentTrack) ? info.CurrentTrack : "";
            string placeholderArtist = (!string.IsNullOrWhiteSpace(info.CurrentArtist) &&
                MediaPlatformExtensions.ParsePlatform(info.CurrentArtist) is not (MediaPlatform.YouTube or MediaPlatform.Browser))
                ? info.CurrentArtist
                : "";
            ShowLyricsPlaceholder(
                placeholderTitle,
                placeholderArtist,
                _lyricsProvider,
                transitionFromSearch);
        }
        UpdateProgressTimerState();
        if (!_applyingLyricRepair && _syncedTextSource == SyncedTextSource.SpotifyLyrics)
        {
            int repairDurationSec = ResolveLyricsDurationSeconds(info);
            if (VNotch.UI.LyricRepairPolicy.HasPoorSpan(lines, repairDurationSec))
            {
                MediaInfo repairInfo = info;
                int repairGeneration = _lyricsFetchGeneration;
                string repairTrackKey = _lyricsTrackKey;
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (repairGeneration != _lyricsFetchGeneration ||
                        !string.Equals(repairTrackKey, _lyricsTrackKey, StringComparison.Ordinal)) return;
                    TryStartLyricRepair(repairInfo, 0, "poor span coverage", rerunAlignment: false);
                }));
            }
        }
    }

    private void ShowLyricsSearchState(bool isYouTube)
    {
        void ShowState()
        {
            if (_currentMediaInfo?.Thumbnail != null)
            {
                AnimateLyricsBlurImageSwitch(_currentMediaInfo.Thumbnail);
            }

            ShowLyricsWidget();

            string searchText = Loc.Get(isYouTube ? "subtitles.searching" : "lyrics.searching");
            if (_isLyricsSearchVisible && LyricsSearchPanel.Visibility == Visibility.Visible)
            {
                LyricsSearchText.Text = searchText;
                if (_lyricsSearchShimmerStoryboard == null)
                    StartLyricsSearchShimmer();
                return;
            }

            ++_lyricsLineTransitionVersion;
            if (AnimatedLyricsLayer != null) AnimatedLyricsLayer.OpacityMask = null;
            LyricTextA.BeginAnimation(OpacityProperty, null);
            LyricTextB.BeginAnimation(OpacityProperty, null);
            LyricTextA.Opacity = 0;
            LyricTextB.Opacity = 0;
            LyricTextA.Text = "";
            LyricTextB.Text = "";
            _lyricWords.Clear();
            UpdateLyricSecondaryText(null);

            HideLyricsPlaceholder(immediate: true);
            if (LyricsSyncNote != null) LyricsSyncNote.Visibility = Visibility.Collapsed;

            LyricsSearchText.Text = searchText;
            _isLyricsSearchVisible = true;
            int transitionVersion = ++_lyricsSearchTransitionVersion;
            TranslateTransform searchTranslate = GetLyricsSearchTransform();
            LyricsSearchPanel.BeginAnimation(OpacityProperty, null);
            searchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsSearchPanel.Visibility = Visibility.Visible;

            if (AnimationConfig.ReduceMotion)
            {
                LyricsSearchPanel.Opacity = 1;
                searchTranslate.Y = 0;
            }
            else
            {
                LyricsSearchPanel.Opacity = 0;
                searchTranslate.Y = 8;

                var dur = new Duration(TimeSpan.FromMilliseconds(240));
                var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
                var fadeIn = new DoubleAnimation(0, 1, dur) { EasingFunction = easeOut };
                var slideIn = new DoubleAnimation(8, 0, dur) { EasingFunction = easeOut };
                Timeline.SetDesiredFrameRate(fadeIn, AnimationConfig.TargetFps);
                Timeline.SetDesiredFrameRate(slideIn, AnimationConfig.TargetFps);
                fadeIn.Completed += (s, e) =>
                {
                    if (!_isLyricsSearchVisible || transitionVersion != _lyricsSearchTransitionVersion)
                        return;
                    LyricsSearchPanel.BeginAnimation(OpacityProperty, null);
                    LyricsSearchPanel.Opacity = 1;
                };
                slideIn.Completed += (s, e) =>
                {
                    if (!_isLyricsSearchVisible || transitionVersion != _lyricsSearchTransitionVersion)
                        return;
                    searchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                    searchTranslate.Y = 0;
                };
                LyricsSearchPanel.BeginAnimation(OpacityProperty, fadeIn);
                searchTranslate.BeginAnimation(TranslateTransform.YProperty, slideIn);
            }

            StartLyricsSearchShimmer();
        }

        if (Dispatcher.CheckAccess())
            ShowState();
        else
            Dispatcher.Invoke(ShowState);
    }

    private void HideLyricsSearchState(bool immediate = false)
    {
        _isLyricsSearchVisible = false;
        int transitionVersion = ++_lyricsSearchTransitionVersion;
        TranslateTransform searchTranslate = GetLyricsSearchTransform();

        void FinishHide()
        {
            if (_isLyricsSearchVisible || transitionVersion != _lyricsSearchTransitionVersion)
                return;

            StopLyricsSearchShimmer();
            if (LyricsSearchPanel != null)
            {
                LyricsSearchPanel.BeginAnimation(OpacityProperty, null);
                searchTranslate?.BeginAnimation(TranslateTransform.YProperty, null);
                LyricsSearchPanel.Opacity = 0;
                if (searchTranslate != null) searchTranslate.Y = 0;
                LyricsSearchPanel.Visibility = Visibility.Collapsed;
            }
        }

        if (AnimationConfig.ReduceMotion || immediate || LyricsSearchPanel == null || LyricsSearchPanel.Visibility != Visibility.Visible)
        {
            FinishHide();
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(160));
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(LyricsSearchPanel.Opacity, 0, duration)
        {
            EasingFunction = ease
        };
        var slideOut = new DoubleAnimation(searchTranslate.Y, -8, duration)
        {
            EasingFunction = ease
        };
        fadeOut.Completed += (s, e) => FinishHide();
        Timeline.SetDesiredFrameRate(fadeOut, AnimationConfig.TargetFps);
        Timeline.SetDesiredFrameRate(slideOut, AnimationConfig.TargetFps);
        LyricsSearchPanel.BeginAnimation(OpacityProperty, fadeOut);
        searchTranslate.BeginAnimation(TranslateTransform.YProperty, slideOut);
    }

    private TranslateTransform GetLyricsSearchTransform()
    {
        if (LyricsSearchPanel.RenderTransform is TranslateTransform transform)
            return transform;

        var fallback = new TranslateTransform();
        LyricsSearchPanel.RenderTransform = fallback;
        return fallback;
    }

    private static readonly SolidColorBrush ReducedMotionLyricsSearchBrush = CreateFrozenBrush(Color.FromArgb(190, 255, 255, 255));
    private static readonly PropertyPath[] LyricsShimmerStopPaths =
    [
        new PropertyPath("(TextBlock.Foreground).(GradientBrush.GradientStops)[0].(GradientStop.Offset)", Array.Empty<object>()),
        new PropertyPath("(TextBlock.Foreground).(GradientBrush.GradientStops)[1].(GradientStop.Offset)", Array.Empty<object>()),
        new PropertyPath("(TextBlock.Foreground).(GradientBrush.GradientStops)[2].(GradientStop.Offset)", Array.Empty<object>())
    ];

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void StartLyricsSearchShimmer()
    {
        StopLyricsSearchShimmer();

        if (AnimationConfig.ReduceMotion)
        {
            LyricsSearchText.Foreground = ReducedMotionLyricsSearchBrush;
            return;
        }

        var shimmerBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        shimmerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(105, 255, 255, 255), -0.45));
        shimmerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(245, 255, 255, 255), -0.20));
        shimmerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(105, 255, 255, 255), 0.05));
        LyricsSearchText.Foreground = shimmerBrush;

        var duration = TimeSpan.FromMilliseconds(1600);
        var storyboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(storyboard, AnimationConfig.TargetFps);

        AddShimmerAnimation(storyboard, 0, -0.45, 1.05, duration);
        AddShimmerAnimation(storyboard, 1, -0.20, 1.30, duration);
        AddShimmerAnimation(storyboard, 2, 0.05, 1.55, duration);

        _lyricsSearchShimmerStoryboard = storyboard;
        storyboard.Begin(this, true);
    }

    private void AddShimmerAnimation(
        Storyboard storyboard,
        int gradientStopIndex,
        double from,
        double to,
        TimeSpan duration)
    {
        var animation = new DoubleAnimation(from, to, duration);
        Timeline.SetDesiredFrameRate(animation, AnimationConfig.TargetFps);
        Storyboard.SetTarget(animation, LyricsSearchText);
        Storyboard.SetTargetProperty(animation, LyricsShimmerStopPaths[gradientStopIndex]);
        storyboard.Children.Add(animation);
    }

    private void StopLyricsSearchShimmer()
    {
        _lyricsSearchShimmerStoryboard?.Remove(this);
        _lyricsSearchShimmerStoryboard = null;
    }

    private int FindCurrentLyricIndex() => _currentMediaInfo == null ? -1 : FindLyricIndex(GetLyricsPosition());

    private TranslateTransform GetLyricsPlaceholderTransform()
    {
        if (LyricsPlaceholderTranslate != null)
            return LyricsPlaceholderTranslate;

        if (LyricsPlaceholderPanel?.RenderTransform is TranslateTransform transform)
            return transform;

        var fallback = new TranslateTransform();
        if (LyricsPlaceholderPanel != null)
            LyricsPlaceholderPanel.RenderTransform = fallback;
        return fallback;
    }

    private void ShowLyricsPlaceholder(
        string title,
        string artist,
        string provider,
        bool transitionFromSearch = false)
    {
        if (LyricsPlaceholderPanel == null) return;
        UpdateLyricSecondaryText(null);

        // Ensure search panel smoothly fades out when transitioning from search, or collapses immediately otherwise
        HideLyricsSearchState(immediate: !transitionFromSearch);

        bool isAlreadyShowing = _isLyricsPlaceholderActive &&
                                LyricsPlaceholderPanel.Visibility == Visibility.Visible;
        bool isSameTrack = LyricsPlaceholderTitle.Text == title && LyricsPlaceholderArtist.Text == artist;

        if (isAlreadyShowing && isSameTrack)
        {
            _isLyricsPlaceholderActive = true;
            return;
        }

        _isLyricsPlaceholderActive = true;
        int transitionVersion = ++_lyricsPlaceholderTransitionVersion;
        var transform = GetLyricsPlaceholderTransform();

        // 1. If active lyric lines are currently visible (e.g. transitioning into an instrumental gap),
        // gracefully fade and slide them out instead of snapping to 0.
        bool hasActiveLyricA = LyricTextA != null && LyricTextA.Opacity > 0.05;
        bool hasActiveLyricB = LyricTextB != null && LyricTextB.Opacity > 0.05;
        bool hasActiveLyrics = hasActiveLyricA || hasActiveLyricB;

        if (hasActiveLyrics && !AnimationConfig.ReduceMotion)
        {
            int lineVersion = ++_lyricsLineTransitionVersion;
            var lyricEase = new CubicEase { EasingMode = EasingMode.EaseIn };
            var lyricDur = new Duration(TimeSpan.FromMilliseconds(220));

            if (hasActiveLyricA)
            {
                double opacity = LyricTextA!.Opacity;
                double y = LyricTranslateA?.Y ?? 0;
                LyricTextA!.BeginAnimation(OpacityProperty, null);
                LyricTranslateA?.BeginAnimation(TranslateTransform.YProperty, null);
                LyricTextA.Opacity = opacity;
                if (LyricTranslateA != null) LyricTranslateA.Y = y;
                var fadeOutA = new DoubleAnimation(opacity, 0, lyricDur) { EasingFunction = lyricEase };
                var slideOutA = new DoubleAnimation(y, -10, lyricDur) { EasingFunction = lyricEase };
                Timeline.SetDesiredFrameRate(fadeOutA, AnimationConfig.TargetFps);
                Timeline.SetDesiredFrameRate(slideOutA, AnimationConfig.TargetFps);
                fadeOutA.Completed += (s, e) =>
                {
                    if (lineVersion != _lyricsLineTransitionVersion || !_isLyricsPlaceholderActive) return;
                    LyricTextA.BeginAnimation(OpacityProperty, null);
                    LyricTextA.Opacity = 0;
                    LyricTextA.Text = "";
                };
                LyricTextA.BeginAnimation(OpacityProperty, fadeOutA);
                LyricTranslateA?.BeginAnimation(TranslateTransform.YProperty, slideOutA);
            }

            if (hasActiveLyricB)
            {
                double opacity = LyricTextB!.Opacity;
                double y = LyricTranslateB?.Y ?? 0;
                LyricTextB!.BeginAnimation(OpacityProperty, null);
                LyricTranslateB?.BeginAnimation(TranslateTransform.YProperty, null);
                LyricTextB.Opacity = opacity;
                if (LyricTranslateB != null) LyricTranslateB.Y = y;
                var fadeOutB = new DoubleAnimation(opacity, 0, lyricDur) { EasingFunction = lyricEase };
                var slideOutB = new DoubleAnimation(y, -10, lyricDur) { EasingFunction = lyricEase };
                Timeline.SetDesiredFrameRate(fadeOutB, AnimationConfig.TargetFps);
                Timeline.SetDesiredFrameRate(slideOutB, AnimationConfig.TargetFps);
                fadeOutB.Completed += (s, e) =>
                {
                    if (lineVersion != _lyricsLineTransitionVersion || !_isLyricsPlaceholderActive) return;
                    LyricTextB.BeginAnimation(OpacityProperty, null);
                    LyricTextB.Opacity = 0;
                    LyricTextB.Text = "";
                };
                LyricTextB.BeginAnimation(OpacityProperty, fadeOutB);
                LyricTranslateB?.BeginAnimation(TranslateTransform.YProperty, slideOutB);
            }
        }
        else
        {
            if (LyricTextA != null)
            {
                LyricTextA.BeginAnimation(OpacityProperty, null);
                LyricTranslateA?.BeginAnimation(TranslateTransform.YProperty, null);
                LyricTextA.Opacity = 0;
                LyricTextA.Text = "";
            }
            if (LyricTextB != null)
            {
                LyricTextB.BeginAnimation(OpacityProperty, null);
                LyricTranslateB?.BeginAnimation(TranslateTransform.YProperty, null);
                LyricTextB.Opacity = 0;
                LyricTextB.Text = "";
            }
        }

        // 2. Set new content
        ++_lyricsLineTransitionVersion;
        if (AnimatedLyricsLayer != null) AnimatedLyricsLayer.OpacityMask = null;
        LyricsPlaceholderTitle.Text = title;
        LyricsPlaceholderArtist.Text = artist;
        LyricsPlaceholderProvider.Text = string.IsNullOrWhiteSpace(provider)
            ? ""
            : $"Provided by: {provider}";
        LyricsPlaceholderProvider.Visibility = string.IsNullOrWhiteSpace(provider)
            ? Visibility.Collapsed
            : Visibility.Visible;

        LyricsPlaceholderPanel.Visibility = Visibility.Visible;
        LyricsPlaceholderPanel.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);

        if (AnimationConfig.ReduceMotion)
        {
            LyricsPlaceholderPanel.Opacity = 1.0;
            transform.Y = 0;
            return;
        }

        // 3. Coordinate appear animation
        double startY = 6;
        if (transitionFromSearch)
        {
            startY = 10;
        }
        else if (hasActiveLyrics)
        {
            startY = 8;
        }
        LyricsPlaceholderPanel.Opacity = 0;
        transform.Y = startY;

        // A null BeginTime disables a WPF animation instead of starting it immediately.
        TimeSpan delay = TimeSpan.Zero;
        if (transitionFromSearch)
        {
            delay = TimeSpan.FromMilliseconds(70);
        }
        else if (hasActiveLyrics)
        {
            delay = TimeSpan.FromMilliseconds(60);
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(320));
        var easeOut = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };

        var fadeIn = new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = easeOut,
            BeginTime = delay
        };
        var slideIn = new DoubleAnimation(startY, 0, duration)
        {
            EasingFunction = easeOut,
            BeginTime = delay
        };

        fadeIn.Completed += (s, e) =>
        {
            if (!_isLyricsPlaceholderActive || transitionVersion != _lyricsPlaceholderTransitionVersion) return;
            LyricsPlaceholderPanel.BeginAnimation(OpacityProperty, null);
            LyricsPlaceholderPanel.Opacity = 1.0;
        };
        slideIn.Completed += (s, e) =>
        {
            if (!_isLyricsPlaceholderActive || transitionVersion != _lyricsPlaceholderTransitionVersion) return;
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        };

        Timeline.SetDesiredFrameRate(fadeIn, AnimationConfig.TargetFps);
        Timeline.SetDesiredFrameRate(slideIn, AnimationConfig.TargetFps);

        LyricsPlaceholderPanel.BeginAnimation(OpacityProperty, fadeIn);
        transform.BeginAnimation(TranslateTransform.YProperty, slideIn);
    }

    private void HideLyricsPlaceholder(bool immediate = false)
    {
        if (LyricsPlaceholderPanel == null) return;
        _isLyricsPlaceholderActive = false;
        if (LyricsPlaceholderPanel.Visibility == Visibility.Collapsed && LyricsPlaceholderPanel.Opacity < 0.01) return;

        int transitionVersion = ++_lyricsPlaceholderTransitionVersion;
        var transform = GetLyricsPlaceholderTransform();

        void FinishHide()
        {
            if (_isLyricsPlaceholderActive || transitionVersion != _lyricsPlaceholderTransitionVersion) return;
            LyricsPlaceholderPanel.BeginAnimation(OpacityProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsPlaceholderPanel.Opacity = 0;
            transform.Y = 0;
            LyricsPlaceholderPanel.Visibility = Visibility.Collapsed;
        }

        if (AnimationConfig.ReduceMotion || immediate)
        {
            FinishHide();
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(220));
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        double currentOpacity = LyricsPlaceholderPanel.Opacity;
        if (currentOpacity <= 0.01)
        {
            FinishHide();
            return;
        }

        var fadeOut = new DoubleAnimation(currentOpacity, 0, duration)
        {
            EasingFunction = easeIn
        };
        var slideOut = new DoubleAnimation(transform.Y, -8, duration)
        {
            EasingFunction = easeIn
        };

        fadeOut.Completed += (s, e) => FinishHide();

        Timeline.SetDesiredFrameRate(fadeOut, AnimationConfig.TargetFps);
        Timeline.SetDesiredFrameRate(slideOut, AnimationConfig.TargetFps);

        LyricsPlaceholderPanel.BeginAnimation(OpacityProperty, fadeOut);
        transform.BeginAnimation(TranslateTransform.YProperty, slideOut);
    }

    // Show words and line changes slightly after their timestamp so a line does
    // not flip to the next one while the previous line is still being sung.
    private static readonly TimeSpan LyricsVisualDelay = TimeSpan.FromMilliseconds(300);

    private TimeSpan GetLyricsPosition() => GetDelayedLyricsPosition(GetLyricsPlayback().Position);

    private static TimeSpan GetDelayedLyricsPosition(TimeSpan position)
    {
        if (position < TimeSpan.Zero) return position - LyricsVisualDelay;
        TimeSpan delayed = position - LyricsVisualDelay;
        return delayed > TimeSpan.Zero ? delayed : TimeSpan.Zero;
    }

    private string? _lyricClockTrackKey;
    private TimeSpan _lyricClockPos = TimeSpan.Zero;
    private DateTimeOffset _lyricClockAtUtc = DateTimeOffset.MinValue;
    private bool _lyricClockWasPlaying;
    private double? _lyricClockRejectedSec;

    private readonly record struct RawPlayback(
        TimeSpan Position,
        bool Playing,
        bool IsSeeking,
        double PlaybackRate,
        long Epoch);

    private RawPlayback GetRawPlayback()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var frame = MediaPlayback.GetCurrentProgressFrame();
        bool playing = frame.Duration > TimeSpan.Zero
            ? frame.State is ProgressState.Playing or ProgressState.Seeking
            : (_currentMediaInfo?.IsPlaying ?? false);
        bool isSeek = frame.Duration > TimeSpan.Zero && frame.State == ProgressState.Seeking;
        double rate = (_currentMediaInfo?.PlaybackRate ?? 1.0) > 0 ? (_currentMediaInfo?.PlaybackRate ?? 1.0) : 1.0;

        if (!string.Equals(_lyricClockTrackKey, _lyricsTrackKey, StringComparison.Ordinal))
        {
            _lyricClockTrackKey = _lyricsTrackKey;
            _lyricClockPos = frame.Duration > TimeSpan.Zero ? frame.Position : (_currentMediaInfo?.Position ?? TimeSpan.Zero);
            _lyricClockAtUtc = now;
            _lyricClockWasPlaying = playing;
            _lyricClockRejectedSec = null;
            _rawPlaybackLastRate = rate;
            _rawPlaybackEpoch++;
        }
        else if (frame.Duration > TimeSpan.Zero)
        {
            bool stateChanged = playing != _lyricClockWasPlaying;
            bool rateChanged = Math.Abs(rate - _rawPlaybackLastRate) >= 0.01;
            double expectedSec = _lyricClockPos.TotalSeconds +
                (_lyricClockWasPlaying && playing && _lyricClockAtUtc != DateTimeOffset.MinValue
                    ? Math.Clamp((now - _lyricClockAtUtc).TotalSeconds, 0, 600)
                    : 0);
            double frameSec = frame.Position.TotalSeconds;
            double delta = Math.Abs(frameSec - expectedSec);
            bool transientZero = frame.Position < TimeSpan.FromSeconds(1) && _lyricClockPos > TimeSpan.FromSeconds(5);
            bool confirmedJump = _lyricClockRejectedSec.HasValue && Math.Abs(frameSec - _lyricClockRejectedSec.Value) <= 2.0;

            if (isSeek || stateChanged || rateChanged || confirmedJump)
            {
                _rawPlaybackEpoch++;
                _rawPlaybackLastRate = rate;
            }

            if (isSeek || stateChanged || confirmedJump || (delta <= 3.0 && !transientZero))
            {
                if (!transientZero || isSeek)
                {
                    _lyricClockPos = frame.Position;
                    _lyricClockAtUtc = now;
                }
                else if (!playing)
                {
                    _lyricClockAtUtc = now;
                }
                _lyricClockRejectedSec = null;
            }
            else if (!transientZero)
            {
                _lyricClockRejectedSec = frameSec;
            }
        }
        else
        {
            if (Math.Abs(rate - _rawPlaybackLastRate) >= 0.01 || playing != _lyricClockWasPlaying)
            {
                _rawPlaybackEpoch++;
                _rawPlaybackLastRate = rate;
            }
            // No progress frame: media-info position is the only clock.
            _lyricClockPos = _currentMediaInfo?.Position ?? TimeSpan.Zero;
            _lyricClockAtUtc = now;
        }
        _lyricClockWasPlaying = playing;

        TimeSpan position = _lyricClockPos;
        if (playing && _lyricClockAtUtc != DateTimeOffset.MinValue)
        {
            double elapsed = Math.Clamp((now - _lyricClockAtUtc).TotalSeconds, 0, 600);
            position += TimeSpan.FromSeconds(elapsed);
        }
        return new RawPlayback(position, playing, isSeek, rate, _rawPlaybackEpoch);
    }

    private (TimeSpan Position, bool Playing) GetLyricsPlayback()
    {
        RawPlayback raw = GetRawPlayback();
        TimeSpan position = raw.Position;
        if (_syncedTextSource == SyncedTextSource.SpotifyLyrics)
        {
            VNotch.UI.ResolvedTimeMap resolved = _lyricTimeMap.Resolve(raw.PlaybackRate);
            LogMapConflictIfNew(resolved);
            double mapped = resolved.MapRawToLyric(position.TotalSeconds);
            if (mapped >= 0)
            {
                position = TimeSpan.FromSeconds(mapped);
                position += TimeSpan.FromMilliseconds(GetLyricLeadInMs(resolved.Kind, _currentMediaInfo?.SourceAppId));
            }
            else
            {
                // Before the matched studio song starts (for example a long
                // fan-made intro), keep the negative time so no lyric line shows.
                position = TimeSpan.FromSeconds(mapped);
            }
        }
        return (position, raw.Playing);
    }

    private int GetLyricLeadInMs(VNotch.UI.TimeMapKind mapKind, string? sourceAppId)
    {
        // Audio alignment already measured the real audio clock. Do not add
        // vocal anticipation on top of it, or lines run ahead of the song (for
        // example Fame is a Gun on the live official video). Cancel only the
        // visual line delay so lines change on the audible timestamp.
        if (mapKind == VNotch.UI.TimeMapKind.AudioAlign)
        {
            return (int)Math.Round(LyricsVisualDelay.TotalMilliseconds);
        }
        return GetLyricLeadInMs(sourceAppId);
    }

    private int GetLyricLeadInMs(string? sourceAppId)
    {
        if (!string.IsNullOrWhiteSpace(sourceAppId)
            && _settings.LyricsAppLeadInMs != null
            && _settings.LyricsAppLeadInMs.TryGetValue(sourceAppId, out int customMs))
        {
            return Math.Clamp(customMs, -5000, 5000);
        }

        if (!string.IsNullOrWhiteSpace(sourceAppId))
        {
            string app = sourceAppId.ToLowerInvariant();
            if (app.Contains("chrome", StringComparison.Ordinal)
                || app.Contains("msedge", StringComparison.Ordinal)
                || app.Contains("firefox", StringComparison.Ordinal)
                || app.Contains("arc", StringComparison.Ordinal)
                || app.Contains("brave", StringComparison.Ordinal)
                || app.Contains("opera", StringComparison.Ordinal))
            {
                return 550;
            }
        }
        return 700;
    }

    // Peak meter values are volume-scaled. Only near-digital silence counts as an
    // intro gap; quiet music at the start of a track must not look like silence.
    private const float SilentIntroPeakThreshold = 0.001f;

    private static bool IsSilentIntroPeak(float peak) => peak < SilentIntroPeakThreshold;

    private void SampleSilentIntroPeak(double posSec, bool playing)
    {
        if (!string.Equals(_introDetectTrackKey, _lyricsTrackKey, StringComparison.Ordinal))
        {
            _introDetectTrackKey = _lyricsTrackKey;
            _introDetectArmed = !string.IsNullOrEmpty(_lyricsTrackKey) && posSec < 15.0;
            _introSilentFrames = 0;
            _introLoudFrames = 0;
            _introFirstLoudSec = null;
        }
        if (!_introDetectArmed || !playing || _lyricTimeMap.HasCaptionEvidence ||
            _lyricTimeMap.HasAcceptedAudio || posSec >= 150.0)
            return;
        DateTime now = DateTime.UtcNow;
        if ((now - _introLastSampleUtc).TotalMilliseconds < 250)
            return;
        _introLastSampleUtc = now;

        try
        {
            if (_introAudioMeter == null)
            {
                var enumerator = (IMMDeviceEnumeratorLite)new MMDeviceEnumeratorCom();
                enumerator.GetDefaultAudioEndpoint(0, 1, out var device);
                var meterIid = new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064");
                device.Activate(ref meterIid, 23, IntPtr.Zero, out var meterObj);
                _introAudioMeter = (IAudioMeterInformation)meterObj;
            }
            _introAudioMeter.GetPeakValue(out float peak);
            if (IsSilentIntroPeak(peak))
            {
                _introSilentFrames++;
                _introLoudFrames = 0;
                _introFirstLoudSec = null;
            }
            else if (_introSilentFrames >= 4)
            {
                _introFirstLoudSec ??= posSec;
                _introLoudFrames++;
                if (_introLoudFrames >= 2)
                {
                    double detected = _introFirstLoudSec.Value;
                    if (detected > 4.0)
                    {
                        _lyricTimeMap.SetIntroHint(new VNotch.UI.IntroHintEvidence(detected, "WasapiSilence"));
                        LogLyricsDiag($"WASAPI-INTRO track=\"{_lyricsTrackKey}\" offset={detected:F2}s");
                    }
                    _introDetectArmed = false;
                }
            }
            else
            {
                _introDetectArmed = false;
            }
        }
        catch
        {
            _introAudioMeter = null;
            _introDetectArmed = false;
        }
    }

    private async Task FetchSponsorBlockIntroOffsetAsync(string videoId, int generation, string trackKey)
    {
        try
        {
            string url = $"https://sponsor.ajay.app/api/skipSegments?videoID={Uri.EscapeDataString(videoId)}&category=music_offtopic&category=intro";
            string json = await _sponsorBlockHttp.GetStringAsync(url).ConfigureAwait(false);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var segments = new List<(double Start, double End)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("segment", out var seg) || seg.GetArrayLength() < 2) continue;
                segments.Add((seg[0].GetDouble(), seg[1].GetDouble()));
            }
            var skipSegments = VNotch.UI.LyricTimeMap.NormalizeSkipSegments(segments);
            double leadEnd = VNotch.UI.LyricTimeMap.PickIntroEndSec(skipSegments);
            if (leadEnd > 0 || skipSegments.Count > 0)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (generation == _lyricsFetchGeneration && trackKey == _lyricsTrackKey)
                    {
                        _lyricTimeMap.SetIntroHint(new VNotch.UI.IntroHintEvidence(leadEnd, "SponsorBlock", skipSegments));
                        LogLyricsDiag($"SPONSORBLOCK videoId={videoId} hint={leadEnd:F2}s cuts={skipSegments.Count}");
                    }
                });
            }
        }
        catch { }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (generation == _lyricsFetchGeneration && trackKey == _lyricsTrackKey)
                    _introHintProbeVideoId = videoId;
            });
        }
        catch { }

        // Always try captions after SponsorBlock: their line anchors also fix
        // mid-song pauses and drift, and outrank weak intro hints when accepted.
        try
        {
            // Auto-generated captions are usable for timing anchors even when
            // hidden from display; the stricter auto-caption gates apply.
            SubtitleFetchResult? subs = await _youtubeSubtitleService
                .FetchSubtitlesWithMetaAsync(videoId, includeAutoGenerated: true)
                .ConfigureAwait(false);
            if (subs == null || subs.Lines.Count == 0) return;

            for (int attempt = 0; attempt < 100; attempt++)
            {
                bool done = await Dispatcher.InvokeAsync(() =>
                {
                    if (generation != _lyricsFetchGeneration || trackKey != _lyricsTrackKey)
                        return true;
                    _cachedAlignSubtitlesVideoId = videoId;
                    _cachedAlignSubtitles = subs;
                    if (_currentLyrics == null || _currentLyrics.Count == 0)
                        return false;
                    ApplyCaptionAlignmentFromCache(videoId);
                    return true;
                });
                if (done) return;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private void ApplyCaptionAlignmentFromCache(string videoId)
    {
        if (_currentLyrics == null || _currentLyrics.Count == 0 ||
            _cachedAlignSubtitles == null ||
            !string.Equals(_cachedAlignSubtitlesVideoId, videoId, StringComparison.Ordinal))
        {
            return;
        }
        SyncLyricTimeMapIdentity(videoId);
        VNotch.UI.CaptionAlignmentResult result = VNotch.UI.LyricTimeMap.ComputeCaptionAlignment(
            _currentLyrics,
            _cachedAlignSubtitles.Lines,
            _cachedAlignSubtitles.IsAutoGenerated);
        if (result.Evidence == null)
        {
            _lyricTimeMap.SetCaptionEvidence(null);
            LogLyricsDiag(
                $"AUTO-ALIGN videoId={videoId} status=rejected auto={_cachedAlignSubtitles.IsAutoGenerated} reason=\"{result.RejectReason}\" bestShift={result.BestShiftSec:F2}s unique={result.BestUniqueLines}/{result.CheckedLines} cov={result.BestCoverage:F2} mad={result.BestMadSec:F2}s");
            if (result.BestUniqueLines == 0 &&
                result.CheckedLines >= 20 &&
                _cachedAlignSubtitles.Lines.Count >= 10 &&
                _syncedTextSource == SyncedTextSource.SpotifyLyrics &&
                !string.IsNullOrWhiteSpace(_lyricsProvider) &&
                _currentMediaInfo != null)
            {
                _captionMismatchProvider = _lyricsProvider;
                TryStartLyricRepair(_currentMediaInfo, 0, $"caption mismatch 0/{result.CheckedLines}", rerunAlignment: false);
            }
            return;
        }
        _captionMismatchProvider = "";
        _lyricTimeMap.SetCaptionEvidence(result.Evidence);
        string kind = result.Evidence.IsVerifiedIdentity ? "identity" : "anchors";
        LogLyricsDiag(
            $"AUTO-ALIGN videoId={videoId} status=accepted kind={kind} auto={result.Evidence.IsAutoGenerated} shift={result.Evidence.MedianShiftSec:F2}s unique={result.BestUniqueLines}/{result.CheckedLines} cov={result.BestCoverage:F2} mad={result.BestMadSec:F2}s");
        LogMapConflictIfNew(_lyricTimeMap.Resolve(_rawPlaybackLastRate));
    }

    private ReadOnlySpan<long> EnsureLyricTimelineTicks()
    {
        var lines = _currentLyrics;
        if (lines == null || lines.Count == 0)
        {
            _cachedLyricsTimelineRef = null;
            return ReadOnlySpan<long>.Empty;
        }

        if (!ReferenceEquals(_cachedLyricsTimelineRef, lines) || _cachedLyricTimestampsTicks.Length != lines.Count)
        {
            var ticks = new long[lines.Count];
            for (int i = 0; i < lines.Count; i++)
            {
                ticks[i] = lines[i].Time.Ticks;
            }
            _cachedLyricTimestampsTicks = ticks;
            _cachedLyricsTimelineRef = lines;
        }

        return _cachedLyricTimestampsTicks;
    }

    private void UpdateLyricsDisplay()
    {
        if ((!_isLyricsActive && _isExpanded) || _isLyricsSearchVisible || _currentLyrics == null || _currentLyrics.Count == 0)
            return;

        RawPlayback raw = GetRawPlayback();
        var playback = GetLyricsPlayback();
        TimeSpan position = GetDelayedLyricsPosition(playback.Position);
        SampleSilentIntroPeak(raw.Position.TotalSeconds, raw.Playing);
        ReadOnlySpan<long> timestamps = EnsureLyricTimelineTicks();
        bool currentHasWords = _currentLyricIndex >= 0 &&
            _currentLyricIndex < _currentLyrics.Count &&
            _currentLyrics[_currentLyricIndex].Words is { Length: > 0 };
        VNotch.UI.ResolvedTimeMap resolvedMap = _lyricTimeMap.Resolve(raw.PlaybackRate);
        bool hideUnmatched = ShouldHideUnsyncedLyrics(
            _currentMediaInfo?.Duration.TotalSeconds ?? 0,
            CurrentLyricSpanEndSec(),
            resolvedMap.Kind,
            IsCurrentTrackVersionedEdit());
        var eval = M10Native.EvalLyricTimeline(timestamps, position.Ticks, playback.Playing, currentHasWords);
        int newIndex = hideUnmatched ? -1 : eval.ActiveIndex;

        if (!playback.Playing)
            SetCompactLyricLine(null);

        if (newIndex != _currentLyricIndex && newIndex >= 0)
        {
            bool fromPlaceholder = _currentLyricIndex < 0 ||
                (LyricsPlaceholderPanel != null && LyricsPlaceholderPanel.Visibility == Visibility.Visible && LyricsPlaceholderPanel.Opacity > 0.05);

            if (_currentLyricIndex < 0)
                HideLyricsPlaceholder();

            _currentLyricIndex = newIndex;
            string lineText = _currentLyrics[newIndex].Text;
            LogLyricsDiag($"LINE track=\"{_lyricsTrackKey}\" prov=\"{_lyricsProvider}\" pos={position.TotalSeconds:F2}s lineAt={_currentLyrics[newIndex].Time.TotalSeconds:F2}s map={resolvedMap.Source}({resolvedMap.Kind}) text=\"{lineText}\"");
            SetCompactLyricLine(playback.Playing ? lineText : null);
            AnimateLyricLine(lineText, transitionFromSearch: false, transitionFromPlaceholder: fromPlaceholder);
            if (_currentLyrics[newIndex].Words is { Length: > 0 } && !currentHasWords)
            {
                eval = M10Native.EvalLyricTimeline(timestamps, position.Ticks, playback.Playing, hasWordKaraoke: true);
            }
        }
        else if (newIndex < 0)
        {
            SetCompactLyricLine(null);
            _lyricWords.Clear();
            bool wasLyricActive = _currentLyricIndex >= 0;
            _currentLyricIndex = -1;

            // Show track info during instrumental gaps/intro — always use _currentMediaInfo for accurate data.
            string gapTitle = "";
            string gapArtist = "";

            if (_currentMediaInfo != null)
            {
                gapTitle = _currentMediaInfo.CurrentTrack ?? "";

                // Only show artist if it's a real artist name, not a platform identifier
                if (!string.IsNullOrWhiteSpace(_currentMediaInfo.CurrentArtist) &&
                    MediaPlatformExtensions.ParsePlatform(_currentMediaInfo.CurrentArtist) is not (MediaPlatform.YouTube or MediaPlatform.Browser))
                {
                    gapArtist = _currentMediaInfo.CurrentArtist;
                }
            }

            bool isPlaceholderActive = LyricsPlaceholderPanel != null &&
                LyricsPlaceholderPanel.Visibility == Visibility.Visible &&
                LyricsPlaceholderTitle.Text == gapTitle &&
                LyricsPlaceholderArtist.Text == gapArtist;

            if (wasLyricActive || !isPlaceholderActive)
            {
                ShowLyricsPlaceholder(gapTitle, gapArtist, _lyricsProvider);
            }
        }

        _lyricWords.Update(position, playback.Playing);
        if (_lyricsTimer != null)
        {
            double nextMs = eval.NextWakeupMs > 0 ? Math.Clamp(eval.NextWakeupMs, 16.0, 250.0) : 120.0;
            if (Math.Abs(_lyricsTimer.Interval.TotalMilliseconds - nextMs) >= 4.0)
                _lyricsTimer.Interval = TimeSpan.FromMilliseconds(nextMs);
        }
    }

    private int FindLyricIndex(TimeSpan position)
    {
        if (_currentLyrics == null || _currentLyrics.Count == 0) return -1;
        return M10Native.EvalLyricTimeline(
            EnsureLyricTimelineTicks(),
            position.Ticks,
            playing: false,
            hasWordKaraoke: false).ActiveIndex;
    }

    private void AnimateLyricLine(
        string newText,
        bool transitionFromSearch = false,
        bool transitionFromPlaceholder = false)
    {
        if (LyricTextA == null || LyricTextB == null) return;

        HideLyricsSearchState(immediate: !transitionFromSearch);
        if (!transitionFromPlaceholder)
        {
            HideLyricsPlaceholder(immediate: true);
        }

        // Apply edge fade mask only during transitions and remove when settled
        // so resting text rows are not dimmed.
        _lyricsLayerFadeMask ??= AnimatedLyricsLayer.OpacityMask ?? CreateLyricsLayerFadeMask();
        int transitionVersion = ++_lyricsLineTransitionVersion;

        // Track the incoming layer explicitly: a fast next line can arrive before
        // its entrance reaches half opacity.
        bool useA = ReferenceEquals(_activeLyricText, LyricTextA);
        TextBlock outgoing = useA ? LyricTextA : LyricTextB;
        TextBlock incoming = useA ? LyricTextB : LyricTextA;
        TranslateTransform outTransform = useA ? LyricTranslateA : LyricTranslateB;
        TranslateTransform inTransform = useA ? LyricTranslateB : LyricTranslateA;
        _activeLyricText = incoming;

        // Capture the displayed values before removing the previous clocks.
        double outgoingOpacity = outgoing.Opacity;
        double outgoingY = outTransform.Y;

        outgoing.BeginAnimation(OpacityProperty, null);
        outTransform.BeginAnimation(TranslateTransform.YProperty, null);
        incoming.BeginAnimation(OpacityProperty, null);
        inTransform.BeginAnimation(TranslateTransform.YProperty, null);

        double startY = (transitionFromSearch || transitionFromPlaceholder) ? 10 : 14;
        bool hasOutgoingText = !string.IsNullOrWhiteSpace(outgoing.Text);
        outgoing.Opacity = hasOutgoingText ? outgoingOpacity : 0;
        outTransform.Y = outgoingY;
        incoming.Opacity = 0;
        incoming.Text = newText;
        var line = _currentLyrics != null && _currentLyricIndex >= 0 && _currentLyricIndex < _currentLyrics.Count
            ? _currentLyrics[_currentLyricIndex] : new LyricLine(TimeSpan.Zero, newText);
        bool hasWordTiming = line.Words is { Length: > 0 } && line.Text == newText;
        if (hasWordTiming) startY = 6;
        _lyricWords.SetLine(incoming, line.Text == newText ? line : new LyricLine(TimeSpan.Zero, newText));
        UpdateLyricSecondaryText(line.Text == newText ? line : null);
        var playback = GetLyricsPlayback();
        _lyricWords.Update(playback.Position, playback.Playing);
        // WPF arranges the new text before rendering. The entrance delay keeps
        // it invisible during that pass without flushing the entire layout queue.
        // Keep the base position identical to the animation endpoint. The
        // delayed animation supplies startY without changing the resting layout.
        inTransform.Y = 0;

        if (AnimationConfig.ReduceMotion)
        {
            outgoing.Opacity = 0;
            incoming.Opacity = 1;
            outTransform.Y = 0;
            inTransform.Y = 0;
            AnimatedLyricsLayer.OpacityMask = null;
            return;
        }

        AnimatedLyricsLayer.OpacityMask = ShouldApplyLyricsEdgeFadeMask(outgoing, incoming, hasOutgoingText, startY)
            ? _lyricsLayerFadeMask
            : null;

        int fps = VNotch.Services.AnimationConfig.TargetFps;
        var outDur = new Duration(TimeSpan.FromMilliseconds(hasWordTiming ? 180 : 300));
        var inDur = new Duration(TimeSpan.FromMilliseconds(hasWordTiming ? 220 : 450));
        double delayMs = 25;
        if (transitionFromSearch)
        {
            delayMs = 75;
        }
        else if (transitionFromPlaceholder)
        {
            delayMs = 110;
        }
        else if (hasWordTiming)
        {
            delayMs = 0;
        }

        var inDelay = TimeSpan.FromMilliseconds(delayMs);
        var easeOut = _easeExpOut5;
        var easeIn = _easeCubicIn;

        var fadeOut = new DoubleAnimation(outgoingOpacity, 0, outDur) { EasingFunction = easeIn };
        var slideOut = new DoubleAnimation(outgoingY, hasWordTiming ? -6 : -14, outDur) { EasingFunction = easeIn };
        Timeline.SetDesiredFrameRate(fadeOut, fps);
        Timeline.SetDesiredFrameRate(slideOut, fps);

        if (hasOutgoingText)
        {
            outgoing.BeginAnimation(OpacityProperty, fadeOut);
            outTransform.BeginAnimation(TranslateTransform.YProperty, slideOut);
        }

        var fadeIn = new DoubleAnimation(0, 1, inDur)
        {
            EasingFunction = easeOut,
            BeginTime = inDelay,
            FillBehavior = FillBehavior.HoldEnd
        };
        var slideIn = new DoubleAnimation(startY, 0, inDur)
        {
            EasingFunction = easeOut,
            BeginTime = inDelay,
            FillBehavior = FillBehavior.HoldEnd
        };
        fadeIn.Completed += (s, e) =>
        {
            if (transitionVersion != _lyricsLineTransitionVersion) return;

            AnimatedLyricsLayer.OpacityMask = null;
        };
        // Keep the completed clocks at their final values. Detaching them here
        // changes the text's rendering state on the settling frame. The next
        // line transition (or hide) already clears both clocks before reuse.
        Timeline.SetDesiredFrameRate(fadeIn, fps);
        Timeline.SetDesiredFrameRate(slideIn, fps);

        incoming.BeginAnimation(OpacityProperty, fadeIn);
        inTransform.BeginAnimation(TranslateTransform.YProperty, slideIn);
    }

    private static readonly ExponentialEase LyricsFadeOutEaseExp4In = CreateFrozenExponentialEase(4, EasingMode.EaseIn);
    private static readonly ExponentialEase LyricsRevealEaseExp6Out = CreateFrozenExponentialEase(6, EasingMode.EaseOut);

    private bool ShouldApplyLyricsEdgeFadeMask(
        TextBlock outgoing,
        TextBlock incoming,
        bool hasOutgoingText,
        double slideOffset)
    {
        double layerHeight = AnimatedLyricsLayer.ActualHeight;
        double layerWidth = AnimatedLyricsLayer.ActualWidth;
        if (layerHeight <= 0 || layerWidth <= 0)
        {
            return false;
        }

        incoming.Measure(new Size(layerWidth, double.PositiveInfinity));
        double inHeight = Math.Min(incoming.DesiredSize.Height, incoming.MaxHeight);
        double outHeight = hasOutgoingText ? outgoing.ActualHeight : 0;
        double maxTextHeight = Math.Max(inHeight, outHeight);
        double verticalClearance = ((layerHeight - maxTextHeight) * 0.5) - Math.Abs(slideOffset);
        return verticalClearance < 4.0;
    }

    private static LinearGradientBrush CreateLyricsLayerFadeMask()
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0.0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.08));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.92));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
        mask.Freeze();
        return mask;
    }

    private static ExponentialEase CreateFrozenExponentialEase(double exponent, EasingMode mode)
    {
        var ease = new ExponentialEase { Exponent = exponent, EasingMode = mode };
        ease.Freeze();
        return ease;
    }

    private void ResetLyricsWidgetTransforms()
    {
        if (LyricsWidgetTranslate != null)
        {
            LyricsWidgetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsWidgetTranslate.Y = 0;
        }
        if (LyricsWidgetScale != null)
        {
            LyricsWidgetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            LyricsWidgetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            LyricsWidgetScale.ScaleX = 1.0;
            LyricsWidgetScale.ScaleY = 1.0;
        }
    }

    private void ShowLyricsWidget()
    {
        bool alreadyActive = _isLyricsActive;
        _isLyricsActive = true;
        UpdateSpotifyCanvasPresentationContext();

        Dispatcher.Invoke(() =>
        {
            int fps = VNotch.Services.AnimationConfig.TargetFps;
            // Enforce CalendarWidget hidden and LyricsWidget visible to resolve
            // uncommitted visual states during in-flight animations.
            if (CalendarWidget.Visibility != Visibility.Collapsed || CalendarWidget.Opacity > 0.01)
            {
                CalendarWidget.BeginAnimation(OpacityProperty, null);
                if (!alreadyActive)
                {
                    // Animate fade-out when transitioning for the first time
                    var fadeOutCalendar = new DoubleAnimation(CalendarWidget.Opacity, 0, new Duration(TimeSpan.FromMilliseconds(250)))
                    {
                        EasingFunction = LyricsFadeOutEaseExp4In
                    };
                    fadeOutCalendar.Completed += (s, e) =>
                    {
                        if (!_isLyricsActive) return;
                        CalendarWidget.Visibility = Visibility.Collapsed;
                        CalendarWidget.BeginAnimation(OpacityProperty, null);
                    };
                    System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fadeOutCalendar, fps);
                    CalendarWidget.BeginAnimation(OpacityProperty, fadeOutCalendar);
                }
                else
                {
                    // Already active — snap to collapsed immediately so it doesn't show through
                    CalendarWidget.Opacity = 0;
                    CalendarWidget.Visibility = Visibility.Collapsed;
                }
            }

            if (!alreadyActive)
            {
                var fadeOutGreeting = new DoubleAnimation(GreetingSection.Opacity, 0, new Duration(TimeSpan.FromMilliseconds(250)))
                {
                    EasingFunction = LyricsFadeOutEaseExp4In
                };
                fadeOutGreeting.Completed += (s, e) =>
                {
                    if (!_isLyricsActive) return;
                    GreetingSection.Visibility = Visibility.Collapsed;
                    GreetingSection.BeginAnimation(OpacityProperty, null);
                };
                System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fadeOutGreeting, fps);
                GreetingSection.BeginAnimation(OpacityProperty, fadeOutGreeting);
            }

            // Always make LyricsWidget visible
            if (MediaRightColumn != null) MediaRightColumn.Visibility = Visibility.Visible;
            if (LyricsWidget.Visibility != Visibility.Visible || !alreadyActive)
            {
                double startOpacity = LyricsWidget.Visibility == Visibility.Visible ? LyricsWidget.Opacity : 0;
                LyricsWidget.Visibility = Visibility.Visible;

                if (!alreadyActive && !AnimationConfig.ReduceMotion)
                {
                    LyricsWidget.BeginAnimation(OpacityProperty, null);
                    LyricsWidget.Opacity = startOpacity;
                    var dur = new Duration(TimeSpan.FromMilliseconds(420));
                    var fadeIn = new DoubleAnimation(startOpacity, 1, dur) { EasingFunction = LyricsRevealEaseExp6Out };
                    fadeIn.Completed += (s, e) =>
                    {
                        if (!_isLyricsActive) return;
                        LyricsWidget.BeginAnimation(OpacityProperty, null);
                        LyricsWidget.Opacity = 1.0;
                    };
                    System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fadeIn, fps);
                    LyricsWidget.BeginAnimation(OpacityProperty, fadeIn);

                    if (LyricsWidgetTranslate != null && LyricsWidgetScale != null)
                    {
                        LyricsWidgetTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                        LyricsWidgetScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                        LyricsWidgetScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                        LyricsWidgetTranslate.Y = 10;
                        LyricsWidgetScale.ScaleX = 0.96;
                        LyricsWidgetScale.ScaleY = 0.96;

                        var slideIn = new DoubleAnimation(10, 0, dur) { EasingFunction = LyricsRevealEaseExp6Out };
                        var scaleIn = new DoubleAnimation(0.96, 1.0, dur) { EasingFunction = LyricsRevealEaseExp6Out };
                        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(slideIn, fps);
                        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(scaleIn, fps);
                        slideIn.Completed += (s, e) =>
                        {
                            if (!_isLyricsActive) return;
                            ResetLyricsWidgetTransforms();
                        };
                        LyricsWidgetTranslate.BeginAnimation(TranslateTransform.YProperty, slideIn);
                        LyricsWidgetScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleIn);
                        LyricsWidgetScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleIn);
                    }
                }
                else
                {
                    LyricsWidget.BeginAnimation(OpacityProperty, null);
                    LyricsWidget.Opacity = 1.0;
                    ResetLyricsWidgetTransforms();
                }
            }

            UpdateSpotifyCanvasPresentationContext();

            ResumeSpotifyCanvasLifecycle();
            ShowSpotifyCanvasBackgroundIfAvailable();

            FadeInLyricsBlurBackgroundIfActive();
            SyncExpandedMediaWidth(animate: !alreadyActive);
        });
    }

    private void HideLyricsWidget()
    {
        _lyricWords.Clear();
        _subtitleSearchController.Invalidate();
        if (!_isLyricsActive)
        {
            Dispatcher.Invoke(() =>
            {
                ++_lyricsLineTransitionVersion;
                if (AnimatedLyricsLayer != null) AnimatedLyricsLayer.OpacityMask = null;
                HideLyricsBlurBackgroundImmediately();
                if (LyricsSyncNote != null) LyricsSyncNote.Visibility = Visibility.Collapsed;
                SyncExpandedMediaWidth(animate: false);
            });
            return;
        }
        _isLyricsActive = false;
        _isLyricsBlurFadeInProgress = false;
        UpdateSpotifyCanvasPresentationContext();
        _currentLyrics = null;
        _currentLyricIndex = -1;
        _lyricsProvider = "";

        Dispatcher.Invoke(() =>
        {
            ++_lyricsLineTransitionVersion;
            if (AnimatedLyricsLayer != null) AnimatedLyricsLayer.OpacityMask = null;
            int fps = VNotch.Services.AnimationConfig.TargetFps;
            HideLyricsSearchState(immediate: true);
            if (LyricsSyncNote != null) LyricsSyncNote.Visibility = Visibility.Collapsed;

            var fadeOutLyrics = new DoubleAnimation(LyricsWidget.Opacity, 0, new Duration(TimeSpan.FromMilliseconds(300)))
            {
                EasingFunction = LyricsFadeOutEaseExp4In
            };
            fadeOutLyrics.Completed += (s, e) =>
            {
                if (_isLyricsActive) return;

                LyricsWidget.Visibility = Visibility.Collapsed;
                LyricsWidget.BeginAnimation(OpacityProperty, null);
                LyricsWidget.Opacity = 0;

                if (LyricTextA != null) LyricTextA.Text = "";
                if (LyricTextB != null) LyricTextB.Text = "";
                if (LyricsPlaceholderPanel != null)
                {
                    LyricsPlaceholderPanel.Visibility = Visibility.Collapsed;
                    LyricsPlaceholderPanel.BeginAnimation(OpacityProperty, null);
                    LyricsPlaceholderPanel.Opacity = 0;
                }
                if (LyricsSearchPanel != null)
                {
                    LyricsSearchPanel.Visibility = Visibility.Collapsed;
                    LyricsSearchPanel.BeginAnimation(OpacityProperty, null);
                    LyricsSearchPanel.Opacity = 0;
                }
                UpdateSpotifyCanvasPresentationContext();
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fadeOutLyrics, fps);
            LyricsWidget.BeginAnimation(OpacityProperty, fadeOutLyrics);

            // The returning widget must never inherit the lyrics backdrop.
            HideLyricsBlurBackgroundImmediately();
            SyncExpandedMediaWidth(animate: true);

            SuspendSpotifyCanvasLifecycle();

            if (MediaRightColumn != null)
                MediaRightColumn.Visibility = IsNoWidgetMode && !_isLyricsActive ? Visibility.Collapsed : Visibility.Visible;
            CalendarWidget.Visibility = IsNoWidgetMode ? Visibility.Collapsed : Visibility.Visible;
            CalendarWidget.Opacity = 0;
            var fadeInCompanion = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(350)))
            {
                EasingFunction = LyricsRevealEaseExp6Out,
                BeginTime = TimeSpan.FromMilliseconds(150)
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(fadeInCompanion, fps);
            CalendarWidget.BeginAnimation(OpacityProperty, fadeInCompanion);

            if (ShouldShowGreetingSection)
            {
                GreetingSection.Visibility = Visibility.Visible;
                GreetingSection.Opacity = 0;
                GreetingSection.BeginAnimation(OpacityProperty, fadeInCompanion);
            }
            else
            {
                GreetingSection.Visibility = Visibility.Collapsed;
            }
        });
    }

    internal void ToggleOrRetryLyricsFromButton()
    {
        if (_isLyricsActive)
        {
            HideLyricsWidget();
            return;
        }
        if (_currentMediaInfo != null && !string.IsNullOrWhiteSpace(_currentMediaInfo.CurrentTrack))
        {
            FetchLyricsForTrack(_currentMediaInfo, forceRefetch: true).SafeFireAndForget("LYRICS-BTN");
        }
    }

    internal void CheckAndRetryYouTubeSubtitlesOnExpand()
    {
        if (!CanFetchSyncedText || _currentMediaInfo == null) return;
        if (_currentLyrics != null && _currentLyrics.Count > 0) return;
        if (!string.IsNullOrWhiteSpace(_currentMediaInfo.CurrentTrack))
        {
            FetchLyricsForTrack(_currentMediaInfo).SafeFireAndForget("LYRICS-EXPAND");
            return;
        }
        if (!_settings.EnableYouTubeSubtitles || _settings.EnableLocalOnlyMode) return;
        if (!IsCurrentTrackYouTube(_currentMediaInfo)) return;

        FetchSubtitlesForTrack(_currentMediaInfo).SafeFireAndForget("SUBTITLES-EXPAND");
    }

    private static bool IsCurrentTrackYouTube(MediaInfo info)
    {
        return !string.IsNullOrEmpty(info.YouTubeVideoId)
            || info.Platform == MediaPlatform.YouTube
            || (info.CurrentArtist != null && info.CurrentArtist.Contains("YouTube", StringComparison.OrdinalIgnoreCase))
            || MediaPlatformExtensions.ParsePlatform(info.CurrentArtist ?? "") == MediaPlatform.YouTube
            || MediaPlatformExtensions.ParsePlatform(info.MediaSource ?? "") is MediaPlatform.YouTube or MediaPlatform.Browser;
    }

    private static void LogLyricsDiag(string msg)
        => LyricsDiagnosticLog.Append(msg);

    private void ClearLyrics()
    {
        if (!string.IsNullOrEmpty(_lyricsTrackKey))
            LogLyricsDiag($"CLEAR track=\"{_lyricsTrackKey}\"");
        ++_lyricsFetchGeneration;
        SetCompactLyricLine(null);
        _subtitleRequestKey = null;
        ResetAudioAlignment();
        _sponsorBlockVideoId = null;
        _introHintProbeVideoId = "";
        _resolvedSubtitleTrackIdentity = "";
        _lastKnownYouTubeVideoId = "";
        _lyricsTrackKey = "";
        _currentLyrics = null;
        _currentLyricIndex = -1;
        _subtitleFetchFailureCount = 0;
        _lastSubtitleFetchFailureTime = DateTime.MinValue;
        _syncedTextSource = SyncedTextSource.None;
        _lyricsService.Reset();
        _lyricsPrefetchKey = null;
        _youtubeSubtitleService.Reset();
        ResetSpotifyCanvas();
        HideLyricsSearchState(immediate: true);
        HideLyricsWidget();

        void ClearLyricsBlurImages()
        {
            if (LyricsBlurImage != null)
            {
                LyricsBlurImage.BeginAnimation(OpacityProperty, null);
                LyricsBlurImage.Source = null;
            }
            if (LyricsBlurImageNext != null)
            {
                LyricsBlurImageNext.BeginAnimation(OpacityProperty, null);
                LyricsBlurImageNext.Opacity = 0.0;
                LyricsBlurImageNext.Source = null;
            }
        }

        if (Dispatcher.CheckAccess())
            ClearLyricsBlurImages();
        else
            Dispatcher.Invoke(ClearLyricsBlurImages);
    }
}
