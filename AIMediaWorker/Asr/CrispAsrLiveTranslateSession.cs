using System.Diagnostics;
using AIMediaWorker.Llm;
using AIMediaWorker.Localization;
using AIMediaWorker.Settings;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Configuration for one in-process CrispASR recognition + Hy-MT3 translation run.</summary>
internal sealed record CrispAsrLiveTranslateOptions(
    string RuntimeDirectory,
    string AsrModelPath,
    string AlignerPath,
    string TranslationModelPath,
    string Device,
    string Precision,
    string SourceLanguage,
    string TargetLanguage,
    Action<string>? Diagnostic = null)
{
    /// <summary>
    /// Resolves the in-process CrispASR runtime, ASR model, and Hy-MT3 GGUF.
    /// Throws with a user-facing message when a component is missing.
    /// </summary>
    public static CrispAsrLiveTranslateOptions Create(AppSettings settings)
    {
        var anchor = settings.Asr.CrispAsrRuntimeDirectory;
        var runtimeDirectory = AsrRuntimePaths.GetCrispAsrRuntimeDirectory(anchor);
        if (!File.Exists(Path.Combine(runtimeDirectory, "crispasr.dll")))
            throw new AsrWorkerException("CRISPASR_RUNTIME_MISSING",
                UserMessageSource.Get("CrispAsrLiveRuntimeMissingMessage"));

        var modelsDirectory = AsrRuntimePaths.GetModelsDirectory(anchor);
        var asrModel = Path.Combine(modelsDirectory, AsrModelCatalog.Resolve(settings.Asr.ModelId).FileName);
        if (!File.Exists(asrModel) || new FileInfo(asrModel).Length == 0)
            throw new AsrWorkerException("ASR_MODEL_NOT_FOUND",
                UserMessageSource.Get("CrispAsrLiveModelMissingMessage"));

        var translationModel = AsrRuntimePaths.GetTranslationModelPath(anchor);
        if (!File.Exists(translationModel) || new FileInfo(translationModel).Length == 0)
            throw new AsrWorkerException("TRANSLATION_MODEL_NOT_FOUND",
                UserMessageSource.Get("CrispAsrLiveTranslationModelMissingMessage"));

        var aligner = Path.Combine(modelsDirectory, AsrRuntimePaths.AlignerModelFileName);
        var sourceLanguage = string.IsNullOrWhiteSpace(settings.Asr.Language) ? "auto" : settings.Asr.Language.Trim();
        return new CrispAsrLiveTranslateOptions(
            runtimeDirectory, asrModel, aligner, translationModel,
            settings.Asr.Device.ToString(), settings.Asr.Precision.ToString(),
            sourceLanguage, LiveTranslateLanguages.Resolve(settings.Llm.TranslationLanguage));
    }
}

/// <summary>
/// One committed or draft sentence from the in-process pipeline. Translation
/// events are final for their sentence; draft events carry the provisional
/// remainder of the sentence still being recognized.
/// </summary>
internal sealed record CrispAsrLiveCaption(
    string Text,
    string Translation,
    bool IsFinal,
    long? StartMicroseconds,
    long EndMicroseconds,
    double LagSeconds,
    int UtteranceId,
    int SentenceId);

/// <summary>
/// Runs CrispASR entirely inside the process: the streaming ASR session turns
/// PCM into committed sentences and the chat session translates them with the
/// Hy-MT3 GGUF. No helper process and no text LLM provider are involved.
/// </summary>
internal sealed class CrispAsrLiveTranslateSession : IAsyncDisposable
{
    private const int SampleRate = 16_000;
    // Let the rolling decoder settle briefly so a half-recognized word is not
    // translated as a separate caption.
    private const int DraftSettleMilliseconds = 120;
    private readonly object _stateSync = new();
    private readonly CrispAsrLiveTranslateOptions _options;
    private readonly CrispAsrModels _models;
    private readonly bool _ownsModels;
    private readonly LiveCaptionStabilizer _stabilizer;
    private readonly CrispAsrSentenceBuffer _sentences = new();
    private readonly CrispAsrTranslationQueue _translations;
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _startTask;
    private Task? _translationTask;
    private Task? _disposeTask;
    private CrispAsrChatTranslator? _translator;
    private string? _streamId;
    private long _receivedSamples;
    private int _utteranceId;
    private DraftTranslation? _latestDraft;
    private string _lastDraftTranslation = string.Empty;
    private volatile bool _completed;
    private bool _completing;

    public event EventHandler<CrispAsrLiveCaption>? CaptionReceived;
    public event EventHandler<Exception>? Failed;

    public CrispAsrLiveTranslateSession(CrispAsrLiveTranslateOptions options, bool displayOnly,
        CrispAsrModels? models = null)
    {
        _options = options;
        _ownsModels = models is null;
        _models = models ?? new CrispAsrModels();
        _translations = new CrispAsrTranslationQueue(displayOnly);
        _stabilizer = new LiveCaptionStabilizer(language: options.SourceLanguage);
        _models.Asr.WorkerLog += OnWorkerLog;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null || _completed, this);
            return _startTask ??= StartCoreAsync(cancellationToken);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellation.Token);
        await _models.LoadAsrAsync(_options.RuntimeDirectory, _options.AsrModelPath, _options.AlignerPath,
            _options.Device, _options.Precision, null, linked.Token).ConfigureAwait(false);
        _translator = await _models.GetTranslatorAsync(_options, linked.Token).ConfigureAwait(false);
        _streamId = await _models.Asr.StartStreamingAsync(_options.SourceLanguage, OnAsrResultAsync, linked.Token)
            .ConfigureAwait(false);
        _translationTask = Task.Run(() => TranslateLoopAsync(_cancellation.Token), CancellationToken.None);
    }

    /// <summary>Feeds 16 kHz mono PCM16 audio to the in-process recogniser.</summary>
    public async Task WriteAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken cancellationToken = default)
    {
        if (pcm16.IsEmpty || _completed) return;
        await StartAsync(cancellationToken).ConfigureAwait(false);
        var streamId = _streamId;
        if (streamId is null) return;
        Interlocked.Add(ref _receivedSamples, pcm16.Length / sizeof(short));
        await _models.Asr.PushAudioAsync(streamId, pcm16, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Flushes the final ASR result and waits for the queued sentence
    /// translations so the last caption is not lost at end of stream.
    /// </summary>
    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateSync)
        {
            if (_completed || _completing) return;
            _completing = true;
        }
        try
        {
            if (_startTask is not null) await _startTask.ConfigureAwait(false);
            if (_streamId is { } streamId)
            {
                await _models.Asr.StopStreamingAsync(streamId, cancellationToken).ConfigureAwait(false);
                _streamId = null;
            }
        }
        finally
        {
            _completed = true;
            _translations.Complete();
        }
        if (_translationTask is not null)
            await _translationTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateSync)
        {
            _completed = true;
            return new(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        _cancellation.Cancel();
        _translations.Complete();
        _models.Asr.WorkerLog -= OnWorkerLog;
        try
        {
            if (_startTask is not null)
            {
                // StartAsync reports its own error. A late native open must still be released.
                await _startTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            if (_streamId is { } streamId)
                await _models.Asr.DiscardStreamAsync(streamId).ConfigureAwait(false);
            if (_translationTask is not null) await _translationTask.ConfigureAwait(false);
        }
        finally
        {
            _cancellation.Dispose();
            if (_ownsModels) await _models.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The stream's decode gate orders partial, silence-flush and final callbacks.
    private async Task OnAsrResultAsync(AsrEvent result, CancellationToken cancellationToken)
    {
        if (_completed) return;
        var update = _stabilizer.UpdateState(result);
        var fallbackEnd = Interlocked.Read(ref _receivedSamples) * 1_000_000L / SampleRate;
        foreach (var item in _sentences.Append(update, fallbackEnd))
        {
            lock (_stateSync)
            {
                _latestDraft = null;
                _lastDraftTranslation = string.Empty;
            }
            await _translations.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        }

        lock (_stateSync)
        {
            if (_completed || update.IsFinal || update.IsFlush || update.UnstableText.Length == 0)
            {
                _latestDraft = null;
                return;
            }
            var draft = update.UnstableText.Trim();
            var text = SubtitleTextFlow.Append(_sentences.Text, draft);
            var start = _sentences.Start ?? update.ProvisionalUnits.FirstOrDefault()?.StartMicroseconds;
            var end = update.ProvisionalUnits.LastOrDefault()?.EndMicroseconds ?? fallbackEnd;
            Raise(new CrispAsrLiveCaption(draft, string.Empty, false, start, end, 0, 0, _sentences.NextId));
            if (_latestDraft?.Text != text)
                _latestDraft = new DraftTranslation(text, draft, start, end, _sentences.NextId);
            _translations.QueueDraft();
        }
    }

    private async Task TranslateDraftAsync(CancellationToken cancellationToken)
    {
        lock (_stateSync)
        {
            if (_latestDraft is null || _completed) return;
        }

        // Coalesce the rolling updates that arrive while the decoder settles;
        // only the newest draft is worth translating.
        await Task.Delay(DraftSettleMilliseconds, cancellationToken).ConfigureAwait(false);

        DraftTranslation? draft;
        lock (_stateSync)
        {
            draft = _latestDraft;
            if (_completed || draft is null ||
                string.Equals(draft.Text, _lastDraftTranslation, StringComparison.Ordinal)) return;
        }

        var translator = _translator;
        if (translator is null) return;
        string translated;
        try
        {
            translated = await translator.TranslateAsync(draft.Text, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            try { _options.Diagnostic?.Invoke($"draft translation failed: {exception.Message}"); } catch { }
            return;
        }
        if (translated.Length == 0) return;

        lock (_stateSync)
        {
            // A newer draft, the committed sentence, or the end of the stream
            // has superseded this text while it was being translated.
            if (!ReferenceEquals(_latestDraft, draft) || _completed) return;
            _lastDraftTranslation = draft.Text;
            Raise(new CrispAsrLiveCaption(draft.DisplayText, translated, false, draft.Start, draft.End, 0, 0, draft.SentenceId));
        }
    }

    private async Task TranslateLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _translations.ReadAsync(cancellationToken).ConfigureAwait(false) is { } item)
            {
                if (item == TranslationItem.DraftMarker)
                {
                    await TranslateDraftAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var translator = _translator;
                if (translator is null) continue;
                var started = Stopwatch.GetTimestamp();
                string translated;
                try
                {
                    translated = await translator.TranslateAsync(item.Text, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    Failed?.Invoke(this, exception);
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (translated.Length == 0) continue;
                var lag = Stopwatch.GetElapsedTime(started).TotalSeconds;
                Raise(new CrispAsrLiveCaption(item.Text, translated, true, item.StartMicroseconds, item.EndMicroseconds, lag,
                    Interlocked.Increment(ref _utteranceId), item.SentenceId));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
        finally { _translations.Complete(); }
    }

    private void Raise(CrispAsrLiveCaption caption)
    {
        try { CaptionReceived?.Invoke(this, caption); }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
    }

    private void OnWorkerLog(object? sender, string message) => _options.Diagnostic?.Invoke(message);

    private sealed record DraftTranslation(string Text, string DisplayText, long? Start, long End, int SentenceId);
}
