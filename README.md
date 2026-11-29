# Jellyfin Whisper Transcription Plugin

A Jellyfin plugin that automatically transcribes media files using [whisper.cpp](https://github.com/ggml-org/whisper.cpp), generates EDL mute files for profanity filtering, and bakes filtered audio tracks directly into MKV files so muting works with direct play on all clients.

## What It Does

1. Extracts audio from every movie and episode in your Jellyfin library.
2. Runs whisper.cpp to produce word-level transcription JSON.
3. Scans the transcription for configurable mute words/phrases and generates a `.edl` file with mute timestamps.
   - If the file has a text subtitle track (embedded SRT/ASS/WebVTT, or a sidecar `.srt`), mute words in the subtitles that whisper failed to transcribe are muted too, placed between the surrounding words whisper did hear. Image-based subtitles (DVD, PGS) can't be read.
4. Adds filtered audio tracks to the MKV with those words muted. Original audio is preserved.

Users can switch between the filtered and original audio tracks in the Jellyfin player on any client (web, iOS, Apple TV, etc.) without any transcoding.

Output is stored in a `.whisper/` directory next to each media file:

```
/media/movies/
├── Movie.mkv              # Now contains filtered + original audio tracks
└── Movie.whisper/
    ├── transcription.json  # Full whisper output with per-word timestamps
    ├── subtitles.srt       # Text subtitles used to catch words whisper missed (if available)
    ├── transcription.edl   # Mute regions for matched words (with comments)
    ├── .edl-applied        # Marker indicating filtered tracks were added
    └── .complete           # Marker indicating processing finished
```

## Prerequisites

You must install these yourself -- the plugin does **not** install them automatically.

### whisper.cpp

The plugin calls the `whisper-cli` binary (from the whisper.cpp project). Install via Homebrew:

```sh
brew install whisper-cpp
```

The binary is named `whisper-cli` (not `whisper-cpp`). Verify it works:

```sh
whisper-cli --help
```

Or build from source: https://github.com/ggml-org/whisper.cpp#building

You also need a whisper model file. The `--model` flag requires a **full file path** to a downloaded `.bin` model, not just a name like "medium". Download a model:

```sh
# Download the medium model (~1.5 GB)
curl -L -o ~/ggml-medium.bin https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-medium.bin
```

The "Whisper Model" field defaults to `~/ggml-medium.bin`, so this download works as-is when you run it as the user Jellyfin runs as. Otherwise set the field to the model's path. In every path setting, `~` is the Jellyfin user's home folder.

Available models (trade-off between speed and accuracy): `ggml-tiny.bin`, `ggml-base.bin`, `ggml-small.bin`, `ggml-medium.bin`, `ggml-large.bin`. Browse all models at https://huggingface.co/ggerganov/whisper.cpp/tree/main

### ffmpeg

Used to extract audio from media files and to create filtered audio tracks. Most Jellyfin installations already have ffmpeg available. If not:

```sh
brew install ffmpeg
```

## Installation

1. Download `Jellyfin.Plugin.Whisper.dll` from the [latest release](../../releases/latest).
2. Copy it into a `Whisper/` folder inside your Jellyfin plugins directory:
   - **Linux**: `~/.local/share/jellyfin/plugins/Whisper/` (or `/var/lib/jellyfin/plugins/Whisper/` for package installs)
   - **macOS**: `~/Library/Application Support/jellyfin/plugins/Whisper/`
   - **Windows**: `%LocalAppData%\jellyfin\plugins\Whisper\` (or `%ProgramData%\Jellyfin\Server\plugins\Whisper\` for tray installs)

   See the [Jellyfin plugin docs](https://jellyfin.org/docs/general/server/plugins/) and [configuration docs](https://jellyfin.org/docs/general/administration/configuration/) for details on data directory paths, which can be overridden with `--datadir` or the `JELLYFIN_DATA_DIR` environment variable.
3. Restart Jellyfin.

## Configuration

Open **Dashboard > Plugins > Whisper Transcription** in the Jellyfin web UI.

### Settings

| Setting | Default | Description |
|---|---|---|
| **whisper-cpp Binary Path** | `/opt/homebrew/bin/whisper-cli` | Full path to the whisper-cli binary. See [Finding binary paths](#finding-binary-paths) below. |
| **ffmpeg Binary Path** | `ffmpeg` | Path to ffmpeg. Usually already available in Jellyfin. |
| **Whisper Model** | `~/ggml-medium.bin` | Path to a downloaded `.bin` model file. `~` is the home folder of the user Jellyfin runs as. See [Prerequisites](#whisper-cpp). |
| **Word Timing (DTW) Preset** | Auto | Passes `--dtw <preset> --no-flash-attn` to whisper-cli for accurate per-word timestamps. Auto picks the preset from the model file name (`ggml-medium.bin` is `medium`, `ggml-large-v3-turbo-q5_0.bin` is `large.v3.turbo`); pick one manually for a renamed model. Without DTW, word times are estimated and mutes can be off by seconds. Only affects newly transcribed files. |
| **Mute Words / Phrases** | Common profanity list | One word or phrase per line. Case-insensitive. Punctuation is stripped when matching. A word also matches with a plural or possessive ending (`asses`, `fucks`, `christ's`). Multi-word phrases match consecutive whole words, even when whisper splits the phrase across segments. |
| **EDL Buffer (ms)** | `250` | Milliseconds of buffer added before and after each muted word to ensure full coverage. |

### Finding binary paths

Jellyfin runs as a system process, not through your shell, so it does **not** have access to your shell's `PATH` (e.g. from `.zshrc`). You must provide full absolute paths to binaries.

To find where Homebrew installed whisper-cli:

```sh
which whisper-cli
```

This will output something like `/opt/homebrew/bin/whisper-cli` (Apple Silicon) or `/usr/local/bin/whisper-cli` (Intel Mac). Paste that full path into the plugin config.

If `which` finds nothing, try:

```sh
ls $(brew --prefix whisper-cpp)/bin/
```

### Actions

- **Regenerate All EDL Files** -- Re-creates EDL files from existing transcription JSON using the current word list. Also clears `.edl-applied` markers and re-queues those items, so filtered audio tracks are re-created with the updated word list in the background right away.
- **Reset All Transcriptions** -- Wipes `.complete` markers so all media will be re-transcribed on the next run.

## Excluding Files and Folders

To skip processing for specific media, create an empty file named `.no-whisper-filter` next to the media file or in any parent folder. The plugin checks all ancestor directories, so a single marker can exclude an entire folder tree.

```sh
# Exclude a single folder and everything inside it
touch "/path/to/movies/some-folder/.no-whisper-filter"

# Exclude an entire library
touch "/path/to/media-library/.no-whisper-filter"
```

Excluded files are silently skipped. The whisper.log will show `Skipped (excluded by .no-whisper-filter)` for any excluded file that was queued.

To re-enable processing, just delete the `.no-whisper-filter` file.

## How Processing Works

Processing is triggered three ways:

1. **On startup** -- the plugin scans the library and queues any media that needs processing or re-filtering.
2. **Scheduled task** -- "Process Media with Whisper" runs daily at 2 AM UTC by default (configurable in Jellyfin's scheduled tasks).
3. **Library events** -- newly added media is queued automatically.

Files are processed one at a time in a background queue. For each media file:

1. ffmpeg extracts audio as 16 kHz mono WAV (required by whisper.cpp).
2. whisper.cpp transcribes the audio with `--output-json-full` for word-level timestamps.
3. The EDL generator scans tokens against the mute word list, adds the configured buffer around matches, merges overlapping regions, and writes the `.edl` file.
4. For each English audio track in the MKV, a filtered copy is created with the muted words silenced (volume=0) and added as a new track named `(filtered) <original track name> [<source codec>]`. Commentary tracks are skipped.
5. One filtered track becomes the only default audio track. Users can switch to the original unfiltered tracks in their player at any time.
6. The intermediate WAV is cleaned up.

### Filtered Audio Tracks

The plugin adds new audio tracks to your MKV files with profanity muted. The original audio is **never re-encoded or removed**. Only its default flag changes, and the original that was default gets a tag so it can get default back.

- Every English track gets a filtered copy except commentary tracks (flagged as commentary or titled with "commentary"), since the mute times follow the main dialogue
- Filtered tracks are named `(filtered) <original track name> [<source codec>]` (e.g., "(filtered) Stereo [Dolby Digital]")
- One filtered track becomes the only default audio track. The original that was default is tagged, so removing the filtered tracks hands default back to it
- Original tracks remain selectable in the player
- Encoded to match the source where possible: Dolby Digital and Dolby Digital Plus stay as they are, DTS and TrueHD become Dolby Digital, FLAC and PCM become FLAC, and everything else becomes AAC (256 kbps for stereo, 640 kbps for surround on lossy codecs)
- Works with direct play on all clients -- no transcoding needed
- Fully reversible: regenerate EDL files to re-create filtered tracks with a different word list

### Processing Time

Transcription is the bottleneck. Rough estimates per hour of media:

| Model | CPU Time | Accuracy |
|---|---|---|
| `tiny` | ~1-2 min | Low |
| `base` | ~2-4 min | Fair |
| `small` | ~5-10 min | Good |
| `medium` | ~15-30 min | Very good |
| `large` | ~30-60 min | Best |

Times vary by hardware. whisper.cpp supports Metal (Apple Silicon) and CUDA (NVIDIA) GPU acceleration out of the box, which can be significantly faster than the CPU estimates above.

## EDL File Format

The generated `.edl` files use tab-separated values with comments indicating the matched word:

```
## damn
12.350	13.100	1
## oh my god
45.800	46.550	1
```

Action type `1` means mute. Comment lines starting with `##` show which word/phrase triggered each mute region.

## API Endpoints

All endpoints require admin authentication.

| Method | Endpoint | Description |
|---|---|---|
| `POST` | `/Whisper/RegenerateEdls` | Starts regenerating EDL files from existing transcriptions in the background and clears `.edl-applied` markers for re-filtering. Returns immediately. |
| `POST` | `/Whisper/WipeAllMarkers` | Wipe all `.complete` markers and re-queue everything. |
| `POST` | `/Whisper/ProcessItem/{itemId}` | Delete existing output and re-process a single item. |

## Logging

The plugin writes a dedicated log file at `<plugin-dir>/whisper.log` (e.g. `~/Library/Application Support/jellyfin/plugins/Whisper/whisper.log`). This contains only whisper plugin activity and is much smaller than the full Jellyfin log.

Watch it live:

```sh
tail -f ~/Library/Application\ Support/jellyfin/plugins/Whisper/whisper.log
```
