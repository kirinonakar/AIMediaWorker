using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>Retains the timestamps of the committed words, independent of the rolling draft.</summary>
internal sealed class CrispAsrSentenceBuffer
{
    private const int MaximumOpenCharacters = 240;
    private long _end;
    private int _sentenceId;

    public string Text { get; private set; } = string.Empty;
    public long? Start { get; private set; }
    public int NextId => _sentenceId + 1;

    public IEnumerable<TranslationItem> Append(LiveCaptionUpdate update, long fallbackEnd)
    {
        if (update.CommittedUnits.Count == 0)
        {
            if (update.CommittedDelta.Length > 0)
                foreach (var item in AppendUnit(update.CommittedDelta, null, fallbackEnd)) yield return item;
        }
        else
        {
            foreach (var unit in update.CommittedUnits)
                foreach (var item in AppendUnit(unit.Text, unit.StartMicroseconds, unit.EndMicroseconds))
                    yield return item;
        }
        if ((update.IsFinal || update.IsFlush) && Text.Length > 0) yield return Take(Text.Length, _end);
    }

    private IEnumerable<TranslationItem> AppendUnit(string text, long? start, long end)
    {
        if (Text.Length == 0) Start = start;
        Text = SubtitleTextFlow.Append(Text, text);
        _end = end;
        int length;
        while ((length = SentenceLength()) > 0)
        {
            // Only interpolate if a single timed unit (e.g. segment fallback)
            // contains multiple sentences with no individual word boundaries.
            var boundary = end;
            if (start is { } first && length < Text.Length && text.Length > 0)
            {
                var remaining = Math.Min(text.Length, Text.Length - length);
                boundary -= (end - first) * remaining / text.Length;
            }
            yield return Take(length, boundary);
        }
    }

    private TranslationItem Take(int length, long end)
    {
        var item = new TranslationItem(Text[..length].Trim(), Start, end, ++_sentenceId);
        Text = Text[length..].TrimStart();
        Start = Text.Length > 0 ? end : null;
        return item;
    }

    private int SentenceLength()
    {
        for (var index = 0; index < Text.Length; index++)
        {
            if (!SubtitlePunctuation.IsSentenceTerminator(Text, index)) continue;
            var end = index + 1;
            while (end < Text.Length && SubtitlePunctuation.IsClosingCharacter(Text[end])) end++;
            return end;
        }
        if (Text.Length < MaximumOpenCharacters) return 0;
        var split = Text.LastIndexOfAny([' ', ',', '，', '、']);
        return split < Text.Length / 2 ? Text.Length : split;
    }
}
