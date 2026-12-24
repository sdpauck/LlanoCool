using System;
using LlanoCool.Control;

namespace LlanoCool.Device;

/// <summary>A supported cooler. All methods except <see cref="IDisposable.Dispose"/> are called from the control thread.</summary>
public interface ICooler : IDisposable
{
    string Name { get; }
    string[] LightModes { get; }
    (string Name, uint Rgb)[] LightColors { get; }

    LightingSettings? GetLighting(AppSettings settings);
    void SetLighting(AppSettings settings, LightingSettings? lighting);

    /// <summary>One control tick: read the state and bring the cooler to the wanted one.</summary>
    /// <param name="speed">Fan speed, 0..100 %.</param>
    /// <param name="light">null = leave the lighting alone.</param>
    /// <param name="claimPending">Take control back if the cooler is running its own mode.</param>
    /// <returns>null if the cooler is not connected.</returns>
    CoolerStatus? Update(int speed, LightingSettings? light, bool claimPending);
}

/// <summary>What the cooler reports; null fields are not available on this model.</summary>
public sealed class CoolerStatus
{
    public required ICooler Cooler { get; init; }
    public int FanPercent { get; init; }
    public int? Rpm { get; init; }
    /// <summary>RPM that corresponds to 100 %.</summary>
    public int? MaxRpm { get; init; }
    /// <summary>The cooler runs its own mode (switched with its button); the program does not control the speed.</summary>
    public bool OwnMode { get; init; }
    /// <summary>Extra line for the user (power limit, another program interfering), if any.</summary>
    public string? Note { get; init; }
    public LightingSettings? Lighting { get; init; }
    public FlydigiOptions? Options { get; init; }
}

/// <summary>Finds whichever supported cooler is plugged in and keeps using it until it disappears.</summary>
public sealed class CoolerHub : IDisposable
{
    private readonly ICooler[] _all = [new FlydigiDevice(), new LlanoDevice()];
    private ICooler? _active;

    public FlydigiDevice Flydigi => (FlydigiDevice)_all[0];

    public CoolerStatus? Update(int speed, AppSettings settings, bool claimPending)
    {
        if (_active?.Update(speed, _active.GetLighting(settings), claimPending) is { } current) return current;
        var lost = _active;
        _active = null;
        foreach (var c in _all)
        {
            if (c == lost) continue;
            // a cooler that has just appeared is always claimed
            if (c.Update(speed, c.GetLighting(settings), true) is not { } st) continue;
            _active = c;
            return st;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var c in _all) c.Dispose();
    }
}
