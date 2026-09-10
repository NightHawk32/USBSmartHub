using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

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
/// An open HID device. Reads are blocking and are expected to run on a
/// dedicated thread; the file handle is opened for overlapped I/O so
/// <see cref="FileStream"/> can service them asynchronously.
/// </summary>
public sealed class HidDevice : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private bool _disposed;

    public HidDeviceInfo Info { get; }

    private HidDevice(HidDeviceInfo info, SafeFileHandle handle)
    {
        Info = info;
        _handle = handle;

        // Deepen the driver's ring buffer: the hub pushes a report every 20 ms
        // and a busy UI thread should never cost us one.
        NativeMethods.HidD_SetNumInputBuffers(handle, 64);

        _stream = new FileStream(handle, FileAccess.ReadWrite, info.InputReportLength, isAsync: true);
    }

    /// <summary>Opens the device at the given interface path.</summary>
    public static HidDevice Open(HidDeviceInfo info)
    {
        var handle = NativeMethods.CreateFile(
            info.Path,
            NativeMethods.GENERIC_READ | NativeMethods.GENERIC_WRITE,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                $"Could not open HID device {info.Path}");
        }

        return new HidDevice(info, handle);
    }

    /// <summary>
    /// Reads one input report, including its leading report ID byte.
    /// Returns the number of bytes read, or 0 if the device went away.
    /// </summary>
    public async System.Threading.Tasks.Task<int> ReadAsync(
        byte[] buffer, System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            return await _stream.ReadAsync(buffer.AsMemory(0, Info.InputReportLength), cancellationToken)
                                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Writes one output report. The buffer must start with the report ID and
    /// be exactly the output report length the device declared.
    /// </summary>
    public void Write(byte[] report)
    {
        if (report.Length != Info.OutputReportLength)
        {
            var padded = new byte[Info.OutputReportLength];
            Array.Copy(report, padded, Math.Min(report.Length, padded.Length));
            report = padded;
        }

        _stream.Write(report, 0, report.Length);
        _stream.Flush();
    }

    /// <summary>
    /// Reads a feature report over the control pipe. The returned buffer
    /// includes the leading report ID.
    /// </summary>
    public byte[]? GetFeature(byte reportId)
    {
        if (Info.FeatureReportLength <= 0)
        {
            return null;
        }

        var buffer = new byte[Info.FeatureReportLength];
        buffer[0] = reportId;

        return NativeMethods.HidD_GetFeature(_handle, buffer, buffer.Length) ? buffer : null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
        _handle.Dispose();
    }

    /// <summary>
    /// Enumerates every present HID interface, optionally filtered.
    /// Devices that cannot be opened for query are skipped rather than thrown
    /// on: keyboards and mice are commonly held exclusively by the system.
    /// </summary>
    public static IReadOnlyList<HidDeviceInfo> Enumerate(
        ushort? vendorId = null, ushort? productId = null,
        ushort? usagePage = null, ushort? usage = null)
    {
        var results = new List<HidDeviceInfo>();

        NativeMethods.HidD_GetHidGuid(out var hidGuid);

        var deviceInfoSet = NativeMethods.SetupDiGetClassDevs(
            ref hidGuid, IntPtr.Zero, IntPtr.Zero,
            NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_DEVICEINTERFACE);

        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
        {
            return results;
        }

        try
        {
            var interfaceData = new NativeMethods.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<NativeMethods.SP_DEVICE_INTERFACE_DATA>(),
            };

            for (var index = 0; ; index++)
            {
                if (!NativeMethods.SetupDiEnumDeviceInterfaces(
                        deviceInfoSet, IntPtr.Zero, ref hidGuid, index, ref interfaceData))
                {
                    break;
                }

                var path = GetInterfacePath(deviceInfoSet, ref interfaceData);
                if (path is null)
                {
                    continue;
                }

                var info = Query(path);
                if (info is null)
                {
                    continue;
                }

                if (vendorId.HasValue && info.VendorId != vendorId.Value) continue;
                if (productId.HasValue && info.ProductId != productId.Value) continue;
                if (usagePage.HasValue && info.UsagePage != usagePage.Value) continue;
                if (usage.HasValue && info.Usage != usage.Value) continue;

                results.Add(info);
            }
        }
        finally
        {
            NativeMethods.SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return results;
    }

    private static string? GetInterfacePath(
        IntPtr deviceInfoSet, ref NativeMethods.SP_DEVICE_INTERFACE_DATA interfaceData)
    {
        NativeMethods.SetupDiGetDeviceInterfaceDetail(
            deviceInfoSet, ref interfaceData, IntPtr.Zero, 0, out var requiredSize, IntPtr.Zero);

        if (requiredSize <= 0)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(requiredSize);
        try
        {
            // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W: 4 byte int plus a
            // WCHAR, padded to the platform's pointer alignment.
            Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);

            if (!NativeMethods.SetupDiGetDeviceInterfaceDetail(
                    deviceInfoSet, ref interfaceData, buffer, requiredSize, out _, IntPtr.Zero))
            {
                return null;
            }

            return Marshal.PtrToStringUni(buffer + 4);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Opens a device just far enough to read its identity and report sizes.
    /// Opened with no access rights, which is what lets this succeed even for
    /// devices another process holds open exclusively.
    /// </summary>
    private static HidDeviceInfo? Query(string path)
    {
        using var handle = NativeMethods.CreateFile(
            path, 0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return null;
        }

        var attributes = new NativeMethods.HIDD_ATTRIBUTES
        {
            Size = Marshal.SizeOf<NativeMethods.HIDD_ATTRIBUTES>(),
        };

        if (!NativeMethods.HidD_GetAttributes(handle, ref attributes))
        {
            return null;
        }

        if (!NativeMethods.HidD_GetPreparsedData(handle, out var preparsed))
        {
            return null;
        }

        NativeMethods.HIDP_CAPS caps = default;
        try
        {
            caps.Reserved = new ushort[17];
            if (NativeMethods.HidP_GetCaps(preparsed, ref caps) != 0x00110000 /* HIDP_STATUS_SUCCESS */)
            {
                return null;
            }
        }
        finally
        {
            NativeMethods.HidD_FreePreparsedData(preparsed);
        }

        return new HidDeviceInfo(
            path,
            attributes.VendorID,
            attributes.ProductID,
            caps.UsagePage,
            caps.Usage,
            ReadString(handle, NativeMethods.HidD_GetSerialNumberString),
            ReadString(handle, NativeMethods.HidD_GetProductString),
            ReadString(handle, NativeMethods.HidD_GetManufacturerString),
            caps.InputReportByteLength,
            caps.OutputReportByteLength,
            caps.FeatureReportByteLength);
    }

    private delegate bool HidStringGetter(SafeFileHandle handle, byte[] buffer, int length);

    private static string? ReadString(SafeFileHandle handle, HidStringGetter getter)
    {
        var buffer = new byte[254];
        if (!getter(handle, buffer, buffer.Length))
        {
            return null;
        }

        var text = Encoding.Unicode.GetString(buffer);
        var end = text.IndexOf('\0');
        if (end >= 0)
        {
            text = text[..end];
        }

        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
