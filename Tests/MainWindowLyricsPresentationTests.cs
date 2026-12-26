using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Extensions.DependencyInjection;
using VNotch.Interop;
using VNotch.Models;
using VNotch.Services;
using VNotch.Tests.Fakes;
using Xunit;

namespace VNotch.Tests;

[Collection("Localization")]
public sealed class MainWindowLyricsPresentationTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData("StartTitleShimmer", "StopTitleShimmer", "_titleShimmerStoryboard")]
    [InlineData("StartLyricsSearchShimmer", "StopLyricsSearchShimmer", "_lyricsSearchShimmerStoryboard")]
    public void StoppingShimmerRemovesItsStoryboardFromTheWindow(string start, string stop, string field) =>
        SharedStaTestRunner.Run(() =>
        {
            using var fixture = CreateFixture();
            var window = fixture.Window;
            bool previous = AnimationConfig.ReduceMotion;
            try
            {
                AnimationConfig.SetReduceMotion(false);
                window.ShellState.IsNotchVisible = true;
                Field<VNotch.Controllers.NotchTransitionCoordinator>(window, "_transitionCoordinator")
                    .ForceState(NotchView.Media, NotchShapeState.Expanded, "shimmer storyboard lifecycle test");
                Invoke(window, start);
                var storyboard = Field<Storyboard>(window, field);
                _ = storyboard.GetCurrentState(window);
                Invoke(window, stop);
                Assert.Throws<InvalidOperationException>(() => storyboard.GetCurrentState(window));
            }
            finally { AnimationConfig.SetReduceMotion(previous); }
        });

    [Fact]
    public void LyricsDurationPrefersCurrentTrackMetadataOverPreviousTrackProgressFrame()
    {
        var info = new MediaInfo { Duration = TimeSpan.FromSeconds(192) };
        Assert.Equal(192, MainWindow.ResolveLyricsDurationSeconds(info));

        // Without current metadata the fetch must wait for the real length. A
        // progress frame can only hold the previous track's length.
        var noMetadata = new MediaInfo { Duration = TimeSpan.Zero };
        Assert.Equal(0, MainWindow.ResolveLyricsDurationSeconds(noMetadata));
    }

    [Fact]
    public void StalePreviousTrackDurationWaitsForFreshTimeline()
    {
        // Drag Path right after No Pole ended: old length 188 s at the old end.
        Assert.True(MainWindow.IsDurationAwaitingFreshTimeline(
            TimeSpan.FromSeconds(188), TimeSpan.FromSeconds(188), TimeSpan.FromSeconds(187.66)));
        // Old snapshot length while the new video timeline already shows.
        Assert.True(MainWindow.IsDurationAwaitingFreshTimeline(
            TimeSpan.FromSeconds(188), TimeSpan.FromSeconds(265.28), TimeSpan.FromSeconds(3)));
        Assert.False(MainWindow.IsDurationAwaitingFreshTimeline(
            TimeSpan.FromSeconds(265.28), TimeSpan.FromSeconds(265.28), TimeSpan.FromSeconds(3)));
        Assert.False(MainWindow.IsDurationAwaitingFreshTimeline(
            TimeSpan.FromSeconds(188), TimeSpan.Zero, TimeSpan.Zero));
    }

    [Fact]
    public void AlternateIntroTitleKeepsBracketsAndFallsBackToBaseTrack()
    {
        MethodInfo method = typeof(MainWindow).GetMethod(
            "ExtractGlobalTrackAndArtist",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var parsed = ((string BaseTrack, string VersionedTrack, string Artist))method.Invoke(
            null,
            new object?[] { "Kanye West - Flashing Lights (Alternate Intro)", "Kanye West" })!;
        Assert.Equal("Flashing Lights", parsed.BaseTrack);
        Assert.Equal("Flashing Lights (Alternate Intro)", parsed.VersionedTrack);
        Assert.Equal("Kanye West", parsed.Artist);
    }

    [Fact]
    public void AudioAlignmentSkipsOnlyNearTheTrackEnd()
    {
        Assert.True(MainWindow.IsNearTrackEndForAudioAlign(187.66, 188));
        // Resume past 110 s on a 265 s video is allowed now.
        Assert.False(MainWindow.IsNearTrackEndForAudioAlign(120, 265));
        Assert.False(MainWindow.IsNearTrackEndForAudioAlign(240, 265));
        Assert.True(MainWindow.IsNearTrackEndForAudioAlign(245, 265));
        Assert.False(MainWindow.IsNearTrackEndForAudioAlign(50, 0));
    }

    [Fact]
    public void AudioAlignmentRetryDelaySpreadsAttemptsAcrossLongEdits()
    {
        // Short video: keep the 8 s minimum delay.
        Assert.Equal(8.0, MainWindow.NextAudioAlignRetryDelay(341, 30, 1, 10).TotalSeconds, 1);
        // Longer edit: wait longer between captures so attempts span the track.
        Assert.InRange(MainWindow.NextAudioAlignRetryDelay(600, 30, 1, 10).TotalSeconds, 30.0, 40.0);
        Assert.Equal(20.0, MainWindow.NextAudioAlignRetryDelay(0, 30, 1, 10).TotalSeconds, 1);
    }

    [Fact]
    public void FailedAlignmentHidesLyricsThatDoNotFitTheEdit()
    {
        Assert.True(MainWindow.ShouldHideUnsyncedLyrics(341, 220, VNotch.UI.TimeMapKind.None));
        Assert.False(MainWindow.ShouldHideUnsyncedLyrics(341, 220, VNotch.UI.TimeMapKind.AudioAlign));
        Assert.False(MainWindow.ShouldHideUnsyncedLyrics(240, 220, VNotch.UI.TimeMapKind.None));
        // Alternate-version edits stay hidden until alignment, even when the
        // provider stretches its line times to fit the video length.
        Assert.True(MainWindow.ShouldHideUnsyncedLyrics(341, 301, VNotch.UI.TimeMapKind.None, versionedEdit: true));
        Assert.False(MainWindow.ShouldHideUnsyncedLyrics(341, 301, VNotch.UI.TimeMapKind.AudioAlign, versionedEdit: true));
        Assert.True(MainWindow.IsVersionedLyricEdit("Kanye West - Flashing Lights (Alternate Intro)", "Kanye West"));
        Assert.False(MainWindow.IsVersionedLyricEdit("Faouzia - PORCELAIN (Official Music Video)", "Faouzia"));
    }

    [Fact]
    public void LyricsUseThePlaybackClockWhenMetadataIsStaleOrStillSaysPlaying() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        Set(window, "_currentMediaInfo", new MediaInfo
        {
            Position = TimeSpan.FromSeconds(5),
            Duration = TimeSpan.FromMinutes(3),
            IsPlaying = true,
            LastUpdated = DateTimeOffset.UtcNow.AddSeconds(-20)
        });
        var engine = window.MediaPlayback.Progress;
        engine.OnMediaSnapshot(new ProgressSnapshot
        {
            Position = TimeSpan.FromSeconds(40),
            Duration = TimeSpan.FromMinutes(3),
            IsPlaying = false,
            PlaybackRate = 1,
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 1
        });
        var playback = ((TimeSpan Position, bool Playing))Invoke(window, "GetLyricsPlayback")!;
        Assert.Equal(TimeSpan.FromSeconds(40), playback.Position);
        Assert.False(playback.Playing);
    });

    [Fact]
    public void ClipboardVisualTreeIsCreatedOnlyOnFirstUseAndSurvivesLocalization()
        => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        Assert.Null(Field<object?>(window, "_clipboardTrayView"));
        Invoke(window, "RefreshNotchLocalization");
        Assert.Null(Field<object?>(window, "_clipboardTrayView"));
        var tray = window.ClipboardTrayView;
        Assert.Same(tray, window.ClipboardTrayView);
        Assert.Same(tray, window.ClipboardTrayHost.Content);
        Assert.Same(tray, window.FindName("ClipboardTrayView"));
    });

    [Fact]
    public void CollapsedTrackUpdatesDoNotQueueBlurInferenceAndFetchSyncedTextForCompactLyrics() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        settings.EnableLocalOnlyMode = false;
        settings.EnableSpotifyLyrics = settings.EnableOnlineLyrics = settings.EnableYouTubeSubtitles = true;
        settings.EnableBlurEffects = settings.ShowMediaArtBackground = settings.EnableSubjectBlur = true;
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
        bitmap.Freeze();
        var info = new MediaInfo { CurrentTrack = "Track", CurrentArtist = "Artist", MediaSource = "Spotify", Thumbnail = bitmap, IsAnyMediaPlaying = true };
        for (int i = 0; i < 5; i++)
        {
            Invoke(window, "UpdateMediaBackground", info, false);
            ((Task)Invoke(window, "FetchLyricsForTrack", info)!).GetAwaiter().GetResult();
            info.MediaSource = "YouTube";
            info.YouTubeVideoId = "dQw4w9WgXcQ";
            ((Task)Invoke(window, "FetchSubtitlesForTrack", info, false)!).GetAwaiter().GetResult();
        }
        Assert.Null(Field<object?>(window, "_pendingBlurRequest"));
        Assert.False(Field<bool>(window, "_isBlurWorkerRunning"));
        Assert.Equal(0, Field<int>(window, "_blurTaskVersion"));
        Assert.Equal("yt:dQw4w9WgXcQ", Field<string>(window, "_lyricsTrackKey"));
        Assert.Equal("yt:dQw4w9WgXcQ", Field<string?>(window, "_subtitleRequestKey"));
        Assert.False((bool)typeof(MainWindow).GetProperty("IsSpotifyCanvasSurfaceVisible", Private)!.GetValue(window)!);
    });

    [Fact]
    public void CompactCollapseAndReopeningTheSameTrackReuseMediaAndLyricsBackdrops() => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        settings.EnableBlurEffects = settings.ShowMediaArtBackground = true;
        settings.NotchStyle = "default";
        settings.BrightenDarkLyricsBackground = false;
        window.SetDebugViewLock(true);
        window.Show();
        var coordinator = Field<VNotch.Controllers.NotchTransitionCoordinator>(window, "_transitionCoordinator");
        await WpfFrameWaiter.UntilAsync(() => Field<bool>(window, "_isStartupLayoutReady") && !coordinator.IsTransitionActive, "backdrop window startup", ct);
        window.SetDebugViewState("MediaExpanded");
        await WpfFrameWaiter.UntilAsync(() => !coordinator.IsTransitionActive, "backdrop media view", ct);

        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
        bitmap.Freeze();
        Set(window, "_currentMediaInfo", new MediaInfo { CurrentTrack = "Track", CurrentArtist = "Artist", Thumbnail = bitmap, IsAnyMediaPlaying = true });
        Set(window, "_lastBlurThumbnailRef", bitmap);
        Set(window, "_lastBackgroundThumbnail", bitmap);
        Set(window, "_isLyricsActive", true);
        window.MediaBackgroundImage.Source = window.MediaBackgroundImage2.Source = bitmap;
        window.MediaBackgroundImage.Opacity = window.MediaBackgroundImage2.Opacity = 1;
        window.LyricsBlurImage.Source = bitmap;
        int blurVersion = Field<int>(window, "_blurTaskVersion");

        window.SetDebugViewState("CollapsedNotch");
        await WpfFrameWaiter.UntilAsync(() => !coordinator.IsTransitionActive, "backdrop compact collapse", ct);
        Assert.Same(bitmap, window.MediaBackgroundImage.Source);
        Assert.Same(bitmap, window.LyricsBlurImage.Source);

        // Both a delayed hide completion and a repeated compact update retain artwork.
        Invoke(window, "HideMediaBackgroundOverlay");
        await WpfFrameWaiter.UntilAsync(() => window.MediaBackground.Visibility == Visibility.Collapsed, "backdrop overlay hide", ct);
        Invoke(window, "HideMediaBackgroundOverlay");
        Invoke(window, "FadeInLyricsBlurBackgroundIfActive", false);
        Assert.Same(bitmap, window.MediaBackgroundImage.Source);
        Assert.Same(bitmap, window.LyricsBlurImage.Source);
        Assert.Same(bitmap, Field<object>(window, "_lastBlurThumbnailRef"));

        window.SetDebugViewState("MediaExpanded");
        await WpfFrameWaiter.UntilAsync(() => !coordinator.IsTransitionActive, "backdrop same-track reopen", ct);
        Invoke(window, "FadeInLyricsBlurBackgroundIfActive", false);
        Assert.Same(bitmap, window.MediaBackgroundImage.Source);
        Assert.Same(bitmap, window.LyricsBlurImage.Source);
        Assert.Equal(Visibility.Visible, window.LyricsBlurBackground.Visibility);
        Assert.Equal(blurVersion, Field<int>(window, "_blurTaskVersion"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactBackdropsReleaseArtworkWhenMediaStops(bool closedSession) => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        Set(window, "_currentMediaInfo", closedSession ? null : new MediaInfo { IsAnyMediaPlaying = false });
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
        bitmap.Freeze();
        window.MediaBackgroundImage.Source = window.MediaBackgroundImage2.Source = bitmap;
        window.MediaBackgroundImageBack.Source = window.MediaBackgroundImageBack2.Source = bitmap;
        window.MediaBackground.Opacity = 0;
        window.MediaBackground.Visibility = Visibility.Collapsed;
        window.LyricsBlurImage.Source = window.LyricsBlurImageNext.Source = bitmap;
        Set(window, "_lastBlurThumbnailRef", bitmap);

        Invoke(window, "HideMediaBackgroundOverlay");
        Invoke(window, "HideLyricsBlurBackgroundImmediately");

        Assert.Null(window.MediaBackgroundImage.Source);
        Assert.Null(window.MediaBackgroundImage2.Source);
        Assert.Null(window.MediaBackgroundImageBack.Source);
        Assert.Null(window.MediaBackgroundImageBack2.Source);
        Assert.Null(window.LyricsBlurImage.Source);
        Assert.Null(window.LyricsBlurImageNext.Source);
        Assert.Null(Field<object?>(window, "_lastBlurThumbnailRef"));
    });

    [Fact]
    public void NegativeSubtitleResultDoesNotRestartOnRepeatedMediaEvents() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        settings.EnableLocalOnlyMode = false;
        settings.EnableYouTubeSubtitles = true;
        Field<VNotch.Controllers.NotchTransitionCoordinator>(window, "_transitionCoordinator").ForceState(
            NotchView.Media, VNotch.Models.NotchShapeState.Expanded, "subtitle negative cache test");
        Set(window, "_subtitleRequestKey", "yt:dQw4w9WgXcQ");
        var info = new MediaInfo { CurrentTrack = "Track", MediaSource = "YouTube", YouTubeVideoId = "dQw4w9WgXcQ" };
        for (int i = 0; i < 5; i++)
            ((Task)Invoke(window, "FetchSubtitlesForTrack", info, false)!).GetAwaiter().GetResult();
        Assert.Equal("", Field<string>(window, "_lyricsTrackKey"));
        Assert.Equal(0, Field<int>(window, "_subtitleFetchFailureCount"));
    });

    [Fact]
    public void InactiveLyricsClearAStaleBackdropWhenWidgetReturns() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        Field<NotchSettings>(window, "_settings").ExpandedWidget = "clock";
        Set(window, "_isLyricsActive", false);
        window.LyricsBlurBackground.Visibility = Visibility.Visible;
        window.LyricsBlurBackground.Opacity = 0.55;
        Invoke(window, "HideLyricsWidget");
        Assert.Equal(Visibility.Collapsed, window.LyricsBlurBackground.Visibility);
        Assert.Equal(0, window.LyricsBlurBackground.Opacity);
    });

    [Fact]
    public void ReturningWidgetCancelsBackdropFadeAndLateRefreshCannotRestoreIt() => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        settings.ExpandedWidget = "clock";
        settings.EnableBlurEffects = true;
        Field<VNotch.Controllers.NotchTransitionCoordinator>(window, "_transitionCoordinator").ForceState(
            VNotch.Models.NotchView.Media, VNotch.Models.NotchShapeState.Expanded, "lyrics test");
        Set(window, "_isLyricsActive", true);
        Invoke(window, "FadeInLyricsBlurBackgroundIfActive", true);
        Assert.Equal(Visibility.Visible, window.LyricsBlurBackground.Visibility);
        Invoke(window, "HideLyricsWidget");
        Assert.Equal(Visibility.Collapsed, window.LyricsBlurBackground.Visibility);
        Invoke(window, "FadeInLyricsBlurBackgroundIfActive", true);
        await WpfFrameWaiter.UntilAsync(() => Math.Abs(window.CalendarWidget.Opacity - 1) < 1e-6, "returning widget", ct);
        Assert.Equal(Visibility.Collapsed, window.LyricsBlurBackground.Visibility);
        Assert.Equal(0, window.LyricsBlurBackground.Opacity);
        Assert.False(Field<bool>(window, "_isLyricsBlurFadeInProgress"));
    });

    [Fact]
    public void IgnoringDuplicateTrackEventsKeepsThePendingFetchGeneration() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        settings.EnableLocalOnlyMode = false;
        settings.EnableSpotifyLyrics = true;
        settings.EnableOnlineLyrics = true;
        var media = new MediaInfo { CurrentTrack = "Track", CurrentArtist = "Artist", MediaSource = "Spotify" };
        Set(window, "_lyricsTrackKey", "Track|Artist");
        Set(window, "_lyricsFetchGeneration", 42);
        Set(window, "_isLyricsActive", false);
        ((Task)Invoke(window, "FetchLyricsForTrack", media)!).GetAwaiter().GetResult();
        Assert.Equal(42, Field<int>(window, "_lyricsFetchGeneration"));
    });

    [Theory]
    [InlineData(false, "Artist")]
    [InlineData(true, "Artist")]
    [InlineData(false, "YouTube")]
    [InlineData(true, "")]
    public void IntroLyricsSeekingAndClearingKeepOnlyTheCorrectContentVisible(bool reducedMotion, string artist) => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = CreateFixture();
        var window = fixture.Window;
        bool previous = AnimationConfig.ReduceMotion;
        try
        {
            AnimationConfig.SetReduceMotion(reducedMotion);
            var media = new MediaInfo { CurrentTrack = "Test song", CurrentArtist = artist, Duration = TimeSpan.FromSeconds(40) };
            Set(window, "_currentMediaInfo", media);
            var lines = new List<LyricLine>
            {
                new(TimeSpan.FromSeconds(5), "First line"),
                new(TimeSpan.FromSeconds(10), "Second line"),
                new(TimeSpan.FromSeconds(20), "Third line\ncontinued")
            };
            Invoke(window, "ShowLyricsSearchState", false);
            Assert.Equal(Loc.Get("lyrics.searching"), window.LyricsSearchText.Text);
            Invoke(window, "ApplySyncedLines", lines, media, " Test provider ");
            await WpfFrameWaiter.UntilAsync(() => Math.Abs(window.LyricsPlaceholderPanel.Opacity - 1) < 1e-6, "lyrics intro placeholder", ct);
            Assert.Equal("Test song", window.LyricsPlaceholderTitle.Text);
            Assert.Equal(artist == "YouTube" ? "" : artist, window.LyricsPlaceholderArtist.Text);
            Assert.Contains("Test provider", window.LyricsPlaceholderProvider.Text);
            Assert.Equal(Visibility.Collapsed, window.LyricsSearchPanel.Visibility);

            foreach (var (seconds, expected) in new[] { (5.4, "First line"), (11, "Second line"), (25, "Third line\ncontinued"), (7, "First line") })
            {
                media.Position = TimeSpan.FromSeconds(seconds);
                Invoke(window, "UpdateLyricsDisplay");
                await WpfFrameWaiter.UntilAsync(() =>
                    (window.LyricTextA.Text == expected && Math.Abs(window.LyricTextA.Opacity - 1) < 1e-6 ||
                     window.LyricTextB.Text == expected && Math.Abs(window.LyricTextB.Opacity - 1) < 1e-6) &&
                    window.AnimatedLyricsLayer.OpacityMask == null, "the selected lyric line", ct);
                Assert.Equal(Visibility.Collapsed, window.LyricsPlaceholderPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.LyricsWidget.Visibility);
                Invoke(window, "UpdateLyricsDisplay");
            }

            media.Position = TimeSpan.Zero;
            Invoke(window, "UpdateLyricsDisplay");
            await WpfFrameWaiter.UntilAsync(() => Math.Abs(window.LyricsPlaceholderPanel.Opacity - 1) < 1e-6, "intro after backward seek", ct);
            Assert.Equal(-1, Field<int>(window, "_currentLyricIndex"));
            Invoke(window, "UpdateLyricsDisplay");
            Invoke(window, "ApplySyncedLines", null, media, null);
            await WpfFrameWaiter.UntilAsync(() => window.LyricsWidget.Visibility == Visibility.Collapsed, "empty lyrics dismissal", ct);
            Assert.Null(Field<List<LyricLine>?>(window, "_currentLyrics"));
            Assert.Equal("", window.LyricTextA.Text);
            Assert.Equal("", window.LyricTextB.Text);
            Assert.Equal(Visibility.Visible, window.CalendarWidget.Visibility);
            Invoke(window, "ClearLyrics");
        }
        finally { AnimationConfig.SetReduceMotion(previous); }
    });

    [Theory]
    [InlineData(0.25, false, false)]
    [InlineData(0.75, false, false)]
    [InlineData(0.25, true, false)]
    [InlineData(0.75, true, false)]
    [InlineData(0.25, false, true)]
    [InlineData(0.75, false, true)]
    [InlineData(0.25, true, true)]
    [InlineData(0.75, true, true)]
    public void ChangingLinesDuringEntranceKeepsTheOutgoingLineAtItsVisiblePosition(
        double opacity, bool toPlaceholder, bool wordTiming) => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        bool previous = AnimationConfig.ReduceMotion;
        try
        {
            AnimationConfig.SetReduceMotion(false);
            Invoke(window, "ShowLyricsWidget");
            if (wordTiming)
            {
                Set(window, "_currentLyrics", new List<LyricLine>
                {
                    new(TimeSpan.Zero, "First line", new[] { new LyricWord(TimeSpan.Zero, TimeSpan.FromSeconds(1), 0, 10) })
                });
                Set(window, "_currentLyricIndex", 0);
            }
            Invoke(window, "AnimateLyricLine", "First line", false, false);
            // Seek real WPF animation clocks to a reproducible entrance frame.
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1));
            var slide = new DoubleAnimation(14, 0, TimeSpan.FromSeconds(1));
            var fadeClock = (AnimationClock)fade.CreateClock(true);
            var slideClock = (AnimationClock)slide.CreateClock(true);
            window.LyricTextA.ApplyAnimationClock(UIElement.OpacityProperty, fadeClock);
            window.LyricTranslateA.ApplyAnimationClock(TranslateTransform.YProperty, slideClock);
            fadeClock.Controller!.SeekAlignedToLastTick(TimeSpan.FromSeconds(opacity), TimeSeekOrigin.BeginTime);
            slideClock.Controller!.SeekAlignedToLastTick(TimeSpan.FromSeconds(opacity), TimeSeekOrigin.BeginTime);
            double y = window.LyricTranslateA.Y;

            if (toPlaceholder)
                Invoke(window, "ShowLyricsPlaceholder", "Instrumental", "Artist", "", false);
            else
                Invoke(window, "AnimateLyricLine", "Second line", false, false);

            Assert.Equal("First line", window.LyricTextA.Text);
            Assert.Equal(y, window.LyricTranslateA.Y, 3);
            Assert.Equal(opacity, window.LyricTextA.Opacity, 3);
        }
        finally { AnimationConfig.SetReduceMotion(previous); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedSearchAndRapidLineTransitionsSettleOnTheLatestText(bool reducedMotion) => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = CreateFixture();
        var window = fixture.Window;
        bool previous = AnimationConfig.ReduceMotion;
        try
        {
            AnimationConfig.SetReduceMotion(reducedMotion);
            Invoke(window, "ShowLyricsSearchState", true);
            Assert.Equal(Loc.Get("subtitles.searching"), window.LyricsSearchText.Text);
            Invoke(window, "ShowLyricsSearchState", false);
            Assert.Equal(Loc.Get("lyrics.searching"), window.LyricsSearchText.Text);
            Invoke(window, "HideLyricsSearchState", false);
            Invoke(window, "ShowLyricsSearchState", true);
            await WpfFrameWaiter.UntilAsync(() => Math.Abs(window.LyricsSearchPanel.Opacity - 1) < 1e-6, "reopened lyrics search", ct);
            Assert.Equal(Visibility.Visible, window.LyricsSearchPanel.Visibility);
            Invoke(window, "AnimateLyricLine", "Old line", true, false);
            Invoke(window, "AnimateLyricLine", "Latest line", false, false);
            await WpfFrameWaiter.UntilAsync(() =>
                (window.LyricTextA.Text == "Latest line" && Math.Abs(window.LyricTextA.Opacity - 1) < 1e-6 ||
                 window.LyricTextB.Text == "Latest line" && Math.Abs(window.LyricTextB.Opacity - 1) < 1e-6) &&
                window.AnimatedLyricsLayer.OpacityMask == null, "latest lyric transition", ct);
            Assert.Equal(Visibility.Collapsed, window.LyricsSearchPanel.Visibility);
            Invoke(window, "ShowLyricsPlaceholder", "Instrumental", "Artist", "", false);
            await WpfFrameWaiter.UntilAsync(() => Math.Abs(window.LyricsPlaceholderPanel.Opacity - 1) < 1e-6, "instrumental placeholder", ct);
            Assert.Equal(Visibility.Collapsed, window.LyricsPlaceholderProvider.Visibility);
            Invoke(window, "ShowLyricsPlaceholder", "Instrumental", "Artist", "", false);
            Invoke(window, "HideLyricsPlaceholder", false);
            Invoke(window, "ShowLyricsPlaceholder", "New song", "New artist", "Provider", true);
            await WpfFrameWaiter.UntilAsync(() => Math.Abs(window.LyricsPlaceholderPanel.Opacity - 1) < 1e-6, "replaced placeholder", ct);
            Assert.Equal("New song", window.LyricsPlaceholderTitle.Text);
            Assert.Equal("New artist", window.LyricsPlaceholderArtist.Text);
            Invoke(window, "HideLyricsPlaceholder", true);
            Assert.Equal(Visibility.Collapsed, window.LyricsPlaceholderPanel.Visibility);
            Invoke(window, "HideLyricsWidget");
        }
        finally { AnimationConfig.SetReduceMotion(previous); }
    });

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(0, -1)]
    [InlineData(5, 0)]
    [InlineData(9.999, 0)]
    [InlineData(10, 2)]
    [InlineData(20, 3)]
    [InlineData(100, 3)]
    public void TimestampLookupIncludesBoundariesAndUsesTheLastSimultaneousLine(double seconds, int expected) => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        Assert.Equal(-1, Invoke(window, "FindLyricIndex", TimeSpan.Zero));
        Set(window, "_currentLyrics", new List<LyricLine>
        {
            new(TimeSpan.FromSeconds(5), "First"),
            new(TimeSpan.FromSeconds(10), "Second"),
            new(TimeSpan.FromSeconds(10), "Simultaneous"),
            new(TimeSpan.FromSeconds(20), "Last")
        });
        Assert.Equal(expected, Invoke(window, "FindLyricIndex", TimeSpan.FromSeconds(seconds)));
    });

    [Fact]
    public void NoWidgetModeShrinksMediaViewToTitleAndExpandsWhenLyricsAreActive() => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        var shellState = Field<NotchShellState>(window, "_shellState");
        var coordinator = Field<VNotch.Controllers.NotchTransitionCoordinator>(window, "_transitionCoordinator");

        window.SetDebugViewLock(true);
        window.Show();
        await WpfFrameWaiter.UntilAsync(() => Field<bool>(window, "_isStartupLayoutReady") && !coordinator.IsTransitionActive, "no-widget startup", ct);

        window.SetDebugViewState("MediaExpanded");
        await WpfFrameWaiter.UntilAsync(() => !coordinator.IsTransitionActive, "no-widget media expand", ct);
        Assert.Equal(480, shellState.ExpandedWidth);

        settings.ExpandedWidget = "none";
        Invoke(window, "ApplyExpandedWidgetMode", true);
        Assert.Equal(328, shellState.ExpandedWidth);
        await WpfFrameWaiter.UntilAsync(() =>
            !Field<bool>(window, "_isMediaWidthAnimating") &&
            Math.Abs(window.NotchBorder.ActualWidth - 328) < 0.5 &&
            Math.Abs(window.ExpandedContent.ActualWidth - 312) < 0.5,
            "no-widget media shrink", ct);

        Invoke(window, "ShowLyricsWidget");
        Assert.Equal(480, shellState.ExpandedWidth);
        await WpfFrameWaiter.UntilAsync(() =>
            !Field<bool>(window, "_isMediaWidthAnimating") &&
            Math.Abs(window.NotchBorder.ActualWidth - 480) < 0.5 &&
            Math.Abs(window.ExpandedContent.ActualWidth - 464) < 0.5,
            "no-widget lyrics expand", ct);

        Invoke(window, "HideLyricsWidget");
        Assert.Equal(328, shellState.ExpandedWidth);
        await WpfFrameWaiter.UntilAsync(() =>
            !Field<bool>(window, "_isMediaWidthAnimating") &&
            Math.Abs(window.NotchBorder.ActualWidth - 328) < 0.5 &&
            Math.Abs(window.ExpandedContent.ActualWidth - 312) < 0.5 &&
            window.LyricsBlurBackground.Visibility == Visibility.Collapsed,
            "no-widget lyrics hide shrink", ct);
    });

    [Fact]
    public void FullscreenCompactLyricsLiftShrinkAndRestorePillHeight() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        var shellState = Field<NotchShellState>(window, "_shellState");
        settings.ShrinkOnFullscreen = true;
        settings.EnableDynamicIslandMode = false;
        settings.Width = 230;
        settings.Height = 34;
        settings.CornerRadius = 8;
        var fullscreen = Field<VNotch.Controllers.FullscreenAutoHideController>(window, "_fullscreenController");
        typeof(VNotch.Controllers.FullscreenAutoHideController)
            .GetField("_isFullscreenAppActive", Private)!.SetValue(fullscreen, true);
        Set(window, "_currentMediaInfo", new MediaInfo { IsPlaying = true, IsAnyMediaPlaying = true, CurrentTrack = "Song", CurrentArtist = "Artist" });
        Set(window, "_isMusicCompactMode", true);
        Set(window, "_hasCompactLyricLine", false);

        Invoke(window, "ApplyFullscreenPresentation");
        Assert.True(Field<bool>(window, "_fullscreenShrinkApplied"));
        Assert.Equal(110, shellState.CollapsedWidth);
        Assert.Equal(12, shellState.CollapsedHeight);

        Invoke(window, "SetCompactLyricLine", "This is the current lyric line");
        Assert.True(Field<bool>(window, "_hasCompactLyricLine"));
        Assert.False(Field<bool>(window, "_fullscreenShrinkApplied"));
        Assert.Equal(440, shellState.CollapsedWidth);
        Assert.Equal(44, shellState.CollapsedHeight);
        Assert.Equal(settings.CornerRadius, shellState.CornerRadiusCollapsed);
        Assert.Equal(Visibility.Visible, window.MusicCompactContent.Visibility);
        Assert.Equal("This is the current lyric line", window.CompactLyricText.Text);

        Invoke(window, "SetCompactLyricLine", (object?)null);
        Assert.False(Field<bool>(window, "_hasCompactLyricLine"));
        Assert.True(Field<bool>(window, "_fullscreenShrinkApplied"));
        Assert.Equal(110, shellState.CollapsedWidth);
        Assert.Equal(12, shellState.CollapsedHeight);
        Assert.Equal(Visibility.Collapsed, window.MusicCompactContent.Visibility);
    });

    [Fact]
    public void FullscreenCompactLyricPillStaysClickThrough() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        settings.ShrinkOnFullscreen = true;
        var fullscreen = Field<VNotch.Controllers.FullscreenAutoHideController>(window, "_fullscreenController");
        var fullscreenFlag = typeof(VNotch.Controllers.FullscreenAutoHideController)
            .GetField("_isFullscreenAppActive", Private)!;
        fullscreenFlag.SetValue(fullscreen, true);
        var overlay = Field<VNotch.Controllers.OverlayWindowController>(window, "_overlayWindow");
        Set(window, "_currentMediaInfo", new MediaInfo { IsPlaying = true, IsAnyMediaPlaying = true, CurrentTrack = "Song", CurrentArtist = "Artist" });
        Set(window, "_isMusicCompactMode", true);
        Set(window, "_hasCompactLyricLine", false);

        Invoke(window, "ApplyFullscreenPresentation");
        Assert.True(overlay.IsClickThrough);

        Invoke(window, "SetCompactLyricLine", "This is the current lyric line");
        Assert.True(Field<bool>(window, "_hasCompactLyricLine"));
        Assert.False(Field<bool>(window, "_fullscreenShrinkApplied"));
        Assert.True(overlay.IsClickThrough);

        fullscreenFlag.SetValue(fullscreen, false);
        Invoke(window, "ApplyFullscreenPresentation");
        Assert.False(overlay.IsClickThrough);
    });

    [Fact]
    public void CaptionIntroOffsetUsesSeveralMatchingLines() => SharedStaTestRunner.Run(() =>
    {
        var lyrics = new List<LyricLine>
        {
            new(TimeSpan.FromSeconds(0.559), "I like the way you kiss me"),
            new(TimeSpan.FromSeconds(3.77), "I like the way you, uh"),
            new(TimeSpan.FromSeconds(6.92), "I like the way you kiss me, I can tell you miss me"),
            new(TimeSpan.FromSeconds(10.24), "I can tell it hits, hits, hits, hits")
        };
        var captions = new List<LyricLine>
        {
            new(TimeSpan.FromSeconds(6.84), "I like the way you kiss me."),
            new(TimeSpan.FromSeconds(9.8), "I like the way uh"),
            new(TimeSpan.FromSeconds(13.04), "I like the way you kiss me. I can tell")
        };
        var res = VNotch.UI.LyricTimeMap.ComputeCaptionAlignment(lyrics, captions, isAutoGenerated: false);
        Assert.NotNull(res.Evidence);
        Assert.Equal(6.12, res.Evidence!.MedianShiftSec, 2);
    });

    [Fact]
    public void CaptionIntroOffsetIgnoresCaptionsThatMissTheOpeningLyrics() => SharedStaTestRunner.Run(() =>
    {
        var lyrics = new List<LyricLine>
        {
            new(TimeSpan.FromSeconds(0.62), "Bye-bye, boy, bye"),
            new(TimeSpan.FromSeconds(15.19), "It's over, it's over, oh yeah"),
            new(TimeSpan.FromSeconds(17.97), "This ain't the first time I've been hostage")
        };
        var captions = new List<LyricLine>
        {
            new(TimeSpan.FromSeconds(15.44), "all all I am this ain't the first time"),
            new(TimeSpan.FromSeconds(19.2), "I've been hostage to these days")
        };
        var res = VNotch.UI.LyricTimeMap.ComputeCaptionAlignment(lyrics, captions, isAutoGenerated: false);
        Assert.Null(res.Evidence);
    });

    [Fact]
    public void CaptionAnchorsAcceptConsistentShiftAndMapPosition()
    {
        var lyrics = new List<LyricLine>();
        var captions = new List<LyricLine>();
        string[] lines =
        [
            "I like the way you kiss me",
            "I like the way you hold me",
            "I like the way you move now",
            "I can tell you miss me",
            "I can tell it hits me",
            "I can tell it hurts now"
        ];
        for (int i = 0; i < lines.Length; i++)
        {
            double lyricSec = 1 + (i * 4);
            lyrics.Add(new LyricLine(TimeSpan.FromSeconds(lyricSec), lines[i]));
            captions.Add(new LyricLine(TimeSpan.FromSeconds(lyricSec + 6.0), lines[i]));
        }
        var res = VNotch.UI.LyricTimeMap.ComputeCaptionAlignment(lyrics, captions, isAutoGenerated: false);
        Assert.NotNull(res.Evidence);
        Assert.Equal(6, res.Evidence!.Anchors.Count);
        Assert.Equal(5.0, VNotch.UI.LyricTimeMap.MapCaptionPosition(11.0, res.Evidence.Anchors), 3);
        Assert.Equal(18.0, VNotch.UI.LyricTimeMap.MapCaptionPosition(24.0, res.Evidence.Anchors), 3);
    }

    [Fact]
    public void AudioAlignmentMapsPlaybackTimeToStudioTimelineWithoutExtraLeadIn() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var info = new MediaInfo
        {
            CurrentTrack = "Track",
            CurrentArtist = "Artist",
            MediaSource = "Spotify",
            SourceAppId = "spotify.exe",
            Position = TimeSpan.FromSeconds(100),
            Duration = TimeSpan.FromMinutes(3),
            IsPlaying = false,
            PlaybackRate = 1.0
        };
        Set(window, "_currentMediaInfo", info);
        Set(window, "_lyricsTrackKey", "Track|Artist");
        var sourceType = typeof(MainWindow).GetNestedType("SyncedTextSource", BindingFlags.NonPublic)!;
        Set(window, "_syncedTextSource", Enum.Parse(sourceType, "SpotifyLyrics"));
        var map = Field<VNotch.UI.LyricTimeMap>(window, "_lyricTimeMap");
        map.SetIdentity("Track|Artist", "vid1", "Qobuzify", "h1");
        Assert.NotNull(map.SetAudioEvidence(
            new VNotch.UI.AudioAlignEvidence(1.004, -90.0, 0.90, 10.4, 100.0, 0, 1.0, "ref1"),
            out _));

        var playback = ((TimeSpan Position, bool Playing))Invoke(window, "GetLyricsPlayback")!;
        // Audio alignment maps to the audible studio timeline. Only the visual
        // line delay is added back so displayed lines keep matching that time;
        // no extra 700 ms anticipation is applied on top of the aligned map.
        double mapped = 1.004 * 100.0 - 90.0;
        Assert.Equal(mapped + 0.3, playback.Position.TotalSeconds, 2);
        TimeSpan displayed = playback.Position - TimeSpan.FromMilliseconds(300);
        Assert.Equal(mapped, displayed.TotalSeconds, 2);
    });

    [Fact]
    public void RawPlaybackIgnoresTimeMapAndLeadInWhileDisplayAppliesBoth() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        Set(window, "_lyricsTrackKey", "slow|joji");
        var sourceType = typeof(MainWindow).GetNestedType("SyncedTextSource", BindingFlags.NonPublic)!;
        Set(window, "_syncedTextSource", Enum.Parse(sourceType, "SpotifyLyrics"));
        Set(window, "_currentMediaInfo", new MediaInfo
        {
            Position = TimeSpan.FromSeconds(44),
            Duration = TimeSpan.FromMinutes(4),
            IsPlaying = false,
            PlaybackRate = 1.0,
            SourceAppId = "chrome.exe",
            LastUpdated = DateTimeOffset.UtcNow
        });
        var map = Field<VNotch.UI.LyricTimeMap>(window, "_lyricTimeMap");
        map.SetIdentity("slow|joji", "K3Qzzggn--s", "Qobuzify", "h1");
        map.SetIntroHint(new VNotch.UI.IntroHintEvidence(86.52, "SponsorBlock"));

        var raw = Invoke(window, "GetRawPlayback");
        var rawPos = (TimeSpan)raw!.GetType().GetProperty("Position")!.GetValue(raw)!;
        var display = ((TimeSpan Position, bool Playing))Invoke(window, "GetLyricsPlayback")!;

        Assert.InRange(rawPos.TotalSeconds, 43.9, 44.1);
        Assert.InRange(display.Position.TotalSeconds, 0.5, 1.0); // clamped 0 + 0.7s lead-in only
    });

    [Theory]
    [InlineData(0.0004f, true)]
    [InlineData(0.001f, false)]
    [InlineData(0.014f, false)]
    [InlineData(0.05f, false)]
    public void WasapiIntroDetectorOnlyTreatsNearDigitalSilenceAsSilent(float peak, bool expectedSilent)
    {
        var method = typeof(MainWindow).GetMethod("IsSilentIntroPeak", BindingFlags.Static | Private)!;
        Assert.Equal(expectedSilent, (bool)method.Invoke(null, [peak])!);
    }

    [Fact]
    public void SyncUnreliableNoteShowsPassivelyOnlyWhenSyncFails() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var lines = new List<LyricLine> { new(TimeSpan.FromSeconds(5), "First line") };

        Set(window, "_currentLyrics", lines);
        Assert.Equal(Visibility.Collapsed, window.LyricsSyncNote.Visibility);

        Invoke(window, "SetLyricsSyncUnreliable", true);
        Assert.Equal(Visibility.Visible, window.LyricsSyncNote.Visibility);
        Assert.Equal(Loc.Get("lyrics.sync.unreliable"), window.LyricsSyncNote.Text);
        Assert.False(window.LyricsSyncNote.IsHitTestVisible);

        Invoke(window, "SetLyricsSyncUnreliable", false);
        Assert.Equal(Visibility.Collapsed, window.LyricsSyncNote.Visibility);

        Set(window, "_currentLyrics", null);
        Invoke(window, "SetLyricsSyncUnreliable", true);
        Assert.Equal(Visibility.Collapsed, window.LyricsSyncNote.Visibility);
    });

    [Fact]
    public void ExtraLyricTextSettingHidesAndRestoresSecondaryLine() => SharedStaTestRunner.Run(() =>
    {
        using var fixture = CreateFixture();
        var window = fixture.Window;
        var settings = Field<NotchSettings>(window, "_settings");
        Set(window, "_currentLyrics", new List<LyricLine> { new(TimeSpan.FromSeconds(5), "Line", null, "Traduction") });
        Set(window, "_currentLyricIndex", 0);

        settings.EnableLyricExtraText = true;
        Invoke(window, "RefreshLyricsSecondaryVisibility");
        Assert.True(Field<bool>(window, "_lyricsHaveSecondary"));
        Assert.Equal(Visibility.Visible, window.LyricSecondaryHost.Visibility);
        Assert.Equal("Traduction", window.LyricSecondaryText.Text);

        settings.EnableLyricExtraText = false;
        Invoke(window, "RefreshLyricsSecondaryVisibility");
        Assert.False(Field<bool>(window, "_lyricsHaveSecondary"));
        Assert.Equal(Visibility.Collapsed, window.LyricSecondaryHost.Visibility);
    });

    [Fact]
    public void ConvertParsedLyricsJsonAttachesTranslationRomanizationAndBackground()
    {
        const string json = """
        {
          "text": "Oshiete yo\nDare ga iru no",
          "lines": [
            { "start_ticks": 50000000, "utf8_offset": 0, "utf8_len": 10, "word_offset": 0, "word_count": 0 },
            { "start_ticks": 70000000, "utf8_offset": 11, "utf8_len": 14, "word_offset": 0, "word_count": 0 }
          ],
          "words": [],
          "aux_text": "Tell me how it worksWho is inside meoshiete",
          "aux": [
            { "line": 0, "kind": 0, "utf8_offset": 0, "utf8_len": 20 },
            { "line": 0, "kind": 1, "utf8_offset": 36, "utf8_len": 7 },
            { "line": 1, "kind": 0, "utf8_offset": 20, "utf8_len": 16 }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var lines = M10Native.ConvertParsedLyricsJson(doc.RootElement);
        Assert.Equal(2, lines.Count);
        Assert.Equal("Oshiete yo", lines[0].Text);
        Assert.Equal("Tell me how it works", lines[0].Translation);
        Assert.Equal("oshiete", lines[0].Romanization);
        Assert.Null(lines[0].Background);
        Assert.Equal("Dare ga iru no", lines[1].Text);
        Assert.Equal("Who is inside me", lines[1].Translation);
        Assert.Null(lines[1].Romanization);
        Assert.Equal(TimeSpan.FromSeconds(5), lines[0].Time);
    }

    [Fact]
    public void AudioAlignmentAnchorsInterceptAtCaptureEndToIgnoreStaleStartClock()
    {
        // Live Flashing Lights capture: stale request clock 125.27 s, 17 s capture
        // with 2.41 s leading silence, shift 38.82 s, raw clock at capture end 140.85 s.
        // The old start anchor gave intercept -86.45 s (start 86.45 s); the capture
        // end anchor gives about 85.1 s, close to the offline 84.92 s song start.
        double intercept = MainWindow.ComputeAnchoredIntercept(38.82, 1.0, 16.93, 140.85, -86.45);
        Assert.InRange(intercept, -85.2, -85.0);
        Assert.InRange(-intercept, 85.0, 85.2);
        // Missing capture data falls back to the Rust value.
        Assert.Equal(-86.45, MainWindow.ComputeAnchoredIntercept(38.82, 1.0, 0.0, 140.85, -86.45));
        Assert.Equal(-86.45, MainWindow.ComputeAnchoredIntercept(38.82, 1.0, 16.93, -1.0, -86.45));
        Assert.True(MainWindow.IsPlausibleStudioStart(-intercept, 237.4, 341.1));
    }

    [Fact]
    public void AudioMatchPastVideoEndIsRejectedButRealMatchesPass()
    {
        // Clean fan edit: true match at 135 s maps the song to 85.14 s and ends inside the video.
        Assert.True(MainWindow.IsPlausibleStudioPlacement(135, 50.14, 0.9995, 237.4, 322.68));
        // Fan reupload: song starts at 85 s inside a 341 s video.
        Assert.True(MainWindow.IsPlausibleStudioPlacement(120, 35, 1.0, 237.4, 341.1));
        // False 240 s match that made the song end at about 386 s in a 322.7 s video.
        Assert.False(MainWindow.IsPlausibleStudioPlacement(240, 91.22, 0.9995, 237.4, 322.68));
        // Missing lengths do not reject anything.
        Assert.True(MainWindow.IsPlausibleStudioPlacement(240, 91.22, 1.0, 0, 322.68));
        Assert.True(MainWindow.IsPlausibleStudioPlacement(240, 91.22, 1.0, 237.4, 0));
    }

    private static GreetingAcceptanceTests.MainWindowFixture CreateFixture() => new("en", greeting: false,
        settings => { settings.EnableLocalOnlyMode = true; settings.DisableMouseLeaveAutoClose = true; },
        services => services.AddSingleton<IMediaDetectionService>(new FakeMediaDetectionService()));
    private static object? Invoke(MainWindow window, string method, params object?[] arguments) =>
        typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, arguments);
    private static T Field<T>(MainWindow window, string name) => (T)typeof(MainWindow).GetField(name, Private)!.GetValue(window)!;
    private static void Set(MainWindow window, string name, object? value) => typeof(MainWindow).GetField(name, Private)!.SetValue(window, value);
}
