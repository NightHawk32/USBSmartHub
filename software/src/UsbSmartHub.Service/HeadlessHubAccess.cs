using System;
using System.Collections.Generic;
using System.Linq;
using UsbSmartHub.Core;

namespace UsbSmartHub.Service;

/// <summary>
/// <see cref="IHubAccess"/> with no user interface behind it, for the
/// headless daemon.
///
/// The desktop application answers the servers through its view models, so a
/// request and a click take the same path. Here there are no view models, so
/// this class works straight on the hubs the watcher found, and reproduces the
/// few rules the view models carry: how a channel's state is classified, what
/// a hub or a port is called when nobody has named it, and how names are
/// saved. Responses are shaped identically, so a script cannot tell which of
/// the two it is talking to.
///
/// It is called from both servers' listener threads at once. Hubs are
/// thread safe already; the shared settings are guarded by the store's lock.
/// </summary>
public sealed class HeadlessHubAccess : IHubAccess, IDisposable
{
    private readonly SmartHubWatcher _watcher;
    private readonly SettingsStore _store;
    private readonly List<IHub> _hubs = [];
    private readonly object _lock = new();

    public HeadlessHubAccess(SmartHubWatcher watcher, SettingsStore store)
    {
        _watcher = watcher;
        _store = store;

        _watcher.HubConnected += OnConnected;
        _watcher.HubDisconnected += OnDisconnected;

        foreach (var hub in _watcher.Hubs)
        {
            OnConnected(this, hub);
        }
    }

    /// <summary>Raised when a hub appears, for logging.</summary>
    public event EventHandler<IHub>? HubAdded;

    /// <summary>Raised when a hub goes away, for logging.</summary>
    public event EventHandler<IHub>? HubRemoved;

    private void OnConnected(object? sender, IHub hub)
    {
        lock (_lock)
        {
            if (_hubs.Any(h => h.DevicePath == hub.DevicePath))
            {
                return;
            }
            _hubs.Add(hub);
        }

        HubAdded?.Invoke(this, hub);
    }

    private void OnDisconnected(object? sender, IHub hub)
    {
        bool removed;
        lock (_lock)
        {
            removed = _hubs.RemoveAll(h => h.DevicePath == hub.DevicePath) > 0;
        }

        if (removed)
        {
            HubRemoved?.Invoke(this, hub);
        }
    }

    // ------------------------------------------------------------------
    // IHubAccess
    // ------------------------------------------------------------------

    public IReadOnlyList<HubSnapshot> GetHubs()
    {
        List<IHub> hubs;
        lock (_lock)
        {
            hubs = [.. _hubs];
        }

        lock (_store.SyncRoot)
        {
            return hubs.Select(Snapshot).ToArray();
        }
    }

    public void SetPort(string serial, int index, bool on) =>
        WithPort(serial, index).SetChannel(index, on);

    /// <summary>All eight bits whatever the board populates, which the firmware accepts.</summary>
    public void SetAllPorts(string serial, bool on) =>
        Find(serial).SetChannelMask(on ? (byte)0xFF : (byte)0x00);

    public void RenamePort(string serial, int index, string? name)
    {
        var hub = WithPort(serial, index);

        lock (_store.SyncRoot)
        {
            _store.Settings.SetChannelLabel(hub.SerialNumber, index, name);
        }

        _store.SaveDeferred();
    }

    /// <summary>Same rule as the window: the device's own name, or blank, clears the override.</summary>
    public void RenameHub(string serial, string? name)
    {
        var hub = Find(serial);
        var trimmed = name?.Trim() ?? string.Empty;

        lock (_store.SyncRoot)
        {
            _store.Settings.ForHub(hub.SerialNumber).Name =
                string.IsNullOrWhiteSpace(trimmed) || trimmed == hub.ProductName ? null : trimmed;
        }

        _store.SaveDeferred();
    }

    public void ClearFaults(string serial) => Find(serial).ClearFaults();

    public void Identify(string serial, int seconds) =>
        Find(serial).Identify((byte)Math.Clamp(seconds, 1, 60));

    public void SetAutoOff(string serial, bool enabled) => Find(serial).SetAutoOff(enabled);

    // ------------------------------------------------------------------
    // Lookup
    // ------------------------------------------------------------------

    private IHub Find(string serial)
    {
        lock (_lock)
        {
            return _hubs.FirstOrDefault(h => h.SerialNumber.Equals(serial, StringComparison.OrdinalIgnoreCase))
                   ?? throw HubRequestException.NotFound($"Hub {serial} is no longer connected.");
        }
    }

    private IHub WithPort(string serial, int index)
    {
        var hub = Find(serial);
        var count = ChannelCount(hub);

        if (index < 0 || index >= count)
        {
            throw HubRequestException.BadRequest($"Hub {serial} has ports 1..{count}, not {index + 1}.");
        }

        return hub;
    }

    /// <summary>
    /// The count the board reports in its status, which can change while it
    /// runs, falling back to its info report and then to the protocol maximum.
    /// </summary>
    private static int ChannelCount(IHub hub)
    {
        var count = hub.LastStatus?.ChannelCount ?? 0;
        if (count == 0)
        {
            count = hub.Info?.ChannelCount ?? 0;
        }
        return Math.Clamp(count == 0 ? Protocol.MaxChannels : count, 1, Protocol.MaxChannels);
    }

    // ------------------------------------------------------------------
    // Snapshots. Call under the store's lock.
    // ------------------------------------------------------------------

    private HubSnapshot Snapshot(IHub hub)
    {
        var status = hub.LastStatus;
        var count = ChannelCount(hub);
        var ports = Enumerable.Range(0, count).Select(i => Snapshot(hub, status, i)).ToArray();

        var savedName = _store.Settings.Hubs.TryGetValue(hub.SerialNumber, out var saved) ? saved.Name : null;

        return new HubSnapshot(
            Serial: hub.SerialNumber,
            Name: string.IsNullOrWhiteSpace(savedName) ? hub.ProductName : savedName,
            ProductName: hub.ProductName,
            Simulated: hub.IsSimulated,
            Firmware: hub.Info?.FirmwareVersion ?? "unknown",
            PortCount: count,
            PortsOn: ports.Count(p => p.On),
            Fault: ports.Any(p => p.Faulted),
            AutoOff: status?.Flags.HasFlag(HubFlags.AutoOff) ?? false,
            TotalWatts: Math.Round(status?.Channels.Sum(c => c.Watts) ?? 0, 3),
            UptimeSeconds: Math.Round((status?.UptimeMs ?? 0) / 1000.0, 3),
            Ports: ports);
    }

    private PortSnapshot Snapshot(IHub hub, StatusReport? status, int index)
    {
        var label = _store.Settings.GetChannelLabel(hub.SerialNumber, index);
        if (string.IsNullOrWhiteSpace(label) && hub is SimulatedHub simulated)
        {
            label = simulated.GetChannelLoadName(index);
        }

        var name = string.IsNullOrWhiteSpace(label) ? null : label;
        var measurement = status?.Channels[index] ?? default;

        var on = status?.IsEnabled(index) ?? false;
        var faulted = status?.IsFaulted(index) ?? false;
        var powerGood = status?.IsPowerGood(index) ?? true;
        var online = status?.IsOnline(index) ?? true;

        return new PortSnapshot(
            Index: index,
            Number: index + 1,
            Name: name,
            DisplayName: name ?? $"CH {index + 1}",
            On: on,
            Faulted: faulted,
            PowerGood: powerGood,
            SensorOnline: online,
            State: PortState(on, faulted, powerGood, online),
            Volts: Math.Round(measurement.Volts, 4),
            Amps: Math.Round(measurement.Amps, 5),
            Watts: Math.Round(measurement.Watts, 4));
    }

    /// <summary>
    /// The precedence ChannelViewModel.State uses in the window, and the
    /// Python client's status table: a latched fault first, then current limit
    /// as it happens, then a missing sensor.
    /// </summary>
    public static string PortState(bool on, bool faulted, bool powerGood, bool sensorOnline)
    {
        if (faulted) return "fault";
        if (on && !powerGood) return "currentLimit";
        if (!sensorOnline) return "sensorMissing";
        return on ? "on" : "off";
    }

    public void Dispose()
    {
        _watcher.HubConnected -= OnConnected;
        _watcher.HubDisconnected -= OnDisconnected;
    }
}
