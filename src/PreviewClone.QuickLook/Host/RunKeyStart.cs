using Microsoft.Win32;

namespace PreviewClone.QuickLook.Host;

/// <summary>Whether Windows starts a program when the user signs in.</summary>
public enum SignInStartState
{
    /// <summary>It does not.</summary>
    Off,

    /// <summary>It does.</summary>
    On,

    /// <summary>The user switched it off in Windows (Settings &gt; Apps &gt; Startup, or Task Manager). Only the user can undo that, there.</summary>
    OffInWindows,

    /// <summary>An administrator decides about it, or this run of the App must not change it.</summary>
    Unavailable,
}

/// <summary>Starts a program that is not installed as a package at sign-in, through the list of the user in the registry.</summary>
/// <param name="name">The name in the list.</param>
/// <param name="command">The command line.</param>
/// <param name="root">The key below HKEY_CURRENT_USER; automated tests use one of their own.</param>
public sealed class RunKeyStart(string name, string command, string root = @"Software\Microsoft\Windows\CurrentVersion")
{
    /// <summary>Reads whether it starts.</summary>
    /// <returns>The state. An entry for another copy of the program counts as off.</returns>
    public SignInStartState Get()
    {
        using var run = Registry.CurrentUser.OpenSubKey(root + @"\Run");
        if (!string.Equals(run?.GetValue(name) as string, command, StringComparison.OrdinalIgnoreCase))
        {
            return SignInStartState.Off;
        }

        // Windows keeps the user's decision next to the list: an odd first byte means off.
        using var approved = Registry.CurrentUser.OpenSubKey(root + @"\Explorer\StartupApproved\Run");
        return approved?.GetValue(name) is byte[] { Length: > 0 } decision && (decision[0] & 1) != 0 ? SignInStartState.OffInWindows : SignInStartState.On;
    }

    /// <summary>Changes whether it starts.</summary>
    /// <param name="isOn">Whether it should.</param>
    /// <returns>The state after it.</returns>
    public SignInStartState Set(bool isOn)
    {
        using var run = Registry.CurrentUser.CreateSubKey(root + @"\Run");
        if (isOn)
        {
            run.SetValue(name, command);
        }
        else
        {
            run.DeleteValue(name, throwOnMissingValue: false);
        }

        return Get();
    }
}
