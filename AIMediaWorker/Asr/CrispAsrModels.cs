namespace AIMediaWorker.Asr;

/// <summary>
/// Owned by one playback pipeline or capture. Successive positions use these
/// models sequentially, with fresh audio, recognition and subtitle state.
/// </summary>
internal sealed class CrispAsrModels : IAsyncDisposable
{
    private (string Runtime, string Model, string? Aligner, string Device, string Precision)? _asrKey;
    private (string Runtime, string Model, string Target)? _chatKey;
    private CrispAsrChatTranslator? _translator;
    private bool _disposed;

    public AsrWorkerClient Asr { get; } = new();

    public async Task LoadAsrAsync(string runtime, string model, string? aligner, string device,
        string precision, IProgress<AsrEvent>? progress, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var key = (runtime, model, aligner, device, precision);
        if (_asrKey == key) return;
        _asrKey = null;
        await Asr.StartAsync(runtime, cancellationToken).ConfigureAwait(false);
        await Asr.LoadModelAsync(model, aligner, device, precision, progress, cancellationToken).ConfigureAwait(false);
        _asrKey = key;
    }

    public async Task<CrispAsrChatTranslator> GetTranslatorAsync(
        CrispAsrLiveTranslateOptions options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var key = (options.RuntimeDirectory, options.TranslationModelPath, options.TargetLanguage);
        if (_translator is not null)
        {
            if (_chatKey == key) return _translator;
            await _translator.DisposeAsync().ConfigureAwait(false);
            _translator = null;
        }
        _translator = await Task.Run(() => CrispAsrChatTranslator.Open(
            options.RuntimeDirectory, options.TranslationModelPath, options.TargetLanguage),
            cancellationToken).ConfigureAwait(false);
        _chatKey = key;
        return _translator;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try { await Asr.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            if (_translator is not null) await _translator.DisposeAsync().ConfigureAwait(false);
        }
    }
}
