using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.QuickLook.Input;
using PreviewClone.QuickLook.Shell;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace PreviewClone.QuickLook.Tests;

/// <summary>
/// Against a real Explorer window of a temporary folder. Explicit, because the window is visible for a few seconds:
/// <c>PreviewClone.QuickLook.Tests.exe -explicit only</c>. Files are selected through the Shell, without a mouse or a keyboard.
/// </summary>
public sealed class ExplorerTests
{
    [Fact(Explicit = true)]
    public async Task ReadsFollowsAndMovesTheSelectionOfAnExplorerWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("PreviewClone-Explorer-").FullName;
        foreach (var name in new[] { "a.txt", "b ä.txt", "c.txt", "d.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(folder, name), name, ct);
        }

        HWND window = default;
        try
        {
            using (Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false }))
            {
            }

            for (var i = 0; i < 100 && window.IsNull; i++)
            {
                await Task.Delay(100, ct);
                window = Find(Path.GetFileName(folder));
            }

            Assert.False(window.IsNull, "Explorer did not open.");
            var processId = GetProcessId(window);
            var target = new ForegroundTarget(window, TargetKind.Explorer, true, processId);
            await Task.Delay(1000, ct);
            using var reader = new ExplorerSelectionReader(NullLogger.Instance);
            Assert.Null(await reader.ReadAsync(target, ct));

            var changes = 0;
            reader.SelectionChanged += (_, _) => Interlocked.Increment(ref changes);
            reader.Watch(target);
            Select(target, 1, 1 | 4 | 16); // select it and nothing else, with the focus
            await Task.Delay(500, ct);
            var one = await reader.ReadAsync(target, ct);
            Assert.Equal([Path.Combine(folder, "b ä.txt")], one!.Items);
            Assert.True(changes > 0, "No event for a changed selection.");

            Select(target, 3, 1);
            Select(target, 2, 1 | 16); // the last one selected
            var three = await reader.ReadAsync(target, ct);
            Assert.Equal(["c.txt", "d.txt", "b ä.txt"], three!.Items.Select(f => Path.GetFileName(f)!));

            Assert.True(await reader.MoveAsync(target, 1));
            Assert.Equal("d.txt", Path.GetFileName((await reader.ReadAsync(target, ct))!.Items.Single()));
            Assert.False(await reader.MoveAsync(target, 1)); // the last file

            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 20; i++)
            {
                await reader.ReadAsync(target, ct);
            }

            TestContext.Current.TestOutputHelper?.WriteLine($"Reading the selection: {watch.Elapsed.TotalMilliseconds / 20:F1} ms; events: {changes}.");
            using (var thread = new ComThread("Test", isSta: true))
            {
                await thread.InvokeAsync(() =>
                {
                    var clock = Stopwatch.StartNew();
                    var windows = (IShellWindows)new ShellWindows();
                    var create = clock.Elapsed.TotalMilliseconds;
                    var count = windows.Count;
                    var counted = clock.Elapsed.TotalMilliseconds;
                    object index = 0;
                    var item = windows.Item(index);
                    var got = clock.Elapsed.TotalMilliseconds;
                    clock.Restart();
                    var view = ExplorerSelectionReader.GetView(target)!;
                    TestContext.Current.TestOutputHelper?.WriteLine($"create {create:F1}, count {count} {counted:F1}, item {got:F1}; view {clock.Elapsed.TotalMilliseconds:F1}");
                });
            }

            reader.Watch(null);

            var desktop = new ForegroundTarget(0, TargetKind.Desktop, true, processId);
            await reader.ReadAsync(desktop, ct); // whatever is selected there, it can be asked
        }
        finally
        {
            if (!window.IsNull)
            {
                PInvoke.PostMessage(window, PInvoke.WM_CLOSE, default, default);
                await Task.Delay(500, CancellationToken.None);
            }

            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact(Explicit = true)]
    public void AsksUiAutomationWithinTheLimit()
    {
        using var guard = new TypingGuard(NullLogger.Instance);
        guard.GetFocused(TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();
        var answers = Enumerable.Range(0, 20).Select(_ => guard.GetFocused(QuickLookInputHookService.GuardLimit)).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine($"UI Automation: {watch.Elapsed.TotalMilliseconds / 20:F1} ms; without an answer: {answers.Count(a => a == FocusedElement.Unknown)} of 20.");
    }

    private static unsafe uint GetProcessId(HWND window)
    {
        uint processId;
        Assert.NotEqual(0u, PInvoke.GetWindowThreadProcessId(window, &processId));
        return processId;
    }

    private static void Select(ForegroundTarget target, int index, uint flags)
    {
        // Explorer refuses IOleWindow.GetWindow from a multi-threaded apartment.
        using var thread = new ComThread("Test", isSta: true);
        thread.InvokeAsync(() => ExplorerSelectionReader.GetView(target)!.SelectItem(index, flags)).Wait();
    }

    private static HWND Find(string title)
    {
        HWND found = default;
        PInvoke.EnumWindows((window, _) =>
        {
            if (ForegroundInspector.GetClassName(window) == "CabinetWClass" && GetText(window).Contains(title, StringComparison.OrdinalIgnoreCase))
            {
                found = window;
            }

            return found.IsNull;
        }, default);
        return found;
    }

    private static unsafe string GetText(HWND window)
    {
        var buffer = stackalloc char[512];
        return new string(buffer, 0, PInvoke.GetWindowText(window, buffer, 512));
    }
}
