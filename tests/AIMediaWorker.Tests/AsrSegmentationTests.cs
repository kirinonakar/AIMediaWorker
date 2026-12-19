using AIMediaWorker.Asr;

namespace AIMediaWorker.Tests;

public sealed class AsrSegmentationTests
{
    private static readonly AsrSegmentationOptions DefaultOptions = new(1, 6, 2, 24, 0.6, 20);

    [Theory]
    [InlineData("先生に聞くけど", "そう", "思います。", 800_000)]
    [InlineData("先生の話では", "サー", "ビスです。", 0)]
    public void TimedJapaneseBreakKeepsFollowingWordTogether(string first, string head, string tail, long gap)
    {
        var source = new AsrSegment
        {
            Text = first + head + tail, EndMicroseconds = 7_500_000,
            Words =
            [
                new() { Text = first, EndMicroseconds = 4_700_000 },
                new() { Text = head, StartMicroseconds = 4_700_000 + gap, EndMicroseconds = 5_900_000 },
                new() { Text = tail, StartMicroseconds = 5_900_000, EndMicroseconds = 7_500_000 }
            ]
        };
        var stream = new AsrSubtitleStreamSegmenter(DefaultOptions);
        var result = stream.Append([source]);
        Assert.Equal([first, head + tail], result.Select(c => c.Text));
        Assert.Empty(stream.Flush());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void DemonstrativePrefixRepairsReportedEightSecondAlignmentGap(bool acrossChunks, bool withWords)
    {
        AsrSegment[] source =
        [
            new() { Text = "こ", StartMicroseconds = 780_720_000, EndMicroseconds = 780_800_000, Confidence = 0.9 },
            new() { Text = "の先、あの娘がどうなるかなんてわからない。", StartMicroseconds = 789_680_000, EndMicroseconds = 795_040_000, Confidence = 0.8 }
        ];
        if (withWords)
            source = source.Select(segment => segment with
            {
                Words = segment.Text.Select((character, index) => new AsrWord
                {
                    Text = character.ToString(),
                    StartMicroseconds = segment.StartMicroseconds + (segment.EndMicroseconds - segment.StartMicroseconds) * index / segment.Text.Length,
                    EndMicroseconds = segment.StartMicroseconds + (segment.EndMicroseconds - segment.StartMicroseconds) * (index + 1) / segment.Text.Length
                }).ToArray()
            }).ToArray();
        var stream = new AsrSubtitleStreamSegmenter(DefaultOptions);
        if (acrossChunks) Assert.Empty(stream.Append([source[0]]));

        var result = acrossChunks ? stream.Append([source[1]]) : AsrSubtitleSegmenter.Segment(source, DefaultOptions);

        var cue = Assert.Single(result);
        Assert.Equal("この先、あの娘がどうなるかなんてわからない。", cue.Text);
        Assert.Equal(789_600_000, cue.StartMicroseconds);
        Assert.Equal(795_040_000, cue.EndMicroseconds);
        Assert.InRange(cue.Confidence!.Value, 0.8, 0.9);
        if (withWords)
        {
            Assert.Equal(789_600_000, cue.Words![0].StartMicroseconds);
            Assert.Equal(789_680_000, cue.Words[0].EndMicroseconds);
            Assert.Equal(source[1].Words, cue.Words.Skip(1));
        }
        var repeated = Assert.Single(AsrSubtitleSegmenter.Segment([cue], DefaultOptions));
        Assert.Equal(cue.Text, repeated.Text);
        Assert.Equal(cue.StartMicroseconds, repeated.StartMicroseconds);
        Assert.Equal(cue.EndMicroseconds, repeated.EndMicroseconds);
        Assert.Empty(stream.Flush());
    }

    [Fact]
    public void CharacterAlignedDemonstrativeDoesNotSplitAtReportedGap()
    {
        const string text = "この先、あの娘がどうなるかなんてわからない。";
        var words = text.Select((character, index) => new AsrWord
        {
            Text = character.ToString(),
            StartMicroseconds = index == 0 ? 780_720_000 : 789_680_000 + 5_360_000L * (index - 1) / (text.Length - 1),
            EndMicroseconds = index == 0 ? 780_800_000 : 789_680_000 + 5_360_000L * index / (text.Length - 1)
        }).ToArray();
        var source = new AsrSegment { Text = text, StartMicroseconds = 780_720_000, EndMicroseconds = 795_040_000, Words = words };

        var cue = Assert.Single(AsrSubtitleSegmenter.Segment([source], DefaultOptions));

        Assert.Equal(text, cue.Text);
        Assert.Equal(789_600_000, cue.StartMicroseconds);
        Assert.Equal(source.EndMicroseconds, cue.EndMicroseconds);
        Assert.Equal(789_600_000, cue.Words![0].StartMicroseconds);
        Assert.Equal(789_680_000, cue.Words[0].EndMicroseconds);
        Assert.Equal(words.Skip(1), cue.Words.Skip(1));
    }

    [Theory]
    [InlineData("こ", "なら別の話です。", 80_000, 8_960_000)]
    [InlineData("こ", "の先です。", 80_000, 31_080_000)]
    public void LongGapPrefixRepairRejectsUnrelatedTextAndUnboundedGaps(string prefix, string next, long prefixEnd, long nextStart)
    {
        var result = AsrSubtitleSegmenter.Segment(
        [
            new() { Text = prefix, EndMicroseconds = prefixEnd },
            new() { Text = next, StartMicroseconds = nextStart, EndMicroseconds = nextStart + 5_360_000 }
        ], DefaultOptions);

        Assert.Equal([prefix, next], result.Select(cue => cue.Text));
    }

    [Theory]
    [InlineData("ズブズブ沈んでいけばい", "い。", false)]
    [InlineData("この先、あの娘がどうなるかなんてわから", "ない。", true)]
    public void JapaneseSentenceFinalKanaTailStaysWithSentenceAtDurationLimit(string prefix, string tail, bool acrossChunks)
    {
        AsrSegment[] source =
        [
            new() { Text = prefix, EndMicroseconds = 6_000_000 },
            new() { Text = tail, StartMicroseconds = 6_050_000, EndMicroseconds = 6_350_000 }
        ];
        var stream = new AsrSubtitleStreamSegmenter(DefaultOptions);
        if (acrossChunks) Assert.Empty(stream.Append([source[0]]));

        var result = acrossChunks ? stream.Append([source[1]]) : AsrSubtitleSegmenter.Segment(source, DefaultOptions);

        var cue = Assert.Single(result);
        Assert.Equal(prefix + tail, cue.Text);
        Assert.Equal(0, cue.StartMicroseconds);
        Assert.Equal(6_350_000, cue.EndMicroseconds);
        Assert.Empty(stream.Flush());
    }

    [Theory]
    [InlineData(7_000_000, 1)]
    [InlineData(7_010_000, 2)]
    public void SentenceFinalKanaCompletionAllowanceIsBounded(long end, int expectedCount)
    {
        const string prefix = "この先、あの娘がどうなるかなんてわから";
        var result = AsrSubtitleSegmenter.Segment(
        [
            new() { Text = prefix, EndMicroseconds = 6_000_000 },
            new() { Text = "ない。", StartMicroseconds = 6_050_000, EndMicroseconds = end }
        ], DefaultOptions);

        Assert.Equal(expectedCount, result.Count);
        Assert.Equal(prefix + "ない。", string.Concat(result.Select(cue => cue.Text)));
    }

    [Fact]
    public void SentenceFinalKanaRepairStillRespectsCharacterLimitsAndCompletedSentences()
    {
        AsrSegment[] source =
        [
            new() { Text = "この先、あの娘がどうなるかなんてわから", EndMicroseconds = 6_000_000 },
            new() { Text = "ない。", StartMicroseconds = 6_050_000, EndMicroseconds = 6_350_000 }
        ];
        var limited = AsrSubtitleSegmenter.Segment(source,
            DefaultOptions with { MaximumLines = 1, TargetCharactersPerLine = source[0].Text.Length });
        var completed = AsrSubtitleSegmenter.Segment(
            [source[0] with { Text = "前の文は完結。" }, source[1]], DefaultOptions);

        Assert.Equal(source.Select(cue => cue.Text), limited.Select(cue => cue.Text));
        Assert.Equal(["前の文は完結。", "ない。"], completed.Select(cue => cue.Text));
    }

    [Fact]
    public void JapaneseSingleKanaPrefixDirectionIsDeferredAcrossThreeChunks()
    {
        var stream = new AsrSubtitleStreamSegmenter(DefaultOptions);
        Assert.Empty(stream.Append([new() { Text = "前の話", EndMicroseconds = 1_000_000 }]));
        Assert.Empty(stream.Append([new() { Text = "こ", StartMicroseconds = 1_100_000, EndMicroseconds = 1_250_000 }]));

        var result = stream.Append([new() { Text = "の先、あの娘がどうなるかなんてわからない。", StartMicroseconds = 1_300_000, EndMicroseconds = 4_500_000 }]);

        Assert.Equal(["前の話", "この先、あの娘がどうなるかなんてわからない。"], result.Select(cue => cue.Text));
        Assert.Empty(stream.Flush());
    }

    [Theory]
    [InlineData(1_300_000, 2_500_000, 2_700_000, false)]
    [InlineData(6_000_000, 6_100_000, 6_300_000, true)]
    public void JapaneseTeFormTailSurvivesAlignmentGapOrDurationBoundary(long firstEnd, long nextStart, long nextEnd, bool acrossChunks)
    {
        AsrSegment[] source =
        [
            new() { Text = "分かって", EndMicroseconds = firstEnd, Confidence = 0.8,
                Words = [new() { Text = "分かって", EndMicroseconds = firstEnd }] },
            new() { Text = "る。", StartMicroseconds = nextStart, EndMicroseconds = nextEnd, Confidence = 0.8,
                Words = [new() { Text = "る。", StartMicroseconds = nextStart, EndMicroseconds = nextEnd }] }
        ];
        var stream = new AsrSubtitleStreamSegmenter(DefaultOptions);
        if (acrossChunks) Assert.Empty(stream.Append([source[0]]));

        var result = acrossChunks ? stream.Append([source[1]]) : AsrSubtitleSegmenter.Segment(source, DefaultOptions);

        var cue = Assert.Single(result);
        Assert.Equal("分かってる。", cue.Text);
        Assert.Equal(0, cue.StartMicroseconds);
        Assert.Equal(nextEnd, cue.EndMicroseconds);
        Assert.Equal(source.SelectMany(segment => segment.Words!), cue.Words!);
        Assert.Equal(0.8, cue.Confidence!.Value, 8);
        Assert.Empty(stream.Flush());
    }

    [Theory]
    [InlineData("る。")]
    [InlineData("る")]
    public void JapaneseNativeInflectionFragmentsAreJoinedWithTimingAndWordsPreserved(string ending)
    {
        var fragments = JapaneseFragments(ending);

        var cue = Assert.Single(AsrSubtitleSegmenter.Segment(fragments, DefaultOptions));

        Assert.Equal("それに、朝より悪くなって" + ending, cue.Text);
        Assert.Equal(fragments[0].StartMicroseconds, cue.StartMicroseconds);
        Assert.Equal(fragments[^1].EndMicroseconds, cue.EndMicroseconds);
        Assert.Equal(fragments.SelectMany(fragment => fragment.Words!), cue.Words!);
        Assert.Equal(0.8, cue.Confidence!.Value, 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingJapaneseCueIsEmittedAtEndOfFileOrSilentChunk(bool silence)
    {
        var source = JapaneseFragments("る。")[0];
        var segmenter = new AsrSubtitleStreamSegmenter(DefaultOptions);
        Assert.Empty(segmenter.Append([source]));

        var result = silence ? segmenter.Append([]) : segmenter.Flush();

        Assert.Equal(source.Text, Assert.Single(result).Text);
        Assert.Empty(segmenter.Flush());
    }

    [Fact]
    public void StreamingEmitsCompletedCuesImmediatelyAndFlushesUnrelatedPendingCue()
    {
        var segmenter = new AsrSubtitleStreamSegmenter(DefaultOptions);
        var complete = new AsrSegment { Text = "おはよう。", EndMicroseconds = 1_000_000 };
        var pending = JapaneseFragments("る。")[0];

        Assert.Equal(complete.Text, Assert.Single(segmenter.Append([complete])).Text);
        Assert.Empty(segmenter.Append([pending]));
        var next = complete with { Text = "次の文です。", StartMicroseconds = 2_000_000, EndMicroseconds = 3_000_000 };
        Assert.Equal([pending.Text, next.Text], segmenter.Append([next]).Select(cue => cue.Text));
        Assert.Empty(segmenter.Flush());
    }

    private static AsrSegment[] JapaneseFragments(string ending) =>
        new[] { ("それに、朝より悪くな", 0L, 1_300_000L), ("って", 1_400_000L, 1_600_000L), (ending, 1_650_000L, 1_800_000L) }
            .Select(fragment => new AsrSegment
            {
                Text = fragment.Item1, StartMicroseconds = fragment.Item2, EndMicroseconds = fragment.Item3,
                Confidence = 0.8,
                Words = [new AsrWord { Text = fragment.Item1, StartMicroseconds = fragment.Item2, EndMicroseconds = fragment.Item3 }]
            }).ToArray();

    [Theory]
    [InlineData("AI와  LLM을 함께 사용합니다")]
    [InlineData("Hello, world! 다음 문장입니다.")]
    public void CharacterTimestampsPreserveTranscriptSpacing(string text)
    {
        var words = text.Where(character => !char.IsWhiteSpace(character))
            .Select((character, index) => new AsrWord
            {
                Text = character.ToString(),
                StartMicroseconds = index * 100_000L,
                EndMicroseconds = (index + 1) * 100_000L
            }).ToArray();
        var source = new AsrSegment
        {
            Text = text, Words = words, EndMicroseconds = words[^1].EndMicroseconds
        };

        var result = AsrSubtitleSegmenter.Segment([source], new AsrSegmentationOptions(1, 20, 2, 100, 0.6, 100));

        Assert.Equal(text, string.Join(" ", result.Select(cue => cue.Text)));
        Assert.Equal(words[0].StartMicroseconds, result[0].StartMicroseconds);
        Assert.Equal(words[^1].EndMicroseconds, result[^1].EndMicroseconds);
    }

    [Fact]
    public void SegmentWithoutWordTimestampsStillSplitsJapaneseText()
    {
        var source = new AsrSegment
        {
            StartMicroseconds = 0,
            EndMicroseconds = 9_000_000,
            Text = "金星ドベルグが？今回は勇者様も一緒らしいよ。あいつ暇なのか。"
        };

        var result = AsrSubtitleSegmenter.Segment([source], new AsrSegmentationOptions(1, 6, 2, 24, 0.6, 20));

        Assert.Equal(3, result.Count);
        Assert.Equal("金星ドベルグが？", result[0].Text);
        Assert.Equal("今回は勇者様も一緒らしいよ。", result[1].Text);
        Assert.Equal("あいつ暇なのか。", result[2].Text);
    }

    [Fact]
    public void MaximumCueLengthSplitsUnpunctuatedWords()
    {
        var source = new AsrSegment
        {
            StartMicroseconds = 0,
            EndMicroseconds = 8_000_000,
            Text = "abcdefghij klmnopqrst uvwxyz",
            Words =
            [
                new AsrWord { StartMicroseconds = 0, EndMicroseconds = 2_000_000, Text = "abcdefghij" },
                new AsrWord { StartMicroseconds = 2_100_000, EndMicroseconds = 4_000_000, Text = "klmnopqrst" },
                new AsrWord { StartMicroseconds = 4_100_000, EndMicroseconds = 6_000_000, Text = "uvwxyz" }
            ]
        };

        var result = AsrSubtitleSegmenter.Segment([source], new AsrSegmentationOptions(1, 6, 1, 10, 0.6, 20));

        Assert.True(result.Count >= 2);
        Assert.All(result, cue => Assert.True(cue.Text.Length <= 20));
    }
}
