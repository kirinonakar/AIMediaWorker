using AIMediaWorker.Asr;

namespace AIMediaWorker.Tests;

public sealed class AsrTests
{
    [Fact]
    public void LiveCaptionStabilizerReturnsOnlyNewlyCommittedDelta()
    {
        var stabilizer = new LiveCaptionStabilizer(2_000_000);

        var first = stabilizer.UpdateState(LiveEvent("partial",
            Word("I", 500_000), Word("think", 1_500_000), Word("this", 2_500_000), Word("works", 3_500_000)));
        var second = stabilizer.UpdateState(LiveEvent("partial",
            Word("think", 1_500_000), Word("this", 2_500_000), Word("works", 3_500_000), Word("very", 4_500_000), Word("well.", 5_500_000)));

        Assert.Equal("I think", first.CommittedDelta);
        Assert.Equal("this works", second.CommittedDelta);
        Assert.Equal("very well.", second.UnstableText);
        Assert.Equal("I think this works very well.", second.DisplayText);
    }

    [Fact]
    public void LiveCaptionStabilizerFlushEventCommitsProvisionalOnEmptyResult()
    {
        var stabilizer = new LiveCaptionStabilizer(2_000_000);
        stabilizer.UpdateState(LiveEvent("partial",
            Word("hello", 500_000), Word("world", 1_500_000)));

        var flush = stabilizer.UpdateState(new AsrEvent { Event = "flush" });

        Assert.True(flush.IsFlush);
        Assert.False(flush.IsFinal);
        Assert.Equal("hello world", flush.CommittedDelta);
        Assert.Empty(flush.UnstableText);
    }

    [Fact]
    public void LiveCaptionStabilizerFlushKeepsTextWindowsAppendOnly()
    {
        var stabilizer = new LiveCaptionStabilizer();
        stabilizer.Update(new AsrEvent { Event = "partial", Text = "hello world" });

        var first = stabilizer.Flush();
        var display = stabilizer.Update(new AsrEvent { Event = "partial", Text = "hello world again" });
        var second = stabilizer.Flush();

        Assert.Equal("hello world", first.CommittedDelta);
        Assert.Equal("hello world again", display);
        Assert.Equal("again", second.CommittedDelta);
    }

    [Fact]
    public void LiveCaptionStabilizerUsesFuzzyOverlapWhenTimestampsAreUnavailable()
    {
        var stabilizer = new LiveCaptionStabilizer();
        stabilizer.Update(new AsrEvent { Event = "partial", Text = "그 사람이 오늘 서울에 왔습니다" });

        var display = stabilizer.Update(new AsrEvent { Event = "partial", Text = "사람은 오늘 서울에 왔습니다 그리고 출발합니다" });

        Assert.Equal(1, CountOccurrences(display, "오늘 서울에 왔습니다"));
        Assert.EndsWith("그리고 출발합니다", display);
    }

    [Fact]
    public void LiveCaptionStabilizerPreservesKoreanWordSpacingWhenAlignerReturnsSubwords()
    {
        var stabilizer = new LiveCaptionStabilizer(language: "ko");
        var source = new AsrSegment
        {
            StartMicroseconds = 0,
            EndMicroseconds = 4_000_000,
            Text = "오늘 날씨가 정말 좋네요.",
            Words =
            [
                Word("오", 300_000), Word("늘", 600_000),
                Word("날", 1_000_000), Word("씨", 1_200_000), Word("가", 1_400_000),
                Word("정말", 2_200_000), Word("좋네요", 3_000_000), Word(".", 3_100_000)
            ]
        };

        var display = stabilizer.Update(new AsrEvent { Event = "partial", Segments = [source] });

        Assert.Equal(source.Text, display);
        Assert.DoesNotContain("오 늘", display, StringComparison.Ordinal);
        Assert.Contains("오늘 날씨가 정말 좋네요.", display, StringComparison.Ordinal);
    }

    [Fact]
    public void LiveCaptionDisplaySegmenterPrefersJapaneseClauseAndAsrSegmentBoundaries()
    {
        var withClause = new string('あ', 20) + "、" + new string('い', 20);
        var clauseUnits = LiveCaptionDisplaySegmenter.Split(withClause, "ja");
        var firstSegment = new string('か', 8);
        var secondSegment = new string('き', 10);
        var segments = new[]
        {
            new AsrSegment { Text = firstSegment },
            new AsrSegment { Text = secondSegment }
        };

        var segmentUnits = LiveCaptionDisplaySegmenter.Split(firstSegment + secondSegment, "ja", segments);

        Assert.EndsWith("、", clauseUnits[0], StringComparison.Ordinal);
        Assert.Equal([firstSegment, secondSegment], segmentUnits);
    }

    private static AsrWord Word(string text, long endMicroseconds) => new()
    {
        StartMicroseconds = Math.Max(0, endMicroseconds - 400_000),
        EndMicroseconds = endMicroseconds,
        Text = text
    };

    private static AsrEvent LiveEvent(string eventName, params AsrWord[] words) => new()
    {
        Event = eventName,
        Segments =
        [
            new AsrSegment
            {
                StartMicroseconds = words[0].StartMicroseconds,
                EndMicroseconds = words[^1].EndMicroseconds,
                Text = string.Join(' ', words.Select(word => word.Text)),
                Words = words
            }
        ]
    };

    private static int CountOccurrences(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;
}
