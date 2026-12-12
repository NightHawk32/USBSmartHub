using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using UsbSmartHub.App.ViewModels;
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
    private TrayIcon? _trayIcon;
    private SettingsStore? _settings;
    private IClassicDesktopStyleApplicationLifetime? _desktop;

    /// <summary>Set by <see cref="Program"/> before the UI starts.</summary>
    internal static SingleInstance? Instance { get; set; }

    /// <summary>True once Exit was chosen, so closing the window really closes it.</summary>
    internal static bool IsShuttingDown { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        _desktop = desktop;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var options = CommandLineOptions.Parse(desktop.Args ?? []);

        _settings = new SettingsStore();

        // The command line wins over the remembered preference, so a shortcut
        // can force simulation on without changing the saved settings.
        var simulatedHubs = options.SimulatedHubs > 0
            ? options.SimulatedHubs
            : (_settings.Settings.SimulationEnabled ? 1 : 0);

        _window = new MainWindow { Icon = LoadIcon() };

        var window = _window;
        ViewModels.HubViewModel.Confirm = (title, message, confirmText) =>
            ConfirmDialog.AskAsync(window, title, message, confirmText);

        _viewModel = new MainViewModel(_settings, simulatedHubs, options.SimulatedChannels,
                                       options, text => _window.SetClipboardAsync(text));
        _window.DataContext = _viewModel;

        _viewModel.Updates.UpdateReady += OnUpdateReady;
        _viewModel.Updates.Restarting += (_, _) =>
        {
            // Otherwise the old icon lingers in the tray until hovered.
            if (_trayIcon is not null)
            {
                _trayIcon.IsVisible = false;
            }
        };
        _viewModel.Updates.PropertyChanged += OnUpdatesChanged;

        CreateTrayIcon();

        if (Instance is not null)
        {
            Instance.ActivationRequested += (_, _) => Dispatcher.UIThread.Post(ShowWindow);
        }

        desktop.Exit += OnExit;

        if (!options.StartHidden && !_settings.Settings.StartMinimised)
        {
            _window.Show();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static WindowIcon LoadIcon()
    {
        // Windows takes every size from the .ico; X11 and the Linux tray want
        // a plain bitmap.
        var asset = OperatingSystem.IsWindows() ? "app.ico" : "app.png";
        using var stream = AssetLoader.Open(new Uri($"avares://UsbSmartHub/Assets/{asset}"));
        return new WindowIcon(stream);
    }

    private void CreateTrayIcon()
    {
        _trayIcon = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = "USB Smart Hub",
            IsVisible = true,
        };

        _trayIcon.Clicked += (_, _) => ShowWindow();
        RebuildTrayMenu();

        TrayIcon.SetIcons(this, [_trayIcon]);
    }

    /// <summary>
    /// The menu is rebuilt rather than edited, whenever the updater changes
    /// state, so its update entry always says what it will do.
    /// </summary>
    private void RebuildTrayMenu()
    {
        if (_trayIcon is null)
        {
            return;
        }

        var menu = new NativeMenu();
        menu.Add(Item("Open", ShowWindow));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("All outputs off", () => _viewModel?.AllHubsOffCommand.Execute(null)));

        var updates = _viewModel?.Updates;
        if (updates is { IsSupported: true })
        {
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(updates.IsReadyToApply
                ? Item($"Restart to update to {updates.PendingVersion}", updates.ApplyAndRestart)
                : Item("Check for updates", () => _ = updates.CheckAsync(userInitiated: true),
                       updates.CheckCommand.CanExecute(null)));
        }

        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Exit", Shutdown));

        _trayIcon.Menu = menu;
    }

    private static NativeMenuItem Item(string header, Action action, bool enabled = true)
    {
        var item = new NativeMenuItem(header) { IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void OnUpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UpdateViewModel.State))
        {
            RebuildTrayMenu();
        }
    }

    /// <summary>
    /// Tells a user who keeps the app in the tray that a restart is due: the
    /// tray tooltip says so, and the window shows a notice next time it opens.
    /// </summary>
    private void OnUpdateReady(object? sender, string version)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.ToolTipText = $"USB Smart Hub, update {version} ready";
        }

        _window?.ShowNotice("Update ready",
            $"Version {version} has been downloaded. Restart from the rail or the tray menu, "
            + "or it is installed the next time the app exits.");
    }

    /// <summary>Brings the window back from the tray.</summary>
    internal void ShowWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    internal void Shutdown()
    {
        IsShuttingDown = true;
        _desktop?.Shutdown();
    }

    private void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        IsShuttingDown = true;

        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
        }

        // Read before disposing: a downloaded update is handed to Velopack's
        // helper, which installs it once this process has gone.
        var updates = _viewModel?.Updates;

        _viewModel?.Dispose();
        _settings?.Dispose();

        updates?.ApplyOnExit();
    }
}
