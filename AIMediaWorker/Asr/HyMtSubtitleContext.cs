using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Bounded source history owned by one file, independent of the shared chat session.</summary>
internal sealed class HyMtSubtitleContext
{
    private readonly Queue<(long End, string Text)> _previous = new();
    private long _lastStart = -1;

    internal string? Advance(SubtitleCue cue)
    {
        if (cue.StartMicroseconds < _lastStart) _previous.Clear();
        _lastStart = cue.StartMicroseconds;
        while (_previous.TryPeek(out var first) && cue.StartMicroseconds - first.End > 12_000_000)
            _previous.Dequeue();
        var context = _previous.Count == 0 || cue.Text.Length > 400 ? null :
            string.Join("\n", _previous.Select(item => item.Text));
        var text = cue.Text.Trim();
        if (text.Length is > 0 and <= 120)
        {
            _previous.Enqueue((cue.EndMicroseconds, text));
            if (_previous.Count > 3) _previous.Dequeue();
        }
        return context;
    }

    internal static Dictionary<Guid, string?> Build(IEnumerable<SubtitleCue> timeline)
    {
        var history = new HyMtSubtitleContext();
        var contexts = new Dictionary<Guid, string?>();
        foreach (var cue in timeline.OrderBy(cue => cue.StartMicroseconds).ThenBy(cue => cue.EndMicroseconds))
            contexts[cue.Id] = history.Advance(cue);
        return contexts;
    }
}
