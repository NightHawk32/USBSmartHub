using System;
using System.Buffers.Binary;
using System.IO;

namespace UsbSmartHub.Core.Bootloader;

/// <summary>
/// A sealed application image, the build/usbSmartHub.bin the firmware build
/// produces. Loading one checks it exactly as the bootloader will, so a wrong
/// or damaged file is refused before the board is touched rather than after
/// its old firmware has been erased.
/// </summary>
public sealed class FirmwareImage
{
    private FirmwareImage(byte[] bytes, Version version, int hardwareRevision,
                          int protocolVersion, int maxChannels, uint crc)
    {
        Bytes = bytes;
        Version = version;
        HardwareRevision = hardwareRevision;
        ProtocolVersion = protocolVersion;
        MaxChannels = maxChannels;
        Crc = crc;
    }

    public byte[] Bytes { get; }

    public int Size => Bytes.Length;

    public Version Version { get; }

    public int HardwareRevision { get; }

    public int ProtocolVersion { get; }

    public int MaxChannels { get; }

    public uint Crc { get; }

    public override string ToString() =>
        $"firmware {Version.ToString(3)} for hardware rev {HardwareRevision}, "
        + $"{Size} bytes, CRC 0x{Crc:X8}";

    public static FirmwareImage Load(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BootloaderException($"Cannot read {path}: {ex.Message}", ex);
        }

        return Parse(bytes);
    }

    /// <summary>Validates an image. Throws <see cref="BootloaderException"/> naming the problem.</summary>
    public static FirmwareImage Parse(byte[] bytes)
    {
        const int at = BootProtocol.AppHeaderOffset;

        if (bytes.Length < at + BootProtocol.AppHeaderSize)
        {
            throw new BootloaderException(
                $"{bytes.Length} bytes is too short to be a USB Smart Hub firmware image.");
        }

        var header = bytes.AsSpan(at, BootProtocol.AppHeaderSize);

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != BootProtocol.AppMagic)
        {
            throw new BootloaderException(
                "This is not a USB Smart Hub firmware image: there is no image header at 0x200. "
                + "Use firmware/build/usbSmartHub.bin, not the .hex or .elf, nor the bootloader.");
        }

        var headerVersion = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        var headerSize = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        if (headerVersion != BootProtocol.AppHeaderVersion || headerSize != BootProtocol.AppHeaderSize)
        {
            throw new BootloaderException($"Unsupported image header version {headerVersion}.");
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);

        if (size == 0)
        {
            throw new BootloaderException(
                "The image was never sealed: its size and CRC are zero. Build it with make.");
        }

        if (size != bytes.Length)
        {
            throw new BootloaderException(
                $"The header says {size} bytes but the file has {bytes.Length}; it is truncated or padded.");
        }

        if (size > BootProtocol.AppMaxSize)
        {
            throw new BootloaderException(
                $"{size} bytes does not fit the {BootProtocol.AppMaxSize} byte image area.");
        }

        var stack = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        var reset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        if (stack is <= 0x20000000 or > 0x20020000 ||
            (reset & 1) == 0 ||
            (reset & ~1u) < BootProtocol.AppBase || (reset & ~1u) >= BootProtocol.AppBase + size)
        {
            throw new BootloaderException(
                "The image's vector table does not point into SRAM and the image area. "
                + "Was it linked for 0x08008000?");
        }

        var actual = ComputeCrc(bytes, (int)size);
        if (actual != crc)
        {
            throw new BootloaderException(
                $"The image is damaged: its header says CRC 0x{crc:X8}, its contents give 0x{actual:X8}.");
        }

        return new FirmwareImage(
            bytes,
            new Version(header[16], header[17], header[18]),
            header[19],
            header[20],
            header[21],
            crc);
    }

    /// <summary>CRC-32 over the image with its own CRC field taken as zero.</summary>
    public static uint ComputeCrc(ReadOnlySpan<byte> image, int size)
    {
        const int field = BootProtocol.AppHeaderOffset + BootProtocol.AppHeaderCrcField;

        var crc = Crc32.Update(Crc32.Initial, image[..field]);
        crc = Crc32.Update(crc, stackalloc byte[4]);
        crc = Crc32.Update(crc, image[(field + 4)..size]);
        return Crc32.Finish(crc);
    }

    /// <summary>
    /// Seals an image in place: fills in the size and CRC. Used by the tests and
    /// the simulator; the firmware build does the same in scripts/fw_seal.py.
    /// </summary>
    public static void Seal(byte[] image)
    {
        var header = image.AsSpan(BootProtocol.AppHeaderOffset, BootProtocol.AppHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], (uint)image.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], ComputeCrc(image, image.Length));
    }
}

/// <summary>The standard CRC-32 (IEEE, reflected, as zlib and the bootloader compute it).</summary>
public static class Crc32
{
    public const uint Initial = 0xFFFFFFFF;

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    public static uint Finish(uint crc) => crc ^ 0xFFFFFFFF;

    public static uint Compute(ReadOnlySpan<byte> data) => Finish(Update(Initial, data));
}
