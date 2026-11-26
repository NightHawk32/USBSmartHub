using System;
using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using UsbSmartHub.App.ViewModels;
using Application = System.Windows.Application;
using UsbSmartHub.Service;

namespace UsbSmartHub.App;

/// <summary>
/// Application entry point.
///
/// The app is a background service with a window attached rather than the
/// other way round: the hub watcher runs for as long as the process lives, the
/// window can be closed to the tray, and shutdown is explicit.
/// </summary>
public partial class App : Application
{
    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private NotifyIcon? _trayIcon;
    private SettingsStore? _settings;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = CommandLineOptions.Parse(e.Args);

        _settings = new SettingsStore();

        // The command line wins over the remembered preference, so a shortcut
        // can force simulation on without changing the saved settings.
        var simulatedHubs = options.SimulatedHubs > 0
            ? options.SimulatedHubs
            : (_settings.Settings.SimulationEnabled ? 1 : 0);

        _viewModel = new MainViewModel(Dispatcher, _settings, simulatedHubs,
                                      options.SimulatedChannels, options);

        CreateTrayIcon();

        _window = new MainWindow { DataContext = _viewModel };

        if (!options.StartHidden && !_settings.Settings.StartMinimised)
        {
            _window.Show();
        }
    }

    private void CreateTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("All outputs off", null, (_, _) => _viewModel?.AllHubsOffCommand.Execute(null));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());

        _trayIcon = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Visible = true,
            Text = "USB Smart Hub",
            ContextMenuStrip = menu,
        };

        _trayIcon.DoubleClick += (_, _) => ShowWindow();
    }

    /// <summary>
    /// The application icon at the size the notification area wants, picked
    /// from the multi-size .ico so Windows does not scale the 256 px image.
    /// </summary>
    private static Icon LoadTrayIcon()
    {
        var resource = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        if (resource is null)
        {
            return SystemIcons.Application;
        }

        using var stream = resource.Stream;
        return new Icon(stream, SystemInformation.SmallIconSize);
    }

    /// <summary>Brings the window back from the tray, creating it if needed.</summary>
    internal void ShowWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        _viewModel?.Dispose();
        _settings?.Dispose();

        base.OnExit(e);
    }
}
