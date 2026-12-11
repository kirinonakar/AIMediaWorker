using System.Threading.Channels;
using AIMediaWorker.Asr;
using AIMediaWorker.Llm;

namespace AIMediaWorker.Capture;

/// <summary>
/// Feeds microphone or loopback audio to the CrispASR streaming recogniser with
/// Hy-MT3 behind it. Each committed sentence arrives together with its
/// translation, so the windows can display both without a separate text LLM
/// request.
/// </summary>
internal sealed class CrispAsrLiveCaptionController : IAsyncDisposable
{
    // 100 ms of 16 kHz mono PCM16, matching the capture pipeline's format.
    private const int ChunkBytes = 3200;
    private readonly AudioCaptureService _audio = new();
    private readonly Channel<byte[]> _audioQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false
    });
    private CrispAsrLiveTranslateSession? _session;
    private CancellationTokenSource? _cancellation;
    private Task? _pump;

    public bool IsRunning { get; private set; }
    public event EventHandler<GeminiLiveTranscription>? InputTranscriptionReceived;
    public event EventHandler<GeminiLiveTranscription>? OutputTranscriptionReceived;
    /// <summary>Translation of a sentence that is still being recognized.</summary>
    public event EventHandler<CrispAsrLiveCaption>? DraftTranslationReceived;
    public event EventHandler? TurnCompleted;
    public event EventHandler<Exception>? Failed;

    public CrispAsrLiveCaptionController()
    {
        _audio.Pcm16Available += OnPcm16Available;
        _audio.CaptureFailed += OnCaptureFailed;
    }

    public Task StartAsync(string? microphoneDeviceId, CrispAsrLiveTranslateOptions options,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(microphoneDeviceId, loopback: false, options, cancellationToken);

    /// <summary>Starts live translation fed by the system's output audio.</summary>
    public Task StartLoopbackAsync(string? renderDeviceId, CrispAsrLiveTranslateOptions options,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(renderDeviceId, loopback: true, options, cancellationToken);

    private async Task StartCoreAsync(string? deviceId, bool loopback, CrispAsrLiveTranslateOptions options,
        CancellationToken cancellationToken)
    {
        if (IsRunning) return;
        while (_audioQueue.Reader.TryRead(out _)) { }
        var session = new CrispAsrLiveTranslateSession(options, displayOnly: true);
        session.CaptionReceived += OnCaption;
        session.Failed += OnSessionFailed;
        _session = session;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellation.Token;
        _pump = Task.Run(() => PumpAsync(session, token), CancellationToken.None);
        IsRunning = true;
        try
        {
            // Load the in-process ASR and Hy-MT3 chat models before capturing
            // audio so the first sentence is not lost while models load.
            await session.StartAsync(token).ConfigureAwait(false);
            if (loopback) await _audio.StartLoopbackAsync(deviceId, token).ConfigureAwait(false);
            else await _audio.StartAsync(deviceId, token).ConfigureAwait(false);
        }
        catch
        {
            if (ReferenceEquals(_session, session)) await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        IsRunning = false;
        var session = Interlocked.Exchange(ref _session, null);
        var cancellation = Interlocked.Exchange(ref _cancellation, null);
        var pump = Interlocked.Exchange(ref _pump, null);
        cancellation?.Cancel();
        try
        {
            await _audio.StopAsync().ConfigureAwait(false);
            if (pump is not null) await pump.ConfigureAwait(false);
        }
        finally
        {
            cancellation?.Dispose();
            if (session is not null)
            {
                session.CaptionReceived -= OnCaption;
                session.Failed -= OnSessionFailed;
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); } catch { }
        _audio.Pcm16Available -= OnPcm16Available;
        _audio.CaptureFailed -= OnCaptureFailed;
        await _audio.DisposeAsync().ConfigureAwait(false);
    }

    private void OnPcm16Available(object? sender, ReadOnlyMemory<byte> data) => _audioQueue.Writer.TryWrite(data.ToArray());
    private void OnCaptureFailed(object? sender, Exception exception) => Failed?.Invoke(this, exception);

    private async Task PumpAsync(CrispAsrLiveTranslateSession session, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(ChunkBytes * 2);
        try
        {
            await foreach (var chunk in _audioQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                buffer.AddRange(chunk);
                if (buffer.Count < ChunkBytes) continue;
                await session.WriteAudioAsync(buffer.ToArray(), cancellationToken).ConfigureAwait(false);
                buffer.Clear();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { Failed?.Invoke(this, exception); }
    }

    private void OnCaption(object? sender, CrispAsrLiveCaption caption)
    {
        if (!ReferenceEquals(sender, _session)) return;
        if (!string.IsNullOrWhiteSpace(caption.Text))
            InputTranscriptionReceived?.Invoke(this,
                new GeminiLiveTranscription(caption.Text, !caption.IsFinal, Finished: caption.IsFinal));
        if (!string.IsNullOrWhiteSpace(caption.Translation))
        {
            if (caption.IsFinal)
                OutputTranscriptionReceived?.Invoke(this,
                    new GeminiLiveTranscription(caption.Translation, IsInterim: false, Finished: true));
            // A provisional translation is replaced by the next one and must
            // not be appended to the caption history.
            else DraftTranslationReceived?.Invoke(this, caption);
        }
        if (caption.IsFinal) TurnCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void OnSessionFailed(object? sender, Exception exception)
    {
        if (ReferenceEquals(sender, _session)) Failed?.Invoke(this, exception);
    }
}
