using System;
using System.Buffers.Binary;

namespace UsbSmartHub.Core;

/// <summary>
/// Wire protocol shared with the firmware.
/// Mirrors firmware/include/hub_protocol.h; keep the two in step and bump
/// <see cref="Version"/> together with HUB_PROTO_VERSION on any breaking change.
/// </summary>
public static class Protocol
{
    public const byte Version = 1;

    /// <summary>
    /// Largest number of channels the wire format can carry. A board may
    /// populate fewer and reports what it found in
    /// <see cref="StatusReport.ChannelCount"/>.
    /// </summary>
    public const int MaxChannels = 8;

    public const ushort UsbVendorId = 0x1209;
    public const ushort UsbProductId = 0x5B01;

    public const ushort HidUsagePage = 0xFF00;
    public const ushort HidUsage = 0x0001;

    public const byte ReportIdStatus = 0x01;
    public const byte ReportIdCommand = 0x02;
    public const byte ReportIdInfo = 0x03;

    /// <summary>Report payload size, excluding the leading report ID byte.</summary>
    public const int ReportPayloadSize = 63;

    /// <summary>Report ID plus payload, which is what Windows exchanges.</summary>
    public const int ReportTotalSize = ReportPayloadSize + 1;

    public const byte ResetMagic = 0xA5;

    /// <summary>arg0 of <see cref="HubCommand.EnterBootloader"/>.</summary>
    public const byte BootloaderMagic = 0xB7;

    /// <summary>7-bit address the hub answers to on its I2C slave port.</summary>
    public const byte I2CSlaveAddress = 0x42;

    /// <summary>Builds an output report carrying one command.</summary>
    public static byte[] BuildCommand(HubCommand command, byte arg0 = 0, byte arg1 = 0)
    {
        var report = new byte[ReportTotalSize];
        report[0] = ReportIdCommand;
        report[1] = (byte)command;
        report[2] = arg0;
        report[3] = arg1;
        return report;
    }
}

/// <summary>Commands accepted on HID report 2 and on the I2C command register.</summary>
public enum HubCommand : byte
{
    Nop = 0x00,
    /// <summary>arg0 = channel index, arg1 = 0 off, non-zero on.</summary>
    SetChannel = 0x01,
    /// <summary>arg0 = bitmask of channels to drive on.</summary>
    SetMask = 0x02,
    /// <summary>arg0 = bitmask of channels whose latched fault to clear.</summary>
    ClearFaults = 0x03,
    /// <summary>arg0 = seconds to blink both LEDs.</summary>
    Identify = 0x04,
    /// <summary>arg0 must be <see cref="Protocol.ResetMagic"/>.</summary>
    Reset = 0x05,
    /// <summary>arg0 = 0 report faults only, non-zero also latches the channel off.</summary>
    SetAutoOff = 0x06,
    /// <summary>
    /// arg0 must be <see cref="Protocol.BootloaderMagic"/>. Switches every
    /// output off and restarts into the bootloader. USB only.
    /// </summary>
    EnterBootloader = 0x07,
}

[Flags]
public enum HubFlags : byte
{
    None = 0,
    Identify = 1 << 0,
    I2CSlaveSeen = 1 << 1,
    AutoOff = 1 << 2,
    I2CBusError = 1 << 3,

    /// <summary>
    /// No INA230 answered, so the channel count is the firmware's configured
    /// maximum rather than a detected value. Outputs still switch.
    /// </summary>
    ChannelsAssumed = 1 << 4,
}

/// <summary>One channel's measurements, 6 bytes on the wire.</summary>
public readonly record struct ChannelMeasurement(
    ushort BusMillivolts,
    short Current100Ua,
    ushort PowerMilliwatts)
{
    public double Volts => BusMillivolts / 1000.0;

    /// <summary>The device reports 100 uA units, so a count is a ten thousandth of an amp.</summary>
    public double Amps => Current100Ua / 10000.0;

    public double Watts => PowerMilliwatts / 1000.0;
}

/// <summary>HID report 1, pushed by the device roughly every 20 ms.</summary>
public sealed class StatusReport
{
    public byte Sequence { get; init; }
    public byte EnableMask { get; init; }
    public byte PowerGoodMask { get; init; }
    public byte FaultMask { get; init; }
    public byte OnlineMask { get; init; }
    public byte ChannelCount { get; init; }
    public HubFlags Flags { get; init; }
    public uint UptimeMs { get; init; }
    public ChannelMeasurement[] Channels { get; init; } = [];

    public bool IsEnabled(int channel) => (EnableMask & (1 << channel)) != 0;
    public bool IsPowerGood(int channel) => (PowerGoodMask & (1 << channel)) != 0;
    public bool IsFaulted(int channel) => (FaultMask & (1 << channel)) != 0;
    public bool IsOnline(int channel) => (OnlineMask & (1 << channel)) != 0;

    /// <summary>
    /// Parses a payload that excludes the report ID. Returns null when the
    /// buffer is too short to be a status report.
    /// </summary>
    public static StatusReport? Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < Protocol.ReportPayloadSize)
        {
            return null;
        }

        var channels = new ChannelMeasurement[Protocol.MaxChannels];
        for (var i = 0; i < channels.Length; i++)
        {
            var at = 15 + (i * 6);
            channels[i] = new ChannelMeasurement(
                BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(at, 2)),
                BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(at + 2, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(at + 4, 2)));
        }

        return new StatusReport
        {
            Sequence = payload[0],
            EnableMask = payload[1],
            PowerGoodMask = payload[2],
            FaultMask = payload[3],
            OnlineMask = payload[4],
            ChannelCount = payload[5],
            Flags = (HubFlags)payload[6],
            UptimeMs = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4)),
            Channels = channels,
        };
    }
}

/// <summary>HID feature report 3, describing the board.</summary>
public sealed class InfoReport
{
    public byte ProtocolVersion { get; init; }
    public byte FirmwareMajor { get; init; }
    public byte FirmwareMinor { get; init; }
    public byte FirmwarePatch { get; init; }
    public byte ChannelCount { get; init; }
    public byte HardwareRevision { get; init; }

    /// <summary>Shunt resistance in units of 10 uOhm, so 3300 means 33 mOhm.</summary>
    public ushort ShuntUOhmX10 { get; init; }

    /// <summary>INA230 current LSB in nanoamps.</summary>
    public uint CurrentLsbNa { get; init; }

    public byte[] UniqueId { get; init; } = [];

    /// <summary>Channels the firmware was built for, an upper bound on ChannelCount.</summary>
    public byte MaxChannels { get; init; }

    /// <summary>
    /// Version of the bootloader on the board, or null when there is none, in
    /// which case the firmware can only be replaced over SWD or ROM DFU.
    /// Firmware older than 1.1 leaves these bytes zero, so it reads as none.
    /// </summary>
    public Version? BootloaderVersion { get; init; }

    public bool HasBootloader => BootloaderVersion is not null;

    public string FirmwareVersion => $"{FirmwareMajor}.{FirmwareMinor}.{FirmwarePatch}";

    public double ShuntMilliohms => ShuntUOhmX10 / 100.0;

    public string UniqueIdHex => Convert.ToHexString(UniqueId);

    /// <summary>Parses a payload that excludes the report ID.</summary>
    public static InfoReport? Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 25)
        {
            return null;
        }

        return new InfoReport
        {
            ProtocolVersion = payload[0],
            FirmwareMajor = payload[1],
            FirmwareMinor = payload[2],
            FirmwarePatch = payload[3],
            ChannelCount = payload[4],
            HardwareRevision = payload[5],
            ShuntUOhmX10 = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6, 2)),
            CurrentLsbNa = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(8, 4)),
            UniqueId = payload.Slice(12, 12).ToArray(),
            MaxChannels = payload[24],
            BootloaderVersion = payload[25] == 0 && payload[26] == 0 && payload[27] == 0
                ? null
                : new Version(payload[25], payload[26], payload[27]),
        };
    }
}
