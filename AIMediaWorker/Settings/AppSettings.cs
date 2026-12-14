using AIMediaWorker.Playback;
using AIMediaWorker.Asr;
using System.Text.Json.Serialization;

namespace AIMediaWorker.Settings;

public enum AppTheme { System, Light, Dark }
public enum AppLanguage { Default, English, Korean, Japanese }
public enum AsrDevice { Auto, Cpu, Cuda }
public enum AsrPrecision { Auto, Float32, Float16, BFloat16, Int8 }
// Values are persisted in settings.json, so new members are only ever appended.
public enum ThinkingLevel { Default, Off, Low, Medium, High, XHigh, Max, Minimal }
// LocalLlm transcribes with the loaded ASR model and translates its cues with
// a text LLM, CrispAsrLiveTranslate runs CrispASR's streaming
// recognition + Hy-MT3 translation pipeline, and GeminiLiveTranslate streams
// the audio to the Gemini Live API.
public enum LiveTranslateMode { LocalLlm, CrispAsrLiveTranslate, GeminiLiveTranslate, GeminiTranscribeHyMt }
// Voice input either recognizes locally with the ASR model or streams the
// microphone to the Gemini Live API.
public enum VoiceInputMode { LocalAsr, GeminiLive }

public sealed class AppSettings
{
    public void CopyMainWindowStateFrom(AppSettings current)
    {
        Window = current.Window;
        Playback.ShowSubtitles = current.Playback.ShowSubtitles;
        Asr.GenerateSubtitles = current.Asr.GenerateSubtitles;
        Llm.TranslateSubtitles = current.Llm.TranslateSubtitles;
    }

    public const int CurrentSchemaVersion = 10;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public PlaybackSettings Playback { get; set; } = new();
    public SubtitleSettings Subtitle { get; set; } = new();
    public AsrSettings Asr { get; set; } = new();
    public NetworkSettings Network { get; set; } = new();
    public CaptureSettings Capture { get; set; } = new();
    public LlmSettings Llm { get; set; } = new();
    public GeneralSettings General { get; set; } = new();
    public WindowLayoutSettings Window { get; set; } = new();
}

public sealed class PlaybackSettings
{
    public string Renderer { get; set; } = "gpu-next";
    public HardwareDecoder HardwareDecoder { get; set; } = HardwareDecoder.Auto;
    public HdrOutputMode HdrOutput { get; set; } = HdrOutputMode.Auto;
    public RtxVideoSuperResolutionMode RtxVideoSuperResolution { get; set; } = RtxVideoSuperResolutionMode.Auto;
    public double DefaultVolume { get; set; } = 100;
    public double PlaybackRate { get; set; } = 1;
    public double SeekIntervalSeconds { get; set; } = 5;
    public bool UseLargeToolbarIcons { get; set; }
    public string? DefaultAudioLanguage { get; set; }
    public string? DefaultSubtitleLanguage { get; set; }
    public bool ShowSubtitles { get; set; } = true;
}

public sealed class SubtitleSettings
{
    public const string DefaultFontFamily = "Noto Sans CJK JP";
    public string FontFamily { get; set; } = DefaultFontFamily;
    public double FontSize { get; set; } = 42;
    public string Color { get; set; } = "#FFFFFFFF";
    public string Background { get; set; } = "#80000000";
    public double Outline { get; set; } = 2;
    public int BottomMargin { get; set; } = 45;
    public string Encoding { get; set; } = "utf-8";
    public SegmentationSettings Segmentation { get; set; } = new();
}

public sealed class SegmentationSettings
{
    public double MinimumCueSeconds { get; set; } = 1;
    public double MaximumCueSeconds { get; set; } = 6;
    public int MaximumLines { get; set; } = 2;
    public int TargetCharactersPerLine { get; set; } = 24;
    public double SilenceSplitSeconds { get; set; } = 0.6;
    public double MaximumCharactersPerSecond { get; set; } = 20;
}

public sealed class AsrSettings
{
    public const string DefaultModelId = AsrRuntimePaths.Transcribe2ModelFileName;
    public const string DefaultAlignerId = AsrRuntimePaths.AlignerModelFileName;

    // Custom asr-worker folder holding crispasr, ffmpeg, and models. Null uses
    // the default folder beside the executable.
    public string? WorkerDirectory { get; set; }
    // Catalog id from AsrModelCatalog; ModelPath keeps the GGUF file name the
    // engine loads, so older settings files continue to resolve.
    public string? ModelId { get; set; } = AsrModelCatalog.Transcribe2Id;
    public string? ModelPath { get; set; } = DefaultModelId;
    public string? AlignerPath { get; set; } = DefaultAlignerId;
    public string CrispAsrRuntimeDirectory { get; set; } = AsrRuntimePaths.CrispAsrRuntimeDirectory;
    public AsrDevice Device { get; set; } = AsrDevice.Auto;
    public AsrPrecision Precision { get; set; } = AsrPrecision.Auto;
    public string Language { get; set; } = "auto";
    public bool UseVad { get; set; } = true;
    public double ChunkDurationSeconds { get; set; } = 30;
    public bool GenerateSubtitles { get; set; }
}

public sealed class NetworkSettings
{
    public int TimeoutSeconds { get; set; } = 30;
    public string? Proxy { get; set; }
    public List<WebDavServerSettings> WebDavServers { get; set; } = [];
}

public sealed class WebDavServerSettings
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Authentication { get; set; } = "Basic";

    // Read only for migrating settings created before connection details moved to Windows Credential Manager.
    [JsonPropertyName("Url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyUrl { get; set; }

    [JsonPropertyName("Username")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyUsername { get; set; }
}

public sealed class CaptureSettings
{
    public string? CaptureFolder { get; set; }
    public string? CameraDeviceId { get; set; }
    public string? MicrophoneDeviceId { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int FrameRate { get; set; } = 30;
    public double CaptionFontSize { get; set; } = 32;
    public string CaptionTextColor { get; set; } = "#FFFFFFFF";
    public string CaptionBackgroundColor { get; set; } = "#A0000000";
    public string CaptionPosition { get; set; } = "Bottom";
    public int CaptionMaximumLines { get; set; } = 2;
    public double WindowsCaptionFontSize { get; set; } = 20;
    public bool WindowsCaptionTranslationOnly { get; set; }
    public bool WindowsCaptionShowPrevious { get; set; } = true;
    public int WindowsCaptionPreviousSentenceCount { get; set; } = 1;
}

public sealed class LlmSettings
{
    public const string DefaultGeminiLiveModel = "gemini-4-live-translate";

    public string Provider { get; set; } = "Unsloth Desktop";
    public string? Model { get; set; }
    public ThinkingLevel ThinkingLevel { get; set; } = ThinkingLevel.Default;
    public string TranslationLanguage { get; set; } = "English";
    public bool TranslateSubtitles { get; set; }
    // Legacy single engine choice. Settings saved before schema 10 migrate this
    // value into the per-use engines below, so it is only read during migration.
    public LiveTranslateMode LiveTranslate { get; set; } = LiveTranslateMode.CrispAsrLiveTranslate;
    // Engine for video/audio playback subtitles and batch subtitle jobs: local
    // ASR plus a text LLM, local ASR plus in-process Hy-MT3, or Gemini Live.
    public bool HyMtSubtitleContext { get; set; }
    public LiveTranslateMode MediaEngine { get; set; } = LiveTranslateMode.CrispAsrLiveTranslate;
    // Engine for Windows captions and camera live captions.
    public LiveTranslateMode CaptionEngine { get; set; } = LiveTranslateMode.CrispAsrLiveTranslate;
    // Engine for capture voice input, which only needs a transcript.
    public VoiceInputMode VoiceInput { get; set; } = VoiceInputMode.LocalAsr;
    public string GeminiLiveModel { get; set; } = DefaultGeminiLiveModel;
    public Dictionary<string, List<string>> CachedModels { get; set; } = [];
}

public sealed class GeneralSettings
{
    public const string DefaultUiFontFamily = "Noto Sans CJK JP";
    public const AppTheme DefaultTheme = AppTheme.Dark;

    public AppLanguage Language { get; set; } = AppLanguage.Default;
    public AppTheme Theme { get; set; } = DefaultTheme;
    public string UiFontFamily { get; set; } = DefaultUiFontFamily;
    public int RecentMediaCount { get; set; } = 20;
    public bool ResumePlayback { get; set; } = true;
    public string? DefaultFolder { get; set; }
    public Dictionary<string, string> Shortcuts { get; set; } = ShortcutActions.CreateDefaults();
}

public sealed class WindowLayoutSettings
{
    public const double MinimumBottomPanelHeight = 64;

    public bool HasPlacement { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 820;
    public bool IsMaximized { get; set; }
    public bool IsRightPanelVisible { get; set; } = true;
    public bool IsBottomPanelVisible { get; set; } = true;
    public bool IsStatusPanelVisible { get; set; } = true;
    public double RightPanelWidth { get; set; } = 360;
    public double BottomPanelHeight { get; set; } = 160;
}
