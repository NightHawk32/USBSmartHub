namespace UsbSmartHub.Core;

/// <summary>How a channel is behaving right now.</summary>
public enum ChannelState
{
    Off,
    On,

    /// <summary>
    /// Enabled, and the load switch is pulling its FAULT pin low right now,
    /// but the firmware has not latched a fault yet. This is what a channel
    /// looks like while it is in current limit.
    /// </summary>
    CurrentLimit,

    /// <summary>A latched fault; clear it or switch the channel off and on.</summary>
    Fault,

    /// <summary>The INA230 for this channel is not answering on I2C.</summary>
    SensorMissing,
}

/// <summary>
/// Turns the raw masks of a status report into one state per channel. Every
/// client derives it here, so the desktop app, the daemon and the APIs never
/// disagree about what "fault" means.
/// </summary>
public static class ChannelStates
{
    public static ChannelState From(bool on, bool faulted, bool powerGood, bool sensorOnline)
    {
        if (faulted) return ChannelState.Fault;
        if (on && !powerGood) return ChannelState.CurrentLimit;
        if (!sensorOnline) return ChannelState.SensorMissing;
        return on ? ChannelState.On : ChannelState.Off;
    }

    public static ChannelState StateOf(this StatusReport status, int channel) => From(
        status.IsEnabled(channel),
        status.IsFaulted(channel),
        status.IsPowerGood(channel),
        status.IsOnline(channel));

    /// <summary>The name the network APIs use: off, on, currentLimit, fault, sensorMissing.</summary>
    public static string ApiName(this ChannelState state) => state switch
    {
        ChannelState.On => "on",
        ChannelState.CurrentLimit => "currentLimit",
        ChannelState.Fault => "fault",
        ChannelState.SensorMissing => "sensorMissing",
        _ => "off",
    };
}
