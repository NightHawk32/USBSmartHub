using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace UsbSmartHub.Service;

/// <summary>Settings remembered for one physical hub, keyed by its serial number.</summary>
public sealed class HubSettings
{
    /// <summary>
    /// Friendly name for the board itself, shown instead of the USB product
    /// string when set.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Channel labels by channel index as a string key, so the JSON stays
    /// readable and sparse. Missing entries mean the channel is unnamed.
    /// </summary>
    public Dictionary<string, string> ChannelLabels { get; set; } = new();
}

/// <summary>
/// One of the local servers the application hosts, and whether it should run.
///
/// Both default to enabled: the app is already a background service, and a
/// test rig or an AI client that cannot reach it because a switch was left off
/// is a worse failure than a listener nobody uses. The switches in the UI are
/// there for the times that is not wanted.
/// </summary>
public sealed class ServerSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// TCP port on the loopback interface. Zero or missing means the built in
    /// default for that server, which is where the defaults actually live;
    /// keeping them out of this class means a settings file written by an older
    /// version does not pin a port number.
    /// </summary>
    public int Port { get; set; }
}

/// <summary>
/// Everything the application persists between runs.
///
/// Written to %APPDATA%\usbSmartHub\settings.json on Windows and
/// ~/.config/usbSmartHub/settings.json on Linux; the headless daemon can be
/// pointed elsewhere. Hubs are keyed by serial number rather than by device
/// path, so labels follow a board when it moves to a different USB port or a
/// different machine's profile is copied over.
///
/// The desktop application and the daemon share this one format, so a board
/// named in the window keeps its names when the same file serves a daemon.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Bumped if the file layout ever changes incompatibly.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Start the window hidden in the notification area.</summary>
    public bool StartMinimised { get; set; }

    /// <summary>Re-create a simulated hub at the next start.</summary>
    public bool SimulationEnabled { get; set; }

    /// <summary>The JSON API that test automation drives the hub through.</summary>
    public ServerSettings WebApi { get; set; } = new();

    /// <summary>The Model Context Protocol endpoint that AI clients connect to.</summary>
    public ServerSettings Mcp { get; set; } = new();

    public Dictionary<string, HubSettings> Hubs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the record for a serial, creating it on first use.</summary>
    public HubSettings ForHub(string serialNumber)
    {
        if (!Hubs.TryGetValue(serialNumber, out var settings))
        {
            settings = new HubSettings();
            Hubs[serialNumber] = settings;
        }

        return settings;
    }

    public string? GetChannelLabel(string serialNumber, int channel) =>
        Hubs.TryGetValue(serialNumber, out var hub) &&
        hub.ChannelLabels.TryGetValue(channel.ToString(), out var label)
            ? label
            : null;

    public void SetChannelLabel(string serialNumber, int channel, string? label)
    {
        var hub = ForHub(serialNumber);
        var key = channel.ToString();

        if (string.IsNullOrWhiteSpace(label))
        {
            hub.ChannelLabels.Remove(key);
        }
        else
        {
            hub.ChannelLabels[key] = label.Trim();
        }
    }
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/>.
///
/// Saves are debounced: retyping a channel label should not write the file on
/// every keystroke, and a crash mid-edit is not worth a corrupt config. The
/// write itself goes to a temporary file first and is then moved into place.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Timer _saveTimer;
    private readonly object _lock = new();
    private bool _disposed;

    public string FilePath { get; }

    public AppSettings Settings { get; private set; } = new();

    /// <summary>
    /// Held while the file is serialised. A caller that changes
    /// <see cref="Settings"/> from more than one thread, as the daemon's two
    /// servers do, takes it too, so a save never sees a half made change.
    /// </summary>
    public object SyncRoot => _lock;

    public SettingsStore(string? filePath = null)
    {
        FilePath = filePath ?? DefaultFilePath();
        _saveTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        Load();
    }

    public static string DefaultFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "usbSmartHub",
        "settings.json");

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            var json = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is not null)
            {
                Settings = loaded;
            }
        }
        catch (Exception)
        {
            // A damaged or unreadable config must never stop the app starting;
            // the defaults are always usable and the next save repairs it.
            Settings = new AppSettings();
        }
    }

    /// <summary>Requests a save shortly after the last change.</summary>
    public void SaveDeferred()
    {
        if (_disposed)
        {
            return;
        }

        _saveTimer.Change(TimeSpan.FromMilliseconds(750), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Writes the file immediately.</summary>
    public void SaveNow()
    {
        lock (_lock)
        {
            try
            {
                var directory = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var json = JsonSerializer.Serialize(Settings, JsonOptions);

                // Write beside the target and move, so an interrupted write
                // cannot leave a half a file behind.
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception)
            {
                // Losing a label is not worth taking the application down.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _saveTimer.Dispose();
        SaveNow();
    }
}
