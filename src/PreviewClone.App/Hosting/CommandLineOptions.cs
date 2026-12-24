using Microsoft.UI.Xaml;

namespace PreviewClone.App.Hosting;

/// <summary>
/// The parsed command line: files to open at launch and the optional <c>--theme light|dark</c> switch that forces the
/// application theme (used by screenshot tests).
/// </summary>
/// <param name="Files">The full paths of the files to open, in order.</param>
/// <param name="Theme">The forced theme, or <see langword="null"/> to follow the system.</param>
public sealed record CommandLineOptions(IReadOnlyList<string> Files, ApplicationTheme? Theme)
{
    // M3: --save-behaviour explicit|auto overrides Settings › General › Default Save Behaviour for this run.
    // M3: --ai select-all|select-lines:N|removebg|consent|settings drives the on-device AI screenshots (MainWindow.ApplyAiSwitches).
    private static readonly string[] ValueSwitches = ["--windows-mode-key", "--sidebar", "--menu", "--tool", "--scroll", "--adjustments", "--glass-intensity", "--save-behaviour", "--ai", "--forms", "--sign", "--vault-root", "--data-root", "--clipboard-capture", "--e2e",
        // M4: 3D screenshot switches (MainWindow.Apply3DSwitchesSoon).
        "--3d-renderer", "--3d-environment", "--3d-exposure", "--3d-select", "--3d-camera", "--3d-time", "--3d-orbit", "--3d-gizmo", "--3d-popover",
        // M4 app-edit: scripted edit steps (MainWindow.Run3DStepsAsync).
        "--3d-steps",
        // Finish step: dark-aware highlight live-update check (MainWindow.ApplyDarkHighlightSwitches).
        "--dark-highlight-steps",
        // Finish step: per-frame image markup and HDR markup colour check (MainWindow.ApplyFrameMarkupSwitches).
        "--frame-markup-steps",
        // Finish fix step: stage a redaction over a text before the search/redaction check (MainWindow.ApplySearchStepSwitches).
        "--search-steps",
        // Gaps step: markup under the translucent toolbar (MainWindow.ApplyToolbarMarkupSwitches).
        "--toolbar-markup-steps",
        // Gaps step: the largest picture buffer in bytes, to check the behaviour at the limit with small pictures (App.xaml.cs).
        "--image-buffer-limit",
        // M5: sends a command to a running App that was started with --quick-look (QuickLook/QuickLookCommands.cs), and the file for its answer.
        "--quick-look-command", "--quick-look-answer"];

    // Screenshot / test flags without a value (M2: --dark turns on PDF Dark Appearance, --adjust opens Adjust Color).
    // M3: --versions opens the Version History browser for the first document.
    private static readonly string[] FlagSwitches = ["--markup", "--dark", "--adjust", "--no-transparency", "--versions", "--3d-photoreal", "--3d-play", "--3d-inspector", "--3d-simulate-arm64",
        // Finish step: the Version History browser behaves as on a PC without the 3D preview renderer (placeholder check).
        "--3d-preview-unavailable",
        // M5: start without a window (used at sign-in), and Quick Look in a run with --data-root.
        "--background", "--quick-look", "--restart-after-crash"];

    /// <summary>
    /// Gets the screenshot-test switches: <c>--sidebar &lt;mode&gt;</c>, <c>--menu view|sidebar</c>, <c>--markup</c> (value "1"),
    /// <c>--tool &lt;MarkupTool or MarkupShape name&gt;</c>, <c>--dark</c>, <c>--adjust</c>, <c>--scroll &lt;DIPs&gt;</c> and
    /// <c>--adjustments Exposure=0.5;Saturation=0.3</c>, <c>--glass-intensity &lt;0..1&gt;</c> and <c>--no-transparency</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Switches { get; init; } = new Dictionary<string, string>();

    /// <summary>Parses the arguments (without the executable path).</summary>
    /// <param name="args">The arguments.</param>
    /// <returns>The options; unknown switches are ignored.</returns>
    public static CommandLineOptions Parse(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var files = new List<string>();
        var switches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ApplicationTheme? theme = null;
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var arg = e.Current?.Trim() ?? string.Empty;
            if (arg.Length == 0)
            {
                continue;
            }

            if (arg.StartsWith("--theme", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg.Contains('=') ? arg[(arg.IndexOf('=') + 1)..] : (e.MoveNext() ? e.Current : null);
                theme = value?.Trim().ToLowerInvariant() switch
                {
                    "light" => ApplicationTheme.Light,
                    "dark" => ApplicationTheme.Dark,
                    _ => theme,
                };
                continue;
            }

            if (ValueSwitches.Any(v => arg.StartsWith(v, StringComparison.OrdinalIgnoreCase)))
            {
                var name = arg.Contains('=') ? arg[..arg.IndexOf('=')] : arg;
                var value = arg.Contains('=') ? arg[(arg.IndexOf('=') + 1)..] : (e.MoveNext() ? e.Current : null);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    switches[name.TrimStart('-')] = value.Trim();
                }

                continue;
            }

            if (FlagSwitches.Any(f => string.Equals(arg, f, StringComparison.OrdinalIgnoreCase)))
            {
                switches[arg.TrimStart('-').ToLowerInvariant()] = "1";
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal) || arg.StartsWith('-') && arg.Length <= 3)
            {
                continue;
            }

            try
            {
                files.Add(Path.GetFullPath(arg.Trim('"')));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a path: ignore.
            }
        }

        return new CommandLineOptions(files, theme) { Switches = switches };
    }
}
