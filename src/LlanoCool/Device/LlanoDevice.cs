using System;
using System.Linq;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LlanoCool.Device;

/// <summary>
/// State of the llano V12 Ultra cooler as carried in its 8-byte feature report.
/// Byte2 and Byte5 are not decoded yet (always 0 in captures; likely on/off and light animation speed) and are passed through.
/// </summary>
public readonly record struct LlanoState(byte FanSpeed, byte Byte2, byte LightMode, byte Color, byte Byte5, byte Brightness)
{
    /// <summary>Low bits of the response command byte (0x80 | flags). 0x08 = cooler runs its own (hardware) fan mode and ignores speed commands.</summary>
    public byte Flags { get; init; }
    public bool HardwareMode => (Flags & 0x08) != 0;
}

/// <summary>
/// llano V12 Ultra (VID 374A, PID B101, Holtek "USB-HID AP").
/// Protocol (feature report id 0, 8 data bytes): [cmd][fan %][b2][light mode][color][b5][brightness][checksum],
/// cmd 0x00 = set, 0x01 = set + take host control, 0x80 = get request, response 0x80 | flags (0x08 = hardware mode),
/// 0x81 = hello/ping (echoed back). Checksum = 0xFF - sum(bytes 0..6).
/// </summary>
public sealed class LlanoDevice : IDisposable
{
    private const string PathMatch = "vid_374a&pid_b101";
    private readonly object _lock = new();
    private SafeFileHandle? _handle;
    private DateTime _nextProbe = DateTime.MinValue;

    public bool IsConnected
    {
        get { lock (_lock) return _handle is { IsInvalid: false, IsClosed: false }; }
    }

    private bool EnsureOpen()
    {
        if (_handle is { IsInvalid: false, IsClosed: false }) return true;
        if (DateTime.UtcNow < _nextProbe) return false;
        _nextProbe = DateTime.UtcNow.AddSeconds(3);
        string? path = HidNative.EnumerateHidPaths()
            .FirstOrDefault(p => p.Contains(PathMatch, StringComparison.OrdinalIgnoreCase));
        if (path == null) return false;
        var h = HidNative.Open(path);
        if (h.IsInvalid) { h.Dispose(); return false; }
        _handle = h;
        return true;
    }

    private void Drop()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private static byte Checksum(byte[] report)
    {
        int sum = 0;
        for (int i = 1; i <= 7; i++) sum += report[i];
        return unchecked((byte)(0xFF - sum));
    }

    public LlanoState? Read()
    {
        lock (_lock)
        {
            if (!EnsureOpen()) return null;
            var request = new byte[9];
            request[1] = 0x80;
            request[8] = Checksum(request);
            if (!HidNative.HidD_SetFeature(_handle!, request, request.Length)) { Drop(); return null; }
            Thread.Sleep(15);
            var r = new byte[9];
            if (!HidNative.HidD_GetFeature(_handle!, r, r.Length)) { Drop(); return null; }
            if ((r[1] & 0x80) == 0 || r[8] != Checksum(r)) return null;
            return new LlanoState(r[2], r[3], r[4], r[5], r[6], r[7]) { Flags = (byte)(r[1] & 0x7F) };
        }
    }

    /// <param name="takeControl">cmd 0x01 instead of 0x00: also switches the cooler from its own (hardware) fan mode to host control.</param>
    public bool Write(LlanoState s, bool takeControl = false)
    {
        lock (_lock)
        {
            if (!EnsureOpen()) return false;
            var b = new byte[9];
            b[1] = takeControl ? (byte)0x01 : (byte)0x00;
            b[2] = Math.Min(s.FanSpeed, (byte)100);
            b[3] = s.Byte2;
            b[4] = s.LightMode;
            b[5] = s.Color;
            b[6] = s.Byte5;
            b[7] = s.Brightness;
            b[8] = Checksum(b);
            if (!HidNative.HidD_SetFeature(_handle!, b, b.Length)) { Drop(); return false; }
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock) Drop();
    }
}
