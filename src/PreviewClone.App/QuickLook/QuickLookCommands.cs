using PreviewClone.App.Hosting;
using PreviewClone.QuickLook.Host;

namespace PreviewClone.App.QuickLook;

/// <summary>
/// Automated checks of Quick Look without a keyboard: <c>--data-root &lt;folder&gt; --quick-look-command "&lt;command&gt;"
/// --quick-look-answer &lt;file&gt;</c> sends a command to the App that runs with the same folder and <c>--quick-look</c>. The real App
/// has no such key and refuses commands.
/// </summary>
internal static class QuickLookCommands
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);

    /// <summary>Sends a command.</summary>
    /// <param name="options">The command line.</param>
    /// <param name="command">The command.</param>
    /// <returns>The exit code: 0 with an answer.</returns>
    public static int Send(CommandLineOptions options, string command)
    {
        if (!options.Switches.ContainsKey("data-root") || SingleInstance.GetKey(options with { Switches = new Dictionary<string, string>(options.Switches) { ["quick-look"] = "1" } }) is not { } key)
        {
            return 2;
        }

        var answer = InstanceChannel.SendAsync(key, new InstanceRequest([], Command: command), s_limit).GetAwaiter().GetResult();
        if (options.Switches.TryGetValue("quick-look-answer", out var file))
        {
            File.WriteAllText(file, answer ?? "no answer");
        }

        return answer is null ? 1 : 0;
    }
}
