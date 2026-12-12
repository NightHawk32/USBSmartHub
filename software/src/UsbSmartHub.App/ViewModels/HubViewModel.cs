using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using UsbSmartHub.Core;
using UsbSmartHub.Service;

namespace UsbSmartHub.App.ViewModels;

/// <summary>
/// One hub as the UI sees it.
///
/// Status reports arrive on the device's read thread roughly every 20 ms. They
/// are coalesced here and pushed to the UI on a timer instead of one dispatch
/// per report, which keeps the render thread idle when nothing is changing.
/// </summary>
public sealed class HubViewModel : ObservableObject, IDisposable
{
    private const int UiRefreshHz = 15;

    private readonly IHub _hub;
    private readonly SettingsStore _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private StatusReport? _pending;
    private bool _disposed;

    private double _totalWatts;
    private TimeSpan _uptime;
    private bool _autoOff;
    private bool _identifying;

    public HubViewModel(IHub hub, SettingsStore settings, Dispatcher dispatcher)
    {
        _hub = hub;
        _settings = settings;
        _dispatcher = dispatcher;

        Channels = [];
        RebuildChannels(hub.Info?.ChannelCount ?? Protocol.MaxChannels);

        AllOnCommand = new RelayCommand(() => SetAllChannels(true));
        AllOffCommand = new RelayCommand(() => SetAllChannels(false));
        IdentifyCommand = new RelayCommand(_ => _ = IdentifyAsync(), _ => !_identifying);
        ClearFaultsCommand = new RelayCommand(ClearFaults);

        _hub.StatusChanged += OnStatusChanged;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(1000.0 / UiRefreshHz),
                                     DispatcherPriority.Render, (_, _) => Flush());
        _timer.Start();

        if (_hub.LastStatus is { } initial)
        {
            Apply(initial);
        }
    }

    /// <summary>
    /// A saved label wins. Failing that a simulated hub offers the name of the
    /// load it is pretending to drive, which makes the simulation legible
    /// without writing anything into the user's settings.
    /// </summary>
    private static string? InitialChannelName(IHub hub, SettingsStore settings, int channel)
    {
        var saved = settings.Settings.GetChannelLabel(hub.SerialNumber, channel);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            return saved;
        }

        return hub is SimulatedHub simulated ? simulated.GetChannelLoadName(channel) : null;
    }

    /// <summary>
    /// Resizes the channel list, keeping the labels already loaded for the
    /// channels that survive.
    /// </summary>
    private void RebuildChannels(int count)
    {
        count = System.Math.Clamp(count, 1, Protocol.MaxChannels);

        while (Channels.Count > count)
        {
            Channels.RemoveAt(Channels.Count - 1);
        }

        while (Channels.Count < count)
        {
            var index = Channels.Count;
            Channels.Add(new ChannelViewModel(this, index,
                InitialChannelName(_hub, _settings, index),
                _settings.Settings.GetChannelDescription(_hub.SerialNumber, index)));
        }

        OnPropertyChanged(nameof(ChannelCount));
    }

    /// <summary>Channels this hub currently reports.</summary>
    public int ChannelCount => Channels.Count;

    public ObservableCollection<ChannelViewModel> Channels { get; }

    public RelayCommand AllOnCommand { get; }
    public RelayCommand AllOffCommand { get; }
    public RelayCommand IdentifyCommand { get; }
    public RelayCommand ClearFaultsCommand { get; }

    public string DevicePath => _hub.DevicePath;

    /// <summary>
    /// The saved name for this board if the user set one, otherwise whatever
    /// the device reports over USB.
    /// </summary>
    public string DisplayName
    {
        get
        {
            var saved = _settings.Settings.Hubs.TryGetValue(_hub.SerialNumber, out var hubSettings)
                ? hubSettings.Name
                : null;

            return string.IsNullOrWhiteSpace(saved) ? _hub.ProductName : saved;
        }
        set
        {
            SaveName(value);
            _editableName = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EditableName));
        }
    }

    private string? _editableName;

    /// <summary>
    /// The name as it stands in the header's text box, untrimmed, so typing a
    /// space between two words is not undone by the save that follows it.
    /// </summary>
    public string EditableName
    {
        get => _editableName ??= DisplayName;
        set
        {
            if (SetProperty(ref _editableName, value ?? string.Empty))
            {
                SaveName(value);
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    private void SaveName(string? value)
    {
        var trimmed = AppSettings.Normalise(value, AppSettings.MaxNameLength);
        var hubSettings = _settings.Settings.ForHub(_hub.SerialNumber);

        // Storing the device's own name would freeze it, so an empty or
        // unchanged entry clears the override instead.
        hubSettings.Name = trimmed is null || trimmed == _hub.ProductName ? null : trimmed;

        _settings.SaveDeferred();
    }

    public string ProductName => _hub.ProductName;

    /// <summary>True when this entry is the built in simulator, not a real board.</summary>
    public bool IsSimulated => _hub.IsSimulated;

    public string SerialNumber => _hub.SerialNumber;

    /// <summary>Last six characters of the serial, enough to tell boards apart.</summary>
    public string ShortSerial => SerialNumber.Length <= 6
        ? SerialNumber
        : SerialNumber[^6..];

    public string FirmwareVersion => _hub.Info?.FirmwareVersion ?? "unknown";

    public string HardwareRevision => _hub.Info is { } info ? $"rev {info.HardwareRevision}" : "";

    public string ShuntDescription => _hub.Info is { } info
        ? $"{info.ShuntMilliohms:F0} mOhm shunt"
        : "";

    public double TotalWatts
    {
        get => _totalWatts;
        private set
        {
            if (SetProperty(ref _totalWatts, value))
            {
                OnPropertyChanged(nameof(TotalWattsText));
            }
        }
    }

    public string TotalWattsText => _totalWatts.ToString("F2");

    public TimeSpan Uptime
    {
        get => _uptime;
        private set
        {
            if (SetProperty(ref _uptime, value))
            {
                OnPropertyChanged(nameof(UptimeText));
            }
        }
    }

    public string UptimeText => _uptime.TotalDays >= 1
        ? $"{(int)_uptime.TotalDays}d {_uptime.Hours:00}:{_uptime.Minutes:00}"
        : $"{(int)_uptime.TotalHours:00}:{_uptime.Minutes:00}:{_uptime.Seconds:00}";

    public int ChannelsOn => Channels.Count(c => c.IsOn);

    public bool HasFault => Channels.Any(c => c.IsFaulted);

    /// <summary>When set, the firmware latches a faulting channel off.</summary>
    public bool AutoOff
    {
        get => _autoOff;
        set
        {
            if (SetProperty(ref _autoOff, value))
            {
                _hub.SetAutoOff(value);
            }
        }
    }

    internal void SetChannel(int index, bool on) => _hub.SetChannel(index, on);

    /// <summary>
    /// Switches every channel at once. The mask covers all eight bits whatever
    /// this board populates, which the firmware is happy with.
    /// </summary>
    internal void SetAllChannels(bool on) => _hub.SetChannelMask(on ? (byte)0xFF : (byte)0x00);

    internal void ClearFaults() => _hub.ClearFaults();

    /// <summary>
    /// Asks the user a yes or no question: title, message, confirm button text.
    /// Set by the app once its window exists; without it nothing that needs
    /// consent runs.
    /// </summary>
    internal static Func<string, string, string, Task<bool>>? Confirm { get; set; }

    /// <summary>
    /// Identifies the board by blinking CH 1, after warning the user that
    /// whatever is plugged in there gets switched. CH 1 ends as it started.
    /// </summary>
    private async Task IdentifyAsync()
    {
        if (Channels.Count == 0 || Confirm is null)
        {
            return;
        }

        var channel = Channels[PortSequences.IdentifyChannel];
        var wasOn = channel.IsOn;
        var device = channel.DisplayName == channel.ChannelId
            ? "whatever is plugged into CH 1"
            : $"\"{channel.DisplayName}\" on CH 1";

        var message = wasOn
            ? $"CH 1 is on. Identify switches it off and on again {PortSequences.DefaultIdentifyBlinks} "
              + $"times, so {device} loses power briefly each time. It stays on afterwards."
            : $"Identify switches CH 1 on and off {PortSequences.DefaultIdentifyBlinks} times, "
              + $"so {device} gets power briefly each time. It is off again afterwards.";

        _identifying = true;
        RelayCommand.RequeryAll();

        try
        {
            if (!await Confirm("Blink CH 1 to identify this hub?", message, "Blink CH 1"))
            {
                return;
            }

            await PortSequences.BlinkAsync(on => SetChannel(PortSequences.IdentifyChannel, on),
                                           wasOn, PortSequences.DefaultIdentifyBlinks);
        }
        finally
        {
            _identifying = false;
            RelayCommand.RequeryAll();
        }
    }

    /// <summary>Persists a channel label. Called by the channel view model.</summary>
    internal void OnChannelNameChanged(int index, string name)
    {
        _settings.Settings.SetChannelLabel(_hub.SerialNumber, index, name);
        _settings.SaveDeferred();
    }

    internal void OnChannelDescriptionChanged(int index, string description)
    {
        _settings.Settings.SetChannelDescription(_hub.SerialNumber, index, description);
        _settings.SaveDeferred();
    }

    /// <summary>
    /// Re-reads names and descriptions after another program changed the
    /// settings file. Called on the UI thread.
    /// </summary>
    internal void ReloadSaved()
    {
        foreach (var channel in Channels)
        {
            channel.ApplySaved(
                InitialChannelName(_hub, _settings, channel.Index),
                _settings.Settings.GetChannelDescription(_hub.SerialNumber, channel.Index));
        }

        _editableName = null;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(EditableName));
    }

    private void OnStatusChanged(object? sender, StatusReport status)
    {
        // Keep only the newest report; anything older is already stale.
        System.Threading.Volatile.Write(ref _pending, status);
    }

    private void Flush()
    {
        var status = System.Threading.Interlocked.Exchange(ref _pending, null);
        if (status is not null)
        {
            Apply(status);
        }
    }

    private void Apply(StatusReport status)
    {
        // The firmware detects its channel count from the I2C bus, so it can
        // change while running if a sensor appears or drops out.
        if (status.ChannelCount > 0 && status.ChannelCount != Channels.Count)
        {
            RebuildChannels(status.ChannelCount);
        }

        foreach (var channel in Channels)
        {
            channel.Update(status);
        }

        TotalWatts = status.Channels.Sum(c => c.Watts);
        Uptime = TimeSpan.FromMilliseconds(status.UptimeMs);

        if (_autoOff != status.Flags.HasFlag(HubFlags.AutoOff))
        {
            _autoOff = status.Flags.HasFlag(HubFlags.AutoOff);
            OnPropertyChanged(nameof(AutoOff));
        }

        OnPropertyChanged(nameof(ChannelsOn));
        OnPropertyChanged(nameof(HasFault));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hub.StatusChanged -= OnStatusChanged;

        if (_dispatcher.CheckAccess())
        {
            _timer.Stop();
        }
        else
        {
            _dispatcher.Invoke(() => _timer.Stop());
        }
    }
}
