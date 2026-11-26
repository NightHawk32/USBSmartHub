using System;
using System.Buffers.Binary;

namespace UsbSmartHub.Core.Bootloader;

/// <summary>
/// The bootloader's side of the contract. Mirrors
/// firmware/include/boot_protocol.h; keep the two in step.
/// </summary>
public static class BootProtocol
{
    public const int Version = 1;

    public const ushort UsbProductId = 0x5B02;
    public const ushort HidUsage = 0x0002;

    public const byte ReportIdRequest = 0x10;
    public const byte ReportIdResponse = 0x11;

    public const uint AppBase = 0x08008000;
    public const int AppMaxSize = 0x100000 - 0x8000;
    public const int AppHeaderOffset = 0x200;
    public const int AppHeaderSize = 32;
    public const int AppHeaderCrcField = 12;
    public const uint AppMagic = 0x41485355; // "USHA"
    public const int AppHeaderVersion = 1;

    /// <summary>Largest WRITE payload; flash is programmed in 4 byte words.</summary>
    public const int WriteMax = 48;

    /// <summary>Builds a request report, report ID included.</summary>
    public static byte[] BuildRequest(BootCommand command, byte sequence, uint argument,
                                      ReadOnlySpan<byte> data = default)
    {
        if (data.Length > WriteMax)
        {
            throw new ArgumentOutOfRangeException(nameof(data));
        }

        var report = new byte[Protocol.ReportTotalSize];
        report[0] = ReportIdRequest;
        report[1] = (byte)command;
        report[2] = sequence;
        report[3] = (byte)data.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(5, 4), argument);
        data.CopyTo(report.AsSpan(9));
        return report;
    }
}

public enum BootCommand : byte
{
    Info = 0x01,
    Erase = 0x02,
    Write = 0x03,
    Verify = 0x04,
    Boot = 0x05,
}

public enum BootStatus : byte
{
    Ok = 0x00,
    UnknownCommand = 0x01,
    OutOfRange = 0x02,
    NotErased = 0x03,
    FlashError = 0x04,
    ReadbackMismatch = 0x05,
    ImageRejected = 0x06,
}

/// <summary>Why the bootloader would not start an image.</summary>
public enum BootImageCheck : byte
{
    Ok = 0x00,
    NoHeader = 0x01,
    BadSize = 0x02,
    BadVectors = 0x03,
    BadCrc = 0x04,
    WrongHardware = 0x05,
}

public enum BootReason : byte
{
    Unknown = 0x00,
    Requested = 0x01,
    NoImage = 0x02,
    Button = 0x03,
}

/// <summary>One parsed response report.</summary>
public sealed record BootResponse(
    BootCommand Command,
    byte Sequence,
    BootStatus Status,
    byte Detail,
    uint Value,
    byte[] Data)
{
    /// <summary>Parses a response, report ID included. Null if it is not one.</summary>
    public static BootResponse? Parse(ReadOnlySpan<byte> report)
    {
        if (report.Length < 9 || report[0] != BootProtocol.ReportIdResponse)
        {
            return null;
        }

        return new BootResponse(
            (BootCommand)report[1],
            report[2],
            (BootStatus)report[3],
            report[4],
            BinaryPrimitives.ReadUInt32LittleEndian(report.Slice(5, 4)),
            report[9..].ToArray());
    }
}

/// <summary>What the INFO request reports.</summary>
public sealed record BootloaderInfo(
    Version BootloaderVersion,
    int ProtocolVersion,
    int HardwareRevision,
    BootReason Reason,
    BootImageCheck ImageCheck,
    int WriteMax,
    uint AppBase,
    int AppMaxSize,
    Version? InstalledFirmware,
    byte[] UniqueId)
{
    public static BootloaderInfo Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 32)
        {
            throw new BootloaderException("The bootloader's INFO response is too short.");
        }

        var installed = data[16] == 0 && data[17] == 0 && data[18] == 0
            ? null
            : new Version(data[16], data[17], data[18]);

        return new BootloaderInfo(
            new Version(data[0], data[1], data[2]),
            data[3],
            data[4],
            (BootReason)data[5],
            (BootImageCheck)data[6],
            data[7],
            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4)),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4)),
            installed,
            data.Slice(20, 12).ToArray());
    }
}

/// <summary>Anything that stops an update, with a sentence a user can act on.</summary>
public sealed class BootloaderException : Exception
{
    public BootloaderException(string message) : base(message)
    {
    }

    public BootloaderException(string message, Exception inner) : base(message, inner)
    {
    }

    public static string Describe(BootImageCheck check) => check switch
    {
        BootImageCheck.Ok => "the image is valid",
        BootImageCheck.NoHeader => "there is no image header",
        BootImageCheck.BadSize => "the image size is out of range",
        BootImageCheck.BadVectors => "the image's vector table is implausible",
        BootImageCheck.BadCrc => "the image contents do not match its CRC",
        BootImageCheck.WrongHardware => "the image was built for another board revision",
        _ => $"image check {(byte)check}",
    };

    public static string Describe(BootStatus status) => status switch
    {
        BootStatus.Ok => "ok",
        BootStatus.UnknownCommand => "the bootloader did not recognise the command",
        BootStatus.OutOfRange => "the address is outside the image area or unaligned",
        BootStatus.NotErased => "flash was not erased there",
        BootStatus.FlashError => "the flash controller reported an error",
        BootStatus.ReadbackMismatch => "flash did not read back what was written",
        BootStatus.ImageRejected => "the image was rejected",
        _ => $"status {(byte)status}",
    };
}
