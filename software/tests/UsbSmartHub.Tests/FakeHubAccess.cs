using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UsbSmartHub.Service;

namespace UsbSmartHub.Tests;

/// <summary>
/// One in-memory hub behind <see cref="IHubAccess"/>. Switching takes effect at
/// once, and every switch is recorded with the time it happened, so tests can
/// check both the order of a sequence and its timing.
/// </summary>
internal sealed class FakeHubAccess : IHubAccess
{
    public const string Serial = "TEST0001";

    private readonly object _lock = new();
    private readonly bool[] _on;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public FakeHubAccess(int ports = 4)
    {
        _on = new bool[ports];
    }

    /// <summary>Ports that ignore an off command, like a channel the board will not switch.</summary>
    public HashSet<int> StuckOn { get; } = [];

    public List<(int Index, bool On, long AtMs)> Switches { get; } = [];

    public bool IsOn(int index)
    {
        lock (_lock)
        {
            return _on[index];
        }
    }

    public void Force(int index, bool on)
    {
        lock (_lock)
        {
            _on[index] = on;
        }
    }

    public IReadOnlyList<HubSnapshot> GetHubs()
    {
        lock (_lock)
        {
            var ports = _on.Select((on, i) => new PortSnapshot(
                i, i + 1, null, $"CH {i + 1}", null, on, false, true, true,
                on ? "on" : "off", 5.0, 0.0, 0.0)).ToList();

            return
            [
                new HubSnapshot(Serial, "Test hub", "USB Smart Hub", true, "1.0", ports.Count,
                                ports.Count(p => p.On), false, false, 0, 0, ports),
            ];
        }
    }

    public void SetPort(string serial, int index, bool on)
    {
        lock (_lock)
        {
            Switches.Add((index, on, _clock.ElapsedMilliseconds));
            if (!on && StuckOn.Contains(index))
            {
                return;
            }

            _on[index] = on;
        }
    }

    public void SetAllPorts(string serial, bool on)
    {
        for (var i = 0; i < _on.Length; i++)
        {
            SetPort(serial, i, on);
        }
    }

    public void RenamePort(string serial, int index, string? name) { }

    public void DescribePort(string serial, int index, string? description) { }

    public void RenameHub(string serial, string? name) { }

    public void ClearFaults(string serial) { }

    public void SetAutoOff(string serial, bool enabled) { }
}
