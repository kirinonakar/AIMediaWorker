using AIMediaWorker.Asr;
using AIMediaWorker.Capture;
using AIMediaWorker.Diagnostics;
using AIMediaWorker.Llm;
using AIMediaWorker.Localization;
using AIMediaWorker.Network;
using AIMediaWorker.Settings;
using AIMediaWorker.Subtitle;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace AIMediaWorker.Views;

/// <summary>
/// Small always-on-top overlay that captions the system's output audio in real
/// time and optionally translates each finished caption. Closing the overlay
/// returns to the main window.
/// </summary>
public sealed partial class WindowsCaptionWindow : Window
{
    private readonly AsrWorkerClient _asr = new();
    private readonly AudioCaptureService _audio = new();
    private readonly LiveAsrController _liveAsr;
    private readonly LiveCaptionStabilizer _captionStabilizer = new();
    private readonly LiveTranslationQueue _translationQueue = new();
    private readonly SemaphoreSlim _settingsSaveGate = new(1, 1);
    private readonly DispatcherQueueTimer _pendingFlushTimer;
    private const int MaximumDisplayedTranslationHistoryItems = 2;
    private readonly List<string> _captionPreviousItems = [];
    private readonly List<string> _translationPreviousItems = [];
    private AppSettings _settings = new();
    private AppWindow? _appWindow;
    private Task? _shutdownTask;
    private Task? _translationTask;
    private CancellationTokenSource? _translationCancellation;
    private LlmService? _llm;
    private GeminiLiveCaptionController? _gemini;
    private CrispAsrLiveCaptionController? _crispAsr;
    private string _geminiCommittedCaption = string.Empty;
    private string _geminiInterimCaption = string.Empty;
    private string _geminiTranslation = string.Empty;
    private bool _geminiTurnActive;
    private string _pendingCommittedSource = string.Empty;
    private string _translationSourceContext = string.Empty;
    private string _latestCaptionText = string.Empty;
    private string _latestTranslationText = string.Empty;
    private bool _latestTranslationIsDraft;
    private long _latestTranslationRevision = -1;
    private long _translationRequestSequence;
    private long _translationGeneration;
    private long _translationDisplayRevision;
    private int _captionDisplayUnitCount;
    private bool _translating;
    private bool _translationOnly;
    private bool _showPrevious = true;
    private int _previousSentenceCount = 1;
    private bool _initializingControls;
    private bool _allowClose;

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    public WindowsCaptionWindow(Window owner)
    {
        InitializeComponent();
        Title = L("WindowsCaptionWindow.Title");
        AppTitleText.Text = Title;
        ExtendsContentIntoTitleBar = true;
        WindowOwner.Attach(this, owner);
        _liveAsr = new LiveAsrController(_audio, _asr);
        _liveAsr.CaptionReceived += OnCaptionReceived;
        _liveAsr.Failed += OnLiveFailed;
        CaptionButton.Content = L("WindowsCaptionStart.Content");
        TranslateButton.Content = L("WindowsCaptionTranslate.Content");
        TranslationOnlyButton.Content = L("WindowsCaptionTranslationOnly.Content");
        ShowPreviousButton.Content = L("WindowsCaptionShowPrevious.Content");
        FontSizeLabel.Text = L("WindowsCaptionFontSize.Text");
        CloseCaptionButton.Content = L("CloseButton");
        _pendingFlushTimer = DispatcherQueue.CreateTimer();
        _pendingFlushTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _pendingFlushTimer.Tick += OnPendingFlushTick;
        Closed += OnClosed;
        var handle = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle));
        if (_appWindow is not null)
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(iconPath)) _appWindow.SetIcon(iconPath);
            _appWindow.Resize(new SizeInt32(1450, 384));
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
            }
            _appWindow.Closing += OnAppWindowClosing;
            _appWindow.Changed += OnAppWindowChanged;
        }
        Root.ActualThemeChanged += OnRootActualThemeChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _settings = await SettingsService.CreateDefault().LoadAsync();
        _captionStabilizer.Language = _settings.Asr.Language;
        UiFontService.Apply(_settings.General.UiFontFamily, Root);
        ApplyTheme(_settings.General.Theme);
        _initializingControls = true;
        _translationOnly = _settings.Capture.WindowsCaptionTranslationOnly;
        _showPrevious = _settings.Capture.WindowsCaptionShowPrevious;
        _previousSentenceCount = Math.Clamp(_settings.Capture.WindowsCaptionPreviousSentenceCount, 1, 2);
        TranslationOnlyButton.IsChecked = _translationOnly;
        ShowPreviousButton.IsChecked = _showPrevious;
        PreviousSentenceCountCombo.ItemsSource = new[] { 1, 2 };
        PreviousSentenceCountCombo.SelectedItem = _previousSentenceCount;
        PreviousSentenceCountCombo.IsEnabled = _showPrevious;
        CaptionFontSizeBox.Value = Math.Clamp(_settings.Capture.WindowsCaptionFontSize, 16, 72);
        _initializingControls = false;
        ApplyCaptionAppearance();
        UpdateTitleBarDragRegion();
        await SaveCaptionPreferencesAsync();
    }

    private void ApplyTheme(AppTheme theme)
    {
        Root.RequestedTheme = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ApplyTitleBarTheme(Root.ActualTheme);
    }

    private void OnRootActualThemeChanged(FrameworkElement sender, object args) => ApplyTitleBarTheme(sender.ActualTheme);

    private void ApplyTitleBarTheme(ElementTheme theme)
    {
        if (_appWindow?.TitleBar is not { } titleBar) return;
        var dark = theme == ElementTheme.Dark;
        var background = dark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243);
        var foreground = dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 24, 24, 24);
        var inactiveForeground = dark ? Color.FromArgb(255, 160, 160, 160) : Color.FromArgb(255, 110, 110, 110);
        var hover = dark ? Color.FromArgb(255, 58, 58, 58) : Color.FromArgb(255, 224, 224, 224);
        var pressed = dark ? Color.FromArgb(255, 72, 72, 72) : Color.FromArgb(255, 208, 208, 208);
        AppTitleBarArea.Background = new SolidColorBrush(background);
        titleBar.BackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveBackgroundColor = background;
        titleBar.InactiveForegroundColor = inactiveForeground;
        titleBar.ButtonBackgroundColor = background;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = pressed;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveBackgroundColor = background;
        titleBar.ButtonInactiveForegroundColor = inactiveForeground;
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarDragRegion();

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args) => UpdateTitleBarDragRegion();

    private void UpdateTitleBarDragRegion()
    {
        if (_appWindow?.TitleBar is not { } titleBar) return;
        var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        var width = AppTitleBarArea.ActualWidth * scale;
        var height = AppTitleBarArea.ActualHeight * scale;
        var dragWidth = Math.Max(0, width - titleBar.RightInset);
        var dragHeight = Math.Max(0, height);
        titleBar.SetDragRectangles([new RectInt32(0, 0, (int)dragWidth, (int)dragHeight)]);
    }

    private async void OnCaptionClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_gemini is not null)
            {
                CaptionButton.IsEnabled = false;
                await StopGeminiCaptionsAsync();
                CaptionButton.IsEnabled = true;
                SetStatus(L("WindowsCaptionStopped.Title"), L("WindowsCaptionStopped.Message"), InfoBarSeverity.Informational);
                return;
            }
            if (_crispAsr is not null)
            {
                CaptionButton.IsEnabled = false;
                await StopCrispAsrCaptionsAsync();
                CaptionButton.IsEnabled = true;
                SetStatus(L("WindowsCaptionStopped.Title"), L("WindowsCaptionStopped.Message"), InfoBarSeverity.Informational);
                return;
            }
            if (_liveAsr.IsRunning)
            {
                CaptionButton.IsEnabled = false;
                await _liveAsr.StopAsync();
                CaptionButton.Content = L("WindowsCaptionStart.Content");
                CaptionButton.IsEnabled = true;
                SetStatus(L("WindowsCaptionStopped.Title"), L("WindowsCaptionStopped.Message"), InfoBarSeverity.Informational);
                return;
            }
            if (_settings.Llm.CaptionEngine is LiveTranslateMode.GeminiLiveTranslate or LiveTranslateMode.GeminiTranscribeHyMt)
            {
                // Both Gemini caption modes use cloud speech recognition.
                CaptionButton.IsEnabled = false;
                await StartGeminiCaptionsAsync();
                CaptionButton.IsEnabled = true;
                return;
            }
            if (_settings.Llm.CaptionEngine == LiveTranslateMode.CrispAsrLiveTranslate)
            {
                // CrispASR recognizes and translates the captured audio in one
                // local pipeline; Hy-MT3 is installed beside the ASR models.
                CaptionButton.IsEnabled = false;
                await StartCrispAsrCaptionsAsync();
                CaptionButton.IsEnabled = true;
                return;
            }
            if (!File.Exists(AsrRuntimePaths.CrispAsrDllPath))
            {
                SetStatus(L("AsrInstallRequiredTitle"), L("AsrInstallRequiredMessage"), InfoBarSeverity.Warning);
                return;
            }
            CaptionButton.IsEnabled = false;
            var runtimeDirectory = AsrRuntimePaths.GetCrispAsrRuntimeDirectory(_settings.Asr.CrispAsrRuntimeDirectory);
            await _asr.StartAsync(runtimeDirectory);
            var acceptingLoadProgress = true;
            var loadProgress = new Progress<AsrEvent>(update => { if (acceptingLoadProgress) UpdateAsrModelProgress(update); });
            try { await _asr.LoadModelAsync(_settings.Asr.ModelPath ?? AsrSettings.DefaultModelId, _settings.Asr.AlignerPath, _settings.Asr.Device.ToString(), _settings.Asr.Precision.ToString(), loadProgress); }
            finally { acceptingLoadProgress = false; }
            StatusBar.IsOpen = false;
            ClearCaptionHistory();
            await _liveAsr.StartLoopbackAsync(null, _settings.Asr.Language);
            CaptionButton.Content = L("WindowsCaptionStop.Content");
            CaptionButton.IsEnabled = true;
            TranslateButton.IsEnabled = true;
            TranslationOnlyButton.IsEnabled = true;
        }
        catch (Exception exception)
        {
            CaptionButton.IsEnabled = true;
            SetStatus(L("WindowsCaptionErrorTitle"), exception.Message, InfoBarSeverity.Error);
        }
    }

    private void UpdateAsrModelProgress(AsrEvent update)
    {
        if (update.Stage == "download" && update.Progress is { } progress)
        {
            var model = update.Message ?? "Qwen3-ASR";
            var modelProgress = update.ModelProgress ?? progress;
            var message = update.TotalBytes is > 0 && update.DownloadedBytes is { } downloaded
                ? F("StatusDownloadingAsrModel", model, modelProgress, FormatDownloadSize(downloaded), FormatDownloadSize(update.TotalBytes.Value))
                : F("StatusPreparingAsrDownload", model);
            SetStatus(L("StatusLoadingAsr"), message, InfoBarSeverity.Informational);
        }
        else
        {
            var message = update.ElapsedSeconds is > 0 ? $"{L("StatusLoadingAsr")} ({update.ElapsedSeconds}s)" : L("StatusLoadingAsr");
            SetStatus(L("StatusLoadingAsr"), message, InfoBarSeverity.Informational);
        }
    }

    private static string FormatDownloadSize(long bytes) => bytes >= 1_073_741_824
        ? $"{bytes / 1_073_741_824d:0.00} GB"
        : $"{bytes / 1_048_576d:0.0} MB";

    private void OnCaptionReceived(object? sender, AsrEvent result) => DispatcherQueue.TryEnqueue(() =>
    {
        var update = _captionStabilizer.UpdateState(result);
        var text = NormalizeHistoryText(update.DisplayText);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var captionChanged = UpdateCaptionSentences(text, result.Segments, out var displayAdvanced);
            if (captionChanged) UpdateCaptionFontSize();
            if (_translating && displayAdvanced)
            {
                // Keep pending and displayed translations intact. This revision is
                // only a signal to replace the display after the next translation
                // actually arrives; clearing here loses committed ASR text and
                // leaves the caption area blank while the provider is responding.
                _translationDisplayRevision++;
            }
        }
        if (!_translating) return;
        QueueStableTranslation(update.CommittedDelta, update.IsFinal || update.IsFlush);
    });

    private async Task StartGeminiCaptionsAsync()
    {
        // Gemini 4 Live Translate shares the Google provider API key, so a single
        // stored credential covers both text generation and live translation.
        var apiKey = new WindowsCredentialService().Read(CredentialIdentifier.ForLlm("Google"))?.Secret;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            SetStatus(L("GeminiLiveApiKeyMissingTitle"), L("GeminiLiveApiKeyMissingMessage"), InfoBarSeverity.Warning);
            return;
        }

        ClearCaptionHistory();
        _geminiCommittedCaption = string.Empty;
        _geminiInterimCaption = string.Empty;
        _geminiTranslation = string.Empty;
        _geminiTurnActive = false;
        var controller = new GeminiLiveCaptionController(_settings.Llm.CaptionEngine == LiveTranslateMode.GeminiTranscribeHyMt ? _settings.Asr : null);
        controller.InputTranscriptionReceived += OnGeminiInputTranscription;
        controller.OutputTranscriptionReceived += OnGeminiOutputTranscription;
        controller.TurnCompleted += OnGeminiTurnCompleted;
        controller.Failed += OnGeminiFailed;
        controller.Disconnected += OnGeminiDisconnected;
        _gemini = controller;
        StatusBar.IsOpen = false;
        try
        {
            var model = string.IsNullOrWhiteSpace(_settings.Llm.GeminiLiveModel) ? GeminiLiveTranslateClient.DefaultModel : _settings.Llm.GeminiLiveModel.Trim();
            var targetLanguage = LiveTranslateLanguages.Resolve(_settings.Llm.TranslationLanguage);
            var sourceLanguage = string.Equals(_settings.Asr.Language, "auto", StringComparison.OrdinalIgnoreCase)
                ? null
                : (LiveTranslateLanguages.TryResolve(_settings.Asr.Language, out var code) ? code : null);
            await controller.StartLoopbackAsync(null, apiKey, model, targetLanguage, sourceLanguage);
        }
        catch
        {
            await StopGeminiCaptionsAsync();
            throw;
        }
        CaptionButton.Content = L("WindowsCaptionStop.Content");
        TranslateButton.IsEnabled = true;
        TranslationOnlyButton.IsEnabled = true;
    }

    private async Task StopGeminiCaptionsAsync()
    {
        var controller = _gemini;
        _gemini = null;
        if (controller is not null)
        {
            controller.InputTranscriptionReceived -= OnGeminiInputTranscription;
            controller.OutputTranscriptionReceived -= OnGeminiOutputTranscription;
            controller.TurnCompleted -= OnGeminiTurnCompleted;
            controller.Failed -= OnGeminiFailed;
            controller.Disconnected -= OnGeminiDisconnected;
            try { await controller.StopAsync(); }
            catch (Exception exception) { await AppLog.WriteAsync("warning", "captions", "CAPTION_GEMINI_STOP_ERROR", exception.Message, exception); }
            try { await controller.DisposeAsync(); }
            catch (Exception exception) { await AppLog.WriteAsync("warning", "captions", "CAPTION_GEMINI_DISPOSE_ERROR", exception.Message, exception); }
        }
        _geminiTurnActive = false;
        _geminiInterimCaption = string.Empty;
        _translating = false;
        _translationQueue.Clear();
        _pendingCommittedSource = string.Empty;
        _translationSourceContext = string.Empty;
        CaptionButton.Content = L("WindowsCaptionStart.Content");
        TranslateButton.IsChecked = false;
        TranslateButton.IsEnabled = false;
        TranslationOnlyButton.IsEnabled = false;
    }

    private async Task StartCrispAsrCaptionsAsync()
    {
        // CrispASR recognizes and translates the loopback audio locally, so no
        // API key or text LLM is involved.
        var options = CrispAsrLiveTranslateOptions.Create(_settings);
        ClearCaptionHistory();
        _geminiCommittedCaption = string.Empty;
        _geminiInterimCaption = string.Empty;
        _geminiTranslation = string.Empty;
        _geminiTurnActive = false;
        var controller = new CrispAsrLiveCaptionController();
        controller.InputTranscriptionReceived += OnCrispAsrInputTranscription;
        controller.OutputTranscriptionReceived += OnCrispAsrOutputTranscription;
        controller.DraftTranslationReceived += OnCrispAsrDraftTranslation;
        controller.TurnCompleted += OnCrispAsrTurnCompleted;
        controller.Failed += OnCrispAsrFailed;
        _crispAsr = controller;
        StatusBar.IsOpen = false;
        try
        {
            await controller.StartLoopbackAsync(null, options);
        }
        catch
        {
            await StopCrispAsrCaptionsAsync();
            throw;
        }
        CaptionButton.Content = L("WindowsCaptionStop.Content");
        TranslateButton.IsEnabled = true;
        TranslationOnlyButton.IsEnabled = true;
    }

    private async Task StopCrispAsrCaptionsAsync()
    {
        var controller = _crispAsr;
        _crispAsr = null;
        if (controller is not null)
        {
            controller.InputTranscriptionReceived -= OnCrispAsrInputTranscription;
            controller.OutputTranscriptionReceived -= OnCrispAsrOutputTranscription;
            controller.DraftTranslationReceived -= OnCrispAsrDraftTranslation;
            controller.TurnCompleted -= OnCrispAsrTurnCompleted;
            controller.Failed -= OnCrispAsrFailed;
            try { await controller.StopAsync(); }
            catch (Exception exception) { await AppLog.WriteAsync("warning", "captions", "CAPTION_CRISPASR_STOP_ERROR", exception.Message, exception); }
            try { await controller.DisposeAsync(); }
            catch (Exception exception) { await AppLog.WriteAsync("warning", "captions", "CAPTION_CRISPASR_DISPOSE_ERROR", exception.Message, exception); }
        }
        _geminiTurnActive = false;
        _geminiInterimCaption = string.Empty;
        _translating = false;
        _translationQueue.Clear();
        _pendingCommittedSource = string.Empty;
        _translationSourceContext = string.Empty;
        CaptionButton.Content = L("WindowsCaptionStart.Content");
        TranslateButton.IsChecked = false;
        TranslateButton.IsEnabled = false;
        TranslationOnlyButton.IsEnabled = false;
    }

    private void OnCrispAsrInputTranscription(object? sender, GeminiLiveTranscription transcription) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _crispAsr)) ApplyGeminiInputTranscription(transcription);
        });

    private void OnCrispAsrOutputTranscription(object? sender, GeminiLiveTranscription transcription) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _crispAsr)) ApplyGeminiOutputTranscription(transcription);
        });

    private void OnCrispAsrDraftTranslation(object? sender, CrispAsrLiveCaption caption) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _crispAsr) || !_translating) return;
            var text = NormalizeHistoryText(caption.Translation);
            if (text.Length == 0) return;
            // Show the provisional translation as soon as the recognizer has a
            // sentence candidate; the committed translation replaces it.
            if (SetLatestTranslation(text, ++_latestTranslationRevision,
                preserveCurrentAsPrevious: !_latestTranslationIsDraft))
            {
                _latestTranslationIsDraft = true;
                UpdateCaptionFontSize();
            }
        });

    private void OnCrispAsrTurnCompleted(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _crispAsr)) return;
            _geminiTurnActive = false;
        });

    private void OnCrispAsrFailed(object? sender, Exception exception) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _crispAsr)) SetStatus(L("WindowsCaptionErrorTitle"), exception.Message, InfoBarSeverity.Error);
        });

    private void ApplyGeminiTranslationToggle()
    {
        _translationGeneration++;
        _translationQueue.Clear();
        _translationDisplayRevision = 0;
        _pendingCommittedSource = string.Empty;
        _translationSourceContext = string.Empty;
        _geminiTurnActive = false;
        _geminiTranslation = string.Empty;
        _latestTranslationIsDraft = false;
        if (TranslateButton.IsChecked == true)
        {
            _translating = true;
            TranslateButton.Content = L("WindowsCaptionTranslateOn.Content");
            TranslationOnlyButton.IsEnabled = true;
            RebuildHistoryText();
            UpdateCaptionFontSize();
            return;
        }
        _translating = false;
        _pendingFlushTimer.Stop();
        TranslateButton.Content = L("WindowsCaptionTranslate.Content");
        TranslationOnlyButton.IsEnabled = false;
        ClearTranslationHistory();
        RebuildHistoryText();
        UpdateCaptionFontSize();
    }

    private void OnGeminiInputTranscription(object? sender, GeminiLiveTranscription transcription) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _gemini)) ApplyGeminiInputTranscription(transcription);
        });

    private void ApplyGeminiInputTranscription(GeminiLiveTranscription transcription)
    {
        var text = NormalizeHistoryText(transcription.Text);
        if (text.Length == 0) return;
        if (transcription.IsInterim) _geminiInterimCaption = text;
        else
        {
            _geminiCommittedCaption = AppendSource(_geminiCommittedCaption, text);
            _geminiInterimCaption = string.Empty;
        }
        UpdateGeminiCaptionDisplay();
    }

    private void UpdateGeminiCaptionDisplay()
    {
        if (_geminiCommittedCaption.Length > 4000) _geminiCommittedCaption = _geminiCommittedCaption[^4000..].TrimStart();
        var text = NormalizeHistoryText(AppendSource(_geminiCommittedCaption, _geminiInterimCaption));
        if (text.Length == 0) return;
        if (UpdateCaptionSentences(text, null, out _)) UpdateCaptionFontSize();
    }

    private void OnGeminiOutputTranscription(object? sender, GeminiLiveTranscription transcription) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _gemini)) ApplyGeminiOutputTranscription(transcription);
        });

    private void ApplyGeminiOutputTranscription(GeminiLiveTranscription transcription)
    {
        if (!_translating) return;
        var text = NormalizeHistoryText(transcription.Text);
        if (text.Length == 0)
        {
            if (transcription.Finished) _geminiTurnActive = false;
            return;
        }
        if (transcription.IsInterim)
        {
            if (!_latestTranslationIsDraft) AddTranslationToPrevious(_latestTranslationText);
            _latestTranslationIsDraft = true;
            _latestTranslationText = text;
            _latestTranslationRevision++;
            RebuildHistoryText();
            UpdateCaptionFontSize();
            return;
        }
        var startsTurn = !_geminiTurnActive;
        if (startsTurn)
        {
            _geminiTurnActive = true;
            _geminiTranslation = string.Empty;
        }
        _geminiTranslation = AppendTranslation(_geminiTranslation, text);
        // A finished sentence must not keep the provisional translation it
        // replaces as a previous history line.
        if (SetLatestTranslation(_geminiTranslation, ++_latestTranslationRevision, startsTurn && !_latestTranslationIsDraft))
        {
            _latestTranslationIsDraft = false;
            UpdateCaptionFontSize();
        }
        if (transcription.Finished) _geminiTurnActive = false;
    }

    private void OnGeminiTurnCompleted(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _gemini)) return;
            _geminiTurnActive = false;
            if (_geminiInterimCaption.Length == 0) return;
            // Input transcription is normally finalized before turnComplete; keep
            // any remaining interim hypothesis instead of dropping it silently.
            _geminiCommittedCaption = AppendSource(_geminiCommittedCaption, _geminiInterimCaption);
            _geminiInterimCaption = string.Empty;
            UpdateGeminiCaptionDisplay();
        });

    private void OnGeminiFailed(object? sender, Exception exception) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _gemini)) SetStatus(L("WindowsCaptionErrorTitle"), exception.Message, InfoBarSeverity.Error);
        });

    private void OnGeminiDisconnected(object? sender, string? reason)
    {
        if (!ReferenceEquals(sender, _gemini)) return;
        DispatcherQueue.TryEnqueue(() => HandleGeminiDisconnectedAsync(sender, reason));
    }

    private async void HandleGeminiDisconnectedAsync(object? sender, string? reason)
    {
        if (!ReferenceEquals(sender, _gemini)) return;
        await StopGeminiCaptionsAsync();
        SetStatus(L("GeminiLiveDisconnectedTitle"),
            string.IsNullOrWhiteSpace(reason) ? L("GeminiLiveDisconnectedMessage") : reason,
            InfoBarSeverity.Warning);
    }

    private void OnPendingFlushTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!_translating || string.IsNullOrWhiteSpace(_pendingCommittedSource)) return;
        EnqueueTranslationChunk(_pendingCommittedSource, IsSentenceComplete(_pendingCommittedSource));
        _pendingCommittedSource = string.Empty;
    }

    private void OnTranslateClick(object sender, RoutedEventArgs e)
    {
        if (_settings.Llm.CaptionEngine is LiveTranslateMode.GeminiLiveTranslate or LiveTranslateMode.GeminiTranscribeHyMt or LiveTranslateMode.CrispAsrLiveTranslate)
        {
            ApplyGeminiTranslationToggle();
            return;
        }
        if (TranslateButton.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(_settings.Llm.Model))
            {
                TranslateButton.IsChecked = false;
                SetStatus(L("LlmModelMissingTitle"), L("LlmModelMissingMessage"), InfoBarSeverity.Warning);
                return;
            }
            try
            {
                _llm ??= new LlmService(new LlmProviderFactory(new WindowsCredentialService()).Create(_settings.Llm.Provider), _settings.Llm.Model, _settings.Llm.ThinkingLevel);
            }
            catch (Exception exception)
            {
                TranslateButton.IsChecked = false;
                SetStatus(L("WindowsCaptionErrorTitle"), exception.Message, InfoBarSeverity.Error);
                return;
            }
            _translating = true;
            _translationGeneration++;
            _translationQueue.Clear();
            _translationDisplayRevision = 0;
            _pendingCommittedSource = string.Empty;
            _translationSourceContext = string.Empty;
            TranslationOnlyButton.IsEnabled = true;
            TranslateButton.Content = L("WindowsCaptionTranslateOn.Content");
            RebuildHistoryText();
            UpdateCaptionFontSize();
            var cancellation = _translationCancellation ??= new CancellationTokenSource();
            _translationTask ??= Task.Run(() => TranslationLoopAsync(cancellation.Token));
            // Translation can be enabled midway through a sentence. Seed the
            // new generation with the currently visible stable sentence once.
            var currentStable = NormalizeHistoryText(_captionStabilizer.ConfirmedText);
            var currentSentence = LiveCaptionDisplaySegmenter.Split(currentStable, _settings.Asr.Language).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(currentSentence)) QueueStableTranslation(currentSentence, false);
        }
        else
        {
            _translating = false;
            _translationGeneration++;
            _translationQueue.Clear();
            _translationDisplayRevision = 0;
            _pendingCommittedSource = string.Empty;
            _translationSourceContext = string.Empty;
            _pendingFlushTimer.Stop();
            TranslateButton.Content = L("WindowsCaptionTranslate.Content");
            TranslationOnlyButton.IsEnabled = false;
            ClearTranslationHistory();
            UpdateCaptionFontSize();
        }
    }

    private async Task TranslationLoopAsync(CancellationToken cancellationToken)
    {
        var activeGeneration = -1L;
        var activeDisplayRevision = -1L;
        var translatedSentence = string.Empty;
        var sentenceCompleted = false;
        var replaceDisplayedTranslation = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var firstItem = await _translationQueue.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (!_translating || firstItem.Generation != _translationGeneration ||
                    string.IsNullOrWhiteSpace(firstItem.Text)) continue;
                if (firstItem.Generation != activeGeneration)
                {
                    activeGeneration = firstItem.Generation;
                    activeDisplayRevision = firstItem.DisplayRevision;
                    translatedSentence = string.Empty;
                    sentenceCompleted = false;
                    replaceDisplayedTranslation = false;
                }
                else if (firstItem.DisplayRevision != activeDisplayRevision)
                {
                    activeDisplayRevision = firstItem.DisplayRevision;
                    translatedSentence = string.Empty;
                    sentenceCompleted = false;
                    replaceDisplayedTranslation = true;
                }
                if (sentenceCompleted)
                {
                    translatedSentence = string.Empty;
                    sentenceCompleted = false;
                    replaceDisplayedTranslation = true;
                }

                var translated = await TranslateAsync(
                    firstItem,
                    translatedSentence,
                    replaceDisplayedTranslation,
                    cancellationToken).ConfigureAwait(false);
                if (translated.Length == 0) continue;
                translatedSentence = AppendTranslation(translatedSentence, translated);
                sentenceCompleted = firstItem.CompletesSentence;
                replaceDisplayedTranslation = false;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { await AppLog.WriteAsync("error", "captions", "CAPTION_TRANSLATION_ERROR", exception.Message, exception); }
    }

    private async Task<string> TranslateAsync(
        LiveTranslationRequest request,
        string prefix,
        bool replaceDisplayedTranslation,
        CancellationToken cancellationToken)
    {
        var llm = _llm;
        if (llm is null) return string.Empty;
        try
        {
            var replacementApplied = false;
            var progress = new InlineProgress<string>(partial => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_translating || request.Generation != _translationGeneration ||
                    request.Sequence < _latestTranslationRevision) return;
                if (SetLatestTranslation(
                    AppendTranslation(prefix, partial),
                    request.Sequence,
                    replaceDisplayedTranslation && !replacementApplied))
                {
                    replacementApplied = true;
                }
                UpdateCaptionFontSize();
            }));
            var translated = await llm.TranslateLiveAsync(
                request.Text,
                request.SourceContext,
                prefix,
                _settings.Llm.TranslationLanguage,
                progress,
                cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(translated))
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_translating || request.Generation != _translationGeneration) return;
                    if (SetLatestTranslation(
                        AppendTranslation(prefix, translated),
                        request.Sequence,
                        replaceDisplayedTranslation && !replacementApplied))
                    {
                        replacementApplied = true;
                    }
                    UpdateCaptionFontSize();
                });
            return translated;
        }
        catch (OperationCanceledException) { return string.Empty; }
        catch (Exception exception)
        {
            await AppLog.WriteAsync("error", "captions", "CAPTION_TRANSLATION_ERROR", exception.Message, exception);
            DispatcherQueue.TryEnqueue(() => SetStatus(L("WindowsCaptionErrorTitle"), exception.Message, InfoBarSeverity.Error));
            return string.Empty;
        }
    }

    private void QueueStableTranslation(string stableDelta, bool flush)
    {
        var delta = NormalizeHistoryText(stableDelta);
        if (delta.Length > 0) _pendingCommittedSource = AppendSource(_pendingCommittedSource, delta);
        if (_pendingCommittedSource.Length == 0) return;

        var consumed = 0;
        for (var index = 0; index < _pendingCommittedSource.Length; index++)
        {
            var character = _pendingCommittedSource[index];
            if (!IsClauseBoundary(_pendingCommittedSource, index)) continue;
            var completesSentence = SubtitlePunctuation.IsSentenceTerminator(_pendingCommittedSource, index) ||
                SubtitlePunctuation.IsComma(character) &&
                LiveCaptionDisplaySegmenter.IsJapaneseText(_settings.Asr.Language, _pendingCommittedSource);
            var end = index + 1;
            if (completesSentence)
            {
                while (end < _pendingCommittedSource.Length &&
                    (SubtitlePunctuation.IsSentenceTerminator(_pendingCommittedSource[end]) ||
                     SubtitlePunctuation.IsClosingCharacter(_pendingCommittedSource[end]))) end++;
            }
            var chunk = _pendingCommittedSource[consumed..end].Trim();
            if (chunk.Length > 0) EnqueueTranslationChunk(chunk, completesSentence);
            consumed = end;
            index = end - 1;
        }

        _pendingCommittedSource = _pendingCommittedSource[consumed..].TrimStart();
        if (flush && _pendingCommittedSource.Length > 0)
        {
            EnqueueTranslationChunk(_pendingCommittedSource, true);
            _pendingCommittedSource = string.Empty;
        }

        if (_pendingCommittedSource.Length > 0)
        {
            // Do not restart the debounce window for every rolling ASR update.
            // Live recognition commonly commits another delta before 1.2 s;
            // continually resetting the timer meant punctuation-free speech
            // could remain buffered forever and no translation was displayed.
            if (!_pendingFlushTimer.IsRunning) _pendingFlushTimer.Start();
        }
        else if (_pendingFlushTimer.IsRunning)
        {
            _pendingFlushTimer.Stop();
        }
    }

    private void EnqueueTranslationChunk(string text, bool completesSentence)
    {
        var normalized = NormalizeHistoryText(text);
        if (normalized.Length == 0) return;
        var request = new LiveTranslationRequest(
            normalized,
            _translationSourceContext,
            _translationGeneration,
            ++_translationRequestSequence,
            _translationDisplayRevision,
            completesSentence);
        _translationQueue.Enqueue(request);
        _translationSourceContext = AppendSource(_translationSourceContext, normalized);
        if (_translationSourceContext.Length > 480) _translationSourceContext = _translationSourceContext[^480..].TrimStart();
    }

    private static bool IsClauseBoundary(string text, int index) =>
        SubtitlePunctuation.IsSentenceTerminator(text, index) || SubtitlePunctuation.IsClauseTerminator(text[index]);

    private static bool IsSentenceComplete(string text)
    {
        return SubtitlePunctuation.EndsSentence(text);
    }

    // Japanese never separates its words with spaces, so a fragment that ends
    // next to CJK text must be appended without the space a Korean or Latin
    // transcript would need.
    private static string AppendSource(string current, string next) =>
        SubtitleTextFlow.Append(NormalizeHistoryText(current), NormalizeHistoryText(next));

    private static string AppendTranslation(string current, string next) =>
        SubtitleTextFlow.Append(NormalizeHistoryText(current), NormalizeHistoryText(next));

    private void ApplyCaptionAppearance()
    {
        var fontFamily = new FontFamily(string.IsNullOrWhiteSpace(_settings.Subtitle.FontFamily) ? SubtitleSettings.DefaultFontFamily : _settings.Subtitle.FontFamily);
        var captionColor = new SolidColorBrush(ParseColor(_settings.Capture.CaptionTextColor, Color.FromArgb(255, 255, 255, 255)));
        var captionPreviousColor = new SolidColorBrush(WithOpacity(captionColor.Color, 0.48));
        var translationColor = new SolidColorBrush(Color.FromArgb(255, 255, 224, 176));
        var translationPreviousColor = new SolidColorBrush(WithOpacity(translationColor.Color, 0.48));
        CaptionPreviousText.FontFamily = fontFamily;
        CaptionPreviousText.Foreground = captionPreviousColor;
        CaptionPreviousText.MaxLines = 0;
        CaptionLatestText.FontFamily = fontFamily;
        CaptionLatestText.Foreground = captionColor;
        CaptionLatestText.MaxLines = 0;
        TranslationPreviousText.FontFamily = fontFamily;
        TranslationPreviousText.Foreground = translationPreviousColor;
        TranslationPreviousText.MaxLines = 0;
        TranslationLatestText.FontFamily = fontFamily;
        TranslationLatestText.Foreground = translationColor;
        RebuildHistoryText();
        CaptionBackground.Background = new SolidColorBrush(ParseColor(_settings.Capture.CaptionBackgroundColor, Color.FromArgb(160, 0, 0, 0)));
    }

    private void OnCaptionAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCaptionFontSize();
    }

    private void OnCaptionLayoutUpdated(object? sender, object e)
    {
        // Wait for layout so wrapping, font changes and visibility changes are
        // reflected in the extent. Keep the newest (bottom) lines in view.
        var bottom = CaptionScrollViewer.ScrollableHeight;
        if (CaptionScrollViewer.VerticalOffset != bottom)
            CaptionScrollViewer.ChangeView(null, bottom, null, disableAnimation: true);
    }

    private void UpdateCaptionFontSize()
    {
        var fontSize = Math.Clamp(_settings.Capture.WindowsCaptionFontSize, 16, 72);
        CaptionPreviousText.FontSize = fontSize;
        CaptionLatestText.FontSize = fontSize;
        TranslationPreviousText.FontSize = fontSize;
        TranslationLatestText.FontSize = fontSize;
    }

    private bool UpdateCaptionSentences(
        string text,
        IReadOnlyList<AsrSegment>? currentSegments,
        out bool displayAdvanced)
    {
        var sentences = LiveCaptionDisplaySegmenter.Split(text, _settings.Asr.Language, currentSegments);
        displayAdvanced = _captionDisplayUnitCount > 0 && sentences.Count > _captionDisplayUnitCount;
        _captionDisplayUnitCount = sentences.Count;
        if (sentences.Count == 0) return false;

        var latest = sentences[^1];
        var previous = sentences.Count > 1
            ? sentences.Take(sentences.Count - 1).TakeLast(2).ToArray()
            : [];
        var latestChanged = !string.Equals(latest, _latestCaptionText, StringComparison.Ordinal);
        var previousChanged = !_captionPreviousItems.SequenceEqual(previous, StringComparer.Ordinal);
        if (!latestChanged && !previousChanged) return false;

        _captionPreviousItems.Clear();
        _captionPreviousItems.AddRange(previous);
        _latestCaptionText = latest;
        RebuildHistoryText();
        return true;
    }

    private bool SetLatestTranslation(string translated, long revision, bool preserveCurrentAsPrevious = false)
    {
        var current = NormalizeHistoryText(translated);
        if (string.IsNullOrWhiteSpace(current) || revision < _latestTranslationRevision) return false;

        if (preserveCurrentAsPrevious &&
            !string.IsNullOrWhiteSpace(_latestTranslationText) &&
            !string.Equals(current, _latestTranslationText, StringComparison.OrdinalIgnoreCase))
        {
            AddTranslationToPrevious(_latestTranslationText);
        }

        // The provider streams a whole turn at once, so an older sentence must
        // move to the history line as soon as the next one starts; otherwise the
        // previous translation keeps growing on the newest line. A sentence that
        // never received a terminator keeps only its newest characters.
        var units = LiveTranslationDisplay.Split(current);
        for (var index = 0; index < units.Count - 1; index++) AddTranslationToPrevious(units[index]);
        _latestTranslationRevision = revision;
        _latestTranslationText = units.Count > 0 ? units[^1] : current;
        RebuildHistoryText();
        return true;
    }

    private void AddTranslationToPrevious(string text)
    {
        var current = NormalizeHistoryText(text);
        // Only a finished sentence becomes a previous line; an unterminated
        // fragment is what the display is trying to drop.
        if (string.IsNullOrWhiteSpace(current) || !SubtitlePunctuation.EndsSentence(current) ||
            _translationPreviousItems.Contains(current, StringComparer.OrdinalIgnoreCase)) return;
        _translationPreviousItems.Add(current);
        while (_translationPreviousItems.Count > MaximumDisplayedTranslationHistoryItems)
            _translationPreviousItems.RemoveAt(0);
    }

    private void RebuildHistoryText()
    {
        var visiblePreviousCaptions = _showPrevious ? _captionPreviousItems.TakeLast(_previousSentenceCount) : [];
        var visiblePreviousTranslations = _showPrevious ? _translationPreviousItems.TakeLast(_previousSentenceCount) : [];
        var hideOriginal = _translating && _translationOnly;
        CaptionPreviousText.Text = SubtitleTextFlow.Join(visiblePreviousCaptions);
        CaptionLatestText.Text = _latestCaptionText;
        CaptionPreviousText.Visibility = hideOriginal || string.IsNullOrWhiteSpace(CaptionPreviousText.Text) ? Visibility.Collapsed : Visibility.Visible;
        CaptionLatestText.Visibility = hideOriginal || string.IsNullOrWhiteSpace(CaptionLatestText.Text) ? Visibility.Collapsed : Visibility.Visible;

        TranslationPreviousText.Text = SubtitleTextFlow.Join(visiblePreviousTranslations);
        TranslationLatestText.Text = _latestTranslationText;
        TranslationPreviousText.Visibility = _translating && !string.IsNullOrWhiteSpace(TranslationPreviousText.Text) ? Visibility.Visible : Visibility.Collapsed;
        TranslationLatestText.Visibility = _translating && !string.IsNullOrWhiteSpace(TranslationLatestText.Text)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string NormalizeHistoryText(string text) => SubtitleTextFlow.CollapseWhitespace(text);


    private void ClearCaptionHistory()
    {
        CaptionPreviousText.Text = string.Empty;
        CaptionLatestText.Text = string.Empty;
        _captionPreviousItems.Clear();
        _latestCaptionText = string.Empty;
        _captionDisplayUnitCount = 0;
        _pendingCommittedSource = string.Empty;
        _translationSourceContext = string.Empty;
        _captionStabilizer.Reset();
        ClearTranslationHistory();
        TranslationPreviousText.Visibility = Visibility.Collapsed;
        TranslationLatestText.Visibility = Visibility.Collapsed;
    }

    private void ClearTranslationHistory()
    {
        TranslationPreviousText.Text = string.Empty;
        TranslationLatestText.Text = string.Empty;
        _translationPreviousItems.Clear();
        _latestTranslationText = string.Empty;
        _latestTranslationIsDraft = false;
        _latestTranslationRevision = -1;
        TranslationPreviousText.Visibility = Visibility.Collapsed;
        TranslationLatestText.Visibility = Visibility.Collapsed;
    }

    private async void OnCaptionFontSizeChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_initializingControls || double.IsNaN(args.NewValue)) return;
        _settings.Capture.WindowsCaptionFontSize = Math.Clamp(args.NewValue, 16, 72);
        UpdateCaptionFontSize();
        await SaveCaptionPreferencesAsync();
    }

    private async void OnTranslationOnlyClick(object sender, RoutedEventArgs e)
    {
        _translationOnly = TranslationOnlyButton.IsChecked == true;
        _settings.Capture.WindowsCaptionTranslationOnly = _translationOnly;
        RebuildHistoryText();
        await SaveCaptionPreferencesAsync();
    }

    private async void OnShowPreviousClick(object sender, RoutedEventArgs e)
    {
        _showPrevious = ShowPreviousButton.IsChecked == true;
        _settings.Capture.WindowsCaptionShowPrevious = _showPrevious;
        PreviousSentenceCountCombo.IsEnabled = _showPrevious;
        RebuildHistoryText();
        await SaveCaptionPreferencesAsync();
    }

    private async void OnPreviousSentenceCountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingControls || PreviousSentenceCountCombo.SelectedItem is not int count) return;
        _previousSentenceCount = Math.Clamp(count, 1, 2);
        _settings.Capture.WindowsCaptionPreviousSentenceCount = _previousSentenceCount;
        RebuildHistoryText();
        await SaveCaptionPreferencesAsync();
    }

    private async Task SaveCaptionPreferencesAsync()
    {
        await _settingsSaveGate.WaitAsync();
        try { await SettingsService.CreateDefault().SaveOptionsAsync(_settings); }
        catch (Exception exception) { await AppLog.WriteAsync("warning", "captions", "CAPTION_SETTINGS_SAVE_ERROR", exception.Message, exception); }
        finally { _settingsSaveGate.Release(); }
    }

    private static Color WithOpacity(Color color, double opacity) =>
        Color.FromArgb((byte)Math.Clamp(color.A * opacity, 1, 255), color.R, color.G, color.B);

    private static Color ParseColor(string value, Color fallback)
    {
        var text = value.Trim().TrimStart('#');
        if (text.Length == 6) text = "FF" + text;
        return text.Length == 8 && uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var argb)
            ? Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)
            : fallback;
    }

    private void OnLiveFailed(object? sender, Exception exception) => DispatcherQueue.TryEnqueue(() => SetStatus(L("WindowsCaptionErrorTitle"), exception.Message, InfoBarSeverity.Error));

    private void SetStatus(string title, string message, InfoBarSeverity severity) { StatusBar.Title = title; StatusBar.Message = message; StatusBar.Severity = severity; StatusBar.IsOpen = true; }
    private static string L(string key) => LocalizationService.Get(key);
    private static string F(string key, params object[] arguments) => string.Format(System.Globalization.CultureInfo.CurrentCulture, L(key), arguments);

    private async void OnCloseClick(object sender, RoutedEventArgs e)
    {
        CloseCaptionButton.IsEnabled = false;
        await CloseAsync();
    }

    public async Task CloseAsync()
    {
        _shutdownTask ??= ShutdownAsync();
        await _shutdownTask;
        if (_allowClose) return;
        _allowClose = true;
        Close();
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        await CloseAsync();
    }

    private async Task ShutdownAsync()
    {
        _translating = false;
        var gemini = _gemini;
        _gemini = null;
        if (gemini is not null)
        {
            gemini.InputTranscriptionReceived -= OnGeminiInputTranscription;
            gemini.OutputTranscriptionReceived -= OnGeminiOutputTranscription;
            gemini.TurnCompleted -= OnGeminiTurnCompleted;
            gemini.Failed -= OnGeminiFailed;
            gemini.Disconnected -= OnGeminiDisconnected;
            try { await gemini.DisposeAsync(); }
            catch (Exception exception) { await AppLog.WriteAsync("error", "captions", "CAPTION_GEMINI_SHUTDOWN_ERROR", exception.Message, exception); }
        }
        var crispAsr = _crispAsr;
        _crispAsr = null;
        if (crispAsr is not null)
        {
            crispAsr.InputTranscriptionReceived -= OnCrispAsrInputTranscription;
            crispAsr.OutputTranscriptionReceived -= OnCrispAsrOutputTranscription;
            crispAsr.DraftTranslationReceived -= OnCrispAsrDraftTranslation;
            crispAsr.TurnCompleted -= OnCrispAsrTurnCompleted;
            crispAsr.Failed -= OnCrispAsrFailed;
            try { await crispAsr.DisposeAsync(); }
            catch (Exception exception) { await AppLog.WriteAsync("error", "captions", "CAPTION_CRISPASR_SHUTDOWN_ERROR", exception.Message, exception); }
        }
        _translationCancellation?.Cancel();
        if (_translationTask is not null) { try { await _translationTask.ConfigureAwait(false); } catch { } }
        _translationCancellation?.Dispose(); _translationCancellation = null; _translationTask = null;
        try { await _liveAsr.DisposeAsync(); }
        catch (Exception exception) { await AppLog.WriteAsync("error", "captions", "CAPTION_ASR_SHUTDOWN_ERROR", exception.Message, exception); }
        try { await _asr.DisposeAsync(); }
        catch (Exception exception) { await AppLog.WriteAsync("error", "captions", "CAPTION_ASR_SHUTDOWN_ERROR", exception.Message, exception); }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _pendingFlushTimer.Stop();
        if (_appWindow is not null)
        {
            _appWindow.Closing -= OnAppWindowClosing;
            _appWindow.Changed -= OnAppWindowChanged;
        }
        Root.ActualThemeChanged -= OnRootActualThemeChanged;
        Closed -= OnClosed;
    }
}
