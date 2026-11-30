using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Grepo.Core.Content;

/// <summary>
/// Content fingerprints (spec 3b identity, 3d "hash on size collision only"). Two stages so large files are read in full
/// only when needed: a quick fingerprint (size + first and last 64 KB; the whole file when it is 128 KB or less), then a
/// full SHA-256 only where quick fingerprints of the same size collide.
/// </summary>
public static class Fingerprint
{
    public const int Edge = 64 * 1024;
    public const long WholeAtOrBelow = 2L * Edge;

    private static FileStream Open(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete,
        Options = FileOptions.SequentialScan, BufferSize = 0,
    });

    /// <summary>
    /// Quick fingerprint. For files of 128 KB or less this equals the full fingerprint. Null when the file's size no
    /// longer matches the catalog (it changed since the scan; the next change check re-queues it).
    /// </summary>
    public static string? Quick(string path, long size)
    {
        using var f = Open(path);
        if (f.Length != size) return null;
        if (size <= WholeAtOrBelow) return Full(f);
        var buf = new byte[2 * Edge + 8];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 8), size);
        f.ReadExactly(buf, 8, Edge);
        f.Seek(-Edge, SeekOrigin.End);
        f.ReadExactly(buf, 8 + Edge, Edge);
        return Convert.ToHexStringLower(SHA256.HashData(buf));
    }

    public static string Full(string path) { using var f = Open(path); return Full(f); }

    private static string Full(Stream f)
    {
        f.Seek(0, SeekOrigin.Begin);
        return Convert.ToHexStringLower(SHA256.HashData(f));
    }
}

/// <summary>Windows background mode: low CPU and I/O priority while hashing (spec 3e "low priority").</summary>
public sealed class LowPriority : IDisposable
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetPriorityClass(IntPtr h, uint cls);
    private const uint BackgroundBegin = 0x00100000, BackgroundEnd = 0x00200000;
    private readonly bool _on;
    public LowPriority() { _on = OperatingSystem.IsWindows() && SetPriorityClass(GetCurrentProcess(), BackgroundBegin); }
    public void Dispose() { if (_on) SetPriorityClass(GetCurrentProcess(), BackgroundEnd); }

    [DllImport("ntdll.dll")] private static extern int NtSetInformationProcess(IntPtr h, int infoClass, ref int value, int length);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr h, int infoClass, out int value, int length, out int returned);
    private const int ProcessIoPriority = 33, IoVeryLow = 0;

    /// <summary>
    /// A helper process (the tree-sitter extractor, scip-dotnet) at below-normal CPU and very-low I/O priority (spec 3e),
    /// so its reading never competes with the user's or an agent's build. Lowering needs no privilege.
    /// </summary>
    public static void Child(System.Diagnostics.Process p)
    {
        try { p.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        if (!OperatingSystem.IsWindows()) return;
        try { int v = IoVeryLow; NtSetInformationProcess(p.Handle, ProcessIoPriority, ref v, sizeof(int)); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>A process's I/O priority (0 very low, 1 low, 2 normal), or null when it cannot be read.</summary>
    public static int? IoPriorityOf(System.Diagnostics.Process p)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return NtQueryInformationProcess(p.Handle, ProcessIoPriority, out var v, sizeof(int), out _) == 0 ? v : null; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }
}
