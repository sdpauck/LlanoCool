using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LlanoCool.Control;

public sealed class CalSample
{
    public DateTime Time { get; set; }
    public int Step { get; set; }
    public int Fan { get; set; }
    public bool Settled { get; set; }
    public double? CpuT { get; set; }
    public double? CpuP { get; set; }
    public double? CpuLoad { get; set; }
    public bool CpuThr { get; set; }
    public double? GpuT { get; set; }
    public double? GpuP { get; set; }
    public double? GpuLoad { get; set; }
    public double? GpuClock { get; set; }
    public bool GpuThr { get; set; }
    public double? CpuFanRpm { get; set; }
    public double? GpuFanRpm { get; set; }

    public const string CsvHeader = "time,step,fan,settled,cpu_t,cpu_p,cpu_load,cpu_thr,gpu_t,gpu_p,gpu_load,gpu_clock,gpu_thr,cpu_fan_rpm,gpu_fan_rpm";

    private static string F(double? v) => v.HasValue ? v.Value.ToString("0.###", CultureInfo.InvariantCulture) : "";

    public string ToCsv() => string.Join(",",
        Time.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), Step, Fan, Settled ? 1 : 0,
        F(CpuT), F(CpuP), F(CpuLoad), CpuThr ? 1 : 0, F(GpuT), F(GpuP), F(GpuLoad), F(GpuClock), GpuThr ? 1 : 0, F(CpuFanRpm), F(GpuFanRpm));

    public static CalSample? FromCsv(string line)
    {
        var c = line.Split(',');
        if (c.Length < 13 || !DateTime.TryParse(c[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        static double? D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        return new CalSample
        {
            Time = t, Step = int.Parse(c[1]), Fan = int.Parse(c[2]), Settled = c[3] == "1",
            CpuT = D(c[4]), CpuP = D(c[5]), CpuLoad = D(c[6]), CpuThr = c[7] == "1",
            GpuT = D(c[8]), GpuP = D(c[9]), GpuLoad = D(c[10]), GpuClock = D(c[11]), GpuThr = c[12] == "1",
            CpuFanRpm = c.Length > 13 ? D(c[13]) : null, GpuFanRpm = c.Length > 14 ? D(c[14]) : null,
        };
    }

    public static List<CalSample> LoadCsv(string path) =>
        File.ReadLines(path).Skip(1).Select(FromCsv).Where(s => s != null).Select(s => s!).ToList();
}

public sealed record CalibrationConfig(int[] Levels, int DwellSec, int SettleSec, int CpuStressPercent);

public sealed record CalProgress(int Step, int Steps, int Fan, double StepElapsed, double StepTotal, TimeSpan Remaining, CalSample? Last);

/// <summary>Background CPU load: N busy threads at below-normal priority (real work keeps priority).</summary>
public sealed class CpuStress : IDisposable
{
    private volatile bool _stop;
    private readonly List<Thread> _threads = new();

    public CpuStress(int percentOfCores)
    {
        int n = Math.Max(1, (int)Math.Round(Environment.ProcessorCount * percentOfCores / 100.0));
        for (int i = 0; i < n; i++)
        {
            var t = new Thread(() =>
            {
                double x = 1.0001;
                while (!_stop)
                    for (int k = 0; k < 200000; k++) x = x * 1.0000001 + 0.0000001;
                GC.KeepAlive(x);
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "CpuStress" };
            _threads.Add(t);
            t.Start();
        }
    }

    public void Dispose()
    {
        _stop = true;
        foreach (var t in _threads) t.Join(2000);
    }
}

/// <summary>Steps the cooler through fixed speeds while the real workload runs, recording 1 Hz samples to memory and CSV.</summary>
public sealed class CalibrationRunner
{
    private readonly FanController _controller;
    private readonly object _lock = new();
    private readonly List<CalSample> _samples = new();
    private int _step = -1, _fan, _steps;
    private DateTime _stepStart;
    private CalibrationConfig? _cfg;
    private StreamWriter? _csv;

    public string? CsvPath { get; private set; }
    public event Action<CalProgress>? Progress;

    public CalibrationRunner(FanController controller) => _controller = controller;

    public List<CalSample> Samples { get { lock (_lock) return _samples.ToList(); } }

    private void OnUpdate(ControllerStatus st)
    {
        CalProgress p;
        lock (_lock)
        {
            if (_step < 0 || _cfg == null) return;
            var s = st.Sensors;
            double elapsed = (DateTime.Now - _stepStart).TotalSeconds;
            var sample = new CalSample
            {
                Time = s.Time, Step = _step, Fan = _fan, Settled = elapsed >= _cfg.SettleSec,
                CpuT = s.CpuTemp, CpuP = s.CpuPower, CpuLoad = s.CpuLoad, CpuThr = s.CpuThrottle,
                GpuT = s.GpuTemp, GpuP = s.GpuPower, GpuLoad = s.GpuLoad, GpuClock = s.GpuClock, GpuThr = s.GpuThermalThrottle,
                CpuFanRpm = s.LaptopCpuFanRpm, GpuFanRpm = s.LaptopGpuFanRpm,
            };
            _samples.Add(sample);
            _csv?.WriteLine(sample.ToCsv());
            _csv?.Flush();
            var remaining = TimeSpan.FromSeconds(Math.Max(0, (_steps - _step) * _cfg.DwellSec - elapsed));
            p = new CalProgress(_step, _steps, _fan, elapsed, _cfg.DwellSec, remaining, sample);
        }
        Progress?.Invoke(p);
    }

    public async Task RunAsync(CalibrationConfig cfg, CancellationToken ct)
    {
        Directory.CreateDirectory(AppSettings.Dir);
        CsvPath = Path.Combine(AppSettings.Dir, $"calibration-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        _csv = new StreamWriter(CsvPath) { AutoFlush = false };
        _csv.WriteLine(CalSample.CsvHeader);
        _cfg = cfg;
        _steps = cfg.Levels.Length;
        _controller.ClaimControl();
        _controller.Updated += OnUpdate;
        CpuStress? stress = cfg.CpuStressPercent > 0 ? new CpuStress(cfg.CpuStressPercent) : null;
        try
        {
            for (int i = 0; i < cfg.Levels.Length; i++)
            {
                lock (_lock) { _step = i; _fan = cfg.Levels[i]; _stepStart = DateTime.Now; }
                _controller.SetOverride(cfg.Levels[i]);
                await Task.Delay(TimeSpan.FromSeconds(cfg.DwellSec), ct);
            }
        }
        finally
        {
            _controller.SetOverride(-1);
            _controller.Updated -= OnUpdate;
            stress?.Dispose();
            lock (_lock) { _step = -1; _csv?.Dispose(); _csv = null; }
        }
    }
}
