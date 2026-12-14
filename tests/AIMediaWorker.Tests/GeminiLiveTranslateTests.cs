using AIMediaWorker.Llm;
using AIMediaWorker.Asr;

namespace AIMediaWorker.Tests;

public sealed class GeminiLiveTranslateTests
{
    [Fact]
    public void TranscribeSetupRequestsOnlySourceText()
    {
        var setup = GeminiLiveTranslateClient.CreateSetupMessage(GeminiLiveTranslateClient.TranscribeModel, "ko", "ja")["setup"]!;
        Assert.Equal("models/gemini-transcribe-live-1", setup["model"]!.GetValue<string>());
        Assert.Equal("ja", setup["inputAudioTranscription"]!["languageCodes"]![0]!.GetValue<string>());
        Assert.Equal("TEXT", setup["generationConfig"]!["responseModalities"]![0]!.GetValue<string>());
        Assert.Null(setup["generationConfig"]!["translationConfig"]);
        Assert.Null(setup["outputAudioTranscription"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3200)]
    public void LoopbackFlushesOncePerPauseEvenWithoutAnotherPacket(int size)
    {
        var pause = new GeminiCaptionPause();
        var quiet = new byte[size];
        Assert.False(pause.Observe(quiet, 0));
        Assert.False(pause.Observe([0, 1], 100));
        Assert.False(pause.Observe(quiet, 700));
        Assert.True(pause.Observe(quiet, 800));
        Assert.False(pause.Observe(quiet, 10000));
        Assert.False(pause.Observe([0, 255], 10100));
        Assert.True(pause.Observe(quiet, 10800));
    }

    [Fact]
    public void VoiceActivityEndFlushesOverMusicUnlessSpeechResumes()
    {
        var pause = new GeminiCaptionPause();
        byte[] music = [0, 1];
        Assert.False(pause.Observe(music, 0));
        pause.OnVoiceActivity(false, 100);
        pause.OnVoiceActivity(true, 500);
        Assert.False(pause.Observe(music, 900));
        pause.OnVoiceActivity(false, 1000);
        Assert.True(pause.Observe(music, 1700));
        Assert.False(pause.Observe(music, 2500));
    }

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

    [Fact]
    public void LiveTurnUsesReportedTranscriptionOffsets()
    {
        var assembler = new GeminiLiveCueAssembler("ja", "ko");
        assembler.AddInput(new GeminiLiveTranscription("こんにちは", false, 1_000_000, 2_500_000));
        assembler.AddOutput(new GeminiLiveTranscription("안녕하세요.", false, Finished: true));

        Assert.True(assembler.ShouldPublishLiveTurn());
        var cue = assembler.CompleteLiveTurn(0, 4_000_000, []);

        Assert.NotNull(cue);
        Assert.Equal(1_000_000, cue!.StartMicroseconds);
        Assert.Equal(2_500_000, cue.EndMicroseconds);
        Assert.Equal("こんにちは", cue.Text);
        Assert.Equal("안녕하세요.", cue.TranslatedText);
    }

    [Fact]
    public void LiveTurnFallsBackToDetectedSpeechRegions()
    {
        var assembler = new GeminiLiveCueAssembler(null, "en");
        assembler.AddInput(new GeminiLiveTranscription("Hello there.", false, Finished: true));
        assembler.AddOutput(new GeminiLiveTranscription("안녕하세요.", false, Finished: true));

        var cue = assembler.CompleteLiveTurn(2_000_000, 6_000_000, [(3_000_000, 5_000_000)]);

        Assert.NotNull(cue);
        Assert.Equal(3_000_000, cue!.StartMicroseconds);
        Assert.Equal(5_000_000, cue.EndMicroseconds);
    }

    [Fact]
    public void LiveTurnClampsCuesToThePublishingWindow()
    {
        var assembler = new GeminiLiveCueAssembler(null, "en");
        assembler.AddInput(new GeminiLiveTranscription("Hello.", false, 500_000, 1_500_000));
        assembler.AddOutput(new GeminiLiveTranscription("Bonjour.", false, Finished: true));

        var cue = assembler.CompleteLiveTurn(1_000_000, 3_000_000, []);

        Assert.NotNull(cue);
        Assert.Equal(1_000_000, cue!.StartMicroseconds);
        Assert.Equal(1_500_000, cue.EndMicroseconds);
    }

    [Fact]
    public void LiveTurnPublishesFinishedTurnWithoutTranslationText()
    {
        var assembler = new GeminiLiveCueAssembler(null, "en");
        assembler.AddInput(new GeminiLiveTranscription("Hello.", false, 1_000_000, 2_000_000));
        assembler.AddOutput(new GeminiLiveTranscription(string.Empty, false, Finished: true));

        Assert.True(assembler.ShouldPublishLiveTurn());
        var cue = assembler.CompleteLiveTurn(0, 3_000_000, []);

        Assert.NotNull(cue);
        Assert.Equal("Hello.", cue!.Text);
        Assert.Null(cue.TranslatedText);
    }

    [Fact]
    public void PeekLiveTextReturnsBufferedTextWithoutConsumingIt()
    {
        var assembler = new GeminiLiveCueAssembler("ja", "ko");
        assembler.AddInput(new GeminiLiveTranscription("こんにちは、", true));
        assembler.AddOutput(new GeminiLiveTranscription("안녕하세요,", false));

        var (source, translation) = assembler.PeekLiveText();

        Assert.Equal("こんにちは、", source);
        Assert.Equal("안녕하세요,", translation);
        Assert.True(assembler.HasSource);
        var cue = assembler.CompleteLiveTurn(0, 3_000_000, []);
        Assert.Equal("こんにちは、", cue!.Text);
        Assert.Equal("안녕하세요,", cue.TranslatedText);
    }

    [Fact]
    public void SpeechRegionTrackerKeepsShortPausesInsideOneRegion()
    {
        var tracker = new SpeechRegionTracker();
        tracker.Add(SpeechWindow(), 0);
        tracker.Add(SilenceWindow(), 100_000);
        tracker.Add(SpeechWindow(), 200_000);
        for (var offset = 300_000; offset <= 700_000; offset += 100_000) tracker.Add(SilenceWindow(), offset);

        var region = Assert.Single(tracker.GetRegions(0, 1_000_000));
        Assert.Equal(0, region.Start);
        Assert.Equal(300_000, region.End);
    }

    private static byte[] SpeechWindow()
    {
        // 100 ms of 16 kHz mono PCM16 above the detector's speech threshold.
        var pcm = new byte[3_200];
        for (var index = 0; index + 1 < pcm.Length; index += 2)
        {
            pcm[index] = 0x40;
            pcm[index + 1] = 0x1F;
        }
        return pcm;
    }

    private static byte[] SilenceWindow() => new byte[3_200];
}
