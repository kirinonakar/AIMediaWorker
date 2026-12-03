using AIMediaWorker.Asr;

namespace AIMediaWorker.Tests;

public sealed class LiveTranslationDisplayTests
{
    [Fact]
    public void SplitsAccumulatedTranslationAtSentenceEnd()
    {
        var units = LiveTranslationDisplay.Split("첫 문장입니다. 두 번째 문장입니다");

        Assert.Equal(new[] { "첫 문장입니다.", "두 번째 문장입니다" }, units);
    }

    [Fact]
    public void KeepsClosingQuoteWithItsSentence()
    {
        var units = LiveTranslationDisplay.Split("그가 \"좋아요.\" 라고 말했습니다. 다음 문장");

        Assert.Equal(new[] { "그가 \"좋아요.\"", "라고 말했습니다.", "다음 문장" }, units);
    }

    [Fact]
    public void KeepsDecimalNumberInOneUnit()
    {
        var units = LiveTranslationDisplay.Split("3.5초 남았습니다");

        Assert.Equal(new[] { "3.5초 남았습니다" }, units);
    }

    [Fact]
    public void BoundsUnfinishedSentenceToNewestCharacters()
    {
        var text = string.Concat(Enumerable.Repeat("이전문장", 60));

        var unit = Assert.Single(LiveTranslationDisplay.Split(text));

        Assert.Equal(LiveTranslationDisplay.MaximumUnfinishedCharacters, unit.Length);
        Assert.Equal(text[^LiveTranslationDisplay.MaximumUnfinishedCharacters..], unit);
    }

    [Fact]
    public void KeepsLongSentenceThatEndedWithTerminator()
    {
        var text = string.Concat(Enumerable.Repeat("가", 200)) + ".";

        var unit = Assert.Single(LiveTranslationDisplay.Split(text));

        Assert.Equal(text, unit);
    }

    [Fact]
    public void ReturnsNoUnitsForBlankText() => Assert.Empty(LiveTranslationDisplay.Split("   "));
}
