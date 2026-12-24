using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using Windows.Graphics;

namespace PreviewClone.App.Views;

/// <summary>Settings window with the four panes of SPEC §9 (General, Images, PDF, 3D), bound to <see cref="IPreferencesStore"/>.</summary>
internal sealed partial class SettingsWindow : Window
{
    private readonly IPreferencesStore _store;
    private readonly ILogger _logger;
    private readonly Services.ShellStateStore? _shellState;
    private float? _pendingIntensity;
    private bool _savingIntensity;
    private readonly SelectorBar _panes = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _content = new() { Spacing = 6, Padding = new Thickness(24, 12, 24, 24), MaxWidth = 720 };
    private readonly Grid _root = new();

    /// <summary>Initializes a new instance of the <see cref="SettingsWindow"/> class.</summary>
    /// <param name="store">The preferences store.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="shellState">The shell state store (HDR switch), or <see langword="null"/>.</param>
    /// <param name="ai">The on-device AI shell (Settings › General › On-device AI), or <see langword="null"/>.</param>
    public SettingsWindow(IPreferencesStore store, ILogger<SettingsWindow> logger, Services.ShellStateStore? shellState = null, Ai.AiShell? ai = null)
    {
        _shellState = shellState;
        AttachAi(ai);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Title = "Settings";
        var appearance = App.Current.Services.GetRequiredService<Services.AppearanceService>();
        foreach (var (name, glyph) in new[] { ("General", ""), ("Images", ""), ("PDF", ""), ("3D", "") })
        {
            _panes.Items.Add(new SelectorBarItem { Text = name, Tag = name, Icon = new FontIcon { Glyph = glyph } });
        }

        _panes.SelectionChanged += (_, _) => ShowPane();
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(_panes);
        var scroller = new ScrollViewer { Content = _content };
        Grid.SetRow(scroller, 1);
        _root.Children.Add(scroller);
        Content = _root;
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _root.FollowTheme(() => _root.Background = ThemeResources.Brush(_root, "SolidBackgroundFillColorBaseBrush"));
            _logger.LogDebug(ex, "Mica is unavailable for Settings.");
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = NativeMethods.GetDpiForWindow(hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(720 * scale), (int)(620 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
        }

        appearance.Attach(this, _root);
        _panes.SelectedItem = _panes.Items[0];
    }

    private void ShowPane()
    {
        _content.Children.Clear();
        var prefs = _store.Current;
        switch (_panes.SelectedItem?.Tag as string)
        {
            case "Images":
                _content.Children.Add(Card(
                    "Opening files",
                    "How several images opened together are shown.",
                    Choice(["Open groups of files in the same window", "Open each file in its own window"], prefs.ImageOpenPolicy == OpenGroupingPolicy.GroupInOneWindow ? 0 : 1,
                        i => Update(p => p with { ImageOpenPolicy = i == 0 ? OpenGroupingPolicy.GroupInOneWindow : OpenGroupingPolicy.SeparateWindows }))));
                _content.Children.Add(Card(
                    "Define 100% scale as",
                    "What Actual Size (Ctrl+0) means for images.",
                    Choice(["1 image pixel equals 1 screen pixel", "Size on screen equals size on printout"], prefs.ImageScale100Mode == ScaleMode.PixelPerPoint ? 0 : 1,
                        i => Update(p => p with { ImageScale100Mode = i == 0 ? ScaleMode.PixelPerPoint : ScaleMode.PhysicalSize }))));
                _content.Children.Add(Card(
                    "HDR",
                    "Show HDR photos and gain-map images with the display’s extra brightness while the window is active (View › HDR Display).",
                    Toggle(!(_shellState?.Current.HdrDisabled ?? false), on => _shellState?.Update(s => s with { HdrDisabled = !on }))));
                break;
            case "PDF":
                _content.Children.Add(Card("Opening documents", "Reopen PDFs at the page you last viewed.",
                    Toggle(prefs.PdfRememberLastPage, on => Update(p => p with { PdfRememberLastPage = on }))));
                _content.Children.Add(Card("Default layout", "How pages are arranged when a PDF opens.",
                    Choice(["Continuous Scroll", "Single Page", "Two Pages"], (int)prefs.PdfDefaultLayout, i => Update(p => p with { PdfDefaultLayout = (PdfLayoutMode)i }))));
                _content.Children.Add(Card("Define 100% scale as", "What Actual Size (Ctrl+0) means for PDFs.",
                    Choice(["1 point equals 1 screen point", "Size on screen equals size on printout"], prefs.PdfScale100Mode == ScaleMode.PixelPerPoint ? 0 : 1,
                        i => Update(p => p with { PdfScale100Mode = i == 0 ? ScaleMode.PixelPerPoint : ScaleMode.PhysicalSize }))));
                _content.Children.Add(Card("Use logical page numbers", "Show page labels defined by the document (i, ii, 1, 2…).",
                    Toggle(prefs.PdfUseLogicalPageNumbers, on => Update(p => p with { PdfUseLogicalPageNumbers = on }))));
                _content.Children.Add(Card("Smooth text and line art", "Anti-alias text and vector graphics.",
                    Toggle(prefs.PdfSmoothTextAndLineArt, on => Update(p => p with { PdfSmoothTextAndLineArt = on }))));
                _content.Children.Add(Card("Add name to annotations", "Record your name on new highlights and notes.",
                    Toggle(prefs.PdfAddAuthorName, on => Update(p => p with { PdfAddAuthorName = on }))));
                var author = new TextBox { Width = 240, Text = prefs.AnnotationAuthorName ?? string.Empty, PlaceholderText = Environment.UserName };
                author.LostFocus += (_, _) => Update(p => p with { AnnotationAuthorName = string.IsNullOrWhiteSpace(author.Text) ? null : author.Text.Trim() });
                _content.Children.Add(Card("Author name", "Used when “Add name to annotations” is on.", author));
                _content.Children.Add(Card(
                    "Dark Appearance",
                    "Turn it on per document with View › Use Dark Appearance for PDF: pages, text and diagrams go dark while photos keep their colours. Printing and export always use the original appearance.",
                    new TextBlock { Text = "Per document", VerticalAlignment = VerticalAlignment.Center }.WithBrush("SecondaryTextBrush")));
                break;
            case "3D":
                // M4-DESIGN §6: the 3D pane (renderer and environment for newly opened scenes, ground grid).
                _content.Children.Add(Card(
                    "Default renderer",
                    "The renderer a 3D scene opens with. A renderer that is unavailable on this PC falls back to Direct3D 12 (PBR); the Appearance popover switches per document.",
                    Choice(["Direct3D 12 (PBR)", "OpenUSD Storm", "Raytracer (DXR)"], (int)prefs.Default3DRenderer, i => Update(p => p with { Default3DRenderer = (RendererBackend3D)i }))));
                _content.Children.Add(Card(
                    "Default environment",
                    "The procedural lighting environment for new 3D documents and for Photoreal rendering.",
                    Choice(["Studio", "Neutral", "Outdoor", "Stage Lights"], (int)prefs.Default3DEnvironment, i => Update(p => p with { Default3DEnvironment = (Core.Abstractions.Scene3D.EnvironmentPreset)i }))));
                _content.Children.Add(Card(
                    "Show grid",
                    "Draws the infinite ground grid, aligned to the scene's up axis.",
                    Toggle(prefs.Scene3DShowGrid, on => Update(p => p with { Scene3DShowGrid = on }))));
                break;
            default:
                var appearance = Choice(["Same as Windows", "Light", "Dark"], (int)prefs.Appearance, i => Update(p => p with { Appearance = (AppAppearance)i }));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(appearance, "Appearance");
                _content.Children.Add(Card(
                    "Appearance",
                    "Makes the app and its logo light or dark. The icon in the taskbar always matches the taskbar.",
                    appearance));
                var useTheme = prefs.WindowBackdropColor == PreviewPreferences.Default.WindowBackdropColor;
                var colorPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var themeToggle = new CheckBox { Content = "Match the theme", IsChecked = useTheme };
                var picker = new DropDownButton { Content = "Colour", IsEnabled = !useTheme };
                var colorPicker = new ColorPicker { IsAlphaEnabled = false, Color = prefs.WindowBackdropColor.ToColor() };
                colorPicker.ColorChanged += (_, e) => Update(p => p with { WindowBackdropColor = e.NewColor.ToColorRgba() with { A = 255 } });
                picker.Flyout = new Flyout { Content = colorPicker };
                themeToggle.Click += (_, _) =>
                {
                    picker.IsEnabled = themeToggle.IsChecked != true;
                    if (themeToggle.IsChecked == true)
                    {
                        Update(p => p with { WindowBackdropColor = PreviewPreferences.Default.WindowBackdropColor });
                    }
                };
                colorPanel.Children.Add(themeToggle);
                colorPanel.Children.Add(picker);
                _content.Children.Add(Card("Window background", "The canvas colour behind pages and images.", colorPanel));
                // M3-DESIGN §8: Default Save Behaviour (explicit Save or Auto-Save); Versions/VersioningShell applies it to open documents.
                var saveBehaviour = Choice(
                    ["Ask to keep changes (explicit Save)", "Auto-Save with local versions"],
                    prefs.IsAutoSaveDefault ? 1 : 0,
                    i => Update(p => p with { DefaultSaveBehavior = i == 1 ? Core.Documents.PersistenceMode.AutoSaveWithLocalSnapshots : Core.Documents.PersistenceMode.ExplicitSave }));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(saveBehaviour, "Default Save Behaviour");
                _content.Children.Add(Card(
                    "Default Save Behaviour",
                    "Auto-Save saves silently after you edit, switch windows or close. Earlier versions stay in File › Revert To; staged redactions always need an explicit Save.",
                    saveBehaviour));
                AddVersionHistoryCard();
                var intensity = new Slider { Width = 200, Minimum = 0, Maximum = 1, StepFrequency = 0.05, Value = prefs.LiquidGlassIntensity };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(intensity, "Liquid Glass Intensity");
                intensity.ValueChanged += (_, e) => SaveIntensity((float)e.NewValue);
                _content.Children.Add(Card(
                    "Liquid Glass Intensity",
                    "From tinted and frosted to ultraclear refraction of the toolbar glass. Transparency effects off, High Contrast or Energy Saver switch to solid capsules.",
                    intensity));
                AddQuickLookCards(prefs);
                _content.Children.Add(new Border { Height = 12 });
                AddAiCards(prefs);
                AddFormsAndSignatureCards();
                break;
        }
    }

    private static SettingsCard Card(string header, string description, FrameworkElement control, string? milestone = null)
    {
        var card = new SettingsCard { Header = header, Description = description, Content = control };
        if (milestone is not null)
        {
            ToolTipService.SetToolTip(card, milestone);
        }

        return card;
    }

    private static ComboBox Choice(string[] options, int selected, Action<int> changed, bool enabled = true)
    {
        var combo = new ComboBox { MinWidth = 260, IsEnabled = enabled };
        foreach (var option in options)
        {
            combo.Items.Add(option);
        }

        combo.SelectedIndex = Math.Clamp(selected, 0, options.Length - 1);
        combo.SelectionChanged += (_, _) => changed(combo.SelectedIndex);
        return combo;
    }

    private static ToggleSwitch Toggle(bool on, Action<bool> changed)
    {
        var toggle = new ToggleSwitch { IsOn = on };
        toggle.Toggled += (_, _) => changed(toggle.IsOn);
        return toggle;
    }

    /// <summary>
    /// Live-updates the Liquid Glass intensity while the slider moves: saves are coalesced (one in flight, the latest value
    /// follows), and every save raises the store's change event the glass policy listens to.
    /// </summary>
    private async void SaveIntensity(float value)
    {
        _pendingIntensity = value;
        if (_savingIntensity)
        {
            return;
        }

        _savingIntensity = true;
        try
        {
            while (_pendingIntensity is { } next)
            {
                _pendingIntensity = null;
                await _store.SaveAsync((_store.Current with { LiquidGlassIntensity = next }).Sanitize());
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Saving the Liquid Glass intensity failed.");
        }
        finally
        {
            _savingIntensity = false;
        }
    }

    private async void Update(Func<PreviewPreferences, PreviewPreferences> change)
    {
        try
        {
            await _store.SaveAsync(change(_store.Current).Sanitize());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Saving preferences failed.");
        }
    }
}
