using System;
using System.Runtime.InteropServices;
using System.Text;

namespace LlanoCool.Sensors;

/// <summary>NVIDIA GPU via NVML (nvml.dll ships with the driver). Correct VRAM / power, unlike HWiNFO in Myth.Cool.</summary>
internal sealed class NvmlGpu
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total, Free, Used; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu, Memory; }

    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization util);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint mhz);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minMw, out uint maxMw);

    // nvmlClocksThrottleReason*: SwThermalSlowdown 0x20, HwThermalSlowdown 0x40, HwPowerBrakeSlowdown 0x80
    private const ulong ThermalReasons = 0x20 | 0x40 | 0x80;

    private IntPtr _device;
    public bool Available { get; }
    public string Name { get; } = "GPU";

    public NvmlGpu()
    {
        try
        {
            if (nvmlInit_v2() != 0) return;
            if (nvmlDeviceGetHandleByIndex_v2(0, out _device) != 0) return;
            var buf = new byte[96];
            if (nvmlDeviceGetName(_device, buf, (uint)buf.Length) == 0)
                Name = Encoding.ASCII.GetString(buf).TrimEnd('\0');
            Available = true;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public void Fill(SensorSnapshot s)
    {
        if (!Available) return;
        try
        {
            s.GpuName = Name;
            if (nvmlDeviceGetTemperature(_device, 0, out uint t) == 0) s.GpuTemp = t;
            if (nvmlDeviceGetPowerUsage(_device, out uint mw) == 0) s.GpuPower = mw / 1000.0;
            if (nvmlDeviceGetEnforcedPowerLimit(_device, out uint lim) == 0) s.GpuPowerLimit = lim / 1000.0;
            if (nvmlDeviceGetPowerManagementLimitConstraints(_device, out _, out uint max) == 0) s.GpuPowerMax = max / 1000.0;
            if (nvmlDeviceGetMemoryInfo(_device, out var m) == 0)
            {
                s.VramUsedMb = m.Used / 1048576.0;
                s.VramTotalMb = m.Total / 1048576.0;
            }
            if (nvmlDeviceGetUtilizationRates(_device, out var u) == 0) s.GpuLoad = u.Gpu;
            if (nvmlDeviceGetClockInfo(_device, 0 /* graphics */, out uint mhz) == 0) s.GpuClock = mhz;
            if (nvmlDeviceGetCurrentClocksThrottleReasons(_device, out ulong r) == 0) s.GpuThermalThrottle = (r & ThermalReasons) != 0;
        }
        catch (EntryPointNotFoundException) { }
    }
}
