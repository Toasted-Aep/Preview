using PreviewClone.QuickLook.Content;
using PreviewClone.QuickLook.Host;
using PreviewClone.QuickLook.Shell;

namespace PreviewClone.QuickLook.Tests;

public sealed class ShellTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("PreviewClone-Shell-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task AFolder_IsCountedWithoutFollowingLinks()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_folder, "a", "b"));
        await File.WriteAllBytesAsync(Path.Combine(_folder, "1.bin"), new byte[1000], ct);
        await File.WriteAllBytesAsync(Path.Combine(_folder, "a", "b", ".hidden"), new byte[234], ct);
        File.SetAttributes(Path.Combine(_folder, "a", "b", ".hidden"), FileAttributes.Hidden);

        var size = await FolderScanner.ScanAsync(_folder, null, ct);

        Assert.Equal(new FolderSize(1234, 2, 2, 2, true, 0), size);
        Assert.Equal(1, (await FolderScanner.ScanAsync(Path.Combine(_folder, "gone"), null, ct)).Skipped);
    }

    [Fact]
    public async Task TheScan_StopsWhenTheUserGoesOn()
    {
        using var stop = new CancellationTokenSource();
        for (var i = 0; i < 50; i++)
        {
            Directory.CreateDirectory(Path.Combine(_folder, "f" + i));
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FolderScanner.ScanAsync(_folder, null, stop.Token));
    }

    [Fact]
    public void AFile_HasAnIconAndAKind()
    {
        var file = Path.Combine(_folder, "note.txt");
        File.WriteAllText(file, "x");

        var icon = ShellFileInfo.GetPicture(file, 256, iconOnly: true);

        Assert.NotNull(icon);
        Assert.Equal(icon.Width * icon.Height * 4, icon.Pixels.Length);
        Assert.Contains(icon.Pixels, b => b != 0);
        Assert.NotEmpty(ShellFileInfo.GetKind(file));
        Assert.Null(ShellFileInfo.GetPicture(Path.Combine(_folder, "gone.txt"), 256));
    }

    [Fact]
    public void AnUnknownKind_HasNoDefaultProgram()
    {
        var file = Path.Combine(_folder, "x.previewclonetest");
        File.WriteAllText(file, "x");
        Assert.Null(ShellFileInfo.GetDefaultProgram(file));
        Assert.Null(ShellFileInfo.GetDefaultProgram(Path.Combine(_folder, "noextension")));
        Assert.Equal("File Explorer", ShellFileInfo.GetDefaultProgram(_folder));
    }

    [Fact]
    public void TheMessageWindow_TakesMessagesFromOtherThreads()
    {
        var got = new List<uint>();
        var thread = new Thread(() =>
        {
            using var window = new MessageWindow("PreviewClone-Test-" + Guid.NewGuid().ToString("N"), message => got.Add(message));
            Task.Run(() => window.Post(MessageWindow.FirstMessage + 5), TestContext.Current.CancellationToken).Wait(TestContext.Current.CancellationToken);
            while (got.Count == 0 && global::Windows.Win32.PInvoke.GetMessage(out var message, default, 0, 0) > 0)
            {
                global::Windows.Win32.PInvoke.DispatchMessage(message);
            }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal([MessageWindow.FirstMessage + 5], got);
    }
}
