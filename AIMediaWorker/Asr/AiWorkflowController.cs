using AIMediaWorker.Diagnostics;
using AIMediaWorker.Llm;
using AIMediaWorker.Llm.Providers;
using AIMediaWorker.Media;
using AIMediaWorker.Network;
using AIMediaWorker.Playback;
using AIMediaWorker.Settings;
using AIMediaWorker.Subtitle;
using AIMediaWorker.Subtitle.Editing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using System.Threading.Channels;

namespace AIMediaWorker.Asr;

internal interface IAiWorkflowHost
{
    AppSettings Settings { get; }
    SubtitleDocument Document { get; }
    bool IsSubtitleDiscoveryPending { get; }
    SubtitleDisplayMode? CurrentSubtitleDisplayMode { get; }
    IReadOnlyDictionary<string, string>? CurrentHttpHeaders { get; }
    HttpClientHandler? CreateRemoteMediaHttpHandler();
    long CurrentPlaybackPositionMicroseconds { get; }
    double ViewWidth { get; }
    double ViewHeight { get; }
    DispatcherQueue DispatcherQueue { get; }
    void BindDocument(SubtitleDocument document);
    void SetSubtitleDisplayMode(SubtitleDisplayMode displayMode, bool refreshOverlay);
    void ShowSubtitlePanel();
    void DrawTimeline();
    void ScheduleSubtitleOverlaySync(bool force = false);
    void ScheduleGeneratedSubtitleUiRefresh();
    void EnableGeneratedSubtitleOverlay();
    void ShowLiveSubtitle(SubtitleCue? cue);
    void ExecuteSubtitleCommand(IUndoableSubtitleCommand command);
    void SetStatus(string message);
    void SetAiOperationRunning(bool running);
    Task<ContentDialogResult> ShowDialogAsync(string title, object content, string primaryText);
    Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog);
    Task ShowMessageAsync(string title, string message);
}

/// <summary>
/// Coordinates ASR, real-time translation, transcript summaries, cancellation, and retries.
/// UI rendering is expressed through <see cref="IAiWorkflowHost"/> instead of window controls.
/// </summary>
internal sealed class AiWorkflowController : IAsyncDisposable
{
    private static readonly TimeSpan AutomaticStartDelay = TimeSpan.FromSeconds(2);
    private readonly IAiWorkflowHost _host;
    private readonly MpvPlaybackEngine _playback;
    private CrispAsrModels? _models;
    private long? _restartPosition;
    private readonly AiProgressTracker _combinedProgress = new();
    private readonly RemoteMediaDownloadService _remoteMediaDownloader = new();
    private CancellationTokenSource? _operationCancellation;
    private CancellationTokenSource? _seekRestartCancellation;
    private Task? _pipelineTask;
    private Task? _summaryTask;
    private SummaryKind _activeSummaryKind = SummaryKind.Short;
    private AiRetryRequest? _retryableOperation;
    private readonly SubtitleGenerationState _generation = new();
    private bool _translationCompleted;

    public AiWorkflowController(IAiWorkflowHost host, MpvPlaybackEngine playback, bool generateEnabled, bool translateEnabled)
    {
        _host = host;
        _playback = playback;
        GenerateEnabled = generateEnabled;
        TranslateEnabled = translateEnabled;
        _combinedProgress.ProgressChanged += OnCombinedProgressChanged;
    }

    public AsrWorkerState AsrState => _models?.Asr.State ?? AsrWorkerState.NotStarted;
    public bool GenerateEnabled { get; private set; }
    public bool TranslateEnabled { get; private set; }
    public bool IsSeekRestartPending => _seekRestartCancellation is not null || _restartPosition.HasValue;
    private bool HasPendingSubtitleWork(long? requestedStartMicroseconds) =>
        !_host.IsSubtitleDiscoveryPending && !_host.Document.HasCompletedFileSubtitles &&
        (GenerateEnabled && _generation.NeedsGeneration(requestedStartMicroseconds) || TranslateEnabled && !_translationCompleted);

    public void UpdateModes(bool generateEnabled, bool translateEnabled)
    {
        GenerateEnabled = generateEnabled;
        TranslateEnabled = translateEnabled;
    }

    public void ResetForMedia()
    {
        _generation.Reset();
        _translationCompleted = false;
    }

    public void ResetTranslation() => _translationCompleted = false;

    public void RequestSubtitleGeneration(bool enabled)
    {
        GenerateEnabled = enabled;
        _host.Settings.Asr.GenerateSubtitles = enabled;
        if (!enabled || _host.Document.HasCompletedFileSubtitles) return;
        ResetForMedia();
        StartPipeline();
    }

    public void RequestTranslation(bool enabled)
    {
        TranslateEnabled = enabled;
        _host.Settings.Llm.TranslateSubtitles = enabled;
        if (!enabled || _host.Document.HasCompletedFileSubtitles) return;
        _host.SetSubtitleDisplayMode(SubtitleDisplayMode.Translation, refreshOverlay: false);
        _translationCompleted = false;
        StartPipeline();
    }

    public void StartPipeline(long? requestedStartMicroseconds = null, bool waitForMediaReady = false, bool continueExistingResults = false)
    {
        if (!HasPendingSubtitleWork(requestedStartMicroseconds)) return;
        if (_pipelineTask is { IsCompleted: false } || _operationCancellation is not null) return;
        SetRetryableOperation(null);
        _pipelineTask = RunPipelineAsync(requestedStartMicroseconds, waitForMediaReady, continueExistingResults);
    }

    private void RequestCancellation()
    {
        if (_operationCancellation is null) return;
        if (_pipelineTask is { IsCompleted: false }) _host.SetStatus(L("StatusAiCancelling"));
        _operationCancellation.Cancel();
    }

    public async Task CancelAsync()
    {
        CancelPendingSeekRestart();
        var operations = new[] { _pipelineTask, _summaryTask };
        RequestCancellation();
        foreach (var operation in operations)
        {
            if (operation is null || operation.IsCompleted) continue;
            try { await operation; }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                await AppLog.WriteAsync("warning", "ai", "AI_CANCEL_WAIT_ERROR", exception.Message, exception);
            }
        }
    }

    public void ScheduleRestartAfterSeek(TimeSpan requestedPosition)
    {
        CancelPendingSeekRestart();
        var maximum = _playback.Duration > TimeSpan.Zero ? _playback.Duration : TimeSpan.MaxValue;
        var position = requestedPosition < TimeSpan.Zero ? TimeSpan.Zero : requestedPosition > maximum ? maximum : requestedPosition;
        var start = position.Ticks / 10;
        if (!HasPendingSubtitleWork(start)) return;
        var cancellation = new CancellationTokenSource();
        _seekRestartCancellation = cancellation;
        RefreshOperationMenus();
        _ = RestartAfterSeekAsync(cancellation, start);
    }

    public void CancelPendingSeekRestart()
    {
        _restartPosition = null;
        var cancellation = _seekRestartCancellation;
        _seekRestartCancellation = null;
        RefreshOperationMenus();
        if (cancellation is null) return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    public void CancelWithRetry()
    {
        CancelPendingSeekRestart();
        if (_operationCancellation is null) return;
        var kind = _summaryTask is { IsCompleted: false } ? AiRetryOperationKind.Summary : AiRetryOperationKind.SubtitlePipeline;
        SetRetryableOperation(new AiRetryRequest(kind, _activeSummaryKind, _host.Document, _playback.CurrentSource));
        RequestCancellation();
    }

    public async Task RetryAsync()
    {
        if (_operationCancellation is not null || IsSeekRestartPending) return;
        var retry = _retryableOperation;
        if (retry is null || !IsRetryStillValid(retry))
        {
            StartPipeline(continueExistingResults: true);
            return;
        }
        SetRetryableOperation(null);
        if (!IsRetryStillValid(retry)) return;
        try
        {
            await CancelAsync();
            if (retry.Kind == AiRetryOperationKind.Summary)
            {
                var track = _host.Document.ActiveTrack;
                if (track is null || track.Cues.Count == 0 || string.IsNullOrWhiteSpace(_host.Settings.Llm.Model)) return;
                await RunSummaryWithTrackingAsync(track, retry.SummaryKind);
                return;
            }
            if (GenerateEnabled || TranslateEnabled) StartPipeline(continueExistingResults: true);
        }
        catch (Exception exception)
        {
            await AppLog.WriteAsync("warning", "ai", "AI_RETRY_ERROR", exception.Message, exception);
        }
    }

    public async Task SummarizeAsync()
    {
        var track = _host.Document.ActiveTrack;
        if (track is null || track.Cues.Count == 0)
        {
            await _host.ShowMessageAsync(L("SummaryTitle"), L("LoadSubtitlesFirst"));
            return;
        }
        if (string.IsNullOrWhiteSpace(_host.Settings.Llm.Model))
        {
            await _host.ShowMessageAsync(L("LlmModelMissingTitle"), L("LlmModelMissingMessage"));
            return;
        }
        if (_operationCancellation is not null) return;
        var choices = new ComboBox
        {
            Header = L("SummaryStyleHeader"), MinWidth = 300,
            ItemsSource = Enum.GetValues<SummaryKind>(), SelectedIndex = 0
        };
        if (await _host.ShowDialogAsync(L("SummarizeTranscriptTitle"), choices, L("SummarizeButton")) != ContentDialogResult.Primary) return;
        await RunSummaryWithTrackingAsync(track, (SummaryKind)(choices.SelectedItem ?? SummaryKind.Short));
    }

    private async Task RestartAfterSeekAsync(CancellationTokenSource cancellation, long requestedStartMicroseconds)
    {
        var token = cancellation.Token;
        try
        {
            // Coalesce slider changes without imposing the media-open delay.
            await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            if (!HasPendingSubtitleWork(requestedStartMicroseconds)) return;
            if (_pipelineTask is { IsCompleted: false } running)
            {
                if (_operationCancellation is not null)
                {
                    // The current pass owns the models until its last native call returns.
                    _restartPosition = requestedStartMicroseconds;
                    RequestCancellation();
                    return;
                }
                await running.WaitAsync(token);
            }
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_seekRestartCancellation, cancellation)) return;
            StartPipeline(requestedStartMicroseconds);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_seekRestartCancellation, cancellation)) _seekRestartCancellation = null;
            RefreshOperationMenus();
            cancellation.Dispose();
        }
    }

    private async Task RunPipelineAsync(long? requestedStartMicroseconds, bool waitForMediaReady, bool continueExistingResults)
    {
        await using var models = new CrispAsrModels();
        _models = models;
        try
        {
            await RunPipelinePassAsync(requestedStartMicroseconds, waitForMediaReady, continueExistingResults);
            while (_restartPosition is { } position)
            {
                _restartPosition = null;
                await RunPipelinePassAsync(position, waitForMediaReady: false, continueExistingResults: false);
            }
        }
        finally
        {
            _models = null;
            RefreshOperationMenus();
        }
    }

    private async Task RunPipelinePassAsync(long? requestedStartMicroseconds, bool waitForMediaReady, bool continueExistingResults)
    {
        if (!HasPendingSubtitleWork(requestedStartMicroseconds)) return;
        if (_operationCancellation is not null) return;
        var generate = GenerateEnabled && _generation.NeedsGeneration(requestedStartMicroseconds);
        var translate = TranslateEnabled && !_translationCompleted;
        if (!generate && !translate) return;
        if (_playback.CurrentSource is not { } source ||
            !File.Exists(source) && !(Uri.TryCreate(source, UriKind.Absolute, out var remoteUri) && remoteUri.Scheme is "http" or "https"))
        {
            _host.SetStatus(L("AutomaticSubtitlesOpenMedia"));
            return;
        }
        // Playback transcribes the file ahead of the playhead unless Gemini 4 Live
        // Translate is selected. The CrispASR translation engine keeps that fast
        // file-based flow and only swaps the text translator for Hy-MT3.
        var liveTranslate = _host.Settings.Llm.MediaEngine == LiveTranslateMode.GeminiLiveTranslate;
        var liveGeneration = generate && liveTranslate;
        if (generate && !liveTranslate && !File.Exists(AsrRuntimePaths.CrispAsrDllPath))
        {
            _host.SetStatus(L("AsrInstallRequiredMessage"));
            return;
        }

        _operationCancellation = new CancellationTokenSource();
        RefreshOperationMenus();
        var combineProgress = generate && translate;
        if (combineProgress) _combinedProgress.Begin();
        string? temporaryInput = null;
        RemoteMediaStream? remote = null;
        var translating = false;
        try
        {
            var token = _operationCancellation.Token;
            if (waitForMediaReady)
            {
                await Task.Delay(AutomaticStartDelay, token);
                token.ThrowIfCancellationRequested();
                if (!string.Equals(_playback.CurrentSource, source, StringComparison.OrdinalIgnoreCase) ||
                    _playback.State is not (PlaybackState.Playing or PlaybackState.Paused)) return;
            }
            if (!HasPendingSubtitleWork(requestedStartMicroseconds)) return;
            var startMicroseconds = waitForMediaReady ? 0 : requestedStartMicroseconds ?? _host.CurrentPlaybackPositionMicroseconds;
            var preserveExisting = continueExistingResults || requestedStartMicroseconds.HasValue && !waitForMediaReady;
            if (generate)
            {
                if (!File.Exists(source) && _playback.GetSelectedAudioTrack()?.IsExternal != true &&
                    _host.CurrentHttpHeaders is { Count: > 0 } headers)
                {
                    _host.SetStatus(L("StatusPreparingRemoteAsr"));
                    var network = _host.Settings.Network;
                    remote = await RemoteMediaStream.TryOpenAsync(source, headers, network.Proxy,
                        network.TimeoutSeconds, token, _host.CreateRemoteMediaHttpHandler());
                    if (remote is not null) source = remote.Input;
                    else
                    {
                        temporaryInput = await _remoteMediaDownloader.DownloadAsync(source, headers, network.Proxy,
                            network.TimeoutSeconds, token, _host.CreateRemoteMediaHttpHandler());
                        source = temporaryInput;
                    }
                }
                if (liveTranslate)
                {
                    // Live captions arrive while the file plays, so generation only
                    // completes once the stream reaches the end of the audio.
                    if (!preserveExisting) startMicroseconds = Math.Max(startMicroseconds, _host.CurrentPlaybackPositionMicroseconds);
                    _translationCompleted = await GenerateLiveSubtitlesAsync(
                        source, startMicroseconds, token, preserveExisting);
                    if (_translationCompleted) _generation.CompleteFrom(startMicroseconds);
                }
                else
                {
                    _translationCompleted = await GenerateSubtitlesAsync(source, startMicroseconds, token, preserveExisting);
                    _generation.CompleteFrom(startMicroseconds);
                }
            }
            if (!liveGeneration && TranslateEnabled && !_translationCompleted)
            {
                translating = true;
                _translationCompleted = await TranslateSubtitlesAsync(
                    startMicroseconds, token, includeAllMissing: preserveExisting && !continueExistingResults);
            }
        }
        catch (OperationCanceledException)
        {
            _host.SetStatus(L(translating ? "StatusTranslationCancelled" : "StatusSubtitleGenerationCancelled"));
        }
        catch (AsrWorkerException exception)
        {
            _host.SetStatus($"{exception.Code}: {exception.Message}");
            await AppLog.WriteAsync("error", "asr", exception.Code, exception.Message, exception);
        }
        catch (Exception exception)
        {
            _host.SetStatus($"AI_ERROR: {exception.Message}");
            await AppLog.WriteAsync("error", "ai", "AI_PIPELINE_ERROR", exception.Message, exception);
        }
        finally
        {
            if (remote is not null)
            {
                try { await remote.DisposeAsync(); }
                catch (Exception error)
                {
                    await AppLog.WriteAsync("warning", "asr", "REMOTE_STREAM_CLOSE_ERROR", error.Message, error);
                }
            }
            if (temporaryInput is not null)
                try { File.Delete(temporaryInput); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            if (combineProgress) _combinedProgress.End();
            _operationCancellation?.Dispose();
            _operationCancellation = null;
            RefreshOperationMenus();
        }
    }

    private async Task<bool> GenerateSubtitlesAsync(string source, long startMicroseconds, CancellationToken token, bool preserveExisting)
    {
        // Snapshot the selected track for this run before model loading can yield.
        var selectedAudio = _playback.GetSelectedAudioTrack();
        var audioTracks = selectedAudio is null ? Array.Empty<MediaTrack>() : new[] { selectedAudio };
        var audio = AsrAudioTrackSelection.Resolve(source, audioTracks);
        var document = preserveExisting ? _host.Document : new SubtitleDocument();
        var track = document.EnsureTrack("srt");
        if (string.IsNullOrWhiteSpace(track.Name)) track.Name = AsrModelCatalog.Resolve(_host.Settings.Asr.ModelId).DisplayName;
        var generationStart = preserveExisting ? FindGenerationStartMicroseconds(track, startMicroseconds) : Math.Max(0, startMicroseconds);
        var translateGeneratedCues = TranslateEnabled;

        _host.SetStatus(L("StatusStartingAsr"));
        var settings = _host.Settings;
        var runtimeDirectory = AsrRuntimePaths.GetCrispAsrRuntimeDirectory(settings.Asr.CrispAsrRuntimeDirectory);
        var models = _models!;
        _host.SetStatus(L("StatusLoadingAsr"));
        var acceptingLoadProgress = true;
        var loadProgress = new Progress<AsrEvent>(update => { if (acceptingLoadProgress) UpdateAsrModelProgress(update); });
        try
        {
            await models.LoadAsrAsync(runtimeDirectory, settings.Asr.ModelPath!, settings.Asr.AlignerPath,
                settings.Asr.Device.ToString(), settings.Asr.Precision.ToString(), loadProgress, token);
            token.ThrowIfCancellationRequested();
        }
        finally { acceptingLoadProgress = false; }

        if (!preserveExisting) _host.BindDocument(document);
        else if (!ReferenceEquals(_host.Document, document)) return false;

        var displayMode = preserveExisting && _host.CurrentSubtitleDisplayMode is { } existingDisplayMode
            ? existingDisplayMode
            : TranslateEnabled ? SubtitleDisplayMode.Translation : SubtitleDisplayMode.Original;
        _host.SetSubtitleDisplayMode(displayMode, refreshOverlay: false);
        _host.ShowSubtitlePanel();
        SetSubtitleGenerationStatus(0);
        _host.EnableGeneratedSubtitleOverlay();

        var durationMicroseconds = Math.Max(0, _playback.Duration.Ticks / 10);
        if (preserveExisting && durationMicroseconds > 0 && generationStart >= durationMicroseconds)
        {
            await DispatchSubtitleUiAsync(() =>
            {
                _host.DrawTimeline();
                if (translateGeneratedCues)
                {
                    _combinedProgress.CompleteSubtitle();
                    var translatedCount = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
                    if (track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText)))
                        _combinedProgress.CompleteTranslation(translatedCount, track.Cues.Count);
                    else if (!_combinedProgress.UpdateTranslation(translatedCount, track.Cues.Count))
                        _host.SetStatus(F("StatusTranslated", translatedCount));
                }
                else _host.SetStatus(F("StatusGeneratedSubtitles", track.Cues.Count));
            }, document, token);
            return !translateGeneratedCues || track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        }

        var useCrispAsr = UseCrispAsrTranslation;
        var translationQueue = useCrispAsr
            ? Channel.CreateBounded<SubtitleCue>(new BoundedChannelOptions(LiveTranslationQueue.MaximumRequests)
                { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait })
            : Channel.CreateUnbounded<SubtitleCue>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        // The CrispASR engine keeps the fast file-based ASR flow and translates
        // each generated cue with the in-process Hy-MT3 chat model instead of a
        // cloud text LLM, so upcoming subtitles are ready ahead of playback.
        var translationTask = useCrispAsr
            ? TranslateGeneratedCuesWithCrispAsrAsync(translationQueue, document, track, token)
            : TranslateGeneratedCuesRealtimeAsync(translationQueue.Reader, document, track, token);
        var translatedCountResult = 0;
        var segmentation = settings.Subtitle.Segmentation;
        var options = new AsrSegmentationOptions(segmentation.MinimumCueSeconds, segmentation.MaximumCueSeconds,
            segmentation.MaximumLines, segmentation.TargetCharactersPerLine, segmentation.SilenceSplitSeconds,
            segmentation.MaximumCharactersPerSecond);
        var generationCompleted = false;
        try
        {
            // A cancelled translation queue may have left the current cue untranslated.
            if (preserveExisting && translateGeneratedCues)
            {
                foreach (var existing in track.Cues.Where(c => c.EndMicroseconds > startMicroseconds &&
                    c.StartMicroseconds < generationStart && string.IsNullOrWhiteSpace(c.TranslatedText)).ToArray())
                    await translationQueue.Writer.WriteAsync(existing, token);
            }
            await foreach (var result in models.Asr.TranscribeFileAsync(audio.Input, settings.Asr.Language,
                settings.Asr.ChunkDurationSeconds, settings.Asr.UseVad, options, generationStart, token,
                audio.StreamIndex, durationMicroseconds).ConfigureAwait(false))
            {
                if (!ReferenceEquals(_host.Document, document)) throw new OperationCanceledException(token);
                if (result.Event == "progress" && result.Progress is { } progress)
                    await DispatchSubtitleUiAsync(() => SetSubtitleGenerationStatus(progress), document, token);
                if (result.Event != "segment" || result.Segment is not { } segment) continue;
                var cue = new SubtitleCue
                {
                    StartMicroseconds = segment.StartMicroseconds, EndMicroseconds = segment.EndMicroseconds,
                    Text = segment.Text, Confidence = segment.Confidence,
                    Source = SubtitleCueSource.AutomaticSpeechRecognition
                };
                var added = false;
                await DispatchSubtitleUiAsync(() =>
                {
                    if (IsAlreadyGeneratedCue(track, segment)) return;
                    track.InsertChronologically(cue);
                    added = true;
                    _host.ScheduleGeneratedSubtitleUiRefresh();
                }, document, token);
                // Saved cues must remain separate. Apply backpressure outside the UI callback.
                if (added) await translationQueue.Writer.WriteAsync(cue, token).ConfigureAwait(false);
            }
            generationCompleted = true;
            // Preserve ASR completion even if seeking cancels the remaining translation.
            await DispatchSubtitleUiAsync(() => _generation.CompleteFrom(startMicroseconds), document, token);
        }
        catch (ChannelClosedException) when (token.IsCancellationRequested)
        {
            // A cancelled consumer can close the channel before a blocked write observes its token.
            throw new OperationCanceledException(token);
        }
        finally
        {
            translationQueue.Writer.TryComplete();
            if (generationCompleted && translateGeneratedCues) _combinedProgress.CompleteSubtitle();
            if (token.IsCancellationRequested)
            {
                try { await translationTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    await AppLog.WriteAsync("warning", "translation", "TRANSLATION_CANCEL_WAIT_ERROR", exception.Message, exception);
                }
            }
            else translatedCountResult = await translationTask.ConfigureAwait(false);
        }
        if (!ReferenceEquals(_host.Document, document)) return false;
        await DispatchSubtitleUiAsync(() =>
        {
            SubtitleDocument.Sort(track);
            document.MarkDirty();
            _host.DrawTimeline();
            _host.ScheduleSubtitleOverlaySync(force: true);
            var completedTranslations = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
            if (translateGeneratedCues)
            {
                if (track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText)))
                    _combinedProgress.CompleteTranslation(completedTranslations, track.Cues.Count);
                else if (!_combinedProgress.UpdateTranslation(completedTranslations, track.Cues.Count))
                    _host.SetStatus(F("StatusTranslated", translatedCountResult));
            }
            else _host.SetStatus(translatedCountResult > 0
                ? F("StatusTranslated", translatedCountResult)
                : F("StatusGeneratedSubtitles", track.Cues.Count));
        }, document, token);
        return !translateGeneratedCues || track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
    }

    /// <summary>
    /// Streams the playing audio through Gemini 4 Live Translate and records each
    /// translated segment as a cue as soon as it arrives. Unlike the local ASR
    /// pipeline the work follows the playback clock, so captions appear live and
    /// the document grows while the file plays.
    /// </summary>
    private async Task<bool> GenerateLiveSubtitlesAsync(string source, long startMicroseconds,
        CancellationToken token, bool preserveExisting)
    {
        // Gemini live captions run only when a Google API key and FFmpeg are available;
        // neither the local Qwen3 model nor a text LLM is needed.
        var apiKey = new WindowsCredentialService().Read(CredentialIdentifier.ForLlm("Google"))?.Secret;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _host.SetStatus(L("GeminiLiveApiKeyMissingMessage"));
            return false;
        }
        // FFmpeg decodes the selected track for the Live session. An ASR install
        // skips the local copy when FFmpeg is already on PATH, so fall back to PATH
        // like the local ASR pipeline instead of asking for an ASR install.
        var ffmpeg = AsrRuntimePaths.TryGetFfmpegPath(_host.Settings.Asr.CrispAsrRuntimeDirectory) ?? "ffmpeg";

        var selectedAudio = _playback.GetSelectedAudioTrack();
        var audioTracks = selectedAudio is null ? Array.Empty<MediaTrack>() : new[] { selectedAudio };
        var audio = AsrAudioTrackSelection.Resolve(source, audioTracks);
        var document = preserveExisting ? _host.Document : new SubtitleDocument();
        var track = document.EnsureTrack("srt");
        if (string.IsNullOrWhiteSpace(track.Name) || string.Equals(track.Name, "Default", StringComparison.Ordinal))
            track.Name = "Gemini 4 Live Translate";
        if (!preserveExisting) _host.BindDocument(document);
        else if (!ReferenceEquals(_host.Document, document)) return false;

        var displayMode = preserveExisting && _host.CurrentSubtitleDisplayMode is { } existingDisplayMode
            ? existingDisplayMode
            : TranslateEnabled ? SubtitleDisplayMode.Translation : SubtitleDisplayMode.Original;
        _host.SetSubtitleDisplayMode(displayMode, refreshOverlay: false);
        _host.ShowSubtitlePanel();
        _host.EnableGeneratedSubtitleOverlay();

        var model = string.IsNullOrWhiteSpace(_host.Settings.Llm.GeminiLiveModel)
            ? GeminiLiveTranslateClient.DefaultModel
            : _host.Settings.Llm.GeminiLiveModel.Trim();
        var targetLanguage = LiveTranslateLanguages.Resolve(_host.Settings.Llm.TranslationLanguage);
        var sourceLanguage = string.Equals(_host.Settings.Asr.Language, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : LiveTranslateLanguages.TryResolve(_host.Settings.Asr.Language, out var languageCode) ? languageCode : null;
        // Translation-only display has no interim source text to show, so stream
        // further ahead of playback; the translation is then usually ready when the
        // dialogue is actually heard instead of seconds behind it.
        var lead = displayMode == SubtitleDisplayMode.Translation
            ? 2_000_000L
            : GeminiLivePlaybackCaptionController.DefaultLeadMicroseconds;
        var options = new GeminiLivePlaybackOptions(
            ffmpeg, audio.Input, audio.StreamIndex, startMicroseconds, apiKey, model, targetLanguage, sourceLanguage,
            () => _host.CurrentPlaybackPositionMicroseconds,
            () => _playback.State,
            message => _ = AppLog.WriteAsync("info", "captions", "GEMINI_LIVE_PLAYBACK", message),
            lead);

        _host.SetStatus(L("StatusGeminiLiveStreaming"));
        var controller = new GeminiLivePlaybackCaptionController();
        try
        {
            await foreach (var update in controller.RunAsync(options, token).ConfigureAwait(false))
            {
                var liveUpdate = update;
                await DispatchSubtitleUiAsync(() =>
                {
                    // Interim hypotheses replace each other like Windows captions;
                    // only the finalized segment is recorded in the document.
                    // Translation-only display keeps the previous caption until the
                    // translation arrives instead of flashing the source text.
                    if (liveUpdate.IsFinal || ShouldShowLiveCaption(liveUpdate.Cue))
                        _host.ShowLiveSubtitle(liveUpdate.Cue);
                    if (!liveUpdate.IsFinal || IsAlreadyGeneratedCue(track, liveUpdate.Cue)) return;
                    track.InsertChronologically(liveUpdate.Cue);
                    document.MarkDirty();
                    _host.ScheduleGeneratedSubtitleUiRefresh();
                }, document, token, DispatcherQueuePriority.Normal).ConfigureAwait(false);
            }
        }
        finally
        {
            await DispatchSubtitleUiAsync(() =>
            {
                _host.ShowLiveSubtitle(null);
                if (track.Cues.Count > 0) _host.SetStatus(F("StatusGeneratedSubtitles", track.Cues.Count));
                _host.DrawTimeline();
                _host.ScheduleSubtitleOverlaySync(force: true);
            }, document, CancellationToken.None).ConfigureAwait(false);
        }
        await AppLog.WriteAsync("info", "captions", "GEMINI_LIVE_PLAYBACK_STOPPED",
            $"Live subtitles stopped at {_host.CurrentPlaybackPositionMicroseconds} microseconds with {track.Cues.Count} cues.");
        return controller.ReachedEnd;
    }



    private async Task<int> TranslateGeneratedCuesRealtimeAsync(
        ChannelReader<SubtitleCue> reader, SubtitleDocument targetDocument, SubtitleTrack track,
        CancellationToken cancellationToken)
    {
        const int batchSize = 10;
        var pending = new List<SubtitleCue>(batchSize);
        DateTimeOffset? firstPendingAt = null;
        ILlmProvider? provider = null;
        IDisposable? disposable = null;
        LlmService? service = null;
        var translatedCount = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (reader.TryRead(out var cue))
                {
                    pending.Add(cue);
                    firstPendingAt ??= DateTimeOffset.UtcNow;
                }
                if (pending.Count == 0)
                {
                    if (reader.Completion.IsCompleted) break;
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
                if (!TranslateEnabled)
                {
                    if (reader.Completion.IsCompleted) break;
                    await Task.Delay(100, cancellationToken);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(_host.Settings.Llm.Model))
                    throw new InvalidOperationException(L("LlmModelMissingMessage"));

                var waitRemaining = TimeSpan.FromMilliseconds(750) - (DateTimeOffset.UtcNow - firstPendingAt!.Value);
                if (pending.Count < batchSize && !reader.Completion.IsCompleted && waitRemaining > TimeSpan.Zero)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(100, waitRemaining.TotalMilliseconds)), cancellationToken);
                    continue;
                }

                provider ??= CreateLlmProvider();
                disposable ??= provider as IDisposable;
                service ??= new LlmService(provider, _host.Settings.Llm.Model, _host.Settings.Llm.ThinkingLevel);
                var batch = pending.Take(batchSize).ToArray();
                pending.RemoveRange(0, batch.Length);
                firstPendingAt = pending.Count > 0 ? DateTimeOffset.UtcNow : null;
                var cuesById = batch.ToDictionary(cue => cue.Id);
                var translatedBeforeBatch = translatedCount;
                SetTranslationProgressStatus(translatedCount, Math.Max(translatedCount + batch.Length, track.Cues.Count));
                var translated = await service.TranslateAsync(batch, _host.Settings.Llm.TranslationLanguage,
                    batchCompleted: (result, token) => ApplyTranslationBatchAsync(targetDocument,
                        new TranslationBatch(result.Items, translatedBeforeBatch + result.Completed,
                            Math.Max(translatedBeforeBatch + result.Completed, track.Cues.Count)), cuesById, token),
                    batchSize: batchSize, contextCues: track.Cues.ToArray(), cancellationToken: cancellationToken);
                translatedCount += translated.Count;
                await AppLog.WriteAsync("info", "translation", "TRANSLATION_BATCH_COMPLETED",
                    $"Realtime translation completed {translatedCount} cues; {pending.Count} queued.");
            }
            return translatedCount;
        }
        finally { disposable?.Dispose(); }
    }

    /// <summary>
    /// Translates each generated cue with the in-process Hy-MT3 chat model as
    /// soon as the file-based ASR produces it. Keeping the file-based ASR means
    /// the whole transcript is generated ahead of the playhead; only the text
    /// translator changes, so upcoming subtitles are ready quickly.
    /// </summary>
    private async Task<int> TranslateGeneratedCuesWithCrispAsrAsync(
        Channel<SubtitleCue> queue, SubtitleDocument targetDocument, SubtitleTrack track,
        CancellationToken cancellationToken)
    {
        var history = _host.Settings.Llm.HyMtSubtitleContext ? new HyMtSubtitleContext() : null;
        CrispAsrChatTranslator? translator = null;
        var translatedCount = 0;
        try
        {
            await foreach (var cue in queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!TranslateEnabled) continue;
                // Load Hy-MT3 lazily so generating subtitles without translation
                // never touches the translation model.
                translator ??= await GetCrispAsrTranslatorAsync(cancellationToken).ConfigureAwait(false);
                var translated = await translator.TranslateAsync(cue.Text, cancellationToken, history?.Advance(cue)).ConfigureAwait(false);
                if (translated.Length == 0) continue;
                translatedCount++;
                var batch = new TranslationBatch(
                    new Dictionary<Guid, string> { [cue.Id] = translated },
                    translatedCount, Math.Max(translatedCount, track.Cues.Count));
                await ApplyTranslationBatchAsync(targetDocument, batch,
                    new Dictionary<Guid, SubtitleCue> { [cue.Id] = cue }, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Release a producer blocked on a full queue if the translator fails.
            queue.Writer.TryComplete();
        }
        await AppLog.WriteAsync("info", "translation", "TRANSLATION_BATCH_COMPLETED",
            $"Hy-MT3 translated {translatedCount} generated cues.");
        return translatedCount;
    }

    private async Task<bool> TranslateSubtitlesAsync(long startMicroseconds, CancellationToken cancellationToken, bool includeAllMissing)
    {
        // The CrispASR engine translates through the in-process Hy-MT3 chat
        // session instead of the configured text LLM provider.
        if (UseCrispAsrTranslation)
            return await TranslateSubtitlesWithCrispAsrAsync(startMicroseconds, cancellationToken, includeAllMissing);
        var targetDocument = _host.Document;
        var track = targetDocument.ActiveTrack;
        if (track is null || track.Cues.Count == 0)
        {
            _host.SetStatus(L("LoadSubtitlesFirst"));
            return false;
        }
        if (string.IsNullOrWhiteSpace(_host.Settings.Llm.Model))
        {
            _host.SetStatus(L("LlmModelMissingMessage"));
            return false;
        }
        var cues = track.Cues
            .Where(cue => string.IsNullOrWhiteSpace(cue.TranslatedText) &&
                          (includeAllMissing || cue.EndMicroseconds > startMicroseconds))
            .OrderBy(cue => cue.EndMicroseconds <= startMicroseconds)
            .ThenBy(cue => cue.StartMicroseconds)
            .ToArray();
        _host.SetSubtitleDisplayMode(SubtitleDisplayMode.Translation, refreshOverlay: false);
        if (cues.Length == 0)
        {
            _host.ScheduleSubtitleOverlaySync(force: true);
            var existingCount = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
            if (track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText)))
                _combinedProgress.CompleteTranslation(existingCount, track.Cues.Count);
            else if (!_combinedProgress.UpdateTranslation(existingCount, track.Cues.Count))
                _host.SetStatus(F("StatusTranslated", 0));
            return track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        }

        _host.EnableGeneratedSubtitleOverlay();
        var translatedBefore = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        SetTranslationProgressStatus(translatedBefore, track.Cues.Count);
        var provider = CreateLlmProvider();
        using var disposable = provider as IDisposable;
        var service = new LlmService(provider, _host.Settings.Llm.Model, _host.Settings.Llm.ThinkingLevel);
        var cuesById = cues.ToDictionary(cue => cue.Id);
        var translated = await service.TranslateAsync(cues, _host.Settings.Llm.TranslationLanguage,
            batchCompleted: (batch, token) => ApplyTranslationBatchAsync(targetDocument,
                new TranslationBatch(batch.Items, translatedBefore + batch.Completed, track.Cues.Count), cuesById, token),
            contextCues: track.Cues.ToArray(),
            cancellationToken: cancellationToken);
        if (!ReferenceEquals(_host.Document, targetDocument)) return false;
        _host.ScheduleSubtitleOverlaySync(force: true);
        var translatedCount = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        if (cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText)))
            _combinedProgress.CompleteTranslation(translatedCount, track.Cues.Count);
        else if (!_combinedProgress.UpdateTranslation(translatedCount, track.Cues.Count))
            _host.SetStatus(F("StatusTranslated", translated.Count));
        await AppLog.WriteAsync("info", "translation", "TRANSLATION_COMPLETED",
            $"Translated {translated.Count} cues from {startMicroseconds} microseconds using {_host.Settings.Llm.Provider}.");
        return cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
    }

    /// <summary>
    /// Translates existing cues with the in-process Hy-MT3 chat model. Used when
    /// the CrispASR translation engine is selected, so no text LLM provider or
    /// API key is required.
    /// </summary>
    private async Task<bool> TranslateSubtitlesWithCrispAsrAsync(long startMicroseconds,
        CancellationToken cancellationToken, bool includeAllMissing)
    {
        var targetDocument = _host.Document;
        var track = targetDocument.ActiveTrack;
        if (track is null || track.Cues.Count == 0)
        {
            _host.SetStatus(L("LoadSubtitlesFirst"));
            return false;
        }
        var cues = track.Cues
            .Where(cue => string.IsNullOrWhiteSpace(cue.TranslatedText) &&
                          (includeAllMissing || cue.EndMicroseconds > startMicroseconds))
            .OrderBy(cue => cue.EndMicroseconds <= startMicroseconds)
            .ThenBy(cue => cue.StartMicroseconds)
            .ToArray();
        _host.SetSubtitleDisplayMode(SubtitleDisplayMode.Translation, refreshOverlay: false);
        if (cues.Length == 0)
        {
            _host.ScheduleSubtitleOverlaySync(force: true);
            var existingCount = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
            if (track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText)))
                _combinedProgress.CompleteTranslation(existingCount, track.Cues.Count);
            else if (!_combinedProgress.UpdateTranslation(existingCount, track.Cues.Count))
                _host.SetStatus(F("StatusTranslated", 0));
            return track.Cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        }

        _host.EnableGeneratedSubtitleOverlay();
        var translatedBefore = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        SetTranslationProgressStatus(translatedBefore, track.Cues.Count);
        var contexts = _host.Settings.Llm.HyMtSubtitleContext ? HyMtSubtitleContext.Build(track.Cues) : null;
        var translator = await GetCrispAsrTranslatorAsync(cancellationToken);
        var translated = 0;
        foreach (var cue in cues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = await translator.TranslateAsync(cue.Text, cancellationToken, contexts?.GetValueOrDefault(cue.Id)).ConfigureAwait(false);
            if (text.Length == 0) continue;
            translated++;
            var batch = new TranslationBatch(
                new Dictionary<Guid, string> { [cue.Id] = text },
                translatedBefore + translated, track.Cues.Count);
            await ApplyTranslationBatchAsync(targetDocument, batch,
                new Dictionary<Guid, SubtitleCue> { [cue.Id] = cue }, cancellationToken).ConfigureAwait(false);
        }
        if (!ReferenceEquals(_host.Document, targetDocument)) return false;
        _host.ScheduleSubtitleOverlaySync(force: true);
        var translatedCount = track.Cues.Count(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
        if (cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText)))
            _combinedProgress.CompleteTranslation(translatedCount, track.Cues.Count);
        else if (!_combinedProgress.UpdateTranslation(translatedCount, track.Cues.Count))
            _host.SetStatus(F("StatusTranslated", translated));
        await AppLog.WriteAsync("info", "translation", "TRANSLATION_COMPLETED",
            $"Translated {translated} cues from {startMicroseconds} microseconds using Hy-MT3.");
        return cues.All(cue => !string.IsNullOrWhiteSpace(cue.TranslatedText));
    }

    private Task ApplyTranslationBatchAsync(SubtitleDocument targetDocument, TranslationBatch batch,
        IReadOnlyDictionary<Guid, SubtitleCue> cuesById, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_host.Document, targetDocument)) return Task.CompletedTask;
        if (_host.DispatcherQueue.HasThreadAccess)
        {
            Apply();
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_host.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            try { Apply(); completion.SetResult(); }
            catch (Exception exception) { completion.SetException(exception); }
        })) completion.SetException(new InvalidOperationException("The translation result could not be dispatched to the UI thread."));
        return completion.Task;

        void Apply()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_host.Document, targetDocument)) return;
            var commands = batch.Items.Where(item => cuesById.ContainsKey(item.Key))
                .Select(item => (IUndoableSubtitleCommand)new SetSubtitleTranslationCommand(
                    targetDocument, cuesById[item.Key], item.Value)).ToArray();
            if (commands.Length > 0)
                _host.ExecuteSubtitleCommand(new CompositeSubtitleCommand("Translate subtitle batch", commands));
            _host.ScheduleSubtitleOverlaySync();
            _host.ScheduleGeneratedSubtitleUiRefresh();
            SetTranslationProgressStatus(batch.Completed, batch.Total);
        }
    }

    private Task DispatchSubtitleUiAsync(Action action, SubtitleDocument targetDocument, CancellationToken cancellationToken,
        DispatcherQueuePriority priority = DispatcherQueuePriority.Low)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_host.DispatcherQueue.TryEnqueue(priority, () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReferenceEquals(_host.Document, targetDocument)) action();
                completion.TrySetResult();
            }
            catch (OperationCanceledException) { completion.TrySetCanceled(cancellationToken); }
            catch (Exception exception) { completion.TrySetException(exception); }
        })) completion.TrySetException(new InvalidOperationException("The subtitle result could not be dispatched to the UI thread."));
        return completion.Task;
    }

    private async Task RunSummaryWithTrackingAsync(SubtitleTrack track, SummaryKind summaryKind)
    {
        if (_operationCancellation is not null) return;
        SetRetryableOperation(new AiRetryRequest(AiRetryOperationKind.Summary, summaryKind, _host.Document, _playback.CurrentSource));
        _activeSummaryKind = summaryKind;
        var operation = RunSummaryAsync(track, summaryKind);
        _summaryTask = operation;
        try { await operation; }
        finally { if (ReferenceEquals(_summaryTask, operation)) _summaryTask = null; }
    }

    private async Task RunSummaryAsync(SubtitleTrack track, SummaryKind summaryKind)
    {
        using var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        RefreshOperationMenus();
        try
        {
            var provider = CreateLlmProvider();
            using var disposable = provider as IDisposable;
            var service = new LlmService(provider, _host.Settings.Llm.Model!, _host.Settings.Llm.ThinkingLevel);
            var progress = new Progress<double>(value => _host.SetStatus(F("StatusSummarizing", value)));
            var summary = await service.SummarizeAsync(track.Cues, summaryKind,
                _host.Settings.Llm.TranslationLanguage.Trim(), progress, cancellationToken: cancellation.Token);
            var width = Math.Min(480, Math.Max(240, _host.ViewWidth - 96));
            var height = Math.Clamp(_host.ViewHeight - 440, 140, 280);
            var output = new TextBlock
            {
                Text = summary, TextWrapping = TextWrapping.Wrap, Width = Math.Max(200, width - 32)
            };
            var viewer = new ScrollViewer
            {
                Content = output, Width = width, MaxWidth = width, Height = height,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollMode = ScrollMode.Auto,
                Padding = new Thickness(4, 0, 4, 0)
            };
            var copyButton = new Button
            {
                Content = new SymbolIcon(Symbol.Copy), Width = 40, Height = 40,
                Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right
            };
            ToolTipService.SetToolTip(copyButton, L("Copy.Text"));
            AutomationProperties.SetName(copyButton, L("Copy.Text"));
            copyButton.Click += (_, _) =>
            {
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(summary);
                Clipboard.SetContent(package);
            };
            var content = new StackPanel { Width = width, Spacing = 8 };
            content.Children.Add(viewer);
            content.Children.Add(copyButton);
            await _host.ShowDialogAsync(new ContentDialog
            {
                Title = L("TranscriptSummaryTitle"), Content = content, CloseButtonText = L("CloseButton")
            });
            _host.SetStatus(L("StatusSummaryComplete"));
        }
        catch (OperationCanceledException) { _host.SetStatus(L("StatusSummaryCancelled")); }
        catch (Exception exception) { await _host.ShowMessageAsync("LLM_ERROR", exception.Message); }
        finally
        {
            if (ReferenceEquals(_operationCancellation, cancellation)) _operationCancellation = null;
            RefreshOperationMenus();
        }
    }

    private void UpdateAsrModelProgress(AsrEvent update)
    {
        if (update.Stage == "download" && update.Progress is { } progress)
        {
            var model = update.Message ?? "Qwen3-ASR";
            var modelProgress = update.ModelProgress ?? progress;
            _host.SetStatus(update.TotalBytes is > 0 && update.DownloadedBytes is { } downloaded
                ? F("StatusDownloadingAsrModel", model, modelProgress, FormatDownloadSize(downloaded), FormatDownloadSize(update.TotalBytes.Value))
                : F("StatusPreparingAsrDownload", model));
            return;
        }
        if (update.Stage == "loading")
        {
            _host.SetStatus(update.ElapsedSeconds is > 0 ? $"{L("StatusLoadingAsr")} ({update.ElapsedSeconds}s)" : L("StatusLoadingAsr"));
            return;
        }
        _host.SetStatus(L("StatusLoadingAsr"));
    }

    private void SetSubtitleGenerationStatus(double progress)
    {
        if (!_combinedProgress.UpdateSubtitle(progress)) _host.SetStatus(F("StatusGeneratingSubtitles", progress));
    }

    private void SetTranslationProgressStatus(int completed, int total)
    {
        if (!_combinedProgress.UpdateTranslation(completed, total)) _host.SetStatus(F("StatusTranslating", completed, total));
    }

    private void OnCombinedProgressChanged(object? sender, AiProgressChangedEventArgs e)
    {
        void Apply()
        {
            var progress = e.Progress;
            _host.SetStatus(progress.SubtitleGenerationComplete
                ? progress.TranslationComplete
                    ? L("StatusSubtitlesAndTranslationComplete")
                    : F("StatusSubtitlesGeneratedAndTranslating", progress.TranslatedCount, progress.TranslationTotal)
                : F("StatusGeneratingSubtitlesAndTranslating", progress.SubtitleProgress,
                    progress.TranslatedCount, progress.TranslationTotal));
        }
        if (_host.DispatcherQueue.HasThreadAccess) Apply();
        else _host.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Apply);
    }

    private void SetRetryableOperation(AiRetryRequest? retry)
    {
        _retryableOperation = retry;
    }

    private void RefreshOperationMenus() =>
        _host.SetAiOperationRunning(_operationCancellation is not null || IsSeekRestartPending);

    private bool IsRetryStillValid(AiRetryRequest retry) =>
        ReferenceEquals(_host.Document, retry.Document) &&
        (retry.Kind != AiRetryOperationKind.SubtitlePipeline ||
         string.Equals(_playback.CurrentSource, retry.Source, StringComparison.OrdinalIgnoreCase));

    private bool UseCrispAsrTranslation =>
        _host.Settings.Llm.MediaEngine == LiveTranslateMode.CrispAsrLiveTranslate;

    private Task<CrispAsrChatTranslator> GetCrispAsrTranslatorAsync(CancellationToken cancellationToken)
    {
        // Validate the runtime and both GGUF files before the native chat
        // session is opened, so missing components surface as a clear error.
        var options = CrispAsrLiveTranslateOptions.Create(_host.Settings);
        return _models!.GetTranslatorAsync(options, cancellationToken);
    }

    private ILlmProvider CreateLlmProvider() =>
        new LlmProviderFactory(new WindowsCredentialService()).Create(_host.Settings.Llm.Provider);

    private static long FindGenerationStartMicroseconds(SubtitleTrack track, long requestedStartMicroseconds)
    {
        var cursor = Math.Max(0, requestedStartMicroseconds);
        foreach (var cue in track.Cues.OrderBy(cue => cue.StartMicroseconds))
        {
            if (cue.EndMicroseconds <= cursor) continue;
            if (cue.StartMicroseconds > cursor) break;
            cursor = Math.Max(cursor, cue.EndMicroseconds);
        }
        return cursor;
    }

    private static bool IsAlreadyGeneratedCue(SubtitleTrack track, AsrSegment segment)
    {
        return IsAlreadyGeneratedCue(track, segment.StartMicroseconds, segment.EndMicroseconds, segment.Text);
    }

    private static bool IsAlreadyGeneratedCue(SubtitleTrack track, SubtitleCue cue) =>
        IsAlreadyGeneratedCue(track, cue.StartMicroseconds, cue.EndMicroseconds, cue.Text);

    /// <summary>
    /// Interim text is only shown once it carries the translation when the viewer
    /// selected translation-only display, so untranslated source never appears.
    /// </summary>
    private bool ShouldShowLiveCaption(SubtitleCue cue) =>
        _host.CurrentSubtitleDisplayMode != SubtitleDisplayMode.Translation ||
        !string.IsNullOrWhiteSpace(cue.TranslatedText);

    private static bool IsAlreadyGeneratedCue(SubtitleTrack track, long startMicroseconds,
        long endMicroseconds, string text)
    {
        var start = Math.Max(0, startMicroseconds);
        var end = Math.Max(start + 1, endMicroseconds);
        var duration = end - start;
        var normalized = text.Trim();
        foreach (var existing in track.Cues)
        {
            var overlap = Math.Min(end, existing.EndMicroseconds) - Math.Max(start, existing.StartMicroseconds);
            if (overlap <= 0) continue;
            if (string.Equals(existing.Text.Trim(), normalized, StringComparison.OrdinalIgnoreCase)) return true;
            var existingDuration = Math.Max(1, existing.EndMicroseconds - existing.StartMicroseconds);
            if (overlap >= Math.Max(1, Math.Min(duration, existingDuration) / 2) &&
                overlap >= Math.Max(1, duration / 3)) return true;
        }
        return false;
    }

    private static string FormatDownloadSize(long bytes) => bytes >= 1_073_741_824
        ? $"{bytes / 1_073_741_824d:0.00} GB"
        : $"{bytes / 1_048_576d:0.0} MB";

    private static string L(string key) => Localization.LocalizationService.Get(key);
    private static string F(string key, params object[] arguments) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, L(key), arguments);

    public async ValueTask DisposeAsync()
    {
        _combinedProgress.ProgressChanged -= OnCombinedProgressChanged;
        // Only the subtitle pipeline owns native sessions. Keep the existing
        // shutdown bound for remote summaries that ignore cancellation.
        if (_summaryTask is { IsCompleted: false } && _pipelineTask is not { IsCompleted: false })
        {
            try { await CancelAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException exception)
            {
                await AppLog.WriteAsync("warning", "shutdown", "AI_PIPELINE_SHUTDOWN_TIMEOUT", exception.Message, exception);
            }
        }
        else await CancelAsync();
        _operationCancellation?.Dispose();
        _operationCancellation = null;
    }

    private enum AiRetryOperationKind { SubtitlePipeline, Summary }
    private sealed record AiRetryRequest(AiRetryOperationKind Kind, SummaryKind SummaryKind, SubtitleDocument Document, string? Source);
}
