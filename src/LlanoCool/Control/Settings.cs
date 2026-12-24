using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LlanoCool.Control;

public sealed class CurvePoint
{
    public double T { get; set; }   // °C
    public double S { get; set; }   // fan %
    public CurvePoint() { }
    public CurvePoint(double t, double s) { T = t; S = s; }
    public CurvePoint Clone() => new(T, S);
}

public sealed class FanCurve
{
    public bool Enabled { get; set; } = true;

    /// <summary>Replaced as a whole (never mutated in place) so the control thread can read it without locks.</summary>
    public List<CurvePoint> Points { get; set; } = new();

    public static double Eval(IReadOnlyList<CurvePoint> pts, double t)
    {
        if (pts.Count == 0) return 0;
        if (t <= pts[0].T) return pts[0].S;
        if (t >= pts[^1].T) return pts[^1].S;
        for (int i = 1; i < pts.Count; i++)
        {
            var a = pts[i - 1]; var b = pts[i];
            if (t <= b.T)
                return b.T <= a.T ? b.S : a.S + (t - a.T) / (b.T - a.T) * (b.S - a.S);
        }
        return pts[^1].S;
    }

    public FanCurve Clone() => new() { Enabled = Enabled, Points = Points.Select(p => p.Clone()).ToList() };
}

public sealed class FanProfile
{
    public string Name { get; set; } = "Профиль";
    public FanCurve Cpu { get; set; } = new();
    public FanCurve Gpu { get; set; } = new();

    public FanProfile Clone(string? name = null) => new() { Name = name ?? Name, Cpu = Cpu.Clone(), Gpu = Gpu.Clone() };
}

public sealed class LightingSettings
{
    public byte Mode { get; set; }
    public byte Color { get; set; }
    public byte Brightness { get; set; } = 20;
}

public sealed class AppSettings
{
    public List<FanProfile> Profiles { get; set; } = new();
    public string ActiveProfile { get; set; } = "Custom";
    public bool ManualMode { get; set; }
    public int ManualSpeed { get; set; } = 30;

    /// <summary>Temperature smoothing time constant, seconds.</summary>
    public double SmoothingSec { get; set; } = 3;
    /// <summary>How long the target must stay lower before the fan starts slowing down, seconds.</summary>
    public double DownDelaySec { get; set; } = 10;
    /// <summary>Maximum slow-down rate, % per second.</summary>
    public double RampDownPerSec { get; set; } = 2;

    /// <summary>null = keep whatever lighting the cooler has.</summary>
    public LightingSettings? Lighting { get; set; }
    /// <summary>Same for the Flydigi cooler: its modes and palette differ, so it is stored separately.</summary>
    public LightingSettings? FlydigiLighting { get; set; }

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LlanoCool");
    private static string FilePath => Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public FanProfile GetActive() =>
        Profiles.FirstOrDefault(p => p.Name == ActiveProfile) ?? Profiles.First();

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (s != null && s.Profiles.Count > 0) return s;
            }
        }
        catch { /* corrupted file: fall back to defaults */ }
        return CreateDefault();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
        catch { /* best effort */ }
    }

    // Curves taken from Myth.Cool 2.1 (its "AI" modes are exactly these CPU-temperature curves).
    private static readonly Dictionary<string, (int t, int s)[]> Defaults = new()
    {
        ["Low"] = [(0, 10), (30, 10), (40, 14), (50, 18), (60, 21), (70, 25), (80, 28), (90, 32), (100, 36)],
        ["Medium"] = [(0, 21), (30, 21), (40, 28), (50, 36), (60, 43), (70, 50), (80, 57), (90, 64), (100, 71)],
        ["High"] = [(0, 36), (30, 36), (40, 43), (50, 50), (60, 57), (70, 68), (80, 79), (90, 89), (100, 100)],
        // the user's own Custom curve as saved by Myth.Cool
        ["Custom"] = [(0, 1), (60, 1), (70, 8), (80, 14), (90, 19), (100, 25)],
    };

    public static bool IsBuiltIn(string name) => Defaults.ContainsKey(name);

    public static FanProfile DefaultProfile(string name)
    {
        var pts = Defaults[name].Select(p => new CurvePoint(p.t, p.s)).ToList();
        return new FanProfile
        {
            Name = name,
            Cpu = new FanCurve { Points = pts },
            Gpu = new FanCurve { Points = pts.Select(p => p.Clone()).ToList() },
        };
    }

    public static AppSettings CreateDefault() => new()
    {
        Profiles = Defaults.Keys.Select(DefaultProfile).ToList(),
        ActiveProfile = "Custom",
    };
}
