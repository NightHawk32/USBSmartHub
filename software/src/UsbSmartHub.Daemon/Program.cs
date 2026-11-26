using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading.Tasks;

namespace UsbSmartHub.Daemon;

/// <summary>
/// usbsmarthubd: the USB Smart Hub without a window.
///
///     usbsmarthubd [serve] [options]     run the Web API and MCP server
///     usbsmarthubd list                  attached boards, in either mode
///     usbsmarthubd update FILE [--hub S] update a board's firmware
///     usbsmarthubd check FILE            validate a firmware image
///     usbsmarthubd selftest              exercise the update logic, no hardware
///
/// It runs the same servers as the desktop application, through the same
/// code, so a test rig or an AI client cannot tell them apart. It is what a
/// Linux machine, a Raspberry Pi on a test bench or a CI runner uses; see
/// linux/ for the udev rule and the systemd unit.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("usbsmarthubd: " + ex.Message);
            Console.Error.WriteLine("Try 'usbsmarthubd help'.");
            return 2;
        }

        try
        {
            return options.Command switch
            {
                "serve" => await ServeCommand.RunAsync(options),
                "list" => UpdateCommands.List(),
                "update" => await UpdateCommands.UpdateAsync(options),
                "check" => UpdateCommands.Check(options),
                "selftest" => await SelfTest.RunAsync(options),
                "version" => Version(),
                "help" => Help(),
                _ => throw new ArgumentException($"unknown command '{options.Command}'"),
            };
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("usbsmarthubd: " + ex.Message);
            return 2;
        }
    }

    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

    private static int Version()
    {
        Console.WriteLine($"usbsmarthubd {AppVersion} on {Environment.OSVersion}, .NET {Environment.Version}");
        return 0;
    }

    private static int Help()
    {
        Console.WriteLine($"""
            usbsmarthubd {AppVersion}: the USB Smart Hub without a window.

            Commands:
              serve                 run the Web API and the MCP server (the default)
              list                  attached boards, running firmware or in the bootloader
              update FILE           write firmware FILE (firmware/build/usbSmartHub.bin)
              check FILE            validate a firmware image without touching a board
              selftest              exercise the update logic against a simulated board
              version

            serve options:
              --web-port=N          Web API port (default 8765, or the saved one)
              --mcp-port=N          MCP port (default 8766, or the saved one)
              --no-web, --no-mcp    leave that server off
              --simulate[=N]        add N simulated hubs (default 1)
              --channels=N          channels per simulated hub
              --config=PATH         settings file; default ~/.config/usbSmartHub/settings.json,
                                    or $STATE_DIRECTORY/settings.json under systemd

            update options:
              --hub=SERIAL          which board, in full or a unique suffix;
                                    may be left out when only one is attached
              --yes                 do not ask before switching the outputs off

            Both servers listen on 127.0.0.1 only. Reach them from another machine
            through an SSH tunnel: ssh -L 8765:127.0.0.1:8765 user@host
            """);
        return 0;
    }
}

/// <summary>The command line, parsed once.</summary>
public sealed class Options
{
    public string Command { get; private set; } = "serve";

    public List<string> Arguments { get; } = [];

    public int? WebPort { get; private set; }
    public int? McpPort { get; private set; }
    public bool? WebEnabled { get; private set; }
    public bool? McpEnabled { get; private set; }
    public int SimulatedHubs { get; private set; }
    public int SimulatedChannels { get; private set; } = Core.Protocol.MaxChannels;
    public string? ConfigPath { get; private set; }
    public string? Hub { get; private set; }
    public bool AssumeYes { get; private set; }
    public string? Image { get; private set; }

    public static Options Parse(string[] args)
    {
        var options = new Options();
        var commandSeen = false;

        foreach (var raw in args)
        {
            if (!raw.StartsWith('-'))
            {
                if (!commandSeen)
                {
                    options.Command = raw.ToLowerInvariant() switch
                    {
                        "-h" or "--help" or "/?" => "help",
                        var c => c,
                    };
                    commandSeen = true;
                }
                else
                {
                    options.Arguments.Add(raw);
                }
                continue;
            }

            var arg = raw.TrimStart('-');
            var separator = arg.IndexOf('=');
            var name = (separator >= 0 ? arg[..separator] : arg).ToLowerInvariant();
            var value = separator >= 0 ? arg[(separator + 1)..] : null;

            switch (name)
            {
                case "h":
                case "help":
                    options.Command = "help";
                    break;
                case "web-port":
                    options.WebPort = Port(value, name);
                    break;
                case "mcp-port":
                    options.McpPort = Port(value, name);
                    break;
                case "no-web":
                    options.WebEnabled = false;
                    break;
                case "no-mcp":
                    options.McpEnabled = false;
                    break;
                case "web":
                    options.WebEnabled = true;
                    break;
                case "mcp":
                    options.McpEnabled = true;
                    break;
                case "simulate":
                    options.SimulatedHubs = value is null ? 1 : Math.Clamp(Int(value, name), 0, 8);
                    break;
                case "channels":
                    options.SimulatedChannels = Math.Clamp(Int(value, name), 1, Core.Protocol.MaxChannels);
                    break;
                case "config":
                    options.ConfigPath = value ?? throw new ArgumentException("--config needs a path");
                    break;
                case "hub":
                case "serial":
                    options.Hub = value ?? throw new ArgumentException("--hub needs a serial");
                    break;
                case "image":
                    options.Image = value ?? throw new ArgumentException("--image needs a path");
                    break;
                case "yes":
                case "y":
                    options.AssumeYes = true;
                    break;
                default:
                    throw new ArgumentException($"unknown option '{raw}'");
            }
        }

        return options;
    }

    private static int Int(string? value, string name) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : throw new ArgumentException($"--{name} needs a number");

    private static int Port(string? value, string name)
    {
        var port = Int(value, name);
        return port is >= 1 and <= 65535 ? port : throw new ArgumentException($"--{name}: {port} is not a port");
    }
}

/// <summary>Log lines: timestamped on a terminal, bare under systemd, whose journal stamps them itself.</summary>
internal static class Log
{
    private static readonly bool UnderJournal =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JOURNAL_STREAM"));

    private static readonly object Gate = new();

    public static void Info(string message) => Write(Console.Out, message);

    public static void Error(string message) => Write(Console.Error, message);

    private static void Write(System.IO.TextWriter writer, string message)
    {
        lock (Gate)
        {
            writer.WriteLine(UnderJournal
                ? message
                : $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {message}");
        }
    }
}
