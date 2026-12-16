using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using UsbSmartHub.App.Services;
using UsbSmartHub.Core;
using UsbSmartHub.Service;

namespace UsbSmartHub.App.ViewModels;

/// <summary>
/// Tracks every hub plugged into this machine and exposes the one the user is
/// currently looking at.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly SmartHubWatcher _watcher;
    private readonly SettingsStore _settings;
    private readonly Dispatcher _dispatcher;
    private readonly int _simulatedChannels;
    private HubViewModel? _selectedHub;
    private bool _disposed;

    public MainViewModel(SettingsStore settings,
                         int simulatedHubs = 0, int simulatedChannels = Protocol.MaxChannels,
                         CommandLineOptions? options = null,
                         Func<string, Task>? copyToClipboard = null)
    {
        var dispatcher = Dispatcher.UIThread;
        _dispatcher = dispatcher;
        _settings = settings;
        _settings.HubsChanged += OnSettingsChangedElsewhere;
        _simulatedChannels = simulatedChannels;

        _watcher = new SmartHubWatcher();
        _watcher.HubConnected += OnHubConnected;
        _watcher.HubDisconnected += OnHubDisconnected;

        AllHubsOffCommand = new RelayCommand(() =>
        {
            foreach (var hub in Hubs)
            {
                hub.AllOffCommand.Execute(null);
            }
        });

        AddSimulatedHubCommand = new RelayCommand(_ => _watcher.AddSimulatedHub(_simulatedChannels));
        RemoveSimulatedHubCommand = new RelayCommand(
            _ => _watcher.RemoveSimulatedHub(),
            _ => SimulationEnabled);

        _watcher.Rescan();

        for (var i = 0; i < simulatedHubs; i++)
        {
            _watcher.AddSimulatedHub(_simulatedChannels);
        }

        // The servers come up last, so the first request they answer already
        // sees whatever was plugged in at startup.
        var access = new HubAccessAdapter(this, dispatcher);

        WebApi = new IntegrationViewModel(
            "Web API", "REST for test scripts", string.Empty,
            new WebApiServer(access), settings.Settings.WebApi, WebApiServer.DefaultPort,
            settings, dispatcher, copyToClipboard, options?.WebApiEnabled, options?.WebApiPort);

        Mcp = new IntegrationViewModel(
            "MCP server", "Tools for AI clients", "/mcp",
            new McpServer(access), settings.Settings.Mcp, McpServer.DefaultPort,
            settings, dispatcher, copyToClipboard, options?.McpEnabled, options?.McpPort);

        Updates = new UpdateViewModel(settings, dispatcher);

        AutoStart = new AutoStartViewModel(Service.AutoStart.ForCurrentPlatform());

        RelayCommand.RequeryAll();
    }

    /// <summary>The switch that starts the app, in the tray, at login.</summary>
    public AutoStartViewModel AutoStart { get; }

    /// <summary>The installed version and the GitHub release check.</summary>
    public UpdateViewModel Updates { get; }

    public ObservableCollection<HubViewModel> Hubs { get; } = [];

    /// <summary>The JSON API for test automation, and its switch in the rail.</summary>
    public IntegrationViewModel WebApi { get; }

    /// <summary>The Model Context Protocol endpoint, and its switch in the rail.</summary>
    public IntegrationViewModel Mcp { get; }

    /// <summary>The same two servers as a list, which is what the rail binds to.</summary>
    public IReadOnlyList<IntegrationViewModel> Integrations => [WebApi, Mcp];

    public RelayCommand AllHubsOffCommand { get; }

    public RelayCommand AddSimulatedHubCommand { get; }

    public RelayCommand RemoveSimulatedHubCommand { get; }

    /// <summary>
    /// Drives the simulation switch in the device rail. Turning it on adds one
    /// simulated hub, turning it off removes every simulated hub, so the UI can
    /// be exercised end to end with no hardware present.
    /// </summary>
    public bool SimulationEnabled
    {
        get => _watcher.SimulatedCount > 0;
        set
        {
            if (value == SimulationEnabled)
            {
                return;
            }

            if (value)
            {
                _watcher.AddSimulatedHub(_simulatedChannels);
            }
            else
            {
                _watcher.RemoveAllSimulatedHubs();
            }

            _settings.Settings.SimulationEnabled = value;
            _settings.SaveDeferred();

            OnPropertyChanged();
        }
    }

    public int SimulatedHubCount => _watcher.SimulatedCount;

    public HubViewModel? SelectedHub
    {
        get => _selectedHub;
        set
        {
            if (SetProperty(ref _selectedHub, value))
            {
                OnPropertyChanged(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => _selectedHub is not null;

    public bool HasAnyHub => Hubs.Count > 0;

    /// <summary>Combined draw across every connected hub, for the tray tooltip.</summary>
    public double TotalWatts => Hubs.Sum(h => h.TotalWatts);

    public string StatusLine => Hubs.Count switch
    {
        0 => "No hub connected",
        1 => "1 hub connected",
        var n => $"{n} hubs connected",
    };

    /// <summary>
    /// Asks the watcher to look again, which the window calls when Windows
    /// reports a device change.
    /// </summary>
    public void Rescan() => _watcher.Rescan();

    private void OnHubConnected(object? sender, IHub hub)
    {
        _dispatcher.Invoke(() =>
        {
            if (_disposed || Hubs.Any(h => h.DevicePath == hub.DevicePath))
            {
                return;
            }

            var vm = new HubViewModel(hub, _settings, _dispatcher);
            Hubs.Add(vm);

            SelectedHub ??= vm;

            RaiseSetChanged();
        });
    }

    private void OnHubDisconnected(object? sender, IHub hub)
    {
        _dispatcher.Invoke(() =>
        {
            var vm = Hubs.FirstOrDefault(h => h.DevicePath == hub.DevicePath);
            if (vm is null)
            {
                return;
            }

            Hubs.Remove(vm);
            vm.Dispose();

            if (ReferenceEquals(SelectedHub, vm))
            {
                SelectedHub = Hubs.FirstOrDefault();
            }

            RaiseSetChanged();
        });
    }

    /// <summary>
    /// Another program, typically the Python client, changed names or
    /// descriptions in the shared settings file.
    /// </summary>
    private void OnSettingsChangedElsewhere(object? sender, EventArgs e)
    {
        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            foreach (var hub in Hubs)
            {
                hub.ReloadSaved();
            }
        });
    }

    private void RaiseSetChanged()
    {
        OnPropertyChanged(nameof(HasAnyHub));
        OnPropertyChanged(nameof(StatusLine));
        OnPropertyChanged(nameof(SimulationEnabled));
        OnPropertyChanged(nameof(SimulatedHubCount));
        RelayCommand.RequeryAll();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.HubsChanged -= OnSettingsChangedElsewhere;

        // Stop answering requests before the hubs go away, so an in flight call
        // cannot reach a half disposed view model.
        WebApi.Dispose();
        Mcp.Dispose();
        Updates.Dispose();

        _settings.SaveNow();

        _watcher.HubConnected -= OnHubConnected;
        _watcher.HubDisconnected -= OnHubDisconnected;
        _watcher.Dispose();

        foreach (var hub in Hubs)
        {
            hub.Dispose();
        }

        Hubs.Clear();
    }
}
