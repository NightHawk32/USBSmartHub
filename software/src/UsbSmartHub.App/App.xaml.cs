using System;
using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using UsbSmartHub.App.ViewModels;
using Application = System.Windows.Application;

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

        _viewModel.Updates.UpdateReady += OnUpdateReady;
        _viewModel.Updates.Restarting += (_, _) =>
        {
            // Otherwise the old icon lingers in the tray until hovered.
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
            }
        };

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

        var updates = _viewModel?.Updates;
        if (updates is { IsSupported: true })
        {
            var checkItem = menu.Items.Add("Check for updates", null, (_, _) => _ = updates.CheckAsync(userInitiated: true));
            var restartItem = menu.Items.Add("Restart to update", null, (_, _) => updates.ApplyAndRestart());

            // The menu is built once, so its two update entries follow the
            // updater's state each time it is opened.
            menu.Opening += (_, _) =>
            {
                restartItem.Visible = updates.IsReadyToApply;
                restartItem.Text = $"Restart to update to {updates.PendingVersion}";
                checkItem.Visible = !updates.IsReadyToApply;
                checkItem.Enabled = updates.CheckCommand.CanExecute(null);
            };

            menu.Items.Add(new ToolStripSeparator());
        }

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
    /// The application icon at the size the notification area uses at the
    /// current DPI, so Windows picks the hand drawn small frame rather than
    /// scaling the large one down.
    /// </summary>
    private static Icon LoadTrayIcon()
    {
        try
        {
            var resource = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (resource is not null)
            {
                using var stream = resource.Stream;
                return new Icon(stream, SystemInformation.SmallIconSize);
            }
        }
        catch (Exception)
        {
            // Fall through to the stock icon rather than having no tray entry.
        }

        return SystemIcons.Application;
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

    /// <summary>Tells a user who keeps the app in the tray that a restart is due.</summary>
    private void OnUpdateReady(object? sender, string version)
    {
        if (_trayIcon is null)
        {
            return;
        }

        _trayIcon.BalloonTipTitle = "USB Smart Hub update ready";
        _trayIcon.BalloonTipText =
            $"Version {version} has been downloaded. Restart from the tray menu, or it is installed the next time the app exits.";
        _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
        _trayIcon.ShowBalloonTip(8000);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        // Read before disposing: a downloaded update is handed to Velopack's
        // helper, which installs it once this process has gone.
        var updates = _viewModel?.Updates;

        _viewModel?.Dispose();
        _settings?.Dispose();

        updates?.ApplyOnExit();

        base.OnExit(e);
    }
}
