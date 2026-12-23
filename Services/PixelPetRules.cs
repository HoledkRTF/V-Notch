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

public readonly record struct PixelPetInput(
    bool HasMedia,
    bool IsPlaying,
    bool IsCharging,
    bool IsLowBattery,
    bool TimerDone,
    bool ReduceMotion = false);

public static class PixelPetRules
{
    public const int GridSize = 16;
    public const double FrameIntervalSeconds = 1.0 / 12.0;
    public const double TimerDoneSeconds = 6.0;
    public const double PetReactionSeconds = 1.0;
    public const double WaveSeconds = 1.2;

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

    public static bool ShouldAnimate(bool isLoaded, bool isVisible, bool hostVisible, bool reduceMotion) =>
        isLoaded && isVisible && hostVisible && !reduceMotion;

    public static double GetBobOffsetPixels(PixelPetMood mood, double seconds, bool reduceMotion)
    {
        if (reduceMotion || mood != PixelPetMood.Playing) return 0;
        return Math.Round(Math.Sin(seconds * Math.PI * 2.0 / 1.2));
    }
}
