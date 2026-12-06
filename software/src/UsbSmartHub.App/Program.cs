using System;
using Avalonia;
using Velopack;

namespace UsbSmartHub.App;

/// <summary>
/// Process entry point.
///
/// Velopack runs the installed executable with its own arguments while it
/// installs, updates and uninstalls the app. <see cref="VelopackApp.Run"/>
/// answers those and exits before any window exists, so it has to come first.
/// In a plain development build it does nothing and returns at once.
///
/// Then only one copy may run: a second launch, from a shortcut or the
/// application menu, hands its request to the first and exits. Two copies
/// would fight over the hubs and the server ports, and on a Linux desktop with
/// no tray, launching the app again is how a hidden window comes back.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        VelopackApp.Build().Run();

        using var instance = SingleInstance.TryAcquire();
        if (instance is null)
        {
            SingleInstance.SignalFirstInstance(args);
            return 0;
        }

        App.Instance = instance;

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Also used by the XAML previewer, so it must stay public and static.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new X11PlatformOptions
            {
                // The tray icon talks StatusNotifierItem over D-Bus, which is
                // what KDE, XFCE and GNOME with the AppIndicator extension show.
                UseDBusMenu = true,
            })
            .LogToTrace();
}
