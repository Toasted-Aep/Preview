using Microsoft.Win32;
using PreviewClone.QuickLook.Host;
using Xunit;

namespace PreviewClone.QuickLook.Tests;

/// <summary>The start at sign-in, in a registry key that Windows does not read.</summary>
public sealed class RunKeyStartTests : IDisposable
{
    private const string Command = "\"C:\\Apps\\Preview Clone\\PreviewClone.exe\" --background";
    private readonly string _root = @"Software\PreviewClone.Tests-" + Guid.NewGuid().ToString("N");

    [Fact]
    public void It_is_off_until_it_is_switched_on_and_leaves_nothing_behind()
    {
        var start = new RunKeyStart("PreviewClone", Command, _root);
        Assert.Equal(SignInStartState.Off, start.Get());
        Assert.Equal(SignInStartState.On, start.Set(true));
        Assert.Equal(Command, Read());
        Assert.Equal(SignInStartState.Off, start.Set(false));
        Assert.Null(Read());
        Assert.Equal(SignInStartState.Off, start.Set(false));
    }

    [Theory]
    [InlineData(0x02, SignInStartState.On)]
    [InlineData(0x03, SignInStartState.OffInWindows)]
    [InlineData(0x07, SignInStartState.OffInWindows)]
    public void The_decision_of_the_user_in_Windows_counts(byte decision, SignInStartState expected)
    {
        var start = new RunKeyStart("PreviewClone", Command, _root);
        start.Set(true);
        using (var key = Registry.CurrentUser.CreateSubKey(_root + @"\Explorer\StartupApproved\Run"))
        {
            key.SetValue("PreviewClone", new byte[] { decision, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        Assert.Equal(expected, start.Get());
    }

    [Fact]
    public void An_entry_for_another_copy_is_replaced()
    {
        new RunKeyStart("PreviewClone", "\"D:\\Old\\PreviewClone.exe\" --background", _root).Set(true);
        var start = new RunKeyStart("PreviewClone", Command, _root);
        Assert.Equal(SignInStartState.Off, start.Get());
        Assert.Equal(SignInStartState.On, start.Set(true));
        Assert.Equal(Command, Read());
    }

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);

    private string? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_root + @"\Run");
        return key?.GetValue("PreviewClone") as string;
    }
}
