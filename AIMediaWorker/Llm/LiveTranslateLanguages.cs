namespace AIMediaWorker.Llm;

/// <summary>
/// Maps the free-form translation language setting to the BCP-47 code the
/// Gemini Live API expects for translation targets and transcription hints.
/// </summary>
public static class LiveTranslateLanguages
{
    private static readonly Dictionary<string, string> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["english"] = "en", ["eng"] = "en", ["en"] = "en", ["영어"] = "en", ["英語"] = "en",
        ["korean"] = "ko", ["kor"] = "ko", ["ko"] = "ko", ["한국어"] = "ko", ["韓国語"] = "ko", ["조선어"] = "ko",
        ["japanese"] = "ja", ["jpn"] = "ja", ["ja"] = "ja", ["일본어"] = "ja", ["日本語"] = "ja",
        ["chinese"] = "zh", ["zho"] = "zh", ["chi"] = "zh", ["zh"] = "zh", ["중국어"] = "zh", ["中国語"] = "zh",
        ["traditional chinese"] = "zh-TW", ["zh-hant"] = "zh-TW", ["zh-tw"] = "zh-TW", ["번체 중국어"] = "zh-TW",
        ["cantonese"] = "yue", ["yue"] = "yue",
        ["spanish"] = "es", ["spa"] = "es", ["es"] = "es", ["스페인어"] = "es", ["スペイン語"] = "es",
        ["french"] = "fr", ["fra"] = "fr", ["fre"] = "fr", ["fr"] = "fr", ["프랑스어"] = "fr", ["フランス語"] = "fr",
        ["german"] = "de", ["deu"] = "de", ["ger"] = "de", ["de"] = "de", ["독일어"] = "de", ["ドイツ語"] = "de",
        ["italian"] = "it", ["ita"] = "it", ["it"] = "it", ["이탈리아어"] = "it", ["イタリア語"] = "it",
        ["portuguese"] = "pt", ["por"] = "pt", ["pt"] = "pt", ["포르투갈어"] = "pt", ["ポルトガル語"] = "pt",
        ["russian"] = "ru", ["rus"] = "ru", ["ru"] = "ru", ["러시아어"] = "ru", ["ロシア語"] = "ru",
        ["hindi"] = "hi", ["hin"] = "hi", ["hi"] = "hi", ["힌디어"] = "hi", ["ヒンディー語"] = "hi",
        ["thai"] = "th", ["tha"] = "th", ["th"] = "th", ["태국어"] = "th", ["タイ語"] = "th",
        ["vietnamese"] = "vie", ["vie"] = "vi", ["vi"] = "vi", ["베트남어"] = "vi", ["ベトナム語"] = "vi",
        ["indonesian"] = "ind", ["id"] = "id", ["인도네시아어"] = "id", ["インドネシア語"] = "id",
        ["arabic"] = "ar", ["ara"] = "ar", ["ar"] = "ar", ["아랍어"] = "ar", ["アラビア語"] = "ar",
        ["turkish"] = "tr", ["tur"] = "tr", ["tr"] = "tr", ["튀르키예어"] = "tr", ["トルコ語"] = "tr",
        ["dutch"] = "nl", ["nld"] = "nl", ["dut"] = "nl", ["nl"] = "nl", ["네덜란드어"] = "nl", ["オランダ語"] = "nl",
        ["polish"] = "pl", ["pol"] = "pl", ["pl"] = "pl", ["폴란드어"] = "pl", ["ポーランド語"] = "pl",
        ["ukrainian"] = "uk", ["ukr"] = "uk", ["uk"] = "uk", ["우크라이나어"] = "uk", ["ウクライナ語"] = "uk"
    };

    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "automatic", "default", "none", "any"
    };

    private static readonly Dictionary<string, string> EnglishNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English", ["ko"] = "Korean", ["ja"] = "Japanese", ["zh"] = "Chinese",
        ["zh-tw"] = "Traditional Chinese", ["yue"] = "Cantonese", ["es"] = "Spanish",
        ["fr"] = "French", ["de"] = "German", ["it"] = "Italian", ["pt"] = "Portuguese",
        ["ru"] = "Russian", ["hi"] = "Hindi", ["th"] = "Thai", ["vi"] = "Vietnamese",
        ["id"] = "Indonesian", ["ar"] = "Arabic", ["tr"] = "Turkish", ["nl"] = "Dutch",
        ["pl"] = "Polish", ["uk"] = "Ukrainian"
    };

    public static bool TryResolve(string? value, out string code)
    {
        code = string.Empty;
        var text = Normalize(value);
        if (text.Length == 0 || Ignored.Contains(text)) return false;
        if (Codes.TryGetValue(text, out var mapped)) { code = mapped; return true; }
        if (!IsLanguageCode(text)) return false;
        code = text;
        return true;
    }

    public static string Resolve(string? value, string fallback = "en") =>
        TryResolve(value, out var code) ? code : fallback;

    /// <summary>English language name for an instruction-style translation prompt.</summary>
    public static string ToEnglishName(string? value)
    {
        var text = Normalize(value);
        if (EnglishNames.TryGetValue(text, out var name)) return name;
        return string.IsNullOrWhiteSpace(value) ? "English" : value.Trim();
    }

    private static string Normalize(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var bracket = text.IndexOfAny(['(', '[']);
        if (bracket > 0) text = text[..bracket].Trim();
        return text.Replace('_', '-').ToLowerInvariant();
    }

    private static bool IsLanguageCode(string value)
    {
        if (value.Length is < 2 or > 8) return false;
        var parts = value.Split('-');
        if (parts.Length > 2) return false;
        return parts.All(part => part.Length is >= 2 and <= 4 && part.All(char.IsAsciiLetter));
    }
}
