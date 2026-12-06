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

    /// <summary>
    /// What is plugged into each channel and what it can do, in a sentence or
    /// two, keyed the same way as <see cref="ChannelLabels"/>. This is what an
    /// AI agent reads to decide which port is the one it was asked about.
    /// </summary>
    public Dictionary<string, string> ChannelDescriptions { get; set; } = new();

    /// <summary>Keys written by a newer version or another client, kept as they were.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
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

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// Everything the applications persist between runs.
///
/// One file, shared by the desktop application, the headless daemon and the
/// Python client, so a port described once is described everywhere on that
/// machine. See <see cref="SettingsStore.DefaultFilePath"/> for where it lives.
/// Hubs are keyed by serial number rather than by device path, so labels follow
/// a board when it moves to a different USB port.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Longest port name kept; the UI has room for about this much.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Longest port description kept: a short paragraph, not a manual.</summary>
    public const int MaxDescriptionLength = 500;

    /// <summary>Bumped if the file layout ever changes incompatibly.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Start the window hidden in the notification area.</summary>
    public bool StartMinimised { get; set; }

    /// <summary>Re-create a simulated hub at the next start.</summary>
    public bool SimulationEnabled { get; set; }

    /// <summary>Look for new releases in the background. Installed copies only.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>The JSON API that test automation drives the hub through.</summary>
    public ServerSettings WebApi { get; set; } = new();

    /// <summary>The Model Context Protocol endpoint that AI clients connect to.</summary>
    public ServerSettings Mcp { get; set; } = new();

    public Dictionary<string, HubSettings> Hubs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keys this version does not know, kept and written back untouched, so an
    /// older desktop app does not erase what a newer client stored.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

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
        Get(serialNumber, channel, h => h.ChannelLabels);

    public void SetChannelLabel(string serialNumber, int channel, string? label) =>
        Set(serialNumber, channel, label, MaxNameLength, h => h.ChannelLabels);

    public string? GetChannelDescription(string serialNumber, int channel) =>
        Get(serialNumber, channel, h => h.ChannelDescriptions);

    public void SetChannelDescription(string serialNumber, int channel, string? description) =>
        Set(serialNumber, channel, description, MaxDescriptionLength, h => h.ChannelDescriptions);

    private string? Get(string serialNumber, int channel, Func<HubSettings, Dictionary<string, string>> map) =>
        Hubs.TryGetValue(serialNumber, out var hub) &&
        map(hub).TryGetValue(channel.ToString(), out var value) &&
        !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private void Set(string serialNumber, int channel, string? value, int maxLength,
                     Func<HubSettings, Dictionary<string, string>> map)
    {
        var entries = map(ForHub(serialNumber));
        var key = channel.ToString();
        var text = Normalise(value, maxLength);

        if (text is null)
        {
            entries.Remove(key);
        }
        else
        {
            entries[key] = text;
        }
    }

    /// <summary>Trims, caps the length, and turns blank into null.</summary>
    public static string? Normalise(string? value, int maxLength)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length > maxLength ? text[..maxLength].TrimEnd() : text;
    }

    /// <summary>
    /// After deserialising: the dictionaries come back case sensitive and may be
    /// null for a hand edited file, and neither is what the rest of the code
    /// expects.
    /// </summary>
    internal void Repair()
    {
        WebApi ??= new ServerSettings();
        Mcp ??= new ServerSettings();

        var hubs = new Dictionary<string, HubSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serial, hub) in Hubs ?? new Dictionary<string, HubSettings>())
        {
            if (hub is null)
            {
                continue;
            }

            hub.ChannelLabels ??= new Dictionary<string, string>();
            hub.ChannelDescriptions ??= new Dictionary<string, string>();
            hubs[serial] = hub;
        }

        Hubs = hubs;
    }
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/>.
///
/// Saves are debounced: retyping a channel label should not write the file on
/// every keystroke, and a crash mid-edit is not worth a corrupt config. The
/// write itself goes to a temporary file first and is then moved into place.
///
/// The file is also watched. Another client, typically the Python command line
/// tool setting a description, may change it while this process runs; the hub
/// records are then reloaded and <see cref="HubsChanged"/> is raised. Only the
/// hub records are taken over, because those are what other clients edit, and
/// replacing the whole object would pull it out from under the code holding
/// on to its server settings.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    /// <summary>Environment variable that overrides where the file lives.</summary>
    public const string PathVariable = "USBSMARTHUB_CONFIG";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Timer _saveTimer;
    private readonly Timer _reloadTimer;
    private readonly object _lock = new();
    private FileSystemWatcher? _watcher;
    private string? _lastText;
    private bool _disposed;

    /// <summary>
    /// Raised, on a thread pool thread, after another program changed the hub
    /// names or descriptions in the file and they have been reloaded.
    /// </summary>
    public event EventHandler? HubsChanged;

    public string FilePath { get; }

    public AppSettings Settings { get; private set; } = new();

    public SettingsStore(string? filePath = null, bool watch = true)
    {
        FilePath = Path.GetFullPath(filePath ?? DefaultFilePath());
        _saveTimer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
        _reloadTimer = new Timer(_ => ReloadHubs(), null, Timeout.Infinite, Timeout.Infinite);

        var loaded = Read(out var text);
        if (loaded is not null)
        {
            Settings = loaded;
            _lastText = text;
        }

        if (watch)
        {
            StartWatching();
        }
    }

    /// <summary>
    /// Where the settings live, the same rule in every client:
    /// <c>USBSMARTHUB_CONFIG</c> when set; otherwise
    /// <c>%APPDATA%\usbSmartHub\settings.json</c> on Windows and
    /// <c>$XDG_CONFIG_HOME/usbSmartHub/settings.json</c>, falling back to
    /// <c>~/.config/usbSmartHub/settings.json</c>, everywhere else.
    /// </summary>
    public static string DefaultFilePath()
    {
        var overridden = Environment.GetEnvironmentVariable(PathVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return overridden;
        }

        string root;
        if (OperatingSystem.IsWindows())
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }
        else
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            root = !string.IsNullOrWhiteSpace(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(root, "usbSmartHub", "settings.json");
    }

    private AppSettings? Read(out string? text)
    {
        text = null;

        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            text = File.ReadAllText(FilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
            loaded?.Repair();
            return loaded;
        }
        catch (Exception)
        {
            // A damaged or unreadable config must never stop the app starting;
            // the defaults are always usable and the next save repairs it.
            return null;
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
                if (json == _lastText && File.Exists(FilePath))
                {
                    return;
                }

                // Write beside the target and move, so an interrupted write
                // cannot leave a half a file behind.
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
                _lastText = json;
            }
            catch (Exception)
            {
                // Losing a label is not worth taking the application down.
            }
        }
    }

    private void StartWatching()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);

            _watcher = new FileSystemWatcher(directory, Path.GetFileName(FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };

            // An atomic replace arrives as a rename onto the name, a plain
            // editor save as a change; both are debounced into one reload.
            FileSystemEventHandler changed = (_, _) => ScheduleReload();
            _watcher.Changed += changed;
            _watcher.Created += changed;
            _watcher.Renamed += (_, _) => ScheduleReload();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception)
        {
            // Without a watcher, edits from other clients show up after a
            // restart instead. Not worth failing over.
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private void ScheduleReload()
    {
        if (!_disposed)
        {
            _reloadTimer.Change(TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
        }
    }

    private void ReloadHubs()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var loaded = Read(out var text);

            // Our own write coming back round, or a file that does not parse
            // (half way through someone's edit): nothing to take over.
            if (loaded is null || text == _lastText)
            {
                return;
            }

            Settings.Hubs = loaded.Hubs;
            _lastText = text;
        }

        HubsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watcher?.Dispose();
        _reloadTimer.Dispose();
        _saveTimer.Dispose();
        SaveNow();
    }
}
