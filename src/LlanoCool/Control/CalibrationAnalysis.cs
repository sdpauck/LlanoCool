using System;
using System.Collections.Generic;
using System.Linq;

namespace LlanoCool.Control;

public sealed class LevelResult
{
    public int Fan { get; init; }
    public int N { get; init; }
    public double TMedian { get; init; }
    public double PMedian { get; init; }
    public double ThrottlePct { get; init; }
    /// <summary>Median RPM of the laptop's own fan for this component (null if not available).</summary>
    public double? LaptopFanRpm { get; init; }
    /// <summary>Model temperature at the reference (typical) load.</summary>
    public double ModelT { get; set; }
}

/// <summary>A calibration step left out of the fit because the workload collapsed during it.</summary>
public sealed record ExcludedStep(int Step, int Fan, double TotalPower, double RefPower);

public sealed class ComponentResult
{
    public List<ExcludedStep> Excluded { get; set; } = new();
    public string Name { get; init; } = "";
    public bool HasData { get; set; }
    public string Summary { get; set; } = "";
    public double Intercept { get; set; }
    public double KCpu { get; set; }
    public double KGpu { get; set; }
    public double PRefCpu { get; set; }
    public double PRefGpu { get; set; }
    public double Rmse { get; set; }
    public double Benefit { get; set; }
    public int Knee { get; set; }
    public double Target { get; set; }
    public List<LevelResult> Levels { get; } = new();
    /// <summary>Temperature change vs the lowest measured fan level, °C (non-increasing).</summary>
    public SortedDictionary<int, double> Offset { get; } = new();
    public List<CurvePoint> Curve { get; set; } = new();
    public string RefLabel => $"CPU {PRefCpu:0} W + GPU {PRefGpu:0} W";

    public double OffsetAt(double fan)
    {
        var keys = Offset.Keys.ToList();
        if (keys.Count == 0) return 0;
        if (fan <= keys[0]) return Offset[keys[0]];
        if (fan >= keys[^1]) return Offset[keys[^1]];
        for (int i = 1; i < keys.Count; i++)
            if (fan <= keys[i])
            {
                double a = keys[i - 1], b = keys[i];
                return Offset[keys[i - 1]] + (fan - a) / (b - a) * (Offset[keys[i]] - Offset[keys[i - 1]]);
            }
        return Offset[keys[^1]];
    }

    public double ModelT(double fan) => Intercept + OffsetAt(fan) + KCpu * PRefCpu + KGpu * PRefGpu;
}

/// <summary>
/// Per component: T = a + offset(fan) + kCpu·P̃cpu + kGpu·P̃gpu (P̃ = power smoothed with the heatsink lag), least squares over
/// settled samples. Both powers are needed: in thin laptops CPU and GPU share heat pipes, so GPU load heats the CPU.
/// Fan offsets are forced non-increasing (more airflow never hurts). The fan curve keeps the floor speed until
/// (target − band), reaches the "knee" speed (85 % of the achievable effect) at the target and 100 % 5 °C above it.
/// </summary>
public static class CalibrationAnalysis
{
    public const double Band = 10;
    private const double PowerTau = 30;   // s
    /// <summary>A step whose median CPU+GPU power is below this share of the typical load is not representative.</summary>
    public const double MinLoadShare = 0.6;

    /// <summary>
    /// Steps where the workload mostly stopped (e.g. the agent went idle). The additive model corrects for moderate power
    /// changes, but an idle step is a different thermal regime (laptop fans spin down, heat pipes cool), so it would skew
    /// the fan effect of its level. Typical load = median total power of all settled samples.
    /// </summary>
    public static List<ExcludedStep> FindLowLoadSteps(IReadOnlyList<CalSample> samples)
    {
        static double Total(CalSample s) => (s.CpuP ?? 0) + (s.GpuP ?? 0);
        var settled = samples.Where(s => s.Settled && (s.CpuP.HasValue || s.GpuP.HasValue)).ToList();
        if (settled.Count == 0) return new();
        double refP = Median(settled.Select(Total));
        if (!(refP > 5)) return new();
        return settled.GroupBy(s => s.Step)
            .Select(g => new ExcludedStep(g.Key, g.First().Fan, Median(g.Select(Total)), refP))
            .Where(e => e.TotalPower < MinLoadShare * refP)
            .OrderBy(e => e.Step)
            .ToList();
    }

    private static double?[] Ema(IReadOnlyList<CalSample> samples, Func<CalSample, double?> power)
    {
        var res = new double?[samples.Count];
        double? ema = null; DateTime? prev = null;
        for (int i = 0; i < samples.Count; i++)
        {
            var p = power(samples[i]);
            if (p.HasValue)
            {
                double dt = prev.HasValue ? Math.Clamp((samples[i].Time - prev.Value).TotalSeconds, 0.1, 10) : 1;
                ema = ema is null ? p : ema + (1 - Math.Exp(-dt / PowerTau)) * (p - ema);
                prev = samples[i].Time;
            }
            res[i] = ema;
        }
        return res;
    }

    public static ComponentResult Analyze(string name, IReadOnlyList<CalSample> samples,
        Func<CalSample, double?> temp, Func<CalSample, double?> ownPower, Func<CalSample, bool> throttle,
        double target, int floor, Func<CalSample, double?>? laptopFan = null)
    {
        var res = new ComponentResult { Name = name, Target = target };
        res.Excluded = FindLowLoadSteps(samples);
        var excluded = res.Excluded.Select(e => e.Step).ToHashSet();
        var pc = Ema(samples, s => s.CpuP);
        var pg = Ema(samples, s => s.GpuP);
        var po = Ema(samples, ownPower);

        var rows = samples.Select((s, i) => (s, t: temp(s), pc: pc[i], pg: pg[i], po: po[i]))
            .Where(r => r.s.Settled && r.t.HasValue && !excluded.Contains(r.s.Step))
            .Select(r => (fan: r.s.Fan, t: r.t!.Value, pc: r.pc ?? 0, pg: r.pg ?? 0, po: r.po ?? 0,
                          thr: throttle(r.s), rpm: laptopFan?.Invoke(r.s)))
            .ToList();

        var levels = rows.GroupBy(r => r.fan).Where(g => g.Count() >= 10).Select(g => g.Key).OrderBy(f => f).ToList();
        if (levels.Count < 2)
        {
            res.Summary = "Недостаточно данных (нужно минимум 2 уровня обдува по 10+ установившихся замеров).";
            res.Curve = DefaultCurve(target, floor, floor);
            return res;
        }
        rows = rows.Where(r => levels.Contains(r.fan)).ToList();

        // unknowns: x[j] = a + offset(level j) for each level, then kCpu, kGpu
        int k = levels.Count, n = k + 2;
        var A = new double[n, n];
        var b = new double[n];
        foreach (var r in rows)
        {
            var x = new double[n];
            x[levels.IndexOf(r.fan)] = 1;
            x[k] = r.pc;
            x[k + 1] = r.pg;
            for (int i = 0; i < n; i++)
            {
                if (x[i] == 0) continue;
                b[i] += x[i] * r.t;
                for (int j = 0; j < n; j++) A[i, j] += x[i] * x[j];
            }
        }
        for (int i = 0; i < n; i++) A[i, i] += 1e-6;
        var sol = Solve(A, b);

        res.HasData = true;
        res.Intercept = sol[0];
        res.KCpu = sol[k];
        res.KGpu = sol[k + 1];

        // non-increasing offsets via pool-adjacent-violators, weighted by sample count
        var blocks = new List<(double v, double w, int n)>();
        for (int j = 0; j < k; j++)
        {
            blocks.Add((sol[j] - sol[0], rows.Count(r => r.fan == levels[j]), 1));
            while (blocks.Count > 1 && blocks[^2].v < blocks[^1].v)
            {
                var a = blocks[^2]; var c = blocks[^1];
                blocks.RemoveRange(blocks.Count - 2, 2);
                blocks.Add(((a.v * a.w + c.v * c.w) / (a.w + c.w), a.w + c.w, a.n + c.n));
            }
        }
        int idx = 0;
        double shift = blocks[0].v;   // keep the lowest level at offset 0
        foreach (var bl in blocks)
            for (int m = 0; m < bl.n; m++) res.Offset[levels[idx++]] = bl.v - shift;
        res.Intercept += shift;

        res.PRefCpu = Median(rows.Select(r => r.pc));
        res.PRefGpu = Median(rows.Select(r => r.pg));
        res.Rmse = Math.Sqrt(rows.Average(r => Math.Pow(r.t - (res.Intercept + res.OffsetAt(r.fan) + res.KCpu * r.pc + res.KGpu * r.pg), 2)));

        foreach (var f in levels)
        {
            var g = rows.Where(r => r.fan == f).ToList();
            res.Levels.Add(new LevelResult
            {
                Fan = f,
                N = g.Count,
                TMedian = Median(g.Select(r => r.t)),
                PMedian = Median(g.Select(r => r.po)),
                ThrottlePct = 100.0 * g.Count(r => r.thr) / g.Count,
                LaptopFanRpm = g.Any(r => r.rpm.HasValue) ? Median(g.Where(r => r.rpm.HasValue).Select(r => r.rpm!.Value)) : null,
                ModelT = res.ModelT(f),
            });
        }

        int lo = levels[0], hi = levels[^1];
        double tLo = res.ModelT(lo), tHi = res.ModelT(hi);
        res.Benefit = tLo - tHi;

        if (res.Benefit < 1.5)
        {
            res.Knee = floor;
            res.Curve = DefaultCurve(target, floor, floor);
            res.Summary = $"При типичной нагрузке ({res.RefLabel}) обдув почти не влияет: {lo}% → {hi}% даёт всего {res.Benefit:0.0}°C. " +
                          $"Подставка для {name} включается только аварийно, выше {target:0}°C.";
        }
        else
        {
            double tol = Math.Max(1.0, 0.15 * res.Benefit);
            int knee = hi;
            for (int f = lo; f <= hi; f++)
                if (res.ModelT(f) - tHi <= tol) { knee = f; break; }
            knee = Math.Max(floor, Math.Min(100, (int)Math.Ceiling(knee / 5.0) * 5));
            res.Knee = knee;
            res.Curve = DefaultCurve(target, floor, knee);
            double share = (tLo - res.ModelT(knee)) / res.Benefit * 100;
            res.Summary = $"При типичной нагрузке ({res.RefLabel}): без обдува ≈{tLo:0}°C, на {hi}% ≈{tHi:0}°C (−{res.Benefit:0.0}°C). " +
                          $"{knee}% даёт {share:0}% эффекта (≈{res.ModelT(knee):0}°C), дальше — в основном шум. " +
                          $"Кривая: до {target - Band:0}°C — {floor}%, к {target:0}°C — {knee}%, выше {target + 5:0}°C — 100%.";
        }
        res.Summary += $" Нагрев от мощности: {res.KCpu:0.00}°C/W CPU, {res.KGpu:0.00}°C/W GPU.";

        var lf = res.Levels.Where(l => l.LaptopFanRpm.HasValue).ToList();
        if (lf.Count >= 2)
            res.Summary += $" Вентилятор ноутбука: при {lf[0].Fan}% обдува ≈{lf[0].LaptopFanRpm:0} RPM, при {lf[^1].Fan}% ≈{lf[^1].LaptopFanRpm:0} RPM.";
        var thr = res.Levels.Where(l => l.ThrottlePct >= 5).ToList();
        res.Summary += thr.Count > 0
            ? " Троттлинг: " + string.Join(", ", thr.Select(l => $"{l.Fan}% — {l.ThrottlePct:0}% времени")) + "."
            : " Троттлинга не было.";
        return res;
    }

    private static List<CurvePoint> DefaultCurve(double target, int floor, int knee)
    {
        double t0 = Math.Clamp(target - Band, 1, 97), t1 = Math.Clamp(target, t0 + 1, 98), t2 = Math.Clamp(target + 5, t1 + 1, 100);
        var pts = new List<CurvePoint> { new(0, floor), new(t0, floor), new(t1, knee), new(t2, 100) };
        if (t2 < 100) pts.Add(new CurvePoint(100, 100));
        return pts;
    }

    private static double Median(IEnumerable<double> v)
    {
        var a = v.OrderBy(x => x).ToList();
        return a.Count == 0 ? double.NaN : a.Count % 2 == 1 ? a[a.Count / 2] : (a[a.Count / 2 - 1] + a[a.Count / 2]) / 2;
    }

    private static double[] Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var y = (double[])b.Clone();
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
            if (piv != c)
            {
                for (int k = 0; k < n; k++) (m[c, k], m[piv, k]) = (m[piv, k], m[c, k]);
                (y[c], y[piv]) = (y[piv], y[c]);
            }
            if (Math.Abs(m[c, c]) < 1e-12) continue;
            for (int r = c + 1; r < n; r++)
            {
                double f = m[r, c] / m[c, c];
                for (int k = c; k < n; k++) m[r, k] -= f * m[c, k];
                y[r] -= f * y[c];
            }
        }
        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double s = y[r];
            for (int k = r + 1; k < n; k++) s -= m[r, k] * x[k];
            x[r] = Math.Abs(m[r, r]) < 1e-12 ? 0 : s / m[r, r];
        }
        return x;
    }
}
