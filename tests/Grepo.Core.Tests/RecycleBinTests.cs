using Grepo.Core.Actions;

namespace Grepo.Core.Tests;

/// <summary>The real Windows Recycle Bin: a small temporary file and folder go in and come back (undo from the page).</summary>
public class RecycleBinTests
{
    [Fact]
    public void A_recycled_file_and_folder_are_restored_to_where_they_were()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "grepo-bin-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "note.txt");
            File.WriteAllText(file, "grepo restore test");
            var folder = Path.Combine(dir, "sub");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "inner.txt"), "inside");
            var before = DateTime.UtcNow;

            if (RecycleBin.Send(file) is { } why) { Assert.Fail("recycle: " + why); return; }
            Assert.Null(RecycleBin.SendFolder(folder, 6));
            Assert.False(File.Exists(file));

            Assert.Null(RecycleBin.Restore(file, before));
            Assert.Null(RecycleBin.Restore(folder, before));
            Assert.Equal("grepo restore test", File.ReadAllText(file));
            Assert.Equal("inside", File.ReadAllText(Path.Combine(folder, "inner.txt")));

            // a second restore finds nothing; something at the place blocks a restore
            Assert.Contains("not in the Recycle Bin", RecycleBin.Restore(Path.Combine(dir, "never.txt"), before));
            Assert.Contains("already at the original place", RecycleBin.Restore(file, before));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
