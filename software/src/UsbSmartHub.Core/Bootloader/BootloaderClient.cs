using System;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core.Bootloader;

/// <summary>
/// Carries one request report to the bootloader and brings back the reports it
/// answers with. Real boards use <see cref="HidBootloaderLink"/>; the tests and
/// the self test use <see cref="SimulatedBootloader"/>, which runs the same
/// protocol against flash held in memory.
/// </summary>
public interface IBootloaderLink : IDisposable
{
    void Send(byte[] report);

    /// <summary>The next input report, or null if none arrived within the timeout.</summary>
    Task<byte[]?> ReceiveAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>A bootloader link over the board's HID interface.</summary>
public sealed class HidBootloaderLink : IBootloaderLink
{
    private readonly HidDevice _device;

    private HidBootloaderLink(HidDevice device)
    {
        _device = device;
    }

    public HidDeviceInfo Info => _device.Info;

    public static HidBootloaderLink Open(HidDeviceInfo info) => new(HidDevice.Open(info));

    public void Send(byte[] report) => _device.Write(report);

    public async Task<byte[]?> ReceiveAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        var buffer = new byte[Math.Max(_device.Info.InputReportLength, Protocol.ReportTotalSize)];
        var read = await _device.ReadAsync(buffer, linked.Token).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return read > 0 ? buffer[..read] : null;
    }

    public void Dispose() => _device.Dispose();
}

/// <summary>
/// The bootloader protocol, one request and one matching response at a time.
///
/// A response that does not arrive is answered by sending the same request
/// again with the same sequence number. Every request is safe to repeat:
/// WRITE succeeds without reprogramming a chunk that is already in flash, and
/// INFO, ERASE, VERIFY and BOOT simply do their work again.
/// </summary>
public sealed class BootloaderClient : IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Erasing 992 KB takes up to about 16 s on an F405 (1 to 2 s per 128 KB
    /// sector), during which the bootloader cannot answer at all.
    /// </summary>
    private static readonly TimeSpan EraseTimeout = TimeSpan.FromSeconds(40);

    private const int Attempts = 4;

    private readonly IBootloaderLink _link;
    private byte _sequence;

    public BootloaderClient(IBootloaderLink link)
    {
        _link = link;
    }

    public async Task<BootloaderInfo> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        var response = await TransactAsync(BootCommand.Info, 0, default, DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
        Expect(response, "INFO");
        return BootloaderInfo.Parse(response.Data);
    }

    /// <summary>Erases every sector an image of this size will occupy.</summary>
    public async Task EraseAsync(int imageSize, CancellationToken cancellationToken = default)
    {
        var response = await TransactAsync(BootCommand.Erase, (uint)imageSize, default, EraseTimeout,
                                           cancellationToken).ConfigureAwait(false);
        Expect(response, "ERASE");
    }

    public async Task WriteAsync(int offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var response = await TransactAsync(BootCommand.Write, (uint)offset, data, DefaultTimeout,
                                           cancellationToken).ConfigureAwait(false);
        Expect(response, $"WRITE at 0x{offset:X}");
    }

    /// <summary>Has the bootloader check the image now in flash.</summary>
    public async Task<(BootImageCheck Check, uint Crc)> VerifyAsync(CancellationToken cancellationToken = default)
    {
        // The CRC over a large image at the bootloader's clock is quick, but
        // not instant, so this gets more than the default.
        var response = await TransactAsync(BootCommand.Verify, 0, default, TimeSpan.FromSeconds(5),
                                           cancellationToken).ConfigureAwait(false);
        return ((BootImageCheck)response.Detail, response.Value);
    }

    /// <summary>Starts the image. The bootloader resets shortly after answering.</summary>
    public async Task BootAsync(CancellationToken cancellationToken = default)
    {
        var response = await TransactAsync(BootCommand.Boot, 0, default, TimeSpan.FromSeconds(5),
                                           cancellationToken).ConfigureAwait(false);
        if (response.Status != BootStatus.Ok)
        {
            throw new BootloaderException(
                "The bootloader would not start the image: "
                + BootloaderException.Describe((BootImageCheck)response.Detail) + ".");
        }
    }

    /// <summary>
    /// Writes a whole image, checks it, and starts it.
    /// </summary>
    public async Task FlashAsync(FirmwareImage image, IProgress<FirmwareUpdateProgress>? progress,
                                 CancellationToken cancellationToken = default)
    {
        var info = await GetInfoAsync(cancellationToken).ConfigureAwait(false);

        if (info.ProtocolVersion != BootProtocol.Version)
        {
            throw new BootloaderException(
                $"The bootloader speaks protocol {info.ProtocolVersion}; this tool speaks {BootProtocol.Version}.");
        }

        if (image.HardwareRevision != info.HardwareRevision)
        {
            throw new BootloaderException(
                $"The image is for hardware rev {image.HardwareRevision}, the board is rev {info.HardwareRevision}.");
        }

        if (image.Size > info.AppMaxSize)
        {
            throw new BootloaderException(
                $"The image is {image.Size} bytes, the board has room for {info.AppMaxSize}.");
        }

        var chunk = Math.Clamp(info.WriteMax, 4, BootProtocol.WriteMax) & ~3;

        progress?.Report(new(FirmwareUpdateStage.Erasing, 0, image.Size, "Erasing the old firmware"));
        await EraseAsync(image.Size, cancellationToken).ConfigureAwait(false);

        // The image is padded with erased flash to a whole number of words;
        // 0xFF is what that flash already holds, so the CRC is unaffected.
        var padded = image.Bytes;
        if (padded.Length % 4 != 0)
        {
            padded = new byte[(image.Size + 3) & ~3];
            Array.Fill(padded, (byte)0xFF);
            image.Bytes.CopyTo(padded, 0);
        }

        // The chunks holding the header go last, so a board interrupted part
        // way through never holds even a well formed header over a half
        // written image. The CRC would catch that anyway; this is belt and
        // braces. With 48 byte chunks the header straddles two of them.
        const int headerStart = BootProtocol.AppHeaderOffset;
        const int headerEnd = headerStart + BootProtocol.AppHeaderSize;

        var offsets = new System.Collections.Generic.List<int>();
        var deferred = new System.Collections.Generic.List<int>();
        for (var offset = 0; offset < padded.Length; offset += chunk)
        {
            var overlapsHeader = offset < headerEnd && offset + chunk > headerStart;
            (overlapsHeader ? deferred : offsets).Add(offset);
        }
        offsets.AddRange(deferred);

        var written = 0;
        var lastReported = -1;
        foreach (var offset in offsets)
        {
            var length = Math.Min(chunk, padded.Length - offset);
            await WriteAsync(offset, padded.AsMemory(offset, length), cancellationToken).ConfigureAwait(false);

            written += length;
            var percent = written * 100 / padded.Length;
            if (percent != lastReported)
            {
                lastReported = percent;
                progress?.Report(new(FirmwareUpdateStage.Writing, written, padded.Length,
                                     $"Writing {percent}%"));
            }
        }

        progress?.Report(new(FirmwareUpdateStage.Verifying, image.Size, image.Size, "Verifying"));
        var (check, crc) = await VerifyAsync(cancellationToken).ConfigureAwait(false);
        if (check != BootImageCheck.Ok)
        {
            throw new BootloaderException(
                $"Verification failed: {BootloaderException.Describe(check)} "
                + $"(board computed 0x{crc:X8}, image says 0x{image.Crc:X8}). "
                + "The board stays in the bootloader; run the update again.");
        }

        progress?.Report(new(FirmwareUpdateStage.Restarting, image.Size, image.Size, "Starting the new firmware"));
        await BootAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Expect(BootResponse response, string what)
    {
        if (response.Status != BootStatus.Ok)
        {
            throw new BootloaderException($"{what} failed: {BootloaderException.Describe(response.Status)}.");
        }
    }

    private async Task<BootResponse> TransactAsync(BootCommand command, uint argument, ReadOnlyMemory<byte> data,
                                                   TimeSpan timeout, CancellationToken cancellationToken)
    {
        var sequence = ++_sequence;
        var request = BootProtocol.BuildRequest(command, sequence, argument, data.Span);

        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                _link.Send(request);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new BootloaderException($"The bootloader went away: {ex.Message}", ex);
            }

            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var raw = await _link.ReceiveAsync(deadline - DateTime.UtcNow, cancellationToken)
                                     .ConfigureAwait(false);
                if (raw is null)
                {
                    break;
                }

                // Anything else is a late answer to an earlier attempt.
                var response = BootResponse.Parse(raw);
                if (response is not null && response.Command == command && response.Sequence == sequence)
                {
                    return response;
                }
            }
        }

        throw new BootloaderException(
            $"The bootloader did not answer {command} after {Attempts} attempts.");
    }

    public void Dispose() => _link.Dispose();
}

public enum FirmwareUpdateStage
{
    Preparing,
    EnteringBootloader,
    Erasing,
    Writing,
    Verifying,
    Restarting,
    Done,
}

/// <param name="Done">Bytes written so far, or the stage's own measure of progress.</param>
public sealed record FirmwareUpdateProgress(FirmwareUpdateStage Stage, int Done, int Total, string Message)
{
    public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Done / Total, 0, 1);
}
