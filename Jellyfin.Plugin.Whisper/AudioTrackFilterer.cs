using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Whisper;

/// <summary>
/// Creates filtered (muted) copies of English audio tracks in MKV files.
/// Reads EDL mute timestamps and uses ffmpeg to add new audio tracks with
/// volume=0 applied at the muted regions. Original tracks are preserved.
/// </summary>
public class AudioTrackFilterer
{
    private const string FilteredTrackPrefix = "(filtered) ";

    /// <summary>
    /// Stream tag marking the original track that was default before filtering, so removal can hand default back.
    /// </summary>
    private const string WasDefaultTag = "WHISPER_WAS_DEFAULT";

    private readonly string _ffmpegPath;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AudioTrackFilterer"/> class.
    /// </summary>
    public AudioTrackFilterer(string ffmpegPath, ILogger logger)
    {
        _ffmpegPath = ffmpegPath;
        _logger = logger;
    }

    /// <summary>
    /// Adds filtered audio tracks to the media file for each English audio track.
    /// Reads mute regions from the EDL file and applies volume=0 at those timestamps.
    /// </summary>
    public async Task FilterAsync(string mediaPath, string edlPath, CancellationToken cancellationToken)
    {
        var muteRegions = System.IO.File.Exists(edlPath) ? ParseEdl(edlPath) : new List<MuteRegion>();
        var whisperDir = Path.GetDirectoryName(edlPath)!;
        var probeOutput = await ProbeAudioStreamsAsync(mediaPath, cancellationToken).ConfigureAwait(false);

        // Remove filtered tracks from an earlier run first, including when the new EDL mutes nothing.
        var existingFilteredStreams = probeOutput.Streams.Where(IsFilteredTrack).ToList();
        if (existingFilteredStreams.Count > 0)
        {
            WhisperFileLogger.Info($"Removing {existingFilteredStreams.Count} existing filtered track(s) from: {mediaPath}");
            await RemoveFilteredTracksAsync(mediaPath, probeOutput.Streams, probeOutput.FormatName, whisperDir, cancellationToken)
                .ConfigureAwait(false);

            // Re-probe after removal to get updated stream indices.
            probeOutput = await ProbeAudioStreamsAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        }

        if (muteRegions.Count == 0)
        {
            WhisperFileLogger.Info($"EDL has no mute regions, skipping audio filtering for: {mediaPath}");
            return;
        }

        var streams = probeOutput.Streams;
        // The mute times come from the main dialogue, so they don't line up with a commentary track.
        var englishStreams = streams.Where(s => IsEnglishTrack(s) && !s.IsCommentary).ToList();
        if (englishStreams.Count == 0)
        {
            WhisperFileLogger.Info($"No English non-commentary audio tracks found, skipping audio filtering for: {mediaPath}");
            return;
        }

        var volumeFilter = BuildVolumeFilter(muteRegions);
        var tempPath = Path.Combine(whisperDir, "filtering.tmp");

        try
        {
            var args = BuildFfmpegArgs(mediaPath, tempPath, streams, englishStreams, volumeFilter, probeOutput.FormatName);
            WhisperFileLogger.Info($"Adding {englishStreams.Count} filtered audio track(s) to: {mediaPath}");

            var exitCode = await ProcessRunner.RunLoggedAsync(_ffmpegPath, args, "ffmpeg-filter", _logger, cancellationToken)
                .ConfigureAwait(false);

            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    $"ffmpeg audio filtering exited with code {exitCode} for: {mediaPath}");
            }

            // Atomic replace: rename temp over original.
            System.IO.File.Move(tempPath, mediaPath, overwrite: true);
            WhisperFileLogger.Info($"Filtered audio tracks added successfully to: {mediaPath}");
        }
        finally
        {
            // Clean up temp file if it still exists (failed run).
            if (System.IO.File.Exists(tempPath))
            {
                try
                {
                    System.IO.File.Delete(tempPath);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up temp file: {Path}", tempPath);
                }
            }
        }
    }

    private async Task RemoveFilteredTracksAsync(
        string mediaPath,
        List<AudioStreamInfo> allStreams,
        string formatName,
        string whisperDir,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(whisperDir, "removing.tmp");

        // Map all streams, then drop the filtered ones by absolute stream index.
        var args = new List<string>
        {
            "-i",
            mediaPath,
            "-map",
            "0",
        };

        var filteredStreams = allStreams.Where(IsFilteredTrack).ToList();
        foreach (var stream in filteredStreams)
        {
            args.Add("-map");
            args.Add($"-0:{stream.Index}");
        }

        // Filtering unset default on the originals, so hand it back to the ones that had it.
        var remainingStreams = allStreams.Where(s => !IsFilteredTrack(s)).ToList();
        var newDefaultIndexes = remainingStreams
            .Select((s, index) => (s, index))
            .Where(pair => pair.s.WasDefault)
            .Select(pair => pair.index)
            .ToList();
        foreach (var index in newDefaultIndexes)
        {
            args.Add($"-metadata:s:a:{index}");
            args.Add($"{WasDefaultTag}=");
        }

        if (newDefaultIndexes.Count == 0)
        {
            // Older versions and containers that drop custom tags have no marker, so fall back to the
            // original the default filtered track was made from. Older titles lack the codec label.
            var defaultFilteredTitle = (filteredStreams.FirstOrDefault(s => s.IsDefault) ?? filteredStreams[0]).Title;
            var fallbackIndex = remainingStreams.FindIndex(s =>
                BuildFilteredTitle(s) == defaultFilteredTitle
                || $"{FilteredTrackPrefix}{GetDisplayTitle(s)}" == defaultFilteredTitle);
            if (fallbackIndex >= 0)
            {
                newDefaultIndexes.Add(fallbackIndex);
            }
        }

        foreach (var index in newDefaultIndexes)
        {
            args.Add($"-disposition:a:{index}");
            args.Add("+default");
        }

        args.Add("-c");
        args.Add("copy");
        args.Add("-f");
        args.Add(formatName);
        args.Add("-y");
        args.Add(tempPath);

        try
        {
            var exitCode = await ProcessRunner.RunLoggedAsync(_ffmpegPath, args, "ffmpeg-remove-filtered", _logger, cancellationToken)
                .ConfigureAwait(false);

            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    $"ffmpeg failed to remove filtered tracks (exit code {exitCode}) for: {mediaPath}");
            }

            System.IO.File.Move(tempPath, mediaPath, overwrite: true);
        }
        finally
        {
            if (System.IO.File.Exists(tempPath))
            {
                try
                {
                    System.IO.File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Best effort cleanup.
                }
            }
        }
    }

    private static List<MuteRegion> ParseEdl(string edlPath)
    {
        var regions = new List<MuteRegion>();

        foreach (var line in System.IO.File.ReadAllLines(edlPath))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var parts = trimmed.Split('\t');
            if (parts.Length >= 3
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end)
                && parts[2] == "1")
            {
                regions.Add(new MuteRegion(start, end));
            }
        }

        return regions;
    }

    private static string BuildVolumeFilter(List<MuteRegion> regions)
    {
        // Chain volume filters: each one mutes a specific time range.
        var filters = regions.Select(r =>
            string.Format(
                CultureInfo.InvariantCulture,
                "volume=enable='between(t,{0:F3},{1:F3})':volume=0",
                r.Start,
                r.End));
        return string.Join(",", filters);
    }

    private static List<string> BuildFfmpegArgs(
        string inputPath,
        string outputPath,
        List<AudioStreamInfo> allStreams,
        List<AudioStreamInfo> englishStreams,
        string volumeFilter,
        string formatName)
    {
        // Strategy:
        // -map 0 copies all existing streams (video, audio, subtitles, etc.)
        // For each English audio stream, we add another -map 0:N to create the filtered copy.
        // The filtered copies are re-encoded (see GetEncoderForCodec) with the volume filter applied.
        // Original streams are copied as-is.

        var args = new List<string>
        {
            "-i",
            inputPath,
            "-map",
            "0",
        };

        // Map each English audio stream again for the filtered version.
        foreach (var stream in englishStreams)
        {
            args.Add("-map");
            args.Add($"0:{stream.Index}");
        }

        // Copy all original streams by default.
        args.Add("-c");
        args.Add("copy");

        // The probe only lists audio streams, so this is the output audio index of the first filtered copy.
        var originalAudioCount = allStreams.Count;

        // Filtered tracks were removed first, which handed default back to the original that had it.
        var defaultStream = englishStreams.FirstOrDefault(s => s.IsDefault) ?? englishStreams[0];

        // Encode and filter each new audio track.
        for (var i = 0; i < englishStreams.Count; i++)
        {
            var outputAudioIndex = originalAudioCount + i;
            var stream = englishStreams[i];
            var channels = stream.Channels > 0 ? stream.Channels : 2;

            // Try to match the original codec; fall back to ac3 for surround or aac for stereo.
            var (encoderCodec, encoderBitrate) = GetEncoderForCodec(stream.CodecName, stream.Profile, channels);

            // AC3 supports at most 5.1 (6 channels); downmix if needed.
            var outputChannels = encoderCodec == "ac3" && channels > 6 ? 6 : channels;

            args.Add($"-c:a:{outputAudioIndex}");
            args.Add(encoderCodec);
            args.Add($"-b:a:{outputAudioIndex}");
            args.Add(encoderBitrate);
            args.Add($"-ac:a:{outputAudioIndex}");
            args.Add(outputChannels.ToString(CultureInfo.InvariantCulture));
            args.Add($"-filter:a:{outputAudioIndex}");
            args.Add(volumeFilter);

            args.Add($"-metadata:s:a:{outputAudioIndex}");
            args.Add($"title={BuildFilteredTitle(stream)}");
            args.Add($"-metadata:s:a:{outputAudioIndex}");
            args.Add("language=eng");

            // Only one filtered track is default. The copy inherits the source's flags, so only toggle default.
            args.Add($"-disposition:a:{outputAudioIndex}");
            args.Add(stream == defaultStream ? "+default" : "-default");
        }

        // Unset default on every original, including a non-English one, so the filtered track is the only default.
        // "-default" changes just that flag; "0" would also clear flags like "comment".
        for (var i = 0; i < originalAudioCount; i++)
        {
            if (allStreams[i].IsDefault)
            {
                args.Add($"-metadata:s:a:{i}");
                args.Add($"{WasDefaultTag}=1");
            }

            args.Add($"-disposition:a:{i}");
            args.Add("-default");
        }

        args.Add("-f");
        args.Add(formatName);
        args.Add("-y");
        args.Add(outputPath);

        return args;
    }

    private static string GetSourceCodecLabel(string codecName, string profile)
    {
        return codecName.ToLowerInvariant() switch
        {
            "ac3" => "Dolby Digital",
            "eac3" => "Dolby Digital Plus",
            "truehd" => "TrueHD",
            "dts" => profile switch
            {
                "DTS-HD MA" => "DTS-HD MA",
                "DTS-HD HRA" => "DTS-HD HRA",
                _ => "DTS",
            },
            "aac" => "AAC",
            "flac" => "FLAC",
            "pcm_s16le" or "pcm_s24le" or "pcm_s32le" => "PCM",
            _ => codecName.ToUpperInvariant(),
        };
    }

    private static (string Codec, string Bitrate) GetEncoderForCodec(string codecName, string profile, int channels)
    {
        var isSurround = channels > 2;

        return codecName.ToLowerInvariant() switch
        {
            "ac3" => ("ac3", isSurround ? "640k" : "256k"),
            "eac3" => ("eac3", isSurround ? "640k" : "256k"),
            "dts" when profile is "DTS-HD MA" or "DTS-HD HRA" =>
                ("ac3", isSurround ? "640k" : "256k"),
            "dts" => ("ac3", isSurround ? "640k" : "256k"),
            "truehd" => ("ac3", isSurround ? "640k" : "256k"),
            "flac" => ("flac", "0"),
            "aac" => ("aac", isSurround ? "640k" : "256k"),
            "pcm_s16le" or "pcm_s24le" or "pcm_s32le" => ("flac", "0"),
            _ => ("aac", isSurround ? "640k" : "256k"),
        };
    }

    /// <summary>
    /// Returns the stream index of the original audio track to transcribe, or null when there is no audio.
    /// Filtered tracks are skipped because their mute words are already silenced. Commentary tracks
    /// are picked only when nothing else exists, since the mutes must follow the main dialogue.
    /// </summary>
    public async Task<int?> FindTranscriptionStreamIndexAsync(string mediaPath, CancellationToken cancellationToken)
    {
        var probeOutput = await ProbeAudioStreamsAsync(mediaPath, cancellationToken).ConfigureAwait(false);

        return probeOutput.Streams
            .Where(s => !IsFilteredTrack(s))
            .OrderByDescending(s => !s.IsCommentary)
            .ThenByDescending(IsEnglishTrack)
            .ThenByDescending(s => s.IsDefault)
            .ThenByDescending(s => s.Channels)
            .Select(s => (int?)s.Index)
            .FirstOrDefault();
    }

    /// <summary>
    /// Title of the filtered copy of <paramref name="stream"/>. Includes the source codec, so two
    /// originals that share a title but not a codec still get distinct filtered titles.
    /// </summary>
    private static string BuildFilteredTitle(AudioStreamInfo stream)
    {
        return $"{FilteredTrackPrefix}{GetDisplayTitle(stream)} [{GetSourceCodecLabel(stream.CodecName, stream.Profile)}]";
    }

    private static string GetDisplayTitle(AudioStreamInfo stream)
    {
        return string.IsNullOrWhiteSpace(stream.Title) ? $"Track {stream.Index}" : stream.Title;
    }

    private static bool IsFilteredTrack(AudioStreamInfo stream)
    {
        return stream.Title.StartsWith(FilteredTrackPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEnglishTrack(AudioStreamInfo stream)
    {
        var lang = stream.Language.ToLowerInvariant();
        return lang == "eng" || lang == "en" || lang == "english" || lang == string.Empty;
    }

    /// <summary>
    /// Finds ffprobe next to the configured ffmpeg binary.
    /// </summary>
    internal static string GetFfprobePath(string ffmpegPath)
    {
        // Keep ffmpeg's extension so "ffmpeg.exe" finds "ffprobe.exe" on Windows.
        var ffprobePath = Path.Combine(
            Path.GetDirectoryName(ffmpegPath) ?? string.Empty,
            "ffprobe" + Path.GetExtension(ffmpegPath));

        // When ffmpeg is a bare name resolved from PATH, resolve ffprobe from PATH too.
        return System.IO.File.Exists(ffprobePath) ? ffprobePath : "ffprobe";
    }

    private async Task<ProbeOutput> ProbeAudioStreamsAsync(
        string mediaPath,
        CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(
            GetFfprobePath(_ffmpegPath),
            new[] { "-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", "-select_streams", "a", mediaPath },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"ffprobe failed (exit code {result.ExitCode}): {result.Stderr}");
        }

        var probeResult = JsonSerializer.Deserialize<FfprobeResult>(result.Stdout);

        var audioStreams = (probeResult?.Streams ?? new List<FfprobeStream>())
            .Select(s => new AudioStreamInfo
            {
                Index = s.Index,
                Language = s.Tags?.Language ?? string.Empty,
                Title = s.Tags?.Title ?? string.Empty,
                Channels = s.Channels,
                CodecName = s.CodecName ?? string.Empty,
                Profile = s.Profile ?? string.Empty,
                IsDefault = s.Disposition?.Default == 1,
                WasDefault = s.Tags?.WasDefault == "1",
                IsCommentary = s.Disposition?.Comment == 1
                    || (s.Tags?.Title ?? string.Empty).Contains("commentary", StringComparison.OrdinalIgnoreCase),
            })
            .ToList();

        // Get the container format name (e.g., "matroska,webm" -> "matroska").
        var formatName = probeResult?.Format?.FormatName ?? "matroska";
        if (formatName.Contains(','))
        {
            formatName = formatName.Split(',')[0];
        }

        return new ProbeOutput(audioStreams, formatName);
    }

    private sealed record MuteRegion(double Start, double End);

    private sealed record ProbeOutput(List<AudioStreamInfo> Streams, string FormatName);

    private sealed class AudioStreamInfo
    {
        public int Index { get; set; }

        public string Language { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public int Channels { get; set; }

        public string CodecName { get; set; } = string.Empty;

        public string Profile { get; set; } = string.Empty;

        public bool IsDefault { get; set; }

        public bool IsCommentary { get; set; }

        public bool WasDefault { get; set; }
    }

    // --- ffprobe JSON models ---

    private sealed class FfprobeResult
    {
        [JsonPropertyName("streams")]
        public List<FfprobeStream>? Streams { get; set; }

        [JsonPropertyName("format")]
        public FfprobeFormat? Format { get; set; }
    }

    private sealed class FfprobeFormat
    {
        [JsonPropertyName("format_name")]
        public string? FormatName { get; set; }
    }

    private sealed class FfprobeStream
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("codec_name")]
        public string? CodecName { get; set; }

        [JsonPropertyName("channels")]
        public int Channels { get; set; }

        [JsonPropertyName("profile")]
        public string? Profile { get; set; }

        [JsonPropertyName("disposition")]
        public FfprobeDisposition? Disposition { get; set; }

        [JsonPropertyName("tags")]
        public FfprobeTags? Tags { get; set; }
    }

    private sealed class FfprobeDisposition
    {
        [JsonPropertyName("default")]
        public int Default { get; set; }

        [JsonPropertyName("comment")]
        public int Comment { get; set; }
    }

    private sealed class FfprobeTags
    {
        [JsonPropertyName("language")]
        public string? Language { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName(WasDefaultTag)]
        public string? WasDefault { get; set; }
    }
}
