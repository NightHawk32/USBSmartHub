using System;
using Velopack;

namespace UsbSmartHub.App;

/// <summary>
/// Process entry point.
///
/// Velopack runs the installed executable with its own arguments while it
/// installs, updates and uninstalls the app. <see cref="VelopackApp.Run"/>
/// answers those and exits before any window exists, so it has to come first.
/// In a plain development build it does nothing and returns at once.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
