using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Converts the timestamped ASR output into readable subtitle cues. CrispASR can
/// return a whole sentence group as one segment, so the application must apply
/// the user's subtitle segmentation settings after transcription.
/// </summary>
public static class AsrSubtitleSegmenter
{
    private const string OpeningPunctuation = "([{<「『【《（〔〈［｛";
    private const string JapaneseNonStarters = "ぁぃぅぇぉっゃゅょゎゕゖァィゥェォッャュョヮヵヶーゝゞヽヾ々〻\u3099\u309a";
    private const int MaximumShortJapaneseWordCharacters = 8;
    // Native transcription/forced alignment runs in audio windows of at most 30 seconds.
    private const long MaximumPrefixAlignmentGapMicroseconds = 30_000_000;

    public static IReadOnlyList<AsrSegment> Segment(
        IReadOnlyList<AsrSegment> segments,
        AsrSegmentationOptions? options)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (options is null) return segments.ToArray();

        var normalized = Normalize(options);
        var result = new List<AsrSegment>(segments.Count);
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment.Text)) continue;

            var words = segment.Words?
                .Where(word => !string.IsNullOrWhiteSpace(word.Text))
                .ToArray();
            if (words is { Length: > 0 })
                result.AddRange(SegmentWords(segment, words, normalized));
            else
                result.AddRange(SegmentText(segment, normalized));
        }

        return MergeDanglingSegments(result, normalized);
    }

    private static IReadOnlyList<AsrSegment> MergeDanglingSegments(
        IReadOnlyList<AsrSegment> segments, NormalizedOptions options)
    {
        if (segments.Count < 2) return segments;

        var result = new List<AsrSegment>(segments.Count);
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            // A single kana can be the start of the following word (こ / の先),
            // so resolve that direction before considering a backward tail join.
            if (index + 1 < segments.Count && IsJapanesePrefixFragment(segment, segments[index + 1], options))
                segment = JoinPrefixSegments(segment, segments[++index], options);

            if (result.Count > 0 &&
                (TryRebalanceJapaneseCues(result[^1], segment, options, out var left, out var right) ||
                 TryRepairJapaneseClause(result[^1], segment, options, out left, out right)))
            {
                result[^1] = left;
                if (right is not null) result.Add(right);
                continue;
            }

            if (result.Count == 0 ||
                (!IsDanglingSegmentText(segment.Text) && !IsJapaneseContinuationFragment(result[^1], segment, options)))
            {
                result.Add(segment);
                continue;
            }

            result[^1] = JoinSegments(result[^1], segment);
        }

        return result;
    }

    private static bool TryRebalanceJapaneseCues(AsrSegment previous, AsrSegment next, NormalizedOptions options,
        out AsrSegment left, out AsrSegment? right)
    {
        left = previous;
        right = next;
        var text = previous.Text;
        if (text.Length == 0 || next.Text.Length == 0 || !HasUnfinishedJapaneseText(text) ||
            next.StartMicroseconds < previous.StartMicroseconds ||
            next.StartMicroseconds - previous.EndMicroseconds > Math.Max(options.MinimumCueMicroseconds, options.SilenceSplitMicroseconds))
            return false;

        if (SubtitlePunctuation.IsShortJapaneseLead(text) && IsNoSpaceCjk(next.Text[0]) &&
            CanJoinJapaneseFragments(previous, next, options, false))
        {
            left = JoinSegments(previous, next);
            right = null;
            return true;
        }

        // A hard cut can leave only the last few kana in the second cue.
        // Move the whole clause, keeping the original word times on both sides.
        var insideWord = SubtitlePunctuation.IsKatakana(text[^1]) && SubtitlePunctuation.IsKatakana(next.Text[0]);
        if (!insideWord && text.Length <= next.Text.Length) return false;
        for (var i = text.Length - 2; i >= 5; i--)
        {
            if (text[i] is not ('、' or '，' or '､') || char.IsWhiteSpace(text[i + 1])) continue;
            if (!insideWord && Math.Abs(i + 1 - (text.Length - i - 1 + next.Text.Length)) >= text.Length - next.Text.Length)
                continue;
            if (TryMoveSuffix(previous, next, i + 1, options, out left, out right)) return true;
        }

        if (!insideWord) return false;
        var start = text.Length;
        while (start > 0 && SubtitlePunctuation.IsKatakana(text[start - 1])) start--;
        return start > 0 && TryMoveSuffix(previous, next, start, options, out left, out right);
    }

    private static bool TryMoveSuffix(AsrSegment previous, AsrSegment next, int offset, NormalizedOptions options,
        out AsrSegment left, out AsrSegment? right)
    {
        (left, var suffix) = SplitClause(previous, offset);
        right = next;
        if (suffix is null || left.EndMicroseconds - left.StartMicroseconds < options.MinimumCueMicroseconds ||
            !CanJoinJapaneseFragments(suffix, next, options, false)) return false;
        right = JoinSegments(suffix, next);
        return true;
    }

    // Native chunks and hard duration limits can strand して、 at the
    // beginning of a longer cue. Prefer the comma, then the start of the noun.
    private static bool TryRepairJapaneseClause(AsrSegment previous, AsrSegment next, NormalizedOptions options,
        out AsrSegment left, out AsrSegment? right)
    {
        left = previous;
        right = next;
        var comma = next.Text.AsSpan().IndexOfAny(SubtitlePunctuation.CommaCharacters);
        if (comma < 1 || !SubtitlePunctuation.IsJapaneseClauseEnding(next.Text.AsSpan(0, comma)) ||
            previous.Text.Length == 0 || previous.Text[^1] is < '\u3400' or > '\u9fff' ||
            next.StartMicroseconds < previous.StartMicroseconds ||
            next.StartMicroseconds - previous.EndMicroseconds > Math.Max(options.MinimumCueMicroseconds, options.SilenceSplitMicroseconds))
            return false;

        var (ending, rest) = SplitClause(next, comma + 1);
        if (CountCharacters(previous.Text) + CountCharacters(ending.Text) <= options.MaximumCharacters &&
            Math.Max(previous.EndMicroseconds, ending.EndMicroseconds) - previous.StartMicroseconds <= SentenceCompletionMicroseconds(options))
        {
            left = JoinSegments(previous, ending);
            right = rest;
            return true;
        }

        var start = previous.Text.Length;
        while (start > 0 && previous.Text[start - 1] is >= '\u3400' and <= '\u9fff') start--;
        if (start == 0 || previous.Text.Length - start + CountCharacters(next.Text) > options.MaximumCharacters) return false;
        var (body, noun) = SplitClause(previous, start);
        if (noun is null || next.EndMicroseconds - noun.StartMicroseconds > options.MaximumCueMicroseconds ||
            body.EndMicroseconds - body.StartMicroseconds < options.MinimumCueMicroseconds) return false;
        left = body;
        right = JoinSegments(noun, next);
        return true;
    }

    private static (AsrSegment, AsrSegment?) SplitClause(AsrSegment cue, int offset)
    {
        if (offset == cue.Text.Length) return (cue, null);
        var duration = cue.EndMicroseconds - cue.StartMicroseconds;
        var boundary = cue.StartMicroseconds + duration * offset / cue.Text.Length;
        var left = cue with { Text = cue.Text[..offset], EndMicroseconds = boundary, Words = null };
        var right = cue with { Text = cue.Text[offset..], StartMicroseconds = boundary, Words = null };
        if (cue.Words is not { Count: > 0 } words || TryAttachSourceText(cue.Text, words) is not { } parts)
            return (left, right);

        var position = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var end = position + parts[i].Length;
            if (end == offset && i + 1 < words.Count)
                return (left with { EndMicroseconds = words[i].EndMicroseconds, Words = words.Take(i + 1).ToArray() },
                    right with { StartMicroseconds = words[i + 1].StartMicroseconds, Words = words.Skip(i + 1).ToArray() });
            if (end > offset)
            {
                var word = words[i];
                var cut = offset - position;
                boundary = word.StartMicroseconds + (word.EndMicroseconds - word.StartMicroseconds) * cut / parts[i].Length;
                var first = word with { Text = parts[i][..cut], EndMicroseconds = boundary };
                var last = word with { Text = parts[i][cut..], StartMicroseconds = boundary };
                return (left with { EndMicroseconds = boundary, Words = words.Take(i).Append(first).ToArray() },
                    right with { StartMicroseconds = boundary, Words = words.Skip(i + 1).Prepend(last).ToArray() });
            }
            position = end;
        }
        return (left, right);
    }

    internal static bool HasUnfinishedJapaneseText(string text) =>
        LiveCaptionDisplaySegmenter.IsJapaneseText(null, text) && !IsSentenceBoundary(text);

    internal static bool IsJapanesePrefixFragmentText(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 1 && IsHiragana(trimmed[0]) && !JapaneseNonStarters.Contains(trimmed[0]);
    }

    private static bool IsJapanesePrefixFragment(AsrSegment previous, AsrSegment next, NormalizedOptions options)
    {
        if (!IsJapanesePrefixFragmentText(previous.Text)) return false;
        var nextText = next.Text.TrimStart();
        if (nextText.Length == 0 || !IsHiragana(nextText[0])) return false;
        if (CanJoinJapaneseFragments(previous, next, options, isTeFormTail: false)) return true;

        // A brief こ before の… is a broken この, even when the aligner places
        // the first kana several seconds early. Judge the following speech's
        // duration separately from that gap. JoinPrefixSegments repairs the
        // displaced prefix time instead of displaying the sentence across it.
        return IsJapaneseDemonstrativePrefix(previous.Text.Trim()[0], nextText) &&
               previous.EndMicroseconds - previous.StartMicroseconds <= options.MinimumCueMicroseconds &&
               next.StartMicroseconds >= previous.StartMicroseconds &&
               next.StartMicroseconds - previous.EndMicroseconds <= MaximumPrefixAlignmentGapMicroseconds &&
               next.EndMicroseconds - next.StartMicroseconds <= SentenceCompletionMicroseconds(options) &&
               CountCharacters(AppendText(previous.Text, next.Text)) <= options.MaximumCharacters;
    }

    private static bool IsJapaneseDemonstrativePrefix(char prefix, string next) =>
        (prefix is 'こ' or 'そ' or 'あ' or 'ど') &&
        (next[0] is 'の' or 'れ' ||
         ((prefix is 'こ' or 'そ' or 'ど') && next[0] == 'こ') ||
         next.StartsWith("ちら", StringComparison.Ordinal) ||
         next.StartsWith("んな", StringComparison.Ordinal) ||
         next.StartsWith("っち", StringComparison.Ordinal));

    private static AsrSegment JoinPrefixSegments(AsrSegment previous, AsrSegment next, NormalizedOptions options)
    {
        var gap = next.StartMicroseconds - previous.EndMicroseconds;
        if (gap > Math.Max(options.SilenceSplitMicroseconds, options.MinimumCueMicroseconds))
        {
            // Only the long-gap demonstrative repair reaches this branch. Its
            // isolated kana is a timing outlier, not evidence of an early cue.
            // Estimate its position immediately before the following speech.
            var duration = Math.Clamp(previous.EndMicroseconds - previous.StartMicroseconds, 1, options.MinimumCueMicroseconds);
            var end = next.StartMicroseconds;
            var start = Math.Max(0, end - duration);
            previous = previous with
            {
                StartMicroseconds = start,
                EndMicroseconds = end,
                Words = previous.Words?.Select(word => word with
                {
                    StartMicroseconds = Math.Clamp(start + (word.StartMicroseconds - previous.StartMicroseconds), start, end - 1),
                    EndMicroseconds = Math.Clamp(start + (word.EndMicroseconds - previous.StartMicroseconds), start + 1, end)
                }).ToArray()
            };
        }
        return JoinSegments(previous, next);
    }

    private static AsrSegment JoinSegments(AsrSegment previous, AsrSegment next) => new()
    {
        StartMicroseconds = previous.StartMicroseconds,
        EndMicroseconds = Math.Max(previous.EndMicroseconds, next.EndMicroseconds),
        Text = AppendText(previous.Text, next.Text),
        Confidence = CombineConfidence(previous, next),
        Words = CombineWords(previous, next)
    };

    private static bool IsJapaneseContinuationFragment(
        AsrSegment previous, AsrSegment next, NormalizedOptions options)
    {
        // Native ASR segments can end inside an inflection, e.g. 悪くな / って / る。
        // Only repair short kana tails of an unfinished, nearby Japanese cue.
        if (!HasUnfinishedJapaneseText(previous.Text)) return false;
        var previousText = previous.Text.TrimEnd();
        if (previousText.Length == 0 || !IsNoSpaceCjk(previousText[^1])) return false;

        var kanaCount = 0;
        foreach (var character in next.Text)
        {
            if (char.IsWhiteSpace(character) || char.IsPunctuation(character)) continue;
            if (!IsHiragana(character) && !JapaneseNonStarters.Contains(character)) return false;
            if (++kanaCount > 3) return false;
        }
        if (kanaCount == 0) return false;

        var tail = string.Concat(next.Text.Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)));
        var isTeFormTail = (previousText[^1] is 'て' or 'で') &&
            (tail is "る" or "いる" or "た" or "いた" or "ます" or "います" or "ない" or "いない");
        // A brief sentence-final kana tail can be any inflection or adjective
        // ending, not just a te-form (e.g. い / い。 or わから / ない。).
        var isShortFinalTail = IsSentenceBoundary(next.Text) &&
            next.EndMicroseconds - next.StartMicroseconds <= options.MinimumCueMicroseconds;
        return CanJoinJapaneseFragments(previous, next, options, isTeFormTail, isShortFinalTail);
    }

    private static bool CanJoinJapaneseFragments(
        AsrSegment previous, AsrSegment next, NormalizedOptions options, bool isTeFormTail, bool isShortFinalTail = false)
    {
        var text = AppendText(previous.Text, next.Text);
        var characterCount = CountCharacters(text);
        var maximumGap = Math.Max(options.SilenceSplitMicroseconds, options.MinimumCueMicroseconds);
        var maximumDuration = options.MaximumCueMicroseconds;
        if (isTeFormTail || isShortFinalTail)
        {
            // Tolerate alignment gaps within one cue. A short final kana tail
            // may overrun the time budget by at most the minimum cue duration;
            // text length still has to fit the configured character limit.
            maximumGap = Math.Max(maximumGap, options.MaximumCueMicroseconds);
            if (isShortFinalTail || (characterCount <= MaximumShortJapaneseWordCharacters &&
                !text.Any(character => char.IsWhiteSpace(character) || SubtitlePunctuation.IsComma(character))))
                maximumDuration = SentenceCompletionMicroseconds(options);
        }
        return next.StartMicroseconds >= previous.StartMicroseconds &&
               next.StartMicroseconds - previous.EndMicroseconds <= maximumGap &&
               Math.Max(previous.EndMicroseconds, next.EndMicroseconds) - previous.StartMicroseconds <= maximumDuration &&
               characterCount <= options.MaximumCharacters;
    }

    private static long SentenceCompletionMicroseconds(NormalizedOptions options) =>
        options.MaximumCueMicroseconds > long.MaxValue - options.MinimumCueMicroseconds
            ? long.MaxValue : options.MaximumCueMicroseconds + options.MinimumCueMicroseconds;

    private static bool IsDanglingSegmentText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return false;

        var hasNonPunctuation = false;
        foreach (var character in trimmed)
        {
            if (char.IsWhiteSpace(character) || char.IsPunctuation(character) || char.IsSymbol(character)) continue;
            if (!JapaneseNonStarters.Contains(character)) return false;
            hasNonPunctuation = true;
        }

        return hasNonPunctuation || trimmed.All(character =>
            char.IsWhiteSpace(character) || char.IsPunctuation(character) || char.IsSymbol(character));
    }

    private static double? CombineConfidence(AsrSegment first, AsrSegment second)
    {
        if (first.Confidence is null) return second.Confidence;
        if (second.Confidence is null) return first.Confidence;

        var firstDuration = Math.Max(1L, first.EndMicroseconds - first.StartMicroseconds);
        var secondDuration = Math.Max(1L, second.EndMicroseconds - second.StartMicroseconds);
        return (first.Confidence.Value * firstDuration + second.Confidence.Value * secondDuration) /
               (firstDuration + secondDuration);
    }

    private static IReadOnlyList<AsrWord>? CombineWords(AsrSegment first, AsrSegment second)
    {
        if (first.Words is null && second.Words is null) return null;
        // Keep alignment coverage for both sides when only one was aligned;
        // otherwise re-segmentation would assign the missing text the next
        // word's timestamp and could undo a prefix timing correction.
        return WordsOrSegment(first).Concat(WordsOrSegment(second)).ToArray();
    }

    private static IReadOnlyList<AsrWord> WordsOrSegment(AsrSegment segment) =>
        segment.Words is { Count: > 0 } words ? words :
        new[] { new AsrWord { Text = segment.Text, StartMicroseconds = segment.StartMicroseconds, EndMicroseconds = segment.EndMicroseconds } };

    private static IReadOnlyList<AsrSegment> SegmentWords(
        AsrSegment source,
        IReadOnlyList<AsrWord> words,
        NormalizedOptions options)
    {
        var sourceTexts = TryAttachSourceText(source.Text, words);
        // If alignment tokens cannot be mapped, keep the transcript (including
        // its spacing) rather than reconstructing text from tokenizer fragments.
        if (sourceTexts is null)
            return SegmentText(source, options);

        var tokens = new List<WordToken>(words.Count);
        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            var text = sourceTexts[index];
            if (text.Length == 0) continue;

            var start = Math.Max(source.StartMicroseconds, word.StartMicroseconds);
            var end = Math.Max(start + 1, word.EndMicroseconds);
            tokens.Add(new WordToken(text, start, end, word));
        }

        if (tokens.Count == 0) return SegmentText(source, options);

        var japanese = source.Text.AsSpan().IndexOfAnyInRange('\u3041', '\u30fa') >= 0;
        var result = new List<AsrSegment>();
        var startIndex = 0;
        var characters = 0;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            var count = CountCharacters(token.Text);
            var duration = token.EndMicroseconds - tokens[startIndex].StartMicroseconds;
            if (index > startIndex)
            {
                var previous = tokens[index - 1];
                var currentDuration = previous.EndMicroseconds - tokens[startIndex].StartMicroseconds;
                var atLimit = duration > options.MaximumCueMicroseconds ||
                              currentDuration >= options.MaximumCueMicroseconds ||
                              characters + count > options.MaximumCharacters;
                var canSplit = currentDuration >= options.MinimumCueMicroseconds;
                var pause = token.StartMicroseconds - previous.EndMicroseconds >= options.SilenceSplitMicroseconds;
                var tooFast = index > startIndex + 1 && duration > 0 &&
                              (characters + count) / (duration / 1_000_000d) > options.MaximumCharactersPerSecond;
                // Individual kana often belong to the previous inflection, even across
                // noisy alignment gaps. A final particle followed by a pause is stronger.
                var continuation = IsJapaneseContinuationBoundary(previous.Text, token.Text);
                var sentencePause = pause && IsFinalParticle(previous.Text[^1]) &&
                                    !IsLikelyContinuation(token.Text[0]);
                if (atLimit || canSplit && (sentencePause || !continuation && (pause || tooFast)))
                {
                    var split = japanese && atLimit && !pause
                        ? FindTimedBreak(tokens, startIndex, index, characters, options) : index;
                    AddCue(result, source, tokens.GetRange(startIndex, split - startIndex));
                    // Re-evaluate the retained suffix with its own time and character budget.
                    startIndex = split;
                    characters = 0;
                    index = split - 1;
                    continue;
                }
            }

            characters += count;
            if (IsSentenceBoundary(token.Text))
            {
                AddCue(result, source, tokens.GetRange(startIndex, index - startIndex + 1));
                startIndex = index + 1;
                characters = 0;
            }
        }

        if (startIndex < tokens.Count) AddCue(result, source, tokens.GetRange(startIndex, tokens.Count - startIndex));
        return result;
    }

    private static bool IsFinalParticle(char c) => c is 'ね' or 'よ' or 'わ';

    private static bool IsParticle(char c) => c is 'は' or 'が' or 'を' or 'に' or 'で' or 'と' or 'も' or 'へ' or 'の';

    private static bool IsLikelyContinuation(char c) =>
        IsParticle(c) || JapaneseNonStarters.Contains(c) || c is 'た' or 'て' or 'だ' or 'な' or 'る';

    private static bool HasShortFinalTail(IReadOnlyList<WordToken> tokens, int limit, int characters,
        long startTime, NormalizedOptions options)
    {
        var kana = 0;
        for (var i = limit; i < tokens.Count; i++)
        {
            var token = tokens[i];
            characters += CountCharacters(token.Text);
            if (characters > options.MaximumCharacters ||
                token.EndMicroseconds - startTime > SentenceCompletionMicroseconds(options)) return false;
            foreach (var c in token.Text)
            {
                if (char.IsPunctuation(c) || char.IsWhiteSpace(c)) continue;
                if (!IsHiragana(c) || ++kana > 3) return false;
            }
            if (IsSentenceBoundary(token.Text)) return true;
        }
        return false;
    }

    private enum BreakRank { None, ScriptChange, Particle, FinalParticle, ShortPause, Comma, Pause }

    private static int FindTimedBreak(IReadOnlyList<WordToken> tokens, int start, int limit, int characters,
        NormalizedOptions options)
    {
        // Leave brief sentence-final kana to the existing bounded completion repair.
        if (HasShortFinalTail(tokens, limit, characters, tokens[start].StartMicroseconds, options)) return limit;

        var best = limit;
        var bestRank = BreakRank.None;
        for (var i = limit; i > start; i--)
        {
            var left = tokens[i - 1];
            var right = tokens[i];
            if (left.EndMicroseconds - tokens[start].StartMicroseconds < options.MinimumCueMicroseconds) continue;
            var last = left.Text[^1];
            var first = right.Text[0];
            if (JapaneseNonStarters.Contains(first) || char.IsPunctuation(first) || OpeningPunctuation.Contains(last)) continue;

            // Prefer the latest equally good boundary. Weak script changes are
            // useful near the limit but should not produce a very short first cue.
            var gap = right.StartMicroseconds - left.EndMicroseconds;
            var startsWord = first is >= '\u3400' and <= '\u9fff' || SubtitlePunctuation.IsKatakana(first);
            var rank = BreakRank.None;
            if (last is '、' or '，' or '､')
            {
                if (i - start <= 5 && SubtitlePunctuation.IsShortJapaneseLead(
                    ComposeText(tokens.Skip(start).Take(i - start).Select(t => t.Text)))) continue;
                rank = BreakRank.Comma;
            }
            else if (gap >= options.SilenceSplitMicroseconds && IsNoSpaceCjk(last) && !IsLikelyContinuation(first))
                rank = BreakRank.Pause;
            else if (i - start >= (limit - start) / 2 && IsHiragana(last))
            {
                if (startsWord && gap >= options.SilenceSplitMicroseconds / 2) rank = BreakRank.ShortPause;
                else if (IsFinalParticle(last) && gap > 0 && !IsLikelyContinuation(first)) rank = BreakRank.FinalParticle;
                else if (startsWord) rank = IsParticle(last) || last is 'た' or 'る' ? BreakRank.Particle : BreakRank.ScriptChange;
            }
            if (rank <= bestRank) continue;
            bestRank = rank;
            best = i;
        }
        return best;
    }

    private static bool IsJapaneseContinuationBoundary(string previous, string next) =>
        previous.Length > 0 && next.Length > 0 &&
        IsNoSpaceCjk(previous[^1]) &&
        (IsHiragana(next[0]) || JapaneseNonStarters.Contains(next[0]));

    private static bool IsHiragana(char character) => character is >= '\u3041' and <= '\u3096';

    private static void AddCue(List<AsrSegment> result, AsrSegment source, IReadOnlyList<WordToken> tokens)
    {
        if (tokens.Count == 0) return;
        var text = ComposeText(tokens.Select(token => token.Text));
        if (text.Length == 0) return;

        var start = Math.Max(0, tokens[0].StartMicroseconds);
        var end = Math.Max(start + 1, tokens[^1].EndMicroseconds);
        result.Add(new AsrSegment
        {
            StartMicroseconds = start,
            EndMicroseconds = end,
            Text = text,
            Confidence = source.Confidence,
            Words = tokens.Select(token => token.Word).ToArray()
        });
    }

    private static IReadOnlyList<AsrSegment> SegmentText(AsrSegment source, NormalizedOptions options)
    {
        var text = source.Text.Trim();
        if (text.Length == 0) return [];

        var pieces = SplitSentences(text);
        var duration = Math.Max(1L, source.EndMicroseconds - source.StartMicroseconds);
        var result = new List<AsrSegment>();
        var offset = 0;
        foreach (var piece in pieces)
        {
            var pieceText = piece.Trim();
            if (pieceText.Length == 0)
            {
                offset += piece.Length;
                continue;
            }

            var pieceStart = source.StartMicroseconds + duration * offset / Math.Max(1, text.Length);
            var pieceEnd = source.StartMicroseconds + duration * (offset + piece.Length) / Math.Max(1, text.Length);
            pieceEnd = Math.Max(pieceStart + 1, pieceEnd);
            result.AddRange(SplitLongText(source, pieceText, pieceStart, pieceEnd, options));
            offset += piece.Length;
        }

        return result.Count == 0 ? [source] : result;
    }

    private static IReadOnlyList<AsrSegment> SplitLongText(
        AsrSegment source,
        string text,
        long startMicroseconds,
        long endMicroseconds,
        NormalizedOptions options)
    {
        var duration = Math.Max(1L, endMicroseconds - startMicroseconds);
        // Without alignment, splitting a sentence just over the time limit is
        // arbitrary. Use the same bounded completion allowance as kana repair.
        if (LiveCaptionDisplaySegmenter.IsJapaneseText(null, text) &&
            (IsSentenceBoundary(text) || SubtitlePunctuation.IsComma(text[^1])) &&
            CountCharacters(text) <= options.MaximumCharacters && duration <= SentenceCompletionMicroseconds(options))
            return new[] { CreateTextSegment(source, text, startMicroseconds, endMicroseconds) };

        var durationSeconds = duration / 1_000_000d;
        var partCount = Math.Max(
            1,
            Math.Max(
                (int)Math.Ceiling((double)CountCharacters(text) / options.MaximumCharacters),
                (int)Math.Ceiling(durationSeconds / options.MaximumCueSeconds)));
        if (partCount == 1)
            return new[] { CreateTextSegment(source, text, startMicroseconds, endMicroseconds) };

        var parts = new List<(string Text, int Start, int End)>();
        var cursor = 0;
        while (cursor < text.Length)
        {
            var remaining = text.Length - cursor;
            var partsLeft = Math.Max(1, partCount - parts.Count);
            var targetLength = Math.Max(1, (int)Math.Ceiling((double)remaining / partsLeft));
            var desiredEnd = Math.Min(text.Length, cursor + targetLength);
            var breakAt = FindNaturalBreak(text, cursor, desiredEnd);
            // A balanced split may fall before the first Japanese comma.
            // Prefer that clause boundary when both parts still fit.
            if (partsLeft == 2 && breakAt == desiredEnd && desiredEnd < text.Length)
            {
                var comma = text.IndexOf('、', desiredEnd);
                if (comma >= 0 && comma + 1 < text.Length &&
                    comma + 1 - cursor <= options.MaximumCharacters &&
                    duration * (comma + 1 - cursor) / text.Length <= SentenceCompletionMicroseconds(options) &&
                    duration * (text.Length - comma - 1) / text.Length >= options.MinimumCueMicroseconds)
                    breakAt = comma + 1;
            }
            if (breakAt <= cursor) breakAt = desiredEnd;
            parts.Add((text[cursor..breakAt].Trim(), cursor, breakAt));
            cursor = breakAt;
            while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
        }

        var result = new List<AsrSegment>(parts.Count);
        foreach (var part in parts)
        {
            if (part.Text.Length == 0) continue;
            var partStart = startMicroseconds + duration * part.Start / Math.Max(1, text.Length);
            var partEnd = startMicroseconds + duration * part.End / Math.Max(1, text.Length);
            result.Add(CreateTextSegment(source, part.Text, partStart, Math.Max(partStart + 1, partEnd)));
        }
        return result;
    }

    private static AsrSegment CreateTextSegment(AsrSegment source, string text, long startMicroseconds, long endMicroseconds) => new()
    {
        StartMicroseconds = Math.Max(0, startMicroseconds),
        EndMicroseconds = Math.Max(startMicroseconds + 1, endMicroseconds),
        Text = text,
        Confidence = source.Confidence
    };

    private static List<string> SplitSentences(string text)
    {
        var result = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (!IsSentenceTerminator(text[index])) continue;
            var end = index + 1;
            while (end < text.Length &&
                (SubtitlePunctuation.IsSentenceTerminator(text[end]) ||
                 SubtitlePunctuation.IsClosingCharacter(text[end]))) end++;
            result.Add(text[start..end]);
            start = end;
            index = end - 1;
        }

        if (start < text.Length) result.Add(text[start..]);
        return result.Count == 0 ? [text] : result;
    }

    private static int FindNaturalBreak(string text, int start, int desiredEnd)
    {
        if (desiredEnd >= text.Length) return text.Length;
        for (var index = desiredEnd; index > start; index--)
            if ((char.IsWhiteSpace(text[index - 1]) || ",，、;；".Contains(text[index - 1])) &&
                !SubtitlePunctuation.IsShortJapaneseLead(text.AsSpan(start, index - start)))
                return index;
        return desiredEnd;
    }

    private static string ComposeText(IEnumerable<string> values)
    {
        // Source slices already contain the exact separators between tokens.
        return string.Concat(values).Trim();
    }

    private static string AppendText(string current, string next)
    {
        current = current.TrimEnd();
        next = next.Trim();
        if (current.Length == 0) return next;
        if (next.Length == 0) return current;

        var previousCharacter = current[^1];
        var nextCharacter = next[0];
        if (IsClosingPunctuationCharacter(nextCharacter) || IsSentenceTerminator(nextCharacter) || nextCharacter is '、' or '，' or '､' or ',')
            return current + next;
        if (OpeningPunctuation.Contains(previousCharacter)) return current + next;
        if (IsNoSpaceCjk(previousCharacter) && IsNoSpaceCjk(nextCharacter)) return current + next;
        return IsWordLike(previousCharacter) && IsWordLike(nextCharacter) ? current + " " + next : current + next;
    }

    private static string[]? TryAttachSourceText(string source, IReadOnlyList<AsrWord> words)
    {
        var normalizedSource = source.Trim();
        if (normalizedSource.Length == 0) return null;

        var starts = new int[words.Count];
        var cursor = 0;
        for (var index = 0; index < words.Count; index++)
        {
            var token = words[index].Text.Trim();
            if (token.Length == 0) return null;
            var start = FindToken(normalizedSource, token, cursor);
            if (start < 0) return null;
            starts[index] = start;
            // Native word times sometimes skip the first characters after a
            // full stop (よ。妨害 aligned as よ / 害). Keep the missing prefix
            // with the next word without inventing a timestamp for it.
            if (index > 0 && start > cursor && IsNoSpaceCjk(normalizedSource[start - 1]))
            {
                var prefix = start;
                while (prefix > cursor && IsNoSpaceCjk(normalizedSource[prefix - 1])) prefix--;
                if (prefix > 0 && SubtitlePunctuation.IsSentenceTerminator(normalizedSource, prefix - 1))
                    starts[index] = prefix;
            }
            cursor = start + token.Length;
        }

        var result = new string[words.Count];
        for (var index = 0; index < words.Count; index++)
        {
            var end = index + 1 < starts.Length ? starts[index + 1] : normalizedSource.Length;
            if (end <= starts[index]) return null;
            result[index] = normalizedSource[(index == 0 ? 0 : starts[index])..end];
            if (result[index].Length == 0) result[index] = words[index].Text.Trim();
        }
        return result;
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

    private static NormalizedOptions Normalize(AsrSegmentationOptions options)
    {
        var minimumSeconds = PositiveFiniteOrDefault(options.MinimumCueSeconds, 1);
        var maximumSeconds = Math.Max(minimumSeconds, PositiveFiniteOrDefault(options.MaximumCueSeconds, 6));
        var maximumLines = Math.Max(1, options.MaximumLines);
        var targetCharacters = Math.Max(1, options.TargetCharactersPerLine);
        var silenceSeconds = PositiveFiniteOrDefault(options.SilenceSplitSeconds, 0.6);
        var maximumCharactersPerSecond = PositiveFiniteOrDefault(options.MaximumCharactersPerSecond, 20);
        return new NormalizedOptions(
            ToMicroseconds(minimumSeconds),
            ToMicroseconds(maximumSeconds),
            maximumSeconds,
            Math.Max(1, maximumLines * targetCharacters),
            ToMicroseconds(silenceSeconds),
            maximumCharactersPerSecond);
    }

    private static double PositiveFiniteOrDefault(double value, double fallback) => double.IsFinite(value) && value > 0 ? value : fallback;

    private static long ToMicroseconds(double seconds)
    {
        var microseconds = seconds * 1_000_000d;
        if (!double.IsFinite(microseconds) || microseconds >= long.MaxValue) return long.MaxValue;
        return Math.Max(1, (long)Math.Round(microseconds));
    }

    private static int CountCharacters(string text) => text.Count(character => !char.IsWhiteSpace(character));

    private static bool IsSentenceBoundary(string text) => SubtitlePunctuation.EndsSentence(text);

    private static bool IsSentenceTerminator(char character) => SubtitlePunctuation.IsSentenceTerminator(character);

    private static bool IsClosingPunctuationCharacter(char character) => SubtitlePunctuation.IsClosingCharacter(character);

    private static bool IsWordLike(char character) => char.IsLetterOrDigit(character);

    private static bool IsNoSpaceCjk(char character) =>
        character is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff';

    private readonly record struct NormalizedOptions(
        long MinimumCueMicroseconds,
        long MaximumCueMicroseconds,
        double MaximumCueSeconds,
        int MaximumCharacters,
        long SilenceSplitMicroseconds,
        double MaximumCharactersPerSecond);

    private sealed record WordToken(string Text, long StartMicroseconds, long EndMicroseconds, AsrWord Word);
}
