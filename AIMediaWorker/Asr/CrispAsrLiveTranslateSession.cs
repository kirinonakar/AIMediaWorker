using System.Diagnostics;
using System.Threading.Channels;
using AIMediaWorker.Llm;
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
                Localization.LocalizationService.Get("CrispAsrLiveRuntimeMissingMessage"));

        var modelsDirectory = AsrRuntimePaths.GetModelsDirectory(anchor);
        var asrModel = Path.Combine(modelsDirectory, AsrModelCatalog.Resolve(settings.Asr.ModelId).FileName);
        if (!File.Exists(asrModel) || new FileInfo(asrModel).Length == 0)
            throw new AsrWorkerException("ASR_MODEL_NOT_FOUND",
                Localization.LocalizationService.Get("CrispAsrLiveModelMissingMessage"));

        var translationModel = AsrRuntimePaths.GetTranslationModelPath(anchor);
        if (!File.Exists(translationModel) || new FileInfo(translationModel).Length == 0)
            throw new AsrWorkerException("TRANSLATION_MODEL_NOT_FOUND",
                Localization.LocalizationService.Get("CrispAsrLiveTranslationModelMissingMessage"));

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
    double TimeSeconds,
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
    private const int MaximumOpenCharacters = 240;
    // Let the rolling decoder settle briefly so a half-recognized word is not
    // translated as a separate caption.
    private const int DraftSettleMilliseconds = 120;
    private readonly object _stateSync = new();
    private readonly CrispAsrLiveTranslateOptions _options;
    private readonly AsrWorkerClient _asr = new();
    private readonly LiveCaptionStabilizer _stabilizer;
    private readonly Channel<TranslationItem> _translations = Channel.CreateUnbounded<TranslationItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _startTask;
    private Task? _translationTask;
    private CrispAsrChatTranslator? _translator;
    private string? _streamId;
    private long _receivedSamples;
    private string _pendingText = string.Empty;
    private double _pendingEndSeconds;
    private double _latestEndSeconds;
    private int _sentenceId;
    private int _utteranceId;
    private DraftTranslation? _latestDraft;
    private string _lastDraftTranslation = string.Empty;
    private int _draftQueued;
    private bool _completed;
    private bool _completing;
    private bool _disposed;

    public event EventHandler<CrispAsrLiveCaption>? CaptionReceived;
    public event EventHandler<Exception>? Failed;

    public CrispAsrLiveTranslateSession(CrispAsrLiveTranslateOptions options)
    {
        _options = options;
        _stabilizer = new LiveCaptionStabilizer(language: options.SourceLanguage);
        _asr.LiveResultReceived += OnAsrResult;
        _asr.WorkerLog += OnWorkerLog;
    }

    /// <summary>Loads the ASR model and the Hy-MT3 chat model once per session.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default) =>
        _startTask ??= StartCoreAsync(cancellationToken);

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        await _asr.StartAsync(_options.RuntimeDirectory, cancellationToken).ConfigureAwait(false);
        await _asr.LoadModelAsync(_options.AsrModelPath, _options.AlignerPath,
            _options.Device, _options.Precision, cancellationToken: cancellationToken).ConfigureAwait(false);
        _translator = await Task.Run(() => CrispAsrChatTranslator.Open(
            _options.RuntimeDirectory, _options.TranslationModelPath, _options.TargetLanguage),
            cancellationToken).ConfigureAwait(false);
        _streamId = await _asr.StartStreamingAsync(_options.SourceLanguage, cancellationToken).ConfigureAwait(false);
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
        await _asr.PushAudioAsync(streamId, pcm16, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Flushes the final ASR result and waits for the queued sentence
    /// translations so the last caption is not lost at end of stream.
    /// </summary>
    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed) return;
        if (_startTask is null)
        {
            _completed = true;
            _translations.Writer.TryComplete();
            return;
        }

        lock (_stateSync)
        {
            if (_completing) return;
            _completing = true;
        }
        await _startTask.ConfigureAwait(false);
        var streamId = _streamId;
        if (streamId is not null)
        {
            _streamId = null;
            try
            {
                // StopStreamingAsync emits the final ASR result, which flushes
                // the open sentence into the translation queue.
                await _asr.StopStreamingAsync(streamId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _translations.Writer.TryComplete();
                throw;
            }
            catch (Exception exception)
            {
                Failed?.Invoke(this, exception);
                _translations.Writer.TryComplete();
            }
        }
        else _translations.Writer.TryComplete();

        _translations.Writer.TryComplete();
        _completed = true;
        var translationTask = _translationTask;
        if (translationTask is not null)
        {
            try { await translationTask.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_stateSync) _completed = true;
        _cancellation.Cancel();
        _asr.LiveResultReceived -= OnAsrResult;
        _asr.WorkerLog -= OnWorkerLog;
        try { await _asr.DisposeAsync().ConfigureAwait(false); } catch { }

        var translator = _translator;
        _translator = null;
        if (translator is not null)
        {
            try { await translator.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        _translations.Writer.TryComplete();
        var translationTask = _translationTask;
        if (translationTask is not null)
        {
            try { await translationTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        }
        _cancellation.Dispose();
    }

    private void OnAsrResult(object? sender, AsrEvent result)
    {
        if (_completed) return;
        lock (_stateSync)
        {
            LiveCaptionUpdate update;
            try { update = _stabilizer.UpdateState(result); }
            catch (Exception exception)
            {
                Failed?.Invoke(this, exception);
                return;
            }

            var hasEnd = result.Segments is { Count: > 0 } || result.Segment?.EndMicroseconds is not null;
            var endMicroseconds = result.Segments is { Count: > 0 }
                ? result.Segments.Max(segment => segment.EndMicroseconds)
                : result.Segment?.EndMicroseconds
                  ?? Interlocked.Read(ref _receivedSamples) * 1_000_000L / SampleRate;
            var endSeconds = hasEnd ? Math.Max(0, endMicroseconds / 1_000_000d) : _latestEndSeconds;
            if (hasEnd) _latestEndSeconds = Math.Max(_latestEndSeconds, endSeconds);

            // The provisional tail matches the rolling-window display: the capture
            // windows replace their interim line with it, while the playback
            // controller shows it as a draft caption.
            var draft = update.UnstableText.Trim();
            if (!update.IsFinal && !update.IsFlush && draft.Length > 0)
                Raise(new CrispAsrLiveCaption(draft, string.Empty, false, endSeconds, 0, 0, _sentenceId + 1));

            AppendCommitted(update.CommittedDelta, endSeconds);
            // Translate the sentence that is still being recognized as well;
            // waiting for its terminator is what made the Windows caption's
            // translation appear seconds after its source text.
            if (!update.IsFinal && !update.IsFlush && draft.Length > 0)
                QueueDraftTranslation(draft, endSeconds);
            if (update.IsFinal) CompleteTranslations();
            else if (update.IsFlush) FlushPendingTranslation();
        }
    }

    private void AppendCommitted(string delta, double endSeconds)
    {
        if (!string.IsNullOrWhiteSpace(delta))
            _pendingText = AppendText(_pendingText, delta.Trim());
        _pendingEndSeconds = Math.Max(_pendingEndSeconds, endSeconds);
        while (TryTakeSentence(out var sentence)) Enqueue(sentence, _pendingEndSeconds);
    }

    private bool TryTakeSentence(out string sentence)
    {
        sentence = string.Empty;
        var text = _pendingText;
        for (var index = 0; index < text.Length; index++)
        {
            if (!SubtitlePunctuation.IsSentenceTerminator(text, index)) continue;
            var end = index + 1;
            while (end < text.Length && SubtitlePunctuation.IsClosingCharacter(text[end])) end++;
            var candidate = text[..end].Trim();
            _pendingText = text[end..].TrimStart();
            if (candidate.Length == 0) continue;
            sentence = candidate;
            return true;
        }

        // Keep latency bounded for an unpunctuated monologue by committing a
        // long open sentence at the last clause or word boundary.
        if (text.Length >= MaximumOpenCharacters)
        {
            var split = text.LastIndexOfAny([' ', ',', '，', '、']);
            if (split <= 0 || split < text.Length / 2) split = text.Length;
            var candidate = text[..split].Trim();
            _pendingText = text[split..].TrimStart();
            if (candidate.Length > 0)
            {
                sentence = candidate;
                return true;
            }
        }
        return false;
    }

    private void CompleteTranslations()
    {
        FlushPendingTranslation();
        _translations.Writer.TryComplete();
    }

    private void FlushPendingTranslation()
    {
        // The open sentence is committed now, so its translation supersedes
        // any provisional translation that is queued or still in flight.
        _latestDraft = null;
        var text = _pendingText.Trim();
        if (text.Length > 0) Enqueue(text, _pendingEndSeconds);
        _pendingText = string.Empty;
    }

    private void Enqueue(string text, double endSeconds)
    {
        var normalized = text.Trim();
        if (normalized.Length == 0) return;
        _sentenceId++;
        // A committed sentence's own translation replaces the provisional one.
        _latestDraft = null;
        _lastDraftTranslation = string.Empty;
        _translations.Writer.TryWrite(new TranslationItem(normalized, endSeconds, _sentenceId));
    }

    /// <summary>
    /// Queues the sentence that is still being recognized for translation.
    /// Only one draft marker is kept in the queue and the newest text replaces
    /// the previous one, so a slow translator never works through a backlog of
    /// stale provisional captions.
    /// </summary>
    private void QueueDraftTranslation(string draft, double endSeconds)
    {
        var text = AppendText(_pendingText, draft).Trim();
        if (text.Length == 0) return;
        if (_latestDraft is { } existing && string.Equals(existing.Text, text, StringComparison.Ordinal)) return;
        _latestDraft = new DraftTranslation(text, draft, endSeconds, _sentenceId + 1);
        if (Interlocked.CompareExchange(ref _draftQueued, 1, 0) == 0)
            _translations.Writer.TryWrite(TranslationItem.DraftMarker);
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
            Raise(new CrispAsrLiveCaption(draft.DisplayText, translated, false, draft.EndSeconds, 0, 0, draft.SentenceId));
        }
    }

    private async Task TranslateLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in _translations.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (item.IsDraft)
                {
                    Interlocked.Exchange(ref _draftQueued, 0);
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
                if (translated.Length == 0) continue;
                var lag = Stopwatch.GetElapsedTime(started).TotalSeconds;
                Raise(new CrispAsrLiveCaption(item.Text, translated, true, item.EndSeconds, lag,
                    Interlocked.Increment(ref _utteranceId), item.SentenceId));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
    }

    private void Raise(CrispAsrLiveCaption caption)
    {
        try { CaptionReceived?.Invoke(this, caption); }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
    }

    private void OnWorkerLog(object? sender, string message) => _options.Diagnostic?.Invoke(message);

    private static string AppendText(string current, string addition)
    {
        if (current.Length == 0) return addition;
        if (addition.Length == 0) return current;
        var left = current[^1];
        var right = addition[0];
        var needsSpace = !char.IsWhiteSpace(left) && !char.IsWhiteSpace(right) &&
                         !SubtitlePunctuation.IsClosingCharacter(right) &&
                         !SubtitlePunctuation.IsSentenceTerminator(right) &&
                         !SubtitlePunctuation.IsComma(right) &&
                         !SubtitlePunctuation.IsClauseTerminator(right) &&
                         !IsCjk(left) && !IsCjk(right);
        return needsSpace ? $"{current} {addition}" : current + addition;
    }

    private static bool IsCjk(char value) =>
        value is >= '\u3040' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF' or >= '\u3000' and <= '\u303F';

    private sealed record TranslationItem(string Text, double EndSeconds, int SentenceId, bool IsDraft = false)
    {
        public static TranslationItem DraftMarker { get; } = new(string.Empty, 0, 0, IsDraft: true);
    }

    /// <summary>Provisional sentence text waiting for its live translation.</summary>
    private sealed record DraftTranslation(string Text, string DisplayText, double EndSeconds, int SentenceId);
}
