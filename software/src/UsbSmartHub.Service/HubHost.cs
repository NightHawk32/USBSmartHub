using System;
using System.Collections.Generic;
using System.Linq;
using UsbSmartHub.Core;

namespace UsbSmartHub.Service;

/// <summary>
/// Everything the servers need, with no user interface behind it.
///
/// The desktop application answers <see cref="IHubAccess"/> through its view
/// models, so a click and an API call share one path. The headless daemon has
/// no view models, so this class plays the same part directly over the hub
/// watcher and the settings file. The two produce the same snapshots, from the
/// same <see cref="ChannelStates"/> rules and the same settings records.
/// </summary>
public sealed class HubHost : IHubAccess, IDisposable
{
    private readonly SmartHubWatcher _watcher;
    private readonly SettingsStore _settings;
    private readonly List<IHub> _hubs = [];
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>Raised on the watcher's thread when a hub has been opened.</summary>
    public event EventHandler<IHub>? HubConnected;

    /// <summary>Raised on the watcher's thread after a hub went away.</summary>
    public event EventHandler<IHub>? HubDisconnected;

    public HubHost(SettingsStore settings, int simulatedHubs = 0,
                   int simulatedChannels = Protocol.MaxChannels)
    {
        _settings = settings;

        _watcher = new SmartHubWatcher();
        _watcher.HubConnected += OnConnected;
        _watcher.HubDisconnected += OnDisconnected;

        // The watcher's timer fires straight away, but a caller that serves its
        // first request a moment later should already see what is plugged in.
        _watcher.Rescan();

        for (var i = 0; i < simulatedHubs; i++)
        {
            _watcher.AddSimulatedHub(simulatedChannels);
        }
    }

    private void OnConnected(object? sender, IHub hub)
    {
        lock (_lock)
        {
            if (!_hubs.Any(h => h.DevicePath == hub.DevicePath))
            {
                _hubs.Add(hub);
            }
        }

        HubConnected?.Invoke(this, hub);
    }

    private void OnDisconnected(object? sender, IHub hub)
    {
        lock (_lock)
        {
            _hubs.RemoveAll(h => h.DevicePath == hub.DevicePath);
        }

        HubDisconnected?.Invoke(this, hub);
    }

    public IReadOnlyList<HubSnapshot> GetHubs()
    {
        List<IHub> hubs;
        lock (_lock)
        {
            hubs = _hubs.ToList();
        }

        return hubs.Select(Snapshot).ToArray();
    }

    public void SetPort(string serial, int index, bool on) =>
        Find(serial, index).SetChannel(index, on);

    public void SetAllPorts(string serial, bool on) =>
        Find(serial).SetChannelMask(on ? (byte)0xFF : (byte)0x00);

    public void RenamePort(string serial, int index, string? name)
    {
        var hub = Find(serial, index);
        _settings.Settings.SetChannelLabel(hub.SerialNumber, index, name);
        _settings.SaveDeferred();
    }

    public void DescribePort(string serial, int index, string? description)
    {
        var hub = Find(serial, index);
        _settings.Settings.SetChannelDescription(hub.SerialNumber, index, description);
        _settings.SaveDeferred();
    }

    public void RenameHub(string serial, string? name)
    {
        var hub = Find(serial);
        var trimmed = AppSettings.Normalise(name, AppSettings.MaxNameLength);

        // Storing the device's own name would freeze it, so the product string
        // clears the override, as it does in the desktop application.
        _settings.Settings.ForHub(hub.SerialNumber).Name =
            trimmed is null || trimmed == hub.ProductName ? null : trimmed;
        _settings.SaveDeferred();
    }

    public void ClearFaults(string serial) => Find(serial).ClearFaults();

    public void Identify(string serial, int seconds) =>
        Find(serial).Identify((byte)Math.Clamp(seconds, 1, 60));

    public void SetAutoOff(string serial, bool enabled) => Find(serial).SetAutoOff(enabled);

    /// <summary>
    /// Re-finds a hub by serial on every call, because it may have been
    /// unplugged since the caller's snapshot was taken.
    /// </summary>
    private IHub Find(string serial, int? channel = null)
    {
        IHub? hub;
        lock (_lock)
        {
            hub = _hubs.FirstOrDefault(h => h.SerialNumber.Equals(serial, StringComparison.OrdinalIgnoreCase));
        }

        if (hub is null)
        {
            throw HubRequestException.NotFound($"Hub {serial} is no longer connected.");
        }

        if (channel is { } index)
        {
            var count = ChannelCount(hub);
            if (index < 0 || index >= count)
            {
                throw HubRequestException.BadRequest($"Hub {serial} has ports 1..{count}, not {index + 1}.");
            }
        }

        return hub;
    }

    private static int ChannelCount(IHub hub)
    {
        int count = hub.LastStatus is { ChannelCount: > 0 } status
            ? status.ChannelCount
            : hub.Info?.ChannelCount ?? Protocol.MaxChannels;

        return Math.Clamp(count, 1, Protocol.MaxChannels);
    }

    private HubSnapshot Snapshot(IHub hub)
    {
        var status = hub.LastStatus;
        var count = ChannelCount(hub);
        var settings = _settings.Settings;

        var ports = new List<PortSnapshot>(count);
        for (var i = 0; i < count; i++)
        {
            var name = settings.GetChannelLabel(hub.SerialNumber, i)
                ?? (hub as SimulatedHub)?.GetChannelLoadName(i);

            var state = status?.StateOf(i) ?? ChannelState.Off;
            var measurement = status?.Channels[i];

            ports.Add(new PortSnapshot(
                Index: i,
                Number: i + 1,
                Name: string.IsNullOrWhiteSpace(name) ? null : name,
                DisplayName: string.IsNullOrWhiteSpace(name) ? $"CH {i + 1}" : name,
                Description: settings.GetChannelDescription(hub.SerialNumber, i),
                On: status?.IsEnabled(i) ?? false,
                Faulted: status?.IsFaulted(i) ?? false,
                PowerGood: status?.IsPowerGood(i) ?? true,
                SensorOnline: status?.IsOnline(i) ?? true,
                State: state.ApiName(),
                Volts: Math.Round(measurement?.Volts ?? 0, 4),
                Amps: Math.Round(measurement?.Amps ?? 0, 5),
                Watts: Math.Round(measurement?.Watts ?? 0, 4)));
        }

        var hubName = settings.Hubs.TryGetValue(hub.SerialNumber, out var hubSettings)
            && !string.IsNullOrWhiteSpace(hubSettings.Name)
                ? hubSettings.Name!
                : hub.ProductName;

        return new HubSnapshot(
            Serial: hub.SerialNumber,
            Name: hubName,
            ProductName: hub.ProductName,
            Simulated: hub.IsSimulated,
            Firmware: hub.Info?.FirmwareVersion ?? "unknown",
            PortCount: count,
            PortsOn: ports.Count(p => p.On),
            Fault: ports.Any(p => p.Faulted),
            AutoOff: status?.Flags.HasFlag(HubFlags.AutoOff) ?? false,
            TotalWatts: Math.Round(ports.Sum(p => p.Watts), 3),
            UptimeSeconds: Math.Round((status?.UptimeMs ?? 0) / 1000.0, 3),
            Ports: ports);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watcher.HubConnected -= OnConnected;
        _watcher.HubDisconnected -= OnDisconnected;
        _watcher.Dispose();

        lock (_lock)
        {
            _hubs.Clear();
        }
    }
}
