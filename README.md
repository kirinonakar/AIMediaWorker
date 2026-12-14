# AIMediaWorker

![screenshot](screenshot.png)

AIMediaWorker is a Windows 10/11 desktop media player and subtitle workstation built with WinUI 3, .NET 11, libmpv, FFmpeg, and the prebuilt CrispASR native runtime loaded directly from C#.

- **Playback** — local files, HTTP/HTTPS streams, HLS/DASH sources, and WebDAV; mpv's `gpu-next` D3D11 renderer with HDR output and optional RTX Video Super Resolution.
- **Subtitles** — import SRT/WebVTT/ASS/SAMI, edit text and microsecond timestamps on the timeline, and save as SRT/VTT/ASS.
- **AI captions** — local Qwen3-ASR or Cohere Transcribe 2 recognition, in-process Hy-MT3 translation, Gemini 4 Live Translate, and text LLM providers for translation and summaries.
- **Capture** — screenshots, H.264/AAC MP4 recording, scroll capture, OCR and VLM OCR, and voice typing.

Media files can be opened through the picker, command line, folder explorer, playlist, or drag and drop. The side panel contains Explorer, Playlist, WebDAV, and Subtitles tabs.

## 📥 Download

You can download the latest portable version with libmpv from the [Releases Page](https://github.com/kirinonakar/AIMediaWorker/releases).

## Requirements

- Windows 10 version 1809 or newer; Windows 11 is recommended.
- x64 [.NET 11 SDK (11.0.100 or later)](https://dotnet.microsoft.com/download/dotnet/11.0).
- An x86-64-v2 compatible CPU, as required by [.NET 11](https://learn.microsoft.com/dotnet/core/compatibility/jit/11/minimum-hardware-requirements).
- Visual Studio with the Windows App SDK workload, or the `dotnet` CLI.
- x64 libmpv with its dependent DLLs.
- FFmpeg and FFprobe 6 or newer, either on `PATH` or under `asr-worker\ffmpeg`.
- The prebuilt native CrispASR runtime under `asr-worker\crispasr` for local ASR.
- For practical local ASR and Hy-MT3 translation: an NVIDIA CUDA GPU with current drivers and enough VRAM. CPU mode is supported but substantially slower.

The application does not bundle libmpv, FFmpeg, model weights, credentials, or API keys. The Windows App SDK runtime is deployed self-contained with the application, so the unpackaged executable does not require a separately registered Windows App Runtime.

## Build and run

The solution opts into .NET 11's preview Runtime Async compiler feature. Release publishing uses ReadyToRun, and the Release app explicitly enables dynamic PGO.

```powershell
dotnet restore AIMediaWorker.slnx
dotnet build AIMediaWorker.slnx -c Debug
dotnet run --project AIMediaWorker/AIMediaWorker.csproj -c Debug -p:Platform=x64
```

Release validation:

```powershell
dotnet build AIMediaWorker.slnx -c Release
dotnet test tests/AIMediaWorker.Tests/AIMediaWorker.Tests.csproj -c Release
```

## Setup

### libmpv

The [official mpv installation page](https://mpv.io/installation/) lists maintained Windows binary providers. AIMediaWorker needs the embeddable **libmpv development build**, not the normal `mpv.exe` player archive.

1. Open the [shinchiro Windows build releases](https://github.com/shinchiro/mpv-winbuild-cmake/releases).
2. From the newest release, download `mpv-dev-x86_64-<date>-git-<commit>.7z`.
   - Choose a file containing both `dev` and `x86_64`.
   - Do not download the similarly named `mpv-x86_64-...` player archive.
   - The build without `-v3` has the broadest CPU compatibility. The `-v3` variant is appropriate only for CPUs supporting the x86-64-v3 instruction set.
3. Optionally compare the downloaded file's SHA-256 hash with the value shown next to the GitHub release asset.
4. Extract the `.7z` archive with [7-Zip](https://www.7-zip.org/).
5. Copy `libmpv-2.dll` from the archive into the repository-level `Libs` folder and rename it to `mpv-2.dll`:

   ```text
   AIMediaWorker/
   ├─ Libs/
   │  └─ mpv-2.dll
   ├─ AIMediaWorker/
   └─ AIMediaWorker.slnx
   ```

6. If the downloaded build supplies additional runtime DLLs, place those DLLs in `Libs` as well.
7. Build the application. Every DLL directly inside `Libs` is copied beside `AIMediaWorker.exe` for Debug, Release, and publish output.

AIMediaWorker uses mpv's `gpu-next` D3D11 renderer and `auto-safe` hardware decoding by default. HDR output automatically negotiates a 10-bit color space on supported Windows displays and can be changed in Preferences.

Dolby Vision Profile 4 and 8 use compatible base-layer fallbacks when needed. RTX Video Super Resolution is skipped for HDR and Dolby Vision content in Auto mode to preserve color accuracy.

When RTX Video Super Resolution is set to Auto or On, AIMediaWorker adds mpv's `d3d11vpp` filter with `scaling-mode=nvidia` and a 2x scale request to the D3D11 video path. NVIDIA App/Control Panel must still allow RTX Video enhancement for AIMediaWorker; the driver decides whether each frame is enhanced. Playback falls back to mpv's normal scaler when the filter is disabled or unavailable.

### FFmpeg

FFmpeg extracts audio for ASR and decodes the selected track for Gemini Live Translate. A copy under `asr-worker\ffmpeg` is used when present; otherwise the `PATH` installation is used. Verify it:

```powershell
ffmpeg -version
ffprobe -version
```

Child processes are terminated when work is cancelled.

### ASR runtime and models

Open **Settings → Automatic speech recognition** and choose **Install**. The installer checks the components below and installs everything that is missing in one go; components that are already present are skipped:

- **FFmpeg and FFprobe** → `asr-worker\ffmpeg` (a system `PATH` installation is used instead when present)
- **CrispASR runtime** → `asr-worker\crispasr`
- **Selected ASR model** → `asr-worker\models`, `Cohere-Transcribe-2-Q8_0.gguf` by default, or `Qwen3-ASR-1.7B-Q8_0.gguf` / `Cohere-Transcribe-2-Nano-Q8_0.gguf` when another model is selected
- **Qwen3 forced aligner** → `qwen3-forced-aligner-0.6b-q8_0.gguf`, downloaded only for the Qwen3 model; the Cohere models provide native word timestamps
- **Silero VAD** → `ggml-silero-v6.2.0.bin` when VAD is checked during installation
- **Hy-MT3 translation model** → `Hy-MT3-1.8B-Q8_0.gguf`, used by the local Hy-MT3 translation engine

The `asr-worker` folder defaults to `asr-worker` beside the executable, and leaving the **asr-worker folder** box empty keeps that default. Pointing the box at another folder makes the runtime, FFmpeg, and models load from (and install into) that folder instead. If FFmpeg is already on PATH, installation skips the FFmpeg download. Decoding checks the worker folder first.

Automatic installation pins the model revisions and verifies SHA-256 and size before unpacking archives or publishing models. It also checks GGUF architecture and the individual runtime DLLs and FFmpeg executables. An interrupted transfer keeps a partial download for the next installation attempt. A server that ignores byte ranges restarts the transfer from zero. Updates replace a complete runtime directory. A loaded runtime stays active until the next startup verifies and activates its staged replacement. Manually supplied FFmpeg builds and programs on PATH remain the user's responsibility.

The remaining fields in the same section configure the ASR model, forced aligner (Qwen3 only), runtime directory, device (`Auto` or `Cpu`), precision (`Auto`; the GGUF fixes it), VAD, language, and chunk duration.

**ASR models.** The installer and the ASR model menu offer three models. Each is a single GGUF that CrispASR opens by inspecting its `general.architecture` metadata:

| Model | Stored file | Notes |
|---|---|---|
| Qwen3-ASR 1.7B | `Qwen3-ASR-1.7B-Q8_0.gguf` | Uses `qwen3-forced-aligner-0.6b-q8_0.gguf` for word timestamps. |
| Cohere Transcribe 2 (default) | `Cohere-Transcribe-2-Q8_0.gguf` | Native word timestamps, so no aligner is downloaded or applied. |
| Cohere Transcribe 2 Nano | `Cohere-Transcribe-2-Nano-Q8_0.gguf` | Smaller and faster Cohere variant with the same native word timestamps. |

The selected ASR model is used for file transcription, live captions, batch jobs, and voice typing; the matching GGUF must be present in `asr-worker\models`.

**Manual CrispASR install.** AIMediaWorker uses CrispASR in-process through its C ABI. Download the full Windows CUDA **lib** bundle below. The app installs CrispASR v0.8.57, which includes the chat C ABI used by Hy-MT3 translation:

- [Download `libcrispasr-windows-x86_64-cuda.tar.gz`](https://github.com/CrispStrobe/CrispASR/releases/download/v0.8.57/libcrispasr-windows-x86_64-cuda.tar.gz)
- [View all CrispASR releases](https://github.com/CrispStrobe/CrispASR/releases)

The full bundle is self-contained and includes `crispasr.dll`, the `ggml` backend DLLs, and the CUDA runtime DLLs.

On Windows, extract the downloaded `.tar.gz` twice if required by the archive tool, then copy every DLL from its `bin` directory into the repository's `asr-worker\crispasr` directory. With PowerShell, when the archive is in the repository root:

```powershell
tar -xzf .\libcrispasr-windows-x86_64-cuda.tar.gz
New-Item -ItemType Directory -Force .\asr-worker\crispasr | Out-Null
Copy-Item .\libcrispasr-windows-x86_64-cuda\bin\*.dll .\asr-worker\crispasr\ -Force
```

The resulting layout must be flat; native dependencies must be beside `crispasr.dll`:

```text
asr-worker/
└─ crispasr/
   ├─ crispasr.dll
   ├─ ggml-base.dll
   ├─ ggml-cpu.dll
   ├─ ggml-cuda.dll
   ├─ ggml.dll
   ├─ cudart64_*.dll
   ├─ cublas64_*.dll
   └─ cublasLt64_*.dll
```

With VAD enabled, file and batch recognition use [Silero VAD](https://huggingface.co/ggml-org/whisper-vad) to skip silence and seek gaps near chunk boundaries. On an older installation, run **Install** with VAD checked to add the model. If unavailable, the energy gate remains active. Continuous speech uses the quietest 100 ms window near the limit. Live capture retains its rolling PCM window and energy gate.

For authenticated WebDAV and HTTP media, the app checks byte-range support and gives FFmpeg a temporary loopback URL. The app supplies credentials to the original server. Servers without usable byte ranges require a temporary full download. The network timeout applies to response headers and each stalled body read.

Concurrent jobs using the same local model and device share a native session. Calls to each session run sequentially. Hy-MT3 generation can stop at a native callback. In-flight ASR calls and older chat runtimes finish their current call before releasing resources.

## AI engines

Every AI feature reads its own engine menu at the top of **Settings → Automatic speech recognition**, so playback, captions, and voice typing can use different engines:

| Menu | Choices | Default |
|---|---|---|
| **Video, audio, batch engine** | Local ASR + LLM translation / Local ASR + Hy-MT3 translation / Gemini 4 Live Translate | Local ASR + Hy-MT3 translation |
| **Windows and camera caption engine** | Same three choices plus Gemini Transcribe Live 1 + Hy-MT3 | Gemini Transcribe Live 1 + Hy-MT3 |
| **Voice input engine** | Local ASR / Gemini Transcribe Live 1 | Gemini Transcribe Live 1 |

- **Local ASR + LLM translation** — the local CrispASR model transcribes, and the text LLM configured under **Settings → LLM** translates the resulting cues. Voice input uses the same local recognition without a translation step.
- **Local ASR + Hy-MT3 translation** — the same local ASR path, translated in-process by `Hy-MT3-1.8B-Q8_0.gguf` ([tencent/Hy-MT3-1.8B-GGUF](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF)) through CrispASR's chat C ABI. Video and batch subtitles are transcribed first and translated ahead of playback; Windows and camera captions translate live. No text LLM provider or API key is needed.
- **Gemini Transcribe Live 1 + Hy-MT3** — Windows and camera captions stream audio to Google using the Google API key. The local CrispASR runtime and Hy-MT3 model translate interim transcripts as you speak. Final translations replace the previews. No local speech recognition model is required.
- **Gemini 4 Live Translate** — one cloud Live API session recognizes and translates the audio, so neither the local ASR model nor a text LLM is involved. See [Gemini 4 Live Translate](#gemini-4-live-translate).

Batch jobs always transcribe with the local ASR model: the video/audio/batch engine only selects whether the generated cues are translated by Hy-MT3 or by the text LLM.

**Use previous subtitles for Hy-MT3 (experimental)** is off by default. File and batch translation can include up to three recent source cues from the previous 12 seconds. The translator resets its cache for each request. Live capture always translates independently.

**Translation language** (Settings → LLM) applies to every engine. The local LLM receives the text as entered, Hy-MT3 receives the matching English language name in its prompt, and Gemini Live Translate maps it to a BCP-47 code.

## Gemini 4 Live Translate

Gemini 4 Live Translate is the optional cloud live caption engine. A single Gemini Live API session recognizes the speech and produces the translation, so this engine needs neither the local ASR model nor a separate text LLM translation step.

Select it for playback or captions and store a **Google** provider API key under **Settings → LLM**. The key is read from Windows Credential Manager. FFmpeg is required to decode audio.

### Video playback

During playback the selected audio track is decoded to 16 kHz mono PCM16 and streamed to the session in 100 ms messages paced to the playback clock, with early captions held until their estimated start time.

- Interim hypotheses are replaced when the Live API revises them, the same way Windows captions behave. Only finalized segments are recorded as cues.
- **Translation** display keeps the previous caption until the translation arrives, so untranslated source text never flashes at the start of a line. **Original** and **Original + translation** display can show recognized text before the translation arrives.
- Recorded cues use the offsets reported by the Live API, with locally detected speech regions as a fallback. Cues are kept in time order and de-duplicated, so watching a section again does not duplicate the timeline. Save them with the normal SRT/VTT/ASS commands.
- Skipping forward or back restarts the stream at the new position, stopping playback keeps the session ready for the next play, and a dropped session retries up to five times. The controller preserves the failed packet and replays up to three seconds of unfinalized audio. The retry budget resets after 30 seconds of stable streaming.
- Audio starts 2 seconds ahead in translation-only mode and 600 ms ahead otherwise. When source timing is available, a moving average of observed translation delays adjusts the lead between 600 ms and 3 seconds.
- Audio-only files show the same captions on the album art surface, because mpv's OSD is bound to the hidden video window. Caption font, size, colors, and bottom margin follow the subtitle settings.

### Windows and camera captions

The engine is also used by **Tools → Windows captions** (system loopback audio) and **Tools → Camera and live captions** when it is selected for those features. Interim recognition text is dimmed, final text is fully opaque, and the translation toggle streams translated sentences as they are produced. Because the Live session does the translation, no text LLM model needs to be configured for these captions.

### Limitations

- Live translation runs on Google's servers, so live captions need a working network connection. Offline playback uses the local ASR engine instead.
- Translations can trail the speech by the model's response time. Interim display and the playback lead keep captions close to real time, but exact timing depends on the session.
- Batch subtitle generation always uses the local ASR model and the text LLM (or Hy-MT3 when that engine is selected).

## Subtitle workflow

1. Open a media file or URL.
2. Load SRT, WebVTT, ASS, or SSA, or let mpv select an embedded/sidecar track.
3. Edit text and microsecond timestamps, split/merge/duplicate/shift cues, or drag/resize cues on the timeline.
4. Use **AI → Generate subtitles**, **Translate**, or **Summarize** as needed.
5. Save as SRT, VTT, or ASS. Converting a styled format to a simpler format shows a style-loss notice while preserving text and timing.
6. Or run **AI → Batch subtitles…** to apply this workflow to a queue of local files, saving `filename.srt` and optional `filename.translated.srt` beside each media file.

The subtitle encoding setting supports UTF-8 and installed Windows code pages. Editor changes are mirrored to mpv through a debounced temporary ASS overlay and are protected by save/discard prompts.

Playback subtitles follow the **Video, audio, batch engine** choice: the local engines transcribe the whole file at the ASR model's own pace before translating, while Gemini 4 Live Translate streams the audio at the playback pace and records translated cues as they arrive.

## Camera and live captions

Open **Tools → Camera and live captions**:

1. Select a camera, microphone, and supported camera format.
2. Start preview; optionally save MP4 capture.
3. Configure the ASR model first, then start live captions.

Captions use the **Windows and camera caption engine** selected in Settings (see [AI engines](#ai-engines)).

Microphone audio is captured through WASAPI, resampled to 16 kHz mono PCM, and passed through bounded drop-oldest channels. Partial captions are visually dimmed; final captions are fully opaque. Windows loopback captions decode a rolling window every second, keep the recent ASR tail editable, and send only newly committed clause-sized deltas to the translation model. Streaming translation tokens are rendered immediately; an idle flush handles stable text that has not yet reached punctuation. Font, size, colors, position, and maximum lines are configurable under Capture defaults. Windows camera/microphone privacy settings must permit desktop access.

## Screen capture and recording

Open **Tools → Capture & record**, then choose **Capture** or **Record** and a **Full screen**, **Window**, or **Region** target. The draggable overlay provides recording pause/resume and stop controls; press `Esc` to cancel target selection.

Screenshots are saved as PNG. Recordings are saved as H.264 MP4 files with AAC stereo audio from the default Windows playback device. OCR recognizes a selected area and copies its text to the clipboard. Files are written to the default folder configured in Settings.

### Scroll capture

Enable **Scroll capture** on the overlay and choose a **Window** target: AIMediaWorker scrolls the window from the top, captures newly exposed areas, and stitches them into a single tall PNG, then restores the scroll position.

### OCR and VLM OCR

Enable **VLM OCR** to recognize text with a vision language model instead of the local OCR engine. The selected region is sent to the LLM provider and model configured in Settings, and the recognized text with its translation is copied to the clipboard. VLM OCR and **Translate OCR** are mutually exclusive.

### Voice typing

Press the microphone button to the right of **VLM** and wait for the ready message. Then click the desired input field in another app and start speaking. Speech is recognized in real time and inserted at that cursor position; press the microphone button again to stop. The **Voice input engine** selects local ASR (the ASR model and microphone from Settings) or Gemini Transcribe Live 1 (default). The latter sends microphone audio to Google for transcription only and requires the Google API key in LLM settings.

### Capture only launch

To launch only the capture and recording overlay, run:

```powershell
AIMediaWorker.exe -capture
```

This command does not open the main window. When the overlay has focus, pressing `Esc` closes the overlay and terminates the capture-only process. While selecting a window or region, `Esc` cancels only the current selection and returns to the overlay.

## LLM providers

Supported provider profiles:

- **Local**: Unsloth Desktop, Ollama, and LM Studio
- **Cloud**: Google Gemini, Ollama Cloud, OpenCode Go, and OpenCode Zen

API keys are stored in Windows Credential Manager. The local Hy-MT3 engine bypasses these providers: it runs through CrispASR's chat C ABI and needs no API key.

## Keyboard shortcuts

| Gesture | Action |
|---|---|
| Space | Play/pause |
| Ctrl+B / Ctrl+F | Previous/next media |
| Ctrl+1 / Ctrl+2 / Ctrl+3 | Toggle timeline/status bar/side panel |
| Left / Right | Seek by the configured interval |
| Up / Down | Volume ±5 |
| M | Mute/unmute |
| V | Show/hide subtitles |
| Ctrl+Left / Ctrl+Right | Previous/next subtitle |
| Ctrl+S / Ctrl+Shift+S | Save/Save As |
| Ctrl+Z / Ctrl+Y | Undo/redo |
| Delete | Delete selected cues |
| Ctrl+W | Close the application |
| Enter / F / F11 | Toggle fullscreen |
| Esc | Leave fullscreen |
| Home / End | Seek to start/end |
| [ / ] | Set the A/B repeat start/end point (`]` returns to A immediately) |
| \ | Clear A/B repeat |
| Backspace | Play from A when set; otherwise play from the beginning |
| Ctrl+Shift+N | Play the current media from the beginning |

Double-clicking the video surface toggles play/pause.

## Settings, data, and diagnostics

Per-user data is stored below `%LOCALAPPDATA%\AIMediaWorker`:

- `settings.json`: atomically replaced application settings.
- `recent.json`: recent media and playback positions.
- `favorites.json`: favorite media and folders.
- `Logs\app.jsonl`: size-rotated structured diagnostics without credentials.

The UI supports English, 한국어, and 日本語 resources plus System/Light/Dark themes.

## License

Unless stated otherwise, AIMediaWorker source code is licensed under the [GNU General Public License v2.0 or later](https://www.gnu.org/licenses/old-licenses/gpl-2.0.html) (`GPL-2.0-or-later`). See [LICENSE](LICENSE). This project license does not replace the separate licenses for the third-party components listed below.

## Third-party licenses

AIMediaWorker uses, links to, or can download third-party software, native runtimes, and model weights. Those components remain under their own licenses. When redistributing a build, preserve the license and notice files supplied with each corresponding component. The ASR installer also copies matching `LICENSE*`, `THIRD_PARTY*`, and `README*` files from downloaded FFmpeg and CrispASR archives.

| Component | Use | License / notice |
|---|---|---|
| [Microsoft.WindowsAppSDK.WinUI](https://github.com/microsoft/WindowsAppSDK) 2.3.9 and its required Microsoft SDK packages | WinUI 3 runtime and Windows integration | Microsoft Software License Terms plus the package `license.txt` and `NOTICE.txt` files. |
| [Microsoft Windows SDK Build Tools](https://aka.ms/WinSDKProjectURL) 10.0.28000.2526 | Build and packaging | Microsoft Windows SDK license terms. |
| [System.Security.Cryptography.ProtectedData](https://github.com/dotnet/dotnet) 10.0.0 | Windows Credential Manager protection | MIT. |
| [NAudio](https://github.com/naudio/NAudio) 2.2.1 | WASAPI microphone and system-audio loopback capture | MIT; see the package `license.txt`. |
| [mpv/libmpv](https://github.com/mpv-player/mpv) | Media playback | GPLv2 or later by default. The exact binary distribution and its bundled libraries may carry additional notices. |
| [FFmpeg](https://ffmpeg.org/legal.html) / FFprobe | ASR audio extraction | LGPLv2.1 or later by default; optional GPL components can change the terms. Follow the license files included with the downloaded build. |
| [CrispASR](https://github.com/CrispStrobe/CrispASR) native runtime | ASR, in-process chat translation, and forced alignment | CrispASR itself is MIT; its bundled dependencies and notices remain separately licensed. |
| [Qwen3-ASR-1.7B GGUF](https://huggingface.co/cstr/qwen3-asr-1.7b-GGUF) and [Qwen3-ForcedAligner-0.6B GGUF](https://huggingface.co/cstr/qwen3-forced-aligner-0.6b-GGUF) | Downloaded ASR model weights | Apache-2.0 according to the respective model cards. Model-specific terms still apply. |
| [Cohere Transcribe 2 GGUF](https://huggingface.co/cstr/cohere-transcribe-2.0-GGUF) and [Transcribe 2 Nano GGUF](https://huggingface.co/cstr/cohere-transcribe-2.0-nano-GGUF) | Downloaded ASR model weights | See the respective model cards; model-specific terms still apply. |
| [Hy-MT3-1.8B GGUF](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF) | Downloaded translation model weights | Apache-2.0 according to the model card. Model-specific terms still apply. |
| [Microsoft.NET.Test.Sdk](https://github.com/microsoft/vstest) 18.0.1 | Test-only dependency | MIT. |
| [xUnit](https://github.com/xunit/xunit) 2.9.3 and [xunit.runner.visualstudio](https://github.com/xunit/visualstudio.xunit) 3.1.5 | Test-only dependencies | Apache-2.0. |

Transitive NuGet dependencies are governed by their own package license and notice files as well. In particular, review the `NOTICE.txt` and `license.txt` files shipped in the Microsoft Windows App SDK package when redistributing its runtime.
