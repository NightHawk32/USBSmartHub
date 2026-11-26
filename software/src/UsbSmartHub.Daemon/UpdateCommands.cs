using System;
using System.Threading;
using System.Threading.Tasks;
using UsbSmartHub.Core;
using UsbSmartHub.Core.Bootloader;

namespace UsbSmartHub.Daemon;

/// <summary>The firmware side of the command line: list, check and update.</summary>
internal static class UpdateCommands
{
    public static int List()
    {
        var targets = FirmwareUpdater.FindTargets();

        if (targets.Count == 0)
        {
            Console.WriteLine("No USB Smart Hub attached.");
            if (OperatingSystem.IsLinux())
            {
                Console.WriteLine("If one is plugged in, check that linux/99-usbsmarthub.rules is installed.");
            }
            return 1;
        }

        Console.WriteLine($"{"SERIAL",-26}{"MODE",-12}{"FIRMWARE",-10}{"BOOTLOADER",-12}{"HW",-4}PATH");

        foreach (var target in targets)
        {
            var (firmware, bootloader, hw) = target.Mode == BoardMode.Application
                ? DescribeApplication(target.Device)
                : DescribeBootloader(target.Device);

            Console.WriteLine($"{target.Serial,-26}{(target.Mode == BoardMode.Application ? "firmware" : "bootloader"),-12}"
                              + $"{firmware,-10}{bootloader,-12}{hw,-4}{target.Device.Path}");
        }

        return 0;
    }

    private static (string Firmware, string Bootloader, string Hw) DescribeApplication(HidDeviceInfo device)
    {
        try
        {
            using var hid = HidDevice.Open(device);
            var feature = hid.GetFeature(Protocol.ReportIdInfo);
            var info = feature is { Length: > 1 } ? InfoReport.Parse(feature.AsSpan(1)) : null;

            return info is null
                ? ("?", "?", "?")
                : (info.FirmwareVersion, info.BootloaderVersion?.ToString(3) ?? "none",
                   info.HardwareRevision.ToString());
        }
        catch (Exception ex)
        {
            return ("?", "?", "?" + (ex is System.IO.IOException ? " (no access)" : ""));
        }
    }

    private static (string Firmware, string Bootloader, string Hw) DescribeBootloader(HidDeviceInfo device)
    {
        try
        {
            using var client = new BootloaderClient(HidBootloaderLink.Open(device));
            var info = client.GetInfoAsync().GetAwaiter().GetResult();

            var firmware = info.ImageCheck == BootImageCheck.Ok
                ? info.InstalledFirmware?.ToString(3) ?? "?"
                : "invalid";

            return (firmware, info.BootloaderVersion.ToString(3), info.HardwareRevision.ToString());
        }
        catch (Exception)
        {
            return ("?", "?", "?");
        }
    }

    public static int Check(Options options)
    {
        var path = options.Arguments.Count > 0 ? options.Arguments[0] : options.Image
                   ?? throw new ArgumentException("check needs a firmware file");
        try
        {
            var image = FirmwareImage.Load(path);
            Console.WriteLine($"{path}: {image}, protocol {image.ProtocolVersion}, {image.MaxChannels} channels");
            return 0;
        }
        catch (BootloaderException ex)
        {
            Console.Error.WriteLine($"{path}: {ex.Message}");
            return 1;
        }
    }

    public static async Task<int> UpdateAsync(Options options)
    {
        var path = options.Arguments.Count > 0 ? options.Arguments[0] : options.Image
                   ?? throw new ArgumentException("update needs a firmware file, normally firmware/build/usbSmartHub.bin");

        FirmwareImage image;
        UpdateTarget target;
        try
        {
            image = FirmwareImage.Load(path);
            target = FirmwareUpdater.ResolveTarget(options.Hub);
        }
        catch (BootloaderException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        Console.WriteLine($"Image:  {image}");
        Console.WriteLine($"Board:  {target.Serial} ({(target.Mode == BoardMode.Application ? "running firmware" : "in the bootloader")})");

        if (target.Mode == BoardMode.Application && !options.AssumeYes)
        {
            Console.Write("Every output on this board will switch off during the update. Continue? [y/N] ");
            var answer = Console.IsInputRedirected ? null : Console.ReadLine();
            if (answer is null || !answer.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(Console.IsInputRedirected
                    ? "Not confirmed; pass --yes when running unattended."
                    : "Cancelled.");
                return 1;
            }
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first Ctrl+C stops between requests. The board stays in the
            // bootloader with whatever it has, and the next update picks it up.
            e.Cancel = true;
            cancel.Cancel();
        };

        var progress = new ConsoleProgress();
        try
        {
            var version = await FirmwareUpdater.UpdateAsync(image, target.Serial, progress, cancel.Token);
            progress.Finish();
            Console.WriteLine($"Done: board {target.Serial} runs firmware {version.ToString(3)}.");
            return 0;
        }
        catch (OperationCanceledException)
        {
            progress.Finish();
            Console.Error.WriteLine("Cancelled. If the board was already erasing or writing it stays in the "
                                    + "bootloader; run the update again to finish it.");
            return 130;
        }
        catch (BootloaderException ex)
        {
            progress.Finish();
            Console.Error.WriteLine("Update failed: " + ex.Message);
            return 1;
        }
    }

    /// <summary>One line per stage, with a percentage that redraws in place on a terminal.</summary>
    private sealed class ConsoleProgress : IProgress<FirmwareUpdateProgress>
    {
        private readonly bool _redraw = !Console.IsOutputRedirected;
        private FirmwareUpdateStage? _stage;
        private int _lastPercent = -1;
        private bool _midLine;

        public void Report(FirmwareUpdateProgress value)
        {
            if (value.Stage == FirmwareUpdateStage.Writing)
            {
                var percent = (int)(value.Fraction * 100);
                if (_redraw)
                {
                    Console.Write($"\r  writing {percent,3}%  {value.Done,7} / {value.Total} bytes");
                    _midLine = true;
                }
                else if (percent / 10 != _lastPercent / 10)
                {
                    Console.WriteLine($"  writing {percent}%");
                }
                _lastPercent = percent;
                _stage = value.Stage;
                return;
            }

            if (value.Stage != _stage || value.Stage == FirmwareUpdateStage.Done)
            {
                Finish();
                Console.WriteLine("  " + value.Message);
                _stage = value.Stage;
            }
        }

        public void Finish()
        {
            if (_midLine)
            {
                Console.WriteLine();
                _midLine = false;
            }
        }
    }
}
