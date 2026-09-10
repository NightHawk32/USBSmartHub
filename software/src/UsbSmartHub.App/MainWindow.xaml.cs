using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using UsbSmartHub.App.ViewModels;
using UsbSmartHub.Core;

namespace UsbSmartHub.App;

public partial class MainWindow : Window
{
    private IntPtr _deviceNotificationHandle = IntPtr.Zero;

    public MainWindow()
    {
        InitializeComponent();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // A rescan timer already covers discovery; hooking WM_DEVICECHANGE on
        // top of it just makes plugging a hub in feel immediate.
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            RegisterForDeviceNotifications(source.Handle);
        }
    }

    private void RegisterForDeviceNotifications(IntPtr hwnd)
    {
        NativeInterop.HidD_GetHidGuid(out var hidGuid);

        var filter = new NativeInterop.DEV_BROADCAST_DEVICEINTERFACE
        {
            dbcc_size = Marshal.SizeOf<NativeInterop.DEV_BROADCAST_DEVICEINTERFACE>(),
            dbcc_devicetype = NativeInterop.DBT_DEVTYP_DEVICEINTERFACE,
            dbcc_classguid = hidGuid,
        };

        var buffer = Marshal.AllocHGlobal(filter.dbcc_size);
        try
        {
            Marshal.StructureToPtr(filter, buffer, false);
            _deviceNotificationHandle = NativeInterop.RegisterDeviceNotification(
                hwnd, buffer, NativeInterop.DEVICE_NOTIFY_WINDOW_HANDLE);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeInterop.WM_DEVICECHANGE)
        {
            var evt = wParam.ToInt32();
            if (evt is NativeInterop.DBT_DEVICEARRIVAL or NativeInterop.DBT_DEVICEREMOVECOMPLETE)
            {
                ViewModel?.Rescan();
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Enter and Escape both finish editing an inline label. The text is bound
    /// with PropertyChanged so it is already saved; moving focus away just
    /// dismisses the caret and gives the keyboard back to the window.
    /// </summary>
    private void OnInlineEditKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
        {
            return;
        }

        if (sender is TextBox box)
        {
            var scope = FocusManager.GetFocusScope(box);
            FocusManager.SetFocusedElement(scope, this);
            Keyboard.ClearFocus();
        }

        e.Handled = true;
    }

    private void OnMinimise(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximiseRestore(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Closing hides the window instead of ending the process: the app is
    /// meant to keep monitoring from the tray. Exiting is done from the tray
    /// menu, which calls Shutdown.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Equals(Application.Current?.Dispatcher.HasShutdownStarted, true))
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (_deviceNotificationHandle != IntPtr.Zero)
        {
            NativeInterop.UnregisterDeviceNotification(_deviceNotificationHandle);
            _deviceNotificationHandle = IntPtr.Zero;
        }

        base.OnClosing(e);
    }
}

/// <summary>
/// The handful of Win32 entry points the window needs for hot plug
/// notifications. The transport layer keeps its own copies in
/// <see cref="UsbSmartHub.Core"/>, which are internal to that assembly.
/// </summary>
internal static class NativeInterop
{
    internal const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
    internal const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
    internal const int WM_DEVICECHANGE = 0x0219;
    internal const int DBT_DEVICEARRIVAL = 0x8000;
    internal const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    [StructLayout(LayoutKind.Sequential)]
    internal struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public int dbcc_size;
        public int dbcc_devicetype;
        public int dbcc_reserved;
        public Guid dbcc_classguid;
        public short dbcc_name;
    }

    [DllImport("hid.dll", SetLastError = true)]
    internal static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr RegisterDeviceNotification(
        IntPtr recipient, IntPtr notificationFilter, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnregisterDeviceNotification(IntPtr handle);
}
