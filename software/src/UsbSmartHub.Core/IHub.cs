using System;

namespace UsbSmartHub.Core;

/// <summary>
/// Everything the application needs from a hub, whether it is a real board on
/// the USB bus or a simulated one.
///
/// The interface exists so the UI can be developed, demonstrated and screen
/// captured without hardware attached, and so the simulator is exercised
/// through exactly the same code path as a real device.
/// </summary>
public interface IHub : IDisposable
{
    /// <summary>Raised off the UI thread whenever a new status report arrives.</summary>
    event EventHandler<StatusReport>? StatusChanged;

    /// <summary>Raised once when the hub goes away.</summary>
    event EventHandler? Disconnected;

    /// <summary>Stable key for this hub, used to match it across rescans.</summary>
    string DevicePath { get; }

    /// <summary>Serial number, derived from the STM32 unique ID on real hardware.</summary>
    string SerialNumber { get; }

    string ProductName { get; }

    /// <summary>True when this is a simulated hub rather than real hardware.</summary>
    bool IsSimulated { get; }

    /// <summary>Board and firmware description, read once at connect time.</summary>
    InfoReport? Info { get; }

    /// <summary>Most recent status report, or null before the first one arrives.</summary>
    StatusReport? LastStatus { get; }

    /// <summary>Switches one channel, index 0 based.</summary>
    void SetChannel(int channel, bool on);

    /// <summary>Sets every channel at once; channels not in the mask go off.</summary>
    void SetChannelMask(byte mask);

    void ClearFaults(byte mask = 0xFF);

    /// <summary>Blinks both board LEDs so this hub can be picked out of a rack.</summary>
    void Identify(byte seconds = 3);

    /// <summary>When enabled, a faulting channel is also latched off.</summary>
    void SetAutoOff(bool enabled);

    void Reset();
}
