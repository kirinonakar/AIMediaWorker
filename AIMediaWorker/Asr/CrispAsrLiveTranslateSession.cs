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
    private const long SilenceFlushMicroseconds = 800_000;
    private static readonly TimeSpan FlushPollInterval = TimeSpan.FromMilliseconds(200);
    private readonly object _stateSync = new();
    private readonly CrispAsrLiveTranslateOptions _options;
    private readonly AsrWorkerClient _asr = new();
    private readonly LiveCaptionStabilizer _stabilizer;
    private readonly Channel<TranslationItem> _translations = Channel.CreateUnbounded<TranslationItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _startTask;
    private Task? _translationTask;
    private Task? _flushTask;
    private CrispAsrChatTranslator? _translator;
    private string? _streamId;
    private long _receivedSamples;
    private string _pendingText = string.Empty;
    private double _pendingEndSeconds;
    private double _latestEndSeconds;
    private long _lastSpeechTimestamp;
    private int _sentenceId;
    private int _utteranceId;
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
        _lastSpeechTimestamp = Stopwatch.GetTimestamp();
        _translationTask = Task.Run(() => TranslateLoopAsync(_cancellation.Token), CancellationToken.None);
        _flushTask = Task.Run(() => FlushSilenceLoopAsync(_cancellation.Token), CancellationToken.None);
    }

    /// <summary>Feeds 16 kHz mono PCM16 audio to the in-process recogniser.</summary>
    public async Task WriteAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken cancellationToken = default)
    {
        if (pcm16.IsEmpty || _completed) return;
        await StartAsync(cancellationToken).ConfigureAwait(false);
        var streamId = _streamId;
        if (streamId is null) return;
        Interlocked.Add(ref _receivedSamples, pcm16.Length / sizeof(short));
        if (AsrSpeechDetector.HasSpeech(pcm16.Span))
        {
            lock (_stateSync) _lastSpeechTimestamp = Stopwatch.GetTimestamp();
        }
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
        var flushTask = _flushTask;
        if (flushTask is not null)
        {
            try { await flushTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }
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

            var endMicroseconds = result.Segments is { Count: > 0 }
                ? result.Segments.Max(segment => segment.EndMicroseconds)
                : result.Segment?.EndMicroseconds
                  ?? Interlocked.Read(ref _receivedSamples) * 1_000_000L / SampleRate;
            var endSeconds = Math.Max(0, endMicroseconds / 1_000_000d);
            _latestEndSeconds = Math.Max(_latestEndSeconds, endSeconds);

            // The provisional tail matches the rolling-window display: the capture
            // windows replace their interim line with it, while the playback
            // controller shows it as a draft caption.
            var draft = update.UnstableText.Trim();
            if (!update.IsFinal && draft.Length > 0)
                Raise(new CrispAsrLiveCaption(draft, string.Empty, false, endSeconds, 0, 0, _sentenceId + 1));

            AppendCommitted(update.CommittedDelta, endSeconds);
            if (update.IsFinal) CompleteTranslations();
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

    /// <summary>
    /// Flushes the uncommitted tail after a pause without closing the
    /// translation channel. Only the stream's final event completes it.
    /// </summary>
    private async Task FlushSilenceLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(FlushPollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_completed || _completing) return;
                FlushIfSilent();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
    }

    private void FlushIfSilent()
    {
        var now = Stopwatch.GetTimestamp();
        lock (_stateSync)
        {
            if (_completed || _completing) return;
            if (_stabilizer.ProvisionalText.Length == 0 && _pendingText.Length == 0) return;
            var silentMicroseconds = (now - _lastSpeechTimestamp) * 1_000_000L / Stopwatch.Frequency;
            if (silentMicroseconds < SilenceFlushMicroseconds) return;

            LiveCaptionUpdate update;
            try { update = _stabilizer.Flush(); }
            catch (Exception exception)
            {
                Failed?.Invoke(this, exception);
                return;
            }

            AppendCommitted(update.CommittedDelta, _latestEndSeconds);
            FlushPendingTranslation();
        }
    }

    private void CompleteTranslations()
    {
        FlushPendingTranslation();
        _translations.Writer.TryComplete();
    }

    private void FlushPendingTranslation()
    {
        var text = _pendingText.Trim();
        if (text.Length > 0) Enqueue(text, _pendingEndSeconds);
        _pendingText = string.Empty;
    }

    private void Enqueue(string text, double endSeconds)
    {
        var normalized = text.Trim();
        if (normalized.Length == 0) return;
        _sentenceId++;
        _translations.Writer.TryWrite(new TranslationItem(normalized, endSeconds, _sentenceId));
    }

    private async Task TranslateLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in _translations.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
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

    private sealed record TranslationItem(string Text, double EndSeconds, int SentenceId);
}
