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
/// An open HID device.
///
/// Two backends sit behind this, picked by the operating system: the Win32 HID
/// API on Windows, and hidraw on Linux. Both are written directly against the
/// platform rather than taken from a package, which keeps the solution free of
/// NuGet dependencies and its restore working offline.
///
/// Report buffers always start with the report ID byte, on both platforms, and
/// lengths include it.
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
    /// Writes one output report. The buffer must start with the report ID; it
    /// is padded to the output report length the device declared.
    /// </summary>
    public abstract void Write(byte[] report);

    /// <summary>
    /// Reads a feature report over the control pipe. The returned buffer
    /// includes the leading report ID, or is null if the request failed.
    /// </summary>
    public abstract byte[]? GetFeature(byte reportId);

    public abstract void Dispose();

    /// <summary>Opens the device at the given interface path.</summary>
    public static HidDevice Open(HidDeviceInfo info)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsHidDevice.OpenPath(info);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxHidDevice.OpenPath(info);
        }

        throw new PlatformNotSupportedException(
            "USB Smart Hub HID access is implemented for Windows and Linux.");
    }

    /// <summary>
    /// Enumerates every present HID interface, optionally filtered. Devices
    /// that cannot be queried are skipped rather than thrown on.
    /// </summary>
    public static IReadOnlyList<HidDeviceInfo> Enumerate(
        ushort? vendorId = null, ushort? productId = null,
        ushort? usagePage = null, ushort? usage = null)
    {
        IReadOnlyList<HidDeviceInfo> all;

        if (OperatingSystem.IsWindows())
        {
            all = WindowsHidDevice.EnumerateAll();
        }
        else if (OperatingSystem.IsLinux())
        {
            all = LinuxHidDevice.EnumerateAll();
        }
        else
        {
            return [];
        }

        var results = new List<HidDeviceInfo>();
        foreach (var info in all)
        {
            if (vendorId.HasValue && info.VendorId != vendorId.Value) continue;
            if (productId.HasValue && info.ProductId != productId.Value) continue;
            if (usagePage.HasValue && info.UsagePage != usagePage.Value) continue;
            if (usage.HasValue && info.Usage != usage.Value) continue;
            results.Add(info);
        }

        return results;
    }

    /// <summary>Pads or trims an output report to the length the device declared.</summary>
    protected byte[] FitOutputReport(byte[] report)
    {
        var length = Info.OutputReportLength;
        if (length <= 0 || report.Length == length)
        {
            return report;
        }

        var fitted = new byte[length];
        Array.Copy(report, fitted, Math.Min(report.Length, length));
        return fitted;
    }
}
