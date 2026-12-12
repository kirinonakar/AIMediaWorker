using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// In-process WinUI3 C# client for the prebuilt CrispASR native runtime.
/// CrispASR owns ASR and forced alignment; this class only adapts its C ABI to
/// the application's asynchronous subtitle and live-caption interfaces.
/// </summary>
public sealed class AsrWorkerClient : IAsrEngine
{
    private const int SampleRate = 16_000;
    private const int LiveDecodeIntervalSamples = SampleRate;
    private const int LiveSilenceSamples = SampleRate * 8 / 10;
    private const long LivePacketIdleMicroseconds = 800_000;
    private const long LiveWordGapMicroseconds = 1_000_000;
    private const long LiveWordIdleMicroseconds = 1_500_000;
    private static readonly TimeSpan LiveFlushPollInterval = TimeSpan.FromMilliseconds(200);
    private readonly object _lifecycleLock = new();
    private readonly NativeSessionGate _inferenceLock = new();
    private readonly CancellationTokenSource _liveMonitorCancellation = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveStream> _streams = new(StringComparer.Ordinal);
    private NativeModelLease? _session;
    private string? _runtimeDirectory;
    private string? _modelPath;
    private string? _alignerPath;
    private string _device = "auto";
    private Task? _liveMonitorTask;
    private volatile bool _disposed;
    private Task? _disposeTask;

    public AsrWorkerState State { get; private set; } = AsrWorkerState.NotStarted;
    public event EventHandler<AsrWorkerState>? StateChanged;
    public event EventHandler<string>? WorkerLog;
    public event EventHandler<AsrEvent>? LiveResultReceived;

    public Task StartAsync(string crispAsrRuntimeDirectory, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var runtimeDirectory = Path.GetFullPath(crispAsrRuntimeDirectory);
        if (State is AsrWorkerState.Ready or AsrWorkerState.Busy &&
            string.Equals(_runtimeDirectory, runtimeDirectory, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        return StartCoreAsync(runtimeDirectory, cancellationToken);
    }

    private async Task StartCoreAsync(string runtimeDirectory, CancellationToken cancellationToken)
    {
        if (State is not AsrWorkerState.NotStarted)
        {
            await ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }

        SetState(AsrWorkerState.Starting);
        try
        {
            await Task.Run(() => CrispAsrNative.EnsureLoaded(runtimeDirectory), cancellationToken).ConfigureAwait(false);
            lock (_lifecycleLock) _runtimeDirectory = runtimeDirectory;
            SetState(AsrWorkerState.Ready);
        }
        catch
        {
            SetState(AsrWorkerState.Failed);
            throw;
        }
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        var runtimeDirectory = _runtimeDirectory ?? throw new InvalidOperationException("The CrispASR runtime has not been configured.");
        var modelPath = _modelPath;
        var alignerPath = _alignerPath;
        var device = _device;

        await ShutdownAsync(cancellationToken).ConfigureAwait(false);
        await StartAsync(runtimeDirectory, cancellationToken).ConfigureAwait(false);
        if (modelPath is not null)
            await LoadModelAsync(modelPath, alignerPath, device, "auto", cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task LoadModelAsync(string modelPath, string? alignerPath, string device, string precision,
                                     IProgress<AsrEvent>? progress = null,
                                     CancellationToken cancellationToken = default)
    {
        var useGpu = CrispAsrNative.ResolveUseGpu(device, precision);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var runtimeDirectory = _runtimeDirectory ?? throw new InvalidOperationException("StartAsync must be called before loading an ASR model.");
        var resolvedModelPath = ResolveModelPath(modelPath, runtimeDirectory);
        var resolvedAlignerPath = ResolveModelPath(alignerPath ?? AsrRuntimePaths.AlignerModelFileName, runtimeDirectory);
        var model = AsrModelCatalog.Resolve(Path.GetFileName(resolvedModelPath));

        if (!File.Exists(resolvedModelPath))
        {
            progress?.Report(new AsrEvent
            {
                Event = "progress",
                Stage = "loading",
                Progress = 0,
                Message = $"Model not found: {resolvedModelPath}"
            });
            SetState(AsrWorkerState.Ready);
            throw new AsrWorkerException("MODEL_NOT_FOUND", $"The ASR model was not found: {resolvedModelPath}");
        }

        try
        {
            CrispAsrModelFormat.ValidateSupportedAsrModel(resolvedModelPath);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            SetState(AsrWorkerState.Ready);
            throw new AsrWorkerException("MODEL_FORMAT_ERROR", exception.Message);
        }

        // Cohere Transcribe 2 returns native word timestamps, so the Qwen3
        // forced aligner is optional for those models.
        if (model.UsesQwen3Aligner && !File.Exists(resolvedAlignerPath))
        {
            progress?.Report(new AsrEvent
            {
                Event = "progress",
                Stage = "loading",
                Progress = 0,
                Message = $"Aligner model not found: {resolvedAlignerPath}"
            });
            SetState(AsrWorkerState.Ready);
            throw new AsrWorkerException("MODEL_NOT_FOUND", $"The CrispASR forced aligner model was not found: {resolvedAlignerPath}");
        }

        SetState(AsrWorkerState.Busy);
        var stopwatch = Stopwatch.StartNew();
        progress?.Report(new AsrEvent
        {
            Event = "progress",
            Stage = "loading",
            Progress = 0.05,
            ElapsedSeconds = 0,
            Message = $"Loading {Path.GetFileName(resolvedModelPath)} with CrispASR"
        });

        NativeModelLease? newSession = null;
        try
        {
            var threadCount = NativeThreadCount;
            await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                newSession = await Task.Run(() => NativeModelLease.Acquire(useGpu ? "asr-gpu" : "asr-cpu",
                    resolvedModelPath, () => CrispAsrNative.OpenSession(resolvedModelPath, threadCount, useGpu),
                    CrispAsrNative.CloseSession), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                NativeModelLease? previousSession;
                lock (_lifecycleLock)
                {
                    previousSession = _session;
                    _session = newSession;
                    _modelPath = resolvedModelPath;
                    _alignerPath = model.UsesQwen3Aligner ? resolvedAlignerPath : null;
                    _device = device;
                    newSession = null;
                }
                previousSession?.Dispose();
            }
            finally
            {
                _inferenceLock.Release();
            }

            stopwatch.Stop();
            progress?.Report(new AsrEvent
            {
                Event = "progress",
                Stage = "loading",
                Progress = 1,
                ElapsedSeconds = (int)Math.Round(stopwatch.Elapsed.TotalSeconds),
                Message = "CrispASR ASR model is ready."
            });
        }
        catch (OperationCanceledException)
        {
            newSession?.Dispose();
            throw;
        }
        catch (AsrWorkerException)
        {
            newSession?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            newSession?.Dispose();
            throw new AsrWorkerException("MODEL_LOAD_ERROR", exception.Message);
        }
        finally
        {
            if (State != AsrWorkerState.Failed) SetState(AsrWorkerState.Ready);
        }
    }

    public async IAsyncEnumerable<AsrEvent> TranscribeFileAsync(
        string path,
        string language,
        double chunkDurationSeconds = 30,
        bool useVad = true,
        AsrSegmentationOptions? segmentation = null,
        long startMicroseconds = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        int? audioStreamIndex = null,
        long? durationMicroseconds = null)
    {
        if (!double.IsFinite(chunkDurationSeconds)) throw new ArgumentOutOfRangeException(nameof(chunkDurationSeconds));
        if (audioStreamIndex < 0) throw new ArgumentOutOfRangeException(nameof(audioStreamIndex));
        if (startMicroseconds < 0) throw new ArgumentOutOfRangeException(nameof(startMicroseconds));
        var input = ResolveInput(path);
        var requestId = $"job-{Guid.NewGuid():N}";
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_requests.TryAdd(requestId, requestCancellation)) throw new InvalidOperationException($"Duplicate ASR request id: {requestId}");
        }

        var token = requestCancellation.Token;
        SetState(AsrWorkerState.Busy);
        try
        {
            yield return new AsrEvent { Id = requestId, Event = "progress", Stage = "decode", Progress = 0, Message = "Decoding audio to 16 kHz mono PCM." };
            var chunkSamples = (int)Math.Round(Math.Clamp(chunkDurationSeconds, 5, 30) * SampleRate);
            var segmenter = new AsrSubtitleStreamSegmenter(segmentation);
            long processedSamples = 0;
            var ffmpeg = AsrRuntimePaths.TryGetFfmpegPath(_runtimeDirectory) ?? "ffmpeg";
            var decoded = AsrAudioDecoder.DecodeAsync(ffmpeg, input, startMicroseconds,
                chunkSamples, audioStreamIndex, token);
            await foreach (var (chunk, speech) in ReadFileChunksAsync(decoded, chunkSamples, useVad, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var segments = speech
                    ? await TranscribeChunkAsync(chunk, processedSamples, startMicroseconds, language, token).ConfigureAwait(false)
                    : [];
                foreach (var segment in segmenter.Append(segments))
                {
                    token.ThrowIfCancellationRequested();
                    yield return new AsrEvent { Id = requestId, Event = "segment", Segment = segment };
                }

                processedSamples += chunk.Length;
                yield return new AsrEvent
                {
                    Id = requestId,
                    Event = "progress",
                    Stage = "transcribe",
                    Progress = durationMicroseconds is { } duration && duration > startMicroseconds
                        ? Math.Clamp((double)SamplesToMicroseconds(processedSamples) / (duration - startMicroseconds), 0, 0.999)
                        : null,
                    Message = "Transcribing with CrispASR."
                };
            }

            if (processedSamples == 0) throw new AsrWorkerException("AUDIO_EMPTY", "The media file contains no decodable audio samples.");
            foreach (var segment in segmenter.Flush())
            {
                token.ThrowIfCancellationRequested();
                yield return new AsrEvent { Id = requestId, Event = "segment", Segment = segment };
            }
            yield return new AsrEvent { Id = requestId, Event = "completed", Progress = 1 };
        }
        finally
        {
            _requests.TryRemove(requestId, out _);
            if (State != AsrWorkerState.Failed && _streams.IsEmpty) SetState(AsrWorkerState.Ready);
        }
    }

    public Task CancelAsync(string requestId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_requests.TryGetValue(requestId, out var cancellation)) cancellation.Cancel();
        return Task.CompletedTask;
    }

    public Task<string> StartStreamingAsync(string language, CancellationToken cancellationToken = default) =>
        StartStreamingAsync(language, null, cancellationToken);

    internal Task<string> StartStreamingAsync(string language, Func<AsrEvent, CancellationToken, Task>? onResult,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var streamId = $"stream-{Guid.NewGuid():N}";
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RequireSession();
            if (!_streams.TryAdd(streamId, new LiveStream(streamId, language, onResult)))
                throw new InvalidOperationException($"Duplicate ASR stream id: {streamId}");
            _liveMonitorTask ??= Task.Run(() => MonitorLiveStreamsAsync(_liveMonitorCancellation.Token));
        }
        SetState(AsrWorkerState.Busy);
        return Task.FromResult(streamId);
    }

    public async Task PushAudioAsync(string streamId, ReadOnlyMemory<byte> pcm16, CancellationToken cancellationToken = default)
    {
        if (!_streams.TryGetValue(streamId, out var stream)) throw new InvalidOperationException($"Unknown ASR stream: {streamId}");
        if (pcm16.Length == 0) return;
        if ((pcm16.Length & 1) != 0) throw new ArgumentException("PCM16 data must contain complete samples.", nameof(pcm16));

        await stream.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        float[]? snapshot = null;
        long windowStart = 0;
        try
        {
            stream.Append(pcm16.Span);
            stream.LastAudioTimestamp = Stopwatch.GetTimestamp();
            if (AsrSpeechDetector.HasSpeech(pcm16.Span))
            {
                stream.PendingSpeech = true;
                stream.LastSpeechSample = stream.WindowStartSample + stream.SampleCount;
            }
            // Do not advance LastDecodedSampleCount for silent audio. The next
            // speech then decodes immediately instead of waiting for another
            // full interval, while sustained silence stops consuming inference.
            if (stream.PendingSpeech &&
                stream.SampleCount - stream.LastDecodedSampleCount >= LiveDecodeIntervalSamples)
            {
                snapshot = stream.Samples.ToArray();
                windowStart = stream.WindowStartSample;
                stream.LastDecodedSampleCount = stream.SampleCount;
                stream.PendingSpeech = false;
            }
        }
        finally
        {
            stream.Gate.Release();
        }

        if (snapshot is null) return;
        await stream.DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stream.Closed) return;
            await EmitLiveResultAsync(stream, snapshot, windowStart, "partial", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            stream.LastDecodeCompletedTimestamp = Stopwatch.GetTimestamp();
            stream.DecodeGate.Release();
        }
    }

    public Task StopStreamingAsync(string streamId, CancellationToken cancellationToken = default) =>
        EndStreamAsync(streamId, flush: true, cancellationToken);

    internal Task DiscardStreamAsync(string streamId) =>
        EndStreamAsync(streamId, flush: false, CancellationToken.None);

    private async Task EndStreamAsync(string streamId, bool flush, CancellationToken cancellationToken)
    {
        if (!_streams.TryGetValue(streamId, out var stream)) return;
        await stream.DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_streams.TryGetValue(streamId, out var active) || !ReferenceEquals(active, stream)) return;
            stream.Closed = true;
            if (!flush) return;
            await stream.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (stream.SampleCount > 0)
                    await EmitLiveResultAsync(stream, stream.Samples.ToArray(), stream.WindowStartSample,
                        "final", cancellationToken, emitWhenEmpty: true).ConfigureAwait(false);
            }
            finally
            {
                stream.Gate.Release();
            }
        }
        finally
        {
            _streams.TryRemove(streamId, out _);
            stream.DecodeGate.Release();
            if (_streams.IsEmpty && State != AsrWorkerState.Failed) SetState(AsrWorkerState.Ready);
        }
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (State == AsrWorkerState.NotStarted && _session is null) return;
        SetState(AsrWorkerState.Stopping);
        CancelRequests();

        await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(CloseSession).ConfigureAwait(false);
        }
        finally
        {
            _inferenceLock.Release();
        }

        if (!_disposed) SetState(AsrWorkerState.NotStarted);
    }

    private void CancelRequests()
    {
        // The iterator owns its CTS and can finish between the snapshot and Cancel.
        foreach (var request in _requests.Values)
        {
            try { request.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CloseSession()
    {
        NativeModelLease? session;
        lock (_lifecycleLock)
        {
            session = _session;
            _session = null;
            foreach (var stream in _streams.Values) stream.Closed = true;
            _streams.Clear();
        }
        session?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            _disposed = true;
            return new(_disposeTask ??= DisposeCoreAsync(_inferenceLock.CloseAsync(CloseSession)));
        }
    }

    private async Task DisposeCoreAsync(Task close)
    {
        try
        {
            _liveMonitorCancellation.Cancel();
            CancelRequests();
            if (_liveMonitorTask is not null) await _liveMonitorTask.ConfigureAwait(false);
        }
        finally
        {
            _liveMonitorCancellation.Dispose();
            await close.ConfigureAwait(false);
            State = AsrWorkerState.NotStarted;
        }
    }

    private async Task<IReadOnlyList<AsrSegment>> TranscribeChunkAsync(
        float[] samples,
        long absoluteSampleOffset,
        long startMicroseconds,
        string language,
        CancellationToken cancellationToken)
    {
        await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = RequireSession();
            var alignerPath = _alignerPath;
            var normalizedLanguage = NormalizeLanguage(language);
            var threadCount = NativeThreadCount;
            return await session.RunAsync(handle =>
            {
                var nativeSegments = CrispAsrNative.Transcribe(handle, samples, normalizedLanguage);
                cancellationToken.ThrowIfCancellationRequested();
                return MapSegments(nativeSegments, samples, absoluteSampleOffset, startMicroseconds, alignerPath, threadCount,
                    exception => WorkerLog?.Invoke(this, $"CrispASR forced alignment fallback: {exception.Message}"));
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (AsrWorkerException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new AsrWorkerException("TRANSCRIBE_ERROR", exception.Message);
        }
        finally
        {
            _inferenceLock.Release();
        }
    }

    private async Task EmitLiveResultAsync(LiveStream stream, float[] samples, long windowStartSample,
        string eventName, CancellationToken cancellationToken, bool emitWhenEmpty = false)
    {
        IReadOnlyList<AsrSegment> segments = samples.Length == 0
            ? []
            : await TranscribeChunkAsync(samples, 0, SamplesToMicroseconds(windowStartSample),
                stream.Language, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || stream.Closed && eventName != "final") return;
        var text = SubtitleTextFlow.Join(segments.Select(segment => segment.Text));
        if (segments.Count > 0)
        {
            var end = segments.Max(segment => segment.EndMicroseconds);
            if (end > stream.LastResultEndMicroseconds)
            {
                stream.LastResultEndMicroseconds = end;
                stream.LastNewWordTimestamp = Stopwatch.GetTimestamp();
                if (!string.Equals(eventName, "flush", StringComparison.OrdinalIgnoreCase))
                    stream.Flushed = false;
            }
        }

        if (text.Length == 0 && !emitWhenEmpty) return;

        var result = new AsrEvent
        {
            Id = stream.Id,
            Event = eventName,
            Text = text,
            Segment = segments.FirstOrDefault(),
            Segments = segments
        };
        if (stream.OnResult is not null) await stream.OnResult(result, cancellationToken).ConfigureAwait(false);
        LiveResultReceived?.Invoke(this, result);
    }

    /// <summary>
    /// Performs the final decode of any speech that has not reached the normal
    /// decode interval, then emits a flush event. The stabilizer commits its
    /// provisional tail; the stream itself stays open.
    /// </summary>
    private async Task FlushLiveAsync(LiveStream stream, CancellationToken cancellationToken)
    {
        if (stream.Closed) return;
        await stream.DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stream.Closed || stream.Flushed) return;
            float[] samples = [];
            long windowStart = 0;
            long snapshotEndSample = 0;
            var needsDecode = false;
            await stream.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!ShouldFlush(stream, ignoreDecodeGate: true)) return;
                windowStart = stream.WindowStartSample;
                needsDecode = stream.PendingSpeech;
                if (needsDecode)
                {
                    samples = stream.Samples.ToArray();
                    snapshotEndSample = windowStart + samples.Length;
                }
            }
            finally
            {
                stream.Gate.Release();
            }

            await EmitLiveResultAsync(stream, samples, windowStart, "flush", cancellationToken,
                emitWhenEmpty: true).ConfigureAwait(false);
            stream.LastDecodeCompletedTimestamp = Stopwatch.GetTimestamp();

            await stream.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (needsDecode)
                {
                    var covered = (int)Math.Clamp(snapshotEndSample - stream.WindowStartSample, 0, stream.SampleCount);
                    stream.LastDecodedSampleCount = Math.Max(stream.LastDecodedSampleCount, covered);
                    if (stream.LastSpeechSample <= snapshotEndSample) stream.PendingSpeech = false;
                }
            }
            finally
            {
                stream.Gate.Release();
            }
            stream.Flushed = true;
        }
        finally
        {
            stream.DecodeGate.Release();
        }
    }

    private async Task MonitorLiveStreamsAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(LiveFlushPollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var stream in _streams.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_streams.TryGetValue(stream.Id, out var active) || !ReferenceEquals(active, stream))
                        continue;
                    if (!ShouldFlush(stream)) continue;
                    try
                    {
                        await FlushLiveAsync(stream, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        WorkerLog?.Invoke(this, $"CrispASR live flush fallback: {exception.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            WorkerLog?.Invoke(this, $"CrispASR live monitor fallback: {exception.Message}");
        }
    }

    private static bool ShouldFlush(LiveStream stream, bool ignoreDecodeGate = false)
    {
        if (stream.Closed || stream.Flushed) return false;
        if (!ignoreDecodeGate && stream.DecodeGate.CurrentCount == 0) return false;
        if (stream.LastResultEndMicroseconds < 0 || stream.SampleCount == 0) return false;

        var now = Stopwatch.GetTimestamp();
        var packetIdleMicroseconds = (now - stream.LastAudioTimestamp) * 1_000_000L / Stopwatch.Frequency;
        var decodeIdleMicroseconds = (now - stream.LastDecodeCompletedTimestamp) * 1_000_000L / Stopwatch.Frequency;
        var newWordIdleMicroseconds = (now - stream.LastNewWordTimestamp) * 1_000_000L / Stopwatch.Frequency;
        var windowEndSample = stream.WindowStartSample + stream.SampleCount;
        var silenceSamples = windowEndSample - stream.LastSpeechSample;
        var wordGapMicroseconds = SamplesToMicroseconds(windowEndSample) - stream.LastResultEndMicroseconds;
        return silenceSamples >= LiveSilenceSamples ||
               (packetIdleMicroseconds >= LivePacketIdleMicroseconds &&
                decodeIdleMicroseconds >= LivePacketIdleMicroseconds) ||
               (wordGapMicroseconds >= LiveWordGapMicroseconds &&
                newWordIdleMicroseconds >= LiveWordIdleMicroseconds);
    }

    internal static IReadOnlyList<AsrSegment> MapSegments(
        CrispAsrNative.NativeSegment[] nativeSegments,
        float[] chunkSamples,
        long absoluteSampleOffset,
        long startMicroseconds,
        string? alignerPath,
        int threadCount,
        Action<Exception>? alignmentLog,
        Func<string, float[], int, CrispAsrNative.NativeWord[]>? wordAligner = null)
    {
        if (chunkSamples.Length == 0) return [];
        if (wordAligner is null && alignerPath is not null && File.Exists(alignerPath))
            wordAligner = (text, samples, threads) => CrispAsrNative.AlignWords(alignerPath, text, samples, threads);
        var result = new List<AsrSegment>(nativeSegments.Length);
        var absoluteChunkStart = startMicroseconds + SamplesToMicroseconds(absoluteSampleOffset);
        foreach (var nativeSegment in nativeSegments)
        {
            var text = nativeSegment.Text.Trim();
            if (text.Length == 0) continue;

            var range = AsrTimestampMapper.SampleRange(nativeSegment.StartCentiseconds, nativeSegment.EndCentiseconds, chunkSamples.Length);
            var segmentStart = absoluteChunkStart + SamplesToMicroseconds(range.Start);
            var segmentEnd = absoluteChunkStart + SamplesToMicroseconds(range.End);
            var words = CreateWords(nativeSegment, text, chunkSamples, range, absoluteChunkStart,
                segmentStart, segmentEnd, wordAligner, threadCount, alignmentLog);
            var confidenceValues = nativeSegment.Words.Where(word => word.Probability is > 0).Select(word => (double)word.Probability!.Value).ToArray();

            result.Add(new AsrSegment
            {
                StartMicroseconds = segmentStart,
                EndMicroseconds = Math.Max(segmentStart + 1, segmentEnd),
                Text = text,
                Confidence = confidenceValues.Length == 0 ? null : confidenceValues.Average(),
                Words = words
            });
        }
        return result;
    }

    private static IReadOnlyList<AsrWord>? CreateWords(
        CrispAsrNative.NativeSegment nativeSegment,
        string text,
        float[] chunkSamples,
        (int Start, int End) range,
        long absoluteChunkStart,
        long segmentStart,
        long segmentEnd,
        Func<string, float[], int, CrispAsrNative.NativeWord[]>? wordAligner,
        int threadCount,
        Action<Exception>? alignmentLog)
    {
        if (wordAligner is not null)
        {
            try
            {
                var aligned = wordAligner(text, chunkSamples[range.Start..range.End], threadCount);
                // Aligner output is relative to this cropped PCM buffer.
                var words = AsrTimestampMapper.MapWords(aligned, segmentStart, segmentStart, segmentEnd);
                if (words is not null) return words;
                alignmentLog?.Invoke(new InvalidDataException("Forced alignment returned invalid or collapsed timestamps; using fallback timing."));
            }
            catch (Exception exception)
            {
                // Native timestamps are a usable fallback when a short or noisy
                // segment cannot be aligned by the optional second pass.
                alignmentLog?.Invoke(exception);
            }
        }

        // Session word timestamps already share the input chunk's origin.
        // Adding segmentStart here would count the segment offset twice.
        var nativeWords = AsrTimestampMapper.MapWords(nativeSegment.Words, absoluteChunkStart, segmentStart, segmentEnd);
        if (nativeWords is not null) return nativeWords;

        var fallbackWords = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fallbackWords.Length == 0) return null;
        var duration = Math.Max(1, segmentEnd - segmentStart);
        return fallbackWords.Select((word, index) => new AsrWord
        {
            Text = word,
            StartMicroseconds = segmentStart + duration * index / fallbackWords.Length,
            EndMicroseconds = segmentStart + duration * (index + 1) / fallbackWords.Length
        }).ToArray();
    }

    private static string ResolveInput(string path)
    {
        if (File.Exists(path)) return Path.GetFullPath(path);
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return uri.AbsoluteUri;
        throw new FileNotFoundException("ASR input media was not found.", path);
    }

    private static string ResolveModelPath(string path, string runtimeDirectory)
    {
        var workerDirectory = AsrRuntimePaths.GetWorkerDirectory(runtimeDirectory);
        if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
        return Path.Combine(AsrRuntimePaths.GetModelsDirectory(workerDirectory), Path.GetFileName(path));
    }

    private NativeModelLease RequireSession()
    {
        lock (_lifecycleLock)
        {
            if (_session is null) throw new AsrWorkerException("MODEL_NOT_LOADED", "Load the ASR model before starting recognition.");
            return _session;
        }
    }

    private static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase) ? null : language.Trim();

    private static long SamplesToMicroseconds(long samples) => samples * 1_000_000 / SampleRate;

    private const int FileChunkSilenceWindowSamples = SampleRate / 10;
    private const int FileChunkSilenceSearchSamples = SampleRate * 2;
    private async IAsyncEnumerable<(float[] Samples, bool Speech)> ReadFileChunksAsync(
        IAsyncEnumerable<float[]> decoded, int chunkSamples, bool useVad,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var model = Path.Combine(AsrRuntimePaths.GetModelsDirectory(_runtimeDirectory), AsrInstallationService.SileroFileName);
        var silero = useVad && await AsrInstallationService.Silero.MatchesAsync(model, cancellationToken).ConfigureAwait(false);
        var pending = new List<float>(chunkSamples * 2);
        await using var audio = decoded.GetAsyncEnumerator(cancellationToken);
        var eof = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!eof && pending.Count < chunkSamples)
            {
                if (await audio.MoveNextAsync().ConfigureAwait(false)) pending.AddRange(audio.Current);
                else eof = true;
                continue;
            }
            if (pending.Count == 0) yield break;
            var samples = pending.GetRange(0, Math.Min(chunkSamples, pending.Count)).ToArray();
            (int Start, int End)[]? regions = null;
            if (silero)
            {
                try
                {
                    regions = await Task.Run(() => CrispAsrNative.DetectSpeech(model, samples), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidDataException)
                {
                    silero = false;
                    WorkerLog?.Invoke(this, $"Using energy gate: {ex.Message}");
                }
            }
            var split = eof || regions is { Length: 0 } ? samples.Length :
                FindSpeechGap(regions, samples.Length) ?? FindFileChunkBoundary(samples, samples.Length);
            if (split < samples.Length) samples = samples[..split];
            pending.RemoveRange(0, split);
            var speech = regions is null ? !useVad || AsrSpeechDetector.HasSpeech(samples) :
                regions.Any(region => region.Start < split);
            yield return (samples, speech);
        }
    }

    internal static int? FindSpeechGap((int Start, int End)[]? regions, int limit)
    {
        if (regions is null || regions.Length == 0) return null;
        var minimum = Math.Max(limit / 2, limit - FileChunkSilenceSearchSamples);
        var next = limit;
        for (var i = regions.Length - 1; i >= 0; i--)
        {
            var end = Math.Max(minimum, regions[i].End);
            if (next - end >= SampleRate / 20) return (next + end) / 2;
            next = regions[i].Start;
        }
        return next - minimum >= SampleRate / 20 ? (next + minimum) / 2 : null;
    }

    internal static int FindFileChunkBoundary(IReadOnlyList<float> samples, int preferredEnd)
    {
        var window = FileChunkSilenceWindowSamples;
        var minimumEnd = Math.Max(window, preferredEnd - FileChunkSilenceSearchSamples);
        var bestStart = preferredEnd - window;
        var bestRms = double.MaxValue;
        for (var start = bestStart; start >= minimumEnd; start -= window / 4)
        {
            double sum = 0;
            for (var index = 0; index < window; index++)
            {
                var sample = samples[start + index];
                sum += sample * sample;
            }
            var rms = Math.Sqrt(sum / window);
            if (rms < bestRms)
            {
                bestRms = rms;
                bestStart = start;
            }
        }
        return bestStart + window / 2;
    }

    // Keep ASR from consuming all CPU resources while mpv is decoding/rendering.
    // CrispASR creates native worker threads, so the limit must leave headroom for
    // playback (including AV1 decoding and NVIDIA VSR).
    private static int NativeThreadCount => Math.Clamp(Environment.ProcessorCount / 4, 1, 2);

    private void SetState(AsrWorkerState state)
    {
        if (_disposed || State == state) return;
        State = state;
        StateChanged?.Invoke(this, state);
    }

    private sealed class LiveStream(string id, string language, Func<AsrEvent, CancellationToken, Task>? onResult)
    {
        private long _lastAudioTimestamp = Stopwatch.GetTimestamp();
        private long _lastDecodeCompletedTimestamp = Stopwatch.GetTimestamp();
        private long _lastNewWordTimestamp = Stopwatch.GetTimestamp();
        private long _lastSpeechSample;
        private long _lastResultEndMicroseconds = -1;
        private long _windowStartSample;
        private int _flushed;
        private int _closed;

        public string Id { get; } = id;
        public Func<AsrEvent, CancellationToken, Task>? OnResult { get; } = onResult;
        public string Language { get; } = language;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SemaphoreSlim DecodeGate { get; } = new(1, 1);
        public List<float> Samples { get; } = [];
        public int SampleCount => Samples.Count;
        public int LastDecodedSampleCount { get; set; }
        public bool PendingSpeech { get; set; }
        public long WindowStartSample
        {
            get => Volatile.Read(ref _windowStartSample);
            private set => Volatile.Write(ref _windowStartSample, value);
        }
        public long LastAudioTimestamp
        {
            get => Volatile.Read(ref _lastAudioTimestamp);
            set => Volatile.Write(ref _lastAudioTimestamp, value);
        }
        public long LastDecodeCompletedTimestamp
        {
            get => Volatile.Read(ref _lastDecodeCompletedTimestamp);
            set => Volatile.Write(ref _lastDecodeCompletedTimestamp, value);
        }
        public long LastNewWordTimestamp
        {
            get => Volatile.Read(ref _lastNewWordTimestamp);
            set => Volatile.Write(ref _lastNewWordTimestamp, value);
        }
        public long LastSpeechSample
        {
            get => Volatile.Read(ref _lastSpeechSample);
            set => Volatile.Write(ref _lastSpeechSample, value);
        }
        public long LastResultEndMicroseconds
        {
            get => Volatile.Read(ref _lastResultEndMicroseconds);
            set => Volatile.Write(ref _lastResultEndMicroseconds, value);
        }
        public bool Flushed
        {
            get => Volatile.Read(ref _flushed) != 0;
            set => Volatile.Write(ref _flushed, value ? 1 : 0);
        }
        public bool Closed
        {
            get => Volatile.Read(ref _closed) != 0;
            set => Volatile.Write(ref _closed, value ? 1 : 0);
        }

        public void Append(ReadOnlySpan<byte> pcm16)
        {
            for (var index = 0; index < pcm16.Length; index += 2)
            {
                var value = (short)(pcm16[index] | pcm16[index + 1] << 8);
                Samples.Add(value / 32768f);
            }

            // Keep live inference bounded while preserving enough context for a
            // rolling Qwen3 decode. The UI displays the latest partial text.
            const int maximumSamples = SampleRate * 12;
            if (Samples.Count > maximumSamples)
            {
                var remove = Samples.Count - SampleRate * 8;
                Samples.RemoveRange(0, remove);
                WindowStartSample += remove;
                LastDecodedSampleCount = Math.Max(0, LastDecodedSampleCount - remove);
            }
        }
    }
}

public sealed class AsrWorkerException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
