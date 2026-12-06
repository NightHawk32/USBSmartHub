using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;

namespace UsbSmartHub.App;

public partial class MainWindow : Window
{
    private readonly WindowNotificationManager _notifications;

    public MainWindow()
    {
        InitializeComponent();

        _notifications = new WindowNotificationManager(this)
        {
            Position = NotificationPosition.BottomRight,
            MaxItems = 2,
        };

        if (OperatingSystem.IsWindows())
        {
            // The app draws its own caption on Windows, keeping the system's
            // resize borders, snap layouts and shadow.
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = 40;

            TitleBar.PointerPressed += OnTitleBarPointerPressed;
            TitleBar.DoubleTapped += (_, _) => ToggleMaximised();
        }
        else
        {
            // Linux desktops draw their own frame; a client drawn one loses
            // resizing and snapping there, so keep the desktop's and drop the
            // duplicate buttons.
            CaptionButtons.IsVisible = false;
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    /// <summary>
    /// Enter and Escape both finish editing an inline field. The text is bound
    /// directly, so it is already saved; dropping focus just dismisses the
    /// caret and gives the keyboard back to the window.
    /// </summary>
    private void OnInlineEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
        {
            return;
        }

        FocusManager?.ClearFocus();
        e.Handled = true;
    }

    private void OnMinimise(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximiseRestore(object? sender, RoutedEventArgs e) => ToggleMaximised();

    private void ToggleMaximised() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Closing hides the window instead of ending the process: the app is
    /// meant to keep monitoring from the tray. Exiting is done from the tray
    /// menu. Launching the app again brings the window back, which is the way
    /// back on a Linux desktop that shows no tray.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!App.IsShuttingDown)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    /// <summary>A short notice in the corner of the window.</summary>
    internal void ShowNotice(string title, string message) =>
        _notifications.Show(new Notification(title, message, NotificationType.Information, TimeSpan.FromSeconds(12)));

    internal async Task SetClipboardAsync(string text)
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }
        }
        catch (Exception)
        {
            // The clipboard is occasionally locked by another process, and
            // failing to copy a URL is not worth a dialog.
        }
    }
}
