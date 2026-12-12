using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AIMediaWorker.Llm;
using AIMediaWorker.Playback;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Configuration for streaming a media file's audio through Gemini Live Translate.</summary>
internal sealed record GeminiLivePlaybackOptions(
    string FfmpegPath,
    string Input,
    int? AudioStreamIndex,
    long StartMicroseconds,
    string ApiKey,
    string Model,
    string TargetLanguageCode,
    string? SourceLanguageCode,
    Func<long> PlaybackPositionMicroseconds,
    Func<PlaybackState> PlaybackState,
    Action<string>? Diagnostic = null,
    long LeadMicroseconds = GeminiLivePlaybackCaptionController.DefaultLeadMicroseconds);

/// <summary>
/// One caption update from the live stream. Interim updates replace each other on
/// screen as the Live API revises its hypothesis; only the final update records a
/// subtitle cue.
/// </summary>
/// <param name="Cue">Interim hypothesis or finalized cue.</param>
/// <param name="IsFinal">True when the segment is complete and should be recorded.</param>
internal sealed record GeminiLiveCaptionUpdate(SubtitleCue Cue, bool IsFinal);

/// <summary>
/// Streams the selected audio track of a playing media file to Gemini 4 Live
/// Translate. Send audio slightly ahead and hold early updates for the playback clock.
/// </summary>
internal sealed class GeminiLivePlaybackCaptionController
{
    private readonly Func<IGeminiPlaybackSession> _create;
    private readonly Func<long, CancellationToken, IAsyncEnumerable<float[]>>? _decode;
    private readonly Func<TimeSpan, CancellationToken, Task> _backoff;

    internal GeminiLivePlaybackCaptionController(Func<IGeminiPlaybackSession>? create = null,
        Func<long, CancellationToken, IAsyncEnumerable<float[]>>? decode = null,
        Func<TimeSpan, CancellationToken, Task>? backoff = null)
    {
        _create = create ?? (() => new GeminiLiveTranslateClient());
        _decode = decode;
        _backoff = backoff ?? Task.Delay;
    }

    internal const int SampleRate = 16_000;
    internal const int BytesPerSecond = SampleRate * sizeof(short);
    internal const int MessageBytes = BytesPerSecond / 10;   // 100 ms of audio per message
    internal const int ReadSamples = SampleRate / 5;         // 200 ms per FFmpeg read
    internal const long DefaultLeadMicroseconds = 600_000;
    internal const long BackfillMicroseconds = 3_000_000;
    private const long BackwardDriftMicroseconds = 5_000_000;
    private const long ForwardDriftMicroseconds = 120_000_000;
    private const int MaximumReconnectAttempts = 5;
    private const long PreviewIntervalTicks = 800_000; // 80 ms between interim refreshes

    private readonly object _stateSync = new();
    private readonly SpeechRegionTracker _speech = new();
    private GeminiLiveCueAssembler _assembler = new();
    private GeminiLivePlaybackOptions _options = null!;
    private ChannelWriter<GeminiLiveCaptionUpdate>? _cues;
    private long _sessionOrigin;
    private long _sessionSent;
    private long _lastCueEnd;
    private long _recordingStart;
    private long _lastEventTicks;
    private string? _disconnectReason;
    private readonly GeminiPlaybackTiming _timing = new();
    private SubtitleCue? _preview;
    private long _previewTicks;
    private string _previewText = string.Empty;
    private string _previewTranslation = string.Empty;

    /// <summary>True when the stream reached the end of the decoded audio.</summary>
    public bool ReachedEnd { get; private set; }

    public async IAsyncEnumerable<GeminiLiveCaptionUpdate> RunAsync(
        GeminiLivePlaybackOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<GeminiLiveCaptionUpdate>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        // Cancelling the run also releases the producer when the consumer stops
        // early, for example because the UI dispatch was cancelled.
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = runCancellation.Token;
        var producer = Task.Run(async () =>
        {
            try
            {
                await RunCoreAsync(options, channel.Writer, token).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                channel.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                channel.Writer.TryComplete(exception);
            }
        }, CancellationToken.None);
        try
        {
            await foreach (var update in channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                // Wait on the consumer side so an early cue never stalls audio transmission.
                while (options.PlaybackState() is PlaybackState.Playing or PlaybackState.Paused)
                {
                    var untilStart = update.Cue.StartMicroseconds - options.PlaybackPositionMicroseconds();
                    if (untilStart <= 0 || untilStart > BackwardDriftMicroseconds) break;
                    await Task.Delay(30, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                if (update.Cue.StartMicroseconds - options.PlaybackPositionMicroseconds() <= BackwardDriftMicroseconds)
                    yield return update;
            }
        }
        finally
        {
            runCancellation.Cancel();
            try { await producer.ConfigureAwait(false); } catch { }
        }
    }

    private async Task RunCoreAsync(
        GeminiLivePlaybackOptions options,
        ChannelWriter<GeminiLiveCaptionUpdate> cues,
        CancellationToken cancellationToken)
    {
        ReachedEnd = false;
        _options = options;
        _timing.Reset(options.LeadMicroseconds);
        _cues = cues;
        var start = Math.Max(0, options.StartMicroseconds);
        var streamPosition = Math.Max(0, start - BackfillMicroseconds);
        lock (_stateSync)
        {
            _recordingStart = start;
            _lastCueEnd = start;
            ResetPreviewLocked();
        }
        var buffer = new List<byte>(BytesPerSecond);
        var eof = false;
        var failures = 0;
        var history = new List<byte>(BytesPerSecond * 3);
        var connected = Stopwatch.StartNew();
        var lastSend = Stopwatch.StartNew();
        var retry = false;
        IGeminiPlaybackSession? client = null;
        var audio = DecodeFrom(streamPosition, cancellationToken);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (retry || client is not { IsOpen: true })
                {
                    retry = false;
                    if (client is not null)
                    {
                        await CloseSessionAsync(client).ConfigureAwait(false);
                        lock (_stateSync) TryFlushLocked(force: false);
                        client = null;
                        failures++;
                        streamPosition = RestoreUnfinalizedAudio(history, buffer, streamPosition, _lastCueEnd);
                    }
                    if (failures > MaximumReconnectAttempts)
                    {
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(_disconnectReason)
                            ? "The Gemini Live session could not be reopened."
                            : _disconnectReason);
                    }
                    if (failures > 0)
                    {
                        var delay = TimeSpan.FromMilliseconds(Math.Min(8000, 500 * (1 << Math.Min(failures, 4))));
                        Log($"retrying the Gemini Live session in {delay.TotalMilliseconds:0} ms: {_disconnectReason}");
                        await _backoff(delay, cancellationToken).ConfigureAwait(false);
                    }
                    try
                    {
                        client = await OpenSessionAsync(streamPosition, cancellationToken).ConfigureAwait(false);
                        connected.Restart();
                        Log($"session ready at {streamPosition / 1_000_000d:0.###}s");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception) when (IsConnectionError(exception))
                    {
                        failures++;
                        _disconnectReason = exception.Message;
                        Log($"session open failed: {exception.Message}");
                    }
                    continue;
                }

                var state = options.PlaybackState();
                if (state is PlaybackState.Failed or PlaybackState.Disposed or PlaybackState.Uninitialized)
                {
                    Log("playback is no longer available");
                    break;
                }
                var position = Math.Max(0, options.PlaybackPositionMicroseconds());
                var buffered = BytesToMicroseconds(buffer.Count);
                if (position < streamPosition - buffered - BackwardDriftMicroseconds ||
                    position > streamPosition + ForwardDriftMicroseconds)
                {
                    // The viewer jumped, so continue the recording from the new
                    // position instead of streaming audio that was skipped.
                    Log($"playback moved to {position / 1_000_000d:0.###}s; restarting the live stream");
                    await CloseSessionAsync(client).ConfigureAwait(false);
                    client = null;
                    lock (_stateSync)
                    {
                        TryFlushLocked(force: false);
                        _timing.Reset(options.LeadMicroseconds);
                        _recordingStart = position;
                        _lastCueEnd = position;
                    }
                    streamPosition = Math.Max(0, position - BackfillMicroseconds);
                    buffer.Clear();
                    history.Clear();
                    eof = false;
                    await audio.DisposeAsync().ConfigureAwait(false);
                    audio = DecodeFrom(streamPosition, cancellationToken);
                    continue;
                }
                if (state is PlaybackState.Idle)
                {
                    // Keep the session while playback is stopped so pressing Play
                    // resumes live captions at the new position.
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (buffer.Count < MessageBytes && !eof)
                {
                    if (await audio.MoveNextAsync().ConfigureAwait(false))
                    {
                        AppendPcm16(buffer, audio.Current);
                        continue;
                    }
                    eof = true;
                }

                if (buffer.Count > 0)
                {
                    var count = Math.Min(buffer.Count, MessageBytes);
                    var audioEnd = streamPosition + BytesToMicroseconds(count);
                    if (audioEnd <= position + _timing.Lead)
                    {
                        var chunk = buffer.GetRange(0, count).ToArray();
                        // Limit bursts after a stall or a change in lead to twice real time.
                        var wait = TimeSpan.FromMicroseconds(BytesToMicroseconds(count) / 2) - lastSend.Elapsed;
                        if (wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            await client.SendAudioAsync(chunk, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception exception) when (IsConnectionError(exception))
                        {
                            Log($"audio send failed: {exception.Message}");
                            _disconnectReason = exception.Message;
                            retry = true;
                            continue;
                        }
                        lastSend.Restart();
                        buffer.RemoveRange(0, count);
                        history.AddRange(chunk);
                        if (history.Count > 3 * BytesPerSecond)
                            history.RemoveRange(0, history.Count - 3 * BytesPerSecond);
                        var offset = streamPosition;
                        streamPosition = audioEnd;
                        lock (_stateSync)
                        {
                            _speech.Add(chunk, offset - _sessionOrigin);
                            _sessionSent = streamPosition - _sessionOrigin;
                            _timing.Sent(_sessionSent, Stopwatch.GetTimestamp());
                            if (connected.Elapsed >= TimeSpan.FromSeconds(30) && _sessionSent >= 30_000_000)
                                failures = 0;
                            TryFlushLocked(force: false);
                        }
                        continue;
                    }
                }
                else if (eof)
                {
                    try
                    {
                        await client.SendAudioStreamEndAsync(cancellationToken).ConfigureAwait(false);
                        Touch();
                        await WaitForQuietAsync(client, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsConnectionError(exception))
                    {
                        _disconnectReason = exception.Message;
                        Log($"final audio flush failed: {exception.Message}");
                        retry = true;
                        continue;
                    }
                    lock (_stateSync) TryFlushLocked(force: true);
                    ReachedEnd = true;
                    break;
                }
                await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await audio.DisposeAsync().ConfigureAwait(false);
            if (client is not null) await CloseSessionAsync(client).ConfigureAwait(false);
        }
    }

    private IAsyncEnumerator<float[]> DecodeFrom(long startMicroseconds, CancellationToken cancellationToken) =>
        (_decode?.Invoke(startMicroseconds, cancellationToken) ??
            AsrAudioDecoder.DecodeAsync(_options.FfmpegPath, _options.Input, startMicroseconds,
                ReadSamples, _options.AudioStreamIndex, cancellationToken)).GetAsyncEnumerator(cancellationToken);

    private async Task<IGeminiPlaybackSession> OpenSessionAsync(long originMicroseconds, CancellationToken cancellationToken)
    {
        lock (_stateSync)
        {
            _sessionOrigin = originMicroseconds;
            _sessionSent = 0;
            _timing.NewSession();
            _assembler = new GeminiLiveCueAssembler(_options.SourceLanguageCode, _options.TargetLanguageCode);
            _speech.Reset();
            ResetPreviewLocked();
        }
        _disconnectReason = null;
        var client = _create();
        client.InputTranscriptionReceived += OnInputTranscription;
        client.OutputTranscriptionReceived += OnOutputTranscription;
        client.VoiceActivityReceived += OnVoiceActivity;
        client.TurnCompleted += OnTurnCompleted;
        client.Failed += OnFailed;
        client.Disconnected += OnDisconnected;
        try
        {
            await client.ConnectAsync(_options.ApiKey, _options.Model, _options.TargetLanguageCode,
                _options.SourceLanguageCode, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            Unsubscribe(client);
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private async Task CloseSessionAsync(IGeminiPlaybackSession client)
    {
        Unsubscribe(client);
        try { await client.DisconnectAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private void Unsubscribe(IGeminiPlaybackSession client)
    {
        client.InputTranscriptionReceived -= OnInputTranscription;
        client.OutputTranscriptionReceived -= OnOutputTranscription;
        client.VoiceActivityReceived -= OnVoiceActivity;
        client.TurnCompleted -= OnTurnCompleted;
        client.Failed -= OnFailed;
        client.Disconnected -= OnDisconnected;
    }

    private void OnInputTranscription(object? sender, GeminiLiveTranscription transcription)
    {
        Touch();
        lock (_stateSync)
        {
            _assembler.AddInput(transcription);
            TryFlushLocked(force: false);
            PublishPreviewLocked();
        }
    }

    private void OnOutputTranscription(object? sender, GeminiLiveTranscription transcription)
    {
        Touch();
        lock (_stateSync)
        {
            if (!string.IsNullOrWhiteSpace(transcription.Text))
            {
                var end = _assembler.LatestSourceEnd;
                if (end is null)
                {
                    var region = _speech.GetRegions(Math.Max(0, _lastCueEnd - _sessionOrigin), _sessionSent).LastOrDefault();
                    if (region.End > 0 && region.End < _sessionSent) end = region.End;
                }
                _timing.Output(end, Stopwatch.GetTimestamp());
            }
            _assembler.AddOutput(transcription);
            TryFlushLocked(force: false);
            PublishPreviewLocked();
        }
    }

    private void OnVoiceActivity(object? sender, GeminiLiveVoiceActivity activity)
    {
        Touch();
        lock (_stateSync) _assembler.SetVoiceActivity(activity.IsStart, activity.AudioOffsetMicroseconds);
    }

    private void OnTurnCompleted(object? sender, EventArgs e)
    {
        Touch();
        lock (_stateSync)
        {
            TryFlushLocked(force: true);
            PublishPreviewLocked();
        }
    }

    private void OnFailed(object? sender, Exception exception)
    {
        _disconnectReason = exception.Message;
        Touch();
    }

    private void OnDisconnected(object? sender, string? reason)
    {
        if (!string.IsNullOrWhiteSpace(reason)) _disconnectReason = reason;
        Touch();
    }

    private void TryFlushLocked(bool force)
    {
        if (!force && !_assembler.ShouldPublishLiveTurn()) return;
        // Keep cues inside the audio that was actually sent in this session and
        // after the previous cue so the recorded timeline stays ordered.
        var windowStart = Math.Max(0, Math.Max(_lastCueEnd, _recordingStart) - _sessionOrigin);
        var windowEnd = _sessionSent;
        if (windowEnd <= windowStart + 1) return;
        var cue = _assembler.CompleteLiveTurn(windowStart, windowEnd, _speech.GetRegions(windowStart, windowEnd));
        // The finalized segment replaces whatever interim caption is on screen.
        ResetPreviewLocked();
        if (cue is null) return;
        cue.StartMicroseconds += _sessionOrigin;
        cue.EndMicroseconds += _sessionOrigin;
        _lastCueEnd = Math.Max(_lastCueEnd, cue.EndMicroseconds);
        _speech.Trim(_lastCueEnd - _sessionOrigin - 60_000_000);
        if (cue.EndMicroseconds <= _recordingStart) return;
        if (cue.StartMicroseconds < _recordingStart) cue.StartMicroseconds = _recordingStart;
        _cues?.TryWrite(new GeminiLiveCaptionUpdate(cue, IsFinal: true));
    }

    /// <summary>
    /// Publishes the buffered hypothesis so new words appear immediately, like
    /// Windows captions. Later updates replace the same on-screen text as the Live
    /// API revises it, and the finalized cue replaces it when the segment ends.
    /// </summary>
    private void PublishPreviewLocked()
    {
        var (source, translation) = _assembler.PeekLiveText();
        if (source.Length == 0 && translation.Length == 0) return;
        if (string.Equals(source, _previewText, StringComparison.Ordinal) &&
            string.Equals(translation, _previewTranslation, StringComparison.Ordinal)) return;
        // Interim hypotheses arrive word by word; cap the refresh rate but always
        // let the first hypothesis of a new segment through immediately.
        var now = DateTime.UtcNow.Ticks;
        if (_preview is not null && now - _previewTicks < PreviewIntervalTicks) return;
        _previewTicks = now;
        _previewText = source;
        _previewTranslation = translation;
        var start = _assembler.CurrentSourceStart ??
            _speech.GetRegions(Math.Max(0, _lastCueEnd - _sessionOrigin), _sessionSent).FirstOrDefault().Start;
        // A queued preview must not change while waiting for the playback clock.
        _preview = new SubtitleCue
        {
            Source = SubtitleCueSource.Live, Text = source,
            StartMicroseconds = Math.Max(_lastCueEnd, _sessionOrigin + Math.Clamp(start, 0, _sessionSent)),
            TranslatedText = translation.Length > 0 ? translation : null
        };
        _cues?.TryWrite(new GeminiLiveCaptionUpdate(_preview, IsFinal: false));
    }

    private void ResetPreviewLocked()
    {
        _preview = null;
        _previewTicks = 0;
        _previewText = string.Empty;
        _previewTranslation = string.Empty;
    }

    private async Task WaitForQuietAsync(IGeminiPlaybackSession client, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!client.IsOpen) throw new WebSocketException("Gemini Live closed during the final flush.");
            if (DateTime.UtcNow.Ticks - Volatile.Read(ref _lastEventTicks) >= TimeSpan.FromSeconds(2).Ticks) return;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);

    private void Log(string message)
    {
        try { _options?.Diagnostic?.Invoke(message); } catch { }
    }

    private static bool IsConnectionError(Exception exception) =>
        exception is WebSocketException or TimeoutException or InvalidOperationException or IOException or System.Net.Http.HttpRequestException;

    internal static long RestoreUnfinalizedAudio(List<byte> history, List<byte> pending, long position, long finalized)
    {
        // Keep the failed message in pending. Rewind only whole PCM samples after the
        // last committed cue, including on repeated failures during the replay itself.
        var duration = Math.Clamp(position - finalized, 0, BackfillMicroseconds);
        var bytes = Math.Min(history.Count, (int)(duration * SampleRate / 1_000_000) * sizeof(short));
        pending.InsertRange(0, history.GetRange(history.Count - bytes, bytes));
        history.Clear();
        return position - BytesToMicroseconds(bytes);
    }

    private static void AppendPcm16(List<byte> buffer, float[] samples)
    {
        foreach (var sample in samples)
        {
            var value = (short)Math.Clamp((int)Math.Round(sample * 32767f), short.MinValue, short.MaxValue);
            buffer.Add((byte)value);
            buffer.Add((byte)(value >> 8));
        }
    }

    private static long BytesToMicroseconds(int bytes) => bytes * 1_000_000L / BytesPerSecond;
}
