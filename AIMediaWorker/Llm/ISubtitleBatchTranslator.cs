using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Llm;

/// <summary>
/// Batch translation contract shared by the configured text LLM providers and
/// the in-process CrispASR Hy-MT3 translator.
/// </summary>
public interface ISubtitleBatchTranslator
{
    Task<IReadOnlyDictionary<Guid, string>> TranslateAsync(
        IReadOnlyCollection<SubtitleCue> cues,
        string targetLanguage,
        IProgress<TranslationProgress>? progress = null,
        Func<TranslationBatch, CancellationToken, Task>? batchCompleted = null,
        int batchSize = 10,
        IReadOnlyCollection<SubtitleCue>? contextCues = null,
        CancellationToken cancellationToken = default);
}
