using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Canvas;
using PreviewClone.App.Hosting;
using PreviewClone.App.Overlay;
using PreviewClone.App.Services;
using PreviewClone.App.Views;
using PreviewClone.Core.Abstractions.Preferences;

namespace PreviewClone.App;

/// <summary>Canvas, overlay presenter and auxiliary windows (Inspector, Settings, Slideshow).</summary>
public sealed partial class MainWindow
{
    private CanvasHost? _canvas;
    private IOverlayPresenter? _overlayPresenter;
    private InspectorWindow? _inspector;
    private SettingsWindow? Settings => _services.GetRequiredService<Hosting.WindowManager>().Settings;
    private SlideshowWindow? _slideshow;

    /// <inheritdoc />
    void IShellHost.ToggleInspector()
    {
        if (_inspector is not null)
        {
            _inspector.Close();
            return;
        }

        _inspector = new InspectorWindow(_services, ViewModel.Session);
        _inspector.Closed += (_, _) =>
        {
            _inspector = null;
            ViewModel.Session.IsInspectorOpen = false;
        };
        _inspector.LiveText = LiveText;
        _inspector.SetDocument(ViewModel.ActiveDocument);
        ViewModel.Session.IsInspectorOpen = true;
        _inspector.Activate();
    }

    /// <inheritdoc />
    void IShellHost.ShowSettings() => _services.GetRequiredService<Hosting.WindowManager>().ShowSettings();

    /// <inheritdoc />
    void IShellHost.StartSlideshow()
    {
        if (ViewModel.ActiveDocument is null)
        {
            return;
        }

        _slideshow?.Close();
        var items = ViewModel.ActiveGroup is { Items.Count: > 1 } group ? group.Items.ToArray() : [ViewModel.ActiveDocument];
        var start = Array.IndexOf(items, ViewModel.ActiveDocument);
        _slideshow = new SlideshowWindow(_services.GetRequiredService<EngineServices>(), items, Math.Max(0, start), ViewModel.CurrentPageIndex);
        _slideshow.Closed += (_, _) => _slideshow = null;
        _slideshow.Activate();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _startupMenuTimer;

    /// <summary>Applies the screenshot-test switches (<c>--sidebar</c>, <c>--markup</c>, <c>--menu</c>).</summary>
    /// <param name="switches">The switches, or <see langword="null"/>.</param>
    internal void ApplyStartupSwitches(IReadOnlyDictionary<string, string>? switches)
    {
        if (switches is null || switches.Count == 0)
        {
            return;
        }

        if (switches.TryGetValue("sidebar", out var sidebar))
        {
            ViewModel.SidebarMode = sidebar.ToLowerInvariant() switch
            {
                "hidden" => Core.Session.SidebarMode.Hidden,
                "toc" => Core.Session.SidebarMode.TableOfContents,
                "highlights" => Core.Session.SidebarMode.HighlightsAndNotes,
                "bookmarks" => Core.Session.SidebarMode.Bookmarks,
                "contact" => Core.Session.SidebarMode.ContactSheet,
                "hierarchy" => Core.Session.SidebarMode.ObjectHierarchy,
                "cameras" => Core.Session.SidebarMode.Cameras,
                _ => Core.Session.SidebarMode.Thumbnails,
            };
        }

        if (switches.ContainsKey("markup"))
        {
            ViewModel.IsMarkupToolbarOpen = true;
        }

        if (switches.TryGetValue("tool", out var tool))
        {
            // Screenshot/markup test switch: a MarkupShape name picks the Shape tool with that shape.
            ViewModel.IsMarkupToolbarOpen = true;
            if (Enum.TryParse<MarkupShape>(tool, ignoreCase: true, out var shape))
            {
                ViewModel.Markup.SelectShape(shape);
            }
            else if (Enum.TryParse<MarkupTool>(tool, ignoreCase: true, out var markupTool))
            {
                ViewModel.Markup.SelectTool(markupTool);
            }
        }

        ApplyM2Switches(switches);
        ApplyVersionSwitches(switches);
        ApplyAiSwitches(switches);
        ApplyFormsSwitches(switches);
        ApplySignatureSwitches(switches);
        ApplyE2ESwitches(switches);
        ApplyDarkHighlightSwitches(switches);
        ApplyFrameMarkupSwitches(switches);
        ApplySearchStepSwitches(switches);
        ApplyToolbarMarkupSwitches(switches);
        Apply3DSwitches(switches);

        if (switches.TryGetValue("menu", out var menu))
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Helpers.UiThread.Guard(() =>
            {
                if (string.Equals(menu, "sidebar", StringComparison.OrdinalIgnoreCase))
                {
                    OnSidebarPillClick(ViewModel.IsSidebarVisible ? SidebarModePill : HiddenSidebarPill, new RoutedEventArgs());
                }
                else if (_menuBar is not null)
                {
                    SetMenuBarVisible(true);

                    // The items have no visual tree until the revealed bar has been laid out: expand on a short timer.
                    var timer = _startupMenuTimer = DispatcherQueue.CreateTimer();
                    timer.Interval = TimeSpan.FromMilliseconds(700);
                    timer.IsRepeating = true;
                    var attempts = 0;
                    timer.Tick += (t, _) => Helpers.UiThread.Guard(() =>
                    {
                        // Test switch: keep the menu open for ~8 s (activation changes during startup light-dismiss it).
                        var open = RootGrid.XamlRoot is { } root && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0;
                        if (++attempts > 12)
                        {
                            t.Stop();
                            _startupMenuTimer = null;
                            return;
                        }

                        if (open)
                        {
                            return;
                        }

                        var item = _menuBar.Items.FirstOrDefault(i => string.Equals(i.Title, menu, StringComparison.OrdinalIgnoreCase));
                        if (item is not null && Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(item) is Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider expander)
                        {
                            expander.Expand();
                        }
                    });
                    timer.Start();
                }
            }));
        }
    }

    private void CloseAuxiliaryWindows()
    {
        _inspector?.Close();
        _slideshow?.Close();
    }

    private void CreateCanvas()
    {
        _canvas = new CanvasHost(_services.GetRequiredService<EngineServices>(), _services.GetRequiredService<IPreferencesStore>(), _services.GetRequiredService<ILogger<CanvasHost>>());
        CanvasHostSlot.Children.Add(_canvas);
        _canvas.RendererFailed += (_, message) =>
        {
            CanvasErrorBar.Message = message;
            CanvasErrorBar.IsOpen = true;
        };
        _canvas.CurrentPageChanged += (_, _) => ViewModel.OnCanvasPageChanged(_canvas.CurrentPageIndex);
        _canvas.ScrollOffsetChanged += (_, offset) => ApplyScrollEdge(offset);

        try
        {
            var factory = _services.GetService<IOverlayPresenterFactory>() ?? new NullOverlayPresenterFactory();
            _overlayPresenter = factory.Create();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Creating the overlay presenter failed; markup drawing is unavailable.");
            _overlayPresenter = new NullOverlayPresenter();
        }

        _canvas.AttachOverlay(_overlayPresenter);
        _overlayPresenter.SetToolState(ViewModel.Markup.ToolState);
        ViewModel.Markup.ToolStateChanged += (_, state) => _canvas?.SetOverlayInputActive(state.Tool != MarkupTool.None);
        UpdateCanvasInsets();
    }

    /// <summary>VISUAL-SPEC §4: the top scroll-edge separation becomes stronger once the content is scrolled.</summary>
    private void ApplyScrollEdge(double offset)
    {
        // With Liquid Glass the renderer draws the scroll-edge band under the toolbar; otherwise the M1 band is used.
        var scrolled = offset > 0.5 && _glassHost is not { IsRefractionActive: true };
        ViewModel.Session.Compositor.CanvasScrollOffsetY = Math.Max(0, offset);
        ScrollEdgeLine.Opacity = scrolled ? 1 : 0;
        TitleBarRow.Background = scrolled
            ? Helpers.ThemeResources.Brush(RootGrid, "ToolbarRowScrolledBrush")
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _glassHost?.SetCanvasScrollOffset(offset);
    }
}
