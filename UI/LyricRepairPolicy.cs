using System;
using System.Collections.Generic;
using VNotch.Services;

namespace VNotch.UI;

internal enum LyricsFitGrade
{
    Unfit = 0,
    Unverified = 1,
    Partial = 2,
    Verified = 3,
}

/// <summary>
/// Pure rules for automatic lyric repair. The app uses these rules to decide
/// when a lyric record is worth replacing and which retry mode comes next.
/// Good verified or word-synced records are never replaced.
/// </summary>
internal static class LyricRepairPolicy
{
    public static LyricsFitGrade GradeFit(IReadOnlyList<LyricLine> lines, int durationSec)
    {
        if (lines.Count == 0 || durationSec <= 0) return LyricsFitGrade.Unverified;
        double spanEndSec = SpanEndSec(lines);
        if (spanEndSec <= 0) return LyricsFitGrade.Unverified;
        double duration = durationSec;
        double uncovered = duration - spanEndSec;
        if (uncovered > 50.0 && uncovered * 5.0 > duration) return LyricsFitGrade.Unfit;
        double tolerance = Math.Max(duration * 0.10, 12.0);
        return Math.Abs(uncovered) <= tolerance ? LyricsFitGrade.Verified : LyricsFitGrade.Partial;
    }

    public static bool IsProtected(IReadOnlyList<LyricLine> lines, int durationSec, out LyricsFitGrade fit)
    {
        fit = GradeFit(lines, durationSec);
        if (fit == LyricsFitGrade.Verified) return true;
        return HasWords(lines) && fit >= LyricsFitGrade.Partial;
    }

    public static bool HasPoorSpan(IReadOnlyList<LyricLine> lines, int durationSec)
    {
        if (lines.Count == 0 || durationSec <= 0) return false;
        if (GradeFit(lines, durationSec) == LyricsFitGrade.Unfit) return true;
        double spanEndSec = SpanEndSec(lines);
        return spanEndSec > 0 && spanEndSec < durationSec * 0.80;
    }

    public static bool NeedsRepairForStudioDuration(
        IReadOnlyList<LyricLine> lines,
        int trackDurationSec,
        int studioDurationSec,
        bool hasCaptionMatch = false)
    {
        if (studioDurationSec <= 0 || lines.Count == 0) return false;
        bool studioDurationDiffers = trackDurationSec > 0 && Math.Abs(studioDurationSec - trackDurationSec) >= 5;
        if (!studioDurationDiffers && IsProtected(lines, trackDurationSec, out _)) return false;
        if (studioDurationDiffers && hasCaptionMatch) return false;
        return GradeFit(lines, studioDurationSec) != LyricsFitGrade.Verified;
    }

    public static bool IsBetterCandidate(
        IReadOnlyList<LyricLine>? current,
        int currentDurationSec,
        IReadOnlyList<LyricLine> candidate,
        int candidateDurationSec)
    {
        if (candidate.Count == 0) return false;
        if (current == null || current.Count == 0) return true;
        LyricsFitGrade currentFit = GradeFit(current, currentDurationSec);
        if (currentFit == LyricsFitGrade.Verified) return false;
        bool currentWords = HasWords(current);
        if (currentWords && currentFit >= LyricsFitGrade.Partial) return false;
        LyricsFitGrade candidateFit = GradeFit(candidate, candidateDurationSec);
        if (candidateFit != currentFit) return candidateFit > currentFit;
        int currentTier = currentWords ? 2 : 1;
        int candidateTier = HasWords(candidate) ? 2 : 1;
        return candidateTier > currentTier;
    }

    public static double SpanEndSec(IReadOnlyList<LyricLine> lines)
    {
        double end = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            LyricLine line = lines[i];
            double lineEnd = line.Time.TotalSeconds;
            if (line.Words is { Length: > 0 } words)
            {
                double lastWordEnd = words[^1].End.TotalSeconds;
                if (lastWordEnd > lineEnd) lineEnd = lastWordEnd;
            }
            if (lineEnd > end) end = lineEnd;
        }
        return end;
    }

    public static bool HasWords(IReadOnlyList<LyricLine> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Words is { Length: > 0 }) return true;
        }
        return false;
    }
}
