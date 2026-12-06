using System;
using System.Collections.Generic;

namespace UsbSmartHub.Service;

/// <summary>
/// One switched output as the network APIs describe it.
///
/// This is a flattened copy of what the UI shows, taken at one instant. It
/// deliberately repeats the same fact in a few shapes: <see cref="Index"/> for
/// callers that follow the wire protocol, <see cref="Number"/> for callers that
/// read the silkscreen, and <see cref="State"/> for callers that just want a
/// word to print.
/// </summary>
/// <param name="Index">Zero based channel index, as used by the wire protocol.</param>
/// <param name="Number">One based port number, as silkscreened on the board.</param>
/// <param name="Name">The user's label, or null when the port is unnamed.</param>
/// <param name="DisplayName">The label, falling back to "CH n" when unnamed.</param>
/// <param name="Description">
/// What is plugged into the port and what it can do, as the user wrote it, or
/// null when nobody has. AI agents read this to pick the right port.
/// </param>
/// <param name="State">off, on, currentLimit, fault or sensorMissing.</param>
public sealed record PortSnapshot(
    int Index,
    int Number,
    string? Name,
    string DisplayName,
    string? Description,
    bool On,
    bool Faulted,
    bool PowerGood,
    bool SensorOnline,
    string State,
    double Volts,
    double Amps,
    double Watts);

/// <summary>One hub and all of its ports at one instant.</summary>
/// <param name="Serial">
/// The USB serial number, which is the identity every API call uses to address
/// a board. Stable across replugs.
/// </param>
/// <param name="Name">The name shown in the UI: the user's label, or the USB product string.</param>
public sealed record HubSnapshot(
    string Serial,
    string Name,
    string ProductName,
    bool Simulated,
    string Firmware,
    int PortCount,
    int PortsOn,
    bool Fault,
    bool AutoOff,
    double TotalWatts,
    double UptimeSeconds,
    IReadOnlyList<PortSnapshot> Ports);

/// <summary>
/// A request that cannot be served, carrying the HTTP status the web API
/// should answer with. The MCP server turns the same exception into a tool
/// error, so both transports report a bad port number the same way.
/// </summary>
public sealed class HubRequestException : Exception
{
    public HubRequestException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    public static HubRequestException BadRequest(string message) => new(400, message);

    public static HubRequestException NotFound(string message) => new(404, message);

    /// <summary>Several hubs match the identifier the caller gave.</summary>
    public static HubRequestException Ambiguous(string message) => new(409, message);
}
