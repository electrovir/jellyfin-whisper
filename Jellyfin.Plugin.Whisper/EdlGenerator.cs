using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Whisper;

/// <summary>
/// Generates EDL (Edit Decision List) mute files from whisper.cpp transcription JSON.
/// Matches word-level tokens against a configurable list of words/phrases and writes
/// a .edl file next to the media file with mute regions (action type 1).
/// </summary>
public class EdlGenerator
{
    private const long MaxDtwTokenMs = 1500;

    /// <summary>
    /// Endings that still count as a mute word, such as "asses", "fucks", and "christ's".
    /// </summary>
    private static readonly string[] PluralSuffixes = { "'s", "es", "s", "'" };

    private static readonly Regex CensorPattern = new(@"^(-{3,}|\*{2,})", RegexOptions.Compiled);

    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EdlGenerator"/> class.
    /// </summary>
    public EdlGenerator(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Reads a whisper transcription JSON file, finds tokens matching the mute word list,
    /// and writes a .edl file inside the .whisper output directory.
    /// </summary>
    public async Task GenerateAsync(
        string transcriptionJsonPath,
        string mediaPath,
        string muteWordsText,
        int bufferMs,
        CancellationToken cancellationToken)
    {
        var muteEntries = ParseMuteWords(muteWordsText);
        var edlPath = GetEdlPath(transcriptionJsonPath);

        // An empty EDL still gets written so the filter step removes filtered tracks made from an older one.
        if (muteEntries.Count == 0)
        {
            _logger.LogInformation("No mute words configured, writing empty EDL for: {MediaPath}", mediaPath);
            await WriteEdlAsync(edlPath, new List<MuteRegion>(), cancellationToken).ConfigureAwait(false);
            return;
        }

        var singleWords = new HashSet<string>(
            muteEntries.Where(w => !w.Contains(' ', StringComparison.Ordinal)),
            StringComparer.OrdinalIgnoreCase);

        var phrases = muteEntries
            .Where(w => w.Contains(' ', StringComparison.Ordinal))
            .Select(w => w.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToList();

        var jsonContent = await File.ReadAllTextAsync(transcriptionJsonPath, cancellationToken).ConfigureAwait(false);
        var whisperOutput = JsonSerializer.Deserialize<WhisperJsonOutput>(jsonContent);

        if (whisperOutput?.Transcription == null || whisperOutput.Transcription.Count == 0)
        {
            _logger.LogWarning("No transcription data found in: {Path}", transcriptionJsonPath);
            await WriteEdlAsync(edlPath, new List<MuteRegion>(), cancellationToken).ConfigureAwait(false);
            return;
        }

        ApplyDtwTimings(whisperOutput.Transcription);

        var regions = FindMuteRegions(whisperOutput.Transcription, singleWords, phrases, bufferMs);

        var subtitlesPath = Path.Combine(
            Path.GetDirectoryName(transcriptionJsonPath) ?? string.Empty,
            SubtitleMuteFinder.SubtitlesFileName);
        if (File.Exists(subtitlesPath))
        {
            var srtText = await File.ReadAllTextAsync(subtitlesPath, cancellationToken).ConfigureAwait(false);
            var subtitleRegions = SubtitleMuteFinder.Find(srtText, whisperOutput.Transcription, muteEntries, regions, bufferMs);
            _logger.LogInformation(
                "Subtitles added {Count} mute region(s) whisper missed for: {MediaPath}",
                subtitleRegions.Count,
                mediaPath);
            regions.AddRange(subtitleRegions);
        }

        var merged = MergeRegions(regions);

        await WriteEdlAsync(edlPath, merged, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Generated EDL with {Count} mute region(s) at: {EdlPath}",
            merged.Count,
            edlPath);
    }

    /// <summary>
    /// Computes the .edl file path from the transcription JSON path.
    /// Placed inside the .whisper directory alongside the JSON.
    /// </summary>
    public static string GetEdlPath(string transcriptionJsonPath)
    {
        var dir = Path.GetDirectoryName(transcriptionJsonPath)
            ?? throw new InvalidOperationException($"Could not determine directory for: {transcriptionJsonPath}");
        var name = Path.GetFileNameWithoutExtension(transcriptionJsonPath);
        return Path.Combine(dir, $"{name}.edl");
    }

    private static List<string> ParseMuteWords(string muteWordsText)
    {
        return muteWordsText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim().ToLowerInvariant())
            .Where(w => w.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Replaces each text token's offsets with its DTW-aligned timing when the transcription
    /// was produced with whisper-cli --dtw. Transcriptions without DTW are left unchanged.
    /// </summary>
    private static void ApplyDtwTimings(List<WhisperJsonSegment> segments)
    {
        // whisper.cpp leaves t_dtw at -1 for special tokens and when DTW is disabled.
        var timedTokens = segments
            .SelectMany(s => s.Tokens ?? new List<WhisperJsonToken>())
            .Where(t => t.DtwTime >= 0)
            .ToList();

        for (var i = 0; i < timedTokens.Count; i++)
        {
            // t_dtw is in centiseconds. Muting and re-transcribing showed it lands at the end
            // of the spoken token, not the start, so the token spans from the previous t_dtw.
            var endMs = (long)(timedTokens[i].DtwTime!.Value * 10);
            var previousEndMs = i > 0 ? (long)(timedTokens[i - 1].DtwTime!.Value * 10) : endMs;

            timedTokens[i].Offsets = new WhisperJsonOffsets
            {
                // The gap after the previous token can span a long pause; don't mute all of it.
                From = Math.Clamp(previousEndMs, endMs - MaxDtwTokenMs, endMs),
                To = endMs,
            };
        }
    }

    private static List<MuteRegion> FindMuteRegions(
        List<WhisperJsonSegment> segments,
        HashSet<string> singleWords,
        List<string[]> phrases,
        int bufferMs)
    {
        var regions = new List<MuteRegion>();
        var allWords = new List<List<WhisperJsonToken>>();
        var allCleanWords = new List<string>();

        foreach (var segment in segments)
        {
            if (segment.Tokens == null || segment.Tokens.Count == 0)
            {
                continue;
            }

            // whisper splits some words across tokens (" sh", "itting"), so match whole words.
            // Matching each piece instead mutes words like "assuming" (" Ass", "uming") and "Christmas".
            var words = GroupTokensIntoWords(segment.Tokens);
            var cleanWords = words.Select(word => string.Concat(word.Select(t => StripPunctuation(t.Text)))).ToList();
            allWords.AddRange(words);
            allCleanWords.AddRange(cleanWords);
            for (var i = 0; i < words.Count; i++)
            {
                var cleanWord = cleanWords[i];
                if (singleWords.Any(muteWord => IsMuteWordForm(cleanWord, muteWord)))
                {
                    regions.Add(new MuteRegion(
                        Math.Max(0, words[i][0].Offsets.From - bufferMs),
                        words[i][^1].Offsets.To + bufferMs,
                        cleanWords[i]));
                }
            }

            // whisper sometimes transcribes profanity censored, as tokens like " f", "---", "ed".
            // Stutters ("I--") use two dashes, so require three or asterisks.
            for (var i = 0; i < segment.Tokens.Count - 1; i++)
            {
                var letter = segment.Tokens[i].Text.Trim();
                if (letter.Length != 1
                    || !singleWords.Any(w => w.StartsWith(letter, StringComparison.OrdinalIgnoreCase))
                    || !CensorPattern.IsMatch(segment.Tokens[i + 1].Text))
                {
                    continue;
                }

                // Include the rest of the word, such as the "ed" in "f---ed".
                var last = i + 1;
                while (last + 1 < segment.Tokens.Count
                    && !segment.Tokens[last + 1].Text.StartsWith(' ')
                    && StripPunctuation(segment.Tokens[last + 1].Text).Length > 0)
                {
                    last++;
                }

                regions.Add(new MuteRegion(
                    Math.Max(0, segment.Tokens[i].Offsets.From - bufferMs),
                    segment.Tokens[last].Offsets.To + bufferMs,
                    string.Concat(segment.Tokens.Skip(i).Take(last - i + 1).Select(t => t.Text)).Trim()));
            }
        }

        // Match multi-word phrases against whole words, so punctuation tokens such as the comma in
        // "Oh, my God" don't break the match. Words from every segment are matched together because
        // whisper can split one phrase across segments ("Oh" then "My god, dude...").
        foreach (var phrase in phrases)
        {
            for (var i = 0; i <= allWords.Count - phrase.Length; i++)
            {
                if (!phrase.Select((part, j) => string.Equals(allCleanWords[i + j], part, StringComparison.OrdinalIgnoreCase)).All(isMatch => isMatch))
                {
                    continue;
                }

                // Mute each word on its own: DTW can put a pause of many seconds between them.
                regions.AddRange(allWords.Skip(i).Take(phrase.Length).Select(word => new MuteRegion(
                    Math.Max(0, word[0].Offsets.From - bufferMs),
                    word[^1].Offsets.To + bufferMs,
                    string.Join(" ", phrase))));
            }
        }

        return regions;
    }

    /// <summary>
    /// Returns true when <paramref name="word"/> is <paramref name="muteWord"/>, ignoring case,
    /// or is it followed by one of <see cref="PluralSuffixes"/>.
    /// </summary>
    internal static bool IsMuteWordForm(string word, string muteWord)
    {
        return word.StartsWith(muteWord, StringComparison.OrdinalIgnoreCase)
            && (word.Length == muteWord.Length
                || PluralSuffixes.Any(suffix => string.Equals(word.Substring(muteWord.Length), suffix, StringComparison.OrdinalIgnoreCase)));
    }

    private static List<List<WhisperJsonToken>> GroupTokensIntoWords(List<WhisperJsonToken> tokens)
    {
        var words = new List<List<WhisperJsonToken>>();
        var continuesWord = false;
        foreach (var token in tokens)
        {
            // Special tokens such as "[_TT_150]" carry no speech.
            if (StripPunctuation(token.Text).Length == 0 || token.Text.StartsWith("[_", StringComparison.Ordinal))
            {
                continuesWord = false;
                continue;
            }

            if (continuesWord && !token.Text.StartsWith(' '))
            {
                words[^1].Add(token);
            }
            else
            {
                words.Add(new List<WhisperJsonToken> { token });
            }

            continuesWord = true;
        }

        return words;
    }

    private static string StripPunctuation(string text)
    {
        // Keep letters, digits, and apostrophes (for contractions like "shit's").
        return new string(text.Where(c => char.IsLetterOrDigit(c) || c == '\'').ToArray());
    }

    private static List<MuteRegion> MergeRegions(List<MuteRegion> regions)
    {
        if (regions.Count == 0)
        {
            return new List<MuteRegion>();
        }

        var sorted = regions.OrderBy(r => r.StartMs).ToList();
        var merged = new List<MuteRegion> { sorted[0] };

        for (var i = 1; i < sorted.Count; i++)
        {
            var last = merged[^1];
            if (sorted[i].StartMs <= last.EndMs)
            {
                var combinedWord = last.MatchedWord == sorted[i].MatchedWord
                    ? last.MatchedWord
                    : $"{last.MatchedWord}, {sorted[i].MatchedWord}";
                merged[^1] = new MuteRegion(last.StartMs, Math.Max(last.EndMs, sorted[i].EndMs), combinedWord);
            }
            else
            {
                merged.Add(sorted[i]);
            }
        }

        return merged;
    }

    private static async Task WriteEdlAsync(
        string edlPath,
        List<MuteRegion> regions,
        CancellationToken cancellationToken)
    {
        // EDL format: START_SECONDS<tab>END_SECONDS<tab>ACTION
        // Action 1 = mute audio. Comment lines start with ##.
        var lines = regions.Select(r =>
            string.Format(
                CultureInfo.InvariantCulture,
                "## {2}\n{0:F3}\t{1:F3}\t1",
                r.StartMs / 1000.0,
                r.EndMs / 1000.0,
                r.MatchedWord));

        // The queue can read this EDL while Regenerate All EDL Files rewrites it, so swap in a finished
        // file instead of truncating the one being read. A unique name keeps two writers apart.
        var tempPath = $"{edlPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllLinesAsync(tempPath, lines, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, edlPath, overwrite: true);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    internal sealed record MuteRegion(long StartMs, long EndMs, string MatchedWord);
}

// --- whisper.cpp JSON output models (--output-json-full) ---

/// <summary>
/// Root object of whisper.cpp full JSON output.
/// </summary>
public class WhisperJsonOutput
{
    /// <summary>
    /// Gets or sets the transcription segments.
    /// </summary>
    [JsonPropertyName("transcription")]
    public List<WhisperJsonSegment> Transcription { get; set; } = new();
}

/// <summary>
/// A transcription segment containing text and optional word-level tokens.
/// </summary>
public class WhisperJsonSegment
{
    /// <summary>
    /// Gets or sets the full text of the segment.
    /// </summary>
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the segment-level offsets in milliseconds.
    /// </summary>
    [JsonPropertyName("offsets")]
    public WhisperJsonOffsets Offsets { get; set; } = new();

    /// <summary>
    /// Gets or sets the word-level tokens. Present only with --output-json-full.
    /// </summary>
    [JsonPropertyName("tokens")]
    public List<WhisperJsonToken>? Tokens { get; set; }
}

/// <summary>
/// A single word-level token from whisper.cpp full JSON output.
/// </summary>
public class WhisperJsonToken
{
    /// <summary>
    /// Gets or sets the token text (often includes a leading space).
    /// </summary>
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the token offsets in milliseconds.
    /// </summary>
    [JsonPropertyName("offsets")]
    public WhisperJsonOffsets Offsets { get; set; } = new();

    /// <summary>
    /// Gets or sets the token vocabulary ID.
    /// </summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>
    /// Gets or sets the token probability (0.0 to 1.0).
    /// </summary>
    [JsonPropertyName("p")]
    public double Probability { get; set; }

    /// <summary>
    /// Gets or sets the DTW-aligned token time in centiseconds, or -1 when unavailable.
    /// Present only when whisper-cli ran with --dtw (older versions omit it otherwise).
    /// </summary>
    [JsonPropertyName("t_dtw")]
    public double? DtwTime { get; set; }
}

/// <summary>
/// Millisecond offsets for a segment or token.
/// </summary>
public class WhisperJsonOffsets
{
    /// <summary>
    /// Gets or sets the start offset in milliseconds.
    /// </summary>
    [JsonPropertyName("from")]
    public long From { get; set; }

    /// <summary>
    /// Gets or sets the end offset in milliseconds.
    /// </summary>
    [JsonPropertyName("to")]
    public long To { get; set; }
}
