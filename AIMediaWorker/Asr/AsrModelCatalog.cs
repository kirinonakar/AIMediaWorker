namespace AIMediaWorker.Asr;

/// <summary>
/// A local ASR model the application can install into asr-worker/models and
/// run through the CrispASR session ABI. Every entry is a single-file GGUF that
/// CrispASR opens by inspecting its general.architecture metadata.
/// </summary>
public sealed record AsrModelDefinition(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    string Architecture,
    bool UsesQwen3Aligner);

public static class AsrModelCatalog
{
    public const string Qwen3Id = "qwen3-asr-1.7b";
    public const string Transcribe2Id = "cohere-transcribe-2.0";
    public const string Transcribe2NanoId = "cohere-transcribe-2.0-nano";

    // Q8_0 matches the precision the installer has used for local models.
    private const string Qwen3Url = "https://huggingface.co/cstr/qwen3-asr-1.7b-GGUF/resolve/main/qwen3-asr-1.7b-q8_0.gguf?download=true";
    private const string Transcribe2Url = "https://huggingface.co/cstr/cohere-transcribe-2.0-GGUF/resolve/main/cohere-transcribe-2-q8_0.gguf?download=true";
    private const string Transcribe2NanoUrl = "https://huggingface.co/cstr/cohere-transcribe-2.0-nano-GGUF/resolve/main/cohere-transcribe-2-nano-q8_0.gguf?download=true";

    public static AsrModelDefinition[] Models { get; } =
    [
        new(Qwen3Id, "Qwen3-ASR 1.7B", AsrRuntimePaths.AsrModelFileName, Qwen3Url,
            "qwen3asr", UsesQwen3Aligner: true),
        // Cohere Transcribe 2 ships native word timestamps, so the Qwen3
        // forced aligner is neither downloaded nor applied for these models.
        new(Transcribe2Id, "Cohere Transcribe 2", AsrRuntimePaths.Transcribe2ModelFileName, Transcribe2Url,
            "cohere-transcribe-v2", UsesQwen3Aligner: false),
        new(Transcribe2NanoId, "Cohere Transcribe 2 Nano", AsrRuntimePaths.Transcribe2NanoModelFileName, Transcribe2NanoUrl,
            "cohere-transcribe-v2", UsesQwen3Aligner: false)
    ];

    // Cohere Transcribe 2 is the default; Qwen3 stays available in the list.
    public static AsrModelDefinition Default => Models.First(model => model.Id == Transcribe2Id);

    /// <summary>Resolves a catalog entry from its id or from a stored file name.</summary>
    public static AsrModelDefinition Resolve(string? idOrFileName)
    {
        var value = idOrFileName?.Trim();
        if (string.IsNullOrEmpty(value)) return Default;

        var fileName = Path.GetFileName(value);
        foreach (var model in Models)
        {
            if (string.Equals(model.Id, value, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(model.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                return model;
        }

        return Default;
    }
}
