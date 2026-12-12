using AIMediaWorker.Asr;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Tests;

public sealed class SubtitleSeekTests
{
    [Fact]
    public void GeneratedCuesAreSearchableDuringRepeatedSeeksBeforeFinalSort()
    {
        var document = new SubtitleDocument();
        var track = document.EnsureTrack();
        foreach (var second in new[] { 600, 605, 120, 125, 900, 0, 300, 310, 5 })
        {
            var start = second * 1_000_000L;
            track.InsertChronologically(new SubtitleCue { StartMicroseconds = start, EndMicroseconds = start + 5_000_000 });
            foreach (var cue in track.Cues)
                Assert.Same(cue, document.FindActiveCue(cue.StartMicroseconds + 1));
        }
        Assert.Null(document.FindActiveCue(10_000_000));
    }

    [Fact]
    public void CompletingFromMiddleStillAllowsGenerationAtEarlierPositions()
    {
        var state = new SubtitleGenerationState();
        Assert.True(state.NeedsGeneration(null));
        state.CompleteFrom(600_000_000);
        Assert.False(state.NeedsGeneration(null));
        Assert.False(state.NeedsGeneration(600_000_000));
        Assert.False(state.NeedsGeneration(700_000_000));
        Assert.True(state.NeedsGeneration(599_999_999));
        state.CompleteFrom(120_000_000);
        Assert.False(state.NeedsGeneration(300_000_000));
        Assert.True(state.NeedsGeneration(0));
        state.CompleteFrom(0);
        Assert.False(state.NeedsGeneration(0));
        state.Reset();
        Assert.True(state.NeedsGeneration(600_000_000));
    }
}
