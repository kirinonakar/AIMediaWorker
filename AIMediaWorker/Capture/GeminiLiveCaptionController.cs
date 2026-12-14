using System.Threading.Channels;
using AIMediaWorker.Llm;
using AIMediaWorker.Asr;
using AIMediaWorker.Settings;
using AIMediaWorker.Localization;

namespace AIMediaWorker.Capture;

/// <summary>
/// Streams captured audio to Gemini for live translation or transcription with local Hy-MT3.
/// </summary>
public sealed class GeminiLiveCaptionController : IAsyncDisposable
{
    private readonly GeminiCaptionPause _pause = new();
    private readonly AsrSettings? _localTranslation;
    private readonly GeminiCaptionTranslations _translations = new();
    private CrispAsrChatTranslator? _translator;
    private Task? _translationPump;
    private readonly AudioCaptureService _audio = new();
    private readonly GeminiLiveTranslateClient _client = new();
    private readonly Channel<byte[]> _audioQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false
    });
    private CancellationTokenSource? _cancellation;
    private Task? _pump;

    public bool IsRunning { get; private set; }
    public event EventHandler<GeminiLiveTranscription>? InputTranscriptionReceived;
    public event EventHandler<GeminiLiveTranscription>? OutputTranscriptionReceived;
    public event EventHandler? TurnCompleted;
    public event EventHandler<Exception>? Failed;
    public event EventHandler<string?>? Disconnected;

    public GeminiLiveCaptionController(AsrSettings? localTranslation = null)
    {
        _localTranslation = localTranslation;
        _client.VoiceActivityReceived += (_, activity) => _pause.OnVoiceActivity(activity.IsStart, Environment.TickCount64);
        _client.InputTranscriptionReceived += OnClientInput;
        _client.OutputTranscriptionReceived += OnClientOutput;
        _client.TurnCompleted += OnClientTurnCompleted;
        _client.Failed += OnClientFailed;
        _client.Disconnected += OnClientDisconnected;
        _audio.Pcm16Available += OnPcm16Available;
        _audio.CaptureFailed += OnCaptureFailed;
    }

    public Task StartLoopbackAsync(
        string? renderDeviceId,
        string apiKey,
        string model,
        string targetLanguageCode,
        string? sourceLanguageCode = null,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(renderDeviceId, loopback: true, apiKey, model, targetLanguageCode, sourceLanguageCode, cancellationToken);

    /// <summary>Starts live translation fed by a microphone instead of system audio.</summary>
    public Task StartAsync(
        string? microphoneDeviceId,
        string apiKey,
        string model,
        string targetLanguageCode,
        string? sourceLanguageCode = null,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(microphoneDeviceId, loopback: false, apiKey, model, targetLanguageCode, sourceLanguageCode, cancellationToken);

    private async Task StartCoreAsync(
        string? deviceId,
        bool loopback,
        string apiKey,
        string model,
        string targetLanguageCode,
        string? sourceLanguageCode,
        CancellationToken cancellationToken)
    {
        if (IsRunning) return;
        while (_audioQueue.Reader.TryRead(out _)) { }
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellation.Token;
        try
        {
            if (_localTranslation is not null)
            {
                model = GeminiLiveTranslateClient.TranscribeModel;
                var anchor = _localTranslation.CrispAsrRuntimeDirectory;
                var runtime = AsrRuntimePaths.GetCrispAsrRuntimeDirectory(anchor);
                var path = AsrRuntimePaths.GetTranslationModelPath(anchor);
                if (!File.Exists(Path.Combine(runtime, "crispasr.dll")))
                    throw new AsrWorkerException("CRISPASR_RUNTIME_MISSING", UserMessageSource.Get("CrispAsrLiveRuntimeMissingMessage"));
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                    throw new AsrWorkerException("TRANSLATION_MODEL_NOT_FOUND", UserMessageSource.Get("CrispAsrLiveTranslationModelMissingMessage"));
                _translator = await Task.Run(() => CrispAsrChatTranslator.Open(runtime, path, targetLanguageCode), token).ConfigureAwait(false);
                _translationPump = Task.Run(() => TranslateAsync(token), token);
            }
            await _client.ConnectAsync(apiKey, model, targetLanguageCode, sourceLanguageCode, token).ConfigureAwait(false);
            _pump = Task.Run(() => PumpAsync(loopback, token), token);
            IsRunning = true;
            if (loopback) await _audio.StartLoopbackAsync(deviceId, cancellationToken).ConfigureAwait(false);
            else await _audio.StartAsync(deviceId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        IsRunning = false;
        await _audio.StopAsync().ConfigureAwait(false);
        _cancellation?.Cancel();
        if (_pump is not null)
        {
            try { await _pump.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        if (_translationPump is not null)
        {
            try { await _translationPump.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            _translationPump = null;
        }
        if (_translator is not null)
        {
            await _translator.DisposeAsync().ConfigureAwait(false);
            _translator = null;
        }
        await _client.DisconnectAsync(cancellationToken).ConfigureAwait(false);
        _cancellation?.Dispose();
        _cancellation = null;
        _pump = null;
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); } catch { }
        _audio.Pcm16Available -= OnPcm16Available;
        _audio.CaptureFailed -= OnCaptureFailed;
        await _audio.DisposeAsync().ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    private Task TranslateAsync(CancellationToken token) =>
        _translations.RunAsync(
            (source, cancellation) => _translator!.TranslateAsync(source, cancellation),
            result => OutputTranscriptionReceived?.Invoke(this, result),
            exception => Failed?.Invoke(this, exception), token);

    private async Task PumpAsync(bool loopback, CancellationToken cancellationToken)
    {
        // WASAPI may stop delivering callbacks entirely when all render streams pause.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        var buffer = new List<byte>(3200);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                buffer.Clear();
                while (_audioQueue.Reader.TryRead(out var chunk)) buffer.AddRange(chunk);
                var audio = buffer.ToArray();
                var flush = loopback && _pause.Observe(audio, Environment.TickCount64);
                if (audio.Length > 0)
                    await _client.SendAudioAsync(audio, cancellationToken).ConfigureAwait(false);
                if (flush)
                    await _client.SendAudioStreamEndAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
    }

    private void OnPcm16Available(object? sender, ReadOnlyMemory<byte> data) => _audioQueue.Writer.TryWrite(data.ToArray());
    private void OnCaptureFailed(object? sender, Exception exception) => Failed?.Invoke(this, exception);
    private void OnClientInput(object? sender, GeminiLiveTranscription transcription)
    {
        InputTranscriptionReceived?.Invoke(this, transcription);
        if (_localTranslation is not null) _translations.Submit(transcription);
    }
    private void OnClientOutput(object? sender, GeminiLiveTranscription transcription) => OutputTranscriptionReceived?.Invoke(this, transcription);
    private void OnClientTurnCompleted(object? sender, EventArgs e)
    {
        if (_localTranslation is not null) _translations.FinishTurn();
        TurnCompleted?.Invoke(this, EventArgs.Empty);
    }
    private void OnClientFailed(object? sender, Exception exception) => Failed?.Invoke(this, exception);
    private void OnClientDisconnected(object? sender, string? reason) => Disconnected?.Invoke(this, reason);
}
