using System;
using System.IO;
using System.Text;

namespace VNotch.Services;

/// <summary>
/// Size-bounded writer for <c>%APPDATA%/V-Notch/lyrics-diag.log</c>.
/// Keeps the current file plus two rotated copies.
/// </summary>
internal static class LyricsDiagnosticLog
{
    internal const string FileName = "lyrics-diag.log";
    internal const long DefaultMaxBytes = 1_600_000;
    internal const int DefaultKeepFiles = 3;

    private static readonly object Gate = new();

    internal static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "V-Notch");

    internal static string DefaultPath => Path.Combine(DefaultDirectory, FileName);

    internal static void Append(string message)
        => Append(message, DefaultDirectory, DefaultMaxBytes, DefaultKeepFiles);

    internal static void Append(string message, string directory, long maxBytes, int keepFiles)
    {
        try
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n";
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            lock (Gate)
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, FileName);
                RotateIfNeeded(path, bytes.Length, maxBytes, keepFiles);
                using var stream = new FileStream(
                    path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch
        {
            // Diagnostics must never break playback.
        }
    }

    internal static void RotateIfNeeded(string path, long incomingBytes, long maxBytes, int keepFiles)
    {
        if (!File.Exists(path))
        {
            return;
        }

        long currentBytes = new FileInfo(path).Length;
        if (maxBytes <= 0 || currentBytes + incomingBytes <= maxBytes)
        {
            return;
        }

        if (keepFiles <= 1)
        {
            File.Delete(path);
            return;
        }

        string oldest = $"{path}.{keepFiles - 1}";
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (int index = keepFiles - 2; index >= 1; index--)
        {
            string source = $"{path}.{index}";
            if (!File.Exists(source))
            {
                continue;
            }

            string destination = $"{path}.{index + 1}";
            File.Move(source, destination, overwrite: true);
        }

        File.Move(path, $"{path}.1", overwrite: true);
    }
}
