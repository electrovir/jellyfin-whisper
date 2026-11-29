using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Jellyfin.Plugin.Whisper;

/// <summary>
/// Simple file logger that appends whisper-related log lines to a dedicated log file
/// next to the plugin DLL, so they can be shared without copying the entire Jellyfin log.
/// </summary>
public static class WhisperFileLogger
{
    private static readonly TimeSpan MaxLineAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromDays(1);

    private static readonly object Lock = new();
    private static string? _logPath;
    private static DateTime _lastPruneUtc = DateTime.MinValue;

    /// <summary>
    /// Gets the path to the whisper log file.
    /// </summary>
    public static string LogPath
    {
        get
        {
            if (_logPath == null)
            {
                var dllDir = Path.GetDirectoryName(typeof(WhisperFileLogger).Assembly.Location)
                    ?? Environment.CurrentDirectory;
                _logPath = Path.Combine(dllDir, "whisper.log");
            }

            return _logPath;
        }
    }

    /// <summary>
    /// Appends a timestamped log line to the whisper log file. Lines older than a week are pruned.
    /// </summary>
    public static void Log(string level, string message)
    {
        try
        {
            var line = $"[{DateTime.UtcNow:O}] [{level}] {message}{Environment.NewLine}";
            lock (Lock)
            {
                if (DateTime.UtcNow - _lastPruneUtc > PruneInterval)
                {
                    _lastPruneUtc = DateTime.UtcNow;
                    PruneOldLines();
                }

                System.IO.File.AppendAllText(LogPath, line);
            }
        }
        catch
        {
            // Don't let logging failures crash the plugin.
        }
    }

    private static void PruneOldLines()
    {
        if (!System.IO.File.Exists(LogPath))
        {
            return;
        }

        var cutoff = DateTime.UtcNow - MaxLineAge;
        var kept = new List<string>();
        var keepCurrent = false;

        foreach (var line in System.IO.File.ReadLines(LogPath))
        {
            // Untimestamped lines continue the previous entry (multi-line stderr), so they share its fate.
            var closeBracket = line.IndexOf(']', StringComparison.Ordinal);
            if (line.StartsWith('[')
                && closeBracket > 0
                && DateTime.TryParse(
                    line.AsSpan(1, closeBracket - 1),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var timestamp))
            {
                keepCurrent = timestamp >= cutoff;
            }

            if (keepCurrent)
            {
                kept.Add(line);
            }
        }

        System.IO.File.WriteAllLines(LogPath, kept);
    }

    /// <summary>
    /// Logs an informational message.
    /// </summary>
    public static void Info(string message) => Log("INF", message);

    /// <summary>
    /// Logs an error message.
    /// </summary>
    public static void Error(string message) => Log("ERR", message);
}
