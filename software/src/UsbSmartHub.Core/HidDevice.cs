using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core;

/// <summary>What enumeration found out about a HID interface, before opening it.</summary>
public sealed record HidDeviceInfo(
    string Path,
    ushort VendorId,
    ushort ProductId,
    ushort UsagePage,
    ushort Usage,
    string? SerialNumber,
    string? Product,
    string? Manufacturer,
    int InputReportLength,
    int OutputReportLength,
    int FeatureReportLength);

/// <summary>
/// An open HID device, on whichever operating system this is.
///
/// Windows goes through the HID class driver (<c>hid.dll</c>), Linux through
/// the kernel's <c>hidraw</c> nodes. Both are written directly against the
/// operating system rather than through hidapi, so nothing has to be installed
/// next to the application. Everything above this class is the same code on
/// both.
///
/// Reports always carry their report ID as the first byte, in both directions,
/// which is how both operating systems present numbered reports.
/// </summary>
public abstract class HidDevice : IDisposable
{
    protected HidDevice(HidDeviceInfo info)
    {
        Info = info;
    }

    public HidDeviceInfo Info { get; }

    /// <summary>
    /// Reads one input report, including its leading report ID byte.
    /// Returns the number of bytes read, or 0 if the device went away or the
    /// read was cancelled.
    /// </summary>
    public abstract Task<int> ReadAsync(byte[] buffer, CancellationToken cancellationToken);

    /// <summary>
    /// Writes one output report. The buffer starts with the report ID and is
    /// padded to the output report length the device declared.
    /// </summary>
    public abstract void Write(byte[] report);

    /// <summary>
    /// Reads a feature report over the control pipe. The returned buffer
    /// includes the leading report ID. Null when the device refused.
    /// </summary>
    public abstract byte[]? GetFeature(byte reportId);

    public abstract void Dispose();

    /// <summary>Opens a device that <see cref="Enumerate"/> returned.</summary>
    public static HidDevice Open(HidDeviceInfo info)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsHidDevice.Open(info);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxHidDevice.Open(info);
        }

        throw new PlatformNotSupportedException("USB HID access is implemented for Windows and Linux.");
    }

    /// <summary>
    /// Enumerates every present HID interface, optionally filtered. Devices
    /// that cannot be queried are skipped rather than thrown on.
    /// </summary>
    public static IReadOnlyList<HidDeviceInfo> Enumerate(
        ushort? vendorId = null, ushort? productId = null,
        ushort? usagePage = null, ushort? usage = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsHidDevice.Enumerate(vendorId, productId, usagePage, usage);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxHidDevice.Enumerate(vendorId, productId, usagePage, usage);
        }

        return Array.Empty<HidDeviceInfo>();
    }
}
