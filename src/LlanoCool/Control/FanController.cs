using System;
using System.Threading;
using LlanoCool.Device;
using LlanoCool.Sensors;

namespace LlanoCool.Control;

public sealed class ControllerStatus
{
    public required SensorSnapshot Sensors { get; init; }
    public bool Connected { get; init; }
    public LlanoState? Device { get; init; }
    public double? CpuTempSmoothed { get; init; }
    public double? GpuTempSmoothed { get; init; }
    public double CpuDemand { get; init; }
    public double GpuDemand { get; init; }
    public double Target { get; init; }
    public int Applied { get; init; }
    public bool Manual { get; init; }
    public string ProfileName { get; init; } = "";
}

/// <summary>
/// 1 Hz control loop: read sensors → smooth temperatures → evaluate active profile (max of CPU and GPU curves)
/// → speed up immediately, slow down only after a delay and at a limited rate → write to the cooler.
/// </summary>
public sealed class FanController : IDisposable
{
    private readonly LlanoDevice _device;
    private readonly SensorHub _sensors;
    private readonly AppSettings _settings;
    private readonly Thread _thread;
    private volatile bool _stop;

    private double? _cpuEma, _gpuEma;
    private double _current = -1;
    private DateTime? _lowerSince;
    private int _lastSent = -1;
    private DateTime _lastSentAt = DateTime.MinValue;
    private volatile bool _lightingDirty = true;
    private volatile int _overrideSpeed = -1;
    private volatile bool _claimPending = true;

    /// <summary>Take fan control back from the cooler's own (hardware) mode on the next tick.</summary>
    public void ClaimControl() => _claimPending = true;

    public event Action<ControllerStatus>? Updated;

    public FanController(LlanoDevice device, SensorHub sensors, AppSettings settings)
    {
        _device = device;
        _sensors = sensors;
        _settings = settings;
        _thread = new Thread(Loop) { IsBackground = true, Name = "FanController" };
    }

    public void Start() => _thread.Start();

    /// <summary>Call after lighting settings changed.</summary>
    public void LightingChanged() => _lightingDirty = true;

    /// <summary>Forces a fixed speed regardless of mode (used by auto-tuning); -1 to release.</summary>
    public void SetOverride(int speed) => _overrideSpeed = speed;

    private void Loop()
    {
        var last = DateTime.UtcNow;
        while (!_stop)
        {
            var now = DateTime.UtcNow;
            double dt = Math.Clamp((now - last).TotalSeconds, 0.2, 5);
            last = now;
            try { Tick(dt); } catch { /* keep the loop alive */ }
            Thread.Sleep(1000);
        }
    }

    private static double? Ema(double? prev, double? value, double alpha)
        => value is null ? prev : prev is null ? value : prev + alpha * (value - prev);

    private void Tick(double dt)
    {
        var snap = _sensors.Sample();
        double alpha = 1 - Math.Exp(-dt / Math.Max(0.1, _settings.SmoothingSec));
        _cpuEma = Ema(_cpuEma, snap.CpuTemp, alpha);
        _gpuEma = Ema(_gpuEma, snap.GpuTemp, alpha);

        var profile = _settings.GetActive();
        double cpuDemand = profile.Cpu.Enabled && _cpuEma.HasValue ? FanCurve.Eval(profile.Cpu.Points, _cpuEma.Value) : 0;
        double gpuDemand = profile.Gpu.Enabled && _gpuEma.HasValue ? FanCurve.Eval(profile.Gpu.Points, _gpuEma.Value) : 0;

        bool manual = _settings.ManualMode;
        int ovr = _overrideSpeed;
        double target = ovr >= 0 ? ovr : manual ? _settings.ManualSpeed : Math.Max(cpuDemand, gpuDemand);
        target = Math.Clamp(target, 0, 100);

        if (ovr >= 0 || manual || _current < 0 || target >= _current)
        {
            _current = target;
            _lowerSince = null;
        }
        else
        {
            _lowerSince ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _lowerSince.Value).TotalSeconds >= _settings.DownDelaySec)
                _current = Math.Max(target, _current - _settings.RampDownPerSec * dt);
        }

        int speed = (int)Math.Round(_current);
        var state = _device.Read();
        if (state is { } st)
        {
            // In hardware mode the cooler ignores plain speed commands. Take control back automatically only on
            // start / reconnect / explicit request; if the user switched it with the cooler's own button later, respect that.
            bool claim = st.HardwareMode && _claimPending;
            if (!st.HardwareMode) _claimPending = false;

            var light = _settings.Lighting;
            var desired = light == null
                ? st with { FanSpeed = (byte)speed, Flags = 0 }
                : st with { FanSpeed = (byte)speed, LightMode = light.Mode, Color = light.Color, Brightness = light.Brightness, Flags = 0 };
            bool needs = claim || desired != st || speed != _lastSent || _lightingDirty
                         || (DateTime.UtcNow - _lastSentAt).TotalSeconds >= 5;
            if (st.HardwareMode && !claim) needs = false;
            if (needs && _device.Write(desired, claim))
            {
                _lastSent = speed;
                _lastSentAt = DateTime.UtcNow;
                _lightingDirty = false;
                if (claim) _claimPending = false;
                state = desired;
            }
        }
        else
        {
            _lastSent = -1;
            _lightingDirty = true;
            _claimPending = true;
        }

        Updated?.Invoke(new ControllerStatus
        {
            Sensors = snap,
            Connected = state.HasValue,
            Device = state,
            CpuTempSmoothed = _cpuEma,
            GpuTempSmoothed = _gpuEma,
            CpuDemand = cpuDemand,
            GpuDemand = gpuDemand,
            Target = target,
            Applied = speed,
            Manual = manual,
            ProfileName = profile.Name,
        });
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(3000);
    }
}
