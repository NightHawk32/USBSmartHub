using System;
using System.Threading;

namespace UsbSmartHub.Core;

/// <summary>
/// A synthetic hub that behaves like the real board.
///
/// It is not a stub returning fixed numbers: it models the parts that actually
/// shape what the UI shows, so the display can be trusted when it is later
/// pointed at hardware.
///
///  - a 5.05 V input rail
///  - the 33 mOhm shunt plus the TPS25210's on resistance, so voltage sags
///    with load exactly as it does on the bench
///  - a first order current ramp when a channel is switched on, rather than an
///    instant step
///  - measurement noise at roughly the INA230's resolution
///  - a current limit that latches a fault, so the fault path is reachable
/// </summary>
public sealed class SimulatedHub : IHub
{
    /// <summary>Status report cadence, matching the firmware's 20 ms.</summary>
    private const int TickMs = 20;

    private const double SupplyVolts = 5.05;

    /// <summary>Shunt plus load switch on resistance, in ohms.</summary>
    private const double SeriesResistance = 0.033 + 0.022;

    /// <summary>Where the simulated TPS25210 goes into current limit.</summary>
    private const double CurrentLimitAmps = 2.40;

    /// <summary>How long a channel has to sit in limit before the fault latches.</summary>
    private const int FaultDelayTicks = 800 / TickMs;

    private sealed class SimChannel
    {
        public string Name = "";
        public double TargetAmps;      // steady state draw when switched on
        public double RampSeconds;     // time constant of the turn on ramp
        public double NoiseAmps;
        public double Amps;            // current simulated value
        public bool Enabled;
        public bool Faulted;
        public int OverCurrentTicks;
    }

    /// <summary>
    /// Load profiles assigned round robin. The last one deliberately exceeds
    /// the current limit so switching it on exercises the fault path.
    /// </summary>
    private static readonly (string Name, double Amps, double Ramp, double Noise)[] Profiles =
    [
        ("idle sensor board",   0.0042, 0.05, 0.00020),
        ("phone charging",      1.180,  0.60, 0.00600),
        ("USB SSD",             0.462,  0.25, 0.00900),
        ("dev board",           0.155,  0.10, 0.00150),
        ("USB hub, 3 devices",  0.740,  0.35, 0.00400),
        ("camera module",       0.288,  0.15, 0.00250),
        ("LED panel",           0.905,  0.20, 0.01200),
        ("shorted test jig",    2.850,  0.08, 0.02000),
    ];

    private readonly Timer _timer;
    private readonly SimChannel[] _channels;
    private readonly Random _random;
    private readonly object _lock = new();
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private byte _sequence;
    private bool _autoOff;
    private int _identifyTicksLeft;
    private bool _disposed;

    public event EventHandler<StatusReport>? StatusChanged;
    public event EventHandler? Disconnected;

    public string DevicePath { get; }
    public string SerialNumber { get; }
    public string ProductName => "USB Smart Hub (simulated)";
    public bool IsSimulated => true;
    public InfoReport? Info { get; }
    public StatusReport? LastStatus { get; private set; }

    /// <param name="index">
    /// Distinguishes several simulated hubs; it seeds both the serial number
    /// and the load profile rotation so two of them do not look identical.
    /// </param>
    /// <param name="channelCount">
    /// How many channels this board pretends to be populated with, so the
    /// variable channel count path can be exercised without a cut down board.
    /// </param>
    public SimulatedHub(int index = 0, int channelCount = Protocol.MaxChannels)
    {
        channelCount = Math.Clamp(channelCount, 1, Protocol.MaxChannels);
        _channels = new SimChannel[channelCount];

        DevicePath = $"\\\\?\\simulated#hub&{index:00}";
        // Real hubs report 24 characters from the STM32 unique ID. Match that
        // width, and keep the index at the end so the UI's "last six
        // characters" shorthand still tells two simulated hubs apart.
        SerialNumber = ("S1MULATED" + "4A7E9C1B550D3F86E20A")[..22] + $"{index:D2}";
        _random = new Random(0x5A17 + index);

        Info = new InfoReport
        {
            ProtocolVersion = Protocol.Version,
            FirmwareMajor = 1,
            FirmwareMinor = 0,
            FirmwarePatch = 0,
            ChannelCount = (byte)channelCount,
            MaxChannels = Protocol.MaxChannels,
            HardwareRevision = 1,
            ShuntUOhmX10 = 3300,
            CurrentLsbNa = 100_000,
            UniqueId = BuildUniqueId(index),
        };

        for (var i = 0; i < _channels.Length; i++)
        {
            var profile = Profiles[(i + index) % Profiles.Length];
            _channels[i] = new SimChannel
            {
                Name = profile.Name,
                TargetAmps = profile.Amps,
                RampSeconds = profile.Ramp,
                NoiseAmps = profile.Noise,
            };
        }

        _timer = new Timer(_ => Tick(), null, TickMs, TickMs);
    }

    private static byte[] BuildUniqueId(int index)
    {
        var uid = new byte[12];
        for (var i = 0; i < uid.Length; i++)
        {
            uid[i] = (byte)(0xA0 + i + index);
        }
        return uid;
    }

    /// <summary>Human readable load description, shown as a tooltip in the UI.</summary>
    public string GetChannelLoadName(int channel) =>
        channel >= 0 && channel < _channels.Length ? _channels[channel].Name : "";

    private void Tick()
    {
        StatusReport report;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var dt = TickMs / 1000.0;
            var measurements = new ChannelMeasurement[Protocol.MaxChannels];

            byte enableMask = 0, pgMask = 0, faultMask = 0;

            for (var i = 0; i < _channels.Length; i++)
            {
                var ch = _channels[i];
                var live = ch.Enabled && !(_autoOff && ch.Faulted);

                // First order approach to the target, so the ramp looks real.
                var target = live ? ch.TargetAmps : 0.0;
                var alpha = 1.0 - Math.Exp(-dt / Math.Max(ch.RampSeconds, 0.01));
                ch.Amps += (target - ch.Amps) * alpha;

                // The switch clamps at its current limit rather than letting a
                // short pull the rail down.
                var limited = ch.Amps > CurrentLimitAmps;
                if (limited)
                {
                    ch.Amps = CurrentLimitAmps;
                }

                if (live && limited)
                {
                    ch.OverCurrentTicks++;
                    if (ch.OverCurrentTicks >= FaultDelayTicks)
                    {
                        ch.Faulted = true;
                    }
                }
                else
                {
                    ch.OverCurrentTicks = 0;
                }

                // Noise belongs to a live measurement. A switched off channel
                // reads a flat zero, so the display is not littered with
                // meaningless milliamps on ports with nothing running.
                var amps = ch.Amps;
                if (live)
                {
                    amps += (_random.NextDouble() - 0.5) * ch.NoiseAmps;
                }
                else if (Math.Abs(amps) < 0.0005)
                {
                    amps = 0;
                }

                // Output voltage is the rail minus the drop across shunt and switch.
                var volts = live ? SupplyVolts - (amps * SeriesResistance) : 0.0;
                var watts = volts * amps;

                measurements[i] = new ChannelMeasurement(
                    (ushort)Math.Clamp(Math.Round(volts * 1000.0), 0, ushort.MaxValue),
                    (short)Math.Clamp(Math.Round(amps * 10000.0), short.MinValue, short.MaxValue),
                    (ushort)Math.Clamp(Math.Round(watts * 1000.0), 0, ushort.MaxValue));

                if (live) enableMask |= (byte)(1 << i);
                // FAULT is an open drain pin: it reads high unless the switch
                // is currently complaining.
                if (!(live && limited)) pgMask |= (byte)(1 << i);
                if (ch.Faulted) faultMask |= (byte)(1 << i);
            }

            var flags = HubFlags.None;
            if (_autoOff) flags |= HubFlags.AutoOff;
            if (_identifyTicksLeft > 0)
            {
                flags |= HubFlags.Identify;
                _identifyTicksLeft--;
            }

            report = new StatusReport
            {
                Sequence = _sequence++,
                EnableMask = enableMask,
                PowerGoodMask = pgMask,
                FaultMask = faultMask,
                OnlineMask = (byte)((1 << _channels.Length) - 1),
                ChannelCount = (byte)_channels.Length,
                Flags = flags,
                UptimeMs = (uint)(DateTime.UtcNow - _startedUtc).TotalMilliseconds,
                Channels = measurements,
            };

            LastStatus = report;
        }

        StatusChanged?.Invoke(this, report);
    }

    public void SetChannel(int channel, bool on)
    {
        if (channel < 0 || channel >= _channels.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(channel));
        }

        lock (_lock)
        {
            var ch = _channels[channel];
            ch.Enabled = on;
            if (on)
            {
                // Matching the firmware: switching a channel back on is an
                // explicit request to retry, so the latched fault clears.
                ch.Faulted = false;
                ch.OverCurrentTicks = 0;
            }
        }
    }

    public void SetChannelMask(byte mask)
    {
        for (var i = 0; i < _channels.Length; i++)
        {
            SetChannel(i, (mask & (1 << i)) != 0);
        }
    }

    public void ClearFaults(byte mask = 0xFF)
    {
        lock (_lock)
        {
            for (var i = 0; i < _channels.Length; i++)
            {
                if ((mask & (1 << i)) != 0)
                {
                    _channels[i].Faulted = false;
                    _channels[i].OverCurrentTicks = 0;
                }
            }
        }
    }

    public void Identify(byte seconds = 3)
    {
        lock (_lock)
        {
            _identifyTicksLeft = Math.Max(1, (int)seconds) * 1000 / TickMs;
        }
    }

    public void SetAutoOff(bool enabled)
    {
        lock (_lock)
        {
            _autoOff = enabled;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            foreach (var ch in _channels)
            {
                ch.Enabled = false;
                ch.Faulted = false;
                ch.OverCurrentTicks = 0;
                ch.Amps = 0;
            }
        }
    }

    /// <summary>Removes this simulated hub, as if it had been unplugged.</summary>
    public void Unplug()
    {
        if (_disposed)
        {
            return;
        }

        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _timer.Dispose();
    }
}
