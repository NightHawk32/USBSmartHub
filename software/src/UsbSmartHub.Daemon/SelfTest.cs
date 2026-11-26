using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UsbSmartHub.Core;
using UsbSmartHub.Core.Bootloader;
using UsbSmartHub.Service;

namespace UsbSmartHub.Daemon;

/// <summary>
/// Checks the parts of this program that hardware cannot easily check: the
/// image format, the update sequence against a simulated bootloader (lossy
/// link and interrupted update included), the report descriptor parser the
/// Linux transport relies on, and the headless API over a simulated hub.
///
///     usbsmarthubd selftest [--image=firmware/build/usbSmartHub.bin]
///
/// With an image, the real build is also validated and flashed into the
/// simulator, which ties the C# CRC to the one scripts/fw_seal.py sealed it with.
/// </summary>
internal static class SelfTest
{
    private static int _failed;
    private static int _passed;

    /// <summary>The application's HID report descriptor, from firmware/src/usbd_custom_hid_if.c.</summary>
    private static readonly byte[] AppDescriptor =
    [
        0x06, 0x00, 0xFF, 0x09, 0x01, 0xA1, 0x01,
        0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x3F,
        0x85, 0x01, 0x09, 0x02, 0x81, 0x02,
        0x85, 0x02, 0x09, 0x03, 0x91, 0x02,
        0x85, 0x03, 0x09, 0x04, 0xB1, 0x02,
        0xC0,
    ];

    /// <summary>The bootloader's, from firmware/bootloader/src/bl_hid_if.c.</summary>
    private static readonly byte[] BootDescriptor =
    [
        0x06, 0x00, 0xFF, 0x09, 0x02, 0xA1, 0x01,
        0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x3F,
        0x85, 0x10, 0x09, 0x01, 0x91, 0x02,
        0x85, 0x11, 0x09, 0x02, 0x81, 0x02,
        0xC0,
    ];

    public static async Task<int> RunAsync(Options options)
    {
        Console.WriteLine("Image format");
        Check("CRC-32 of \"123456789\" is 0xCBF43926",
              Crc32.Compute(Encoding.ASCII.GetBytes("123456789")) == 0xCBF43926);

        var bytes = SimulatedBootloader.MakeTestImage(40_001, new Version(2, 3, 4));
        var image = FirmwareImage.Parse(bytes);
        Check("a sealed image parses", image.Version == new Version(2, 3, 4) && image.Size == 40_001);

        Rejects("a flipped bit is refused", Flip(bytes, 9000), "damaged");
        Rejects("a truncated file is refused", bytes[..39_000], "truncated");
        Rejects("a file that is not an image is refused", new byte[4096], "not a USB Smart Hub");
        var unsealed = (byte[])bytes.Clone();
        Array.Clear(unsealed, BootProtocol.AppHeaderOffset + 8, 8);
        Rejects("an unsealed image is refused", unsealed, "never sealed");

        Console.WriteLine("Update against a simulated bootloader");
        {
            var board = new SimulatedBootloader();
            var client = new BootloaderClient(board);
            var stages = new System.Collections.Generic.List<FirmwareUpdateStage>();
            await client.FlashAsync(image, new SyncProgress(p => stages.Add(p.Stage)));

            Check("an update writes the image byte for byte", board.Flash[..image.Size].SequenceEqual(image.Bytes));
            Check("and the board is told to start it", board.Booted);
            Check("progress passes erase, write, verify, restart",
                  stages.Distinct().SequenceEqual([FirmwareUpdateStage.Erasing, FirmwareUpdateStage.Writing,
                                                   FirmwareUpdateStage.Verifying, FirmwareUpdateStage.Restarting]));
        }
        {
            var board = new SimulatedBootloader(dropEvery: 7);
            await new BootloaderClient(board).FlashAsync(image, null);
            Check($"a lossy link recovers by resending ({board.ResponsesDropped} responses lost)",
                  board.Booted && board.ResponsesDropped > 0 && board.Flash[..image.Size].SequenceEqual(image.Bytes));
        }
        {
            var board = new SimulatedBootloader();
            var client = new BootloaderClient(board);
            await client.EraseAsync(image.Size);
            for (var offset = 1024; offset < image.Size - 48; offset += 48)
            {
                await client.WriteAsync(offset, image.Bytes.AsMemory(offset, 48));
            }
            var (check, _) = await client.VerifyAsync();
            Check($"an interrupted update is not bootable ({check})", check != BootImageCheck.Ok);

            await client.FlashAsync(image, null);
            Check("and a second attempt completes it", board.Booted);
        }
        {
            var board = new SimulatedBootloader(hardwareRevision: 2);
            var refused = false;
            try
            {
                await new BootloaderClient(board).FlashAsync(image, null);
            }
            catch (BootloaderException)
            {
                refused = true;
            }
            Check("an image for another board revision is refused before erasing",
                  refused && board.Flash.ToArray().All(b => b == 0xFF));
        }

        var realImage = options.Image ?? FindBuiltImage();
        if (realImage is not null)
        {
            Console.WriteLine($"The firmware build ({realImage})");
            try
            {
                var built = FirmwareImage.Load(realImage);
                Check($"validates: {built}", true);

                var board = new SimulatedBootloader(hardwareRevision: built.HardwareRevision);
                await new BootloaderClient(board).FlashAsync(built, null);
                Check("and flashes into the simulator, CRC agreeing with fw_seal.py", board.Booted);
            }
            catch (BootloaderException ex)
            {
                Check("validates: " + ex.Message, false);
            }
        }

        Console.WriteLine("Report descriptors (the Linux transport's view)");
        var app = HidReportDescriptor.Parse(AppDescriptor);
        Check($"application: page 0x{app.UsagePage:X4} usage {app.Usage}, in/out/feature {app.InputReportLength}/{app.OutputReportLength}/{app.FeatureReportLength}",
              app is { UsagePage: Protocol.HidUsagePage, Usage: Protocol.HidUsage, InputReportLength: 64, OutputReportLength: 64, FeatureReportLength: 64 });
        var boot = HidReportDescriptor.Parse(BootDescriptor);
        Check($"bootloader: page 0x{boot.UsagePage:X4} usage {boot.Usage}, in/out/feature {boot.InputReportLength}/{boot.OutputReportLength}/{boot.FeatureReportLength}",
              boot is { UsagePage: Protocol.HidUsagePage, Usage: BootProtocol.HidUsage, InputReportLength: 64, OutputReportLength: 64, FeatureReportLength: 0 });

        if (OperatingSystem.IsLinux())
        {
            Console.WriteLine("Linux transport");
            await LinuxTransportChecks();
        }

        Console.WriteLine("Headless API over a simulated hub");
        await HeadlessChecks();

        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? $"All {_passed} checks passed." : $"{_failed} of {_passed + _failed} checks FAILED.");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task HeadlessChecks()
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), $"usbsmarthubd-selftest-{Environment.ProcessId}.json");
        try
        {
            using (var store = new SettingsStore(settingsPath))
            using (var watcher = new SmartHubWatcher(TimeSpan.FromHours(1)))
            using (var access = new HeadlessHubAccess(watcher, store))
            {
                var hub = watcher.AddSimulatedHub(4);
                await Task.Delay(300);

                var snapshot = access.ResolveHub("default");
                Check($"the simulated hub is listed with 4 ports", snapshot.PortCount == 4 && snapshot.Simulated);

                access.SetPort(hub.SerialNumber, 1, true);
                var after = access.WaitFor(hub.SerialNumber, h => h.Ports[1].On, 2000);
                Check("switching port 2 on shows up in the next snapshot", after.Ports[1].On);

                access.RenamePort(hub.SerialNumber, 1, "Raspberry Pi 5");
                access.RenameHub(hub.SerialNumber, "Bench A");
                var named = access.ResolveHub(hub.SerialNumber);
                Check("names are applied", named.Name == "Bench A" && named.Ports[1].DisplayName == "Raspberry Pi 5");

                var refused = false;
                try
                {
                    access.SetPort(hub.SerialNumber, 4, true);
                }
                catch (HubRequestException ex) when (ex.StatusCode == 400)
                {
                    refused = true;
                }
                Check("a port past the board's count is a 400", refused);
            }

            using var reloaded = new SettingsStore(settingsPath);
            Check("names survive a restart",
                  reloaded.Settings.Hubs.Values.Any(h => h.Name == "Bench A" && h.ChannelLabels["1"] == "Raspberry Pi 5"));

            Check("port state precedence matches the window",
                  HeadlessHubAccess.PortState(on: true, faulted: true, powerGood: false, sensorOnline: false) == "fault"
                  && HeadlessHubAccess.PortState(true, false, false, false) == "currentLimit"
                  && HeadlessHubAccess.PortState(false, false, true, false) == "sensorMissing"
                  && HeadlessHubAccess.PortState(true, false, true, true) == "on");
        }
        finally
        {
            File.Delete(settingsPath);
            File.Delete(settingsPath + ".tmp");
        }
    }

    /// <summary>
    /// Drives the hidraw backend over a FIFO standing in for /dev/hidrawN: a
    /// report written through it must come back through poll and read intact,
    /// a read must give up when cancelled, and the feature ioctl must fail
    /// cleanly on something that is not a HID device. That exercises the libc
    /// binding, the pollfd layout and the shutdown path without a board.
    /// </summary>
    private static async Task LinuxTransportChecks()
    {
        Check($"enumeration runs ({HidDevice.Enumerate().Count} HID interfaces visible)", true);

        var fifo = Path.Combine(Path.GetTempPath(), $"usbsmarthubd-fifo-{Environment.ProcessId}");
        try
        {
            using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", fifo))
            {
                await mkfifo.WaitForExitAsync();
            }

            var info = new HidDeviceInfo(fifo, Protocol.UsbVendorId, Protocol.UsbProductId,
                                         Protocol.HidUsagePage, Protocol.HidUsage,
                                         "FIFO", "loopback", null, 64, 64, 64);

            using var device = HidDevice.Open(info);

            var report = Protocol.BuildCommand(HubCommand.SetChannel, 3, 1);
            device.Write(report);

            var buffer = new byte[64];
            using var timeout = new System.Threading.CancellationTokenSource(2000);
            var read = await device.ReadAsync(buffer, timeout.Token);
            Check("a report goes out through write and back through poll and read",
                  read == 64 && buffer.SequenceEqual(report));

            using var quick = new System.Threading.CancellationTokenSource(300);
            var started = Environment.TickCount64;
            var none = await device.ReadAsync(buffer, quick.Token);
            var waited = Environment.TickCount64 - started;
            Check($"an idle read gives up when cancelled ({waited} ms)", none == 0 && waited < 1500);

            Check("the feature ioctl fails cleanly on a non-HID file", device.GetFeature(Protocol.ReportIdInfo) is null);
        }
        catch (Exception ex)
        {
            Check("the hidraw backend works over a FIFO: " + ex.Message, false);
        }
        finally
        {
            File.Delete(fifo);
        }
    }

    private static string? FindBuiltImage()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "firmware", "build", "usbSmartHub.bin");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static byte[] Flip(byte[] bytes, int at)
    {
        var copy = (byte[])bytes.Clone();
        copy[at] ^= 0x01;
        return copy;
    }

    private static void Rejects(string name, byte[] bytes, string expected)
    {
        try
        {
            FirmwareImage.Parse(bytes);
            Check(name + " (it was accepted)", false);
        }
        catch (BootloaderException ex)
        {
            Check(name, ex.Message.Contains(expected, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void Check(string name, bool ok)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine("  ok    " + name);
        }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name);
        }
    }

    /// <summary>Progress&lt;T&gt; posts to the thread pool; tests want the calls in order.</summary>
    private sealed class SyncProgress(Action<FirmwareUpdateProgress> report) : IProgress<FirmwareUpdateProgress>
    {
        public void Report(FirmwareUpdateProgress value) => report(value);
    }
}
