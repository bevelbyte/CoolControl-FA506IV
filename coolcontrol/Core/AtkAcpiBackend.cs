// ATKACPI backend — lifted from the legacy pre-rewrite monolith (Atk,
// lines 72-142) after it was verified on this board.
// Same wire format as G-Helper: \\.\ATKACPI, IOCTL 0x0022240C,
// DSTS=0x53545344 / DEVS=0x53564544. Verified on FA506IV.320: works
// without elevation. Stale-handle reopen-once retry survives sleep/resume.
using System.Runtime.InteropServices;

namespace CoolControl.Core;

/// <summary>Fan read with provenance: raw EC count, scaled RPM, validity.</summary>
public sealed record FanReading(int RawCount, int Rpm, bool Valid);

public sealed class AtkAcpiBackend : IAsusBackend, IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, ref uint ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    private const uint Ctl = 0x0022240C;
    private const uint MethodDsts = 0x53545344;
    private const uint MethodDevs = 0x53564544;

    private IntPtr _h = (IntPtr)(-1);
    private bool _disposed;
    private readonly object _ioGate = new();

    public bool Open()
    {
        if (_h != (IntPtr)(-1) && _h != IntPtr.Zero) return true;
        _h = CreateFile("\\\\.\\ATKACPI", 0xC0000000u, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        return _h != (IntPtr)(-1) && _h != IntPtr.Zero;
    }

    public void Close()
    {
        if (_h != (IntPtr)(-1) && _h != IntPtr.Zero) { CloseHandle(_h); _h = (IntPtr)(-1); }
    }

    private byte[]? Call(uint method, byte[] args, int outLen)
    {
        lock (_ioGate)
        {
            return CallLocked(method, args, outLen);
        }
    }

    private byte[]? CallLocked(uint method, byte[] args, int outLen)
    {
        if (!Open()) return null;
        byte[] buf = new byte[8 + args.Length];
        BitConverter.GetBytes(method).CopyTo(buf, 0);
        BitConverter.GetBytes(args.Length).CopyTo(buf, 4);
        Array.Copy(args, 0, buf, 8, args.Length);
        byte[] ob = new byte[outLen];
        uint ret = 0;
        if (!DeviceIoControl(_h, Ctl, buf, (uint)buf.Length, ob, (uint)ob.Length, ref ret, IntPtr.Zero))
        {
            Close();
            if (!Open()) return null;
            if (!DeviceIoControl(_h, Ctl, buf, (uint)buf.Length, ob, (uint)ob.Length, ref ret, IntPtr.Zero)) return null;
        }
        return ob;
    }

    public int DevGetRaw(uint id)
    {
        byte[] a = new byte[8];
        BitConverter.GetBytes(id).CopyTo(a, 0);
        byte[]? o = Call(MethodDsts, a, 16);
        if (o == null) return -1;
        return BitConverter.ToInt32(o, 0);
    }

    public int DevSet(uint id, uint value)
    {
        byte[] a = new byte[8];
        BitConverter.GetBytes(id).CopyTo(a, 0);
        BitConverter.GetBytes(value).CopyTo(a, 4);
        byte[]? o = Call(MethodDevs, a, 16);
        if (o == null) return -1;
        return BitConverter.ToInt32(o, 0);
    }

    /// <summary>DEVS with a variable-length argument block (device id + raw
    /// bytes), the form the TUF keyboard RGB call needs. Same wire format as
    /// G-Helper's DeviceSet(uint, byte[]).</summary>
    public int DevSetBytes(uint id, byte[] args)
    {
        byte[] a = new byte[4 + args.Length];
        BitConverter.GetBytes(id).CopyTo(a, 0);
        args.CopyTo(a, 4);
        byte[]? o = Call(MethodDevs, a, 16);
        if (o == null) return -1;
        return BitConverter.ToInt32(o, 0);
    }

    public int FanRpm(uint id)
    {
        return FanReading(id).Rpm;
    }

    /// <summary>
    /// Fan read with provenance. Matches the verified probes
    /// (ScanProbe: (head & 0x10000)==0 invalid, value = head-0x10000)
    /// plus G-Helper's garbage cap (count > 120 invalid).
    /// EC reports hundreds of RPM on this firmware.
    /// </summary>
    public FanReading FanReading(uint id)
    {
        int raw = DevGetRaw(id);
        if (raw < 0) return new FanReading(-1, -1, false);
        if ((raw & 0x10000) == 0) return new FanReading(raw & 0xFFFF, -1, false);
        int count = raw - 0x10000;
        if (count <= 0 || count > 120) return new FanReading(count, -1, false);
        return new FanReading(count, count * 100, true);
    }

    public bool Connected => Open();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }
}
