namespace Aircurve.Core.Devices;

/// <summary>A USB HID device found on this PC, not yet opened.</summary>
public sealed record HidCandidate(
    string Path, int VendorId, int ProductId, string Product,
    int MaxOutputLength, int MaxInputLength, int MaxFeatureLength, IReadOnlyList<byte> ReportIds);

/// <summary>An open HID device. Every buffer starts with the report id.</summary>
public interface IHidDevice : IDisposable
{
    /// <summary>Sends an output report. Short reports are padded with zeros.</summary>
    void Write(ReadOnlySpan<byte> report);
    /// <summary>Asks the device for an input report right now.</summary>
    byte[] GetInputReport(byte reportId);
    byte[] GetFeature(byte reportId, int length);
    void SetFeature(ReadOnlySpan<byte> report);
    /// <summary>Sends an output report over the control pipe instead of the device's usual one.</summary>
    void WriteControl(ReadOnlySpan<byte> report) => Write(report);
}

public interface IHidBus
{
    /// <summary>Devices from one vendor. An empty product list means every product.</summary>
    IReadOnlyList<HidCandidate> Find(int vendorId, IReadOnlyCollection<int> productIds);
    IHidDevice Open(HidCandidate candidate);
}

/// <summary>Used where USB access isn't available (other operating systems, simulation).</summary>
public sealed class NoHidBus : IHidBus
{
    public IReadOnlyList<HidCandidate> Find(int vendorId, IReadOnlyCollection<int> productIds) => [];
    public IHidDevice Open(HidCandidate candidate) => throw new NotSupportedException();
}
