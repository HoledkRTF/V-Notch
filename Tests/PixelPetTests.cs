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
        Assert.Equal("cat", settings.PixelPetSpecies);
        var disabled = settings.Clone();
        disabled.ShowPixelPet = false;
        disabled.PixelPetSpecies = "dragon";
        Assert.False(disabled.ShowPixelPet);
        var restored = JsonSerializer.Deserialize<NotchSettings>(JsonSerializer.Serialize(disabled));
        Assert.NotNull(restored);
        Assert.False(restored.ShowPixelPet);
        Assert.Equal("dragon", restored.PixelPetSpecies);
    }

    [Theory]
    [InlineData(null, PixelPetSpecies.Cat, "cat")]
    [InlineData("", PixelPetSpecies.Cat, "cat")]
    [InlineData("dragon", PixelPetSpecies.Dragon, "dragon")]
    [InlineData(" Dragon ", PixelPetSpecies.Dragon, "dragon")]
    [InlineData("FOX", PixelPetSpecies.Fox, "fox")]
    [InlineData("bunny", PixelPetSpecies.Bunny, "bunny")]
    [InlineData("owl", PixelPetSpecies.Owl, "owl")]
    [InlineData("penguin", PixelPetSpecies.Cat, "cat")]
    public void SpeciesParsingMapsKnownNamesAndFallsBackToCat(string? raw, PixelPetSpecies expected, string expectedKey)
    {
        Assert.Equal(expected, PixelPetRules.ParseSpecies(raw));
        Assert.Equal(expectedKey, PixelPetRules.NormalizeSpecies(raw));
    }

    [Fact]
    public void EverySpeciesHasAValidUniqueFixtureAndAlignedFace()
    {
        Assert.Equal(5, PixelPetArt.All.Count);
        var seen = new HashSet<string>();
        foreach (var design in PixelPetArt.All)
        {
            Assert.Equal(PixelPetRules.GridSize, design.Rows.Length);
            Assert.All(design.Rows, row => Assert.Equal(PixelPetRules.GridSize, row.Length));
            Assert.All(design.Rows, row => Assert.All(row, c => Assert.Contains(c, ".#bsyp")));
            Assert.True(seen.Add(string.Join("\n", design.Rows)), $"{design.Species} sprite is duplicated");
            var face = design.Face;
            Assert.True(design.Rows[face.EyeTopY][face.EyeLeftX] is 'b' or 's' or 'y', $"{design.Species} left eye is off the body");
            Assert.True(design.Rows[face.EyeTopY][face.EyeRightX] is 'b' or 's' or 'y', $"{design.Species} right eye is off the body");
            Assert.True(design.Rows[face.MouthY][face.MouthX] is 'b' or 's' or 'y', $"{design.Species} mouth is off the body");
            Assert.True(design.Rows[face.MouthY][face.MouthX + 1] is 'b' or 's' or 'y', $"{design.Species} mouth is off the body");
            Assert.All(face.CheekColumns, x => Assert.InRange(x, 0, PixelPetRules.GridSize - 1));
            Assert.NotEqual(design.BodyColor, design.ShadeColor);
        }
        Assert.True(PixelPetArt.Get(PixelPetSpecies.Dragon).Species == PixelPetSpecies.Dragon);
        Assert.Equal(PixelPetSpecies.Cat, PixelPetArt.Get((PixelPetSpecies)99).Species);
    }

    [Theory]
    [InlineData(PixelPetSpecies.Cat, PixelPetActivity.Butterfly)]
    [InlineData(PixelPetSpecies.Dragon, PixelPetActivity.Flame)]
    [InlineData(PixelPetSpecies.Fox, PixelPetActivity.Hop)]
    [InlineData(PixelPetSpecies.Bunny, PixelPetActivity.Hop)]
    [InlineData(PixelPetSpecies.Owl, PixelPetActivity.Hoot)]
    public void EachSpeciesPicksItsPrimaryActivityAtTheStartOfACycle(PixelPetSpecies species, PixelPetActivity expected)
    {
        Assert.Equal(expected, PixelPetRules.SelectActivity(species, PixelPetMood.Idle, 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.None, PixelPetRules.SelectActivity(species, PixelPetMood.Idle, PixelPetRules.ActivitySeconds + 0.1, reduceMotion: false));
    }

    [Fact]
    public void ActivitiesStopForReduceMotionSleepAndNapAndAlternateEachCycle()
    {
        Assert.Equal(PixelPetActivity.None, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Idle, 0.2, reduceMotion: true));
        Assert.Equal(PixelPetActivity.None, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Nap, 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.None, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Sleepy, 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.None, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Idle, double.NaN, reduceMotion: false));
        Assert.Equal(PixelPetActivity.Hop, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Playing, PixelPetRules.ActivityCycleSeconds + 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.Flame, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Playing, PixelPetRules.ActivityCycleSeconds * 2 + 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.Hop, PixelPetRules.SelectActivity(PixelPetSpecies.Cat, PixelPetMood.Playing, PixelPetRules.ActivityCycleSeconds + 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.Butterfly, PixelPetRules.SelectActivity(PixelPetSpecies.Fox, PixelPetMood.Playing, PixelPetRules.ActivityCycleSeconds + 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.Butterfly, PixelPetRules.SelectActivity(PixelPetSpecies.Bunny, PixelPetMood.Playing, PixelPetRules.ActivityCycleSeconds + 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.Hop, PixelPetRules.SelectActivity(PixelPetSpecies.Owl, PixelPetMood.Playing, PixelPetRules.ActivityCycleSeconds + 0.2, reduceMotion: false));
    }

    [Fact]
    public void HopRisesInsideTheWindowAndRestsAtTheEdges()
    {
        double duration = PixelPetRules.TrickSeconds;
        Assert.Equal(0, PixelPetRules.GetHopPixels(0, duration));
        Assert.Equal(0, PixelPetRules.GetHopPixels(duration, duration));
        Assert.Equal(0, PixelPetRules.GetHopPixels(0.1, 0));
        Assert.True(PixelPetRules.GetHopPixels(duration / 4, duration) <= -2);
        Assert.InRange(PixelPetRules.GetHopPixels(duration / 2, duration), -2, 0);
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
