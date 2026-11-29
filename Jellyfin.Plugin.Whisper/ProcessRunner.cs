using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Whisper;

/// <summary>
/// Runs external tools (ffmpeg, ffprobe, whisper-cli) and captures their output.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>
    /// Runs a process to completion, killing it if <paramref name="cancellationToken"/> fires.
    /// Each argument is passed as-is, so paths and titles containing quotes or spaces need no escaping.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        // Kill the process if cancellation is requested (e.g. server shutdown).
        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process may have already exited.
            }
        });

        // Read stdout/stderr asynchronously to prevent buffer deadlocks.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return new ProcessResult(
            process.ExitCode,
            await stdoutTask.ConfigureAwait(false),
            await stderrTask.ConfigureAwait(false));
    }

    /// <summary>
    /// Same as <see cref="RunAsync"/>, but logs stderr to both logs when the process fails.
    /// </summary>
    public static async Task<int> RunLoggedAsync(
        string fileName,
        IEnumerable<string> arguments,
        string processName,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var result = await RunAsync(fileName, arguments, cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            logger.LogError(
                "{ProcessName} failed (exit code {ExitCode}). stderr:\n{Stderr}",
                processName,
                result.ExitCode,
                result.Stderr);
            WhisperFileLogger.Error($"{processName} failed (exit code {result.ExitCode}). stderr: {result.Stderr}");
        }

        return result.ExitCode;
    }

    internal sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);
}
