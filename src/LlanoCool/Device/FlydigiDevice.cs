using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LlanoCool.Control;

namespace LlanoCool.Device;

/// <summary>Settings stored in the cooler itself and reported back in every status frame.</summary>
/// <param name="AutoStart">Start when power is applied.</param>
/// <param name="GearLight">Gear indicator LEDs.</param>
/// <param name="SmartStop">When the host disappears: 0 = keep running, 1 = stop at once, 2 = stop after a minute.</param>
/// <param name="Acceleration">Fan ramp profile, 0 (slowest) .. 3.</param>
public sealed record FlydigiOptions(bool AutoStart, bool GearLight, int SmartStop, int Acceleration);

/// <summary>
/// Flydigi BS3 Pro (VID 37D7, PID 1004), over USB or Bluetooth LE (HID over GATT).
/// Frame: 5A A5 [cmd] [payload length + 2] [payload] [checksum = sum from cmd to the end of payload].
/// The fan is driven in "realtime" mode (0x23 enter, 0x21 set RPM, 0x24 back to gears); the cooler pushes its state (0xEF) twice a second.
/// Protocol notes: github.com/ElXreno/flydigictl (docs/FIRMWARE.md) and github.com/fenghengzhi/flydigi-bs3-macos (PROTOCOL.md).
/// NEVER send 0xDF: it erases the firmware. Only the commands listed in <see cref="Cmd"/> are used.
/// </summary>
public sealed class FlydigiDevice : ICooler
{
    private enum Cmd : byte
    {
        Wake = 0x05, AutoStart = 0x0C, SmartStop = 0x0D,
        SetRpm = 0x21, EnterRealtime = 0x23, ExitRealtime = 0x24, Acceleration = 0x2A,
        LightBegin = 0x41, LightCommit = 0x43, LightPower = 0x46, LightChunk = 0x47, GearLight = 0x48,
    }

    private const byte StatusFrame = 0xEF, SelectGear = 0x08, SetGearRpm = 0x26;

    /// <summary>Lowest speed used for a non-zero percentage: measured to hold steadily.</summary>
    public const int MinRpm = 700;

    /// <summary>
    /// Target used to start a stopped fan. Measured: with a target of 500-700 it jerks and stops again (the firmware may then
    /// latch a "stalled" state), with 1500 it starts reliably and can be slowed down to <see cref="MinRpm"/> afterwards.
    /// </summary>
    private const int StartRpm = 1500;
    private const int SpinningRpm = 900;

    private const string UsbMatch = "vid_37d7&pid_1004";
    private static readonly System.Text.RegularExpressions.Regex BleMatch =
        new(@"_dev_vid&[0-9a-f]{2}37d7_pid&1004", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(3);

    /// <summary>Decoded 0xEF frame.</summary>
    private sealed record State(DateTime At, byte Power, byte Mode, byte Lights, int Rpm, int TargetRpm, byte Ramp)
    {
        public bool Asleep => (Power & 0x01) != 0;
        public int Supply => (Power >> 5) & 3;
        public bool Realtime => (Mode & 0x01) != 0;
        public bool StripOn => (Lights & 0x04) != 0;
        public FlydigiOptions Options => new((Mode & 0x02) != 0, (Lights & 0x01) != 0, Math.Min((Mode >> 2) & 3, 2), Math.Min((int)Ramp, 3));
    }

    private FileStream? _stream;
    private bool _ble;
    private int _outputSize;
    private DateTime _openedAt, _nextProbe = DateTime.MinValue;
    private string? _lastPath;

    private volatile State? _state;
    private volatile bool _readerFailed;
    private readonly BlockingCollection<(byte Cmd, byte Result)> _acks = new();
    private readonly Dictionary<byte, int> _ownPending = new();   // guarded by itself
    private long _foreignTicks;                                    // last command seen from another program
    private readonly ConcurrentQueue<(Cmd Cmd, byte Value)> _optionQueue = new();

    private DateTime? _startingSince, _stoppedSince;

    private string? _lightUploaded, _lightSeen;
    private int _lightFailures;

    public string Name => "Flydigi BS3 Pro";
    public string[] LightModes { get; } = ["Выключена", "Цвет", "Дыхание", "Волна", "Радуга"];
    public (string Name, uint Rgb)[] LightColors { get; } =
        [("Красный", 0xFF0000), ("Синий", 0x0040FF), ("Зелёный", 0x00FF00), ("Фиолетовый", 0x9000FF), ("Оранжевый", 0xFF6000), ("Голубой", 0x00FFFF), ("Белый", 0xFFFFFF)];

    public LightingSettings? GetLighting(AppSettings settings) => settings.FlydigiLighting;
    public void SetLighting(AppSettings settings, LightingSettings? lighting) => settings.FlydigiLighting = lighting;

    // ---------------- options (called from the UI thread) ----------------

    public void SetAutoStart(bool on) => _optionQueue.Enqueue((Cmd.AutoStart, (byte)(on ? 1 : 2)));
    public void SetGearLight(bool on) => _optionQueue.Enqueue((Cmd.GearLight, (byte)(on ? 1 : 0)));
    public void SetSmartStop(int mode) => _optionQueue.Enqueue((Cmd.SmartStop, (byte)Math.Clamp(mode, 0, 2)));
    public void SetAcceleration(int level) => _optionQueue.Enqueue((Cmd.Acceleration, (byte)Math.Clamp(level, 0, 3)));

    // ---------------- control ----------------

    /// <summary>The firmware clamps the speed by the power supply it detected at power-up; 0 = not detected yet.</summary>
    private static int MaxRpmFor(int supply) => supply switch { 2 => 3300, 3 => 4000, _ => 2700 };

    public static int ToRpm(int percent, int maxRpm) =>
        percent <= 0 ? 0 : (int)Math.Round(MinRpm + (maxRpm - MinRpm) * (Math.Min(percent, 100) - 1) / 99.0);

    public CoolerStatus? Update(int speed, LightingSettings? light, bool claimPending)
    {
        if (!EnsureOpen()) return null;
        var st = _state;
        // Reports stop while the PC sleeps too; the cooler leaves realtime mode then, so treat it as a reconnect.
        if (st == null || DateTime.UtcNow - st.At > Stale)
        {
            if (DateTime.UtcNow - (st?.At ?? _openedAt) > 2 * Stale) Drop();
            return null;
        }

        while (_optionQueue.TryDequeue(out var o))
            if (!Send(o.Cmd, o.Value)) { Drop(); return null; }

        int max = MaxRpmFor(st.Supply);
        // Measured: a zero target really stops the fan only with the slowest ramp; with a fast one the firmware
        // keeps restarting it and the speed swings between 600 and 2500 RPM. Hold the minimum instead.
        bool cannotStop = speed <= 0 && st.Ramp > 0;
        int rpm = WithStart(cannotStop ? MinRpm : ToRpm(speed, max), st.Rpm);
        bool foreign = DateTime.UtcNow.Ticks - Interlocked.Read(ref _foreignTicks) < TimeSpan.FromSeconds(5).Ticks;

        // The button and Space Station both drop realtime mode. A command we did not send means it was a program, not the user's button.
        bool own = st.Asleep || !st.Realtime;
        if (own && (claimPending || (foreign && !st.Asleep)))
        {
            if (st.Asleep) Send(Cmd.Wake);
            own = Send(Cmd.EnterRealtime) != true || !SetRpm(rpm);
        }
        else if (!own && st.TargetRpm != rpm) SetRpm(rpm);

        if (!own) ApplyLight(light, st);
        if (_stream == null) return null;

        return new CoolerStatus
        {
            Cooler = this,
            FanPercent = own ? (int)Math.Round(100.0 * Math.Min(st.TargetRpm, max) / max) : speed,
            Rpm = st.Rpm,
            MaxRpm = max,
            OwnMode = own,
            Note = !own && _stoppedSince is { } since && (DateTime.UtcNow - since).TotalSeconds > 20
                    ? "⚠ Вентилятор не запускается: выключите подставку долгим нажатием кнопки и включите снова"
                : foreign ? "⚠ Подставкой управляет ещё одна программа — закройте Flydigi Space Station"
                : cannotStop && !own ? "Полная остановка возможна только при резкости разгона 1, сейчас держится минимум"
                : st.Supply == 1 ? "Питание от обычного USB: не выше 2700 RPM. Для 4000 нужен блок питания PD"
                : st.Supply == 2 ? "Текущее питание: не выше 3300 RPM. Для 4000 нужен блок питания PD помощнее"
                : null,
            Options = st.Options,
        };
    }

    /// <summary>Raises the target while a stopped fan is starting.</summary>
    private int WithStart(int wanted, int current)
    {
        var now = DateTime.UtcNow;
        if (wanted == 0) { _startingSince = _stoppedSince = null; return 0; }
        if (current > 0) _stoppedSince = null; else _stoppedSince ??= now;
        if (current < 400) _startingSince ??= now;
        if (_startingSince is not { } since) return wanted;
        // the start kick briefly overshoots, so high readings in the first seconds do not count
        if ((now - since).TotalSeconds > 12 && current >= SpinningRpm) { _startingSince = null; return wanted; }
        return Math.Max(wanted, StartRpm);
    }

    private bool SetRpm(int rpm) => Send(Cmd.SetRpm, (byte)rpm, (byte)(rpm >> 8));

    // ---------------- lighting ----------------

    private void ApplyLight(LightingSettings? light, State st)
    {
        if (light == null) { _lightSeen = null; return; }
        if (light.Mode == 0)
        {
            if (st.StripOn) Send(Cmd.LightPower, 0);
            return;
        }
        byte mode = light.Mode, color = light.Color, brightness = light.Brightness;
        string wanted = $"{mode}/{color}/{brightness}";
        bool settled = wanted == _lightSeen;   // the slider is not being dragged any more
        if (!settled) _lightFailures = 0;
        _lightSeen = wanted;
        // The animation is written to the cooler's flash on every upload, so upload only what has changed.
        if (wanted != _lightUploaded)
        {
            if (!settled || _lightFailures >= 3) return;
            uint rgb = LightColors[Math.Min((int)color, LightColors.Length - 1)].Rgb;
            if (!UploadLight(BuildAnimation(mode, rgb, brightness * 100 / 255))) { _lightFailures++; return; }
            _lightUploaded = wanted;
        }
        if (!st.StripOn) Send(Cmd.LightPower, 1);
    }

    /// <summary>186 bytes: 00 02 00 [frames - 1] [slowness 1..10] [brightness %], then 6 LEDs × 10 frames × RGB.</summary>
    private static byte[] BuildAnimation(byte mode, uint rgb, int brightness)
    {
        uint[] rainbow = [0xFF0000, 0xFFA000, 0x80FF00, 0x00FF80, 0x0080FF, 0x8000FF];
        double[] wave = [0.05, 0.3, 0.7, 1, 0.7, 0.3];
        int frames = mode switch { 1 => 1, 2 => 2, _ => 6 };
        var d = new byte[186];
        d[1] = 2;
        d[3] = (byte)(frames - 1);
        d[4] = 6;
        d[5] = (byte)Math.Clamp(brightness, 1, 100);
        for (int led = 0; led < 6; led++)
        for (int f = 0; f < 10; f++)
        {
            uint c = mode == 4 ? rainbow[(f + led) % 6] : rgb;
            double k = mode switch { 2 => f % 2 == 0 ? 0 : 1, 3 => wave[(f + led) % 6], _ => 1 };
            int at = 6 + led * 30 + f * 3;
            d[at] = (byte)(((c >> 16) & 0xFF) * k);
            d[at + 1] = (byte)(((c >> 8) & 0xFF) * k);
            d[at + 2] = (byte)((c & 0xFF) * k);
        }
        return d;
    }

    private bool UploadLight(byte[] data)
    {
        if (!SendAcked(Cmd.LightBegin)) return false;
        for (int i = 0; i * 10 < data.Length; i++)
        {
            byte[] chunk = [(byte)i, .. data.Skip(i * 10).Take(10)];
            if (!SendAcked(Cmd.LightChunk, chunk)) return false;
        }
        return SendAcked(Cmd.LightCommit);
    }

    // ---------------- transport ----------------

    private bool EnsureOpen()
    {
        if (_stream != null && !_readerFailed) return true;
        Drop();
        if (DateTime.UtcNow < _nextProbe) return false;
        _nextProbe = DateTime.UtcNow.AddSeconds(3);
        // USB first; a path that has just failed to deliver reports goes last (a paired but absent Bluetooth cooler may stay listed)
        var path = HidNative.EnumerateHidPaths()
            .Where(p => p.Contains(UsbMatch, StringComparison.OrdinalIgnoreCase) || BleMatch.IsMatch(p))
            .OrderBy(p => p == _lastPath).ThenBy(p => BleMatch.IsMatch(p)).FirstOrDefault();
        if (path == null) { _lastPath = null; return false; }

        var h = HidNative.Open(path, overlapped: true);
        if (h.IsInvalid || HidNative.ReportSizes(h) is not { Input: > 16, Output: > 16 } size) { h.Dispose(); _lastPath = path; return false; }
        _lastPath = path;
        _ble = BleMatch.IsMatch(path);
        _outputSize = size.Output;
        _state = null;
        _readerFailed = false;
        _openedAt = DateTime.UtcNow;
        lock (_ownPending) _ownPending.Clear();
        var stream = _stream = new FileStream(h, FileAccess.ReadWrite, 0, true);
        new Thread(() => ReadLoop(stream, size.Input)) { IsBackground = true, Name = "FlydigiReader" }.Start();
        return true;
    }

    private void Drop()
    {
        var s = _stream;
        _stream = null;
        _state = null;
        try { s?.Dispose(); } catch (IOException) { /* unplugged */ }
    }

    private void ReadLoop(FileStream stream, int size)
    {
        var buf = new byte[size];
        try
        {
            while (true)
            {
                int n = stream.Read(buf, 0, size);
                if (n <= 0) break;
                if (ReferenceEquals(stream, _stream)) Parse(buf.AsSpan(0, n));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException) { /* unplugged or closed */ }
        if (ReferenceEquals(stream, _stream)) _readerFailed = true;
    }

    private void Parse(ReadOnlySpan<byte> report)
    {
        // the magic follows the report id and, over USB, a constant 0x03
        int at = report[..Math.Min(5, report.Length)].IndexOf(new byte[] { 0x5A, 0xA5 });
        if (at < 0) return;
        var f = report[at..];
        if (f.Length < 5 || f[3] < 2 || f.Length < f[3] + 3) return;
        int end = f[3] + 2;   // index of the checksum
        byte sum = 0;
        for (int i = 2; i < end; i++) sum += f[i];
        if (sum != f[end]) return;

        byte cmd = f[2];
        var p = f[4..end];
        if (cmd == StatusFrame)
        {
            if (p.Length >= 8)
            {
                int rpm = p[3] | p[4] << 8;
                if (rpm > 4500) rpm = _state?.Rpm ?? 0;   // the tachometer glitches (up to 20000) while the fan stops or starts
                _state = new State(DateTime.UtcNow, p[0], p[1], p[2], rpm, p[5] | p[6] << 8, p[7]);
            }
            return;
        }
        // Replies are delivered to every program that has the cooler open, so unexpected ones reveal another controller.
        bool own = false;
        lock (_ownPending)
        {
            if (_ownPending.TryGetValue(cmd, out int left) && left > 0) { _ownPending[cmd] = left - 1; own = true; }
        }
        if (own) _acks.Add((cmd, p.Length > 0 ? p[0] : (byte)0));
        else if (cmd is (byte)Cmd.SetRpm or (byte)Cmd.EnterRealtime or (byte)Cmd.ExitRealtime or SelectGear or SetGearRpm)
            Interlocked.Exchange(ref _foreignTicks, DateTime.UtcNow.Ticks);
    }

    private bool Send(Cmd cmd, params byte[] payload)
    {
        if (_stream is not { } stream) return false;
        // BLE reports carry id 2; the USB interface has no report ids, so the first byte is 0
        var b = new byte[_outputSize];
        b[0] = _ble ? (byte)2 : (byte)0;
        b[1] = 0x5A;
        b[2] = 0xA5;
        b[3] = (byte)cmd;
        b[4] = (byte)(payload.Length + 2);
        payload.CopyTo(b, 5);
        byte sum = 0;
        for (int i = 3; i < 5 + payload.Length; i++) sum += b[i];
        b[5 + payload.Length] = sum;
        lock (_ownPending) _ownPending[(byte)cmd] = _ownPending.GetValueOrDefault((byte)cmd) + 1;
        try
        {
            using var timeout = new CancellationTokenSource(1000);
            stream.WriteAsync(b, timeout.Token).AsTask().GetAwaiter().GetResult();
            Thread.Sleep(8);   // the firmware takes one frame per 5 ms and silently drops the excess
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException)
        {
            Drop();
            return false;
        }
    }

    private bool SendAcked(Cmd cmd, params byte[] payload)
    {
        while (_acks.TryTake(out _)) { }
        if (!Send(cmd, payload)) return false;
        var until = DateTime.UtcNow.AddMilliseconds(400);
        while (_acks.TryTake(out var a, Math.Max(0, (int)(until - DateTime.UtcNow).TotalMilliseconds)))
            if (a.Cmd == (byte)cmd) return a.Result == 1;
        return false;
    }

    /// <summary>Hands the fan back to the cooler's own gear, otherwise it would hold the last speed with nobody watching the temperature.</summary>
    public void Dispose()
    {
        if (_stream != null && _state is { Realtime: true, Asleep: false }) SendAcked(Cmd.ExitRealtime);
        Drop();
    }
}
