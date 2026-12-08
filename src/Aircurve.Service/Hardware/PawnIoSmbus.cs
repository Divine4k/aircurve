using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Aircurve.Core.Devices;
using Microsoft.Win32.SafeHandles;

namespace Aircurve.Service.Hardware;

/// <summary>
/// The Intel motherboard memory bus, reached through the PawnIO driver that Aircurve already
/// installs for fan control. The small signed program PawnIO runs for this ("SmbusI801") ships
/// inside LibreHardwareMonitor, so nothing extra is downloaded.
/// </summary>
public sealed class PawnIoSmbus : ISmbus, IDisposable
{
    private const uint DeviceType = 41394u << 16, LoadBinary = DeviceType | (0x821 << 2), ExecuteFn = DeviceType | (0x841 << 2);
    private const int FunctionNameLength = 32;
    private const long Read = 1, Write = 0, ByteData = 2, WordData = 3, BlockData = 5;
    private const int ErrorNotSupported = 50;

    private readonly object _gate = new();
    // Monitoring tools share this named lock so only one of them talks on the memory bus at a time.
    private readonly Mutex _busLock = new(false, @"Global\Access_SMBUS.HTP.Method");
    private SafeFileHandle? _handle;
    private bool _tried;
    private string? _unavailable = "Not opened yet.";

    public string? Unavailable
    {
        get { lock (_gate) { Open(); return _unavailable; } }
    }

    private void Open()
    {
        if (_tried) return;
        _tried = true;
        if (!OperatingSystem.IsWindows()) { _unavailable = "Only on Windows."; return; }
        var handle = CreateFile(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) { _unavailable = "The PawnIO driver isn't running."; return; }
        byte[] module;
        try
        {
            using var stream = typeof(LibreHardwareMonitor.Hardware.Computer).Assembly
                .GetManifestResourceStream("LibreHardwareMonitor.Resources.PawnIo.SmbusI801.bin");
            if (stream == null) { handle.Dispose(); _unavailable = "The memory-bus module is missing from this build."; return; }
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            module = memory.ToArray();
        }
        catch (Exception e) { handle.Dispose(); _unavailable = e.Message; return; }
        if (!DeviceIoControl(handle, LoadBinary, module, (uint)module.Length, null, 0, out _, IntPtr.Zero))
        {
            // The module refuses to load on boards without an Intel memory-bus controller.
            handle.Dispose();
            _unavailable = "This board's memory-bus controller isn't supported (only Intel chipsets are).";
            return;
        }
        _handle = handle;
        _unavailable = null;
    }

    public IDisposable Hold()
    {
        bool taken;
        try { taken = _busLock.WaitOne(1000); }
        catch (AbandonedMutexException) { taken = true; }
        if (!taken) throw new IOException("another program is holding the memory bus");
        return new Release(_busLock);
    }

    private sealed class Release(Mutex mutex) : IDisposable
    {
        public void Dispose() => mutex.ReleaseMutex();
    }

    private long[] Transfer(long[] input, int outCells)
    {
        lock (_gate)
        {
            Open();
            if (_handle == null) throw new IOException(_unavailable);
            try { return Execute(input, outCells); }
            catch (NotSupportedException) { throw; }
            catch (IOException) when (input.Length < 9)
            {
                // Some versions of the module want the full-size request for every kind of transfer.
                var padded = new long[9];
                input.CopyTo(padded, 0);
                return Execute(padded, 5);
            }
        }
    }

    private long[] Execute(long[] input, int outCells)
    {
        var request = new byte[FunctionNameLength + input.Length * sizeof(long)];
        Encoding.ASCII.GetBytes("ioctl_smbus_xfer").CopyTo(request, 0);
        Buffer.BlockCopy(input, 0, request, FunctionNameLength, input.Length * sizeof(long));
        var reply = new byte[Math.Max(1, outCells) * sizeof(long)];
        if (!DeviceIoControl(_handle!, ExecuteFn, request, (uint)request.Length, reply, (uint)(outCells * sizeof(long)), out _, IntPtr.Zero))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotSupported) throw new NotSupportedException("this kind of transfer isn't supported");
            throw new IOException(new Win32Exception(error).Message);
        }
        var cells = new long[Math.Max(1, outCells)];
        Buffer.BlockCopy(reply, 0, cells, 0, reply.Length);
        return cells;
    }

    public byte ReadByteData(byte address, byte command) => (byte)Transfer([address, Read, command, ByteData], 1)[0];
    public void WriteByteData(byte address, byte command, byte value) => Transfer([address, Write, command, ByteData, value], 0);
    public void WriteWordData(byte address, byte command, ushort value) => Transfer([address, Write, command, WordData, value], 0);

    public void WriteBlockData(byte address, byte command, ReadOnlySpan<byte> data)
    {
        if (data.Length is < 1 or > 32) throw new ArgumentException("a block is 1 to 32 bytes");
        // After the four parameters come five cells holding the length byte and the data, packed byte by byte.
        var packed = new byte[5 * sizeof(long)];
        packed[0] = (byte)data.Length;
        data.CopyTo(packed.AsSpan(1));
        var input = new long[9];
        input[0] = address; input[1] = Write; input[2] = command; input[3] = BlockData;
        Buffer.BlockCopy(packed, 0, input, 4 * sizeof(long), packed.Length);
        Transfer(input, 0);
    }

    public void Dispose()
    {
        lock (_gate) { _handle?.Dispose(); _handle = null; }
        _busLock.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, uint inputSize, byte[]? output, uint outputSize, out uint returned, IntPtr overlapped);
}
