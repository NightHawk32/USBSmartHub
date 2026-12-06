using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace UsbSmartHub.Core;

/// <summary>
/// A HID device opened through the Linux <c>hidraw</c> driver.
///
/// Enumeration reads sysfs, so it needs no permissions at all. Opening the
/// <c>/dev/hidrawN</c> node does: by default only root may, and a udev rule
/// (<c>packaging/linux/70-usbsmarthub.rules</c>) grants it to the logged in
/// user and to the <c>plugdev</c> group.
///
/// Reads poll with a short timeout rather than blocking, so a read loop notices
/// cancellation and unplugging within a tenth of a second, and the descriptor
/// is reference counted through a <see cref="SafeFileHandle"/>, so closing it
/// while a read is in flight cannot leave that read on a recycled descriptor.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxHidDevice : HidDevice
{
    private const string SysClass = "/sys/class/hidraw";

    /// <summary>Every report on this hub is one ID byte and 63 payload bytes.</summary>
    private const int ReportLength = Protocol.ReportTotalSize;

    private readonly SafeFileHandle _handle;
    private bool _disposed;

    private LinuxHidDevice(HidDeviceInfo info, SafeFileHandle handle)
        : base(info)
    {
        _handle = handle;
    }

    public static new LinuxHidDevice Open(HidDeviceInfo info)
    {
        Libc.EnsureResolver();

        var fd = Libc.open(info.Path, Libc.O_RDWR | Libc.O_CLOEXEC);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            var hint = errno == Libc.EACCES
                ? " Permission denied: install the udev rule from packaging/linux/70-usbsmarthub.rules and replug the hub."
                : string.Empty;
            throw new IOException($"Could not open {info.Path} (errno {errno}).{hint}");
        }

        return new LinuxHidDevice(info, new SafeFileHandle((IntPtr)fd, ownsHandle: true));
    }

    public override Task<int> ReadAsync(byte[] buffer, CancellationToken cancellationToken) =>
        Task.Run(() => Read(buffer, cancellationToken), CancellationToken.None);

    private int Read(byte[] buffer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !_disposed)
        {
            var result = WithFd(fd =>
            {
                var pfd = new Libc.PollFd { fd = fd, events = Libc.POLLIN };
                var ready = Libc.poll(ref pfd, 1, 100);

                if (ready < 0)
                {
                    return Marshal.GetLastPInvokeError() == Libc.EINTR ? -2 : 0;
                }

                if (ready == 0)
                {
                    return -2; // timeout, go round again
                }

                if ((pfd.revents & (Libc.POLLERR | Libc.POLLHUP | Libc.POLLNVAL)) != 0)
                {
                    return 0; // unplugged
                }

                var n = (int)Libc.read(fd, buffer, Math.Min(buffer.Length, ReportLength));
                return n > 0 ? n : 0;
            });

            if (result != -2)
            {
                return result;
            }
        }

        return 0;
    }

    public override void Write(byte[] report)
    {
        if (report.Length != ReportLength)
        {
            var padded = new byte[ReportLength];
            Array.Copy(report, padded, Math.Min(report.Length, padded.Length));
            report = padded;
        }

        var written = WithFd(fd => (int)Libc.write(fd, report, report.Length));
        if (written != report.Length)
        {
            throw new IOException($"Write to {Info.Path} failed (errno {Marshal.GetLastPInvokeError()}).");
        }
    }

    public override byte[]? GetFeature(byte reportId)
    {
        var buffer = new byte[ReportLength];
        buffer[0] = reportId;

        var n = WithFd(fd => Libc.ioctl(fd, Libc.HidIocGFeature(buffer.Length), buffer));
        return n > 0 ? buffer : null;
    }

    public override void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle.Dispose();
    }

    /// <summary>
    /// Runs one system call with the descriptor held open. Returns 0, which
    /// every caller reads as "gone", once the handle has been disposed.
    /// </summary>
    private int WithFd(Func<int, int> call)
    {
        var added = false;
        try
        {
            _handle.DangerousAddRef(ref added);
            return call((int)_handle.DangerousGetHandle());
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
        finally
        {
            if (added)
            {
                _handle.DangerousRelease();
            }
        }
    }

    // ------------------------------------------------------------------
    // Enumeration, from sysfs
    // ------------------------------------------------------------------

    public static new IReadOnlyList<HidDeviceInfo> Enumerate(
        ushort? vendorId, ushort? productId, ushort? usagePage, ushort? usage)
    {
        var results = new List<HidDeviceInfo>();

        if (!Directory.Exists(SysClass))
        {
            return results;
        }

        foreach (var node in Directory.EnumerateFileSystemEntries(SysClass, "hidraw*"))
        {
            try
            {
                var info = Query(node);
                if (info is null) continue;
                if (vendorId.HasValue && info.VendorId != vendorId.Value) continue;
                if (productId.HasValue && info.ProductId != productId.Value) continue;
                if (usagePage.HasValue && info.UsagePage != usagePage.Value) continue;
                if (usage.HasValue && info.Usage != usage.Value) continue;

                results.Add(info);
            }
            catch (Exception)
            {
                // A node vanishing mid scan is a hot plug race, not an error.
            }
        }

        return results;
    }

    private static HidDeviceInfo? Query(string node)
    {
        var name = Path.GetFileName(node);
        var hidDir = Path.Combine(node, "device");

        var uevent = ReadUevent(Path.Combine(hidDir, "uevent"));
        if (!uevent.TryGetValue("HID_ID", out var hidId))
        {
            return null;
        }

        // HID_ID=0003:00001209:00005B01, bus type, vendor, product.
        var parts = hidId.Split(':');
        if (parts.Length != 3 ||
            !uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var vid) ||
            !uint.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid))
        {
            return null;
        }

        var (page, use) = TopLevelUsage(Path.Combine(hidDir, "report_descriptor"));

        // The USB device two levels above the HID device carries the string
        // descriptors exactly as the firmware sent them; HID_NAME glues the
        // manufacturer and product together.
        var usbDir = UsbDeviceDirectory(node);
        var product = ReadText(usbDir, "product") ?? uevent.GetValueOrDefault("HID_NAME");
        var manufacturer = ReadText(usbDir, "manufacturer");
        var serial = ReadText(usbDir, "serial") ?? NullIfEmpty(uevent.GetValueOrDefault("HID_UNIQ"));

        return new HidDeviceInfo(
            "/dev/" + name,
            (ushort)vid,
            (ushort)pid,
            page,
            use,
            serial,
            product,
            manufacturer,
            ReportLength,
            ReportLength,
            ReportLength);
    }

    /// <summary>
    /// /sys/class/hidraw/hidrawN links to .../&lt;usb device&gt;/&lt;interface&gt;/&lt;hid device&gt;/hidraw/hidrawN.
    /// The class directory is not itself a link, so resolving one level and
    /// walking up by name is exact.
    /// </summary>
    private static string? UsbDeviceDirectory(string node)
    {
        var target = new DirectoryInfo(node).ResolveLinkTarget(returnFinalTarget: true);
        if (target is null)
        {
            return null;
        }

        // hidrawN -> hidraw -> hid device -> interface -> usb device
        var dir = new DirectoryInfo(target.FullName);
        for (var i = 0; i < 4 && dir is not null; i++)
        {
            dir = dir.Parent;
        }

        return dir?.FullName;
    }

    private static Dictionary<string, string> ReadUevent(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(path))
        {
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                values[line[..eq]] = line[(eq + 1)..];
            }
        }

        return values;
    }

    private static string? ReadText(string? dir, string file)
    {
        if (dir is null)
        {
            return null;
        }

        try
        {
            var path = Path.Combine(dir, file);
            return File.Exists(path) ? NullIfEmpty(File.ReadAllText(path).Trim()) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// The usage page and usage of the first top level collection, walking the
    /// report descriptor's short items. That is what Windows reports as the
    /// interface's caps, and what tells the hub's vendor interface apart.
    /// </summary>
    internal static (ushort Page, ushort Usage) TopLevelUsage(string path)
    {
        byte[] d;
        try
        {
            d = File.ReadAllBytes(path);
        }
        catch (Exception)
        {
            return (0, 0);
        }

        return TopLevelUsage(d);
    }

    internal static (ushort Page, ushort Usage) TopLevelUsage(ReadOnlySpan<byte> d)
    {
        ushort page = 0, use = 0;
        var haveUsage = false;

        for (var i = 0; i < d.Length;)
        {
            var prefix = d[i];

            if (prefix == 0xFE)
            {
                // Long item: size byte, tag byte, data. Never used for usages.
                if (i + 1 >= d.Length) break;
                i += 3 + d[i + 1];
                continue;
            }

            var size = (prefix & 0x03) == 3 ? 4 : prefix & 0x03;
            var type = (prefix >> 2) & 0x03;
            var tag = prefix >> 4;

            if (i + 1 + size > d.Length) break;

            uint value = 0;
            for (var b = 0; b < size; b++)
            {
                value |= (uint)d[i + 1 + b] << (8 * b);
            }

            if (type == 1 && tag == 0x0)
            {
                page = (ushort)value; // Usage Page (global)
            }
            else if (type == 2 && tag == 0x0 && !haveUsage)
            {
                // A four byte usage carries its own page in the high half.
                if (size == 4)
                {
                    page = (ushort)(value >> 16);
                }

                use = (ushort)value;
                haveUsage = true;
            }
            else if (type == 0 && tag == 0xA)
            {
                break; // the first Collection: its usage is now known
            }

            i += 1 + size;
        }

        return (page, use);
    }

    // ------------------------------------------------------------------
    // libc
    // ------------------------------------------------------------------

    private static class Libc
    {
        public const int O_RDWR = 0x2;
        public const int O_CLOEXEC = 0x80000;

        public const short POLLIN = 0x001;
        public const short POLLERR = 0x008;
        public const short POLLHUP = 0x010;
        public const short POLLNVAL = 0x020;

        public const int EINTR = 4;
        public const int EACCES = 13;

        [StructLayout(LayoutKind.Sequential)]
        public struct PollFd
        {
            public int fd;
            public short events;
            public short revents;
        }

        /// <summary>
        /// HIDIOCGFEATURE(len): _IOC(_IOC_READ | _IOC_WRITE, 'H', 0x07, len),
        /// laid out the same on x86-64 and arm64.
        /// </summary>
        public static nuint HidIocGFeature(int length) =>
            (nuint)((3u << 30) | ((uint)length << 16) | ((uint)'H' << 8) | 0x07u);

        /// <summary>Forces the static constructor, which installs the resolver.</summary>
        public static void EnsureResolver()
        {
        }

        static Libc()
        {
            // "libc" alone resolves to the libc.so linker script on systems with
            // development headers installed, which dlopen cannot load.
            NativeLibrary.SetDllImportResolver(typeof(Libc).Assembly, Resolve);
        }

        private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
        {
            if (name != "libc")
            {
                return IntPtr.Zero;
            }

            return NativeLibrary.TryLoad("libc.so.6", out var handle) ? handle : IntPtr.Zero;
        }

        [DllImport("libc", SetLastError = true)]
        public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", SetLastError = true)]
        public static extern nint read(int fd, byte[] buffer, nint count);

        [DllImport("libc", SetLastError = true)]
        public static extern nint write(int fd, byte[] buffer, nint count);

        [DllImport("libc", SetLastError = true)]
        public static extern int poll(ref PollFd fds, nuint nfds, int timeout);

        [DllImport("libc", SetLastError = true)]
        public static extern int ioctl(int fd, nuint request, byte[] argument);
    }
}
