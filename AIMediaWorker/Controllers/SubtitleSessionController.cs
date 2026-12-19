using AIMediaWorker.Diagnostics;
using AIMediaWorker.Localization;
using AIMediaWorker.Settings;
using AIMediaWorker.Subtitle;
using AIMediaWorker.Views;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace AIMediaWorker.Controllers;

/// <summary>
/// Owns the active subtitle document and its load/save/dirty-check lifecycle.
/// Presentation is notified only after a complete document transition.
/// </summary>
internal sealed class SubtitleSessionController
{
    private readonly SubtitleFileService _files = new();
    private readonly SubtitleSessionHost _host;
    private readonly SubtitleRecovery _recovery = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIMediaWorker", "Recovery"));
    private readonly Microsoft.UI.Xaml.DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private long _checkpoint = -1;
    private int _generation;
    private bool _writing;
    private bool _saving;
    private bool _monitoring;
    private bool _stopped;

    public SubtitleSessionController(SubtitleSessionHost host)
    {
        _host = host;
        Document = CreateBlankDocument();
    }

    public SubtitleDocument Document { get; private set; }

    public async Task<bool> StartRecoveryAsync()
    {
        try
        {
            var saved = await _recovery.ReadAsync();
            if (_stopped || saved is null) return false;
            var (document, savedAt) = saved.Value;
            var dialog = new ContentDialog
            {
                Title = L("RecoveryTitle"),
                Content = F("RecoveryPrompt", savedAt.LocalDateTime, document.ActiveTrack!.Cues.Count),
                PrimaryButtonText = L("RecoveryRestore"),
                SecondaryButtonText = L("DiscardButton"),
                DefaultButton = ContentDialogButton.Primary
            };
            var choice = await _host.Dialogs.ShowAsync(dialog);
            if (_stopped) return false;
            if (choice == ContentDialogResult.Secondary)
            {
                _recovery.Clear();
                return false;
            }
            if (Document.IsDirty && !await ConfirmDiscardChangesAsync(L("ActionLoadSubtitle"))) return false;
            Bind(document);
            document.MarkDirty();
            _checkpoint = document.Revision;
            _host.DocumentLoaded(document);
            return true;
        }
        catch (Exception exception)
        {
            try { _recovery.Quarantine(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _host.SetStatus(F("RecoveryError", exception.Message));
            return false;
        }
        finally
        {
            if (!_stopped)
            {
                _monitoring = true;
                _timer.Tick += OnRecoveryTick;
                _timer.Start();
            }
        }
    }

    private async void OnRecoveryTick(object? sender, object e)
    {
        var document = Document;
        if (!_monitoring || _writing || !document.IsDirty || document.Revision == _checkpoint) return;
        var generation = _generation;
        var revision = document.Revision;
        _writing = true;
        try
        {
            await _recovery.SaveAsync(document, () => generation == _generation && document.IsDirty);
            if (generation == _generation) _checkpoint = revision;
        }
        catch (Exception exception) { _host.SetStatus(F("RecoveryError", exception.Message)); }
        finally { _writing = false; }
    }

    private void ClearRecovery()
    {
        if (!_monitoring) return;
        _generation++;
        _checkpoint = -1;
        try { _recovery.Clear(); }
        catch (Exception exception) { _host.SetStatus(F("RecoveryError", exception.Message)); }
    }

    public void StopRecovery()
    {
        _stopped = true;
        _timer.Stop();
        _timer.Tick -= OnRecoveryTick;
        ClearRecovery();
        _monitoring = false;
    }

    public void Bind(SubtitleDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var track = document.EnsureTrack();
        if (document.FilePath is null && track.Cues.Count == 0) document.MarkSaved();
        if (!ReferenceEquals(Document, document)) ClearRecovery();
        Document = document;
        _host.DocumentChanged(document);
    }

    public void ResetForMedia() => Bind(CreateBlankDocument());

    public async Task PickAndLoadAsync()
    {
        try
        {
            var picker = new FileOpenPicker(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_host.WindowHandle));
            if (GetCurrentMediaFolder() is { } folder) picker.SuggestedFolder = folder;
            foreach (var extension in new[] { ".srt", ".vtt", ".ass", ".ssa", ".smi" })
                picker.FileTypeFilter.Add(extension);
            var file = await picker.PickSingleFileAsync();
            if (file is not null) await LoadAsync(file.Path);
        }
        catch (Exception exception)
        {
            await AppLog.WriteAsync("error", "file-picker", "OPEN_SUBTITLE_PICKER_ERROR", exception.Message, exception);
            await _host.Dialogs.ShowMessageAsync(L("SubtitleErrorTitle"), exception.Message);
        }
    }

    public async Task<bool> LoadAsync(string path)
    {
        if (!await _host.PrepareForLoadAsync()) return false;
        try
        {
            var document = await _files.LoadAsync(path, _host.GetSettings().Subtitle.Encoding);
            Bind(document);
            _host.DocumentLoaded(document);
            return true;
        }
        catch (Exception exception)
        {
            await _host.Dialogs.ShowMessageAsync(L("SubtitleErrorTitle"), exception.Message);
            return false;
        }
    }

    public SubtitleDocument DecodeAndBind(string path, byte[] bytes)
    {
        var document = _files.DecodeAndParse(path, bytes, _host.GetSettings().Subtitle.Encoding);
        document.MarkSaved();
        Bind(document);
        _host.DocumentLoaded(document);
        return document;
    }

    public Task SaveCurrentAsync() =>
        Document.FilePath is null ? SaveAsAsync() : SaveAsync(Document.FilePath);

    public async Task SaveAsAsync()
    {
        var document = Document;
        try
        {
            var picker = new FileSavePicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_host.WindowHandle))
            {
                SuggestedFileName = SubtitleFileService.GetMediaBaseName(_host.GetPlaybackSource(), "subtitles")
            };
            if (GetCurrentMediaFolder() is { } folder) picker.SuggestedFolder = folder;
            picker.FileTypeChoices.Add(L("SubRipFileType"), [".srt"]);
            picker.FileTypeChoices.Add(L("WebVttFileType"), [".vtt"]);
            picker.FileTypeChoices.Add(L("AssFileType"), [".ass"]);
            var file = await picker.PickSaveFileAsync();
            if (file is not null && Document == document) await SaveAsync(file.Path, picked: true);
        }
        catch (Exception exception)
        {
            await AppLog.WriteAsync("error", "file-picker", "SAVE_SUBTITLE_PICKER_ERROR", exception.Message, exception);
            await _host.Dialogs.ShowMessageAsync(L("SubtitleErrorTitle"), exception.Message);
        }
    }

    private async Task SaveAsync(string path, bool picked = false)
    {
        var document = Document;
        var track = document.ActiveTrack;
        if (track is null || _saving) return;
        _saving = true;
        try
        {
            var companion = SubtitleFileService.GetOriginalPath(track, path);
            var overwrite = companion is not null && File.Exists(companion);
            if (overwrite || (!picked && companion is not null && File.Exists(path)))
            {
                var dialog = new ContentDialog
                {
                    Title = L("UnsavedChangesTitle"),
                    Content = F("OverwriteBilingualPrompt", path, companion!),
                    PrimaryButtonText = L("SaveButtonText"),
                    CloseButtonText = L("CancelButtonText"),
                    DefaultButton = ContentDialogButton.Close
                };
                if (await _host.Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary) return;
            }
            if (Document != document || track != document.ActiveTrack ||
                companion != SubtitleFileService.GetOriginalPath(track, path)) return;
            var revision = document.Revision;
            var settings = _host.GetSettings();
            var result = await _files.SaveDocumentAsync(
                track,
                path,
                _host.GetPlaybackSource(),
                _host.GetDisplayMode() ?? SubtitleDisplayMode.Original,
                settings.Subtitle.FontFamily,
                settings.Subtitle.Encoding, overwriteOriginal: overwrite);
            if (Document != document || track != document.ActiveTrack) return;
            track.Format = result.TargetFormat;
            document.FilePath = result.PrimaryPath;
            if (revision == document.Revision)
            {
                document.MarkSaved();
                ClearRecovery();
            }
            var savedPaths = result.OriginalPath is null
                ? result.PrimaryPath : $"{result.PrimaryPath}, {result.OriginalPath}";
            _host.SetStatus(result.HasStyleLoss ? F("StatusSavedStyleLoss", savedPaths) : F("StatusSaved", savedPaths));
        }
        catch (Exception exception)
        {
            await _host.Dialogs.ShowMessageAsync(L("SaveErrorTitle"), exception.Message);
        }
        finally { _saving = false; }
    }

    public Task<bool> ConfirmDiscardChangesAsync(string action) =>
        ConfirmSaveOrDiscardAsync(F("UnsavedChangesActionMessage", action));

    public Task<bool> ConfirmCloseAsync() =>
        ConfirmSaveOrDiscardAsync(L("UnsavedChangesCloseMessage"));

    private async Task<bool> ConfirmSaveOrDiscardAsync(string message)
    {
        if (!Document.IsDirty) return true;
        var dialog = new ContentDialog
        {
            Title = L("UnsavedChangesTitle"),
            Content = message,
            PrimaryButtonText = L("SaveButtonText"),
            SecondaryButtonText = L("DiscardButton"),
            CloseButtonText = L("CancelButtonText"),
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await _host.Dialogs.ShowAsync(dialog);
        if (result == ContentDialogResult.None) return false;
        if (result != ContentDialogResult.Primary) return true;
        await SaveCurrentAsync();
        return !Document.IsDirty;
    }

    private string? GetCurrentMediaFolder()
    {
        var source = _host.GetPlaybackSource();
        if (string.IsNullOrWhiteSpace(source)) return null;
        var localPath = Uri.TryCreate(source, UriKind.Absolute, out var uri)
            ? uri.IsFile ? uri.LocalPath : null
            : source;
        if (localPath is null || !Path.IsPathFullyQualified(localPath)) return null;
        var folder = Path.GetDirectoryName(localPath);
        return Directory.Exists(folder) ? folder : null;
    }

    private static SubtitleDocument CreateBlankDocument()
    {
        var document = new SubtitleDocument();
        document.EnsureTrack();
        document.MarkSaved();
        return document;
    }

    private static string L(string key) => LocalizationService.Get(key);
    private static string F(string key, params object[] arguments) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, L(key), arguments);
}

internal sealed record SubtitleSessionHost(
    nint WindowHandle,
    Func<AppSettings> GetSettings,
    Func<string?> GetPlaybackSource,
    Func<SubtitleDisplayMode?> GetDisplayMode,
    Func<Task<bool>> PrepareForLoadAsync,
    Action<SubtitleDocument> DocumentChanged,
    Action<SubtitleDocument> DocumentLoaded,
    Action<string> SetStatus,
    WindowDialogService Dialogs);
