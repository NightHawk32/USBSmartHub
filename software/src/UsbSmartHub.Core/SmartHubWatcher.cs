using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace UsbSmartHub.Core;

/// <summary>
/// Keeps a live set of connected hubs, real and simulated.
///
/// Discovery is driven by a periodic rescan rather than only by Windows device
/// notifications. A rescan is cheap, it needs no window handle, and it means a
/// hub that appears while the application is starting up is still picked up.
/// Call <see cref="Rescan"/> directly from a WM_DEVICECHANGE handler to react
/// immediately as well.
/// </summary>
public sealed class SmartHubWatcher : IDisposable
{
    private readonly Dictionary<string, IHub> _hubs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly Timer _timer;
    private int _nextSimulatedIndex;
    private bool _disposed;

    /// <summary>Raised when a hub has been opened and is ready to use.</summary>
    public event EventHandler<IHub>? HubConnected;

    /// <summary>Raised after a hub has been removed from the set and disposed.</summary>
    public event EventHandler<IHub>? HubDisconnected;

    public SmartHubWatcher(TimeSpan? pollInterval = null)
    {
        var interval = pollInterval ?? TimeSpan.FromSeconds(2);
        _timer = new Timer(_ => Rescan(), null, TimeSpan.Zero, interval);
    }

    /// <summary>Snapshot of the currently connected hubs.</summary>
    public IReadOnlyList<IHub> Hubs
    {
        get
        {
            lock (_lock)
            {
                return _hubs.Values.ToList();
            }
        }
    }

    /// <summary>How many simulated hubs are currently present.</summary>
    public int SimulatedCount
    {
        get
        {
            lock (_lock)
            {
                return _hubs.Values.Count(h => h.IsSimulated);
            }
        }
    }

    /// <summary>
    /// Adds a simulated hub. It appears through exactly the same connected
    /// event as real hardware, so nothing downstream needs to special case it.
    /// </summary>
    /// <param name="channelCount">
    /// Channels the simulated board should claim, so a cut down board can be
    /// exercised without one on the bench. Defaults to a full eight.
    /// </param>
    public IHub AddSimulatedHub(int channelCount = Protocol.MaxChannels)
    {
        SimulatedHub hub;

        lock (_lock)
        {
            hub = new SimulatedHub(_nextSimulatedIndex++, channelCount);
            hub.Disconnected += OnHubDisconnected;
            _hubs[hub.DevicePath] = hub;
        }

        HubConnected?.Invoke(this, hub);
        return hub;
    }

    /// <summary>Removes the most recently added simulated hub, if there is one.</summary>
    public bool RemoveSimulatedHub()
    {
        IHub? victim;

        lock (_lock)
        {
            victim = _hubs.Values.LastOrDefault(h => h.IsSimulated);
            if (victim is null)
            {
                return false;
            }

            _hubs.Remove(victim.DevicePath);
        }

        victim.Dispose();
        HubDisconnected?.Invoke(this, victim);
        return true;
    }

    /// <summary>Removes every simulated hub.</summary>
    public void RemoveAllSimulatedHubs()
    {
        while (RemoveSimulatedHub())
        {
        }
    }

    /// <summary>
    /// Looks for real hubs that have appeared or vanished. Safe to call from
    /// any thread; simulated hubs are left alone.
    /// </summary>
    public void Rescan()
    {
        if (_disposed)
        {
            return;
        }

        List<HidDeviceInfo> present;
        try
        {
            present = HidDevice.Enumerate(
                Protocol.UsbVendorId, Protocol.UsbProductId,
                Protocol.HidUsagePage, Protocol.HidUsage).ToList();
        }
        catch (Exception)
        {
            // Enumeration can fail transiently while the device tree changes.
            return;
        }

        var opened = new List<IHub>();
        var closed = new List<IHub>();

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var presentPaths = new HashSet<string>(
                present.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);

            var gone = _hubs
                .Where(kv => !kv.Value.IsSimulated && !presentPaths.Contains(kv.Key))
                .ToList();

            foreach (var entry in gone)
            {
                _hubs.Remove(entry.Key);
                closed.Add(entry.Value);
            }

            foreach (var info in present)
            {
                if (_hubs.ContainsKey(info.Path))
                {
                    continue;
                }

                var hub = SmartHub.TryOpen(info);
                if (hub is null)
                {
                    continue;
                }

                hub.Disconnected += OnHubDisconnected;
                _hubs[info.Path] = hub;
                opened.Add(hub);
            }
        }

        // Raise events outside the lock so a handler can call back in safely.
        foreach (var hub in closed)
        {
            hub.Dispose();
            HubDisconnected?.Invoke(this, hub);
        }

        foreach (var hub in opened)
        {
            HubConnected?.Invoke(this, hub);
        }
    }

    private void OnHubDisconnected(object? sender, EventArgs e)
    {
        if (sender is not IHub hub)
        {
            return;
        }

        bool removed;
        lock (_lock)
        {
            removed = _hubs.Remove(hub.DevicePath);
        }

        if (!removed)
        {
            return;
        }

        hub.Dispose();
        HubDisconnected?.Invoke(this, hub);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Dispose();

        List<IHub> hubs;
        lock (_lock)
        {
            hubs = _hubs.Values.ToList();
            _hubs.Clear();
        }

        foreach (var hub in hubs)
        {
            hub.Dispose();
        }
    }
}
