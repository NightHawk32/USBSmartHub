using System;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core;

/// <summary>
/// One connected USB Smart Hub.
///
/// Owns a background read loop that raises <see cref="StatusChanged"/> for
/// every status report the device pushes. Commands are fire and forget: the
/// device does not acknowledge them, the next status report is the proof they
/// took effect.
/// </summary>
public sealed class SmartHub : IHub
{
    private readonly HidDevice _device;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _writeLock = new();
    private Task? _readLoop;
    private bool _disposed;

    /// <summary>Raised on the read loop's thread, not the UI thread.</summary>
    public event EventHandler<StatusReport>? StatusChanged;

    /// <summary>Raised once when the device stops responding or is unplugged.</summary>
    public event EventHandler? Disconnected;

    /// <summary>Stable identity for this physical board, used to match hot plug events.</summary>
    public string DevicePath => _device.Info.Path;

    /// <summary>
    /// The USB serial number string, which the firmware derives from the
    /// STM32 unique device ID. This is what tells two hubs apart.
    /// </summary>
    public string SerialNumber { get; }

    public string ProductName { get; }

    /// <summary>Always false; this is a real board on the USB bus.</summary>
    public bool IsSimulated => false;

    /// <summary>Board and firmware description, read once at connect time.</summary>
    public InfoReport? Info { get; private set; }

    /// <summary>Most recent status report, or null before the first one arrives.</summary>
    public StatusReport? LastStatus { get; private set; }

    private SmartHub(HidDevice device)
    {
        _device = device;
        SerialNumber = device.Info.SerialNumber ?? "unknown";
        ProductName = device.Info.Product ?? "USB Smart Hub";
    }

    /// <summary>
    /// Opens a hub and starts its read loop. Returns null when the device
    /// cannot be opened, which happens routinely during a hot plug race.
    /// </summary>
    public static SmartHub? TryOpen(HidDeviceInfo info)
    {
        HidDevice? device = null;
        try
        {
            device = HidDevice.Open(info);
            var hub = new SmartHub(device);
            hub.Start();
            return hub;
        }
        catch (Exception)
        {
            device?.Dispose();
            return null;
        }
    }

    private void Start()
    {
        var feature = _device.GetFeature(Protocol.ReportIdInfo);
        if (feature is { Length: > 1 })
        {
            Info = InfoReport.Parse(feature.AsSpan(1));
        }

        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Max(_device.Info.InputReportLength, Protocol.ReportTotalSize)];

        while (!cancellationToken.IsCancellationRequested)
        {
            var read = await _device.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (buffer[0] != Protocol.ReportIdStatus)
            {
                continue;
            }

            var status = StatusReport.Parse(buffer.AsSpan(1, read - 1));
            if (status is null)
            {
                continue;
            }

            LastStatus = status;
            StatusChanged?.Invoke(this, status);
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Switches one channel, index 0 based.</summary>
    public void SetChannel(int channel, bool on)
    {
        if (channel is < 0 or >= Protocol.ChannelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(channel));
        }

        Send(Protocol.BuildCommand(HubCommand.SetChannel, (byte)channel, (byte)(on ? 1 : 0)));
    }

    /// <summary>Sets every channel at once; channels not in the mask go off.</summary>
    public void SetChannelMask(byte mask) =>
        Send(Protocol.BuildCommand(HubCommand.SetMask, mask));

    public void ClearFaults(byte mask = 0xFF) =>
        Send(Protocol.BuildCommand(HubCommand.ClearFaults, mask));

    /// <summary>Blinks both LEDs so this board can be picked out of a rack.</summary>
    public void Identify(byte seconds = 3) =>
        Send(Protocol.BuildCommand(HubCommand.Identify, seconds));

    /// <summary>When enabled, a faulting channel is also latched off.</summary>
    public void SetAutoOff(bool enabled) =>
        Send(Protocol.BuildCommand(HubCommand.SetAutoOff, (byte)(enabled ? 1 : 0)));

    public void Reset() =>
        Send(Protocol.BuildCommand(HubCommand.Reset, Protocol.ResetMagic));

    private void Send(byte[] report)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            lock (_writeLock)
            {
                _device.Write(report);
            }
        }
        catch (Exception)
        {
            // A write failing means the device is gone; the read loop will
            // notice and raise Disconnected, so there is nothing to do here.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _device.Dispose();

        try
        {
            _readLoop?.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // The read was cancelled, which is the expected way out.
        }

        _cts.Dispose();
    }
}
