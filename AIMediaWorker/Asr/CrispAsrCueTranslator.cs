using AIMediaWorker.Llm;
using AIMediaWorker.Settings;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Adapts the in-process Hy-MT3 chat translator to the batch translation
/// contract. Each cue is translated as its own sentence; the native chat
/// session serializes calls internally.
/// </summary>
internal sealed class CrispAsrCueTranslator : ISubtitleBatchTranslator, IAsyncDisposable
{
    private readonly CrispAsrChatTranslator _translator;
    private readonly bool _useContext;

    private CrispAsrCueTranslator(CrispAsrChatTranslator translator, bool useContext)
    {
        _translator = translator;
        _useContext = useContext;
    }

    public static CrispAsrCueTranslator Open(AppSettings settings)
    {
        var options = CrispAsrLiveTranslateOptions.Create(settings);
        return new CrispAsrCueTranslator(
            CrispAsrChatTranslator.Open(options.RuntimeDirectory, options.TranslationModelPath, options.TargetLanguage),
            settings.Llm.HyMtSubtitleContext);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> TranslateAsync(
        IReadOnlyCollection<SubtitleCue> cues,
        string targetLanguage,
        IProgress<TranslationProgress>? progress = null,
        Func<TranslationBatch, CancellationToken, Task>? batchCompleted = null,
        int batchSize = 10,
        IReadOnlyCollection<SubtitleCue>? contextCues = null,
        CancellationToken cancellationToken = default)
    {
        var input = cues.OrderBy(cue => cue.StartMicroseconds).ThenBy(cue => cue.EndMicroseconds).ToArray();
        var contexts = _useContext ? HyMtSubtitleContext.Build(contextCues ?? input) : null;
        var result = new Dictionary<Guid, string>();
        var completed = 0;
        foreach (var cue in input)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var translated = await _translator.TranslateAsync(cue.Text, cancellationToken, contexts?.GetValueOrDefault(cue.Id)).ConfigureAwait(false);
            if (translated.Length == 0) continue;
            result[cue.Id] = translated;
            completed++;
            if (batchCompleted is not null)
            {
                await batchCompleted(new TranslationBatch(
                    new Dictionary<Guid, string> { [cue.Id] = translated },
                    completed, input.Length), cancellationToken).ConfigureAwait(false);
            }
            progress?.Report(new TranslationProgress(completed, input.Length));
        }
        return result;
    }

    public ValueTask DisposeAsync() => _translator.DisposeAsync();
}
