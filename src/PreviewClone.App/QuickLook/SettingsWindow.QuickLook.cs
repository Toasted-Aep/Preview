using System.Diagnostics;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.QuickLook.Host;

namespace PreviewClone.App.Views;

/// <summary>Settings &gt; General &gt; Quick Look (Milestone 5, section 7).</summary>
internal sealed partial class SettingsWindow
{
    private FrameworkElement? _quickLookHeader;

    /// <summary>Shows Settings &gt; General at the Quick Look section, once the window has been drawn.</summary>
    internal void ShowQuickLook()
    {
        _panes.SelectedItem = _panes.Items[0];
        _quickLookHeader?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
    }

    private void AddQuickLookCards(PreviewPreferences prefs)
    {
        _quickLookHeader = new TextBlock { Text = "Quick Look", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], Margin = new Thickness(1, 18, 0, 4) };
        AutomationProperties.SetHeadingLevel(_quickLookHeader, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        _content.Children.Add(_quickLookHeader);
        var others = new List<Control>();
        _content.Children.Add(Switch(
            "Enable Quick Look in File Explorer",
            "Select a file and press Space or Ctrl+Y to look at it; Alt+Space or Ctrl+Alt+Y fills the screen. Preview Clone then stays in memory when its last window is closed, without an icon in the taskbar.",
            prefs.QuickLookEnabled,
            on =>
            {
                others.ForEach(c => c.IsEnabled = on);
                Update(p => p with { QuickLookEnabled = on });
            }));
        Add(SignInCard());
        Add(Switch("Auto-close Quick Look when clicking outside", "Otherwise the window stays open behind the program you go to.", prefs.QuickLookClosesOutside, on => Update(p => p with { QuickLookClosesOutside = on })));
        Add(Switch("Inspect ZIP and archive contents in Quick Look", "Lists the files in an archive. Nothing is unpacked.", prefs.QuickLookInspectsArchives, on => Update(p => p with { QuickLookInspectsArchives = on })));
        Add(Switch(
            "Enable Windows IPreviewHandler fallback for third-party file types",
            "Shows the previews of other programs for files that Preview Clone cannot show itself. Windows runs them in a process of their own.",
            prefs.QuickLookUsesPreviewHandlers,
            on => Update(p => p with { QuickLookUsesPreviewHandlers = on })));
        Add(ExcludedCard(prefs));

        void Add(Control card)
        {
            card.IsEnabled = prefs.QuickLookEnabled;
            others.Add(card);
            _content.Children.Add(card);
        }
    }

    private static SettingsCard Switch(string header, string description, bool on, Action<bool> changed)
    {
        var toggle = Toggle(on, changed);
        AutomationProperties.SetName(toggle, header);
        return Card(header, description, toggle);
    }

    private SettingsCard SignInCard()
    {
        const string Description = "So that the keys work right after you sign in. No window opens.";
        var start = new SignInStart(App.Current.Options);
        var toggle = new ToggleSwitch { IsEnabled = false };
        AutomationProperties.SetName(toggle, "Start Quick Look silently at Windows sign-in");
        var windows = new HyperlinkButton { Content = "Windows settings", NavigateUri = new Uri("ms-settings:startupapps"), Visibility = Visibility.Collapsed };
        var card = Card("Start Quick Look silently at Windows sign-in", Description, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { windows, toggle } });
        var isShowing = false;
        toggle.Toggled += (_, _) =>
        {
            if (!isShowing)
            {
                Run(() => start.SetAsync(toggle.IsOn));
            }
        };
        Run(start.GetAsync);
        return card;

        async void Run(Func<Task<SignInStartState>> action)
        {
            var state = SignInStartState.Unavailable;
            try
            {
                state = await action();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "The start at sign-in could not be read or changed.");
            }

            isShowing = true;
            toggle.IsOn = state == SignInStartState.On;
            isShowing = false;
            toggle.IsEnabled = state is SignInStartState.On or SignInStartState.Off;
            windows.Visibility = Ui.Visible(state == SignInStartState.OffInWindows);
            card.Description = state switch
            {
                SignInStartState.OffInWindows => "You turned this off in Windows (Apps > Startup). It can only be turned on again there.",
                SignInStartState.Unavailable => "This cannot be changed here.",
                _ => Description,
            };
        }
    }

    private SettingsExpander ExcludedCard(PreviewPreferences prefs)
    {
        var expander = new SettingsExpander
        {
            Header = "Excluded applications",
            Description = "Quick Look ignores its keys in the file windows of these programs, for example because they have a preview of their own.",
            IsExpanded = prefs.QuickLookExcludedPrograms.Count > 0,
        };
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center }.WithBrush("SecondaryTextBrush");
        expander.Content = count;
        var entry = new SettingsCard { Header = "Add a program" };
        var box = new AutoSuggestBox { Width = 260, PlaceholderText = "Program, such as photoshop.exe" };
        AutomationProperties.SetName(box, "Program to exclude");
        box.GotFocus += (_, _) => Suggest();
        box.TextChanged += (_, e) =>
        {
            if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                Suggest();
            }
        };
        box.QuerySubmitted += (_, e) => Add(e.ChosenSuggestion as string ?? e.QueryText);
        var add = new Button { Content = "Add" };
        add.Click += (_, _) => Add(box.Text);
        entry.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { box, add } };
        expander.ItemsHeader = entry;
        Show(prefs.QuickLookExcludedPrograms);
        return expander;

        void Suggest() => box.ItemsSource = RunningPrograms().Where(p => p.Contains(box.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();

        void Add(string program)
        {
            var name = Path.GetFileName(program.Trim().Trim('"'));
            if (name.Length == 0)
            {
                return;
            }

            name = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
            box.Text = string.Empty;
            Change([.. _store.Current.QuickLookExcludedPrograms.Where(p => !p.Equals(name, StringComparison.OrdinalIgnoreCase)), name]);
        }

        void Change(IReadOnlyList<string> programs)
        {
            Update(p => p with { QuickLookExcludedPrograms = programs });
            Show(programs);
        }

        void Show(IReadOnlyList<string> programs)
        {
            count.Text = programs.Count switch { 0 => "None", 1 => "1 program", var n => $"{n} programs" };
            var items = new List<object>();
            foreach (var program in programs)
            {
                var remove = new Button { Content = "Remove" };
                AutomationProperties.SetName(remove, "Remove " + program);
                remove.Click += (_, _) => Change([.. _store.Current.QuickLookExcludedPrograms.Where(p => !p.Equals(program, StringComparison.OrdinalIgnoreCase))]);
                items.Add(new SettingsCard { Header = program, Content = remove });
            }

            expander.Items = items; // the expander does not follow changes of the same list reliably
        }
    }

    /// <summary>Lists the programs with a window, without Explorer: there Quick Look has its place.</summary>
    private static SortedSet<string> RunningPrograms()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && process.MainWindowHandle != 0 && !process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    {
                        names.Add(process.ProcessName + ".exe");
                    }
                }
                catch (InvalidOperationException)
                {
                    // It has just ended.
                }
            }
        }

        return names;
    }
}
