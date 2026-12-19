using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace AIMediaWorker.Views;

public sealed partial class ModalDialogWindow : Window
{
    private readonly Window _owner;
    private readonly TaskCompletionSource<ContentDialogResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Button? _defaultButton;
    private ContentDialogResult _result;

    internal ModalDialogWindow(Window owner, ElementTheme theme, ContentDialog dialog)
    {
        InitializeComponent();
        _owner = owner;
        WindowOwner.Attach(this, owner);
        Root.RequestedTheme = theme;
        Title = Heading.Text = dialog.Title?.ToString() ?? string.Empty;
        var content = dialog.Content;
        dialog.Content = null;
        Body.Content = content is string text ? new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } : content;
        ConfigureButton(Primary, dialog.PrimaryButtonText, dialog.IsPrimaryButtonEnabled);
        ConfigureButton(Secondary, dialog.SecondaryButtonText, dialog.IsSecondaryButtonEnabled);
        ConfigureButton(Cancel, dialog.CloseButtonText, true);
        _defaultButton = dialog.DefaultButton switch
        {
            ContentDialogButton.Primary => Primary,
            ContentDialogButton.Secondary => Secondary,
            ContentDialogButton.Close => Cancel,
            _ => null
        };
        if (_defaultButton != null && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent))
            _defaultButton.Style = (Style)accent;

        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        Closed += (_, _) =>
        {
            Body.SizeChanged -= OnBodySizeChanged;
            _completion.TrySetResult(_result);
        };
    }

    private static void ConfigureButton(Button button, string text, bool enabled)
    {
        button.Content = text;
        button.IsEnabled = enabled;
        button.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal async Task<ContentDialogResult> ShowAsync()
    {
        var handle = WindowNative.GetWindowHandle(_owner);
        FitToContent();
        Body.SizeChanged += OnBodySizeChanged;
        EnableWindow(handle, false);
        try
        {
            Activate();
            return await _completion.Task;
        }
        finally
        {
            EnableWindow(handle, true);
            _owner.Activate();
        }
    }

    private void OnBodySizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Height > 0 && !_completion.Task.IsCompleted) FitToContent();
    }

    private void FitToContent()
    {
        var owner = _owner.AppWindow;
        var work = DisplayArea.GetFromWindowId(owner.Id, DisplayAreaFallback.Nearest).WorkArea;
        var scale = _owner.Content.XamlRoot.RasterizationScale;
        var padding = Root.Padding;
        var horizontal = padding.Left + padding.Right;
        Actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var contentWidth = Body.Content is FrameworkElement element
            ? Math.Max(element.MinWidth, double.IsNaN(element.Width) ? 0 : element.Width) : 0;
        var width = Math.Max(460, Math.Max(contentWidth, Actions.DesiredSize.Width) + horizontal);
        width = Math.Min(width, (work.Width - 32) / scale);
        // Measure the content independently of the current viewport so expanding
        // the license list can grow the window even when scroll bars are active.
        var available = new Size(Math.Max(1, width - horizontal), double.PositiveInfinity);
        Heading.Measure(available);
        Body.Measure(available);
        var height = padding.Top + padding.Bottom + 2 * Root.RowSpacing +
            Heading.DesiredSize.Height + Body.DesiredSize.Height + Actions.DesiredSize.Height;
        var client = new SizeInt32((int)Math.Ceiling(width * scale),
            Math.Min(work.Height - 32, (int)Math.Ceiling(height * scale)));
        if (AppWindow.ClientSize.Width != client.Width || AppWindow.ClientSize.Height != client.Height)
            AppWindow.ResizeClient(client);
        var size = AppWindow.Size;
        var x = owner.Position.X + (owner.Size.Width - size.Width) / 2;
        var y = owner.Position.Y + (owner.Size.Height - size.Height) / 2;
        AppWindow.Move(new PointInt32(
            Math.Clamp(x, work.X, work.X + Math.Max(0, work.Width - size.Width)),
            Math.Clamp(y, work.Y, work.Y + Math.Max(0, work.Height - size.Height))));
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            Close();
        }
        else if (args.Key == VirtualKey.Enter && args.OriginalSource is not Button &&
                 _defaultButton is { IsEnabled: true, Visibility: Visibility.Visible })
        {
            args.Handled = true;
            Complete(_defaultButton);
        }
    }

    private void OnPrimary(object sender, RoutedEventArgs args) => Complete(Primary);
    private void OnSecondary(object sender, RoutedEventArgs args) => Complete(Secondary);
    private void OnCancel(object sender, RoutedEventArgs args) => Close();

    private void Complete(Button button)
    {
        _result = button == Primary ? ContentDialogResult.Primary :
            button == Secondary ? ContentDialogResult.Secondary : ContentDialogResult.None;
        Close();
    }

    [DllImport("user32.dll")] private static extern bool EnableWindow(nint window, bool enabled);
}
