using System;
using System.Linq;
using System.Runtime.InteropServices;

namespace LlanoCool.Sensors;

public sealed class SensorSnapshot
{
    public DateTime Time { get; set; } = DateTime.Now;

    public double? CpuTemp { get; set; }
    public double? CpuLoad { get; set; }
    public double? CpuPower { get; set; }
    public double? CpuClock { get; set; }
    /// <summary>ACPI passive cooling limit below 100% = platform is throttling the CPU.</summary>
    public bool CpuThrottle { get; set; }

    public string? GpuName { get; set; }
    public double? GpuTemp { get; set; }
    public double? GpuLoad { get; set; }
    public double? GpuPower { get; set; }
    /// <summary>Power limit currently enforced by the platform (ASUS mode + Dynamic Boost) and the hardware maximum, W.</summary>
    public double? GpuPowerLimit { get; set; }
    public double? GpuPowerMax { get; set; }
    public double? GpuClock { get; set; }
    public double? VramUsedMb { get; set; }
    public double? VramTotalMb { get; set; }
    public bool GpuThermalThrottle { get; set; }

    /// <summary>Laptop's own fans (ASUS ATKACPI), RPM.</summary>
    public int? LaptopCpuFanRpm { get; set; }
    public int? LaptopGpuFanRpm { get; set; }

    public double RamUsedMb { get; set; }
    public double RamTotalMb { get; set; }
}

/// <summary>Collects CPU (PDH: ACPI thermal zone, RAPL energy meter, utility), GPU (NVML) and RAM readings. No admin rights needed.</summary>
public sealed class SensorHub : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    private readonly PdhQuery _pdh = new();
    private readonly IntPtr _util, _perf, _freq, _power, _tz, _tzLow, _passive;
    private readonly NvmlGpu _gpu = new();
    private readonly AsusFans _fans = new();

    public SensorHub()
    {
        _util = _pdh.Add(@"\Processor Information(_Total)\% Processor Utility");
        _perf = _pdh.Add(@"\Processor Information(_Total)\% Processor Performance");
        _freq = _pdh.Add(@"\Processor Information(_Total)\Processor Frequency");
        _power = _pdh.Add(@"\Energy Meter(RAPL_Package0_PKG)\Power");
        _tz = _pdh.Add(@"\Thermal Zone Information(*)\High Precision Temperature");
        _tzLow = _pdh.Add(@"\Thermal Zone Information(*)\Temperature");
        _passive = _pdh.Add(@"\Thermal Zone Information(*)\% Passive Limit");
        _pdh.Collect();
    }

    public SensorSnapshot Sample()
    {
        _pdh.Collect();
        var s = new SensorSnapshot();

        var hp = _pdh.GetArray(_tz).Where(v => v > 2000).ToList();
        if (hp.Count > 0) s.CpuTemp = hp.Max() / 10.0 - 273.15;
        else
        {
            var lo = _pdh.GetArray(_tzLow).Where(v => v > 200).ToList();
            if (lo.Count > 0) s.CpuTemp = lo.Max() - 273.15;
        }

        var util = _pdh.Get(_util);
        if (util.HasValue) s.CpuLoad = Math.Clamp(util.Value, 0, 100);
        var pw = _pdh.Get(_power);
        if (pw.HasValue) s.CpuPower = pw.Value / 1000.0;
        var perf = _pdh.Get(_perf);
        var freq = _pdh.Get(_freq);
        if (perf.HasValue && freq.HasValue) s.CpuClock = freq.Value * perf.Value / 100.0;
        var passive = _pdh.GetArray(_passive);
        s.CpuThrottle = passive.Count > 0 && passive.Min() < 100;

        _gpu.Fill(s);
        _fans.Fill(s);

        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref ms))
        {
            s.RamTotalMb = ms.ullTotalPhys / 1048576.0;
            s.RamUsedMb = (ms.ullTotalPhys - ms.ullAvailPhys) / 1048576.0;
        }
        return s;
    }

    public void Dispose()
    {
        _pdh.Dispose();
        _fans.Dispose();
    }
}
