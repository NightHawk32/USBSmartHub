using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UsbSmartHub.Core;
using UsbSmartHub.Service;

namespace UsbSmartHub.Daemon;

/// <summary>
/// Runs the Web API and the MCP server until told to stop.
///
/// Port and enable switches follow the desktop application's rules: the saved
/// settings decide, a command line switch overrides them for this run without
/// being saved, and a port of zero in the file means the built in default.
/// </summary>
internal static class ServeCommand
{
    public static async Task<int> RunAsync(Options options)
    {
        var configPath = ResolveConfigPath(options);
        using var store = new SettingsStore(configPath);

        Log.Info($"usbsmarthubd {Program.AppVersion}, settings in {store.FilePath}");

        using var watcher = new SmartHubWatcher();
        using var access = new HeadlessHubAccess(watcher, store);

        access.HubAdded += (_, hub) => Log.Info(Describe("connected", hub));
        access.HubRemoved += (_, hub) => Log.Info($"disconnected: {hub.SerialNumber}");

        watcher.Rescan();
        for (var i = 0; i < options.SimulatedHubs; i++)
        {
            watcher.AddSimulatedHub(options.SimulatedChannels);
        }

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Log.Error("HID access is implemented for Windows and Linux only; only simulated hubs will appear.");
        }

        using var web = new WebApiServer(access);
        using var mcp = new McpServer(access);

        var webOn = options.WebEnabled ?? store.Settings.WebApi.Enabled;
        var mcpOn = options.McpEnabled ?? store.Settings.Mcp.Enabled;

        if (!webOn && !mcpOn)
        {
            Log.Error("Both servers are switched off, so there is nothing to serve. "
                      + "Pass --web or --mcp, or switch one on in the settings file.");
            return 1;
        }

        Start(web, store.Settings.WebApi, WebApiServer.DefaultPort, webOn, options.WebPort, "");
        Start(mcp, store.Settings.Mcp, McpServer.DefaultPort, mcpOn, options.McpPort, "/mcp");

        using var stop = new CancellationTokenSource();

        // SIGTERM is how systemd stops a unit; SIGINT is Ctrl+C on a terminal,
        // on Windows as well. Either way, stop listening, then let the using
        // blocks release the hubs and write the settings once more.
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);

        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stop.Token);
        }
        catch (OperationCanceledException)
        {
        }

        Log.Info("stopping");
        web.Stop();
        mcp.Stop();
        store.SaveNow();
        return 0;
    }

    private static void Start(HttpServerBase server, ServerSettings saved, int defaultPort,
                              bool enabled, int? portOverride, string urlSuffix)
    {
        var port = portOverride ?? (saved.Port is >= 1 and <= 65535 ? saved.Port : defaultPort);

        if (!enabled)
        {
            Log.Info($"{server.DisplayName}: off");
            return;
        }

        // A failed bind keeps retrying in the background, so the line printed
        // here is the first outcome, and every change after it is logged too.
        var lastState = string.Empty;
        server.StateChanged += (_, _) =>
        {
            var state = server.IsListening
                ? $"{server.DisplayName}: listening on {server.BaseUrl}{urlSuffix}"
                : $"{server.DisplayName}: not listening, {server.LastError ?? "stopped"}";

            if (state != lastState)
            {
                lastState = state;
                (server.IsListening ? (Action<string>)Log.Info : Log.Error)(state);
            }
        };

        server.Start(port);
    }

    /// <summary>
    /// --config wins. Under systemd with StateDirectory= set, the state
    /// directory, so a service account needs no home directory. Otherwise the
    /// same per user file the desktop application uses.
    /// </summary>
    private static string ResolveConfigPath(Options options)
    {
        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            return Path.GetFullPath(options.ConfigPath);
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("USBSMARTHUB_CONFIG");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        var stateDirectory = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(stateDirectory))
        {
            // systemd may hand over several, colon separated; the first is ours.
            return Path.Combine(stateDirectory.Split(':')[0], "settings.json");
        }

        return SettingsStore.DefaultFilePath();
    }

    internal static string Describe(string verb, IHub hub)
    {
        var info = hub.Info;
        var detail = info is null
            ? "no info report"
            : $"firmware {info.FirmwareVersion}, hw rev {info.HardwareRevision}, "
              + $"{info.ChannelCount} channels, bootloader "
              + (info.BootloaderVersion?.ToString(3) ?? "none");

        return $"{verb}: {hub.SerialNumber} {(hub.IsSimulated ? "(simulated) " : "")}{detail}";
    }
}
