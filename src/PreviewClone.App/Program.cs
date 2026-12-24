using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using PreviewClone.App.Hosting;

namespace PreviewClone.App;

/// <summary>The entry point.</summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var options = CommandLineOptions.Parse(args);
        if (options.Switches.TryGetValue("quick-look-command", out var command))
        {
            return QuickLook.QuickLookCommands.Send(options, command);
        }

        using var instance = SingleInstance.Acquire(options);
        if (instance is null)
        {
            return 0; // the running App opens the files
        }

        Application.Start(start =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(options, instance);
        });
        return 0;
    }
}
