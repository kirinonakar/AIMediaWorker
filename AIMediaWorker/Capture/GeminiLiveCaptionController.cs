using System.Threading.Channels;
using AIMediaWorker.Llm;

namespace AIMediaWorker.Capture;

/// <summary>
/// Feeds the system's output audio to a Gemini Live session so a single request
/// produces both the source captions and their translation. This replaces the
/// local ASR model plus the separate text translation step.
/// </summary>
public sealed class GeminiLiveCaptionController : IAsyncDisposable
{
    // 100 ms of 16 kHz mono PCM16, the chunk size the Live API recommends.
    private const int ChunkBytes = 3200;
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

    public GeminiLiveCaptionController()
    {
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
        await _client.ConnectAsync(apiKey, model, targetLanguageCode, sourceLanguageCode, cancellationToken).ConfigureAwait(false);
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pump = Task.Run(() => PumpAsync(_cancellation.Token), CancellationToken.None);
        IsRunning = true;
        try
        {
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

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(ChunkBytes * 2);
        try
        {
            await foreach (var chunk in _audioQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                buffer.AddRange(chunk);
                if (buffer.Count < ChunkBytes) continue;
                await _client.SendAudioAsync(buffer.ToArray(), cancellationToken).ConfigureAwait(false);
                buffer.Clear();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
    }

    private void OnPcm16Available(object? sender, ReadOnlyMemory<byte> data) => _audioQueue.Writer.TryWrite(data.ToArray());
    private void OnCaptureFailed(object? sender, Exception exception) => Failed?.Invoke(this, exception);
    private void OnClientInput(object? sender, GeminiLiveTranscription transcription) => InputTranscriptionReceived?.Invoke(this, transcription);
    private void OnClientOutput(object? sender, GeminiLiveTranscription transcription) => OutputTranscriptionReceived?.Invoke(this, transcription);
    private void OnClientTurnCompleted(object? sender, EventArgs e) => TurnCompleted?.Invoke(this, EventArgs.Empty);
    private void OnClientFailed(object? sender, Exception exception) => Failed?.Invoke(this, exception);
    private void OnClientDisconnected(object? sender, string? reason) => Disconnected?.Invoke(this, reason);
}
