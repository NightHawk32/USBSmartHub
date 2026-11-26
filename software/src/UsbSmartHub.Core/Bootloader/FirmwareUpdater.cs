using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core.Bootloader;

/// <summary>Whether a board is running its firmware or sitting in the bootloader.</summary>
public enum BoardMode
{
    Application,
    Bootloader,
}

/// <summary>A board that an update could be aimed at.</summary>
public sealed record UpdateTarget(string Serial, BoardMode Mode, HidDeviceInfo Device);

/// <summary>
/// Takes one board from whatever it is running to a new image and back.
///
/// The board is followed by serial number throughout. The application and the
/// bootloader report the same one, derived from the STM32 unique ID, while
/// everything else about the device changes: product ID, interface path, and
/// on Windows the whole device node. A board already in the bootloader, left
/// there by an interrupted update or found with no valid image, is picked up
/// directly.
///
/// The steps, each with its own way to fail cleanly:
///  1. Check the image file, before anything is touched.
///  2. Ask the application to restart into the bootloader.
///  3. Wait for the bootloader to appear with the same serial.
///  4. Erase, write, verify, and start the new image.
///  5. Wait for the application to come back, and check its version.
///
/// Every output on the board is off from step 2 until the new firmware has
/// started and been told otherwise.
/// </summary>
public static class FirmwareUpdater
{
    private static readonly TimeSpan EnumerationTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Every board attached, in either mode.</summary>
    public static IReadOnlyList<UpdateTarget> FindTargets()
    {
        var targets = new List<UpdateTarget>();

        foreach (var info in HidDevice.Enumerate(
                     Protocol.UsbVendorId, Protocol.UsbProductId, Protocol.HidUsagePage, Protocol.HidUsage))
        {
            targets.Add(new UpdateTarget(info.SerialNumber ?? "unknown", BoardMode.Application, info));
        }

        foreach (var info in HidDevice.Enumerate(
                     Protocol.UsbVendorId, BootProtocol.UsbProductId, Protocol.HidUsagePage, BootProtocol.HidUsage))
        {
            targets.Add(new UpdateTarget(info.SerialNumber ?? "unknown", BoardMode.Bootloader, info));
        }

        return targets;
    }

    /// <summary>
    /// The board a serial refers to: in full, as a unique suffix, or, when
    /// omitted, the only board attached.
    /// </summary>
    public static UpdateTarget ResolveTarget(string? serial)
    {
        var targets = FindTargets();

        if (targets.Count == 0)
        {
            throw new BootloaderException("No USB Smart Hub is attached, in either firmware or bootloader mode.");
        }

        if (string.IsNullOrWhiteSpace(serial))
        {
            return targets.Count == 1
                ? targets[0]
                : throw new BootloaderException(
                    $"{targets.Count} boards are attached; name one with its serial: "
                    + string.Join(", ", targets.Select(t => t.Serial)) + ".");
        }

        var id = serial.Trim();
        var matches = targets.Where(t => t.Serial.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            matches = targets.Where(t => t.Serial.EndsWith(id, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new BootloaderException(
                $"No attached board matches '{id}'. Attached: "
                + string.Join(", ", targets.Select(t => t.Serial)) + "."),
            _ => throw new BootloaderException(
                $"'{id}' matches {matches.Count} boards: " + string.Join(", ", matches.Select(t => t.Serial)) + "."),
        };
    }

    /// <summary>Runs a complete update. Returns the version the board reports afterwards.</summary>
    public static async Task<Version> UpdateAsync(FirmwareImage image, string? serial,
                                                  IProgress<FirmwareUpdateProgress>? progress = null,
                                                  CancellationToken cancellationToken = default)
    {
        progress?.Report(new(FirmwareUpdateStage.Preparing, 0, 1, $"Updating to {image}"));

        var target = ResolveTarget(serial);
        var boardSerial = target.Serial;

        if (target.Mode == BoardMode.Application)
        {
            EnterBootloader(target, image);
            progress?.Report(new(FirmwareUpdateStage.EnteringBootloader, 0, 1,
                                 "Restarting into the bootloader; every output is off until the update finishes"));

            target = await WaitForAsync(boardSerial, BoardMode.Bootloader, cancellationToken).ConfigureAwait(false)
                     ?? throw new BootloaderException(
                         "The board did not come back as a bootloader. If its firmware was flashed over SWD "
                         + "without the bootloader, run 'make flash' once; see docs/firmware-update.md.");
        }

        using (var client = new BootloaderClient(HidBootloaderLink.Open(target.Device)))
        {
            await client.FlashAsync(image, progress, cancellationToken).ConfigureAwait(false);
        }

        var back = await WaitForAsync(boardSerial, BoardMode.Application, cancellationToken).ConfigureAwait(false)
                   ?? throw new BootloaderException(
                       "The new firmware was written and verified, but the board did not come back. "
                       + "Unplug it and plug it in again.");

        var running = ReadFirmwareVersion(back.Device);
        progress?.Report(new(FirmwareUpdateStage.Done, 1, 1,
                             $"Board {boardSerial} is running firmware {running?.ToString(3) ?? "unknown"}"));

        if (running is not null && running != image.Version)
        {
            throw new BootloaderException(
                $"The board reports firmware {running.ToString(3)}, not {image.Version.ToString(3)}.");
        }

        return running ?? image.Version;
    }

    /// <summary>
    /// Checks the running firmware can be updated over USB, then asks it to
    /// restart into the bootloader.
    /// </summary>
    private static void EnterBootloader(UpdateTarget target, FirmwareImage image)
    {
        using var device = HidDevice.Open(target.Device);

        var feature = device.GetFeature(Protocol.ReportIdInfo);
        var info = feature is { Length: > 1 } ? InfoReport.Parse(feature.AsSpan(1)) : null;

        if (info is not null)
        {
            if (!info.HasBootloader)
            {
                throw new BootloaderException(
                    $"Board {target.Serial} runs firmware {info.FirmwareVersion} with no bootloader, so it "
                    + "cannot be updated over USB. Flash it once with 'make flash' (J-Link) or over ROM DFU "
                    + "with the BOOT0 button; see docs/firmware-update.md.");
            }

            if (info.HardwareRevision != image.HardwareRevision)
            {
                throw new BootloaderException(
                    $"The image is for hardware rev {image.HardwareRevision}, board {target.Serial} "
                    + $"is rev {info.HardwareRevision}.");
            }
        }

        device.Write(Protocol.BuildCommand(HubCommand.EnterBootloader, Protocol.BootloaderMagic));
    }

    private static Version? ReadFirmwareVersion(HidDeviceInfo device)
    {
        try
        {
            using var hid = HidDevice.Open(device);
            var feature = hid.GetFeature(Protocol.ReportIdInfo);
            var info = feature is { Length: > 1 } ? InfoReport.Parse(feature.AsSpan(1)) : null;
            return info is null ? null : new Version(info.FirmwareMajor, info.FirmwareMinor, info.FirmwarePatch);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<UpdateTarget?> WaitForAsync(string serial, BoardMode mode,
                                                         CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + EnumerationTimeout;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);

            UpdateTarget? found;
            try
            {
                found = FindTargets().FirstOrDefault(
                    t => t.Mode == mode && t.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
                continue;   // the device tree is in flux while the board re-enumerates
            }

            if (found is not null)
            {
                // The node can appear a moment before it can be opened.
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                return found;
            }
        }

        return null;
    }
}
