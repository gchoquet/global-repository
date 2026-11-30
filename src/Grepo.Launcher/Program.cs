using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Grepo.Launcher;

/// <summary>
/// grepo.exe at the install path. Each update installs into its own folder (versions\yyyy-MM-dd-HHmmss); this starts
/// the newest finished one with the same arguments, console and standard streams (the MCP server talks over them),
/// waits, and returns its exit code. Running copies keep their version, so installing never needs them stopped.
/// The child is in a job that closes with this process: stopping the launcher stops the version it started.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var target = Newest(AppContext.BaseDirectory);
        if (target == null)
        {
            Console.Error.WriteLine($"grepo: no installed version under {Path.Combine(AppContext.BaseDirectory, "versions")} (run tools\\Install-Grepo.ps1)");
            return 2;
        }

        var psi = new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        foreach (var a in args) psi.ArgumentList.Add(a);

        // Ctrl+C reaches the child too (same console); the launcher just waits for it to finish
        Console.CancelKeyPress += (_, e) => e.Cancel = true;

        var job = Job.Create();
        using var child = Process.Start(psi);
        if (child == null) { Console.Error.WriteLine("grepo: could not start " + target); return 2; }
        Job.Add(job, child);
        child.WaitForExit();
        return child.ExitCode;
    }

    /// <summary>The newest finished version folder holding grepo.exe ("…partial" folders are still being written).</summary>
    public static string? Newest(string binDir) =>
        Directory.Exists(Path.Combine(binDir, "versions"))
            ? Directory.GetDirectories(Path.Combine(binDir, "versions"))
                .Where(d => !d.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                .Select(d => Path.Combine(d, "grepo.exe"))
                .FirstOrDefault(File.Exists)
            : null;
}

/// <summary>A Windows job object that kills its processes when the launcher's handle closes (also when it is killed).</summary>
internal static class Job
{
    public static IntPtr Create()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return job;
        var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ } };
        var len = Marshal.SizeOf<ExtendedLimit>();
        var p = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, p, false);
            SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, p, (uint)len);
        }
        finally { Marshal.FreeHGlobal(p); }
        return job;
    }

    public static void Add(IntPtr job, Process child)
    {
        if (job != IntPtr.Zero) AssignProcessToJobObject(job, child.Handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong R, W, O, RB, WB, OB; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
