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
            }
        }

        return options;
    }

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
