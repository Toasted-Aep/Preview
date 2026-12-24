using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppLifecycle;
using PreviewClone.App.Interop;
using Windows.ApplicationModel.Activation;

namespace PreviewClone.App.Hosting;

/// <summary>
/// The documents Windows starts the App with. The App that runs from its folder gets them on the command line; the installed one
/// gets them, all in one start, from Windows ("Open with" in Explorer).
/// </summary>
internal static class ActivationFiles
{
    private const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE

    /// <summary>Returns whether Windows started the installed App at sign-in.</summary>
    /// <returns><see langword="true"/> for the startup task.</returns>
    public static bool IsSignIn()
    {
        var length = 0;
        return NativeMethods.GetCurrentPackageFullName(ref length, 0) != NoPackage
            && AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.StartupTask };
    }

    /// <summary>Adds the files of an installed App's start to those of the command line.</summary>
    /// <param name="commandLine">The files on the command line.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>All files, each once.</returns>
    public static IReadOnlyList<string> Get(IReadOnlyList<string> commandLine, ILogger logger)
    {
        var length = 0;
        if (NativeMethods.GetCurrentPackageFullName(ref length, 0) == NoPackage)
        {
            return commandLine;
        }

        try
        {
            if (AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.File, Data: IFileActivatedEventArgs { Files: { } files } })
            {
                return [.. commandLine.Concat(files.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p))).Distinct(StringComparer.OrdinalIgnoreCase)];
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or InvalidCastException)
        {
            logger.LogWarning(ex, "The files the App was started with could not be read.");
        }

        return commandLine;
    }
}
