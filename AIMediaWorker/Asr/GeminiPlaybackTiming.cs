using System.Diagnostics;

namespace AIMediaWorker.Asr;

/// <summary>Measure wall time from the source audio packet to the first translation for that offset.</summary>
internal sealed class GeminiPlaybackTiming
{
    private readonly Queue<(long End, long Ticks)> _sent = new();
    private long _lead;
    private long _lastOffset;
    public long Lead => Interlocked.Read(ref _lead);

    public void Reset(long initialLead)
    {
        Interlocked.Exchange(ref _lead, Math.Clamp(initialLead, 100_000, 3_000_000));
        NewSession();
    }

    public void NewSession()
    {
        _sent.Clear();
        _lastOffset = 0;
    }

    public void Sent(long end, long ticks)
    {
        _sent.Enqueue((end, ticks));
        while (_sent.Count > 100) _sent.Dequeue();
    }

    public void Output(long? sourceEnd, long now)
    {
        if (sourceEnd is not long offset || offset <= _lastOffset) return;
        foreach (var packet in _sent)
        {
            if (packet.End < offset) continue;
            if (packet.End - offset >= 100_000) return;
            _lastOffset = offset;
            var elapsed = Stopwatch.GetElapsedTime(packet.Ticks, now).TotalMicroseconds;
            if (elapsed is < 0 or > 8_000_000) return;
            var target = Math.Clamp((long)elapsed + 150_000, 600_000, 3_000_000);
            Interlocked.Exchange(ref _lead, (Lead * 3 + target) / 4);
            return;
        }
    }
}
