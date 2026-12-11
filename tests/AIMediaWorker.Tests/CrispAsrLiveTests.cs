using AIMediaWorker.Asr;
using AIMediaWorker.Llm;

namespace AIMediaWorker.Tests;

public sealed class CrispAsrLiveTests
{
    [Fact]
    public async Task CloseWaitsForNativeOwnerRejectsWaitersAndRunsOnce()
    {
        var gate = new NativeSessionGate();
        await gate.WaitAsync(default);
        var queued = gate.WaitAsync(default);
        var closed = 0;
        var first = gate.CloseAsync(() => Interlocked.Increment(ref closed));
        var second = gate.CloseAsync(() => Interlocked.Increment(ref closed));
        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        Assert.Equal(0, closed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => gate.WaitAsync(default));
        gate.Release();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, closed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => gate.WaitAsync(default));
    }

    [Fact]
    public async Task CancelledWaitersDoNotPreventClose()
    {
        var gate = new NativeSessionGate();
        using var cancellation = new CancellationTokenSource();
        await gate.WaitAsync(default);
        var queued = gate.WaitAsync(cancellation.Token);
        var close = gate.CloseAsync(() => { });
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        gate.Release();
        await close.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerCannotRestartAfterDisposal()
    {
        var worker = new AsrWorkerClient();
        await Task.WhenAll(worker.DisposeAsync().AsTask(), worker.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => worker.StartAsync("unused"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => worker.StartStreamingAsync("en"));
        Assert.Equal(AsrWorkerState.NotStarted, worker.State);
    }

    [Fact]
    public void TimedSentencesKeepSilenceAndIgnoreTranslationLatency()
    {
        var stabilizer = new LiveCaptionStabilizer();
        var buffer = new CrispAsrSentenceBuffer();
        var update = stabilizer.UpdateState(Result("final", "First line. Next one!",
            Word("First", 210_000, 450_000), Word("line", 490_000, 900_000),
            Word("Next", 6_000_000, 6_400_000), Word("one", 6_500_000, 6_900_000)));
        var items = buffer.Append(update, 10_000_000).ToArray();
        Assert.Equal(new TranslationItem("First line.", 210_000, 900_000, 1), items[0]);
        Assert.Equal(new TranslationItem("Next one!", 6_000_000, 6_900_000, 2), items[1]);
        var caption = new CrispAsrLiveCaption(items[1].Text, "번역", true,
            items[1].StartMicroseconds, items[1].EndMicroseconds, 4.5, 1, 2);
        var cue = CrispAsrLivePlaybackCaptionController.CreateCue(caption, 20_000_000, 20_900_000);
        Assert.NotNull(cue);
        Assert.Equal(26_000_000, cue.StartMicroseconds);
        Assert.Equal(26_900_000, cue.EndMicroseconds);
        Assert.Null(CrispAsrLivePlaybackCaptionController.CreateCue(caption, 20_000_000, 27_000_000));
    }

    [Fact]
    public void EmptyFlushPreservesHeldBackWordTimingAndKoreanSpaces()
    {
        var stabilizer = new LiveCaptionStabilizer();
        var buffer = new CrispAsrSentenceBuffer();
        var update = stabilizer.UpdateState(Result("partial", "오늘 날씨가 좋아요.",
            Word("오늘", 500_000, 800_000), Word("날씨", 1_900_000, 2_100_000),
            Word("가", 2_100_000, 2_300_000), Word("좋아요", 2_500_000, 3_000_000)));
        Assert.Empty(buffer.Append(update, 5_000_000));
        var flush = stabilizer.UpdateState(new AsrEvent { Event = "flush" });
        Assert.Equal(new TranslationItem("오늘 날씨가 좋아요.", 500_000, 3_000_000, 1),
            Assert.Single(buffer.Append(flush, 6_000_000)));
        Assert.Empty(buffer.Append(stabilizer.Flush(), 8_000_000));
    }

    [Fact]
    public void HeldBackDraftDoesNotExtendTheCommittedSentence()
    {
        var update = new LiveCaptionStabilizer().UpdateState(Result("partial", "こんにちは。次です。",
            Word("こんにちは", 100_000, 700_000), Word("次", 4_000_000, 4_200_000),
            Word("です", 4_300_000, 4_500_000)));
        var item = Assert.Single(new CrispAsrSentenceBuffer().Append(update, 5_000_000));
        Assert.Equal(new TranslationItem("こんにちは。", 100_000, 700_000, 1), item);
        Assert.Equal(4_000_000, update.ProvisionalUnits[0].StartMicroseconds);
    }

    [Fact]
    public async Task SavedQueueWaitsAtCapacityAndDrainsEverySentence()
    {
        var queue = new CrispAsrTranslationQueue(displayOnly: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var i = 1; i <= 8; i++) await queue.WriteAsync(Item(i), timeout.Token);
        var pending = queue.WriteAsync(Item(9), timeout.Token);
        Assert.False(pending.IsCompleted);
        Assert.Equal(Item(1), await queue.ReadAsync(timeout.Token));
        await pending;
        queue.Complete();
        for (var i = 2; i <= 9; i++) Assert.Equal(Item(i), await queue.ReadAsync(timeout.Token));
        Assert.Null(await queue.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task CancellingABlockedWriteDoesNotEvictSavedCaptions()
    {
        var queue = new CrispAsrTranslationQueue(displayOnly: false);
        using var cancellation = new CancellationTokenSource();
        for (var i = 1; i <= 8; i++) await queue.WriteAsync(Item(i), default);
        var pending = queue.WriteAsync(Item(9), cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        queue.Complete();
        for (var i = 1; i <= 8; i++) Assert.Equal(Item(i), await queue.ReadAsync(default));
        Assert.Null(await queue.ReadAsync(default));
    }

    [Fact]
    public async Task DisplayQueueMergesOverflowAndStaleWorkWithoutRepeatingDrafts()
    {
        var clock = new ManualTimeProvider();
        var queue = new CrispAsrTranslationQueue(displayOnly: true, clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var i = 1; i <= 9; i++) await queue.WriteAsync(Item(i), timeout.Token);
        Assert.Equal(new TranslationItem("1 2 3 4 5 6 7 8 9", 100, 950, 9), await queue.ReadAsync(timeout.Token));
        await queue.WriteAsync(Item(10), timeout.Token);
        await queue.WriteAsync(Item(11), timeout.Token);
        clock.Advance(LiveTranslationQueue.MaximumPendingAge);
        queue.QueueDraft();
        Assert.Equal(new TranslationItem("10 11", 1000, 1150, 11), await queue.ReadAsync(timeout.Token));
        queue.QueueDraft();
        queue.Complete();
        Assert.Same(TranslationItem.DraftMarker, await queue.ReadAsync(timeout.Token));
        Assert.Null(await queue.ReadAsync(timeout.Token));
    }

    private static TranslationItem Item(int i) => new(i.ToString(), i * 100, i * 100 + 50, i);

    private static AsrWord Word(string text, long start, long end) =>
        new() { Text = text, StartMicroseconds = start, EndMicroseconds = end };

    private static AsrEvent Result(string kind, string text, params AsrWord[] words) => new()
    {
        Event = kind,
        Segment = new AsrSegment { StartMicroseconds = 0, EndMicroseconds = 10_000_000, Text = text, Words = words }
    };

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan duration) => _now += duration.Ticks;
    }
}
