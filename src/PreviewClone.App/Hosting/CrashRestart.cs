using PreviewClone.App.Interop;

namespace PreviewClone.App.Hosting;

/// <summary>
/// Lets Windows start the App again, without a window, after it crashed or hung. Quick Look is a service that nobody sees: without this,
/// Space would do nothing until the next sign-in after, for example, a video driver took the process with it. Windows does it only when
/// the App ran for a minute, so that a crash at the start cannot repeat for ever, and never after a normal end or a restart of the PC.
/// </summary>
internal static class CrashRestart
{
    private const uint NotAfterUpdateOrReboot = 4 | 8;

    /// <summary>Asks for it. A run with data of its own (a test) does so only with the switch <c>--restart-after-crash</c>.</summary>
    /// <param name="options">The command line of this run.</param>
    /// <returns>Whether Windows agreed.</returns>
    public static bool Enable(CommandLineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Switches.TryGetValue("data-root", out var root) || string.IsNullOrWhiteSpace(root))
        {
            return NativeMethods.RegisterApplicationRestart("--background", NotAfterUpdateOrReboot) == 0;
        }

        return options.Switches.ContainsKey("restart-after-crash")
            && NativeMethods.RegisterApplicationRestart($"--background --quick-look --data-root \"{root}\"", NotAfterUpdateOrReboot) == 0;
    }

    /// <summary>Quick Look is off: nothing has to come back.</summary>
    public static void Disable() => _ = NativeMethods.UnregisterApplicationRestart();
}
