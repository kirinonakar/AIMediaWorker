using AIMediaWorker.Llm;
using AIMediaWorker.Asr;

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
    [InlineData("1.5s", 1_500_000L)]
    [InlineData("0.25s", 250_000L)]
    [InlineData("12s", 12_000_000L)]
    [InlineData("0s", 0L)]
    [InlineData("", null)]
    [InlineData("invalid", null)]
    [InlineData("-1s", null)]
    public void DurationsParseToMicroseconds(string value, long? expected) =>
        Assert.Equal(expected, GeminiLiveTranslateClient.ParseDurationMicroseconds(value));

    [Fact]
    public async Task ReadsExplicitZeroWithoutInventingOffsetsForOtherEvents()
    {
        await using var client = new GeminiLiveTranslateClient();
        var input = new List<GeminiLiveTranscription>();
        var voice = new List<GeminiLiveVoiceActivity>();
        client.InputTranscriptionReceived += (_, message) => input.Add(message);
        client.VoiceActivityReceived += (_, message) => voice.Add(message);

        client.HandleServerMessage("""{"voiceActivity":{"type":"ACTIVITY_START"}}""");
        client.HandleServerMessage("""{"voiceActivity":{"type":"ACTIVITY_START","audioOffset":"0s"},"serverContent":{"inputTranscription":{"text":"First","startOffset":"0s"}}}""");
        client.HandleServerMessage("""{"serverContent":{"inputTranscription":{"text":"Second","endOffset":{"seconds":"5","nanos":250000000}}}}""");

        Assert.Equal(new GeminiLiveVoiceActivity(true, 0), Assert.Single(voice));
        Assert.Collection(input, message => Assert.Equal(0L, message.StartMicroseconds), message =>
        {
            Assert.Null(message.StartMicroseconds);
            Assert.Equal(5_250_000L, message.EndMicroseconds);
        });
    }

    [Fact]
    public async Task UsesReportedLanguageForJapaneseTranscriptWithOnlyKanjiAndDigits()
    {
        await using var client = new GeminiLiveTranslateClient();
        var assembler = new GeminiLiveCueAssembler();
        client.InputTranscriptionReceived += (_, message) => assembler.AddInput(message);
        client.OutputTranscriptionReceived += (_, message) => assembler.AddOutput(message);

        client.HandleServerMessage("""{"serverContent":{"inputTranscription":{"text":"𠮷 野 3 号","languageCode":"ja-JP"},"outputTranscription":{"text":"길야 3 호","languageCode":"ko"}}}""");

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));
        Assert.Equal("𠮷野3号", cue.Text);
        Assert.Equal("길야 3 호", cue.TranslatedText);
    }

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
