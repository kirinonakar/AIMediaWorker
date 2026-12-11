using System.Threading.Channels;
using AIMediaWorker.Llm;
using AIMediaWorker.Subtitle;

namespace AIMediaWorker.Asr;

internal sealed record TranslationItem(string Text, long? StartMicroseconds, long EndMicroseconds, int SentenceId)
{
    public static TranslationItem DraftMarker { get; } = new(string.Empty, null, 0, 0);
}

/// <summary>Capture favors recent text. Playback waits for room so every recorded sentence survives.</summary>
internal sealed class CrispAsrTranslationQueue(bool displayOnly, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Channel<(TranslationItem Item, long Time)> _items = Channel.CreateBounded<(TranslationItem, long)>(
        new BoundedChannelOptions(LiveTranslationQueue.MaximumRequests)
        {
            SingleReader = !displayOnly, FullMode = BoundedChannelFullMode.Wait
        });
    private readonly object _sync = new();
    private bool _draftQueued;

    // The stream decode gate serializes producers, including silence flushes.
    public ValueTask WriteAsync(TranslationItem item, CancellationToken cancellationToken)
    {
        if (!displayOnly) return _items.Writer.WriteAsync((item, 0), cancellationToken);
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (_items.Reader.Count >= LiveTranslationQueue.MaximumRequests || IsStale(now))
                item = MergePending(item);
            return _items.Writer.WriteAsync((item, now), cancellationToken);
        }
    }

    public void QueueDraft()
    {
        lock (_sync)
        {
            if (_draftQueued) return;
            _draftQueued = _items.Writer.TryWrite((TranslationItem.DraftMarker, _clock.GetTimestamp()));
        }
    }

    public void Complete() => _items.Writer.TryComplete();

    public async ValueTask<TranslationItem?> ReadAsync(CancellationToken cancellationToken)
    {
        while (await _items.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (displayOnly && IsStale(_clock.GetTimestamp()))
                {
                    var hadDraft = _draftQueued;
                    var merged = MergePending(null);
                    if (hadDraft && merged != TranslationItem.DraftMarker) QueueDraft();
                    return merged;
                }
                if (!_items.Reader.TryRead(out var entry)) continue;
                if (entry.Item == TranslationItem.DraftMarker) _draftQueued = false;
                return entry.Item;
            }
        }
        return null;
    }

    private bool IsStale(long now) => _items.Reader.TryPeek(out var oldest) &&
        _clock.GetElapsedTime(oldest.Time, now) >= LiveTranslationQueue.MaximumPendingAge;

    private TranslationItem MergePending(TranslationItem? newest)
    {
        var pending = new List<TranslationItem>();
        while (_items.Reader.TryRead(out var entry))
        {
            if (entry.Item == TranslationItem.DraftMarker) _draftQueued = false;
            else pending.Add(entry.Item);
        }
        if (newest is not null) pending.Add(newest);
        if (pending.Count == 0) return TranslationItem.DraftMarker;
        var text = SubtitleTextFlow.Join(pending.Select(item => item.Text));
        if (text.Length > LiveTranslationQueue.MaximumTextCharacters)
        {
            var offset = text.Length - LiveTranslationQueue.MaximumTextCharacters;
            if (char.IsLowSurrogate(text[offset])) offset++;
            text = text[offset..].TrimStart();
        }
        return pending[^1] with { Text = text, StartMicroseconds = pending[0].StartMicroseconds };
    }
}
