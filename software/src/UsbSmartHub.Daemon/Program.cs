using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using UsbSmartHub.Core;
using UsbSmartHub.Service;

namespace UsbSmartHub.Daemon;

/// <summary>
/// usbsmarthubd: the desktop application's Web API and MCP endpoint, with no
/// desktop.
///
/// Meant for machines nobody looks at: a hardware in the loop rig, a CI runner
/// with a hub on its USB port, a Raspberry Pi in a rack. It finds hubs the same
/// way the desktop app does, serves the same routes and tools, and reads and
/// writes the same settings file, so port names and descriptions set anywhere
/// on the machine show up here.
///
/// It logs one line per event to standard output, which is what systemd's
/// journal and a CI log both want, and stops cleanly on SIGINT or SIGTERM.
/// </summary>
public static class Program
{
    private const string Usage = """
        usbsmarthubd - headless USB Smart Hub service (Web API + MCP)

        Usage: usbsmarthubd [options]

          --config PATH      settings file (default: $USBSMARTHUB_CONFIG, else
                             ~/.config/usbSmartHub/settings.json on Linux,
                             %APPDATA%\usbSmartHub\settings.json on Windows)
          --web-port N       Web API port (default: from settings, else 8765)
          --mcp-port N       MCP port (default: from settings, else 8766)
          --no-web           do not start the Web API
          --no-mcp           do not start the MCP endpoint
          --bind HOST        listen on HOST instead of loopback; 0.0.0.0 for every
                             interface. The APIs have no authentication: only do
                             this on a network you trust.
          --simulate[=N]     add N simulated hubs (default 1), for testing
          --channels=N       channels per simulated hub (default 8)
          --once             print the connected hubs as JSON and exit
          --version          print the version and exit
          -h, --help         this text

        Settings and ports are shared with the desktop application, so do not run
        both on one machine: only one of them can hold a hub at a time.
        """;

    public static int Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"usbsmarthubd: {ex.Message}");
            Console.Error.WriteLine("Try 'usbsmarthubd --help'.");
            return 2;
        }

        if (options.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (options.Version)
        {
            Console.WriteLine($"usbsmarthubd {VersionText()}");
            return 0;
        }

        using var settings = new SettingsStore(options.ConfigPath);
        using var host = new HubHost(settings, options.SimulatedHubs, options.SimulatedChannels);

        if (options.Once)
        {
            // Give the read loops a moment to deliver a first status report.
            Thread.Sleep(300);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(host.GetHubs(), HttpServerBase.Json));
            return 0;
        }

        Log($"usbsmarthubd {VersionText()} on {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        Log($"settings: {settings.FilePath}");

        host.HubConnected += (_, hub) =>
            Log($"hub connected: {hub.SerialNumber} {hub.ProductName}"
                + (hub.IsSimulated ? " (simulated)" : $", firmware {hub.Info?.FirmwareVersion ?? "unknown"}"));
        host.HubDisconnected += (_, hub) => Log($"hub disconnected: {hub.SerialNumber}");

        foreach (var hub in host.GetHubs())
        {
            Log($"hub present: {hub.Serial} {hub.Name}, {hub.PortCount} ports"
                + (hub.Simulated ? " (simulated)" : $", firmware {hub.Firmware}"));
        }

        if (host.GetHubs().Count == 0)
        {
            Log("no hub connected yet; waiting for one"
                + (OperatingSystem.IsLinux() ? " (if one is plugged in, check the udev rule)" : string.Empty));
        }

        using var web = new WebApiServer(host) { BindHost = options.BindHost };
        using var mcp = new McpServer(host) { BindHost = options.BindHost };

        Start(web, options.WebEnabled ?? settings.Settings.WebApi.Enabled,
              options.WebPort ?? Configured(settings.Settings.WebApi.Port, WebApiServer.DefaultPort), string.Empty);
        Start(mcp, options.McpEnabled ?? settings.Settings.Mcp.Enabled,
              options.McpPort ?? Configured(settings.Settings.Mcp.Port, McpServer.DefaultPort), "/mcp");

        if (options.BindHost is not null)
        {
            Log($"warning: listening on {options.BindHost}; anyone who can reach this machine can switch the ports");
        }

        using var stop = new ManualResetEventSlim();
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);

        void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Set();
        }

        stop.Wait();
        Log("stopping");
        return 0;
    }

    private static void Start(HttpServerBase server, bool enabled, int port, string path)
    {
        if (!enabled)
        {
            Log($"{server.DisplayName}: off");
            return;
        }

        // The server retries a failed bind by itself, so every change of state
        // is worth a line: the first failure, and the recovery after it.
        string? last = null;
        server.StateChanged += (_, _) =>
        {
            var line = server.IsListening
                ? $"{server.DisplayName}: listening on {server.BaseUrl}{path}"
                : $"{server.DisplayName}: not listening on port {server.Port}: {server.LastError ?? "stopped"}";

            if (line != last)
            {
                last = line;
                Log(line);
            }
        };

        server.Start(port);
    }

    private static int Configured(int port, int fallback) => port is > 0 and <= 65535 ? port : fallback;

    private static void Log(string message) =>
        Console.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {message}");

    private static string VersionText()
    {
        var info = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    private sealed class Options
    {
        public string? ConfigPath { get; private set; }
        public int? WebPort { get; private set; }
        public int? McpPort { get; private set; }
        public bool? WebEnabled { get; private set; }
        public bool? McpEnabled { get; private set; }
        public string? BindHost { get; private set; }
        public int SimulatedHubs { get; private set; }
        public int SimulatedChannels { get; private set; } = Protocol.MaxChannels;
        public bool Once { get; private set; }
        public bool Version { get; private set; }
        public bool Help { get; private set; }

        public static Options Parse(string[] args)
        {
            var o = new Options();

            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                string? inline = null;

                var eq = arg.IndexOf('=');
                if (eq > 0 && arg.StartsWith("--", StringComparison.Ordinal))
                {
                    inline = arg[(eq + 1)..];
                    arg = arg[..eq];
                }

                string Value()
                {
                    if (inline is not null) return inline;
                    if (i + 1 < args.Length) return args[++i];
                    throw new ArgumentException($"{arg} needs a value.");
                }

                switch (arg)
                {
                    case "--config": o.ConfigPath = Value(); break;
                    case "--web-port": o.WebPort = Port(Value(), arg); o.WebEnabled ??= true; break;
                    case "--mcp-port": o.McpPort = Port(Value(), arg); o.McpEnabled ??= true; break;
                    case "--no-web": o.WebEnabled = false; break;
                    case "--no-mcp": o.McpEnabled = false; break;
                    case "--bind": o.BindHost = Value(); break;
                    case "--simulate":
                        o.SimulatedHubs = inline is null ? 1 : Count(inline, arg, 0, 8);
                        break;
                    case "--channels": o.SimulatedChannels = Count(Value(), arg, 1, Protocol.MaxChannels); break;
                    case "--once": o.Once = true; break;
                    case "--version": o.Version = true; break;
                    case "-h" or "--help": o.Help = true; break;
                    default: throw new ArgumentException($"unknown option '{args[i]}'.");
                }
            }

            return o;
        }

        private static int Port(string value, string name) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            && port is >= 1 and <= 65535
                ? port
                : throw new ArgumentException($"{name} must be a port number, not '{value}'.");

        private static int Count(string value, string name, int min, int max) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            && n >= min && n <= max
                ? n
                : throw new ArgumentException($"{name} must be {min}..{max}, not '{value}'.");
    }
}
