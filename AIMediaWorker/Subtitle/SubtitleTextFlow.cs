namespace AIMediaWorker.Subtitle;

/// <summary>
/// Shared rules for assembling recognized text into one continuous line.
/// Japanese (and other unspaced CJK scripts) must keep the character flow of
/// the source, so no separating space is ever inserted next to CJK characters;
/// Korean and Latin word boundaries still receive a single space.
/// </summary>
public static class SubtitleTextFlow
{
    private const string OpeningCharacters = "([{<「『【《（〔〈［｛";

    /// <summary>Characters that are written without separating spaces around them.</summary>
    public static bool IsUnspaced(char character) =>
        character is >= '\u2e80' and <= '\u303f'   // CJK radicals, symbols and punctuation (、。「」々)
            or >= '\u3040' and <= '\u33ff'        // Hiragana, katakana and CJK compatibility
            or >= '\u3400' and <= '\u4dbf'        // CJK unified ideographs extension A
            or >= '\u4e00' and <= '\u9fff'        // CJK unified ideographs
            or >= '\uf900' and <= '\ufaff'        // CJK compatibility ideographs
            or >= '\ufe30' and <= '\ufe4f'        // CJK compatibility forms
            or >= '\uff01' and <= '\uff9f';       // Fullwidth forms and halfwidth katakana

    /// <summary>
    /// Appends <paramref name="next"/> to <paramref name="current"/> with a space
    /// only where the written language needs one.
    /// </summary>
    public static string Append(string current, string next)
    {
        current = current.Trim();
        next = next.Trim();
        if (current.Length == 0) return next;
        if (next.Length == 0) return current;
        return NeedsSpace(current[^1], next[0]) ? $"{current} {next}" : current + next;
    }

    /// <summary>Joins fragments without inserting spaces into Japanese text.</summary>
    public static string Join(IEnumerable<string> values)
    {
        var result = string.Empty;
        foreach (var value in values)
        {
            var normalized = CollapseWhitespace(value);
            if (normalized.Length == 0) continue;
            result = Append(result, normalized);
        }

        return result;
    }

    /// <summary>
    /// Collapses whitespace runs to a single space, but drops whitespace that
    /// only separates CJK characters because Japanese never spaces its words.
    /// </summary>
    public static string CollapseWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var builder = new System.Text.StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (!IsUnspaced(builder[^1]) || !IsUnspaced(character)) builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(character);
        }

        return builder.ToString();
    }

    private static bool NeedsSpace(char previous, char next)
    {
        if (IsUnspaced(previous) || IsUnspaced(next)) return false;
        if (SubtitlePunctuation.IsClosingCharacter(next) ||
            SubtitlePunctuation.IsSentenceTerminator(next) ||
            SubtitlePunctuation.IsComma(next)) return false;
        if (OpeningCharacters.Contains(previous)) return false;
        if (SubtitlePunctuation.IsSentenceTerminator(previous) || previous is ',' or ';' or ':') return true;
        return char.IsLetterOrDigit(previous) && char.IsLetterOrDigit(next);
    }
}
