using System.Diagnostics;

namespace PreviewClone.Scene3D.Tests;

/// <summary>The start-up sweep of working folders that a crashed App left behind.</summary>
public sealed class TempFolderTests
{
    [Fact]
    public void Sweep_DeletesFoldersOfEndedProcesses_AndKeepsTheRest()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "scene3d")).FullName;
        string Folder(string name)
        {
            var path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(path, "layer.usda"), "#usda 1.0");
            return path;
        }

        using var ended = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { CreateNoWindow = true, UseShellExecute = false })!;
        ended.WaitForExit();
        var crashed = Folder($"{ended.Id}-a");
        var running = Folder($"{Environment.ProcessId}-b");
        var recent = Folder("unknown-new");
        var old = Folder("unknown-old");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));

        Assert.Equal(2, Scene3DTempFolders.Sweep(root));

        Assert.False(Directory.Exists(crashed));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(running));
        Assert.True(Directory.Exists(recent));
        Assert.Equal(0, Scene3DTempFolders.Sweep(Path.Combine(temp.Path, "missing")));
    }

    [Fact]
    public void Create_MakesASeparateFolderOfThisProcess()
    {
        var first = Scene3DTempFolders.Create();
        var second = Scene3DTempFolders.Create();
        try
        {
            Assert.NotEqual(first, second);
            Assert.All([first, second], p => Assert.StartsWith($"{Environment.ProcessId}-", Path.GetFileName(p), StringComparison.Ordinal));
            Assert.True(Directory.Exists(first) && Directory.Exists(second));
        }
        finally
        {
            Directory.Delete(first);
            Directory.Delete(second);
        }
    }
}
