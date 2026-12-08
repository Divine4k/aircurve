using System.ComponentModel;
using System.Runtime.InteropServices;
using Aircurve.Core.Devices;
using HidSharp;
using Microsoft.Win32.SafeHandles;

namespace Aircurve.Service.Hardware;

/// <summary>
/// USB HID access on Windows. HidSharp finds the devices; reads and writes go straight to
/// Windows (hid.dll) because the Lian Li hub needs HidD_GetInputReport, which HidSharp lacks.
/// </summary>
public sealed class WindowsHidBus : IHidBus
{
    public IReadOnlyList<HidCandidate> Find(int vendorId, IReadOnlyCollection<int> productIds)
    {
        var found = new List<HidCandidate>();
        foreach (var d in DeviceList.Local.GetHidDevices(vendorId))
        {
            if (productIds.Count > 0 && !productIds.Contains(d.ProductID)) continue;
            int Safe(Func<int> f) { try { return f(); } catch { return 0; } }
            var ids = new List<byte>();
            try { ids.AddRange(d.GetReportDescriptor().Reports.Select(r => r.ReportID)); } catch { /* descriptor not readable */ }
            string name;
            try { name = d.GetProductName(); } catch { name = "USB device"; }
            found.Add(new HidCandidate(d.DevicePath, d.VendorID, d.ProductID, name,
                Safe(d.GetMaxOutputReportLength), Safe(d.GetMaxInputReportLength), Safe(d.GetMaxFeatureReportLength), ids));
        }
        return found;
    }

    public IHidDevice Open(HidCandidate c) => new WindowsHidDevice(c);
}

internal sealed class WindowsHidDevice : IHidDevice
{
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint ShareReadWrite = 0x3, OpenExisting = 3;
    private readonly SafeFileHandle _handle;
    private readonly int _outLength, _inLength;

    public WindowsHidDevice(HidCandidate c)
    {
        // Shared access, so LibreHardwareMonitor can keep reading the same device.
        _handle = CreateFile(c.Path, GenericRead | GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (_handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "could not open the USB device");
        _outLength = c.MaxOutputLength;
        _inLength = c.MaxInputLength > 0 ? c.MaxInputLength : 65;
    }

    public void Write(ReadOnlySpan<byte> report)
    {
        // Windows wants every output report to be the device's full report size.
        var buffer = new byte[Math.Max(report.Length, _outLength)];
        report.CopyTo(buffer);
        if (!WriteFile(_handle, buffer, (uint)buffer.Length, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "USB write failed");
    }

    public void WriteControl(ReadOnlySpan<byte> report)
    {
        var buffer = new byte[Math.Max(report.Length, _outLength)];
        report.CopyTo(buffer);
        if (!HidD_SetOutputReport(_handle, buffer, (uint)buffer.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "USB control write failed");
    }

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetOutputReport(SafeFileHandle handle, byte[] buffer, uint length);

    public byte[] GetInputReport(byte reportId)
    {
        var buffer = new byte[_inLength];
        buffer[0] = reportId;
        if (!HidD_GetInputReport(_handle, buffer, (uint)buffer.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "USB read failed");
        return buffer;
    }

    public byte[] GetFeature(byte reportId, int length)
    {
        var buffer = new byte[length];
        buffer[0] = reportId;
        if (!HidD_GetFeature(_handle, buffer, (uint)buffer.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "USB feature read failed");
        return buffer;
    }

    public void SetFeature(ReadOnlySpan<byte> report)
    {
        var buffer = report.ToArray();
        if (!HidD_SetFeature(_handle, buffer, (uint)buffer.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "USB feature write failed");
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, uint count, out uint written, IntPtr overlapped);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetInputReport(SafeFileHandle handle, byte[] buffer, uint length);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle handle, byte[] buffer, uint length);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] buffer, uint length);
}
