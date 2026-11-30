using System.Runtime.InteropServices;
using System.Text;

namespace Grepo.Core.Volumes;

public sealed record VolumeId(string Guid, string Serial, string Label, string Letter);

/// <summary>Identifies volumes by GUID and serial, never by drive letter (spec 3f: C: and F: are both labelled "OS").</summary>
public static class VolumeProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string fileName, StringBuilder volumePath, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string rootPath, StringBuilder? volumeName, int volumeNameSize,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder? fsName, int fsNameSize);

    public static VolumeId? For(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var mount = new StringBuilder(1024);
        if (!GetVolumePathNameW(Path.GetFullPath(path), mount, mount.Capacity)) return null;
        var mp = mount.ToString();
        var guid = new StringBuilder(1024);
        if (!GetVolumeNameForVolumeMountPointW(mp, guid, guid.Capacity)) return null;
        var label = new StringBuilder(261);
        GetVolumeInformationW(mp, label, label.Capacity, out var serial, out _, out _, null, 0);
        return new VolumeId(guid.ToString(), serial.ToString("X8"), label.ToString(), mp.TrimEnd('\\'));
    }
}
