using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using VNotch.Models;

namespace VNotch.Services;

/// <summary>
/// Builds a short, optionally scrubbed support report from app and lyric logs.
/// </summary>
internal static class DiagnosticExportService
{
    private const int LyricsLogTailLines = 60;
    private const int AppLogTailLines = 40;
    private const int MaxLineLength = 400;

    private static readonly Regex PrivateKeyValueRegex = new(
        @"(?<key>\b(?:track|text|title|artist|album|song|query|trackKey)\b)\s*=\s*(?:""[^""]*""|'[^']*')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TextTailRegex = new(
        @"(?<key>\btext\b)\s*=\s*"".*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string ScrubLine(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return line;
        }

        string result = TextTailRegex.Replace(line, match => $"{match.Groups["key"].Value}=\"[redacted]\"");
        return PrivateKeyValueRegex.Replace(result, match => $"{match.Groups["key"].Value}=\"[redacted]\"");
    }

    internal static string BuildReport(
        NotchSettings settings,
        bool scrubSensitive,
        string? appDataDirectory = null,
        string? appLogPath = null,
        string? version = null,
        string? dllHash = null)
    {
        string appData = appDataDirectory ?? LyricsDiagnosticLog.DefaultDirectory;
        string lyricsLogPath = Path.Combine(appData, LyricsDiagnosticLog.FileName);
        string appLog = appLogPath ?? RuntimeLog.LogPath;
        string resolvedVersion = version ?? AppVersion.Current;
        string resolvedHash = dllHash ?? ComputeRustDllHash();

        var report = new StringBuilder();
        report.AppendLine("V-Notch diagnostics");
        report.AppendLine($"Version: {resolvedVersion}");
        report.AppendLine($"Rust DLL SHA-256: {resolvedHash}");
        report.AppendLine($"Diagnostic logging: {OnOff(settings.EnableDiagnosticLogging)}");
        report.AppendLine($"Scrub private text: {OnOff(scrubSensitive)}");
        report.AppendLine($"Strict local-only mode: {OnOff(settings.EnableLocalOnlyMode)}");
        report.AppendLine($"Online lyrics: {OnOff(settings.EnableOnlineLyrics)}");
        report.AppendLine($"Online artwork lookup: {OnOff(settings.EnableOnlineArtworkLookup)}");
        report.AppendLine($"Browser URL inspection: {OnOff(settings.EnableBrowserUrlInspection)}");
        report.AppendLine($"Privacy indicators: {OnOff(settings.EnablePrivacyIndicators)}");
        report.AppendLine($"Invisible mode: {OnOff(settings.InvisibleMode)}");
        report.AppendLine($"Debug mode: {OnOff(settings.EnableDebugMode)}");

        AppendLogSection(report, "Recent lyric diagnostics", lyricsLogPath, LyricsLogTailLines, scrubSensitive);
        AppendLogSection(report, "Recent application log", appLog, AppLogTailLines, scrubSensitive);
        return report.ToString();
    }

    private static void AppendLogSection(
        StringBuilder report,
        string title,
        string path,
        int maxLines,
        bool scrubSensitive)
    {
        report.AppendLine();
        report.AppendLine($"{title} (last {maxLines} lines):");
        IReadOnlyList<string> lines = ReadTailLines(path, maxLines);
        if (lines.Count == 0)
        {
            report.AppendLine("  (none)");
            return;
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Length > MaxLineLength ? rawLine[..MaxLineLength] + "..." : rawLine;
            report.AppendLine(scrubSensitive ? ScrubLine(line) : line);
        }
    }

    private static IReadOnlyList<string> ReadTailLines(string path, int maxLines)
    {
        var lines = new Queue<string>(maxLines);
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return [];
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                if (lines.Count == maxLines)
                {
                    lines.Dequeue();
                }
                lines.Enqueue(line);
            }
        }
        catch
        {
            return [];
        }

        return [.. lines];
    }

    private static string ComputeRustDllHash()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "vnotch_rust.dll");
            if (!File.Exists(path))
            {
                return "unavailable";
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return "unavailable";
        }
    }

    private static string OnOff(bool enabled) => enabled ? "on" : "off";
}
