using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using UsbSmartHub.App.ViewModels;
using UsbSmartHub.Service;

namespace UsbSmartHub.App.Services;

/// <summary>
/// Connects the local servers to the running application.
///
/// The hub and channel view models, their observable collections and the
/// settings store all belong to the UI thread, so every call here hops onto the
/// dispatcher before touching them. Doing it in one place means the servers can
/// be written as plain request handlers, and it also means a command sent over
/// HTTP takes exactly the same path as one sent by clicking the switch: the
/// same view model method, the same persistence, the same UI update.
/// </summary>
internal sealed class HubAccessAdapter : IHubAccess
{
    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;

    public HubAccessAdapter(MainViewModel main, Dispatcher dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
    }

    public IReadOnlyList<HubSnapshot> GetHubs() =>
        OnUi(() => _main.Hubs.Select(Snapshot).ToArray());

    public void SetPort(string serial, int index, bool on) =>
        OnUi(hub => hub.SetChannel(index, on), serial, index);

    public void SetAllPorts(string serial, bool on) =>
        OnUi(hub => hub.SetAllChannels(on), serial);

    public void RenamePort(string serial, int index, string? name) =>
        OnUi(hub => hub.Channels[index].Name = name ?? string.Empty, serial, index);

    public void RenameHub(string serial, string? name) =>
        OnUi(hub => hub.DisplayName = name ?? string.Empty, serial);

    public void ClearFaults(string serial) =>
        OnUi(hub => hub.ClearFaults(), serial);

    public void Identify(string serial, int seconds) =>
        OnUi(hub => hub.Identify(seconds), serial);

    public void SetAutoOff(string serial, bool enabled) =>
        OnUi(hub => hub.AutoOff = enabled, serial);

    // ------------------------------------------------------------------
    // Snapshots
    // ------------------------------------------------------------------

    private static HubSnapshot Snapshot(HubViewModel hub) => new(
        Serial: hub.SerialNumber,
        Name: hub.DisplayName,
        ProductName: hub.ProductName,
        Simulated: hub.IsSimulated,
        Firmware: hub.FirmwareVersion,
        PortCount: hub.ChannelCount,
        PortsOn: hub.ChannelsOn,
        Fault: hub.HasFault,
        AutoOff: hub.AutoOff,
        TotalWatts: Math.Round(hub.TotalWatts, 3),
        UptimeSeconds: Math.Round(hub.Uptime.TotalSeconds, 3),
        Ports: hub.Channels.Select(Snapshot).ToArray());

    private static PortSnapshot Snapshot(ChannelViewModel channel) => new(
        Index: channel.Index,
        Number: channel.Index + 1,
        Name: string.IsNullOrWhiteSpace(channel.Name) ? null : channel.Name,
        DisplayName: channel.DisplayName,
        On: channel.IsOn,
        Faulted: channel.IsFaulted,
        PowerGood: channel.IsPowerGood,
        SensorOnline: channel.IsSensorOnline,
        State: StateName(channel.State),

        // The readings come from integer millivolt, hundred microamp and
        // milliwatt counts, so rounding here only removes the noise that
        // dividing them introduced.
        Volts: Math.Round(channel.Volts, 4),
        Amps: Math.Round(channel.Amps, 5),
        Watts: Math.Round(channel.Watts, 4));

    private static string StateName(ChannelState state) => state switch
    {
        ChannelState.On => "on",
        ChannelState.CurrentLimit => "currentLimit",
        ChannelState.Fault => "fault",
        ChannelState.SensorMissing => "sensorMissing",
        _ => "off",
    };

    // ------------------------------------------------------------------
    // Dispatcher marshalling
    // ------------------------------------------------------------------

    private T OnUi<T>(Func<T> work)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            throw new HubRequestException(503, "The application is shutting down.");
        }

        try
        {
            return _dispatcher.CheckAccess() ? work() : _dispatcher.Invoke(work);
        }
        catch (HubRequestException)
        {
            throw;
        }
        catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
        {
            throw new HubRequestException(503, "The application is shutting down.");
        }
    }

    /// <summary>
    /// Runs something against one hub, having re-found it by serial number. The
    /// lookup is repeated rather than cached because the hub may have been
    /// unplugged between the snapshot the caller read and this call.
    /// </summary>
    private void OnUi(Action<HubViewModel> work, string serial, int? channel = null)
    {
        OnUi<object?>(() =>
        {
            var hub = _main.Hubs.FirstOrDefault(
                h => h.SerialNumber.Equals(serial, StringComparison.OrdinalIgnoreCase))
                ?? throw HubRequestException.NotFound($"Hub {serial} is no longer connected.");

            if (channel is { } index && (index < 0 || index >= hub.Channels.Count))
            {
                throw HubRequestException.BadRequest(
                    $"Hub {serial} has ports 1..{hub.Channels.Count}, not {index + 1}.");
            }

            work(hub);
            return null;
        });
    }
}
