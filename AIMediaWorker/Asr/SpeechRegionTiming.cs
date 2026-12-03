namespace AIMediaWorker.Asr;

/// <summary>
/// Detects speech-like regions in 16 kHz mono PCM16 from short-term energy.
/// Gemini Live Translate does not always report transcription offsets, so these
/// regions provide the timeline for cues instead of the chunk start.
/// </summary>
public static class SpeechRegionDetector
{
    private const int WindowSamples = 1_600; // 100 ms at 16 kHz
    private const double SpeechRms = 400;
    private const long HangoverMicroseconds = 300_000;
    private const long MinimumRegionMicroseconds = 200_000;

    public static IReadOnlyList<(long StartMicroseconds, long EndMicroseconds)> Detect(ReadOnlySpan<byte> pcm)
    {
        var windowBytes = WindowSamples * sizeof(short);
        var count = pcm.Length / windowBytes;
        if (count == 0) return [];

        var regions = new List<(long Start, long End)>();
        var inSpeech = false;
        long start = 0, last = 0;
        for (var index = 0; index < count; index++)
        {
            var rms = ComputeRms(pcm.Slice(index * windowBytes, windowBytes));
            var time = index * 100_000L;
            if (rms >= SpeechRms)
            {
                if (!inSpeech)
                {
                    start = time;
                    inSpeech = true;
                }
                last = time + 100_000;
            }
            else if (inSpeech && time - last >= HangoverMicroseconds)
            {
                if (last - start >= MinimumRegionMicroseconds) regions.Add((start, last));
                inSpeech = false;
            }
        }
        if (inSpeech && last - start >= MinimumRegionMicroseconds) regions.Add((start, last));
        return regions;
    }

    private static double ComputeRms(ReadOnlySpan<byte> window)
    {
        double sum = 0;
        var samples = 0;
        for (var index = 0; index + 1 < window.Length; index += 2)
        {
            var sample = (short)(window[index] | window[index + 1] << 8);
            sum += (double)sample * sample;
            samples++;
        }
        return samples == 0 ? 0 : Math.Sqrt(sum / samples);
    }
}

/// <summary>Maps cues to detected speech regions when the server omits timestamps.</summary>
internal sealed class SpeechRegionCursor
{
    private readonly IReadOnlyList<(long Start, long End)> _regions;
    private int _index;
    private long _position;

    public SpeechRegionCursor(IReadOnlyList<(long Start, long End)> regions)
    {
        _regions = regions;
        _position = regions.Count > 0 ? regions[0].Start : 0;
    }

    public (long Start, long End) Next(long estimatedDuration)
    {
        if (estimatedDuration <= 0) estimatedDuration = 1_000_000;
        if (_regions.Count == 0)
        {
            var fallback = _position;
            _position += estimatedDuration + 200_000;
            return (fallback, fallback + estimatedDuration);
        }

        while (_index < _regions.Count && _regions[_index].End <= _position) _index++;
        if (_index >= _regions.Count)
        {
            var after = Math.Max(_position, _regions[^1].End);
            _position = after + estimatedDuration + 200_000;
            return (after, after + estimatedDuration);
        }

        var region = _regions[_index];
        var start = Math.Max(_position, region.Start);
        var end = Math.Min(region.End, start + estimatedDuration);
        if (end <= start) end = Math.Min(region.End, start + 200_000);
        _position = end + 100_000;
        return (start, end);
    }
}
