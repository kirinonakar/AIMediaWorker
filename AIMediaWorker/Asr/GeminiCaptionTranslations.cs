using System.Threading.Channels;
using AIMediaWorker.Llm;

namespace AIMediaWorker.Asr;

/// <summary>Keep finalized segments in order and only the latest pending hypothesis.</summary>
internal sealed class GeminiCaptionTranslations
{
    private readonly object _sync = new();
    private readonly Queue<string> _finals = new();
    private readonly Channel<bool> _ready = Channel.CreateBounded<bool>(1);
    private string? _draft;
    private bool _pending;

    public void Submit(GeminiLiveTranscription input)
    {
        var text = input.Text.Trim();
        if (text.Length == 0) return;
        lock (_sync)
        {
            if (input.IsInterim)
            {
                if (text == _draft) return;
                _draft = text;
                _pending = true;
            }
            else Commit(text);
            _ready.Writer.TryWrite(true);
        }
    }

    public void FinishTurn()
    {
        lock (_sync)
        {
            if (_draft is null) return;
            Commit(_draft);
            _ready.Writer.TryWrite(true);
        }
    }

    private void Commit(string text)
    {
        _draft = null;
        _pending = false;
        if (_finals.Count == 32) _finals.Dequeue();
        _finals.Enqueue(text);
    }

    public async Task RunAsync(Func<string, CancellationToken, Task<string>> translate,
        Action<GeminiLiveTranscription> publish, Action<Exception> failed, CancellationToken token)
    {
        string? lastSource = null;
        string? lastTranslation = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string? source;
            bool interim;
            lock (_sync)
            {
                interim = !_finals.TryDequeue(out source);
                if (interim)
                {
                    source = _pending ? _draft : null;
                    _pending = false;
                }
            }
            if (source is null)
            {
                await _ready.Reader.ReadAsync(token).ConfigureAwait(false);
                continue;
            }

            try
            {
                // Publish completed drafts even during continuous speech. Waiting for
                // an unchanged hypothesis would starve the display on slower GPUs.
                var text = source == lastSource && lastTranslation is not null
                    ? lastTranslation
                    : await translate(source, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                if (string.IsNullOrWhiteSpace(text)) continue;
                lastSource = interim ? source : null;
                lastTranslation = interim ? text : null;
                publish(new GeminiLiveTranscription(text, interim, Finished: !interim));
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (Exception exception) { failed(exception); }
        }
    }
}
