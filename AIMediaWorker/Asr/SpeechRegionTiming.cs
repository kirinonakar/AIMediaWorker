using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Detects speech-like regions in 16 kHz mono PCM16 from short-term energy.
/// Gemini Live Translate does not always report transcription offsets, so these
/// regions provide the timeline for cues instead of the chunk start.
/// </summary>
public static class SpeechRegionDetector
{
    private const int WindowSamples = 1_600; // 100 ms at 16 kHz
    internal const double SpeechRms = 400;
    internal const long HangoverMicroseconds = 300_000;
    internal const long MinimumRegionMicroseconds = 200_000;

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

    internal static double ComputeRms(ReadOnlySpan<byte> window)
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

/// <summary>
/// Tracks speech-like regions incrementally while 16 kHz mono PCM16 audio is
/// streamed in playback order, so live cues can fall back to detected speech
/// when the Live API omits transcription offsets.
/// </summary>
public sealed class SpeechRegionTracker
{
    private const int SampleRate = 16_000;
    private readonly List<(long Start, long End)> _regions = [];
    private long _start = -1;
    private long _end = -1;

    /// <summary>Adds the next slice of audio and its offset from the stream start.</summary>
    public void Add(ReadOnlySpan<byte> pcm, long offsetMicroseconds)
    {
        if (pcm.Length < sizeof(short)) return;
        var duration = pcm.Length * 1_000_000L / (SampleRate * sizeof(short));
        if (SpeechRegionDetector.ComputeRms(pcm) >= SpeechRegionDetector.SpeechRms)
        {
            if (_start < 0) _start = offsetMicroseconds;
            _end = offsetMicroseconds + duration;
            return;
        }
        // Keep the previous region open until the silence is long enough to
        // separate utterances; otherwise a short pause splits a sentence.
        if (_start >= 0 && offsetMicroseconds - _end >= SpeechRegionDetector.HangoverMicroseconds)
            Close();
    }

    /// <summary>Regions overlapping the window, including the region still in progress.</summary>
    public IReadOnlyList<(long Start, long End)> GetRegions(long startMicroseconds, long endMicroseconds)
    {
        var regions = new List<(long Start, long End)>(_regions.Count + 1);
        foreach (var region in _regions)
            if (region.End > startMicroseconds && region.Start < endMicroseconds) regions.Add(region);
        if (_start >= 0 && _end > startMicroseconds && _start < endMicroseconds) regions.Add((_start, _end));
        return regions;
    }

    /// <summary>Drops closed regions that ended before the given stream offset.</summary>
    public void Trim(long beforeMicroseconds)
    {
        if (beforeMicroseconds <= 0) return;
        _regions.RemoveAll(region => region.End <= beforeMicroseconds);
    }

    public void Reset()
    {
        _regions.Clear();
        _start = -1;
        _end = -1;
    }

    private void Close()
    {
        if (_end - _start >= SpeechRegionDetector.MinimumRegionMicroseconds) _regions.Add((_start, _end));
        _start = -1;
        _end = -1;
    }
}

/// <summary>Maps untimed cues to speech between successive source transcription offsets.</summary>
internal static class SpeechRegionTiming
{
    public static void Align(
        IReadOnlyList<(SubtitleCue Cue, long? Start, long? End, bool HasAlignedStart)> cues,
        IReadOnlyList<(long Start, long End)> voiceRegions,
        IReadOnlyList<(long Start, long End)> speechRegions,
        long duration)
    {
        var first = 0;
        var start = 0L;
        var exactStart = false;
        for (var index = 0; index < cues.Count; index++)
        {
            var (_, cueStart, cueEnd, _) = cues[index];
            // Leave room for cues between anchors and ignore overlapping or out-of-chunk offsets.
            var latestAnchor = duration - (cues.Count - index);
            if (cueStart is { } left && left >= start + index - first && left <= latestAnchor &&
                (cueEnd is null || left < cueEnd))
            {
                AlignRun(index, left, exactEnd: false);
                first = index;
                start = left;
                exactStart = true;
            }
            if (cueEnd is { } right && right >= start + index - first + 1 && right <= latestAnchor + 1)
            {
                AlignRun(index + 1, right, exactEnd: true);
                first = index + 1;
                start = right;
                exactStart = false;
            }
        }
        AlignRun(cues.Count, duration, exactEnd: false);

        void AlignRun(int limit, long end, bool exactEnd)
        {
            var count = limit - first;
            if (count == 0) return;
            var voice = Clip(voiceRegions, start, end);
            var local = Clip(speechRegions, start, end);
            var regions = voice.Count == count || (voice.Count >= count && local.Count != count) || local.Count == 0
                ? voice : local;
            if (regions.Count == 0) regions.Add((start, end));

            // Matching counts preserve each pause. Otherwise, divide speaking time
            // by text length so the estimate stays within the detected speech.
            var totalWeight = 0L;
            for (var index = first; index < limit; index++) totalWeight += cues[index].Cue.Text.Length;
            var totalSpeech = regions.Sum(region => region.End - region.Start);
            var weight = 0L;
            var previousEnd = start;
            for (var index = first; index < limit; index++)
            {
                var cue = cues[index].Cue;
                var cueStart = regions.Count == count
                    ? regions[index - first].Start
                    : MapSpeechOffset(regions, totalSpeech * weight / totalWeight, isStart: true);
                weight += cue.Text.Length;
                var cueEnd = regions.Count == count
                    ? regions[index - first].End
                    : MapSpeechOffset(regions, totalSpeech * weight / totalWeight, isStart: false);
                if (exactStart && index == first) cueStart = start;
                if (exactEnd && index == limit - 1) cueEnd = end;

                var latestEnd = Math.Max(start + 1, end - (limit - index - 1));
                cue.StartMicroseconds = Math.Min(Math.Max(cueStart, previousEnd), latestEnd - 1);
                cue.EndMicroseconds = Math.Clamp(cueEnd, cue.StartMicroseconds + 1, latestEnd);
                // A transcription or a padded activity offset may begin in silence.
                // Only advance the start when the same cue still contains detected audio.
                var firstSound = local.Find(region => region.End > cue.StartMicroseconds);
                if (!(index == first && exactStart && cues[index].HasAlignedStart) &&
                    firstSound.Start > cue.StartMicroseconds && firstSound.Start < cue.EndMicroseconds)
                    cue.StartMicroseconds = firstSound.Start;
                previousEnd = cue.EndMicroseconds;
            }
        }
    }

    private static List<(long Start, long End)> Clip(
        IReadOnlyList<(long Start, long End)> regions, long start, long end)
    {
        var clipped = new List<(long Start, long End)>();
        foreach (var region in regions)
        {
            var left = Math.Max(start, region.Start);
            var right = Math.Min(end, region.End);
            if (right > left) clipped.Add((left, right));
        }
        return clipped;
    }

    private static long MapSpeechOffset(IReadOnlyList<(long Start, long End)> regions, long offset, bool isStart)
    {
        foreach (var (start, end) in regions)
        {
            var length = end - start;
            if (offset < length || (offset == length && !isStart)) return start + offset;
            offset -= length;
        }
        return regions[^1].End;
    }
}
