using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using VNotch.Models;
using VNotch.Services;
using VNotch.Tests.Fakes;
using Xunit;

namespace VNotch.Tests;

[Collection("Localization")]
public sealed class PixelPetTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, false, false, false, false, PixelPetMood.Idle)]
    [InlineData(true, true, false, false, false, PixelPetMood.Playing)]
    [InlineData(true, false, false, false, false, PixelPetMood.Nap)]
    [InlineData(true, false, false, true, false, PixelPetMood.Sleepy)]
    [InlineData(true, false, false, false, true, PixelPetMood.Happy)]
    [InlineData(true, true, true, false, false, PixelPetMood.Happy)]
    public void StateSelectionCoversIdlePlayingPausedLowBatteryAndTimerDone(
        bool hasMedia, bool isPlaying, bool isCharging, bool isLowBattery, bool timerDone, PixelPetMood expected)
    {
        var input = new PixelPetInput(hasMedia, isPlaying, isCharging, isLowBattery, timerDone);
        Assert.Equal(expected, PixelPetRules.SelectMood(input));
    }

    [Fact]
    public void ReduceMotionUsesStaticFrameAndStopsBobbing()
    {
        Assert.True(PixelPetRules.UsesStaticFrame(reduceMotion: true));
        Assert.False(PixelPetRules.UsesStaticFrame(reduceMotion: false));
        Assert.False(PixelPetRules.ShouldAnimate(isLoaded: true, isVisible: true, hostVisible: true, reduceMotion: true));
        Assert.True(PixelPetRules.ShouldAnimate(isLoaded: true, isVisible: true, hostVisible: true, reduceMotion: false));
        Assert.False(PixelPetRules.ShouldAnimate(isLoaded: true, isVisible: false, hostVisible: true, reduceMotion: false));
        Assert.False(PixelPetRules.ShouldAnimate(isLoaded: true, isVisible: true, hostVisible: false, reduceMotion: false));
        Assert.Equal(0, PixelPetRules.GetBobOffsetPixels(PixelPetMood.Playing, 0.3, reduceMotion: true));
        Assert.NotEqual(0, PixelPetRules.GetBobOffsetPixels(PixelPetMood.Playing, 0.3, reduceMotion: false));
    }

    [Fact]
    public void SettingDefaultsOnAndRoundTrips()
    {
        var settings = new NotchSettings();
        Assert.True(settings.ShowPixelPet);
        var disabled = settings.Clone();
        disabled.ShowPixelPet = false;
        Assert.False(disabled.ShowPixelPet);
        var restored = JsonSerializer.Deserialize<NotchSettings>(JsonSerializer.Serialize(disabled));
        Assert.NotNull(restored);
        Assert.False(restored.ShowPixelPet);
    }

    [Fact]
    public void PixelPetStaysVisibleInIdlePlayingPausedAndExpandedStates() => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = new GreetingAcceptanceTests.MainWindowFixture("en", false,
            s => { s.EnableLocalOnlyMode = true; s.DisableMouseLeaveAutoClose = true; },
            services => services.AddSingleton<IMediaDetectionService>(new FakeMediaDetectionService()));
        var window = fixture.Window;
        window.SetDebugViewLock(true);
        window.Show();
        await WpfFrameWaiter.UntilAsync(() => Get<bool>(window, "_isStartupLayoutReady") &&
            !Get<bool>(window, "_isAnimating"), "window startup", ct);

        Assert.Equal(Visibility.Visible, window.PixelPet.Visibility);
        Assert.Equal(PixelPetMood.Idle, window.PixelPet.Mood);
        Assert.Equal(Visibility.Collapsed, window.CompactPixelPet.Visibility);
        Assert.Equal(Visibility.Collapsed, window.ExpandedPixelPet.Visibility);
        await Task.Delay(120);
        SavePetFrameIfRequested(window, "idle");

        var playing = new MediaInfo
        {
            CurrentTrack = "Song",
            CurrentArtist = "Artist",
            MediaSource = "Spotify",
            SourceAppId = "Spotify.exe",
            IsAnyMediaPlaying = true,
            IsPlaying = true
        };
        Invoke(window, "ApplyMediaUpdate", playing);
        Assert.True(Get<bool>(window, "_isMusicCompactMode"));
        Assert.Equal(Visibility.Visible, window.CompactPixelPet.Visibility);
        Assert.Equal(PixelPetMood.Playing, window.CompactPixelPet.Mood);
        Assert.Equal(Visibility.Visible, window.MusicViz.Visibility);
        await Task.Delay(160);
        SavePetFrameIfRequested(window, "playing");

        var paused = playing.Clone();
        paused.IsPlaying = false;
        Invoke(window, "ApplyMediaUpdate", paused);

        Assert.True(Get<bool>(window, "_isMusicCompactMode"));
        Assert.Equal(Visibility.Visible, window.CompactPixelPet.Visibility);
        Assert.Equal(PixelPetMood.Nap, window.CompactPixelPet.Mood);
        Assert.Equal(Visibility.Collapsed, window.MusicViz.Visibility);
        await Task.Delay(160);
        SavePetFrameIfRequested(window, "paused");

        Invoke(window, "ApplyMediaUpdate", playing.Clone());

        Assert.Equal(Visibility.Visible, window.CompactPixelPet.Visibility);
        Assert.Equal(PixelPetMood.Playing, window.CompactPixelPet.Mood);
        Assert.Equal(Visibility.Visible, window.MusicViz.Visibility);

        Invoke(window, "ExpandNotch", null, NotchView.Media, NotchView.Compact);
        await WpfFrameWaiter.UntilAsync(() => !Get<bool>(window, "_isAnimating") &&
            window.ExpandedPixelPet.Visibility == Visibility.Visible, "expanded pet", ct);
        Assert.Equal(PixelPetMood.Playing, window.ExpandedPixelPet.Mood);
        await Task.Delay(120);
        SavePetFrameIfRequested(window, "expanded", 1100);

        window.SetDebugViewLock(false);
        Invoke(window, "CollapseNotch", null, null);
        await WpfFrameWaiter.UntilAsync(() => !Get<bool>(window, "_isAnimating") &&
            window.ExpandedPixelPet.Visibility == Visibility.Collapsed, "collapsed pet", ct);
        Assert.Equal(Visibility.Visible, window.CompactPixelPet.Visibility);
        Assert.Equal(Visibility.Visible, window.PixelPet.Visibility);
    });

    private static void SavePetFrameIfRequested(MainWindow window, string state, int width = 700)
    {
        string? directory = Environment.GetEnvironmentVariable("VNOTCH_PET_FRAMES");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        window.UpdateLayout();
        const int height = 240;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(24, 33, 44)), null, new Rect(0, 0, width, height));
            drawing.DrawRectangle(new VisualBrush(window.NotchContainer)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect((window.NotchContainer.ActualWidth - width) / 2, 0, width, height),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 32, width, height),
                Stretch = Stretch.None
            }, null, new Rect(0, 32, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, $"notch-{state}.png"));
        encoder.Save(stream);
    }

    private static T Get<T>(MainWindow window, string name)
    {
        var field = typeof(MainWindow).GetField(name, Private);
        return (T)(field != null ? field.GetValue(window) : typeof(MainWindow).GetProperty(name, Private)!.GetValue(window))!;
    }

    private static void Invoke(MainWindow window, string name, params object?[] arguments) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, arguments);
}
