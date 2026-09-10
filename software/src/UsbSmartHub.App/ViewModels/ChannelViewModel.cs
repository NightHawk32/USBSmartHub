using UsbSmartHub.Core;

namespace UsbSmartHub.App.ViewModels;

/// <summary>How a channel is behaving right now, used to pick its accent colour.</summary>
public enum ChannelState
{
    Off,
    On,

    /// <summary>
    /// Enabled, and the load switch is pulling its FAULT pin low right now,
    /// but the firmware has not latched a fault yet. This is what a channel
    /// looks like while it is in current limit.
    /// </summary>
    CurrentLimit,

    /// <summary>A latched fault; clear it or switch the channel off and on.</summary>
    Fault,

    /// <summary>The INA230 for this channel is not answering on I2C.</summary>
    SensorMissing,
}

/// <summary>One switched output on a hub.</summary>
public sealed class ChannelViewModel : ObservableObject
{
    /// <summary>
    /// Full scale for the current bar. The 33 mOhm shunt and the INA230's
    /// +-81.92 mV range cap a reading at about 2.48 A, so that is where the
    /// bar tops out rather than at the switch's own limit.
    /// </summary>
    public const double CurrentFullScaleAmps = 2.5;

    private readonly HubViewModel _hub;
    private string _name = string.Empty;
    private bool _isOn;
    private bool _isFaulted;
    private bool _isPowerGood = true;
    private bool _isSensorOnline = true;
    private double _volts;
    private double _amps;
    private double _watts;

    public ChannelViewModel(HubViewModel hub, int index, string? initialName = null)
    {
        _hub = hub;
        Index = index;
        _name = initialName?.Trim() ?? string.Empty;
        ToggleCommand = new RelayCommand(() => _hub.SetChannel(Index, !IsOn));
    }

    public int Index { get; }

    /// <summary>Board designation, 1 based unlike the protocol's index.</summary>
    public string ChannelId => $"CH {Index + 1}";

    /// <summary>
    /// User supplied name for whatever is plugged into this port. Persisted
    /// per hub serial number, so it survives a replug and a restart.
    /// </summary>
    public string Name
    {
        get => _name;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (SetProperty(ref _name, trimmed))
            {
                _hub.OnChannelNameChanged(Index, trimmed);
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    /// <summary>Falls back to the channel designation when no name is set.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(_name) ? ChannelId : _name;

    public RelayCommand ToggleCommand { get; }

    public bool IsOn
    {
        get => _isOn;
        private set
        {
            if (SetProperty(ref _isOn, value))
            {
                OnPropertyChanged(nameof(State));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public bool IsFaulted
    {
        get => _isFaulted;
        private set
        {
            if (SetProperty(ref _isFaulted, value))
            {
                OnPropertyChanged(nameof(State));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>
    /// The raw state of the load switch's FAULT pin: true means the switch is
    /// not complaining. Unlike <see cref="IsFaulted"/> this is not latched, so
    /// it follows the hardware directly.
    /// </summary>
    public bool IsPowerGood
    {
        get => _isPowerGood;
        private set
        {
            if (SetProperty(ref _isPowerGood, value))
            {
                OnPropertyChanged(nameof(State));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
    }

    public bool IsSensorOnline
    {
        get => _isSensorOnline;
        private set
        {
            if (SetProperty(ref _isSensorOnline, value))
            {
                OnPropertyChanged(nameof(State));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public double Volts
    {
        get => _volts;
        private set
        {
            if (SetProperty(ref _volts, value))
            {
                OnPropertyChanged(nameof(VoltsText));
            }
        }
    }

    public double Amps
    {
        get => _amps;
        private set
        {
            if (SetProperty(ref _amps, value))
            {
                OnPropertyChanged(nameof(AmpsText));
                OnPropertyChanged(nameof(CurrentFraction));
            }
        }
    }

    public double Watts
    {
        get => _watts;
        private set
        {
            if (SetProperty(ref _watts, value))
            {
                OnPropertyChanged(nameof(WattsText));
            }
        }
    }

    public string VoltsText => _volts.ToString("F3");

    /// <summary>
    /// Milliamps below one amp, amps above. A USB device idling at 4 mA and one
    /// charging at 1.8 A both have to stay readable at a glance.
    /// </summary>
    public string AmpsText => System.Math.Abs(_amps) < 1.0
        ? (_amps * 1000.0).ToString("F1")
        : _amps.ToString("F3");

    public string AmpsUnit => System.Math.Abs(_amps) < 1.0 ? "mA" : "A";

    public string WattsText => System.Math.Abs(_watts) < 1.0
        ? (_watts * 1000.0).ToString("F0")
        : _watts.ToString("F2");

    public string WattsUnit => System.Math.Abs(_watts) < 1.0 ? "mW" : "W";

    /// <summary>0..1, for the current bar.</summary>
    public double CurrentFraction =>
        System.Math.Clamp(System.Math.Abs(_amps) / CurrentFullScaleAmps, 0.0, 1.0);

    public ChannelState State
    {
        get
        {
            if (IsFaulted) return ChannelState.Fault;
            if (IsOn && !IsPowerGood) return ChannelState.CurrentLimit;
            if (!IsSensorOnline) return ChannelState.SensorMissing;
            return IsOn ? ChannelState.On : ChannelState.Off;
        }
    }

    public string StatusText => State switch
    {
        ChannelState.Fault => "FAULT",
        ChannelState.CurrentLimit => "LIMIT",
        ChannelState.SensorMissing => "NO SENSOR",
        ChannelState.On => "ON",
        _ => "OFF",
    };

    /// <summary>Spells out what the status chip means, including the raw PG pin.</summary>
    public string StatusTooltip => State switch
    {
        ChannelState.Fault =>
            "Latched fault. The switch went into current limit or thermal shutdown. "
            + "Use Clear faults, or switch the channel off and on again.",
        ChannelState.CurrentLimit =>
            "The load switch is signalling not power good: it is in current limit right now.",
        ChannelState.SensorMissing =>
            "The current monitor for this channel is not answering on I2C. "
            + "The output still switches, but there are no readings.",
        ChannelState.On => "Output on, switch reports power good.",
        _ => "Output off.",
    };

    /// <summary>Applies one status report. Called on the UI thread.</summary>
    internal void Update(StatusReport status)
    {
        var measurement = status.Channels[Index];

        IsOn = status.IsEnabled(Index);
        IsFaulted = status.IsFaulted(Index);
        IsPowerGood = status.IsPowerGood(Index);
        IsSensorOnline = status.IsOnline(Index);

        Volts = measurement.Volts;
        Amps = measurement.Amps;
        Watts = measurement.Watts;

        OnPropertyChanged(nameof(AmpsUnit));
        OnPropertyChanged(nameof(WattsUnit));
    }
}
