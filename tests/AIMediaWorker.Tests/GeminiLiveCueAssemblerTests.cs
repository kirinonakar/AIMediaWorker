using AIMediaWorker.Asr;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Tests;

public sealed class GeminiLiveCueAssemblerTests
{
    [Fact]
    public void CompletesTurnWithOffsetsAndTranslation()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("こんにちは", false, 1_000_000, 2_500_000));
        assembler.AddOutput(new GeminiLiveTranscription("안녕하세요", false));

        var cue = assembler.CompleteTurn();

        Assert.NotNull(cue);
        Assert.Equal("こんにちは", cue!.Text);
        Assert.Equal("안녕하세요", cue.TranslatedText);
        Assert.Equal(1_000_000, cue.StartMicroseconds);
        Assert.Equal(2_500_000, cue.EndMicroseconds);
        Assert.Equal(SubtitleCueSource.AutomaticSpeechRecognition, cue.Source);
    }

    [Fact]
    public void JoinsJapaneseTranslationWithoutSpaces()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("テスト", false, 0, 2_000_000));
        assembler.AddOutput(new GeminiLiveTranscription("これは", false));
        assembler.AddOutput(new GeminiLiveTranscription("テストです", false));

        var cue = assembler.CompleteTurn();

        Assert.Equal("これはテストです", cue!.TranslatedText);
    }

    [Fact]
    public void UsesVoiceActivityWhenOffsetsAreMissing()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.SetVoiceActivity(true, 4_000_000);
        assembler.SetVoiceActivity(false, 7_000_000);
        assembler.AddInput(new GeminiLiveTranscription("발화", false));

        var cue = assembler.CompleteTurn();

        Assert.Equal(4_000_000, cue!.StartMicroseconds);
        Assert.Equal(7_000_000, cue.EndMicroseconds);
    }

    [Fact]
    public void CommitsInterimWhenNoFinalTranscriptionArrived()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("임시", true, 1_000_000));

        var cue = assembler.CompleteTurn();

        Assert.Equal("임시", cue!.Text);
        Assert.Equal(1_000_000, cue.StartMicroseconds);
        Assert.True(cue.EndMicroseconds > cue.StartMicroseconds);
    }

    [Fact]
    public void DropsTurnsWithoutSourceText()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddOutput(new GeminiLiveTranscription("번역만", false));

        Assert.Null(assembler.CompleteTurn());
        Assert.Empty(assembler.TakeCompleted());
    }

    [Fact]
    public void TakeCompletedReturnsEachCueOnce()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("하나", false, 0, 1_000_000));
        assembler.CompleteTurn();

        Assert.Single(assembler.TakeCompleted());
        Assert.Empty(assembler.TakeCompleted());
    }
}
