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
        Assert.NotNull(node["contextWindowCompression"]);
        var generation = node["generationConfig"]!;
        Assert.Equal("ko", generation["translationConfig"]!["targetLanguageCode"]!.GetValue<string>());
        Assert.True(generation["translationConfig"]!["echoTargetLanguage"]!.GetValue<bool>());
    }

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
}
