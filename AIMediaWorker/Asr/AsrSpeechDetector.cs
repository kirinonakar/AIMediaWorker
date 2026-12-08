namespace AIMediaWorker.Asr;

/// <summary>
/// Shared energy gate for the file and streaming recognisers. Keeping the
/// threshold in one place prevents the live path from feeding silence to the
/// model while the file path treats the same audio as silence.
/// </summary>
internal static class AsrSpeechDetector
{
    internal static bool HasSpeech(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return false;
        double sum = 0;
        var peak = 0f;
        foreach (var sample in samples)
        {
            var absolute = Math.Abs(sample);
            peak = Math.Max(peak, absolute);
            sum += sample * sample;
        }
        return HasSpeech(peak, sum / samples.Length);
    }

    internal static bool HasSpeech(ReadOnlySpan<byte> pcm16)
    {
        if (pcm16.Length < sizeof(short)) return false;
        double sum = 0;
        var peak = 0f;
        var count = 0;
        for (var index = 0; index + 1 < pcm16.Length; index += sizeof(short))
        {
            var value = (short)(pcm16[index] | pcm16[index + 1] << 8);
            var sample = value / 32768f;
            var absolute = Math.Abs(sample);
            peak = Math.Max(peak, absolute);
            sum += sample * sample;
            count++;
        }
        return HasSpeech(peak, sum / count);
    }

    private static bool HasSpeech(float peak, double meanSquare) =>
        peak >= 0.01f || Math.Sqrt(meanSquare) >= 0.004;
}
