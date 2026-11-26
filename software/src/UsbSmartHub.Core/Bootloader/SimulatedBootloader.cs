using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core.Bootloader;

/// <summary>
/// The bootloader's protocol run against flash held in memory.
///
/// It follows firmware/bootloader/src/bl_main.c rule for rule: erase works in
/// whole F405 sectors, writes must be word aligned and land in erased flash
/// unless they repeat what is already there, and VERIFY and BOOT apply the
/// same image check. That makes it a fair stand-in for exercising the host's
/// update logic, retries included, with no board attached.
/// </summary>
public sealed class SimulatedBootloader : IBootloaderLink
{
    private readonly Queue<byte[]> _responses = new();
    private readonly byte[] _flash = new byte[BootProtocol.AppMaxSize];
    private readonly Random _random;
    private int _erasedSize;

    /// <param name="hardwareRevision">Board revision this pretend board claims.</param>
    /// <param name="dropEvery">
    /// Lose every n-th response, as a flaky cable might, to exercise the
    /// client's resend path. Zero loses none.
    /// </param>
    public SimulatedBootloader(int hardwareRevision = 1, int dropEvery = 0, int seed = 1)
    {
        HardwareRevision = hardwareRevision;
        DropEvery = dropEvery;
        _random = new Random(seed);
        Array.Fill(_flash, (byte)0xFF);
    }

    public int HardwareRevision { get; }

    public int DropEvery { get; }

    public int RequestsSeen { get; private set; }

    public int ResponsesDropped { get; private set; }

    /// <summary>Set once BOOT has been accepted, as the real board would reset.</summary>
    public bool Booted { get; private set; }

    /// <summary>The image region as it stands.</summary>
    public ReadOnlySpan<byte> Flash => _flash;

    public void Send(byte[] report)
    {
        if (report.Length < 10 || report[0] != BootProtocol.ReportIdRequest)
        {
            return;
        }

        RequestsSeen++;
        var response = Handle(report.AsSpan(1));

        if (DropEvery > 0 && RequestsSeen % DropEvery == 0)
        {
            ResponsesDropped++;
            return;
        }

        _responses.Enqueue(response);
    }

    public Task<byte[]?> ReceiveAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : null);
    }

    public void Dispose()
    {
    }

    private byte[] Handle(ReadOnlySpan<byte> request)
    {
        var command = (BootCommand)request[0];
        var sequence = request[1];
        var length = request[2];
        var argument = BinaryPrimitives.ReadUInt32LittleEndian(request[4..]);
        var data = request.Slice(8, Math.Min((int)length, BootProtocol.WriteMax));

        var report = new byte[Protocol.ReportTotalSize];
        report[0] = BootProtocol.ReportIdResponse;
        report[1] = (byte)command;
        report[2] = sequence;

        BootStatus status;
        byte detail = 0;
        uint value = 0;

        switch (command)
        {
            case BootCommand.Info:
                status = BootStatus.Ok;
                FillInfo(report.AsSpan(9));
                break;

            case BootCommand.Erase:
                status = Erase(argument);
                value = (uint)_erasedSize;
                break;

            case BootCommand.Write:
                status = Write((int)argument, data, length);
                value = argument + length;
                break;

            case BootCommand.Verify:
            case BootCommand.Boot:
                var check = Check(out var crc);
                detail = (byte)check;
                value = crc;
                status = check == BootImageCheck.Ok ? BootStatus.Ok : BootStatus.ImageRejected;
                if (command == BootCommand.Boot && status == BootStatus.Ok)
                {
                    Booted = true;
                }
                break;

            default:
                status = BootStatus.UnknownCommand;
                break;
        }

        report[3] = (byte)status;
        report[4] = detail;
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(5), value);
        return report;
    }

    private void FillInfo(Span<byte> data)
    {
        data[0] = 1;
        data[1] = 0;
        data[2] = 0;
        data[3] = BootProtocol.Version;
        data[4] = (byte)HardwareRevision;
        data[5] = (byte)BootReason.Requested;
        data[6] = (byte)Check(out _);
        data[7] = BootProtocol.WriteMax;
        BinaryPrimitives.WriteUInt32LittleEndian(data[8..], BootProtocol.AppBase);
        BinaryPrimitives.WriteUInt32LittleEndian(data[12..], BootProtocol.AppMaxSize);
        _random.NextBytes(data.Slice(20, 12));
    }

    /// <summary>Same sector arithmetic as do_erase() in bl_main.c.</summary>
    private BootStatus Erase(uint size)
    {
        if (size == 0 || size > BootProtocol.AppMaxSize)
        {
            return BootStatus.OutOfRange;
        }

        var end = SectorEndOffset(BootProtocol.AppBase + size - 1);
        Array.Fill(_flash, (byte)0xFF, 0, end);
        _erasedSize = end;
        return BootStatus.Ok;
    }

    private static int SectorEndOffset(uint address)
    {
        uint end = address switch
        {
            < 0x0800C000 => 0x0800C000,
            < 0x08010000 => 0x08010000,
            < 0x08020000 => 0x08020000,
            _ => 0x08020000 + (((address - 0x08020000) / 0x20000) + 1) * 0x20000,
        };
        return (int)(end - BootProtocol.AppBase);
    }

    private BootStatus Write(int offset, ReadOnlySpan<byte> data, int length)
    {
        if (length == 0 || length > BootProtocol.WriteMax || offset % 4 != 0 || length % 4 != 0 ||
            offset < 0 || offset + length > BootProtocol.AppMaxSize)
        {
            return BootStatus.OutOfRange;
        }

        if (offset + length > _erasedSize)
        {
            return BootStatus.NotErased;
        }

        for (var i = 0; i < length; i += 4)
        {
            var have = BinaryPrimitives.ReadUInt32LittleEndian(_flash.AsSpan(offset + i));
            var want = BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            if (have == want)
            {
                continue;   // a resend
            }
            if (have != 0xFFFFFFFF)
            {
                return BootStatus.NotErased;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(_flash.AsSpan(offset + i), want);
        }

        return BootStatus.Ok;
    }

    private BootImageCheck Check(out uint crc)
    {
        crc = 0;
        var header = _flash.AsSpan(BootProtocol.AppHeaderOffset, BootProtocol.AppHeaderSize);

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != BootProtocol.AppMagic ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) != BootProtocol.AppHeaderVersion ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[6..]) != BootProtocol.AppHeaderSize)
        {
            return BootImageCheck.NoHeader;
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (size < BootProtocol.AppHeaderOffset + BootProtocol.AppHeaderSize || size > BootProtocol.AppMaxSize)
        {
            return BootImageCheck.BadSize;
        }

        var sp = BinaryPrimitives.ReadUInt32LittleEndian(_flash);
        var reset = BinaryPrimitives.ReadUInt32LittleEndian(_flash.AsSpan(4));
        if (sp is <= 0x20000000 or > 0x20020000 || (reset & 1) == 0 ||
            (reset & ~1u) < BootProtocol.AppBase || (reset & ~1u) >= BootProtocol.AppBase + size)
        {
            return BootImageCheck.BadVectors;
        }

        crc = FirmwareImage.ComputeCrc(_flash, (int)size);
        if (crc != BinaryPrimitives.ReadUInt32LittleEndian(header[12..]))
        {
            return BootImageCheck.BadCrc;
        }

        return header[19] == HardwareRevision ? BootImageCheck.Ok : BootImageCheck.WrongHardware;
    }

    /// <summary>
    /// A plausible sealed image of the given size, for tests that have no
    /// firmware build to hand: valid vectors, a header, random contents.
    /// </summary>
    public static byte[] MakeTestImage(int size, Version version, int hardwareRevision = 1, int seed = 7)
    {
        var image = new byte[size];
        new Random(seed).NextBytes(image);

        BinaryPrimitives.WriteUInt32LittleEndian(image, 0x2001FFF0);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(4), BootProtocol.AppBase + 0x401);

        var header = image.AsSpan(BootProtocol.AppHeaderOffset, BootProtocol.AppHeaderSize);
        header.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header, BootProtocol.AppMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], BootProtocol.AppHeaderVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], BootProtocol.AppHeaderSize);
        header[16] = (byte)version.Major;
        header[17] = (byte)version.Minor;
        header[18] = (byte)Math.Max(version.Build, 0);
        header[19] = (byte)hardwareRevision;
        header[20] = Protocol.Version;
        header[21] = Protocol.MaxChannels;

        FirmwareImage.Seal(image);
        return image;
    }
}
