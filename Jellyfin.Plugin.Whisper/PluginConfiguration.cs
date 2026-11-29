using System;
using System.IO;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Whisper;

/// <summary>
/// Configuration for the Whisper plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the path to the whisper-cli binary.
    /// Defaults to the standard Homebrew location on Apple Silicon Macs.
    /// </summary>
    public string WhisperCppPath { get; set; } = "/opt/homebrew/bin/whisper-cli";

    /// <summary>
    /// Gets or sets the path to the ffmpeg binary used for audio extraction.
    /// Defaults to "ffmpeg" (assumes it is on PATH).
    /// </summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>
    /// Gets or sets the full file path to a downloaded whisper model (.bin file).
    /// Passed directly to whisper-cli's --model flag.
    /// A leading ~ is the home folder of the user Jellyfin runs as.
    /// </summary>
    public string WhisperModel { get; set; } = "~/ggml-medium.bin";

    /// <summary>
    /// Gets or sets the whisper-cli --dtw preset matching <see cref="WhisperModel"/>
    /// (e.g. "medium", "large.v3"), which enables accurate word-level timestamps.
    /// Empty picks the preset from the model file name. "off" falls back to whisper's
    /// much less precise token timing.
    /// </summary>
    public string WhisperDtwPreset { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the list of words or phrases to mute via EDL files.
    /// One entry per line. Case-insensitive. Punctuation is stripped when matching.
    /// </summary>
    public string MuteWords { get; set; } = string.Join(
        "\n",
        "apeshit",
        "ass",
        "asshole",
        "assholes",
        "badass",
        "bastard",
        "bastards",
        "batshit",
        "bitch",
        "bitches",
        "bitchy",
        "bitching",
        "bullshit",
        "christ",
        "clusterfuck",
        "damn",
        "dammit",
        "dipshit",
        "dumbass",
        "fuck",
        "fucked",
        "fucker",
        "fuckers",
        "fucking",
        "god damn",
        "goddamn",
        "goddammit",
        "horseshit",
        "jackass",
        "jesus",
        "mindfuck",
        "motherfucker",
        "motherfucking",
        "oh my god",
        "oh my lord",
        "shit",
        "shitface",
        "shithead",
        "shitload",
        "shitting",
        "shitty",
        "smartass");

    /// <summary>
    /// Gets or sets the buffer in milliseconds added before and after each muted region.
    /// Helps ensure the muted word is fully covered. Default: 250ms.
    /// </summary>
    public int EdlBufferMs { get; set; } = 250;

    /// <summary>
    /// Replaces a leading ~ in a path setting with the home folder of the user Jellyfin runs as.
    /// Starting a process or checking a file doesn't expand ~ the way a shell does.
    /// </summary>
    internal static string ExpandHomePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed != "~" && !trimmed.StartsWith("~/", StringComparison.Ordinal) && !trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return trimmed.Length == 1 ? home : Path.Combine(home, trimmed[2..]);
    }
}
