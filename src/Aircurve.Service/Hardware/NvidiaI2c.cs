using System.Runtime.InteropServices;
using Aircurve.Core.Devices;

namespace Aircurve.Service.Hardware;

/// <summary>
/// The I2C line NVIDIA cards use for their lighting chips, reached through the NVIDIA driver
/// (nvapi64.dll, which is part of every GeForce driver install). No extra driver is needed.
/// </summary>
public sealed class NvidiaI2c : IGpuI2c
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr QueryInterfaceFn(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitializeFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EnumGpusFn([Out] IntPtr[] handles, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PciIdsFn(IntPtr gpu, out uint device, out uint subsystem, out uint revision, out uint extDevice);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int I2cFn(IntPtr gpu, ref I2cInfo info, ref uint unknown);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FullNameFn(IntPtr gpu, [Out] byte[] name);

    [StructLayout(LayoutKind.Sequential)]
    private struct I2cInfo
    {
        public uint Version;
        public uint DisplayMask;
        public byte IsDdcPort;
        public byte DeviceAddress;
        public IntPtr RegisterAddress;
        public uint RegisterAddressSize;
        public IntPtr Data;
        public uint Size;
        public uint Speed;
        public uint SpeedKhz;
        public byte PortId;
        public uint IsPortIdSet;
    }

    private readonly object _gate = new();
    private bool _loaded;
    private EnumGpusFn? _enum;
    private PciIdsFn? _pci;
    private I2cFn? _write, _read;
    private FullNameFn? _name;

    private bool Load()
    {
        if (_loaded) return _write != null;
        _loaded = true;
        if (!OperatingSystem.IsWindows() || !NativeLibrary.TryLoad("nvapi64.dll", out var lib)) return false;
        if (!NativeLibrary.TryGetExport(lib, "nvapi_QueryInterface", out var qi)) return false;
        var query = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(qi);
        T? Get<T>(uint id) where T : Delegate
        {
            var p = query(id);
            return p == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(p);
        }
        var init = Get<InitializeFn>(0x0150E828);
        if (init == null || init() != 0) return false;
        _enum = Get<EnumGpusFn>(0xE5AC921F);
        _pci = Get<PciIdsFn>(0x2DDFB66E);
        _name = Get<FullNameFn>(0xCEEE8E9F);
        _read = Get<I2cFn>(0x4D7B0709);
        _write = Get<I2cFn>(0x283AC65A);
        if (_enum == null || _pci == null || _read == null || _write == null) { _write = null; return false; }
        return true;
    }

    public IReadOnlyList<II2cBus> Buses()
    {
        lock (_gate)
        {
            var found = new List<II2cBus>();
            if (!Load()) return found;
            var handles = new IntPtr[64];
            if (_enum!(handles, out var count) != 0) return found;
            for (var i = 0; i < Math.Min(count, 64u); i++)
            {
                if (_pci!(handles[i], out var device, out var subsystem, out _, out _) != 0) continue;
                var name = "NVIDIA graphics card";
                var buffer = new byte[64];
                if (_name != null && _name(handles[i], buffer) == 0)
                {
                    var end = Array.IndexOf(buffer, (byte)0);
                    name = System.Text.Encoding.ASCII.GetString(buffer, 0, end < 0 ? buffer.Length : end);
                }
                found.Add(new Bus(this, handles[i], name, device, subsystem));
            }
            return found;
        }
    }

    private void Transfer(IntPtr gpu, byte address, byte register, byte[] data, bool write)
    {
        lock (_gate)
        {
            var reg = Marshal.AllocHGlobal(1);
            var buf = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.WriteByte(reg, register);
                Marshal.Copy(data, 0, buf, data.Length);
                var info = new I2cInfo
                {
                    // Struct size in the low word, struct version 3 in the high word.
                    Version = (uint)Marshal.SizeOf<I2cInfo>() | (3u << 16),
                    DeviceAddress = (byte)(address << 1),
                    RegisterAddress = reg,
                    RegisterAddressSize = 1,
                    Data = buf,
                    Size = (uint)data.Length,
                    Speed = 0xFFFF,
                    // Port 1 is where card makers attach their lighting chips.
                    PortId = 1,
                    IsPortIdSet = 1,
                };
                uint unknown = 0;
                var status = write ? _write!(gpu, ref info, ref unknown) : _read!(gpu, ref info, ref unknown);
                if (status != 0) throw new IOException($"the NVIDIA driver answered {status}");
                if (!write) Marshal.Copy(buf, data, 0, data.Length);
            }
            finally
            {
                Marshal.FreeHGlobal(reg);
                Marshal.FreeHGlobal(buf);
            }
        }
    }

    private sealed class Bus(NvidiaI2c owner, IntPtr gpu, string name, uint device, uint subsystem) : II2cBus
    {
        public string Name => name;
        public uint DeviceId => device;
        public uint SubsystemId => subsystem;
        public byte ReadByte(byte address, byte register)
        {
            var data = new byte[1];
            owner.Transfer(gpu, address, register, data, write: false);
            return data[0];
        }
        public void WriteByte(byte address, byte register, byte value) => owner.Transfer(gpu, address, register, [value], write: true);
    }
}
