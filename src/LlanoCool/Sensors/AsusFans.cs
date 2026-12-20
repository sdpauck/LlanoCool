using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LlanoCool.Sensors;

/// <summary>
/// ASUS laptop fan speeds via the ATKACPI driver (same interface Armoury Crate / G-Helper use), read-only DSTS calls.
/// Works without admin rights. Values come in units of 100 RPM.
/// </summary>
internal sealed class AsusFans : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);

    private const uint IoctlAcpi = 0x0022240C;
    private const uint DSTS = 0x53545344;
    private const uint CpuFan = 0x00110013, GpuFan = 0x00110014;

    private readonly SafeFileHandle? _h;
    public bool Available => _h is { IsInvalid: false };

    public AsusFans()
    {
        var h = CreateFileW(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) h.Dispose(); else _h = h;
    }

    private int? Get(uint device)
    {
        if (!Available) return null;
        var inBuf = new byte[16];
        BitConverter.GetBytes(DSTS).CopyTo(inBuf, 0);
        BitConverter.GetBytes(8u).CopyTo(inBuf, 4);
        BitConverter.GetBytes(device).CopyTo(inBuf, 8);
        var outBuf = new byte[16];
        if (!DeviceIoControl(_h!, IoctlAcpi, inBuf, inBuf.Length, outBuf, outBuf.Length, out _, IntPtr.Zero)) return null;
        int v = BitConverter.ToInt32(outBuf, 0) - 0x10000;
        return v is >= 0 and < 200 ? v * 100 : null;
    }

    public void Fill(SensorSnapshot s)
    {
        s.LaptopCpuFanRpm = Get(CpuFan);
        s.LaptopGpuFanRpm = Get(GpuFan);
    }

    public void Dispose() => _h?.Dispose();
}
