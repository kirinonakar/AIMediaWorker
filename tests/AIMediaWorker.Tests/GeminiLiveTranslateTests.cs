using AIMediaWorker.Llm;

namespace AIMediaWorker.Tests;

public sealed class GeminiLiveTranslateTests
{
    [Fact]
    public void SetupMessageRequestsSourceAndTranslatedTranscripts()
    {
        var setup = GeminiLiveTranslateClient.CreateSetupMessage("gemini-4-live-translate", "ko", "ja");

        var node = setup["setup"]!;
        Assert.Equal("models/gemini-4-live-translate", node["model"]!.GetValue<string>());
        Assert.Equal("ja", node["inputAudioTranscription"]!["languageCodes"]![0]!.GetValue<string>());
        Assert.NotNull(node["outputAudioTranscription"]);
        var generation = node["generationConfig"]!;
        Assert.Equal("ko", generation["translationConfig"]!["targetLanguageCode"]!.GetValue<string>());
        Assert.True(generation["translationConfig"]!["echoTargetLanguage"]!.GetValue<bool>());
    }

    [Fact]
    public void SetupMessageDefaultsModelAndOmitsAutoSourceLanguage()
    {
        var setup = GeminiLiveTranslateClient.CreateSetupMessage(string.Empty, "en", null);

        var node = setup["setup"]!;
        Assert.Equal("models/gemini-4-live-translate", node["model"]!.GetValue<string>());
        Assert.Null(node["inputAudioTranscription"]!["languageCodes"]);
    }

    [Fact]
    public void SetupMessageEnablesContextCompressionForLongSessions()
    {
        var setup = GeminiLiveTranslateClient.CreateSetupMessage("gemini-4-live-translate", "ko", null);

        Assert.NotNull(setup["setup"]!["contextWindowCompression"]);
    }

    [Theory]
    [InlineData("1.5s", 1_500_000)]
    [InlineData("0.25s", 250_000)]
    [InlineData("12s", 12_000_000)]
    [InlineData("", 0)]
    [InlineData("invalid", 0)]
    public void DurationsParseToMicroseconds(string value, long expected) =>
        Assert.Equal(expected, GeminiLiveTranslateClient.ParseDurationMicroseconds(value));

    [Theory]
    [InlineData("English", "en")]
    [InlineData("Korean", "ko")]
    [InlineData("jpn", "ja")]
    [InlineData("日本語", "ja")]
    [InlineData("pt-BR", "pt-br")]
    [InlineData("auto", "en")]
    [InlineData("Klingon", "en")]
    public void TranslationLanguageResolvesToBcp47(string value, string expected) =>
        Assert.Equal(expected, LiveTranslateLanguages.Resolve(value));
}
