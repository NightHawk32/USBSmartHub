using System;
using System.Collections.Generic;
using System.Linq;

namespace UsbSmartHub.Service;

/// <summary>
/// The whole of what the network servers may do to the application.
///
/// Every member is safe to call from a listener thread: the implementation in
/// the app marshals onto the UI thread, because the hub and channel view models
/// and their collections belong to it. Keeping that rule inside one small
/// interface is the point of this abstraction; the servers never see a view
/// model, a dispatcher or a HID handle.
///
/// Channel arguments are zero based indices, the same as the wire protocol.
/// The one based port numbers used on the wire formats above are translated at
/// the edge, in <see cref="HubAccess"/>.
/// </summary>
public interface IHubAccess
{
    /// <summary>Every connected hub, real and simulated, in the order the UI lists them.</summary>
    IReadOnlyList<HubSnapshot> GetHubs();

    /// <summary>Switches one channel.</summary>
    void SetPort(string serial, int index, bool on);

    /// <summary>Switches every channel on this hub.</summary>
    void SetAllPorts(string serial, bool on);

    /// <summary>Sets or, with a null or blank name, clears a channel's label.</summary>
    void RenamePort(string serial, int index, string? name);

    /// <summary>
    /// Sets or, with a null or blank text, clears what a channel's description
    /// says about the device plugged into it.
    /// </summary>
    void DescribePort(string serial, int index, string? description);

    /// <summary>Renames the board itself.</summary>
    void RenameHub(string serial, string? name);

    void ClearFaults(string serial);

    /// <summary>When enabled, the firmware latches a faulting channel off.</summary>
    void SetAutoOff(string serial, bool enabled);
}

/// <summary>
/// Addressing rules shared by both servers, so a hub or a port is identified
/// the same way whether the caller is a test script or an AI tool.
/// </summary>
public static class HubAccess
{
    /// <summary>
    /// Finds the hub an identifier refers to.
    ///
    /// Accepted identifiers, in order: nothing at all or "default", which works
    /// when exactly one hub is connected; a full serial number; or a unique
    /// suffix of one, which is what the UI and the Python client print. Case is
    /// ignored throughout.
    /// </summary>
    /// <exception cref="HubRequestException">
    /// 404 when nothing matches, 409 when the identifier is ambiguous or when
    /// it was omitted with several hubs connected.
    /// </exception>
    public static HubSnapshot ResolveHub(this IHubAccess access, string? identifier)
    {
        var hubs = access.GetHubs();

        if (hubs.Count == 0)
        {
            throw HubRequestException.NotFound("No hub is connected.");
        }

        if (string.IsNullOrWhiteSpace(identifier) ||
            identifier.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return hubs.Count == 1
                ? hubs[0]
                : throw HubRequestException.Ambiguous(
                    $"{hubs.Count} hubs are connected, so the hub has to be named. "
                    + $"Serials: {string.Join(", ", hubs.Select(h => h.Serial))}.");
        }

        var id = identifier.Trim();

        var exact = hubs.Where(h => h.Serial.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        var suffix = hubs
            .Where(h => h.Serial.EndsWith(id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return suffix.Count switch
        {
            1 => suffix[0],
            0 => throw HubRequestException.NotFound($"No connected hub matches '{id}'."),
            _ => throw HubRequestException.Ambiguous(
                $"'{id}' matches {suffix.Count} hubs: {string.Join(", ", suffix.Select(h => h.Serial))}."),
        };
    }

    /// <summary>
    /// Looks up a port by its one based number, which is how both APIs and the
    /// silkscreen count them.
    /// </summary>
    /// <exception cref="HubRequestException">400 when the hub has no such port.</exception>
    public static PortSnapshot Port(this HubSnapshot hub, int number)
    {
        var port = hub.Ports.FirstOrDefault(p => p.Number == number);

        return port ?? throw HubRequestException.BadRequest(
            $"Hub {hub.Serial} has ports 1..{hub.PortCount}, not {number}.");
    }

    /// <summary>How long a power cycle holds a port off when the caller does not say.</summary>
    public const int DefaultCycleOffMs = 2000;

    public const int MinCycleOffMs = 100;

    /// <summary>
    /// Upper bound on the hold time. Requests are served one at a time, so a
    /// cycle holds up every other API caller for this long.
    /// </summary>
    public const int MaxCycleOffMs = 10_000;

    /// <summary>
    /// Switches a port off, waits for the board to confirm it, keeps it off for
    /// <paramref name="offMs"/> and switches it back on, which reboots or
    /// re-enumerates whatever is plugged in.
    ///
    /// The hold is timed from the confirmed off, not from the command, so the
    /// load really is unpowered for the whole interval. The port ends on even
    /// if it was off before.
    ///
    /// Blocks for the hold time. Returns the hub once the port reports on again,
    /// or after the usual settle timeout, so a port that stays off, say behind a
    /// latched fault, shows up in the result rather than as an error.
    /// </summary>
    /// <exception cref="HubRequestException">
    /// 400 for a hold time out of range; 409 when the port never went off, in
    /// which case it was not switched back on either.
    /// </exception>
    public static HubSnapshot CyclePort(this IHubAccess access, string serial, int index, int offMs)
    {
        if (offMs < MinCycleOffMs || offMs > MaxCycleOffMs)
        {
            throw HubRequestException.BadRequest(
                $"The off time must be {MinCycleOffMs} to {MaxCycleOffMs} ms, not {offMs}.");
        }

        access.SetPort(serial, index, false);

        var off = access.WaitFor(serial, h => h.Ports.Count > index && !h.Ports[index].On);
        if (off.Ports.Count <= index || off.Ports[index].On)
        {
            throw new HubRequestException(409,
                $"Port {index + 1} on hub {serial} did not switch off, so it was not cycled.");
        }

        System.Threading.Thread.Sleep(offMs);

        access.SetPort(serial, index, true);

        return access.WaitFor(serial, h => h.Ports.Count > index && h.Ports[index].On);
    }

    /// <summary>
    /// Identifies a hub by blinking port 1 <paramref name="blinks"/> times, then
    /// leaving it as it was. Whatever is plugged into port 1 loses or gains
    /// power briefly, which is the price of a signal visible on any board.
    ///
    /// Blocks for the whole sequence, about 0.6 s per blink.
    /// </summary>
    /// <exception cref="HubRequestException">400 for a blink count out of range.</exception>
    public static HubSnapshot IdentifyByBlinking(this IHubAccess access, string serial, int blinks)
    {
        if (blinks < 1 || blinks > Core.PortSequences.MaxIdentifyBlinks)
        {
            throw HubRequestException.BadRequest(
                $"Blinks must be 1 to {Core.PortSequences.MaxIdentifyBlinks}, not {blinks}.");
        }

        var hub = access.ResolveHub(serial);
        var port = hub.Port(Core.PortSequences.IdentifyChannel + 1);
        var wasOn = port.On;

        Core.PortSequences
            .BlinkAsync(on => access.SetPort(hub.Serial, port.Index, on), wasOn, blinks)
            .GetAwaiter().GetResult();

        return access.WaitFor(hub.Serial,
            h => h.Ports.Count > port.Index && h.Ports[port.Index].On == wasOn);
    }

    /// <summary>
    /// Waits briefly for a hub to reach a state, then returns whatever it last
    /// reported.
    ///
    /// Commands are fire and forget: the firmware acknowledges nothing, and the
    /// next status report twenty odd milliseconds later is the proof they took
    /// effect. A test script that switches a port on and immediately reads it
    /// back would otherwise see the old state, so the mutating routes settle
    /// here first.
    ///
    /// It returns rather than throws on a timeout, because a port that refuses
    /// to come on, say a latched fault with auto off enabled, is something the
    /// caller should see in the response body rather than as an error.
    /// </summary>
    public static HubSnapshot WaitFor(this IHubAccess access, string serial,
                                      Func<HubSnapshot, bool> condition,
                                      int timeoutMs = 400)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (true)
        {
            var hub = access.ResolveHub(serial);

            if (condition(hub) || Environment.TickCount64 >= deadline)
            {
                return hub;
            }

            System.Threading.Thread.Sleep(10);
        }
    }
}
