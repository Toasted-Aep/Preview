using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using PreviewClone.QuickLook.Host;

namespace PreviewClone.QuickLook.Tests;

public sealed class HostTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ASecondStart_HandsItsFilesOver_AndGetsAnAnswer()
    {
        var name = "PreviewClone-Test-" + Guid.NewGuid().ToString("N");
        using var channel = new InstanceChannel(name, NullLogger.Instance);
        var requests = new List<InstanceRequest>();
        channel.Listen(request =>
        {
            lock (requests)
            {
                requests.Add(request);
            }

            return Task.FromResult("ok " + request.Files.Count);
        });

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => InstanceChannel.SendAsync(name, new InstanceRequest([.. Enumerable.Repeat(@"C:\x\ä.png", i)]), s_limit)));

        Assert.Equal(Enumerable.Range(0, 8).Select(i => "ok " + i), answers);
        Assert.Equal(@"C:\x\ä.png", requests.First(r => r.Files.Count > 0).Files[0]);
        Assert.All(requests, r => Assert.False(r.IsBackground));
    }

    [Fact]
    public async Task WithoutAnotherStart_ThereIsNoAnswer()
        => Assert.Null(await InstanceChannel.SendAsync("PreviewClone-Test-" + Guid.NewGuid().ToString("N"), new InstanceRequest([]), TimeSpan.FromMilliseconds(200)));

    [Fact]
    public async Task ABrokenRequest_DoesNotEndTheChannel()
    {
        var name = "PreviewClone-Test-" + Guid.NewGuid().ToString("N");
        using var channel = new InstanceChannel(name, NullLogger.Instance);
        channel.Listen(_ => Task.FromResult("ok"));
        foreach (var bytes in new byte[][] { [1, 2], [255, 255, 255, 127], [2, 0, 0, 0, (byte)'{', (byte)'!'], [4, 0, 0, 0, (byte)'n', (byte)'u', (byte)'l', (byte)'l'] })
        {
            await using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, TestContext.Current.CancellationToken);
            await pipe.WriteAsync(bytes, TestContext.Current.CancellationToken);
        }

        Assert.Equal("ok", await InstanceChannel.SendAsync(name, new InstanceRequest([]), s_limit));
    }

    [Fact]
    public void TheKey_BelongsToTheDataFolder()
    {
        Assert.Equal(InstanceChannel.GetKey(@"C:\Data\A"), InstanceChannel.GetKey(@"c:\data\x\..\a\"));
        Assert.NotEqual(InstanceChannel.GetKey(@"C:\Data\A"), InstanceChannel.GetKey(@"C:\Data\B"));
    }

    [Fact]
    public async Task SignInStart_IsOneValueInTheUsersKey()
    {
        // A key of its own: the real list of startup programs is never touched.
        var key = @"Software\PreviewClone.Tests\Run-" + Guid.NewGuid().ToString("N");
        try
        {
            var startup = new RunKeyStartup(@"C:\Program Files\Preview Clone\PreviewClone.App.exe", key);
            Assert.False(await startup.IsEnabledAsync());
            Assert.False(await startup.SetAsync(false));
            Assert.True(await startup.SetAsync(true));
            using (var run = Registry.CurrentUser.OpenSubKey(key)!)
            {
                Assert.Equal("\"C:\\Program Files\\Preview Clone\\PreviewClone.App.exe\" --background", run.GetValue(run.GetValueNames().Single()));
            }

            Assert.False(await new RunKeyStartup(@"D:\Other\PreviewClone.App.exe", key).IsEnabledAsync()); // a copy that was moved
            Assert.False(await startup.SetAsync(false));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }
}
