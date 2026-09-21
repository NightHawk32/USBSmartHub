using System;
using System.Globalization;

namespace UsbSmartHub.App;

/// <summary>
/// Command line switches understood at startup.
///
///     --background            start hidden in the notification area
///     --simulate              start with one simulated hub
///     --simulate=3            start with three simulated hubs
///     --channels=4            give each simulated hub four channels
///     --no-web                leave the JSON API off this run
///     --no-mcp                leave the MCP endpoint off this run
///     --web-port=9100         bind the JSON API to another port
///     --mcp-port=9101         bind the MCP endpoint to another port
///
/// The server switches override the saved preference for one run only, which is
/// what a test rig launching its own instance wants; a port given here is
/// remembered, because it has to survive the restart that applying it causes.
/// </summary>
public sealed class CommandLineOptions
{
    /// <summary>Number of simulated hubs to create at startup, 0 for none.</summary>
    public int SimulatedHubs { get; private set; }

    /// <summary>True when the window should stay hidden until the tray is used.</summary>
    public bool StartHidden { get; private set; }

    /// <summary>
    /// Channels each simulated hub should claim. Real hubs report their own
    /// count and ignore this.
    /// </summary>
    public int SimulatedChannels { get; private set; } = Core.Protocol.MaxChannels;

    /// <summary>Null when the command line said nothing about the JSON API.</summary>
    public bool? WebApiEnabled { get; private set; }

    /// <summary>Null when the command line said nothing about the MCP endpoint.</summary>
    public bool? McpEnabled { get; private set; }

    public int? WebApiPort { get; private set; }

    public int? McpPort { get; private set; }

    public static CommandLineOptions Parse(string[] args)
    {
        var options = new CommandLineOptions();

        foreach (var raw in args)
        {
            // Accept the Windows "/switch" style as well as "--switch".
            var arg = raw.TrimStart('-', '/');

            var separator = arg.IndexOfAny(['=', ':']);
            var name = separator >= 0 ? arg[..separator] : arg;
            var value = separator >= 0 ? arg[(separator + 1)..] : null;

            switch (name.ToLowerInvariant())
            {
                case "background":
                case "hidden":
                case "tray":
                    options.StartHidden = true;
                    break;

                case "simulate":
                case "simulation":
                case "sim":
                    options.SimulatedHubs = ParseCount(value);
                    break;

                case "channels":
                    options.SimulatedChannels = ParseChannels(value);
                    break;

                case "no-web":
                case "nowebapi":
                case "no-webapi":
                    options.WebApiEnabled = false;
                    break;

                case "web":
                case "webapi":
                    options.WebApiEnabled = true;
                    break;

                case "no-mcp":
                case "nomcp":
                    options.McpEnabled = false;
                    break;

                case "mcp":
                    options.McpEnabled = true;
                    break;

                case "web-port":
                case "webport":
                    options.WebApiPort = ParsePort(value);
                    break;

                case "mcp-port":
                case "mcpport":
                    options.McpPort = ParsePort(value);
                    break;
            }
        }

        return options;
    }

    /// <summary>
    /// A port number, or null when it is unusable, in which case the saved or
    /// default port is kept rather than failing to start.
    /// </summary>
    private static int? ParsePort(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
        && port is >= 1 and <= 65535
            ? port
            : null;

    private static int ParseChannels(string? value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
        {
            return Math.Clamp(count, 1, Core.Protocol.MaxChannels);
        }

        return Core.Protocol.MaxChannels;
    }

    private static int ParseCount(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 1;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? Math.Clamp(count, 0, 8)
            : 1;
    }
}
