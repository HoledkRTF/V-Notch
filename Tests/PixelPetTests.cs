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
        Assert.True(settings.PixelPetReactToCursor);
        Assert.True(settings.PixelPetSleepAtNight);
        var disabled = settings.Clone();
        disabled.ShowPixelPet = false;
        disabled.PixelPetSpecies = "dragon";
        disabled.PixelPetReactToCursor = false;
        disabled.PixelPetSleepAtNight = false;
        Assert.False(disabled.ShowPixelPet);
        Assert.False(disabled.ValueEquals(settings));
        var restored = JsonSerializer.Deserialize<NotchSettings>(JsonSerializer.Serialize(disabled));
        Assert.NotNull(restored);
        Assert.False(restored.ShowPixelPet);
        Assert.Equal("dragon", restored.PixelPetSpecies);
        Assert.False(restored.PixelPetReactToCursor);
        Assert.False(restored.PixelPetSleepAtNight);
    }

    [Fact]
    public void CursorLookPointsLeftRightOrCenterWithinOneCell()
    {
        Assert.Equal(-1, PixelPetRules.GetLookOffset(0, 10, 1));
        Assert.Equal(-1, PixelPetRules.GetLookOffset(8.5, 10, 1));
        Assert.Equal(0, PixelPetRules.GetLookOffset(10, 10, 1));
        Assert.Equal(0, PixelPetRules.GetLookOffset(10.5, 10, 1));
        Assert.Equal(1, PixelPetRules.GetLookOffset(11.5, 10, 1));
        Assert.Equal(1, PixelPetRules.GetLookOffset(20, 10, 1));
        Assert.Equal(0, PixelPetRules.GetLookOffset(double.NaN, 10, 1));
        Assert.Equal(0, PixelPetRules.GetLookOffset(10, 10, 0));
    }

    [Fact]
    public void NightSleepMakesIdlePetNapBetween23And06()
    {
        Assert.True(PixelPetRules.IsNightTime(new DateTime(2026, 1, 1, 23, 0, 0)));
        Assert.True(PixelPetRules.IsNightTime(new DateTime(2026, 1, 1, 0, 30, 0)));
        Assert.True(PixelPetRules.IsNightTime(new DateTime(2026, 1, 1, 5, 59, 0)));
        Assert.False(PixelPetRules.IsNightTime(new DateTime(2026, 1, 1, 6, 0, 0)));
        Assert.False(PixelPetRules.IsNightTime(new DateTime(2026, 1, 1, 14, 0, 0)));
        var night = new PixelPetInput(false, false, false, false, false, false, IsNight: true);
        Assert.Equal(PixelPetMood.Nap, PixelPetRules.SelectMood(night));
        Assert.Equal(PixelPetMood.Idle, PixelPetRules.SelectMood(night with { IsNight = false }));
        Assert.Equal(PixelPetMood.Playing, PixelPetRules.SelectMood(night with { HasMedia = true, IsPlaying = true }));
        Assert.Equal(PixelPetMood.Happy, PixelPetRules.SelectMood(night with { IsCharging = true }));
        Assert.Equal(PixelPetMood.Happy, PixelPetRules.SelectMood(night with { TimerDone = true }));
        Assert.Equal(PixelPetMood.Nap, PixelPetRules.ApplyNightSleep(PixelPetMood.Idle, sleepAtNight: true, isNight: true));
        Assert.Equal(PixelPetMood.Idle, PixelPetRules.ApplyNightSleep(PixelPetMood.Idle, sleepAtNight: false, isNight: true));
        Assert.Equal(PixelPetMood.Playing, PixelPetRules.ApplyNightSleep(PixelPetMood.Playing, sleepAtNight: true, isNight: true));
    }

    [Fact]
    public void TimerRunningStopsActivitiesUntilTheTimerStops()
    {
        Assert.Equal(PixelPetActivity.Flame, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Idle, 0.2, reduceMotion: false));
        Assert.Equal(PixelPetActivity.None, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Idle, 0.2, reduceMotion: false, timerRunning: true));
        Assert.Equal(PixelPetActivity.Flame, PixelPetRules.SelectActivity(PixelPetSpecies.Dragon, PixelPetMood.Idle, 0.2, reduceMotion: false, timerRunning: false));
    }

    [Fact]
    public void ReduceMotionStopsSpeciesMotionAndBounceIsTwoFrames()
    {
        Assert.False(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Dragon, PixelPetMood.Playing, PixelPetActivity.None, reduceMotion: true));
        Assert.False(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Cat, PixelPetMood.Nap, PixelPetActivity.None, reduceMotion: false));
        Assert.False(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Cat, PixelPetMood.Sleepy, PixelPetActivity.None, reduceMotion: false));
        Assert.True(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Dragon, PixelPetMood.Idle, PixelPetActivity.Flame, reduceMotion: false));
        Assert.True(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Cat, PixelPetMood.Idle, PixelPetActivity.Butterfly, reduceMotion: false));
        Assert.True(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Bunny, PixelPetMood.Idle, PixelPetActivity.Hop, reduceMotion: false));
        Assert.True(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Owl, PixelPetMood.Idle, PixelPetActivity.Hoot, reduceMotion: false));
        Assert.False(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Fox, PixelPetMood.Idle, PixelPetActivity.Butterfly, reduceMotion: false));
        Assert.True(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Penguin, PixelPetMood.Playing, PixelPetActivity.None, reduceMotion: false));
        Assert.False(PixelPetRules.UsesSpeciesMotion(PixelPetSpecies.Dragon, PixelPetMood.Idle, PixelPetActivity.None, reduceMotion: false));
        Assert.Equal(0, PixelPetRules.GetBobOffsetPixels(PixelPetMood.Playing, 0.1, reduceMotion: false));
        Assert.Equal(-1, PixelPetRules.GetBobOffsetPixels(PixelPetMood.Playing, 0.35, reduceMotion: false));
        Assert.Equal(0, PixelPetRules.GetBobOffsetPixels(PixelPetMood.Playing, 0.65, reduceMotion: false));
        Assert.Equal(0, PixelPetRules.GetBobOffsetPixels(PixelPetMood.Playing, 0.35, reduceMotion: true));
        Assert.Equal(0, PixelPetRules.GetSpeciesMotionFrame(0.1));
        Assert.Equal(1, PixelPetRules.GetSpeciesMotionFrame(0.35));
    }

    [Theory]
    [InlineData(null, PixelPetSpecies.Cat, "cat")]
    [InlineData("", PixelPetSpecies.Cat, "cat")]
    [InlineData("dragon", PixelPetSpecies.Dragon, "dragon")]
    [InlineData(" Dragon ", PixelPetSpecies.Dragon, "dragon")]
    [InlineData("FOX", PixelPetSpecies.Fox, "fox")]
    [InlineData("bunny", PixelPetSpecies.Bunny, "bunny")]
    [InlineData("owl", PixelPetSpecies.Owl, "owl")]
    [InlineData("puppy", PixelPetSpecies.Puppy, "puppy")]
    [InlineData("Panda", PixelPetSpecies.Panda, "panda")]
    [InlineData("frog", PixelPetSpecies.Frog, "frog")]
    [InlineData("penguin", PixelPetSpecies.Penguin, "penguin")]
    [InlineData("UNICORN", PixelPetSpecies.Unicorn, "unicorn")]
    [InlineData("hamster", PixelPetSpecies.Cat, "cat")]
    public void SpeciesParsingMapsKnownNamesAndFallsBackToCat(string? raw, PixelPetSpecies expected, string expectedKey)
    {
        Assert.Equal(expected, PixelPetRules.ParseSpecies(raw));
        Assert.Equal(expectedKey, PixelPetRules.NormalizeSpecies(raw));
    }

    [Fact]
    public void EverySpeciesHasAValidUniqueFixtureAndAlignedFace()
    {
        Assert.Equal(20, PixelPetRules.GridSize);
        Assert.Equal(10, PixelPetArt.All.Count);
        var seen = new HashSet<string>();
        var palettes = new HashSet<(uint, uint, uint)>();
        foreach (var design in PixelPetArt.All)
        {
            Assert.Equal(PixelPetRules.GridSize, design.Rows.Length);
            Assert.All(design.Rows, row => Assert.Equal(PixelPetRules.GridSize, row.Length));
            Assert.All(design.Rows, row => Assert.All(row, c => Assert.Contains(c, ".#bswhap")));
            Assert.True(seen.Add(string.Join("\n", design.Rows)), $"{design.Species} sprite is duplicated");
            var face = design.Face;
            Assert.True(design.Rows[face.EyeTopY][face.EyeLeftX] is 'b' or 's', $"{design.Species} left eye is off the body");
            Assert.True(design.Rows[face.EyeTopY][face.EyeRightX] is 'b' or 's', $"{design.Species} right eye is off the body");
            Assert.True(design.Rows[face.EyeTopY + 1][face.EyeLeftX] is 'b' or 's', $"{design.Species} left eye is off the body");
            Assert.True(design.Rows[face.EyeTopY + 1][face.EyeRightX] is 'b' or 's', $"{design.Species} right eye is off the body");
            Assert.True(design.Rows[face.MouthY][face.MouthX] is 'b' or 's', $"{design.Species} mouth is off the body");
            Assert.True(design.Rows[face.MouthY][face.MouthX + 1] is 'b' or 's', $"{design.Species} mouth is off the body");
            Assert.All(face.CheekColumns, x => Assert.InRange(x, 0, PixelPetRules.GridSize - 1));
            Assert.All(face.CheekColumns, x => Assert.True(design.Rows[face.CheekRow][x] is 'b' or 's', $"{design.Species} cheek is off the body"));
            Assert.NotEqual(design.BodyColor, design.ShadeColor);
            Assert.True(palettes.Add((design.BodyColor, design.ShadeColor, design.AccentColor)),
                $"{design.Species} reuses another species palette");
        }
        Assert.True(PixelPetArt.Get(PixelPetSpecies.Dragon).Species == PixelPetSpecies.Dragon);
        Assert.Equal(PixelPetSpecies.Cat, PixelPetArt.Get((PixelPetSpecies)99).Species);
    }

    [Fact]
    public void DragonSpriteHasWingsHornsSpikesAndTail()
    {
        var dragon = PixelPetArt.Get(PixelPetSpecies.Dragon);
        int Wings() => dragon.Rows.Sum(row => row.Count(c => c == 'w'));
        int Horns() => dragon.Rows.Sum(row => row.Count(c => c == 'h'));
        Assert.True(Wings() >= 20, $"Dragon needs spread wings, found {Wings()} wing cells");
        Assert.True(Horns() >= 6, $"Dragon needs horns and back spikes, found {Horns()} horn cells");
        Assert.True(dragon.Rows[0].Count(c => c == '#') >= 2, "Dragon needs two horn tips at the top row");
        bool tail = false;
        for (int y = 13; y <= 15 && !tail; y++)
            for (int x = 0; x <= 3; x++)
                if (dragon.Rows[y][x] is 'b' or 'h' or '#') tail = true;
        Assert.True(tail, "Dragon needs a tail on the left side");
        Assert.NotEqual(0u, dragon.WingColor);
        Assert.NotEqual(0u, dragon.HornColor);
        Assert.NotEqual(dragon.WingColor, dragon.BodyColor);
    }

    [Fact]
    public void TwentyGridScalesInWholeCells()
    {
        Assert.Equal(1, PixelPetRules.GetCellSize(20));
        Assert.Equal(1, PixelPetRules.GetCellSize(22));
        Assert.Equal(1, PixelPetRules.GetCellSize(39.9));
        Assert.Equal(2, PixelPetRules.GetCellSize(40));
        Assert.Equal(3, PixelPetRules.GetCellSize(60));
        Assert.Equal(1, PixelPetRules.GetCellSize(0));
        Assert.Equal(1, PixelPetRules.GetCellSize(double.NaN));
    }

    [Theory]
    [InlineData(PixelPetSpecies.Cat, PixelPetActivity.Butterfly)]
    [InlineData(PixelPetSpecies.Dragon, PixelPetActivity.Flame)]
    [InlineData(PixelPetSpecies.Fox, PixelPetActivity.Hop)]
    [InlineData(PixelPetSpecies.Bunny, PixelPetActivity.Hop)]
    [InlineData(PixelPetSpecies.Owl, PixelPetActivity.Hoot)]
    [InlineData(PixelPetSpecies.Puppy, PixelPetActivity.Ball)]
    [InlineData(PixelPetSpecies.Panda, PixelPetActivity.Bamboo)]
    [InlineData(PixelPetSpecies.Frog, PixelPetActivity.Fly)]
    [InlineData(PixelPetSpecies.Penguin, PixelPetActivity.Slide)]
    [InlineData(PixelPetSpecies.Unicorn, PixelPetActivity.Sparkle)]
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
