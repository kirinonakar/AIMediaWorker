using AIMediaWorker.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AIMediaWorker.Views;

/// <summary>Serializes modal dialogs and coordinates them with the native video child window.</summary>
internal sealed class WindowDialogService
{
    private readonly FrameworkElement _root;
    private readonly Window _owner;
    private readonly SemaphoreSlim _dialogLock = new(1, 1);

    public WindowDialogService(Window owner, FrameworkElement root)
    {
        _root = root;
        _owner = owner;
    }

    public ContentDialog Create(string title, object content, string primaryText) => new ContentDialog
    {
        Title = title,
        Content = content,
        PrimaryButtonText = primaryText,
        CloseButtonText = LocalizationService.Get("CancelButtonText"),
        DefaultButton = ContentDialogButton.Primary
    };

    public async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _dialogLock.WaitAsync();
        try
        {
            return await new ModalDialogWindow(_owner, _root.ActualTheme, dialog).ShowAsync();
        }
        finally
        {
            _dialogLock.Release();
        }
    }

    public Task ShowMessageAsync(string title, string message) => ShowAsync(new ContentDialog
    {
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        CloseButtonText = LocalizationService.Get("OkButton")
    });
}
