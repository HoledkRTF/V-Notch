using System;
using System.IO;
using VNotch.Models;
using VNotch.Services;
using Xunit;

namespace VNotch.Tests;

public sealed class DiagnosticCareTests
{
    [Fact]
    public void LyricsDiagnosticLog_RotatesBySizeAndKeepsTheFileLimit()
    {
        string directory = Path.Combine(Path.GetTempPath(), "VNotchTests", Guid.NewGuid().ToString("N"));
        string current = Path.Combine(directory, LyricsDiagnosticLog.FileName);
        string lastMessage = string.Empty;
        try
        {
            for (int index = 0; index < 20; index++)
            {
                lastMessage = $"entry-{index}-" + new string('x', 30);
                LyricsDiagnosticLog.Append(lastMessage, directory, maxBytes: 140, keepFiles: 3);
            }

            string[] files = Directory.GetFiles(directory, LyricsDiagnosticLog.FileName + "*");
            Assert.Equal(3, files.Length);
            Assert.False(File.Exists(current + ".3"));
            foreach (string file in files)
            {
                Assert.True(new FileInfo(file).Length <= 180, $"{file} grew to {new FileInfo(file).Length} bytes");
            }
            Assert.Contains(lastMessage, File.ReadAllText(current));
            Assert.DoesNotContain("entry-0-", File.ReadAllText(current));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void ScrubLine_RemovesTrackNamesAndLyricTextButKeepsTimingAndReasons()
    {
        const string line = "[12:00:00.000] LINE track=\"Artist|Secret Song\" prov=\"LRCLIB\" pos=12.34s lineAt=12.00s map=Provider(None) text=\"A private lyric line\"";
        string scrubbed = DiagnosticExportService.ScrubLine(line);

        Assert.DoesNotContain("Artist", scrubbed);
        Assert.DoesNotContain("Secret Song", scrubbed);
        Assert.DoesNotContain("private lyric", scrubbed);
        Assert.Contains("track=\"[redacted]\"", scrubbed);
        Assert.Contains("text=\"[redacted]\"", scrubbed);
        Assert.Contains("prov=\"LRCLIB\"", scrubbed);
        Assert.Contains("pos=12.34s lineAt=12.00s map=Provider(None)", scrubbed);

        const string fetch = "[12:00:00.000] FETCH track=\"Artist|Secret Song\" status=miss reason=\"no provider returned synced lyrics\"";
        string scrubbedFetch = DiagnosticExportService.ScrubLine(fetch);
        Assert.DoesNotContain("Secret Song", scrubbedFetch);
        Assert.Contains("status=miss reason=\"no provider returned synced lyrics\"", scrubbedFetch);
    }

    [Fact]
    public void BuildReport_IncludesSummaryAndScrubsLogsWhenRequested()
    {
        string directory = Path.Combine(Path.GetTempPath(), "VNotchTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string appLogPath = Path.Combine(directory, "app.log");
        try
        {
            File.WriteAllLines(Path.Combine(directory, LyricsDiagnosticLog.FileName),
            [
                "[12:00:00.000] LINE track=\"Artist|Secret Song\" prov=\"LRCLIB\" pos=12.34s text=\"A private lyric line\"",
            ]);
            File.WriteAllLines(appLogPath, ["startup ok", "track=\"Artist|Secret Song\""]);

            var settings = new NotchSettings
            {
                EnableDiagnosticLogging = false,
                EnableLocalOnlyMode = true,
                ScrubDiagnosticLogs = true,
            };

            string scrubbed = DiagnosticExportService.BuildReport(
                settings,
                scrubSensitive: true,
                appDataDirectory: directory,
                appLogPath: appLogPath,
                version: "2.6.1-test",
                dllHash: "abc123");

            Assert.Contains("Version: 2.6.1-test", scrubbed);
            Assert.Contains("Rust DLL SHA-256: abc123", scrubbed);
            Assert.Contains("Diagnostic logging: off", scrubbed);
            Assert.Contains("Scrub private text: on", scrubbed);
            Assert.Contains("Strict local-only mode: on", scrubbed);
            Assert.Contains("prov=\"LRCLIB\"", scrubbed);
            Assert.Contains("pos=12.34s", scrubbed);
            Assert.Contains("startup ok", scrubbed);
            Assert.DoesNotContain("Secret Song", scrubbed);
            Assert.DoesNotContain("private lyric", scrubbed);

            string raw = DiagnosticExportService.BuildReport(
                settings,
                scrubSensitive: false,
                appDataDirectory: directory,
                appLogPath: appLogPath,
                version: "2.6.1-test",
                dllHash: "abc123");
            Assert.Contains("Secret Song", raw);
            Assert.Contains("private lyric", raw);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
