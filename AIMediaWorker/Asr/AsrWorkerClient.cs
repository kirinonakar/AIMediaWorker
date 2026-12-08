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
    private readonly object _lifecycleLock = new();
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveStream> _streams = new(StringComparer.Ordinal);
    private nint _session;
    private string? _runtimeDirectory;
    private string? _modelPath;
    private string? _alignerPath;
    private string _device = "auto";
    private bool _disposed;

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

        nint newSession = 0;
        try
        {
            var threadCount = NativeThreadCount;
            await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                newSession = await Task.Run(() =>
                    CrispAsrNative.OpenSession(resolvedModelPath, threadCount, useGpu), cancellationToken).ConfigureAwait(false);

                nint previousSession;
                lock (_lifecycleLock)
                {
                    previousSession = _session;
                    _session = newSession;
                    _modelPath = resolvedModelPath;
                    _alignerPath = model.UsesQwen3Aligner ? resolvedAlignerPath : null;
                    _device = device;
                    newSession = 0;
                }
                CrispAsrNative.CloseSession(previousSession);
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
            CrispAsrNative.CloseSession(newSession);
            throw;
        }
        catch (AsrWorkerException)
        {
            CrispAsrNative.CloseSession(newSession);
            throw;
        }
        catch (Exception exception)
        {
            CrispAsrNative.CloseSession(newSession);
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
        if (!_requests.TryAdd(requestId, requestCancellation)) throw new InvalidOperationException($"Duplicate ASR request id: {requestId}");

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
            await foreach (var chunk in ReadFileChunksAsync(decoded, chunkSamples, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var segments = !useVad || AsrSpeechDetector.HasSpeech(chunk)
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

    public Task<string> StartStreamingAsync(string language, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSessionLoaded();
        var streamId = $"stream-{Guid.NewGuid():N}";
        if (!_streams.TryAdd(streamId, new LiveStream(streamId, language)))
            throw new InvalidOperationException($"Duplicate ASR stream id: {streamId}");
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
        try
        {
            stream.Append(pcm16.Span);
            if (AsrSpeechDetector.HasSpeech(pcm16.Span)) stream.PendingSpeech = true;
            // Do not advance LastDecodedSampleCount for silent audio. The next
            // speech then decodes immediately instead of waiting for another
            // full interval, while sustained silence stops consuming inference.
            if (stream.PendingSpeech &&
                stream.SampleCount - stream.LastDecodedSampleCount >= LiveDecodeIntervalSamples)
            {
                snapshot = stream.Samples.ToArray();
                stream.LastDecodedSampleCount = stream.SampleCount;
                stream.PendingSpeech = false;
            }
        }
        finally
        {
            stream.Gate.Release();
        }

        if (snapshot is not null) await EmitLiveResultAsync(stream, snapshot, stream.WindowStartSample, "partial", cancellationToken).ConfigureAwait(false);
    }

    public async Task StopStreamingAsync(string streamId, CancellationToken cancellationToken = default)
    {
        if (!_streams.TryGetValue(streamId, out var stream)) return;
        await stream.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stream.SampleCount > 0)
                await EmitLiveResultAsync(stream, stream.Samples.ToArray(), stream.WindowStartSample, "final", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _streams.TryRemove(streamId, out _);
            stream.Gate.Release();
            if (_streams.IsEmpty && State != AsrWorkerState.Failed) SetState(AsrWorkerState.Ready);
        }
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (State == AsrWorkerState.NotStarted && _session == 0) return;
        SetState(AsrWorkerState.Stopping);
        foreach (var cancellation in _requests.Values) cancellation.Cancel();

        await _inferenceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            nint session;
            lock (_lifecycleLock)
            {
                session = _session;
                _session = 0;
            }
            CrispAsrNative.CloseSession(session);
            _streams.Clear();
        }
        finally
        {
            _inferenceLock.Release();
        }

        if (!_disposed) SetState(AsrWorkerState.NotStarted);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await ShutdownAsync(cancellation.Token).ConfigureAwait(false); } catch { }
        _disposed = true;
        foreach (var request in _requests.Values) request.Dispose();
        _requests.Clear();
        _inferenceLock.Dispose();
        GC.SuppressFinalize(this);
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
            return await Task.Run(() =>
            {
                var nativeSegments = CrispAsrNative.Transcribe(session, samples, normalizedLanguage);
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

    private async Task EmitLiveResultAsync(LiveStream stream, float[] samples, long windowStartSample, string eventName, CancellationToken cancellationToken)
    {
        var segments = await TranscribeChunkAsync(samples, 0, SamplesToMicroseconds(windowStartSample), stream.Language, cancellationToken).ConfigureAwait(false);
        var text = SubtitleTextFlow.Join(segments.Select(segment => segment.Text));
        if (text.Length == 0) return;

        var result = new AsrEvent
        {
            Id = stream.Id,
            Event = eventName,
            Text = text,
            Segment = segments.FirstOrDefault(),
            Segments = segments
        };
        LiveResultReceived?.Invoke(this, result);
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

    private void EnsureSessionLoaded()
    {
        lock (_lifecycleLock)
        {
            if (_session == 0) throw new AsrWorkerException("MODEL_NOT_LOADED", "Load the ASR model before starting recognition.");
        }
    }

    private nint RequireSession()
    {
        lock (_lifecycleLock)
        {
            if (_session == 0) throw new AsrWorkerException("MODEL_NOT_LOADED", "Load the ASR model before starting recognition.");
            return _session;
        }
    }

    private static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase) ? null : language.Trim();

    private static long SamplesToMicroseconds(long samples) => samples * 1_000_000 / SampleRate;

    private const int FileChunkSilenceWindowSamples = SampleRate / 10;
    private const int FileChunkSilenceSearchSamples = SampleRate * 2;
    private const double FileChunkSilenceRms = 0.004;

    /// <summary>
    /// Collects decoded audio into fixed-size file chunks, but prefers a quiet
    /// 100 ms window near the limit so a word is not cut at the 30 s boundary.
    /// </summary>
    private static async IAsyncEnumerable<float[]> ReadFileChunksAsync(
        IAsyncEnumerable<float[]> decoded, int chunkSamples,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pending = new List<float>(chunkSamples * 2);
        await foreach (var chunk in decoded.ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            pending.AddRange(chunk);
            while (pending.Count >= chunkSamples)
            {
                var split = FindFileChunkBoundary(pending, chunkSamples);
                var samples = pending.GetRange(0, split).ToArray();
                pending.RemoveRange(0, split);
                yield return samples;
            }
        }
        if (pending.Count > 0) yield return pending.ToArray();
    }

    internal static int FindFileChunkBoundary(IReadOnlyList<float> samples, int preferredEnd)
    {
        var window = FileChunkSilenceWindowSamples;
        var minimumEnd = Math.Max(window, preferredEnd - FileChunkSilenceSearchSamples);
        for (var start = preferredEnd - window; start >= minimumEnd; start -= window / 4)
        {
            double sum = 0;
            for (var index = 0; index < window; index++)
            {
                var sample = samples[start + index];
                sum += sample * sample;
            }
            // Cut in the middle of a quiet window; the following chunk starts
            // in silence, so the recogniser never has to split a word there.
            if (Math.Sqrt(sum / window) <= FileChunkSilenceRms)
                return start + window / 2;
        }
        return preferredEnd;
    }

    // Keep ASR from consuming all CPU resources while mpv is decoding/rendering.
    // CrispASR creates native worker threads, so the limit must leave headroom for
    // playback (including AV1 decoding and NVIDIA VSR).
    private static int NativeThreadCount => Math.Clamp(Environment.ProcessorCount / 4, 1, 2);

    private void SetState(AsrWorkerState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, state);
    }

    private sealed class LiveStream(string id, string language)
    {
        public string Id { get; } = id;
        public string Language { get; } = language;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<float> Samples { get; } = [];
        public int SampleCount => Samples.Count;
        public int LastDecodedSampleCount { get; set; }
        public bool PendingSpeech { get; set; }
        public long WindowStartSample { get; private set; }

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
