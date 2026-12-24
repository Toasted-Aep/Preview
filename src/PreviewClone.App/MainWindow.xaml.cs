using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using PreviewClone.App.Canvas;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.App.Overlay;
using PreviewClone.App.Services;
using PreviewClone.App.ViewModels;
using PreviewClone.App.Views;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace PreviewClone.App;

/// <summary>
/// The shell window: unified 52 DIP title/toolbar row (custom title bar), flush full-height sidebar, canvas, tab strip
/// (2+ tabs), Markup row and the Alt-revealed menu bar (VISUAL-SPEC §1–§7).
/// </summary>
public sealed partial class MainWindow : Window, IShellHost
{
    private const double TitleRowHeight = 52;
    private const double SearchBreakpoint = 900;

    private readonly IServiceProvider _services;
    private readonly ILogger _logger;
    private readonly GlassPolicyMonitor _glassMonitor;
    private readonly HashSet<PreviewDocument> _drawn = [];
    private IGlassSurfaceHost? _glassHost;
    private bool _closeConfirmed;
    private bool _closing;
    private bool _closeFailed;
    private bool _altAlone;
    private bool _searchExpanded;
    private bool _searchCollapsed;
    private bool _lastZoomWasFit;
    private DataTransferManager? _shareManager;

    /// <summary>Initializes a new instance of the <see cref="MainWindow"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="session">The window session.</param>
    internal MainWindow(IServiceProvider services, WindowSession session)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = services.GetRequiredService<ILogger<MainWindow>>();
        _glassMonitor = services.GetRequiredService<GlassPolicyMonitor>();
        ViewModel = new ShellViewModel(services, session);
        InitializeComponent();
        ViewModel.Host = this;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        session.Hwnd = Hwnd;
        services.GetRequiredService<AppearanceService>().Attach(this, RootGrid);
        ConfigureChrome();
        ConfigureSidebar();
        ConfigureKeyboard();
        BuildMenus();
        BuildMarkupToolbar();
        CreateCanvas();
        InitializeM2Chrome();
        InitializeAi();
        InitializeForms();
        InitializeSignatures();
        Initialize3D();
        InitializePdfNotices();

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.ThumbnailSelectionSynced += (_, _) => SyncThumbnailSelection();
        ViewModel.ActiveDocumentChanged += (_, _) => OnActiveDocumentChanged();
        ViewModel.ImageNoticeChanged += (_, _) => UpdateImageNotice();
        ViewModel.Session.Tabs.CollectionChanged += (_, _) =>
        {
            RebuildTabs();
            ForgetClosedDocuments();
        };
        ViewModel.OutlineRows.CollectionChanged += (_, _) => UpdateSidebarEmptyText();
        ViewModel.Annotations.CollectionChanged += (_, _) => UpdateSidebarEmptyText();
        ViewModel.Bookmarks.CollectionChanged += (_, _) => UpdateSidebarEmptyText();
        RootGrid.Loaded += OnRootLoaded;
        RootGrid.ActualThemeChanged += (_, _) => OnThemeChanged();
        RootGrid.DragOver += OnWindowDragOver;
        RootGrid.Drop += OnWindowDrop;
        TitleBarRow.SizeChanged += (_, _) => UpdateTitleBarRegions();
        ToolbarPanel.SizeChanged += (_, _) => UpdateTitleBarRegions();
        TitleProxyButton.SizeChanged += (_, _) => UpdateTitleBarRegions();
        SidebarRoot.SizeChanged += (_, _) => UpdateTitleBarRegions();
        MenuBarHost.SizeChanged += (_, _) => UpdateTitleBarRegions();
        MainColumn.SizeChanged += (_, _) => UpdateSearchCollapse();
        Activated += OnWindowActivated;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;
        WelcomeLogo.Content = AppIcon.CreateLogo(112);
        UpdateWelcomeNote();
        ApplyToolbarItems();
        ApplySidebarMode();
    }

    /// <summary>Gets the window handle.</summary>
    public nint Hwnd { get; }

    /// <summary>Gets the window's view model.</summary>
    internal ShellViewModel ViewModel { get; }

    /// <inheritdoc />
    XamlRoot? IShellHost.XamlRoot => RootGrid.XamlRoot;

    /// <inheritdoc />
    ICanvasNavigator? IShellHost.Canvas => _canvas;

    /// <inheritdoc />
    IOverlayPresenter? IShellHost.OverlayPresenter => _overlayPresenter;

    /// <summary>Opens files in this window (used by the window manager for command-line and activation files).</summary>
    /// <param name="paths">The paths.</param>
    /// <param name="groupImages">Whether images share one group.</param>
    /// <returns>A task.</returns>
    internal async Task OpenFilesAsync(IEnumerable<string> paths, bool groupImages)
    {
        // Sheets (password, errors) need the XamlRoot: wait for the first load when called right after Activate.
        if (RootGrid.XamlRoot is null || !RootGrid.IsLoaded)
        {
            var loaded = new TaskCompletionSource();
            void OnLoaded(object s, RoutedEventArgs e) => loaded.TrySetResult();
            RootGrid.Loaded += OnLoaded;
            if (RootGrid.IsLoaded)
            {
                loaded.TrySetResult();
            }

            await loaded.Task;
            RootGrid.Loaded -= OnLoaded;
        }

        await ViewModel.OpenFilesAsync(paths, groupImages);
    }

    /// <inheritdoc />
    async Task<IReadOnlyList<string>> IShellHost.PickFilesToOpenAsync(IReadOnlyList<string> extensions)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker { ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        if (extensions.Count == 0)
        {
            picker.FileTypeFilter.Add("*");
        }

        foreach (var extension in extensions.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            picker.FileTypeFilter.Add(extension.StartsWith('.') ? extension : "." + extension);
        }

        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray() ?? [];
    }

    /// <inheritdoc />
    async Task<string?> IShellHost.PickSavePathAsync(string suggestedName, string extension, string typeLabel)
    {
        if (TakeTestSavePath() is { } testPath)
        {
            return testPath; // --3d-steps savepath:/saveas: (scripted runs never open the picker)
        }

        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = suggestedName };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        picker.FileTypeChoices.Add(string.IsNullOrWhiteSpace(typeLabel) ? extension : typeLabel, [extension]);
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    /// <inheritdoc />
    async Task<string?> IShellHost.PickFolderAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    /// <inheritdoc />
    Task<string?> IShellHost.PromptPasswordAsync(string fileName, bool wasIncorrect)
        => RootGrid.XamlRoot is { } root ? Sheets.PromptPasswordAsync(root, fileName, wasIncorrect) : Task.FromResult<string?>(null);

    /// <inheritdoc />
    Task<bool> IShellHost.ConfirmAlphaConversionAsync(string reason)
        => RootGrid.XamlRoot is { } root ? Sheets.ConfirmAlphaConversionAsync(root, reason) : Task.FromResult(false);

    /// <inheritdoc />
    Task IShellHost.ShowMessageAsync(string title, string message)
        => RootGrid.XamlRoot is { } root ? Sheets.ShowMessageAsync(root, title, message) : Task.CompletedTask;

    /// <inheritdoc />
    void IShellHost.FocusSearch()
    {
        if (_searchCollapsed)
        {
            _searchExpanded = true;
            ApplySearchLayout();
        }

        SearchBox.Focus(FocusState.Keyboard);
        SearchBox.SelectAll();
    }

    private void ConfigureChrome()
    {
        ExtendsContentIntoTitleBar = true;
        var titleBar = AppWindow.TitleBar;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        UpdateCaptionColors();
        try
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation(ex, "Mica is unavailable; using the solid window background.");
        }

        NativeMethods.ApplySmallCorners(Hwnd);
        try
        {
            var scale = NativeMethods.GetDpiForWindow(Hwnd) / 96.0;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var width = (int)Math.Min(1400 * scale, area.Width * 0.94);
            var height = (int)Math.Min(900 * scale, area.Height * 0.94);
            AppWindow.MoveAndResize(new RectInt32(area.X + ((area.Width - width) / 2), area.Y + ((area.Height - height) / 2), width, height));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Sizing the window failed.");
        }
    }

    /// <summary>Colours that are set from code, and depend on more than the theme, do not follow it by themselves.</summary>
    private void OnThemeChanged()
    {
        UpdateCaptionColors();
        ApplyScrollEdge(_scrollEdgeFor3D ? 1 : ViewModel.Session.Compositor.CanvasScrollOffsetY);
        UpdateTitleBand(_scrollEdgeFor3D);
        UpdateScrubber();
    }

    private void UpdateCaptionColors()
    {
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonForegroundColor = dark ? Colors.White : Color(0xFF, 0x1D, 0x1D, 0x1F);
        titleBar.ButtonInactiveForegroundColor = dark ? Color(0xFF, 0x98, 0x98, 0x9D) : Color(0xFF, 0x86, 0x86, 0x8B);
        titleBar.ButtonHoverBackgroundColor = dark ? Color(0x1F, 0xFF, 0xFF, 0xFF) : Color(0x14, 0x00, 0x00, 0x00);
        titleBar.ButtonHoverForegroundColor = titleBar.ButtonForegroundColor;
        titleBar.ButtonPressedBackgroundColor = dark ? Color(0x33, 0xFF, 0xFF, 0xFF) : Color(0x24, 0x00, 0x00, 0x00);
        titleBar.ButtonPressedForegroundColor = titleBar.ButtonForegroundColor;

        static Windows.UI.Color Color(byte a, byte r, byte g, byte b) => ColorHelper.FromArgb(a, r, g, b);
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (RootGrid.XamlRoot is { } root)
        {
            StartM2Services(root);
            _glassHost!.AppearanceChanged += (_, _) =>
            {
                ApplySidebarMaterial();
                ApplyScrollEdge(ViewModel.Session.Compositor.CanvasScrollOffsetY);
            };
            root.Changed += (_, _) =>
            {
                UpdateCaptionInset();
                UpdateTitleBarRegions();
            };
        }

        ApplySidebarMaterial();
        UpdateCaptionInset();
        UpdateTitleBarRegions();
        UpdateSearchCollapse();
        RebuildTabs();
        _canvas?.FocusCanvas();
    }

    private void UpdateCaptionInset()
    {
        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        var inset = AppWindow.TitleBar.RightInset / scale;
        CaptionColumn.Width = new GridLength(Math.Max(0, inset) + 12);
    }

    /// <summary>
    /// VISUAL-SPEC §1: the whole 52 DIP row is the caption (drag) region; every interactive control in it is a
    /// passthrough region.
    /// </summary>
    private void UpdateTitleBarRegions()
    {
        if (RootGrid.XamlRoot is not { } root || AppWindow is null)
        {
            return;
        }

        try
        {
            var scale = root.RasterizationScale;
            var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var top = MenuBarHost.Visibility == Visibility.Visible ? MenuBarHost.ActualHeight : 0;
            var caption = new RectInt32(0, (int)Math.Round(top * scale), (int)Math.Ceiling(RootGrid.ActualWidth * scale), (int)Math.Round(TitleRowHeight * scale));
            source.SetRegionRects(NonClientRegionKind.Caption, [caption]);

            var passthrough = new List<RectInt32>();
            void Add(FrameworkElement? element)
            {
                if (element is null || element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || !IsShown(element))
                {
                    return;
                }

                var bounds = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                passthrough.Add(new RectInt32(
                    (int)Math.Floor(bounds.X * scale),
                    (int)Math.Floor(bounds.Y * scale),
                    (int)Math.Ceiling(bounds.Width * scale),
                    (int)Math.Ceiling(bounds.Height * scale)));
            }

            Add(SidebarModePill);
            Add(HiddenSidebarPill);
            Add(TitleProxyButton);
            foreach (var child in ToolbarPanel.Children.OfType<FrameworkElement>())
            {
                Add(child);
            }

            if (MenuBarHost.Visibility == Visibility.Visible)
            {
                Add(MenuBarHost);
            }

            source.SetRegionRects(NonClientRegionKind.Passthrough, [.. passthrough]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Updating the title bar regions failed.");
        }

        static bool IsShown(FrameworkElement element)
        {
            for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is UIElement { Visibility: Visibility.Collapsed })
                {
                    return false;
                }
            }

            return true;
        }
    }

    private void ConfigureKeyboard()
    {
        RootGrid.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        var ctrl = VirtualKeyModifiers.Control;
        var ctrlShift = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
        var ctrlAlt = VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu;
        var none = VirtualKeyModifiers.None;
        Accel(VirtualKey.O, ctrl, () => Run(ViewModel.OpenCommand));
        Accel(VirtualKey.N, ctrl, () => Run(ViewModel.NewFromClipboardCommand));
        Accel(VirtualKey.S, ctrl, () => Run(ViewModel.SaveCommand));
        Accel(VirtualKey.S, ctrlShift, () => Run(ViewModel.SaveAsCommand));
        Accel(VirtualKey.W, ctrl, () => Run(ViewModel.CloseDocumentCommand));
        Accel(VirtualKey.P, ctrl, () => Run(ViewModel.PrintCommand));
        Accel(VirtualKey.Z, ctrl, () => Run(ViewModel.UndoCommand));
        Accel(VirtualKey.Y, ctrl, () => Run(ViewModel.RedoCommand));
        Accel(VirtualKey.Z, ctrlShift, () => Run(ViewModel.RedoCommand));
        Accel(VirtualKey.I, ctrl, () => Run(ViewModel.ToggleInspectorCommand));
        Accel(VirtualKey.K, ctrl, () => Run(ViewModel.CropCommand));
        Accel(VirtualKey.R, ctrl, () => Run(ViewModel.RotateRightCommand));
        Accel(VirtualKey.L, ctrl, () => Run(ViewModel.RotateLeftCommand));
        Accel(VirtualKey.Add, ctrl, () => Run(ViewModel.ZoomInCommand));
        Accel((VirtualKey)187, ctrl, () => Run(ViewModel.ZoomInCommand));
        Accel((VirtualKey)187, ctrlShift, () => Run(ViewModel.ZoomInCommand));
        Accel(VirtualKey.Subtract, ctrl, () => Run(ViewModel.ZoomOutCommand));
        Accel((VirtualKey)189, ctrl, () => Run(ViewModel.ZoomOutCommand));
        Accel(VirtualKey.Number0, ctrl, () => Run(ViewModel.ActualSizeCommand));
        Accel(VirtualKey.NumberPad0, ctrl, () => Run(ViewModel.ActualSizeCommand));
        Accel(VirtualKey.Number9, ctrl, () => Run(ViewModel.ZoomToFitCommand));
        Accel(VirtualKey.Multiply, ctrl, ZoomToSelection);
        Accel(VirtualKey.F, ctrl, () => Run(ViewModel.SearchCommand));
        Accel(VirtualKey.G, ctrlAlt, () => Run(ViewModel.GoToPageCommand));
        Accel(VirtualKey.F5, none, () => Run(ViewModel.SlideshowCommand));
        Accel(VirtualKey.F, ctrlShift, () => Run(ViewModel.SlideshowCommand));
        Accel(VirtualKey.F11, none, ToggleFullScreen);
        Accel(VirtualKey.Delete, none, () => Run(ViewModel.DeleteCommand));
        Accel(VirtualKey.A, ctrlShift, () => Run(ViewModel.ToggleMarkupCommand));
        Accel(VirtualKey.T, ctrlAlt, () => ViewModel.IsToolbarHidden = !ViewModel.IsToolbarHidden);
        Accel(VirtualKey.B, ctrlAlt, ToggleDocumentBackground);
        Accel((VirtualKey)188, ctrl, () => Run(ViewModel.SettingsCommand));
        Accel(VirtualKey.Number1, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.Hidden);
        Accel(VirtualKey.Number2, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.Thumbnails);
        Accel(VirtualKey.Number3, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.TableOfContents);
        Accel(VirtualKey.Number4, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.HighlightsAndNotes);
        Accel(VirtualKey.Number5, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.Bookmarks);
        Accel(VirtualKey.Number6, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.ContactSheet);
        Accel(VirtualKey.Number1, ctrl, () => ViewModel.LayoutMode = Core.Documents.PdfLayoutMode.ContinuousScroll);
        Accel(VirtualKey.Number2, ctrl, () => ViewModel.LayoutMode = Core.Documents.PdfLayoutMode.SinglePage);
        Accel(VirtualKey.Number3, ctrl, () =>
        {
            if (ViewModel.Is3D)
            {
                ZoomToSelection3D(); // M4-DESIGN §6: Zoom to Selection is Ctrl+3 for 3D documents.
            }
            else
            {
                ViewModel.LayoutMode = Core.Documents.PdfLayoutMode.TwoPages;
            }
        });
        Accel(VirtualKey.Number7, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.ObjectHierarchy);
        Accel(VirtualKey.Number8, ctrlAlt, () => ViewModel.SidebarMode = SidebarMode.Cameras);
        Accel(VirtualKey.D, ctrl, () => Run(ViewModel.AddBookmarkCommand));
        Accel(VirtualKey.C, ctrlAlt, () => Run(ViewModel.AdjustColorCommand));

        // Alt pressed and released alone toggles the menu bar (VISUAL-SPEC §5); Alt also flips Rotate.
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnRootKeyDown), true);
        RootGrid.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(OnRootKeyUp), true);
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _altAlone = false), true);
    }

    private void Accel(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            if (IsVersionHistoryOpen)
            {
                return; // The Version History browser covers the window; the hidden document takes no shortcuts.
            }

            if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or PasswordBox or NumberBox or RichEditBox
                && modifiers is VirtualKeyModifiers.None or VirtualKeyModifiers.Control && key is VirtualKey.Delete or VirtualKey.Z or VirtualKey.Y or VirtualKey.A)
            {
                return; // Let text editing keep its own shortcuts.
            }

            args.Handled = true;
            action();
        };
        RootGrid.KeyboardAccelerators.Add(accelerator);
    }

    private static void Run(System.Windows.Input.ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu)
        {
            if (!e.KeyStatus.WasKeyDown)
            {
                _altAlone = true;
            }

            ViewModel.IsAltDown = true;
            return;
        }

        _altAlone = false;
        if (Handle3DKey(e))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Escape && MenuBarHost.Visibility == Visibility.Visible)
        {
            SetMenuBarVisible(false);
        }
    }

    private void OnRootKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu))
        {
            return;
        }

        ViewModel.IsAltDown = false;
        if (_altAlone)
        {
            _altAlone = false;
            SetMenuBarVisible(MenuBarHost.Visibility != Visibility.Visible);
            e.Handled = true;
        }
    }

    private void SetMenuBarVisible(bool visible)
    {
        MenuBarHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && _menuBar?.Items.FirstOrDefault() is { } first)
        {
            first.Focus(FocusState.Keyboard);
        }

        UpdateTitleBarRegions();
    }

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            ViewModel.IsAltDown = false;
            _altAlone = false;
            FlushAutoSaveOnDeactivate();
        }
        else
        {
            _glassMonitor.Refresh();
        }

        _hdrGate?.OnActivated(args.WindowActivationState != WindowActivationState.Deactivated);

        ScrollEdgeLine.Opacity = args.WindowActivationState == WindowActivationState.Deactivated ? ScrollEdgeLine.Opacity * 0.6 : ScrollEdgeLine.Opacity;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.IsAltDown):
                RotateGlyphFlip.ScaleX = ViewModel.IsAltDown ? 1 : -1;
                break;
            case nameof(ShellViewModel.SidebarMode):
                ApplySidebarMode();
                break;
            case nameof(ShellViewModel.IsMarkupToolbarOpen):
                AnimateMarkupRow(ViewModel.IsMarkupToolbarOpen);
                break;
            case nameof(ShellViewModel.IsFormFillingOpen):
            case nameof(ShellViewModel.IsTabBarVisible):
                UpdateCanvasInsets();
                break;
            case nameof(ShellViewModel.Title):
                Title = ViewModel.HasDocument ? $"{ViewModel.Title} — Preview" : "Preview";
                UpdateTabHeaders();
                break;
            case nameof(ShellViewModel.OpeningFileName):
                UpdateOpeningStatus();
                break;
            case nameof(ShellViewModel.ToolbarItems):
                ApplyToolbarItems();
                break;
            case nameof(ShellViewModel.IsToolbarHidden):
                UpdateTitleBarRegions();
                break;
            case nameof(ShellViewModel.IsPdf):
            case nameof(ShellViewModel.HasDocument):
                ApplySidebarMode();
                break;
        }
    }

    /// <summary>What was uploaded for a document is of use until it is closed or moves to another window, not longer.</summary>
    private void ForgetClosedDocuments()
    {
        var open = ViewModel.Session.Tabs.SelectMany(t => t.Items).ToHashSet();
        foreach (var document in _drawn.Where(d => !open.Contains(d)).ToArray())
        {
            _drawn.Remove(document);
            _canvas?.ForgetDocument(document);
        }
    }

    private void OnActiveDocumentChanged()
    {
        _canvas?.SetDocument(ViewModel.ActiveDocument);
        ForgetClosedDocuments();
        if (ViewModel.ActiveDocument is { } active)
        {
            _drawn.Add(active);
        }

        _overlayPresenter?.SetDocument(ViewModel.ActiveDocument);
        _inspector?.SetDocument(ViewModel.ActiveDocument);
        UpdateTabHeaders();
        ApplySidebarMode();
        Apply3DChrome();
        UpdateImageNotice();
        UpdatePdfFormNotice();
    }

    private void AnimateMarkupRow(bool open)
    {
        if (!open)
        {
            MarkupRow.Visibility = Visibility.Collapsed;
            UpdateCanvasInsets();
            return;
        }

        MarkupRow.Visibility = Visibility.Visible;
        var slide = new DoubleAnimation
        {
            From = -44,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, MarkupRowSlide);
        Storyboard.SetTargetProperty(slide, "Y");
        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Begin();
        (_glassHost as D3D12GlassSurfaceHost)?.TrackAnimation(TimeSpan.FromMilliseconds(180));
        UpdateCanvasInsets();
    }

    private void UpdateCanvasInsets()
    {
        var top = TitleRowHeight
            + (ViewModel.IsTabBarVisible ? Math.Max(TabStrip.ActualHeight, 32) : 0)
            + (ViewModel.IsMarkupToolbarOpen || ViewModel.IsFormFillingOpen ? 44 : 0);
        _canvas?.SetTopInset(top);
        UpdateGlassBand();
        Update3DOverlays();
    }

    private void UpdateSearchCollapse()
    {
        var available = MainColumn.ActualWidth - CaptionColumn.ActualWidth - (HiddenSidebarPill.Visibility == Visibility.Visible ? HiddenSidebarPill.ActualWidth + 10 : 0);
        var toolbarWithPill = ToolbarPanel.ActualWidth + (_searchCollapsed ? SearchPill.Width - 32 : 0);
        var collapse = AppWindow.Size.Width / (RootGrid.XamlRoot?.RasterizationScale ?? 1.0) < SearchBreakpoint || available - toolbarWithPill < 150;
        if (collapse != _searchCollapsed)
        {
            _searchCollapsed = collapse;
            if (!collapse)
            {
                _searchExpanded = false;
            }

            ApplySearchLayout();
        }
    }

    private void ApplySearchLayout()
    {
        var showPill = !_searchCollapsed || _searchExpanded;
        var is3D = ViewModel.Is3D; // Text search does not apply to 3D scenes (the Object Hierarchy has its own filter).
        SearchPill.Visibility = showPill && !is3D ? Visibility.Visible : Visibility.Collapsed;
        SearchCircle.Visibility = showPill || is3D ? Visibility.Collapsed : Visibility.Visible;
        TitleProxyButton.Opacity = _searchCollapsed && _searchExpanded ? 0 : 1;
        UpdateTitleBarRegions();
    }

    private void OnSearchCircleClick(object sender, RoutedEventArgs e) => ((IShellHost)this).FocusSearch();

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
                RunGuarded(() => ViewModel.SearchAsync(backwards: shift), "Searching");
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                ViewModel.SearchText = string.Empty;
                RunGuarded(
                    async () =>
                    {
                        await ViewModel.SearchAsync();
                        _canvas?.FocusCanvas();
                    },
                    "Clearing the search");
                break;
        }
    }

    /// <summary>
    /// Runs an asynchronous UI action from an event handler; an exception escaping an <c>async void</c> handler would
    /// fail-fast the process (0xC000027B), so failures are logged instead.
    /// </summary>
    /// <param name="action">The action.</param>
    /// <param name="what">A short description for the log.</param>
    private async void RunGuarded(Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "{What} failed.", what);
        }
    }

    private void OnSearchLostFocus(object sender, RoutedEventArgs e)
    {
        if (_searchExpanded && string.IsNullOrEmpty(SearchBox.Text))
        {
            _searchExpanded = false;
            ApplySearchLayout();
        }
    }

    private void OnZoomFitClick(object sender, RoutedEventArgs e)
    {
        if (_canvas is null)
        {
            return;
        }

        if (_lastZoomWasFit)
        {
            _canvas.ZoomToActualSize();
        }
        else
        {
            _canvas.ZoomToFit();
        }

        _lastZoomWasFit = !_lastZoomWasFit;
    }

    private void ZoomToSelection()
    {
        if (ViewModel.Is3D)
        {
            ZoomToSelection3D();
            return;
        }

        if (_overlayPresenter?.Selection is { HasArea: true } selection && _canvas is not null)
        {
            _canvas.ZoomToDocumentRect(selection.PageIndex, selection.Bounds);
        }
    }

    private void ToggleFullScreen()
    {
        AppWindow.SetPresenter(AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen ? AppWindowPresenterKind.Default : AppWindowPresenterKind.FullScreen);
    }

    private void ToggleDocumentBackground()
    {
        _showDocumentBackground = !_showDocumentBackground;
        _canvas?.SetShowPageBackground(_showDocumentBackground);
    }

    private void OnMagnifyClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsMarkupToolbarOpen = true;
        ViewModel.Markup.SelectTool(MarkupTool.Magnify);
    }

    private void OnSelectionModeClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsMarkupToolbarOpen = true;
        ViewModel.Markup.SelectTool(MarkupTool.RectangularSelection);
    }

    private void OnPageNumberKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && int.TryParse(OptPageNumber.Text, out var page))
        {
            e.Handled = true;
            ViewModel.GoToPage(page - 1);
        }
    }

    private void ApplyToolbarItems()
    {
        var items = ViewModel.ToolbarItems;
        void Show(UIElement element, OptionalToolbarItem item) => element.Visibility = items.Contains(item) ? Visibility.Visible : Visibility.Collapsed;
        Show(OptActualSize, OptionalToolbarItem.ActualSize);
        Show(OptZoomToFit, OptionalToolbarItem.ZoomToFit);
        Show(OptBack, OptionalToolbarItem.BackForward);
        Show(OptForward, OptionalToolbarItem.BackForward);
        Show(OptPageNumber, OptionalToolbarItem.PageNumber);
        Show(OptSlideshow, OptionalToolbarItem.Slideshow);
        Show(OptMagnify, OptionalToolbarItem.Magnify);
        Show(OptSelectionMode, OptionalToolbarItem.SelectionMode);
        Show(OptPrint, OptionalToolbarItem.Print);
        OptionalCapsule.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateTitleBarRegions();
    }

    private void UpdateWelcomeNote()
    {
        if (ViewModel.SupportedExtensions.Count == 0)
        {
            WelcomeEngineNote.Text = "No document engines are registered in this build yet.";
            WelcomeEngineNote.Visibility = Visibility.Visible;
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (!_internalDrag && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Open";
            e.Handled = true;
        }
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (_internalDrag || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>().Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
            deferral.Complete();
            deferral = null;
            await ViewModel.OpenFilesAsync(paths);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Dropping files failed.");
        }
        finally
        {
            deferral?.Complete();
        }
    }

    private void OnShareDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        var paths = _shareFiles ?? (ViewModel.ActiveDocument?.FilePath is { } active ? [active] : []);
        if (paths.Count == 0 || !paths.All(File.Exists))
        {
            args.Request.FailWithDisplayText(_shareFiles is null ? "Save the document before sharing it." : "The exported file no longer exists.");
            return;
        }

        var deferral = args.Request.GetDeferral();
        args.Request.Data.Properties.Title = Path.GetFileName(paths[0]);
        args.Request.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var inner = request.GetDeferral();
            try
            {
                var files = new List<IStorageItem>(paths.Count);
                foreach (var path in paths)
                {
                    files.Add(await StorageFile.GetFileFromPathAsync(path));
                }

                request.SetData(files);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Sharing {Path} failed.", paths[0]);
            }
            finally
            {
                inner.Complete();
            }
        });
        deferral.Complete();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed)
        {
            return;
        }

        args.Cancel = true;
        _ = RequestCloseAsync();
    }

    /// <summary>
    /// Closes the window after asking about unsaved changes. The title bar, Alt+F4 and File &gt; Close Window all come through
    /// here: <see cref="Window.Close"/> alone raises no Closing event, so it would drop unsaved changes without a question.
    /// </summary>
    /// <returns><see langword="false"/> when the window stays open.</returns>
    internal async Task<bool> RequestCloseAsync()
    {
        if (_closing || _closeConfirmed)
        {
            // The question about unsaved changes may be on screen: a second request must not ask again or close behind it.
            _logger.LogDebug("Closing the window: already asked.");
            return _closeConfirmed;
        }

        _closing = true;
        ViewModel.BeginClosing(StopSlowPdfForClosing);
        _logger.LogDebug("Closing the window: asked.");
        try
        {
            // Leave the Closing event before anything else: for an unedited image every step below completes at once, and the
            // window would be destroyed inside its own event handler.
            await Task.Delay(1);
            StopSlowPdfForClosing();
            await CloseVersionHistoryAsync();
            if (!await ViewModel.PrepareCloseAsync())
            {
                _logger.LogDebug("Closing the window: cancelled.");
                return false;
            }

            _closeConfirmed = true;
            _logger.LogDebug("Closing the window: confirmed.");
            await ViewModel.DisposeDocumentsAsync();
            _logger.LogDebug("Closing the window: documents released.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closeConfirmed && !_closeFailed && ViewModel.HasUnsavedChanges)
            {
                // Nothing was saved or discarded yet: keep the window and its edits. A second request closes it.
                _closeFailed = true;
                _logger.LogError(ex, "Closing the window failed; it stays open because it has unsaved changes.");
                return false;
            }

            _logger.LogWarning(ex, "Closing the window failed; closing anyway.");
            _closeConfirmed = true;
        }
        finally
        {
            _closing = false;
            ViewModel.EndClosing();
        }

        Close();
        _logger.LogDebug("Closing the window: Close returned.");
        return true;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _logger.LogDebug("Window closed: releasing its parts.");
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ReleasePdfNotices();
        CloseAuxiliaryWindows();
        _canvas?.Dispose();
        _overlayPresenter?.Dispose();
        if (_shareManager is not null)
        {
            _shareManager.DataRequested -= OnShareDataRequested;
        }

        StopM2Services();
        if (_glassHost is not null)
        {
            GlassHosts.Unregister(_glassHost);
            (_glassHost as IDisposable)?.Dispose();
        }

        ViewModel.Dispose();
        _logger.LogDebug("Window closed: done.");
    }
}
