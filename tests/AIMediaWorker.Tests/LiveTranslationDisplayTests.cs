using AIMediaWorker.Asr;

namespace AIMediaWorker.Tests;

public sealed class LiveTranslationDisplayTests
{
    [Fact]
    public void SplitsSentencesWithoutBreakingDecimalNumbers()
    {
        var units = LiveTranslationDisplay.Split("3.5초 남았습니다. 준비하세요.");

        Assert.Equal(new[] { "3.5초 남았습니다.", "준비하세요." }, units);
    }

    [Fact]
    public void BoundsUnfinishedSentenceToNewestCharacters()
    {
        var text = string.Concat(Enumerable.Repeat("이전문장", 60));

        var unit = Assert.Single(LiveTranslationDisplay.Split(text));

        Assert.Equal(LiveTranslationDisplay.MaximumUnfinishedCharacters, unit.Length);
        Assert.Equal(text[^LiveTranslationDisplay.MaximumUnfinishedCharacters..], unit);
    }
}
