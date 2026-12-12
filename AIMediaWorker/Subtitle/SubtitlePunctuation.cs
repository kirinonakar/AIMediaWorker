namespace AIMediaWorker.Subtitle;

/// <summary>Shared punctuation rules for subtitle segmentation and live translation.</summary>
public static class SubtitlePunctuation
{
    public const string SentenceTerminators = ".!?。！？｡‼⁇⁈⁉…‥";
    public const string CommaCharacters = ",，、､";
    public const string ClauseTerminators = ",;:、，､；：";
    public const string ClosingCharacters = ")]}>」』】》）〕〉］｝】”’\"'";

    public static bool IsSentenceTerminator(char character) => SentenceTerminators.Contains(character);
    internal static bool IsShortJapaneseLead(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        return text.Length is >= 2 and <= 5 && IsComma(text[^1]) &&
            text.IndexOfAnyInRange('\u3041', '\u30ff') >= 0;
    }

    internal static bool IsKatakana(char c) => c is >= '\u30a1' and <= '\u30fa' or 'ー';

    internal static bool IsJapaneseClauseEnding(ReadOnlySpan<char> text) =>
        text is "して" or "した" or "し" or "されて" or "になって" or "となって" or "であって";

    public static bool IsComma(char character) => CommaCharacters.Contains(character);
    public static bool IsClauseTerminator(char character) => ClauseTerminators.Contains(character);
    public static bool IsClosingCharacter(char character) => ClosingCharacters.Contains(character);

    // A period inside a number (3.14) is a decimal point, not a sentence end.
    public static bool IsSentenceTerminator(string text, int index)
    {
        if (index < 0 || index >= text.Length || !IsSentenceTerminator(text[index])) return false;
        return !(text[index] == '.' && index > 0 && index + 1 < text.Length &&
            char.IsDigit(text[index - 1]) && char.IsDigit(text[index + 1]));
    }

    public static bool EndsSentence(string text)
    {
        var index = text.Length - 1;
        while (index >= 0 && (char.IsWhiteSpace(text[index]) || IsClosingCharacter(text[index]))) index--;
        return index >= 0 && IsSentenceTerminator(text[index]);
    }
}
