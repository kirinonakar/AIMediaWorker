using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AIMediaWorker.Playback;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Configuration for streaming a media file's audio through CrispASR live translation.</summary>
internal sealed record CrispAsrLivePlaybackOptions(
    string FfmpegPath,
    string Input,
    int? AudioStreamIndex,
    long StartMicroseconds,
    CrispAsrLiveTranslateOptions Session,
    Func<long> PlaybackPositionMicroseconds,
    Func<PlaybackState> PlaybackState,
    Action<string>? Diagnostic = null,
    long LeadMicroseconds = CrispAsrLivePlaybackCaptionController.DefaultLeadMicroseconds);

/// <summary>
/// One caption from the CrispASR pipeline. Interim updates replace each other on
/// screen; only the final update records a subtitle cue.
/// </summary>
internal sealed record CrispAsrLiveCaptionUpdate(SubtitleCue Cue, bool IsFinal);

/// <summary>
/// Feeds the selected audio track to the in-process CrispASR streaming ASR at
/// the playback pace so Hy-MT3 translates each committed sentence while the
/// viewer hears it. Committed sentences become subtitle cues and the draft
/// remainder is pinned on screen as a live caption.
/// </summary>
internal sealed class CrispAsrLivePlaybackCaptionController
{
    internal const int SampleRate = 16_000;
    internal const int BytesPerSecond = SampleRate * sizeof(short);
    internal const int ReadSamples = SampleRate / 5;         // 200 ms per FFmpeg read
    internal const long DefaultLeadMicroseconds = 600_000;
    internal const long BackfillMicroseconds = 3_000_000;
    private const long BackwardDriftMicroseconds = 5_000_000;
    private const long ForwardDriftMicroseconds = 120_000_000;

    private readonly object _stateSync = new();
    private CrispAsrLivePlaybackOptions _options = null!;
    private ChannelWriter<CrispAsrLiveCaptionUpdate>? _updates;
    private CrispAsrLiveTranslateSession? _session;
    private Exception? _failure;
    private long _origin;
    private long _lastEnd;

    /// <summary>True when the stream reached the end of the decoded audio.</summary>
    public bool ReachedEnd { get; private set; }

    public async IAsyncEnumerable<CrispAsrLiveCaptionUpdate> RunAsync(
        CrispAsrLivePlaybackOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<CrispAsrLiveCaptionUpdate>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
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
                yield return update;
        }
        finally
        {
            runCancellation.Cancel();
            try { await producer.ConfigureAwait(false); } catch { }
        }
    }

    private async Task RunCoreAsync(
        CrispAsrLivePlaybackOptions options,
        ChannelWriter<CrispAsrLiveCaptionUpdate> updates,
        CancellationToken cancellationToken)
    {
        _options = options;
        _updates = updates;
        ReachedEnd = false;
        _failure = null;
        var start = Math.Max(0, options.StartMicroseconds);
        var streamPosition = Math.Max(0, start - BackfillMicroseconds);
        lock (_stateSync)
        {
            _origin = streamPosition;
            _lastEnd = start;
        }

        var buffer = new List<byte>(BytesPerSecond);
        var eof = false;
        await using var models = new CrispAsrModels();
        var audio = DecodeFrom(streamPosition, cancellationToken);
        var session = OpenSession(streamPosition, models);
        try
        {
            // A seek replaces the stream and its pending text but keeps both models.
            await session.StartAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref _failure, null) is { } failure)
                    throw new AsrWorkerException("CRISPASR_LIVE_ERROR", failure.Message);

                var state = options.PlaybackState();
                if (state is PlaybackState.Failed or PlaybackState.Disposed or PlaybackState.Uninitialized or PlaybackState.Ended)
                    break;

                var position = Math.Max(0, options.PlaybackPositionMicroseconds());
                var buffered = buffer.Count * 1_000_000L / BytesPerSecond;
                if (position < streamPosition - buffered - BackwardDriftMicroseconds ||
                    position > streamPosition + ForwardDriftMicroseconds)
                {
                    // The viewer jumped, so restart the pipeline at the new
                    // position instead of translating audio that was skipped.
                    Log($"playback moved to {position / 1_000_000d:0.###}s; restarting CrispASR live translation");
                    buffer.Clear();
                    eof = false;
                    await audio.DisposeAsync().ConfigureAwait(false);
                    await CloseSessionAsync(session).ConfigureAwait(false);
                    streamPosition = Math.Max(0, position - BackfillMicroseconds);
                    lock (_stateSync)
                    {
                        _origin = streamPosition;
                        _lastEnd = position;
                    }
                    audio = DecodeFrom(streamPosition, cancellationToken);
                    session = OpenSession(streamPosition, models);
                    await session.StartAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (state is PlaybackState.Idle)
                {
                    // Keep the process and its loaded models while playback is
                    // stopped so pressing Play resumes captions quickly.
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (buffer.Count < BytesPerSecond / 5 && !eof)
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
                    var audioEnd = streamPosition + buffer.Count * 1_000_000L / BytesPerSecond;
                    if (eof || audioEnd <= position + options.LeadMicroseconds)
                    {
                        var chunk = buffer.ToArray();
                        buffer.Clear();
                        await session.WriteAudioAsync(chunk, cancellationToken).ConfigureAwait(false);
                        streamPosition = audioEnd;
                        continue;
                    }
                }
                else if (eof) break;

                await Task.Delay(40, cancellationToken).ConfigureAwait(false);
            }

            await session.CompleteAsync(cancellationToken).ConfigureAwait(false);
            if (Interlocked.Exchange(ref _failure, null) is { } finalFailure)
                throw new AsrWorkerException("CRISPASR_LIVE_ERROR", finalFailure.Message);
            ReachedEnd = eof;
        }
        finally
        {
            try { await audio.DisposeAsync().ConfigureAwait(false); }
            finally { await CloseSessionAsync(session).ConfigureAwait(false); }
        }
    }

    private IAsyncEnumerator<float[]> DecodeFrom(long startMicroseconds, CancellationToken cancellationToken) =>
        AsrAudioDecoder.DecodeAsync(_options.FfmpegPath, _options.Input, startMicroseconds, ReadSamples,
            _options.AudioStreamIndex, cancellationToken).GetAsyncEnumerator(cancellationToken);

    private CrispAsrLiveTranslateSession OpenSession(long originMicroseconds, CrispAsrModels models)
    {
        var session = new CrispAsrLiveTranslateSession(_options.Session, displayOnly: false, models);
        lock (_stateSync)
        {
            _origin = originMicroseconds;
            _session = session;
        }
        session.CaptionReceived += OnCaption;
        session.Failed += OnFailed;
        return session;
    }

    private async Task CloseSessionAsync(CrispAsrLiveTranslateSession session)
    {
        lock (_stateSync)
        {
            if (ReferenceEquals(_session, session)) _session = null;
        }
        session.CaptionReceived -= OnCaption;
        session.Failed -= OnFailed;
        await session.DisposeAsync().ConfigureAwait(false);
    }

    private void OnCaption(object? sender, CrispAsrLiveCaption caption)
    {
        lock (_stateSync)
        {
            if (!ReferenceEquals(sender, _session)) return;
            var cue = CreateCue(caption, _origin, _lastEnd);
            if (cue is null) return;
            if (caption.IsFinal) _lastEnd = cue.EndMicroseconds;
            _updates?.TryWrite(new CrispAsrLiveCaptionUpdate(cue, caption.IsFinal));
        }
    }

    internal static SubtitleCue? CreateCue(CrispAsrLiveCaption caption, long origin, long lastEnd)
    {
        // Backfill is recognition context. Never move it past the seek point.
        var end = origin + caption.EndMicroseconds;
        if (end <= lastEnd) return null;
        var start = caption.StartMicroseconds is { } timestamp ? Math.Max(lastEnd, origin + timestamp) : lastEnd;
        return new SubtitleCue
        {
            StartMicroseconds = Math.Min(start, end - 1),
            EndMicroseconds = end,
            Text = caption.Text,
            TranslatedText = caption.Translation,
            Source = SubtitleCueSource.Live
        };
    }

    private void OnFailed(object? sender, Exception exception)
    {
        if (ReferenceEquals(sender, _session)) _failure = exception;
    }

    private void Log(string message) => _options.Diagnostic?.Invoke(message);

    private static void AppendPcm16(List<byte> buffer, float[] samples)
    {
        foreach (var sample in samples)
        {
            var value = (short)Math.Clamp(Math.Round(sample * 32767f), short.MinValue, short.MaxValue);
            buffer.Add((byte)value);
            buffer.Add((byte)(value >> 8));
        }
    }
}
