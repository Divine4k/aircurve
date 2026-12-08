using Microsoft.Win32;

namespace Aircurve.Service.Hardware;

public sealed record UsbEntry(string Id, string Name, string Driver, bool Connected);

/// <summary>
/// Reads Windows' own list of USB devices. Unlike the HID list it also shows devices that
/// are plugged in but use a different driver, which is why a hub can be "there" yet unusable.
/// </summary>
public static class UsbScan
{
    /// <summary>0CF2 is Lian Li's own id; 0416 is used by its newer controllers.</summary>
    public static readonly int[] LianLiVendors = [0x0CF2, 0x0416];

    public static IReadOnlyList<UsbEntry> Registry(IReadOnlyCollection<int> vendorIds)
    {
        var found = new List<UsbEntry>();
        if (!OperatingSystem.IsWindows()) return found;
        try
        {
            using var usb = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb == null) return found;
            foreach (var id in usb.GetSubKeyNames())
            {
                if (!vendorIds.Any(v => id.StartsWith($"VID_{v:X4}", StringComparison.OrdinalIgnoreCase))) continue;
                using var device = usb.OpenSubKey(id);
                if (device == null) continue;
                foreach (var instance in device.GetSubKeyNames())
                {
                    try
                    {
                        using var key = device.OpenSubKey(instance);
                        if (key == null) continue;
                        var name = (key.GetValue("FriendlyName") ?? key.GetValue("DeviceDesc"))?.ToString() ?? "";
                        // Names look like "@input.inf,%hid_device%;USB Input Device".
                        name = name[(name.LastIndexOf(';') + 1)..];
                        var driver = key.GetValue("Service")?.ToString() ?? "none";
                        // Windows keeps a volatile "Control" key only for devices present right now.
                        using var control = key.OpenSubKey("Control");
                        found.Add(new UsbEntry(id, name, driver, control != null));
                    }
                    catch { /* one unreadable entry shouldn't hide the rest */ }
                }
            }
        }
        catch { /* the registry list is a diagnostic extra */ }
        return found;
    }
}
