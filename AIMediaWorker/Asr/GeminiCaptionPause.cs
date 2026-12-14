using System.Runtime.InteropServices;

namespace AIMediaWorker.Asr;

/// <summary>Flush once per pause, whether the render device sends silent PCM or no packets.</summary>
internal sealed class GeminiCaptionPause
{
    private long? _lastSound;
    private long _voiceEnd = -1;

    // Server VAD can detect the end of speech even when background music continues.
    public void OnVoiceActivity(bool started, long nowMilliseconds) =>
        Interlocked.Exchange(ref _voiceEnd, started ? -1 : nowMilliseconds);

    public bool Observe(ReadOnlySpan<byte> audio, long nowMilliseconds)
    {
        foreach (var sample in MemoryMarshal.Cast<byte, short>(audio))
        {
            if (sample is > 64 or < -64)
            {
                _lastSound = nowMilliseconds;
                break;
            }
        }

        var end = Volatile.Read(ref _voiceEnd);
        var voiceEnded = end >= 0 && nowMilliseconds - end >= 700 &&
            Interlocked.CompareExchange(ref _voiceEnd, -1, end) == end;
        if (_lastSound is not long last || (!voiceEnded && nowMilliseconds - last < 700)) return false;
        Interlocked.CompareExchange(ref _voiceEnd, -1, end);
        _lastSound = null;
        return true;
    }
}
