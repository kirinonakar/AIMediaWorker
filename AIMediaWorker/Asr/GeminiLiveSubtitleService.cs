using System.Diagnostics;
using System.Runtime.CompilerServices;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Configuration used when Gemini Live Translate generates a file's subtitles.</summary>
public sealed record GeminiLiveSubtitleOptions(
    string ApiKey, string Model, string TargetLanguageCode, string? SourceLanguageCode);

/// <summary>
/// Streams a media file's audio through Gemini Live Translate and turns every
/// translated turn into a subtitle cue. Live sessions have length limits, so the
/// audio is split into silence-aware chunks and each chunk gets its own session.
/// </summary>
public sealed class GeminiLiveSubtitleService
{
    internal const int SampleRate = 16_000;
    internal const int BytesPerSecond = SampleRate * sizeof(short);
    internal const int ChunkBytes = BytesPerSecond * 300;          // 5 minutes of audio
    internal const int MessageBytes = BytesPerSecond / 10;         // 100 ms of audio
    internal const int MinimumChunkBytes = BytesPerSecond * 240;   // do not split before 4 minutes
    private const double PacingFactor = 4;                         // stream 4x faster than real time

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
        var decodedMicroseconds = 0L;
        await foreach (var samples in AsrAudioDecoder.DecodeAsync(ffmpeg, input, startMicroseconds, SampleRate,
            audioStreamIndex, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendPcm16(buffer, samples);
            decodedMicroseconds += samples.Length * 1_000_000L / SampleRate;
            if (durationMicroseconds is { } duration && duration > startMicroseconds)
                progress?.Report(Math.Clamp((double)decodedMicroseconds / (duration - startMicroseconds), 0, 0.999));

            while (buffer.Count >= ChunkBytes)
            {
                var take = FindChunkCut(buffer);
                var chunk = buffer.GetRange(0, take).ToArray();
                buffer.RemoveRange(0, take);
                var chunkStart = position;
                position += BytesToMicroseconds(take);
                await foreach (var cue in ProcessChunkAsync(chunk, chunkStart, options, cancellationToken).ConfigureAwait(false))
                    yield return cue;
            }
        }

        if (buffer.Count > 0)
        {
            var tail = buffer.ToArray();
            buffer.Clear();
            await foreach (var cue in ProcessChunkAsync(tail, position, options, cancellationToken).ConfigureAwait(false))
                yield return cue;
        }
        progress?.Report(1);
    }

    private static async IAsyncEnumerable<SubtitleCue> ProcessChunkAsync(
        byte[] pcm,
        long chunkStartMicroseconds,
        GeminiLiveSubtitleOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var assembler = new GeminiLiveCueAssembler();
        var activity = new ServerActivity(DateTime.UtcNow.Ticks);
        await using var client = new GeminiLiveTranslateClient();
        client.InputTranscriptionReceived += (_, transcription) =>
        {
            assembler.AddInput(transcription);
            activity.Touch();
        };
        client.OutputTranscriptionReceived += (_, transcription) =>
        {
            assembler.AddOutput(transcription);
            activity.Touch();
        };
        client.VoiceActivityReceived += (_, voice) =>
        {
            assembler.SetVoiceActivity(voice.IsStart, voice.AudioOffsetMicroseconds);
            activity.Touch();
        };
        client.TurnCompleted += (_, _) =>
        {
            assembler.CompleteTurn();
            activity.TurnCompleted();
            activity.Touch();
        };

        await client.ConnectAsync(options.ApiKey, options.Model, options.TargetLanguageCode,
            options.SourceLanguageCode, cancellationToken).ConfigureAwait(false);

        var stopwatch = Stopwatch.StartNew();
        long streamedMicroseconds = 0;
        for (var offset = 0; offset < pcm.Length; offset += MessageBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(MessageBytes, pcm.Length - offset);
            await client.SendAudioAsync(pcm.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            streamedMicroseconds += count * 1_000_000L / BytesPerSecond;
            var target = TimeSpan.FromTicks((long)(streamedMicroseconds * 10 / PacingFactor));
            var delay = target - stopwatch.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        await client.SendAudioStreamEndAsync(cancellationToken).ConfigureAwait(false);
        // Sending four minutes of audio takes far longer than the idle window, so
        // restart the quiet timer after the flush instead of measuring from the
        // last event that happened while streaming.
        activity.Touch();
        var chunkSeconds = (double)pcm.Length / BytesPerSecond;
        await WaitForProcessingAsync(activity, TimeSpan.FromSeconds(chunkSeconds + 60), cancellationToken).ConfigureAwait(false);
        await client.DisconnectAsync(cancellationToken).ConfigureAwait(false);

        foreach (var cue in assembler.TakeCompleted())
        {
            cue.StartMicroseconds += chunkStartMicroseconds;
            cue.EndMicroseconds += chunkStartMicroseconds;
            yield return cue;
        }
    }

    private static async Task WaitForProcessingAsync(
        ServerActivity activity, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        var turnsBefore = activity.Turns;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var turns = activity.Turns;
            var quiet = DateTime.UtcNow - new DateTime(activity.LastEventTicks, DateTimeKind.Utc);
            // A turn completed after the flush and the server has gone quiet, or
            // the chunk contained no speech at all.
            if (turns > turnsBefore && quiet >= TimeSpan.FromSeconds(3)) return;
            // Give a slow first turn time to start before declaring the chunk silent.
            if (turns == turnsBefore && quiet >= TimeSpan.FromSeconds(20)) return;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class ServerActivity(long initialTicks)
    {
        private long _lastEventTicks = initialTicks;
        private int _turns;

        public long LastEventTicks => Volatile.Read(ref _lastEventTicks);
        public int Turns => Volatile.Read(ref _turns);
        public void Touch() => Interlocked.Exchange(ref _lastEventTicks, DateTime.UtcNow.Ticks);
        public void TurnCompleted() => Interlocked.Increment(ref _turns);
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

    private static int FindChunkCut(List<byte> buffer)
    {
        var searchStart = Math.Max(MinimumChunkBytes, ChunkBytes - BytesPerSecond * 20);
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
        // otherwise fall back to a hard boundary at five minutes.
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
