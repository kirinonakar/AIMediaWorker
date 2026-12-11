using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

public sealed record LiveCaptionUpdate(
    string DisplayText,
    string CommittedText,
    string CommittedDelta,
    string UnstableText,
    bool IsFinal,
    bool IsFlush = false)
{
    internal IReadOnlyList<AsrWord> CommittedUnits { get; init; } = [];
    internal IReadOnlyList<AsrWord> ProvisionalUnits { get; init; } = [];
}

/// <summary>
/// Turns overlapping rolling-window ASR results into one continuous transcript.
/// Timestamped words older than the holdback are committed once; the recent tail
/// remains provisional and is replaced by every new inference result.
/// </summary>
public sealed class LiveCaptionStabilizer
{
    public LiveCaptionStabilizer(long holdbackMicroseconds = 2_000_000, string? language = null)
    {
        _holdbackMicroseconds = Math.Max(0, holdbackMicroseconds);
        Language = language;
    }

    private readonly long _holdbackMicroseconds;
    private readonly List<string> _confirmed = [];
    private IReadOnlyList<AsrWord> _provisionalUnits = [];
    private long _confirmedUntilMicroseconds = -1;
    private long _newestEndMicroseconds = -1;
    private string _newestTimedText = string.Empty;
    private string _lastConfirmedTimedText = string.Empty;
    private string _previousWindowText = string.Empty;

    /// <summary>
    /// Optional ASR language hint. The text itself is still inspected so that
    /// auto-detected Japanese is rendered correctly as well.
    /// </summary>
    public string? Language { get; set; }

    public string ConfirmedText => Join(_confirmed);
    public string ProvisionalText { get; private set; } = string.Empty;
    public string DisplayText => MergeWithoutOverlap(ConfirmedText, ProvisionalText);

    public string Update(AsrEvent result) => UpdateState(result).DisplayText;

    /// <summary>
    /// Updates the rolling transcript and exposes only the text that became
    /// stable during this update. Consumers can send <see cref="LiveCaptionUpdate.CommittedDelta"/>
    /// downstream without retranslating the complete rolling hypothesis.
    /// </summary>
    public LiveCaptionUpdate UpdateState(AsrEvent result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var previouslyConfirmed = ConfirmedText;
        var segments = result.Segments ?? (result.Segment is { } segment ? new[] { segment } : Array.Empty<AsrSegment>());
        var units = CreateTimedUnits(segments);
        var committed = new List<AsrWord>();
        var isFinal = string.Equals(result.Event, "final", StringComparison.OrdinalIgnoreCase);
        var isFlush = string.Equals(result.Event, "flush", StringComparison.OrdinalIgnoreCase);

        if (units.Count > 0)
        {
            var newestUnit = units.MaxBy(unit => unit.EndMicroseconds)!;
            var newestEnd = newestUnit.EndMicroseconds;
            if (newestEnd >= _newestEndMicroseconds)
            {
                _newestEndMicroseconds = newestEnd;
                _newestTimedText = Normalize(newestUnit.Text);
            }
            var cutoff = isFinal ? long.MaxValue : Math.Max(0, newestEnd - _holdbackMicroseconds);
            foreach (var unit in units)
            {
                if (unit.EndMicroseconds <= _confirmedUntilMicroseconds || unit.EndMicroseconds > cutoff) continue;
                // Aligner boundaries can move slightly between overlapping
                // windows. Do not recommit the boundary word after such jitter.
                if (unit.EndMicroseconds <= _confirmedUntilMicroseconds + 500_000 &&
                    string.Equals(Normalize(unit.Text), _lastConfirmedTimedText, StringComparison.OrdinalIgnoreCase))
                {
                    _confirmedUntilMicroseconds = unit.EndMicroseconds;
                    continue;
                }
                var addition = AppendConfirmed(unit.Text);
                if (addition.Length > 0) committed.Add(unit with { Text = addition });
                _confirmedUntilMicroseconds = unit.EndMicroseconds;
                _lastConfirmedTimedText = Normalize(unit.Text);
            }

            _provisionalUnits = units.Where(unit => unit.EndMicroseconds > _confirmedUntilMicroseconds).ToArray();
            ProvisionalText = Join(_provisionalUnits.Select(unit => unit.Text));
            if (isFinal || isFlush)
            {
                committed.AddRange(CommitTimedTail());
                _confirmedUntilMicroseconds = Math.Max(_confirmedUntilMicroseconds, newestEnd);
                _lastConfirmedTimedText = Normalize(newestUnit.Text);
                if (isFlush) _previousWindowText = string.Empty;
            }
        }
        else
        {
            var text = result.Text ?? result.Segment?.Text ?? string.Empty;
            if ((isFinal || isFlush) && string.IsNullOrWhiteSpace(text))
                return CommitProvisional(isFinal, isFlush);
            UpdateFromText(text, isFinal, isFlush);
        }

        var confirmed = ConfirmedText;
        var delta = GetAppendedText(previouslyConfirmed, confirmed);
        return new LiveCaptionUpdate(DisplayText, confirmed, delta, ProvisionalText, isFinal, isFlush)
        {
            CommittedUnits = committed,
            ProvisionalUnits = _provisionalUnits
        };
    }

    /// <summary>
    /// Commits the provisional tail without ending the stream. Live translation
    /// uses this after a pause so the last sentence is translated while the
    /// recognizer is still running; only the stream's final event closes the
    /// translation channel.
    /// </summary>
    public LiveCaptionUpdate Flush()
        => CommitProvisional(isFinal: false, isFlush: true);

    private LiveCaptionUpdate CommitProvisional(bool isFinal, bool isFlush)
    {
        var previouslyConfirmed = ConfirmedText;
        var committed = CommitTimedTail();
        _previousWindowText = string.Empty;
        if (_newestEndMicroseconds >= 0)
        {
            _confirmedUntilMicroseconds = Math.Max(_confirmedUntilMicroseconds, _newestEndMicroseconds);
            if (_newestTimedText.Length > 0) _lastConfirmedTimedText = _newestTimedText;
        }

        var confirmed = ConfirmedText;
        return new LiveCaptionUpdate(confirmed, confirmed,
            GetAppendedText(previouslyConfirmed, confirmed), string.Empty, isFinal, isFlush)
            { CommittedUnits = committed };
    }

    private IReadOnlyList<AsrWord> CommitTimedTail()
    {
        var tail = ProvisionalText;
        var addition = AppendConfirmed(tail);
        var units = _provisionalUnits;
        _provisionalUnits = [];
        ProvisionalText = string.Empty;
        // An overlapping prefix may have been removed when committing the tail.
        if (addition.Length == 0 || units.Count == 0) return [];
        if (addition == tail) return units;
        var remaining = addition.Length;
        var index = units.Count;
        while (index > 0 && remaining > 0)
        {
            remaining -= units[--index].Text.Length;
            while (remaining > 0 && char.IsWhiteSpace(addition[remaining - 1])) remaining--;
        }
        var result = units.Skip(index).ToArray();
        if (remaining < 0) result[0] = result[0] with { Text = result[0].Text[(-remaining)..] };
        return result;
    }

    public void Reset()
    {
        _confirmed.Clear();
        _provisionalUnits = [];
        _confirmedUntilMicroseconds = -1;
        _newestEndMicroseconds = -1;
        _newestTimedText = string.Empty;
        _lastConfirmedTimedText = string.Empty;
        _previousWindowText = string.Empty;
        ProvisionalText = string.Empty;
    }

    private void UpdateFromText(string text, bool isFinal, bool isFlush)
    {
        var current = Normalize(text);
        if (current.Length == 0) return;
        if (_previousWindowText.Length > 0)
        {
            var overlap = FindBestSuffixPrefixOverlap(_previousWindowText, current);
            if (overlap.OldStart > 0)
                AppendConfirmed(_previousWindowText[..overlap.OldStart]);
        }

        _provisionalUnits = [];
        ProvisionalText = current;
        _previousWindowText = current;
        if (isFinal || isFlush)
        {
            AppendConfirmed(current);
            ProvisionalText = string.Empty;
            if (isFlush) _previousWindowText = string.Empty;
        }
    }

    private string AppendConfirmed(string text)
    {
        var normalized = Normalize(text);
        if (normalized.Length == 0) return string.Empty;
        var existing = Join(_confirmed);
        var overlap = FindBestSuffixPrefixOverlap(existing, normalized);
        var addition = overlap.NewLength > 0 ? normalized[overlap.NewLength..].Trim() : normalized;
        if (addition.Length > 0) _confirmed.Add(addition);
        return addition;
    }

    private static string GetAppendedText(string previous, string current)
    {
        if (current.Length == 0 || string.Equals(previous, current, StringComparison.Ordinal)) return string.Empty;
        if (previous.Length == 0) return current;
        if (current.StartsWith(previous, StringComparison.Ordinal)) return current[previous.Length..].TrimStart();

        // This is only a defensive fallback for a fuzzy boundary correction.
        // Confirmed text is append-only under normal operation.
        var overlap = FindBestSuffixPrefixOverlap(previous, current);
        return overlap.NewLength > 0 ? current[overlap.NewLength..].TrimStart() : current;
    }

    private IReadOnlyList<AsrWord> CreateTimedUnits(IReadOnlyList<AsrSegment> segments)
    {
        var units = new List<AsrWord>();
        foreach (var segment in segments.OrderBy(segment => segment.StartMicroseconds))
        {
            if (segment.Words is { Count: > 0 })
            {
                // The aligner may return sub-word tokens. Reconstruct display
                // units with the first and last word timestamps. This preserves the
                // ASR's Korean word spaces and prevents Japanese tokens from
                // turning into "こ ん に ち は".
                var sourceUnits = CreateSourceTimedUnits(segment);
                if (sourceUnits is not null)
                {
                    units.AddRange(sourceUnits);
                    continue;
                }
            }
            AddSourceUnit(units, segment.Text, segment.StartMicroseconds, segment.EndMicroseconds);
        }
        return units;
    }

    private static (int OldStart, int NewLength) FindBestSuffixPrefixOverlap(string oldText, string newText)
    {
        if (string.IsNullOrWhiteSpace(oldText) || string.IsNullOrWhiteSpace(newText)) return (0, 0);
        var maximum = Math.Min(oldText.Length, newText.Length);
        var bestLength = 0;
        var bestOldStart = 0;
        var bestScore = 0d;
        for (var length = 4; length <= maximum; length++)
        {
            var oldPart = oldText[^length..];
            var newPart = newText[..length];
            var score = Similarity(oldPart, newPart);
            if (score < 0.72 || score < bestScore) continue;
            bestScore = score;
            bestLength = length;
            bestOldStart = oldText.Length - length;
        }
        return (bestOldStart, bestLength);
    }

    private static double Similarity(string first, string second)
    {
        var a = NormalizeForComparison(first);
        var b = NormalizeForComparison(second);
        if (a.Length == 0 || b.Length == 0) return 0;
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return 1d - (double)previous[^1] / Math.Max(a.Length, b.Length);
    }

    private string MergeWithoutOverlap(string confirmed, string provisional)
    {
        if (confirmed.Length == 0) return provisional;
        if (provisional.Length == 0) return confirmed;
        var overlap = FindBestSuffixPrefixOverlap(confirmed, provisional);
        var tail = overlap.NewLength > 0 ? provisional[overlap.NewLength..].Trim() : provisional;
        return tail.Length == 0 ? confirmed : Join(new[] { confirmed, tail });
    }

    private static string Normalize(string text) => SubtitleTextFlow.CollapseWhitespace(text);

    private static string NormalizeForComparison(string text) =>
        new(text.Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)).Select(char.ToLowerInvariant).ToArray());

    // Keeping the source's own character flow avoids the "こんにちは 世界" and
    // "2024 年" spaces that joining rolling ASR windows would otherwise add.
    private static string Join(IEnumerable<string> values) => SubtitleTextFlow.Join(values);

    private static bool IsNoSpaceCjk(char character) =>
        character is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff';

    private IReadOnlyList<AsrWord>? CreateSourceTimedUnits(AsrSegment segment)
    {
        var source = segment.Text.Trim();
        var words = segment.Words?
            .Where(word => !string.IsNullOrWhiteSpace(word.Text))
            .ToArray();
        if (source.Length == 0 || words is not { Length: > 0 }) return null;

        var starts = new int[words.Length];
        var cursor = 0;
        for (var index = 0; index < words.Length; index++)
        {
            var token = words[index].Text.Trim();
            var start = FindToken(source, token, cursor);
            if (token.Length == 0 || start < 0) return null;
            starts[index] = start;
            cursor = start + token.Length;
        }

        var result = new List<AsrWord>();
        if (!source.Any(char.IsWhiteSpace) && source.Any(IsNoSpaceCjk))
        {
            // Japanese (and other unspaced CJK) must retain the source's exact
            // character flow, but it still needs multiple timed units. Treating
            // the complete sentence as one unit keeps its end inside the
            // holdback window forever during rolling recognition, so no stable
            // delta reaches live translation until the stream is stopped.
            for (var index = 0; index < words.Length; index++)
            {
                var start = index == 0 ? 0 : starts[index];
                var end = index + 1 < words.Length ? starts[index + 1] : source.Length;
                AddSourceUnit(result, source[start..end], words[index].StartMicroseconds, words[index].EndMicroseconds);
            }
            return result.Count == 0 ? null : result;
        }

        // Keep punctuation that the aligner does not expose as a word (for
        // example an opening Japanese quote) in the rendered transcript.
        var groupStart = 0;
        var groupWord = 0;
        for (var index = 1; index < words.Length; index++)
        {
            var gap = source[starts[index - 1]..starts[index]];
            if (!gap.Any(char.IsWhiteSpace)) continue;

            AddSourceUnit(result, source[groupStart..starts[index]], words[groupWord].StartMicroseconds, words[index - 1].EndMicroseconds);
            groupStart = starts[index];
            groupWord = index;
        }

        AddSourceUnit(result, source[groupStart..], words[groupWord].StartMicroseconds, words[^1].EndMicroseconds);
        return result.Count == 0 ? null : result;
    }

    private static void AddSourceUnit(List<AsrWord> result, string text, long startMicroseconds, long endMicroseconds)
    {
        var normalized = Normalize(text);
        if (normalized.Length > 0) result.Add(new AsrWord { StartMicroseconds = startMicroseconds, EndMicroseconds = endMicroseconds, Text = normalized });
    }

    private static int FindToken(string source, string token, int start)
    {
        var direct = source.IndexOf(token, Math.Clamp(start, 0, source.Length), StringComparison.OrdinalIgnoreCase);
        if (direct >= 0) return direct;

        for (var candidate = Math.Clamp(start, 0, source.Length); candidate < source.Length; candidate++)
        {
            var sourceIndex = candidate;
            var tokenIndex = 0;
            while (sourceIndex < source.Length && tokenIndex < token.Length)
            {
                if (char.IsWhiteSpace(source[sourceIndex])) { sourceIndex++; continue; }
                if (char.ToUpperInvariant(source[sourceIndex]) != char.ToUpperInvariant(token[tokenIndex])) break;
                sourceIndex++;
                tokenIndex++;
            }

            if (tokenIndex == token.Length) return candidate;
        }

        return -1;
    }
}
