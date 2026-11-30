using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Grepo.Core.Actions;

/// <summary>
/// Sends a file to the Windows Recycle Bin (spec 3f tier B, pulled forward for duplicates; owner 2026-11-28). Never deletes
/// permanently: refuses up front when the volume's bin is off ("delete immediately") or the file is larger than the bin,
/// because the shell would then destroy the file instead of recycling it.
/// </summary>
public static class RecycleBin
{
    /// <summary>Null when the file may be recycled, otherwise why not.</summary>
    public static string? CannotRecycle(string path, long size)
    {
        if (!OperatingSystem.IsWindows()) return "Recycle Bin is Windows only";
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return "not on a local drive";
        var sb = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(root, sb, sb.Length)) return "volume not found";
        var vol = new string(sb).TrimEnd('\0');
        int a = vol.IndexOf('{'), b = vol.IndexOf('}');
        if (a < 0 || b < a) return "volume id not readable";
        using var key = Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{vol[a..(b + 1)]}");
        if (key == null) return "Recycle Bin settings for this drive not found";
        if (key.GetValue("NukeOnDelete") is int nuke && nuke != 0) return "this drive's Recycle Bin is off (delete immediately)";
        if (key.GetValue("MaxCapacity") is not int maxMb) return "Recycle Bin size for this drive not known";
        if (size > maxMb * 1024L * 1024L) return $"larger than this drive's Recycle Bin ({maxMb / 1024.0:0.#} GB)";
        return null;
    }

    /// <summary>Recycle one file silently. Returns null on success, otherwise the shell's error.</summary>
    public static string? Send(string path)
    {
        if (CannotRecycle(path, new FileInfo(path).Length) is { } why) return why;
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(path) + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT | FOF_WANTNUKEWARNING,
        };
        int rc = SHFileOperationW(ref op);
        if (rc != 0) return $"shell error 0x{rc:X}";
        if (op.fAnyOperationsAborted) return "cancelled";
        return File.Exists(path) ? "still on disk after recycling" : null;
    }

    /// <summary>Recycle a whole folder silently (restorable as one item). Null on success, otherwise why not.</summary>
    public static string? SendFolder(string path, long totalBytes)
    {
        if (!Directory.Exists(path)) return "folder not found";
        if (CannotRecycle(path, totalBytes) is { } why) return why;
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(path).TrimEnd('\\') + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT | FOF_WANTNUKEWARNING,
        };
        int rc = SHFileOperationW(ref op);
        if (rc != 0) return $"shell error 0x{rc:X}";
        if (op.fAnyOperationsAborted) return "cancelled";
        return Directory.Exists(path) ? "still on disk after recycling" : null;
    }

    /// <summary>
    /// Puts back an item grepo recycled (owner 2026-11-30: undo from the page). The drive's Recycle Bin keeps each item as a
    /// pair: <c>$I…</c> (original path and deletion time) and <c>$R…</c> (the file or folder). The newest pair for
    /// <paramref name="originalPath"/> deleted at or after <paramref name="deletedAfterUtc"/> is moved back and its record
    /// removed, which is what Explorer's Restore does. Refuses when something already stands at the original path.
    /// Null on success, otherwise why not.
    /// </summary>
    public static string? Restore(string originalPath, DateTime deletedAfterUtc)
    {
        if (!OperatingSystem.IsWindows()) return "Recycle Bin is Windows only";
        originalPath = Path.GetFullPath(originalPath).TrimEnd('\\');
        if (File.Exists(originalPath) || Directory.Exists(originalPath)) return "something is already at the original place";
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        var root = Path.GetPathRoot(originalPath);
        if (sid == null || string.IsNullOrEmpty(root)) return "Recycle Bin not found";
        var bin = Path.Combine(root, "$Recycle.Bin", sid);
        if (!Directory.Exists(bin)) return "this drive's Recycle Bin is empty";
        (string Info, DateTime At)? best = null;
        foreach (var info in Directory.EnumerateFiles(bin, "$I*"))
        {
            if (ReadInfo(info) is not var (path, at) || path == null) continue;
            if (!path.TrimEnd('\\').Equals(originalPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (at < deletedAfterUtc.AddMinutes(-1)) continue;
            if (best == null || at > best.Value.At) best = (info, at);
        }
        if (best == null) return "not in the Recycle Bin any more (emptied, or already restored)";
        var content = Path.Combine(bin, "$R" + Path.GetFileName(best.Value.Info)[2..]);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            if (Directory.Exists(content)) Directory.Move(content, originalPath);
            else if (File.Exists(content)) File.Move(content, originalPath);
            else return "the Recycle Bin's copy is missing";
            File.Delete(best.Value.Info);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }

    /// <summary>A <c>$I</c> record: version 1 (fixed 260-character path) or 2 (length-prefixed path), deletion time.</summary>
    internal static (string? Path, DateTime At)? ReadInfo(string infoFile)
    {
        try
        {
            var b = File.ReadAllBytes(infoFile);
            if (b.Length < 24) return null;
            long version = BitConverter.ToInt64(b, 0);
            var at = DateTime.FromFileTimeUtc(BitConverter.ToInt64(b, 16));
            string path;
            if (version == 2 && b.Length >= 28)
            {
                int chars = BitConverter.ToInt32(b, 24);
                if (chars <= 0 || 28 + chars * 2 > b.Length) return null;
                path = System.Text.Encoding.Unicode.GetString(b, 28, chars * 2);
            }
            else if (version == 1 && b.Length >= 24 + 520) path = System.Text.Encoding.Unicode.GetString(b, 24, 520);
            else return null;
            return (path.TrimEnd('\0'), at);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400,
        FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW op);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int len);
}
