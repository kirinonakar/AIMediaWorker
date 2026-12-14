using AIMediaWorker.Asr;
using AIMediaWorker.Llm;

namespace AIMediaWorker.Tests;

public sealed class GeminiCaptionTranslationsTests
{
    [Fact]
    public async Task PublishesBeforeFinalAndCoalescesUpdatesWhileBusy()
    {
        var queue = new GeminiCaptionTranslations();
        var calls = new List<string>();
        var results = new List<GeminiLiveTranscription>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        queue.Submit(new("a", true));

        Task<string> Translate(string text, CancellationToken token)
        {
            calls.Add(text);
            if (text == "a")
            {
                queue.Submit(new("ab", true));
                queue.Submit(new("abc", true));
            }
            return Task.FromResult(text.ToUpperInvariant());
        }

        void Publish(GeminiLiveTranscription result)
        {
            results.Add(result);
            if (result.Text == "ABC" && result.IsInterim)
            {
                queue.Submit(new("abc", true));
                queue.Submit(new("abc", false));
            }
            if (result.Finished) stop.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queue.RunAsync(Translate, Publish, error => throw error, stop.Token));
        Assert.Equal(["a", "abc"], calls);
        Assert.Equal([new("A", true), new("ABC", true), new("ABC", false, Finished: true)], results);
    }

    [Fact]
    public async Task PrioritizesCorrectedFinalAndFinishesRemainingDraftAtTurnEnd()
    {
        var queue = new GeminiCaptionTranslations();
        var results = new List<GeminiLiveTranscription>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        queue.Submit(new("discard", true));
        queue.Submit(new("first", false));
        queue.Submit(new("second", true));

        void Publish(GeminiLiveTranscription result)
        {
            results.Add(result);
            if (result.IsInterim) queue.FinishTurn();
            if (results.Count == 3) stop.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queue.RunAsync((text, _) => Task.FromResult(text), Publish, error => throw error, stop.Token));
        Assert.Equal([new("first", false, Finished: true), new("second", true),
            new("second", false, Finished: true)], results);
    }
}
