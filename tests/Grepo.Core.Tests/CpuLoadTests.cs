using Grepo.Core.Scan;

namespace Grepo.Core.Tests;

public class CpuLoadTests
{
    private static CpuLoad.Times T(ulong idle, ulong kernel, ulong user) => new(idle, kernel, user);

    [Fact]
    public void Load_counts_idle_inside_kernel_time()
    {
        // 100 units of CPU time (kernel 60 of which idle 20, user 40): 80% busy.
        Assert.Equal(0.8, CpuLoad.Load(T(0, 0, 0), T(20, 60, 40)), 6);
        Assert.Equal(0.0, CpuLoad.Load(T(0, 0, 0), T(100, 100, 0)), 6);   // all idle
        Assert.Equal(0.0, CpuLoad.Load(T(5, 5, 5), T(5, 5, 5)), 6);       // no time passed
        Assert.Equal(0.0, CpuLoad.Load(T(9, 9, 9), T(1, 1, 1)), 6);       // counters went back
    }

    private sealed class Probe
    {
        public readonly Queue<double> Loads = new();
        public int Calls;
        public bool Battery;
        public Task<double> Next(CancellationToken _) { Calls++; return Task.FromResult(Loads.Count > 0 ? Loads.Dequeue() : 0); }
    }

    private static (BackgroundGate Gate, Probe Probe, List<string> Log) Make(TimeSpan every, TimeSpan? maxPause = null)
    {
        var p = new Probe();
        var log = new List<string>();
        return (new BackgroundGate(() => p.Battery, p.Next, log.Add, every, TimeSpan.FromMilliseconds(1), maxPause), p, log);
    }

    [Fact]
    public async Task Waits_while_busy_then_resumes_and_logs_once()
    {
        var (g, p, log) = Make(TimeSpan.Zero);
        foreach (var l in new[] { 0.95, 0.9, 0.2 }) p.Loads.Enqueue(l);
        await g.WaitAsync(default);
        Assert.Equal(3, p.Calls);
        Assert.Equal(2, log.Count);
        Assert.StartsWith("paused: CPU busy", log[0]);
        Assert.StartsWith("resumed after", log[1]);
    }

    [Fact]
    public async Task Checks_at_most_once_per_interval()
    {
        var (g, p, _) = Make(TimeSpan.FromHours(1));
        await g.WaitAsync(default);
        await g.WaitAsync(default);
        await g.WaitAsync(default);
        Assert.Equal(1, p.Calls);                                      // a step between repositories costs nothing
    }

    [Fact]
    public async Task A_busy_machine_gets_one_step_after_the_cap_but_battery_waits()
    {
        var (g, p, log) = Make(TimeSpan.Zero, maxPause: TimeSpan.FromMilliseconds(30));
        for (int i = 0; i < 10_000; i++) p.Loads.Enqueue(0.99);
        await g.WaitAsync(default);                                    // returns: the cap passed
        Assert.Contains(log, l => l.Contains("one step runs anyway"));

        var (g2, p2, _) = Make(TimeSpan.Zero, maxPause: TimeSpan.FromMilliseconds(1));
        p2.Battery = true;
        var wait = g2.WaitAsync(default);
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);                                // no cap on battery
        p2.Battery = false;
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
