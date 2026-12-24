using Microsoft.Win32;

namespace PreviewClone.QuickLook.Host;

/// <summary>Whether the App starts by itself when the user signs in to Windows.</summary>
public interface ISignInStartup
{
    /// <summary>Returns whether it does.</summary>
    /// <returns><see langword="true"/> when it does.</returns>
    Task<bool> IsEnabledAsync();

    /// <summary>Changes it.</summary>
    /// <param name="isEnabled">The new value.</param>
    /// <returns>What is true now: Windows and the user can refuse it (Task Manager › Startup apps).</returns>
    Task<bool> SetAsync(bool isEnabled);
}

/// <summary>For the App in a folder: a value in the <c>Run</c> key of the user.</summary>
/// <param name="executable">The path of the App.</param>
/// <param name="key">The key below HKEY_CURRENT_USER; tests use one of their own.</param>
public sealed class RunKeyStartup(string executable, string key = RunKeyStartup.RunKey) : ISignInStartup
{
    /// <summary>The key Windows reads at sign-in.</summary>
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private const string ValueName = "PreviewClone";

    /// <summary>Gets the command Windows runs.</summary>
    public string Command => $"\"{executable}\" --background";

    /// <inheritdoc />
    public Task<bool> IsEnabledAsync()
    {
        using var run = Registry.CurrentUser.OpenSubKey(key);
        return Task.FromResult(run?.GetValue(ValueName) is string command && string.Equals(command, Command, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    public Task<bool> SetAsync(bool isEnabled)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(key))
        {
            if (isEnabled)
            {
                run.SetValue(ValueName, Command);
            }
            else
            {
                run.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }

        return IsEnabledAsync();
    }
}

/// <summary>For the installed App: the startup task its package declares. Windows asks nobody else, and the user can switch it off.</summary>
/// <param name="taskId">The id in the package's manifest.</param>
public sealed class PackageStartup(string taskId) : ISignInStartup
{
    /// <inheritdoc />
    public async Task<bool> IsEnabledAsync() => IsOn((await global::Windows.ApplicationModel.StartupTask.GetAsync(taskId)).State);

    /// <inheritdoc />
    public async Task<bool> SetAsync(bool isEnabled)
    {
        var task = await global::Windows.ApplicationModel.StartupTask.GetAsync(taskId);
        if (isEnabled)
        {
            return IsOn(await task.RequestEnableAsync());
        }

        task.Disable();
        return IsOn(task.State);
    }

    private static bool IsOn(global::Windows.ApplicationModel.StartupTaskState state)
        => state is global::Windows.ApplicationModel.StartupTaskState.Enabled or global::Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
}
