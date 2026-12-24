using System;

namespace VNotch.Services;

public enum PixelPetMood
{
    Idle,
    Playing,
    Nap,
    Happy,
    Sleepy
}

public enum PixelPetSpecies
{
    Cat,
    Dragon,
    Fox,
    Bunny,
    Owl,
    Puppy,
    Panda,
    Frog,
    Penguin,
    Unicorn
}

public enum PixelPetActivity
{
    None,
    Butterfly,
    Flame,
    Hop,
    Hoot,
    Ball,
    Bamboo,
    Fly,
    Slide,
    Sparkle
}

public readonly record struct PixelPetInput(
    bool HasMedia,
    bool IsPlaying,
    bool IsCharging,
    bool IsLowBattery,
    bool TimerDone,
    bool ReduceMotion = false);

public static class PixelPetRules
{
    public const int GridSize = 20;
    public const double FrameIntervalSeconds = 1.0 / 12.0;
    public const double TimerDoneSeconds = 6.0;
    public const double PetReactionSeconds = 1.0;
    public const double WaveSeconds = 1.2;
    public const double ActivityCycleSeconds = 7.5;
    public const double ActivitySeconds = 1.8;
    public const double TrickSeconds = 1.2;

    public static PixelPetMood SelectMood(PixelPetInput input)
    {
        if (input.TimerDone) return PixelPetMood.Happy;
        if (input.IsCharging) return PixelPetMood.Happy;
        if (input.IsLowBattery) return PixelPetMood.Sleepy;
        if (input.IsPlaying) return PixelPetMood.Playing;
        if (input.HasMedia) return PixelPetMood.Nap;
        return PixelPetMood.Idle;
    }

    public static bool UsesStaticFrame(bool reduceMotion) => reduceMotion;

    public static int GetCellSize(double boxSize)
    {
        if (!double.IsFinite(boxSize) || boxSize <= 0) return 1;
        return Math.Max(1, (int)Math.Floor(boxSize / GridSize));
    }

    public static bool ShouldAnimate(bool isLoaded, bool isVisible, bool hostVisible, bool reduceMotion) =>
        isLoaded && isVisible && hostVisible && !reduceMotion;

    public static double GetBobOffsetPixels(PixelPetMood mood, double seconds, bool reduceMotion)
    {
        if (reduceMotion || mood != PixelPetMood.Playing) return 0;
        return Math.Round(Math.Sin(seconds * Math.PI * 2.0 / 1.2));
    }

    public static PixelPetSpecies ParseSpecies(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            "dragon" => PixelPetSpecies.Dragon,
            "fox" => PixelPetSpecies.Fox,
            "bunny" => PixelPetSpecies.Bunny,
            "owl" => PixelPetSpecies.Owl,
            "puppy" => PixelPetSpecies.Puppy,
            "panda" => PixelPetSpecies.Panda,
            "frog" => PixelPetSpecies.Frog,
            "penguin" => PixelPetSpecies.Penguin,
            "unicorn" => PixelPetSpecies.Unicorn,
            _ => PixelPetSpecies.Cat
        };

    public static string GetSpeciesKey(PixelPetSpecies species) => species switch
    {
        PixelPetSpecies.Dragon => "dragon",
        PixelPetSpecies.Fox => "fox",
        PixelPetSpecies.Bunny => "bunny",
        PixelPetSpecies.Owl => "owl",
        PixelPetSpecies.Puppy => "puppy",
        PixelPetSpecies.Panda => "panda",
        PixelPetSpecies.Frog => "frog",
        PixelPetSpecies.Penguin => "penguin",
        PixelPetSpecies.Unicorn => "unicorn",
        _ => "cat"
    };

    public static string NormalizeSpecies(string? value) => GetSpeciesKey(ParseSpecies(value));

    public static PixelPetActivity SelectActivity(
        PixelPetSpecies species,
        PixelPetMood mood,
        double seconds,
        bool reduceMotion)
    {
        if (reduceMotion || !double.IsFinite(seconds) || seconds < 0) return PixelPetActivity.None;
        if (mood is PixelPetMood.Nap or PixelPetMood.Sleepy) return PixelPetActivity.None;
        double phase = seconds % ActivityCycleSeconds;
        if (phase >= ActivitySeconds) return PixelPetActivity.None;
        bool alternate = ((int)Math.Floor(seconds / ActivityCycleSeconds) & 1) == 1;
        return (species, alternate) switch
        {
            (PixelPetSpecies.Dragon, false) => PixelPetActivity.Flame,
            (PixelPetSpecies.Cat, false) => PixelPetActivity.Butterfly,
            (PixelPetSpecies.Fox, true) => PixelPetActivity.Butterfly,
            (PixelPetSpecies.Bunny, true) => PixelPetActivity.Butterfly,
            (PixelPetSpecies.Owl, false) => PixelPetActivity.Hoot,
            (PixelPetSpecies.Puppy, false) => PixelPetActivity.Ball,
            (PixelPetSpecies.Panda, false) => PixelPetActivity.Bamboo,
            (PixelPetSpecies.Frog, false) => PixelPetActivity.Fly,
            (PixelPetSpecies.Penguin, false) => PixelPetActivity.Slide,
            (PixelPetSpecies.Unicorn, false) => PixelPetActivity.Sparkle,
            _ => PixelPetActivity.Hop
        };
    }

    public static int GetSlidePixels(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return 0;
        return (int)Math.Round(Math.Sin(seconds * 7.0));
    }

    public static int GetHopPixels(double elapsedSeconds, double durationSeconds)
    {
        if (!double.IsFinite(elapsedSeconds) || !double.IsFinite(durationSeconds) ||
            durationSeconds <= 0 || elapsedSeconds < 0 || elapsedSeconds >= durationSeconds)
            return 0;
        return -(int)Math.Round(Math.Abs(Math.Sin(elapsedSeconds / durationSeconds * Math.PI * 2.0)) * 2.0);
    }
}
