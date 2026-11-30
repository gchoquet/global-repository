using System.Runtime.InteropServices;

namespace Grepo.Core.Scan;

/// <summary>
/// Whole-machine CPU load (spec 3e: the background refresh pauses "on battery or busy CPU"), from GetSystemTimes.
/// Kernel time includes idle time, so busy = 1 - idle / (kernel + user).
/// </summary>
public static class CpuLoad
{
    public const double BusyAbove = 0.75;

    public readonly record struct Times(ulong Idle, ulong Kernel, ulong User);

    /// <summary>Share of CPU time not idle between two samples; 0 when no time passed (or the counters went back).</summary>
    public static double Load(Times a, Times b)
    {
        if (b.Kernel < a.Kernel || b.User < a.User || b.Idle < a.Idle) return 0;
        double total = (b.Kernel - a.Kernel) + (double)(b.User - a.User);
        return total <= 0 ? 0 : Math.Clamp(1 - (b.Idle - a.Idle) / total, 0, 1);
    }

    /// <summary>
    /// The machine's load over <paramref name="span"/>, measured while the caller does nothing, so its own work is not
    /// counted. 0 when the counters are unavailable (never pause on them).
    /// </summary>
    public static async Task<double> ProbeAsync(TimeSpan span, CancellationToken ct)
    {
        var a = Now();
        await Task.Delay(span, ct);
        var b = Now();
        return a is { } x && b is { } y ? Load(x, y) : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low, High; public ulong Value => ((ulong)High << 32) | Low; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    public static Times? Now()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return GetSystemTimes(out var i, out var k, out var u) ? new Times(i.Value, k.Value, u.Value) : null;
    }
}

/// <summary>
/// Where background work yields (spec 3e: "pauses on battery or when the CPU is busy, resumes where it stopped"). Long
/// passes call <see cref="WaitAsync"/> between steps (a repository, a batch of fingerprints); it returns at once unless a
/// minute has passed since the last check, then waits while on battery (no limit) or while the machine is busy (at most
/// <see cref="MaxPause"/>, then one step runs anyway, so a machine that is always busy still gets refreshed). The
/// work itself is resumable at those steps, so a stop (logoff, reboot, a kill) loses at most the step in progress.
/// </summary>
public sealed class BackgroundGate
{
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(60);
    private readonly Func<bool> _onBattery;
    private readonly Func<CancellationToken, Task<double>> _load;
    private readonly Action<string> _log;
    private readonly TimeSpan _every, _retry, _maxPause;
    private DateTime _last = DateTime.MinValue;

    public BackgroundGate(Func<bool> onBattery, Func<CancellationToken, Task<double>> load, Action<string> log,
        TimeSpan? every = null, TimeSpan? retry = null, TimeSpan? maxPause = null)
    {
        _onBattery = onBattery; _load = load; _log = log;
        _every = every ?? TimeSpan.FromMinutes(1);
        _retry = retry ?? TimeSpan.FromMinutes(1);
        _maxPause = maxPause ?? MaxPause;
    }

    /// <summary>The live gate: battery from the power status, load from a 3-second probe.</summary>
    public static BackgroundGate ForMachine(Func<bool> onBattery, Action<string> log) =>
        new(onBattery, ct => CpuLoad.ProbeAsync(TimeSpan.FromSeconds(3), ct), log);

    public async Task WaitAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _last < _every) return;
        DateTime? since = null;
        while (true)
        {
            string? why = _onBattery() ? "on battery" : null;
            if (why == null)
            {
                var l = await _load(ct);
                if (l > CpuLoad.BusyAbove) why = $"CPU busy ({l:P0})";
            }
            if (why == null)
            {
                if (since is { } s) _log($"resumed after {(DateTime.UtcNow - s).TotalMinutes:F0} min");
                break;
            }
            if (since is { } s0 && why != "on battery" && DateTime.UtcNow - s0 >= _maxPause)
            {
                _log($"still {why} after {_maxPause.TotalMinutes:F0} min: one step runs anyway");
                break;
            }
            if (since == null) { since = DateTime.UtcNow; _log($"paused: {why}"); }
            await Task.Delay(_retry, ct);
        }
        _last = DateTime.UtcNow;
    }
}
