using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core;

/// <summary>
/// HID over Linux hidraw.
///
/// Enumeration reads sysfs: /sys/class/hidraw/hidrawN/device carries the HID
/// identity in its uevent file and the raw report descriptor, and the USB
/// device it hangs off carries the product and manufacturer strings. Nothing
/// is opened to enumerate, so listing devices needs no permissions at all;
/// opening one needs read and write access to /dev/hidrawN, which the udev
/// rule in linux/ grants.
///
/// I/O goes straight to libc: poll and read for input reports, write for
/// output reports, and the HIDIOCGFEATURE ioctl for feature reports. hidraw
/// puts the report ID in the first byte in both directions, exactly as Windows
/// does, so the layers above see no difference.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxHidDevice : HidDevice
{
    private const string SysClassHidraw = "/sys/class/hidraw";

    /// <summary>The longest a read waits before it looks at its cancellation token.</summary>
    private const int PollSliceMs = 100;

    private readonly int _fd;
    private int _activeOperations;
    private volatile bool _closing;
    private bool _disposed;

    private LinuxHidDevice(HidDeviceInfo info, int fd) : base(info)
    {
        _fd = fd;
    }

    public static LinuxHidDevice OpenPath(HidDeviceInfo info)
    {
        var fd = Libc.open(info.Path, Libc.O_RDWR | Libc.O_CLOEXEC);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            var hint = errno == Libc.EACCES
                ? " Permission denied: install linux/99-usbsmarthub.rules and replug, "
                  + "or add this user to the group the rule names."
                : string.Empty;

            throw new IOException($"Could not open {info.Path}: {Libc.Describe(errno)}.{hint}");
        }

        return new LinuxHidDevice(info, fd);
    }

    public override Task<int> ReadAsync(byte[] buffer, CancellationToken cancellationToken) =>
        Task.Run(() => Read(buffer, cancellationToken), CancellationToken.None);

    /// <summary>
    /// Waits for a report in short poll slices so that both cancellation and
    /// <see cref="Dispose"/> are noticed promptly. Returns 0 when the device
    /// went away, the read was cancelled, or the handle is being closed.
    /// </summary>
    private int Read(byte[] buffer, CancellationToken cancellationToken)
    {
        if (!Enter())
        {
            return 0;
        }

        try
        {
            var poll = new Libc.PollFd { fd = _fd, events = Libc.POLLIN };

            while (!_closing && !cancellationToken.IsCancellationRequested)
            {
                poll.revents = 0;
                var ready = Libc.poll(ref poll, 1, PollSliceMs);

                if (ready < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Libc.EINTR)
                    {
                        continue;
                    }
                    return 0;
                }

                if (ready == 0)
                {
                    continue;
                }

                if ((poll.revents & (Libc.POLLERR | Libc.POLLHUP | Libc.POLLNVAL)) != 0)
                {
                    return 0;   // unplugged
                }

                var read = Libc.read(_fd, buffer, buffer.Length);
                if (read < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Libc.EINTR)
                    {
                        continue;
                    }
                    return 0;   // ENODEV once the device is gone
                }

                return (int)read;
            }

            return 0;
        }
        finally
        {
            Exit();
        }
    }

    public override void Write(byte[] report)
    {
        report = FitOutputReport(report);

        if (!Enter())
        {
            throw new ObjectDisposedException(nameof(LinuxHidDevice));
        }

        try
        {
            var written = Libc.write(_fd, report, report.Length);
            if (written < 0)
            {
                throw new IOException(
                    $"Write to {Info.Path} failed: {Libc.Describe(Marshal.GetLastPInvokeError())}.");
            }
        }
        finally
        {
            Exit();
        }
    }

    public override byte[]? GetFeature(byte reportId)
    {
        var length = Info.FeatureReportLength;
        if (length <= 0 || !Enter())
        {
            return null;
        }

        try
        {
            var buffer = new byte[length];
            buffer[0] = reportId;

            return Libc.ioctl(_fd, Libc.HidIocGetFeature(length), buffer) < 0 ? null : buffer;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Closing a descriptor another thread is still polling would let the
    /// number be reused under it, so close waits for the in-flight calls,
    /// which notice <see cref="_closing"/> within one poll slice.
    /// </summary>
    public override void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _closing = true;

        var deadline = Environment.TickCount64 + (PollSliceMs * 10);
        while (Volatile.Read(ref _activeOperations) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }

        Libc.close(_fd);
    }

    private bool Enter()
    {
        Interlocked.Increment(ref _activeOperations);
        if (_closing)
        {
            Interlocked.Decrement(ref _activeOperations);
            return false;
        }
        return true;
    }

    private void Exit() => Interlocked.Decrement(ref _activeOperations);

    // ------------------------------------------------------------------
    // Enumeration
    // ------------------------------------------------------------------

    public static IReadOnlyList<HidDeviceInfo> EnumerateAll()
    {
        var results = new List<HidDeviceInfo>();

        if (!Directory.Exists(SysClassHidraw))
        {
            return results;
        }

        foreach (var node in Directory.EnumerateDirectories(SysClassHidraw).Order(StringComparer.Ordinal))
        {
            try
            {
                var info = Query(node);
                if (info is not null)
                {
                    results.Add(info);
                }
            }
            catch (Exception)
            {
                // A device unplugged mid-scan leaves dangling sysfs entries;
                // it will simply be missing from this scan.
            }
        }

        return results;
    }

    private static HidDeviceInfo? Query(string node)
    {
        var name = Path.GetFileName(node);
        var deviceDir = Path.Combine(node, "device");
        var uevent = ReadUevent(Path.Combine(deviceDir, "uevent"));

        // HID_ID=0003:00001209:00005B01, bus type then vendor then product.
        if (!uevent.TryGetValue("HID_ID", out var hidId))
        {
            return null;
        }

        var idParts = hidId.Split(':');
        if (idParts.Length != 3 ||
            !uint.TryParse(idParts[1], System.Globalization.NumberStyles.HexNumber, null, out var vid) ||
            !uint.TryParse(idParts[2], System.Globalization.NumberStyles.HexNumber, null, out var pid))
        {
            return null;
        }

        byte[] descriptor;
        try
        {
            descriptor = File.ReadAllBytes(Path.Combine(deviceDir, "report_descriptor"));
        }
        catch (Exception)
        {
            descriptor = [];
        }

        var parsed = HidReportDescriptor.Parse(descriptor);
        var usb = FindUsbDeviceDir(deviceDir);

        var serial = NonEmpty(uevent.GetValueOrDefault("HID_UNIQ"))
                     ?? ReadAttribute(usb, "serial");
        var product = ReadAttribute(usb, "product") ?? NonEmpty(uevent.GetValueOrDefault("HID_NAME"));
        var manufacturer = ReadAttribute(usb, "manufacturer");

        return new HidDeviceInfo(
            "/dev/" + name,
            (ushort)vid,
            (ushort)pid,
            parsed.UsagePage,
            parsed.Usage,
            serial,
            product,
            manufacturer,
            parsed.InputReportLength,
            parsed.OutputReportLength,
            parsed.FeatureReportLength);
    }

    private static Dictionary<string, string> ReadUevent(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var line in File.ReadAllLines(path))
        {
            var equals = line.IndexOf('=');
            if (equals > 0)
            {
                values[line[..equals]] = line[(equals + 1)..];
            }
        }

        return values;
    }

    /// <summary>
    /// Walks up from the HID device to the USB device it belongs to, the
    /// first ancestor carrying an idVendor attribute. Null for HID devices
    /// that are not on USB at all, such as Bluetooth or I2C ones.
    /// </summary>
    private static string? FindUsbDeviceDir(string hidDeviceLink)
    {
        string? dir;
        try
        {
            dir = new DirectoryInfo(hidDeviceLink).ResolveLinkTarget(returnFinalTarget: true)?.FullName
                  ?? hidDeviceLink;
        }
        catch (Exception)
        {
            return null;
        }

        for (var depth = 0; dir is not null && depth < 6; depth++)
        {
            if (File.Exists(Path.Combine(dir, "idVendor")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    private static string? ReadAttribute(string? dir, string name)
    {
        if (dir is null)
        {
            return null;
        }

        try
        {
            return NonEmpty(File.ReadAllText(Path.Combine(dir, name)).Trim());
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    // ------------------------------------------------------------------
    // libc
    // ------------------------------------------------------------------

    private static class Libc
    {
        public const int O_RDWR = 0x0002;
        public const int O_CLOEXEC = 0x80000;

        public const short POLLIN = 0x0001;
        public const short POLLERR = 0x0008;
        public const short POLLHUP = 0x0010;
        public const short POLLNVAL = 0x0020;

        public const int EINTR = 4;
        public const int EACCES = 13;

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd
        {
            public int fd;
            public short events;
            public short revents;
        }

        static Libc()
        {
            // "libc" alone is not a file name the loader can find on glibc
            // (libc.so is a linker script in the dev package), so point it at
            // the real library, falling back to whatever the system calls libc.
            NativeLibrary.SetDllImportResolver(typeof(Libc).Assembly, Resolve);
        }

        private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
        {
            if (name != "libc")
            {
                return IntPtr.Zero;
            }

            foreach (var candidate in new[] { "libc.so.6", "libc.so", "libc" })
            {
                if (NativeLibrary.TryLoad(candidate, out var handle))
                {
                    return handle;
                }
            }

            return IntPtr.Zero;
        }

        /// <summary>HIDIOCGFEATURE(len): _IOC(_IOC_READ | _IOC_WRITE, 'H', 0x07, len).</summary>
        public static nuint HidIocGetFeature(int length) =>
            (nuint)((3u << 30) | ((uint)length << 16) | ((uint)'H' << 8) | 0x07u);

        public static string Describe(int errno) => errno switch
        {
            2 => "no such device (ENOENT)",
            13 => "permission denied (EACCES)",
            16 => "device busy (EBUSY)",
            19 => "no such device (ENODEV)",
            _ => $"errno {errno}",
        };

        [DllImport("libc", SetLastError = true)]
        public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", SetLastError = true)]
        public static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        public static extern nint read(int fd, byte[] buffer, nint count);

        [DllImport("libc", SetLastError = true)]
        public static extern nint write(int fd, byte[] buffer, nint count);

        [DllImport("libc", SetLastError = true)]
        public static extern int poll(ref PollFd fds, nuint count, int timeoutMs);

        [DllImport("libc", SetLastError = true)]
        public static extern int ioctl(int fd, nuint request, byte[] buffer);
    }
}

/// <summary>
/// Just enough of a HID report descriptor parser to answer what Windows'
/// HidP_GetCaps answers: the top level usage page and usage, and the longest
/// input, output and feature report, report ID byte included.
/// </summary>
public readonly record struct HidReportDescriptor(
    ushort UsagePage,
    ushort Usage,
    int InputReportLength,
    int OutputReportLength,
    int FeatureReportLength)
{
    public static HidReportDescriptor Parse(ReadOnlySpan<byte> descriptor)
    {
        uint usagePage = 0, reportSize = 0, reportCount = 0, reportId = 0;
        ushort topPage = 0, topUsage = 0;
        uint? firstUsage = null;
        var seenCollection = false;
        var usesIds = false;
        var stack = new Stack<(uint Page, uint Size, uint Count, uint Id)>();

        // Bits per report ID, per kind: 0 input, 1 output, 2 feature.
        var bits = new Dictionary<uint, long>[] { new(), new(), new() };

        var i = 0;
        while (i < descriptor.Length)
        {
            var prefix = descriptor[i];

            if (prefix == 0xFE)
            {
                // Long item: prefix, data size, tag, data.
                if (i + 1 >= descriptor.Length)
                {
                    break;
                }
                i += 3 + descriptor[i + 1];
                continue;
            }

            var size = (prefix & 0x03) == 3 ? 4 : prefix & 0x03;
            var type = (prefix >> 2) & 0x03;
            var tag = prefix >> 4;

            if (i + 1 + size > descriptor.Length)
            {
                break;
            }

            uint value = 0;
            for (var b = 0; b < size; b++)
            {
                value |= (uint)descriptor[i + 1 + b] << (8 * b);
            }
            i += 1 + size;

            switch (type)
            {
                case 0: // main
                    switch (tag)
                    {
                        case 0x8: Add(0); break;    // input
                        case 0x9: Add(1); break;    // output
                        case 0xB: Add(2); break;    // feature
                        case 0xA:                   // collection
                            if (!seenCollection)
                            {
                                seenCollection = true;
                                topPage = (ushort)(firstUsage is > 0xFFFF ? firstUsage.Value >> 16 : usagePage);
                                topUsage = (ushort)(firstUsage ?? 0);
                            }
                            break;
                    }
                    firstUsage = null; // local items end at every main item
                    break;

                case 1: // global
                    switch (tag)
                    {
                        case 0x0: usagePage = value; break;
                        case 0x7: reportSize = value; break;
                        case 0x8: reportId = value; usesIds = true; break;
                        case 0x9: reportCount = value; break;
                        case 0xA: stack.Push((usagePage, reportSize, reportCount, reportId)); break;
                        case 0xB:
                            if (stack.Count > 0)
                            {
                                (usagePage, reportSize, reportCount, reportId) = stack.Pop();
                            }
                            break;
                    }
                    break;

                case 2: // local
                    if (tag == 0x0 && firstUsage is null)
                    {
                        firstUsage = size == 4 ? value : value & 0xFFFF;
                    }
                    break;
            }
        }

        int Longest(int kind)
        {
            if (bits[kind].Count == 0)
            {
                return 0;
            }
            var bytes = (int)((bits[kind].Values.Max() + 7) / 8);
            return bytes + (usesIds ? 1 : 0);
        }

        return new HidReportDescriptor(topPage, topUsage, Longest(0), Longest(1), Longest(2));

        void Add(int kind)
        {
            bits[kind][reportId] = bits[kind].GetValueOrDefault(reportId) + ((long)reportSize * reportCount);
        }
    }
}
