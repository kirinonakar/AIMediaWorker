using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

/// <summary>
/// Splits the accumulated live translation into display units. Translation
/// providers stream a whole turn at once, so several sentences can arrive in a
/// single string; each finished sentence becomes its own unit, and a sentence
/// that never received a terminator is bounded so stale text cannot stay on
/// screen.
/// </summary>
public static class LiveTranslationDisplay
{
    /// <summary>Characters kept from the newest unit when no terminator ended it.</summary>
    public const int MaximumUnfinishedCharacters = 150;

    /// <summary>
    /// Returns finished sentences followed by the newest unit. The last unit is
    /// trimmed to its newest <see cref="MaximumUnfinishedCharacters"/> characters
    /// when it has no sentence terminator.
    /// </summary>
    public static IReadOnlyList<string> Split(string text)
    {
        var normalized = SubtitleTextFlow.CollapseWhitespace(text);
        if (normalized.Length == 0) return [];
        var sentences = new List<string>();
        var start = 0;
        for (var index = 0; index < normalized.Length; index++)
        {
            if (!IsSentenceTerminator(normalized, index)) continue;
            while (index + 1 < normalized.Length &&
                (SubtitlePunctuation.IsSentenceTerminator(normalized[index + 1]) ||
                 SubtitlePunctuation.IsClosingCharacter(normalized[index + 1]))) index++;
            AddUnit(sentences, normalized[start..(index + 1)]);
            start = index + 1;
        }
        if (start < normalized.Length) AddUnit(sentences, normalized[start..]);
        if (sentences.Count > 0 && !SubtitlePunctuation.EndsSentence(sentences[^1]) &&
            sentences[^1].Length > MaximumUnfinishedCharacters)
            sentences[^1] = TrimToNewest(sentences[^1]);
        return sentences;
    }

    private static bool IsSentenceTerminator(string text, int index)
    {
        if (!SubtitlePunctuation.IsSentenceTerminator(text[index])) return false;
        // A period inside a number (3.5) does not end a sentence.
        return !(text[index] == '.' && index > 0 && index + 1 < text.Length &&
            char.IsDigit(text[index - 1]) && char.IsDigit(text[index + 1]));
    }

    private static void AddUnit(List<string> sentences, string value)
    {
        var unit = value.Trim();
        if (unit.Length > 0) sentences.Add(unit);
    }

    private static string TrimToNewest(string text)
    {
        var offset = text.Length - MaximumUnfinishedCharacters;
        // Avoid splitting UTF-16 surrogate pairs when dropping an old prefix.
        if (char.IsLowSurrogate(text[offset])) offset++;
        return text[offset..].TrimStart();
    }
}
