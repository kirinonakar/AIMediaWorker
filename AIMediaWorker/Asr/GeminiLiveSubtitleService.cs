using System.Runtime.CompilerServices;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Configuration used when Gemini Live Translate generates a file's subtitles.</summary>
public sealed record GeminiLiveSubtitleOptions(
    string ApiKey, string Model, string TargetLanguageCode, string? SourceLanguageCode)
{
    public string? AsrRuntimeDirectory { get; init; }

    /// <summary>Optional sink for session diagnostics, such as the application log.</summary>
    public Action<string>? Diagnostic { get; init; }
}

/// <summary>
/// Streams a media file's audio through Gemini Live Translate and turns every
/// completed translated segment into a subtitle cue. Cues are published after
/// aligning each session's transcriptions to its source audio.
/// Live Translation processes a continuous stream rather than user turns, so the
/// transcription 'finished' flag and punctuation/length boundaries are used
/// instead of waiting for turnComplete.
/// </summary>
public sealed class GeminiLiveSubtitleService
{
    internal const int SampleRate = 16_000;
    internal const int BytesPerSecond = SampleRate * sizeof(short);
    internal const int ChunkBytes = BytesPerSecond * 60;           // 60 seconds of audio per session
    internal const int MessageBytes = BytesPerSecond / 10;         // 100 ms of audio per message
    internal const int MinimumChunkBytes = BytesPerSecond * 30;    // do not split before 30 seconds

    public async IAsyncEnumerable<SubtitleCue> TranscribeAsync(
        string ffmpeg,
        string input,
        int? audioStreamIndex,
        long startMicroseconds,
        long? durationMicroseconds,
        GeminiLiveSubtitleOptions options,
        IProgress<double>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ApiKey);
        var buffer = new List<byte>(ChunkBytes + BytesPerSecond);
        var position = Math.Max(0, startMicroseconds);
        var emptyChunks = 0;

        void ReportPosition(long absoluteMicroseconds)
        {
            if (durationMicroseconds is not { } duration || duration <= startMicroseconds) return;
            progress?.Report(Math.Clamp(
                (double)(absoluteMicroseconds - startMicroseconds) / (duration - startMicroseconds), 0, 0.99));
        }

        await foreach (var samples in AsrAudioDecoder.DecodeAsync(ffmpeg, input, startMicroseconds, SampleRate,
            audioStreamIndex, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendPcm16(buffer, samples);

            while (buffer.Count >= ChunkBytes)
            {
                var take = FindChunkCut(buffer);
                var chunk = buffer.GetRange(0, take).ToArray();
                buffer.RemoveRange(0, take);
                var chunkStart = position;
                position += BytesToMicroseconds(take);
                if (IsSilent(chunk))
                {
                    ReportPosition(position);
                    continue;
                }
                var chunkCues = await ProcessChunkAsync(chunk, chunkStart, options, ReportPosition, cancellationToken).ConfigureAwait(false);
                foreach (var cue in chunkCues) yield return cue;
                emptyChunks = chunkCues.Count == 0 ? emptyChunks + 1 : 0;
                if (emptyChunks >= 8)
                    throw new InvalidOperationException("Gemini Live returned no transcription text for eight consecutive chunks.");
            }
        }

        if (buffer.Count > 0)
        {
            var tail = buffer.ToArray();
            buffer.Clear();
            if (!IsSilent(tail))
            {
                var tailCues = await ProcessChunkAsync(tail, position, options, ReportPosition, cancellationToken).ConfigureAwait(false);
                foreach (var cue in tailCues) yield return cue;
                if (tailCues.Count == 0 && ++emptyChunks >= 8)
                    throw new InvalidOperationException("Gemini Live returned no transcription text.");
            }
        }
        progress?.Report(1);
    }

    private static async Task<IReadOnlyList<SubtitleCue>> ProcessChunkAsync(
        byte[] pcm,
        long chunkStartMicroseconds,
        GeminiLiveSubtitleOptions options,
        Action<long>? reportPosition,
        CancellationToken cancellationToken)
    {
        void Log(string message)
        {
            try { options.Diagnostic?.Invoke(message); } catch { }
        }

        var regions = SpeechRegionDetector.Detect(pcm);
        var assembler = new GeminiLiveCueAssembler(options.SourceLanguageCode, options.TargetLanguageCode);
        var state = new SessionState(DateTime.UtcNow.Ticks);
        Log($"chunk {chunkStartMicroseconds}: {regions.Count} speech regions");
        Exception? failure = null;
        var expectedDisconnect = 0;
        using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = sessionCancellation.Token;
        var loggedInput = false;
        var loggedOutput = false;

        void Fail(Exception exception)
        {
            Interlocked.CompareExchange(ref failure, exception, null);
            sessionCancellation.Cancel();
        }

        try
        {
            await using var client = new GeminiLiveTranslateClient();
            client.Failed += (_, exception) => Fail(exception);
            client.Disconnected += (_, reason) =>
            {
                if (Volatile.Read(ref expectedDisconnect) != 0) return;
                Fail(new InvalidOperationException(string.IsNullOrWhiteSpace(reason)
                    ? "The Gemini Live session closed before the chunk was translated."
                    : reason));
            };
            client.InputTranscriptionReceived += (_, transcription) =>
            {
                assembler.AddInput(transcription);
                if (!transcription.IsInterim && assembler.ShouldFlush()) assembler.CompleteTurn();
                state.TouchText();
                if (!loggedInput)
                {
                    loggedInput = true;
                    Log($"chunk {chunkStartMicroseconds}: first input {transcription.Text.Length} chars, finished={transcription.Finished}, offsets={transcription.StartMicroseconds}-{transcription.EndMicroseconds}");
                }
            };
            client.OutputTranscriptionReceived += (_, transcription) =>
            {
                assembler.AddOutput(transcription);
                if (transcription.Text.Length > 0) state.TouchText();
                else state.Touch();
                if (!loggedOutput && transcription.Text.Length > 0)
                {
                    loggedOutput = true;
                    Log($"chunk {chunkStartMicroseconds}: first output {transcription.Text.Length} chars, finished={transcription.Finished}");
                }
                // Live translation is continuous and may not send turnComplete;
                // the 'finished' flag (with punctuation/length as a fallback) ends
                // a translated segment as soon as it is complete.
                if (assembler.ShouldFlush()) assembler.CompleteTurn();
            };
            client.VoiceActivityReceived += (_, voice) =>
            {
                assembler.SetVoiceActivity(voice.IsStart, voice.AudioOffsetMicroseconds);
                state.Touch();
            };
            client.TurnCompleted += (_, _) =>
            {
                if (assembler.HasSource) assembler.CompleteTurn();
                state.Touch();
            };

            await client.ConnectAsync(options.ApiKey, options.Model, options.TargetLanguageCode,
                options.SourceLanguageCode, cancellationToken).ConfigureAwait(false);
            Log($"chunk {chunkStartMicroseconds}: session ready, {pcm.Length / BytesPerSecond}s audio");

            long streamedMicroseconds = 0;
            for (var offset = 0; offset < pcm.Length; offset += MessageBytes)
            {
                token.ThrowIfCancellationRequested();
                if (!client.IsOpen)
                    throw Volatile.Read(ref failure) ?? new InvalidOperationException("The Gemini Live session closed unexpectedly.");
                var count = Math.Min(MessageBytes, pcm.Length - offset);
                await client.SendAudioAsync(pcm.AsMemory(offset, count), token).ConfigureAwait(false);
                streamedMicroseconds += count * 1_000_000L / BytesPerSecond;
                reportPosition?.Invoke(chunkStartMicroseconds + streamedMicroseconds);
            }

            await client.SendAudioStreamEndAsync(token).ConfigureAwait(false);
            state.Touch();
            await WaitForProcessingAsync(state, token).ConfigureAwait(false);
            if (!state.HasText) Log($"chunk {chunkStartMicroseconds}: no transcription text");
            Volatile.Write(ref expectedDisconnect, 1);
            await client.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var duration = BytesToMicroseconds(pcm.Length);
            var cues = assembler.FinishChunk(duration, regions, transcript =>
                GeminiLiveCueAlignment.AlignSource(transcript, pcm, duration, options.AsrRuntimeDirectory,
                    cancellationToken, error => Log($"chunk {chunkStartMicroseconds}: local word alignment unavailable: {error}")));
            foreach (var cue in cues)
            {
                cue.StartMicroseconds += chunkStartMicroseconds;
                cue.EndMicroseconds += chunkStartMicroseconds;
            }
            if (cues.Count > 0) Log($"chunk {chunkStartMicroseconds}: first cue at {cues[0].StartMicroseconds} microseconds");
            Log($"chunk {chunkStartMicroseconds}: {cues.Count} cues, sent {streamedMicroseconds} microseconds");
            return cues;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref failure) is not null)
        {
            var exception = failure!;
            Log($"chunk {chunkStartMicroseconds} failed: {exception.Message}");
            throw new InvalidOperationException(exception.Message, exception);
        }
        catch (Exception exception)
        {
            Log($"chunk {chunkStartMicroseconds} failed: {exception.Message}");
            throw;
        }
    }

    private static async Task WaitForProcessingAsync(SessionState state, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var quiet = DateTime.UtcNow - new DateTime(state.LastEventTicks, DateTimeKind.Utc);
            if (state.HasText && quiet >= TimeSpan.FromSeconds(5)) return;
            // Give a slow first segment time to start; a silent or music-only
            // chunk simply completes without cues instead of failing the file.
            if (!state.HasText && quiet >= TimeSpan.FromSeconds(30)) return;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SessionState(long initialTicks)
    {
        private long _lastEventTicks = initialTicks;
        private int _hasText;

        public long LastEventTicks => Volatile.Read(ref _lastEventTicks);
        public bool HasText => Volatile.Read(ref _hasText) != 0;

        public void Touch() => Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);

        public void TouchText()
        {
            Interlocked.Exchange(ref _hasText, 1);
            Touch();
        }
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

    private static bool IsSilent(byte[] pcm)
    {
        for (var index = 0; index + 1 < pcm.Length; index += 2)
        {
            var sample = (short)(pcm[index] | pcm[index + 1] << 8);
            if (sample is > 300 or < -300) return false;
        }
        return true;
    }

    private static int FindChunkCut(List<byte> buffer)
    {
        var searchStart = Math.Max(MinimumChunkBytes, ChunkBytes - BytesPerSecond * 10);
        var best = ChunkBytes;
        var bestRms = double.MaxValue;
        for (var offset = searchStart; offset + MessageBytes <= ChunkBytes; offset += MessageBytes)
        {
            var rms = ComputeRms(buffer, offset, MessageBytes);
            if (rms >= bestRms) continue;
            bestRms = rms;
            best = offset + MessageBytes;
        }
        // Split inside the quietest window only when it is actually quiet;
        // otherwise fall back to a hard boundary at sixty seconds.
        return bestRms < 1000 ? best : ChunkBytes;
    }

    private static double ComputeRms(List<byte> buffer, int offset, int count)
    {
        double sum = 0;
        for (var index = offset; index < offset + count; index += 2)
        {
            var sample = (short)(buffer[index] | buffer[index + 1] << 8);
            sum += (double)sample * sample;
        }
        return Math.Sqrt(sum / (count / 2));
    }

    private static long BytesToMicroseconds(int bytes) => bytes * 1_000_000L / BytesPerSecond;
}
