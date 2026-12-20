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
    private TimeSpan _lyricIntroOffset = TimeSpan.Zero;
    private List<(double LyricSec, double CaptionSec)>? _captionAnchors;
    private double _audioAlignSpeed = 1.0;
    private double _audioAlignIntercept;
    private double _audioAlignPlaybackRate = 1.0;
    private string _audioAlignTrackKey = "";
    private string _audioAlignStartedKey = "";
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
    private bool CanFetchSyncedText => !_cleanedUp &&
        !_isTimerView && !_isAudioView && !_isSecondaryView && !_isCameraView && !_isAiUsageView;
    private bool _hasCompactLyricLine;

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
                    // normal height, hit testing and the wider lyric pill together.
                    ApplyFullscreenPresentation();
                }
                else
                {
                    _collapsedWidth = GetCollapsedWidth();
                    var anim = new DoubleAnimation(_collapsedWidth, TimeSpan.FromMilliseconds(320))
                    {
                        EasingFunction = _easeExpOut6
                    };
                    System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(anim, VNotch.Services.AnimationConfig.TargetFps);
                    NotchBorder.BeginAnimation(WidthProperty, anim);
                }
            }
        }
    }

    private static readonly string[] VersionKeywords =
    [
        "remix", "live", "acoustic", "slowed", "reverb", "sped up", "nightcore",
        "instrumental", "radio edit", "clean", "explicit", "extended", "remaster", "version",
        "spanish", "español", "japanese", "korean", "french", "portuguese"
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
        s.Trim(' ', '\t', '\r', '\n', '-', '|', '[', ']', '(', ')');

    private static (string BaseTrack, string VersionedTrack, string Artist) ExtractGlobalTrackAndArtist(
        string? rawTitle, string? rawArtist)
    {
        string title = (rawTitle ?? string.Empty).Trim();
        string artist = (rawArtist ?? string.Empty).Trim();

        int sep = title.IndexOf(" - ", StringComparison.Ordinal);
        int sepLen = 3;
        if (sep <= 0)
        {
            sep = title.IndexOf("- ", StringComparison.Ordinal);
            sepLen = 2;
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
        int dur = info.Duration > TimeSpan.Zero ? (int)info.Duration.TotalSeconds : 0;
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

    private async Task FetchLyricsForTrack(MediaInfo info)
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

        if (trackKey == _lyricsTrackKey && (_currentLyrics != null && _currentLyrics.Count > 0 || !_isLyricsActive)) return;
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

        int durationSec = info.Duration > TimeSpan.Zero ? (int)info.Duration.TotalSeconds : 0;

        LyricsResult? presented = null;
        bool IsActiveTrackScope() => generation == _lyricsFetchGeneration && trackKey == _lyricsTrackKey &&
            _settings.EnableSpotifyLyrics && _settings.EnableOnlineLyrics && !_settings.EnableLocalOnlyMode;
        bool IsCurrentRequest() => IsActiveTrackScope() && CanFetchSyncedText;
        void PresentAvailable(LyricsResult result)
        {
            if (!IsCurrentRequest() || ReferenceEquals(presented, result)) return;
            // A queued line preview must never replace a completed word result.
            if (presented != null && HasWordSyncedLines(presented.Lines) && !HasWordSyncedLines(result.Lines)) return;
            if (presented != null && !HasWordSyncedLines(result.Lines) && string.Equals(presented.Provider, result.Provider, StringComparison.Ordinal)) return;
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

        if (lyrics != null) PresentAvailable(lyrics);
        else if (presented == null)
        {
            if (IsCurrentTrackYouTube(info) && !string.IsNullOrEmpty(info.YouTubeVideoId))
                await FetchSubtitlesForTrack(info);
            else
                ApplySyncedLines(null, info);
        }
    }

    private void EnsureVideoIntroAlignment(MediaInfo info)
    {
        if (_syncedTextSource != SyncedTextSource.SpotifyLyrics) return;
        if (!_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode) return;
        string videoId = info.YouTubeVideoId?.Trim() ?? "";
        if (videoId.Length == 0 || string.IsNullOrEmpty(_lyricsTrackKey)) return;
        StartAudioAlignmentIfNeeded(info, videoId);
        if (string.Equals(_sponsorBlockVideoId, videoId, StringComparison.Ordinal)) return;

        _sponsorBlockVideoId = videoId;
        _lyricIntroOffset = TimeSpan.Zero;
        _captionAnchors = null;
        _ = FetchSponsorBlockIntroOffsetAsync(videoId, _lyricsFetchGeneration, _lyricsTrackKey);
    }

    private void ResetAudioAlignment()
    {
        _audioAlignSpeed = 1.0;
        _audioAlignIntercept = 0.0;
        _audioAlignPlaybackRate = 1.0;
        _audioAlignTrackKey = "";
        _audioAlignStartedKey = "";
    }

    private void StartAudioAlignmentIfNeeded(MediaInfo info, string videoId)
    {
        if (_syncedTextSource != SyncedTextSource.SpotifyLyrics) return;
        if (!_settings.EnableSpotifyLyrics || !_settings.EnableOnlineLyrics || _settings.EnableLocalOnlyMode) return;
        string trackKey = _lyricsTrackKey;
        if (string.IsNullOrEmpty(trackKey)) return;
        string startedKey = videoId + "|" + trackKey;
        if (string.Equals(_audioAlignStartedKey, startedKey, StringComparison.Ordinal)) return;
        var (_, cleanTrack, cleanArtist) = ExtractGlobalTrackAndArtist(info.CurrentTrack, info.CurrentArtist);
        if (string.IsNullOrWhiteSpace(cleanTrack)) return;
        _audioAlignStartedKey = startedKey;
        int durationSec = info.Duration > TimeSpan.Zero ? (int)info.Duration.TotalSeconds : 0;
        double playbackPos = Math.Max(0.0, GetLyricsPlayback().Position.TotalSeconds);
        double playbackRate = info.PlaybackRate > 0 ? info.PlaybackRate : 1.0;
        int generation = _lyricsFetchGeneration;
        _ = RunAudioAlignmentAsync(videoId, trackKey, cleanTrack, cleanArtist, durationSec, playbackPos, playbackRate, generation);
    }

    private async Task RunAudioAlignmentAsync(
        string videoId,
        string trackKey,
        string track,
        string artist,
        int durationSec,
        double playbackPos,
        double playbackRate,
        int generation)
    {
        try
        {
            AudioAlignOutcome? outcome = await _lyricsService.StartAudioAlignAsync(
                videoId, trackKey, track, artist, durationSec, playbackPos);
            if (outcome == null)
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} skipped");
                return;
            }
            if (generation != _lyricsFetchGeneration ||
                !string.Equals(trackKey, _lyricsTrackKey, StringComparison.Ordinal))
            {
                return;
            }
            if (!outcome.Ok)
            {
                LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} failed reason=\"{outcome.Reason}\"");
                return;
            }
            _audioAlignTrackKey = trackKey;
            _audioAlignSpeed = outcome.Speed;
            _audioAlignIntercept = outcome.Intercept;
            _audioAlignPlaybackRate = playbackRate;
            LogLyricsDiag(
                $"AUDIO-ALIGN videoId={videoId} speed={outcome.Speed:F5} shift={outcome.ShiftSec:F2}s intercept={outcome.Intercept:F2}s conf={outcome.Confidence:F2} pos={outcome.PlaybackPositionSec:F2}s");
        }
        catch (Exception ex)
        {
            LogLyricsDiag($"AUDIO-ALIGN videoId={videoId} error=\"{ex.Message}\"");
        }
    }

    private static bool HasWordSyncedLines(System.Collections.Generic.IReadOnlyList<LyricLine> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Words is { Length: > 0 }) return true;
        }
        return false;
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
            ResetSpotifyCanvas();
            HideLyricsSearchState(immediate: true);
            if (_isLyricsActive)
                HideLyricsWidget();
            UpdateProgressTimerState();
            return;
        }

        _currentLyrics = lines;
        _currentLyricIndex = -1;
        _lyricsProvider = provider?.Trim() ?? "";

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

            HideLyricsPlaceholder(immediate: true);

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
        TimeSpan delayed = position - LyricsVisualDelay;
        return delayed > TimeSpan.Zero ? delayed : TimeSpan.Zero;
    }

    private string? _lyricClockTrackKey;
    private TimeSpan _lyricClockPos = TimeSpan.Zero;
    private DateTimeOffset _lyricClockAtUtc = DateTimeOffset.MinValue;
    private bool _lyricClockWasPlaying;
    private double? _lyricClockRejectedSec;

    private (TimeSpan Position, bool Playing) GetLyricsPlayback()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var frame = MediaPlayback.GetCurrentProgressFrame();
        bool playing = frame.Duration > TimeSpan.Zero
            ? frame.State is ProgressState.Playing or ProgressState.Seeking
            : (_currentMediaInfo?.IsPlaying ?? false);

        if (!string.Equals(_lyricClockTrackKey, _lyricsTrackKey, StringComparison.Ordinal))
        {
            _lyricClockTrackKey = _lyricsTrackKey;
            _lyricClockPos = frame.Duration > TimeSpan.Zero ? frame.Position : (_currentMediaInfo?.Position ?? TimeSpan.Zero);
            _lyricClockAtUtc = now;
            _lyricClockWasPlaying = playing;
            _lyricClockRejectedSec = null;
        }
        else if (frame.Duration > TimeSpan.Zero)
        {
            bool stateChanged = playing != _lyricClockWasPlaying;
            double expectedSec = _lyricClockPos.TotalSeconds +
                (_lyricClockWasPlaying && playing && _lyricClockAtUtc != DateTimeOffset.MinValue
                    ? Math.Clamp((now - _lyricClockAtUtc).TotalSeconds, 0, 600)
                    : 0);
            double frameSec = frame.Position.TotalSeconds;
            double delta = Math.Abs(frameSec - expectedSec);
            bool isSeek = frame.State == ProgressState.Seeking;
            bool transientZero = frame.Position < TimeSpan.FromSeconds(1) && _lyricClockPos > TimeSpan.FromSeconds(5);
            bool confirmedJump = _lyricClockRejectedSec.HasValue && Math.Abs(frameSec - _lyricClockRejectedSec.Value) <= 2.0;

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

        if (_syncedTextSource == SyncedTextSource.SpotifyLyrics)
        {
            position += TimeSpan.FromMilliseconds(GetLyricLeadInMs(_currentMediaInfo?.SourceAppId));
            var anchors = _captionAnchors;
            if (anchors != null && anchors.Count >= 2)
            {
                double mapped = MapCaptionPosition(position.TotalSeconds, anchors);
                position = mapped > 0 ? TimeSpan.FromSeconds(mapped) : TimeSpan.Zero;
            }
            else if (string.Equals(_audioAlignTrackKey, _lyricsTrackKey, StringComparison.Ordinal) &&
                     Math.Abs((_currentMediaInfo?.PlaybackRate ?? 1.0) - _audioAlignPlaybackRate) < 0.01)
            {
                double mapped = _audioAlignSpeed * position.TotalSeconds + _audioAlignIntercept;
                position = mapped > 0 ? TimeSpan.FromSeconds(mapped) : TimeSpan.Zero;
            }
            else if (_lyricIntroOffset > TimeSpan.Zero)
            {
                position = position > _lyricIntroOffset ? position - _lyricIntroOffset : TimeSpan.Zero;
            }
        }
        return (position, playing);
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
        if (!_introDetectArmed || !playing || _lyricIntroOffset > TimeSpan.Zero || _captionAnchors != null || posSec >= 150.0)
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
            if (peak < 0.015f)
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
                        _lyricIntroOffset = TimeSpan.FromSeconds(detected);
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
            double leadEnd = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("segment", out var seg) || seg.GetArrayLength() < 2) continue;
                double s = seg[0].GetDouble();
                double e = seg[1].GetDouble();
                if (s <= 3.0 && e > 4.0 && e < 120.0 && e - s > leadEnd)
                    leadEnd = e - s;
            }
            if (leadEnd > 0)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (generation == _lyricsFetchGeneration && trackKey == _lyricsTrackKey)
                    {
                        _lyricIntroOffset = TimeSpan.FromSeconds(leadEnd);
                        _captionAnchors = null;
                    }
                });
            }
        }
        catch { }

        // Always try captions after SponsorBlock: their line anchors also fix
        // mid-song pauses and drift, and override the fixed intro shift when they match.
        // Lyrics may still be loading here, so wait briefly for the first line.
        try
        {
            var subs = await _youtubeSubtitleService.FetchSubtitlesAsync(videoId).ConfigureAwait(false);
            if (subs == null || subs.Count == 0) return;

            for (int attempt = 0; attempt < 100; attempt++)
            {
                bool done = await Dispatcher.InvokeAsync(() =>
                {
                    if (generation != _lyricsFetchGeneration || trackKey != _lyricsTrackKey)
                        return true;
                    if (_currentLyrics == null || _currentLyrics.Count == 0)
                        return false;
                    var anchors = ComputeCaptionAnchors(_currentLyrics, subs);
                    if (anchors == null || anchors.Count < 2)
                        return true;
                    ApplyCaptionAlignment(anchors, videoId);
                    return true;
                });
                if (done) return;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private static string[] NormalizeLyricWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var sb = new System.Text.StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                pendingSpace = false;
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                pendingSpace = true;
            }
        }
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    // Aligns provider lyrics to a video that has a non-music intro. It only
    // trusts a shift when several lyric lines start at matching caption lines.
    private static double ComputeCaptionIntroOffset(
        IReadOnlyList<LyricLine> lyrics,
        IReadOnlyList<LyricLine> captions)
    {
        if (lyrics.Count == 0 || captions.Count == 0) return 0;
        var captionRows = new List<(string[] Words, double Time)>(captions.Count);
        for (int i = 0; i < captions.Count; i++)
        {
            string t = captions[i].Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(t) || (t.StartsWith('[') && t.EndsWith(']'))) continue;
            string[] words = NormalizeLyricWords(t);
            if (words.Length > 0) captionRows.Add((words, captions[i].Time.TotalSeconds));
        }
        if (captionRows.Count == 0) return 0;

        var diffs = new List<double>();
        int captionIndex = 0;
        int checkedLines = 0;
        for (int i = 0; i < lyrics.Count && checkedLines < 24; i++)
        {
            string[] lyricWords = NormalizeLyricWords(lyrics[i].Text);
            if (lyricWords.Length < 2) continue;
            checkedLines++;
            int needed = Math.Min(3, lyricWords.Length);
            int searchEnd = Math.Min(captionRows.Count, captionIndex + 24);
            for (int c = captionIndex; c < searchEnd; c++)
            {
                string[] capWords = captionRows[c].Words;
                if (capWords.Length < needed) continue;
                bool matches = true;
                for (int k = 0; k < needed; k++)
                {
                    if (!string.Equals(lyricWords[k], capWords[k], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }
                if (!matches) continue;
                double diff = captionRows[c].Time - lyrics[i].Time.TotalSeconds;
                if (diff >= -90.0 && diff <= 90.0) diffs.Add(diff);
                captionIndex = c + 1;
                break;
            }
        }
        if (diffs.Count < 2) return 0;
        diffs.Sort();
        double median = diffs[diffs.Count / 2];
        if (median < 2.0 || median > 90.0) return 0;
        int consistent = 0;
        foreach (double diff in diffs)
            if (Math.Abs(diff - median) <= 2.0) consistent++;
        return consistent >= 2 ? median : 0;
    }

    private static double MedianCaptionShift(IReadOnlyList<(double LyricSec, double CaptionSec, double Shift)> run)
    {
        var shifts = new double[run.Count];
        for (int i = 0; i < run.Count; i++) shifts[i] = run[i].Shift;
        Array.Sort(shifts);
        return shifts[shifts.Length / 2];
    }

    // Matches lyric lines to video captions in order. Instead of one fixed intro
    // shift, keeps every line whose neighbours agree on the same shift, so a
    // pause or cut later in a music video is corrected at the line where it happens.
    private static List<(double LyricSec, double CaptionSec)>? ComputeCaptionAnchors(
        IReadOnlyList<LyricLine> lyrics,
        IReadOnlyList<LyricLine> captions)
    {
        if (lyrics.Count == 0 || captions.Count == 0) return null;
        var captionRows = new List<(string[] Words, double Time)>(captions.Count);
        for (int i = 0; i < captions.Count; i++)
        {
            string t = captions[i].Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(t) || (t.StartsWith('[') && t.EndsWith(']'))) continue;
            string[] words = NormalizeLyricWords(t);
            if (words.Length > 0) captionRows.Add((words, captions[i].Time.TotalSeconds));
        }
        if (captionRows.Count == 0) return null;

        var matches = new List<(double LyricSec, double CaptionSec, double Shift)>();
        int captionIndex = 0;
        int checkedLines = 0;
        for (int i = 0; i < lyrics.Count && checkedLines < 64; i++)
        {
            string[] lyricWords = NormalizeLyricWords(lyrics[i].Text);
            if (lyricWords.Length < 2) continue;
            checkedLines++;
            int needed = Math.Min(3, lyricWords.Length);
            int searchEnd = Math.Min(captionRows.Count, captionIndex + 40);
            for (int c = captionIndex; c < searchEnd; c++)
            {
                string[] capWords = captionRows[c].Words;
                if (capWords.Length < needed) continue;
                bool matchesLine = true;
                for (int k = 0; k < needed; k++)
                {
                    if (!string.Equals(lyricWords[k], capWords[k], StringComparison.Ordinal))
                    {
                        matchesLine = false;
                        break;
                    }
                }
                if (!matchesLine) continue;
                double lyricSec = lyrics[i].Time.TotalSeconds;
                double captionSec = captionRows[c].Time;
                double shift = captionSec - lyricSec;
                if (shift >= -90.0 && shift <= 90.0)
                    matches.Add((lyricSec, captionSec, shift));
                captionIndex = c + 1;
                break;
            }
        }
        if (matches.Count < 2) return null;

        var runs = new List<List<(double LyricSec, double CaptionSec, double Shift)>>();
        foreach (var m in matches)
        {
            if (runs.Count > 0)
            {
                var run = runs[^1];
                if (Math.Abs(m.Shift - MedianCaptionShift(run)) <= 1.5)
                {
                    run.Add(m);
                    continue;
                }
            }
            runs.Add(new List<(double LyricSec, double CaptionSec, double Shift)> { m });
        }

        var anchors = new List<(double LyricSec, double CaptionSec)>();
        double lastShift = 0;
        bool haveShift = false;
        double lastLyricSec = -1;
        double lastCaptionSec = -1;
        foreach (var run in runs)
        {
            if (run.Count < 2) continue;
            double shift = MedianCaptionShift(run);
            if (!haveShift)
            {
                if (Math.Abs(shift) < 0.4 || Math.Abs(shift) > 90.0) continue;
            }
            else
            {
                if (Math.Abs(shift) > 90.0) continue;
                // A sudden jump needs more agreement than a gradual drift.
                if (Math.Abs(shift - lastShift) > 2.5 && run.Count < 3) continue;
            }
            foreach (var m in run)
            {
                if (m.LyricSec <= lastLyricSec || m.CaptionSec <= lastCaptionSec) continue;
                anchors.Add((m.LyricSec, m.CaptionSec));
                lastLyricSec = m.LyricSec;
                lastCaptionSec = m.CaptionSec;
            }
            lastShift = shift;
            haveShift = true;
        }
        return anchors.Count >= 2 ? anchors : null;
    }

    private void ApplyCaptionAlignment(List<(double LyricSec, double CaptionSec)> anchors, string videoId)
    {
        _captionAnchors = anchors;
        double firstShift = anchors[0].CaptionSec - anchors[0].LyricSec;
        _lyricIntroOffset = firstShift > 0 ? TimeSpan.FromSeconds(firstShift) : TimeSpan.Zero;
        double lastShift = anchors[^1].CaptionSec - anchors[^1].LyricSec;
        LogLyricsDiag($"AUTO-ALIGN videoId={videoId} anchors={anchors.Count} first={firstShift:F2}s last={lastShift:F2}s");
    }

    // Maps video playback time onto the lyric source's timeline. Shifts are
    // interpolated between anchors so gradual speed drift is also followed.
    private static double MapCaptionPosition(
        double positionSec,
        IReadOnlyList<(double LyricSec, double CaptionSec)> anchors)
    {
        if (anchors.Count == 0) return positionSec;
        static double ShiftAt(IReadOnlyList<(double LyricSec, double CaptionSec)> a, int index) =>
            a[index].CaptionSec - a[index].LyricSec;
        if (positionSec <= anchors[0].CaptionSec)
            return positionSec - ShiftAt(anchors, 0);
        for (int i = 1; i < anchors.Count; i++)
        {
            if (positionSec <= anchors[i].CaptionSec)
            {
                double c0 = anchors[i - 1].CaptionSec;
                double c1 = anchors[i].CaptionSec;
                double s0 = ShiftAt(anchors, i - 1);
                double s1 = ShiftAt(anchors, i);
                double shift = s0;
                if (c1 > c0)
                {
                    double t = Math.Clamp((positionSec - c0) / (c1 - c0), 0, 1);
                    shift = s0 + ((s1 - s0) * t);
                }
                return positionSec - shift;
            }
        }
        return positionSec - ShiftAt(anchors, anchors.Count - 1);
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

        var playback = GetLyricsPlayback();
        TimeSpan position = GetDelayedLyricsPosition(playback.Position);
        SampleSilentIntroPeak(position.TotalSeconds, playback.Playing);
        ReadOnlySpan<long> timestamps = EnsureLyricTimelineTicks();
        bool currentHasWords = _currentLyricIndex >= 0 &&
            _currentLyricIndex < _currentLyrics.Count &&
            _currentLyrics[_currentLyricIndex].Words is { Length: > 0 };
        var eval = M10Native.EvalLyricTimeline(timestamps, position.Ticks, playback.Playing, currentHasWords);
        int newIndex = eval.ActiveIndex;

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
            LogLyricsDiag($"LINE track=\"{_lyricsTrackKey}\" prov=\"{_lyricsProvider}\" pos={position.TotalSeconds:F2}s lineAt={_currentLyrics[newIndex].Time.TotalSeconds:F2}s intro={_lyricIntroOffset.TotalSeconds:F2}s text=\"{lineText}\"");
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
            _lyricsTrackKey = "";
            FetchLyricsForTrack(_currentMediaInfo).SafeFireAndForget("LYRICS-BTN");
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
    {
        try
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "V-Notch");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "lyrics-diag.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
        }
        catch { }
    }

    private void ClearLyrics()
    {
        ++_lyricsFetchGeneration;
        SetCompactLyricLine(null);
        _subtitleRequestKey = null;
        _lyricIntroOffset = TimeSpan.Zero;
        _captionAnchors = null;
        ResetAudioAlignment();
        _sponsorBlockVideoId = null;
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
