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

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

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

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

        Assert.Equal("これはテストです", cue!.TranslatedText);
    }

    [Fact]
    public void RemovesJapaneseWordGapsAndKeepsSpacesInsideLatinNames()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("第 3 話：「 Open", false));
        assembler.AddInput(new GeminiLiveTranscription("AI と New", false));
        assembler.AddInput(new GeminiLiveTranscription(" York の 話 」", true));
        assembler.AddOutput(new GeminiLiveTranscription("こちら は　", false));
        assembler.AddOutput(new GeminiLiveTranscription("ＡＩ Media Worker の 第 3 話 です。", false));

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

        Assert.Equal("第3話：「OpenAIとNew Yorkの話」", cue.Text);
        Assert.Equal("こちらはＡＩ Media Workerの第3話です。", cue.TranslatedText);
    }

    [Fact]
    public void AppliesConfiguredJapaneseTargetAndKeepsEnglishWordBoundaries()
    {
        var assembler = new GeminiLiveCueAssembler(sourceLanguageCode: "en", targetLanguageCode: "ja");
        assembler.AddInput(new GeminiLiveTranscription("This is (available)", false));
        assembler.AddInput(new GeminiLiveTranscription("now", false));
        assembler.AddOutput(new GeminiLiveTranscription("第 3", false));
        assembler.AddOutput(new GeminiLiveTranscription(" 章", false));

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

        Assert.Equal("This is (available) now", cue.Text);
        Assert.Equal("第3章", cue.TranslatedText);
    }

    [Fact]
    public void UsesVoiceActivityWhenOffsetsAreMissing()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.SetVoiceActivity(true, 4_000_000);
        assembler.SetVoiceActivity(false, 7_000_000);
        assembler.AddInput(new GeminiLiveTranscription("발화", false));

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

        Assert.Equal(4_000_000, cue!.StartMicroseconds);
        Assert.Equal(7_000_000, cue.EndMicroseconds);
    }

    [Fact]
    public void CommitsInterimWhenNoFinalTranscriptionArrived()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("임시", true, 1_000_000));

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

        Assert.Equal("임시", cue!.Text);
        Assert.Equal(1_000_000, cue.StartMicroseconds);
        Assert.True(cue.EndMicroseconds > cue.StartMicroseconds);
    }

    [Fact]
    public void UsesTranslationWhenSourceIsMissing()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddOutput(new GeminiLiveTranscription("번역만", false));

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));

        Assert.NotNull(cue);
        Assert.Equal("번역만", cue!.Text);
        Assert.Null(cue.TranslatedText);
    }

    [Fact]
    public void ShouldFlushAfterSentenceTerminator()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("원문", false, 0, 1_000_000));
        assembler.AddOutput(new GeminiLiveTranscription("번역입니다.", false));

        Assert.True(assembler.ShouldFlush());
        var cue = Assert.Single(assembler.FinishChunk(10_000_000, []));
        Assert.Equal("번역입니다.", cue!.TranslatedText);
    }

    [Fact]
    public void DoesNotFlushUntilTranslationLooksComplete()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddOutput(new GeminiLiveTranscription("번역", false));
        Assert.False(assembler.ShouldFlush());

        assembler.AddInput(new GeminiLiveTranscription("원문", false));
        Assert.False(assembler.ShouldFlush());
    }

    [Fact]
    public void AlignsUntimedCuesToSeparatedSpeechRegions()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("First cue", false));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("Second cue", false));

        var cues = assembler.FinishChunk(12_000_000, [(2_000_000, 4_000_000), (6_000_000, 8_000_000)]);

        Assert.Collection(cues,
            cue => Assert.Equal((2_000_000L, 4_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((6_000_000L, 8_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void UsesLateVoiceActivityInAudioOrderAndPreservesZero()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.SetVoiceActivity(true, 0);
        assembler.AddInput(new GeminiLiveTranscription("First cue", false));
        assembler.CompleteTurn();
        assembler.SetVoiceActivity(false, 2_000_000);
        assembler.SetVoiceActivity(true, 6_000_000);
        assembler.SetVoiceActivity(false, 8_000_000);
        assembler.AddInput(new GeminiLiveTranscription("Second cue", false));

        var cues = assembler.FinishChunk(12_000_000, [(0, 10_000_000)]);

        Assert.Collection(cues,
            cue => Assert.Equal((0L, 2_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((6_000_000L, 8_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void PreservesExplicitZeroAndKeepsUntimedCuesBetweenAnchors()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("First cue", false, 0, 4_000_000));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("Second cue", false));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("Third cue", false, 9_000_000, 11_000_000));

        var cues = assembler.FinishChunk(12_000_000, [(0, 3_000_000), (6_000_000, 8_000_000), (9_000_000, 11_000_000)]);

        Assert.Collection(cues,
            cue => Assert.Equal((0L, 4_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((6_000_000L, 8_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((9_000_000L, 11_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void SkipsLeadingSilenceWithoutMovingCueEnds()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("First cue", false, 0, 4_000_000));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("Second cue", false, 4_000_000, 9_000_000));

        var cues = assembler.FinishChunk(10_000_000, [(2_000_000, 3_900_000), (7_000_000, 8_900_000)]);

        Assert.Collection(cues,
            cue => Assert.Equal((2_000_000L, 4_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((7_000_000L, 9_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void UsesTheFirstAlignedWordOfEachCueWithoutChangingItsEnd()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("静かです。", false, EndMicroseconds: 6_000_000));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("次です！", false, EndMicroseconds: 11_000_000));

        var cues = assembler.FinishChunk(12_000_000, [(1_000_000, 11_000_000)], transcript =>
        {
            Assert.Equal("静かです。 次です！", transcript);
            return
            [
                new AsrWord { Text = "静か", StartMicroseconds = 4_500_000, EndMicroseconds = 5_000_000 },
                new AsrWord { Text = "です", StartMicroseconds = 5_000_000, EndMicroseconds = 5_700_000 },
                new AsrWord { Text = "次", StartMicroseconds = 9_000_000, EndMicroseconds = 9_600_000 },
                new AsrWord { Text = "です", StartMicroseconds = 9_600_000, EndMicroseconds = 10_500_000 }
            ];
        });

        Assert.Collection(cues,
            cue => Assert.Equal((4_500_000L, 6_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((9_000_000L, 11_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void PlacesUntimedCuesUsingBothAlignedOffsetsPastBackgroundAudio()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("First phrase", false));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("Second phrase", false));

        var cues = assembler.FinishChunk(28_000_000, [(1_000_000, 9_000_000), (19_400_000, 23_000_000)], _ =>
        [
            new AsrWord { Text = "First", StartMicroseconds = 19_000_000, EndMicroseconds = 19_700_000 },
            new AsrWord { Text = "phrase", StartMicroseconds = 19_700_000, EndMicroseconds = 20_000_000 },
            new AsrWord { Text = "Second", StartMicroseconds = 22_000_000, EndMicroseconds = 22_600_000 },
            new AsrWord { Text = "phrase", StartMicroseconds = 22_600_000, EndMicroseconds = 22_900_000 }
        ]);

        Assert.Collection(cues,
            cue => Assert.Equal((19_000_000L, 20_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((22_000_000L, 22_900_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void PreservesCompleteServerOffsetsWhenAligningAnotherCue()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("First", false, 1_000_000, 3_000_000));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("Second", false));

        var cues = assembler.FinishChunk(10_000_000, [], _ =>
        [
            new AsrWord { Text = "First", StartMicroseconds = 1_400_000, EndMicroseconds = 2_500_000 },
            new AsrWord { Text = "Second", StartMicroseconds = 6_000_000, EndMicroseconds = 8_000_000 }
        ]);

        Assert.Collection(cues,
            cue => Assert.Equal((1_000_000L, 3_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((6_000_000L, 8_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Theory]
    [InlineData("Other", 2_500_000)]
    [InlineData("Source", 4_100_000)]
    public void KeepsCueTimingWhenWordAlignmentDoesNotFit(string alignedText, long alignedStart)
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("Source", false, EndMicroseconds: 4_000_000));

        var cue = Assert.Single(assembler.FinishChunk(6_000_000, [(2_000_000, 4_000_000)], _ =>
            [new AsrWord { Text = alignedText, StartMicroseconds = alignedStart, EndMicroseconds = alignedStart + 200_000 }]));

        Assert.Equal((2_000_000L, 4_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds));
    }

    [Fact]
    public void DividesContinuousSpeechWithoutAccumulatingDurationEstimates()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("short", false));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("longer cue", false));
        assembler.CompleteTurn();
        assembler.AddInput(new GeminiLiveTranscription("final", false));

        var cues = assembler.FinishChunk(60_000_000, [(10_000_000, 50_000_000)]);

        Assert.Collection(cues,
            cue => Assert.Equal((10_000_000L, 20_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((20_000_000L, 40_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)),
            cue => Assert.Equal((40_000_000L, 50_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds)));
    }

    [Fact]
    public void RejectsOffsetsOutsideTheChunkAndUsesOnlySourceAudioTime()
    {
        var assembler = new GeminiLiveCueAssembler();
        assembler.AddInput(new GeminiLiveTranscription("Source", false, 80_000_000, 85_000_000));
        assembler.AddOutput(new GeminiLiveTranscription("Translation", false, 1_000_000, 3_000_000));

        var cue = Assert.Single(assembler.FinishChunk(10_000_000, [(6_000_000, 8_000_000)]));

        Assert.Equal((6_000_000L, 8_000_000L), (cue.StartMicroseconds, cue.EndMicroseconds));
        Assert.Empty(assembler.FinishChunk(10_000_000, []));
    }

}
