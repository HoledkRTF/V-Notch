using System;
using System.Collections.Generic;
using VNotch.Services;
using VNotch.UI;
using Xunit;

namespace VNotch.Tests;

public sealed class LyricRepairPolicyTests
{
    private static List<LyricLine> LineRecord(params string[] times)
    {
        var lines = new List<LyricLine>();
        foreach (string time in times)
        {
            string[] parts = time.Split(':');
            double seconds = double.Parse(parts[0]) * 60 + double.Parse(parts[1]);
            lines.Add(new LyricLine(TimeSpan.FromSeconds(seconds), "line " + lines.Count));
        }
        return lines;
    }

    private static List<LyricLine> WordRecord(double endSeconds)
    {
        return
        [
            new LyricLine(
                TimeSpan.FromSeconds(1),
                "hello world",
                [
                    new LyricWord(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 0, 5),
                    new LyricWord(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(endSeconds), 6, 5),
                ]),
        ];
    }

    [Fact]
    public void GradesSpanFitAgainstTrackDuration()
    {
        List<LyricLine> nearEnd = LineRecord("5:00");
        List<LyricLine> loose = LineRecord("4:10");
        List<LyricLine> shortCut = LineRecord("3:00");

        Assert.Equal(LyricsFitGrade.Verified, LyricRepairPolicy.GradeFit(nearEnd, 300));
        Assert.Equal(LyricsFitGrade.Unverified, LyricRepairPolicy.GradeFit(nearEnd, 0));
        Assert.Equal(LyricsFitGrade.Partial, LyricRepairPolicy.GradeFit(loose, 300));
        Assert.Equal(LyricsFitGrade.Unfit, LyricRepairPolicy.GradeFit(shortCut, 300));
    }

    [Fact]
    public void NeverReplacesVerifiedOrGoodWordSyncedRecord()
    {
        List<LyricLine> verifiedLine = LineRecord("5:00");
        List<LyricLine> verifiedWords = WordRecord(300);
        List<LyricLine> candidate = LineRecord("5:00");

        Assert.False(LyricRepairPolicy.IsBetterCandidate(verifiedLine, 300, candidate, 300));
        Assert.False(LyricRepairPolicy.IsBetterCandidate(verifiedWords, 300, candidate, 300));
        Assert.True(LyricRepairPolicy.IsProtected(verifiedLine, 300, out _));
        Assert.True(LyricRepairPolicy.IsProtected(verifiedWords, 300, out _));

        List<LyricLine> partialWords = WordRecord(260);
        Assert.True(LyricRepairPolicy.IsProtected(partialWords, 300, out _));
        Assert.False(LyricRepairPolicy.IsBetterCandidate(partialWords, 300, verifiedLine, 300));
    }

    [Fact]
    public void ReplacesUnfitRecordWithBetterFitAndIgnoresWorse()
    {
        List<LyricLine> unfit = LineRecord("3:00");
        List<LyricLine> verified = LineRecord("5:00");

        Assert.True(LyricRepairPolicy.IsBetterCandidate(unfit, 300, verified, 300));
        Assert.False(LyricRepairPolicy.IsBetterCandidate(verified, 300, unfit, 300));
        Assert.True(LyricRepairPolicy.HasPoorSpan(unfit, 300));
        Assert.False(LyricRepairPolicy.HasPoorSpan(verified, 300));
    }

    [Fact]
    public void AcceptsStudioFitCheckedAgainstAlternateDurationGuess()
    {
        List<LyricLine> videoCut = LineRecord("3:00");
        List<LyricLine> studioRecord = LineRecord("4:00");

        // Video metadata says 5:00, but audio alignment found a 4:00 studio reference.
        Assert.True(LyricRepairPolicy.IsBetterCandidate(videoCut, 300, studioRecord, 240));
        Assert.Equal(LyricsFitGrade.Verified, LyricRepairPolicy.GradeFit(studioRecord, 240));

        // A missing record (for example when the initial video-duration fetch missed)
        // is always replaced by the studio-duration record.
        Assert.True(LyricRepairPolicy.IsBetterCandidate(null, 300, studioRecord, 240));
    }

    [Fact]
    public void StudioDurationMismatchTriggersRepairOnlyForUnprotectedRecords()
    {
        // A plain record spread over a 317 s fetch spans about 279.6 s and does
        // not fit the 183 s studio reference found by audio alignment.
        List<LyricLine> spread = LineRecord("4:39.6");
        Assert.True(LyricRepairPolicy.NeedsRepairForStudioDuration(spread, 185, 183));
        Assert.False(LyricRepairPolicy.NeedsRepairForStudioDuration(WordRecord(183), 185, 183));
        Assert.False(LyricRepairPolicy.NeedsRepairForStudioDuration(LineRecord("3:03"), 185, 183));
        Assert.False(LyricRepairPolicy.NeedsRepairForStudioDuration(spread, 185, 0));
    }

    [Fact]
    public void StudioDurationMismatchUnprotectsVideoVerifiedWrongLyrics()
    {
        // BetterLyrics returned Car Radio (264.3s) for Drag Path's 265s official video,
        // while audio alignment proved the underlying studio track is 224s.
        List<LyricLine> carRadio = LineRecord("4:24.3");
        List<LyricLine> dragPathWord = WordRecord(224);

        Assert.True(LyricRepairPolicy.IsProtected(carRadio, 265, out _));
        Assert.True(LyricRepairPolicy.NeedsRepairForStudioDuration(carRadio, 265, 224, hasCaptionMatch: false));
        Assert.False(LyricRepairPolicy.NeedsRepairForStudioDuration(carRadio, 265, 224, hasCaptionMatch: true));
        Assert.False(LyricRepairPolicy.NeedsRepairForStudioDuration(dragPathWord, 265, 224, hasCaptionMatch: false));

        // When evaluated against the accepted studio duration (224s), the real
        // word-timed Drag Path record beats Car Radio (Partial at 264.3s vs 224s).
        Assert.True(LyricRepairPolicy.IsBetterCandidate(carRadio, 224, dragPathWord, 224));
    }
}
