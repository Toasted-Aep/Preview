using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Scene3D;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Core.Session;
using Windows.System;
using GlassCapsule = PreviewClone.App.Glass.GlassCapsule;

namespace PreviewClone.App;

/// <summary>
/// Milestone 4 window chrome for 3D documents (M4-DESIGN §6): the 3D variant of the floating toolbar (camera menu, Appearance
/// popover, Move/Rotate/Scale gizmo modes), the animation scrubber capsule, the stage-warning and fork InfoBars, the locked
/// camera badge, the 3D shortcuts (Space, W/E/R/Q, Esc, Ctrl+0, Ctrl+3) and the 3D screenshot/test switches.
/// </summary>
public sealed partial class MainWindow
{
    private static readonly (RendererBackend3D Backend, string Label)[] Renderers =
    [
        (RendererBackend3D.Direct3D12Pbr, "Direct3D 12 (PBR)"),
        (RendererBackend3D.OpenUsdStorm, "OpenUSD Storm"),
        (RendererBackend3D.Raytracer, "Raytracer (DXR)"),
    ];

    private static readonly (EnvironmentPreset Preset, string Label)[] Environments =
    [
        (EnvironmentPreset.Studio, "Studio"),
        (EnvironmentPreset.Neutral, "Neutral"),
        (EnvironmentPreset.Outdoor, "Outdoor"),
        (EnvironmentPreset.StageLights, "Stage Lights"),
    ];

    private GlassCapsule? _scene3DCapsule;
    private Button? _cameraMenuButton;
    private Button? _appearanceButton;
    private ToggleButton? _gizmoMove;
    private ToggleButton? _gizmoRotate;
    private ToggleButton? _gizmoScale;
    private GlassCapsule? _scrubberCapsule;
    private FontIcon? _playGlyph;
    private Slider? _timeSlider;
    private TextBlock? _timeText;
    private FontIcon? _loopGlyph;
    private InfoBar? _scene3DWarningBar;
    private InfoBar? _scene3DNoticeBar;
    private Border? _lockBadge;
    private TextBlock? _lockBadgeText;
    private Scene3DDocumentView? _view3D;
    private bool _syncingScrubber;
    private bool _scrollEdgeFor3D;
    private IReadOnlyDictionary<string, string>? _pending3DSwitches;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _switchTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _popoverTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _noticeTimer;

    private Scene3DViewport? Viewport3D => _canvas?.Viewport3D;

    private static bool IsKeyDown(VirtualKey key)
        => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private static FontIcon Glyph(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size, FontFamily = IconFont };

    private void Initialize3D()
    {
        BuildScene3DCapsule();
        BuildScrubber();
        BuildScene3DOverlays();
        if (_canvas is not null)
        {
            _canvas.Viewport3D.ActiveViewChanged += (_, _) => OnViewport3DChanged();
            _canvas.Viewport3D.FrameRequested += (_, _) => UpdateScrubber();
        }

        ViewModel.AutoSaveConflict += (_, message) => ShowScene3DNotice(message);
        ViewModel.Scene3DNotice += (_, message) => ShowScene3DNotice(message);
        InitializeScene3DSidebar();
        InitializeScene3DEditing();
        Apply3DChrome();
    }

    private void BuildScene3DCapsule()
    {
        _cameraMenuButton = new Button { Style = (Style)Application.Current.Resources["CapsuleButtonStyle"], Width = 44 };
        _cameraMenuButton.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { Glyph("\uE722"), Glyph("\uE70D", 9) } };
        ToolTipService.SetToolTip(_cameraMenuButton, "Camera");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_cameraMenuButton, "Camera");
        _cameraMenuButton.Click += (_, _) => ShowCameraMenu();

        _appearanceButton = new Button { Style = (Style)Application.Current.Resources["CapsuleButtonStyle"], Content = Glyph("\uE706") };
        ToolTipService.SetToolTip(_appearanceButton, "Appearance");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_appearanceButton, "Appearance");
        _appearanceButton.Click += (_, _) => ShowAppearancePopover();

        ToggleButton Gizmo(string glyph, string tip, TransformGizmoMode mode)
        {
            var button = new ToggleButton { Style = (Style)Application.Current.Resources["CapsuleToggleButtonStyle"], Content = Glyph(glyph) };
            ToolTipService.SetToolTip(button, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
            button.Click += (_, _) => SetGizmoMode(button.IsChecked == true ? mode : TransformGizmoMode.None);
            return button;
        }

        _gizmoMove = Gizmo("\uE7C2", "Move (W)", TransformGizmoMode.Translate);
        _gizmoRotate = Gizmo("\uE7AD", "Rotate (E)", TransformGizmoMode.Rotate);
        _gizmoScale = Gizmo("\uE740", "Scale (R)", TransformGizmoMode.Scale);
        var separator = new Border { Width = 1, Height = 16, Margin = new Thickness(2, 0, 2, 0) }.WithBrush("SidebarSeparatorBrush");
        _scene3DCapsule = new GlassCapsule { Visibility = Visibility.Collapsed };
        _scene3DCapsule.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { _cameraMenuButton, _appearanceButton, separator, _gizmoMove, _gizmoRotate, _gizmoScale },
        });
        ToolbarPanel.Children.Insert(ToolbarPanel.Children.IndexOf(InfoShareCapsule), _scene3DCapsule);
    }

    private void BuildScrubber()
    {
        var play = new Button { Style = (Style)Application.Current.Resources["CapsuleButtonStyle"] };
        _playGlyph = Glyph("\uE768", 14);
        play.Content = _playGlyph;
        ToolTipService.SetToolTip(play, "Play (Space) — Alt-click plays once");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(play, "Play");
        play.Click += (_, _) => _view3D?.TogglePlay(once: IsKeyDown(VirtualKey.Menu));
        _timeSlider = new Slider { Width = 260, Minimum = 0, Maximum = 1, StepFrequency = 0.01, VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false, Margin = new Thickness(6, 0, 10, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_timeSlider, "Timeline");
        _timeSlider.ValueChanged += (_, e) =>
        {
            if (!_syncingScrubber)
            {
                _view3D?.Scrub(e.NewValue);
            }
        };
        _timeText = new TextBlock { FontSize = 11, MinWidth = 96, VerticalAlignment = VerticalAlignment.Center }.WithBrush("GlyphBrush");
        _loopGlyph = Glyph("\uE8EE", 12);
        _loopGlyph.Margin = new Thickness(0, 0, 12, 0);
        _loopGlyph.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(_loopGlyph, "Loops (Alt-click Play to play once)");
        _scrubberCapsule = new GlassCapsule
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 22),
            Height = 36,
            CornerRadius = new CornerRadius(18),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_scrubberCapsule, "Animation");
        _scrubberCapsule.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Padding = new Thickness(2, 0, 2, 0),
            Children = { play, _timeSlider, _timeText, _loopGlyph },
        });
        CanvasArea.Children.Insert(CanvasArea.Children.IndexOf(CanvasErrorBar), _scrubberCapsule);
    }

    private void BuildScene3DOverlays()
    {
        _scene3DWarningBar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsClosable = true,
            IsOpen = false,
            Title = "Scene warnings",
            MaxWidth = 640,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _scene3DWarningBar.CloseButtonClick += (_, _) => _view3D?.DismissWarnings();
        _scene3DNoticeBar = new InfoBar
        {
            Severity = InfoBarSeverity.Informational,
            IsClosable = true,
            IsOpen = false,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 0, 16, 72),
        };
        _lockBadgeText = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
        _lockBadge = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Padding = new Thickness(10, 4, 12, 4),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xB3, 0x1D, 0x1D, 0x1F)),
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { new FontIcon { Glyph = "\uE72E", FontSize = 12, FontFamily = IconFont, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) }, _lockBadgeText },
            },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_lockBadge, "Camera locked");
        var index = CanvasArea.Children.IndexOf(CanvasErrorBar);
        CanvasArea.Children.Insert(index, _lockBadge);
        CanvasArea.Children.Insert(index, _scene3DNoticeBar);
        CanvasArea.Children.Insert(index, _scene3DWarningBar);
    }

    /// <summary>Shows the 3D chrome for a 3D document and the 2D chrome otherwise (called on every active-document change).</summary>
    private void Apply3DChrome()
    {
        var is3D = ViewModel.Is3D;
        var view = is3D ? ViewModel.Scene3DView : null;
        if (!ReferenceEquals(view, _view3D))
        {
            if (_view3D is not null)
            {
                _view3D.PropertyChanged -= OnView3DPropertyChanged;
                _view3D.SceneChanged -= OnView3DSceneChanged;
                _view3D.SelectionChanged -= OnView3DSelectionChanged;
                _view3D.Forked -= OnView3DForked;
                _view3D.LeftCamera -= OnView3DLeftCamera;
                _view3D.ViewState.PropertyChanged -= OnView3DStateChanged;
            }

            _view3D = view;
            if (view is not null)
            {
                view.PropertyChanged += OnView3DPropertyChanged;
                view.SceneChanged += OnView3DSceneChanged;
                view.SelectionChanged += OnView3DSelectionChanged;
                view.Forked += OnView3DForked;
                view.LeftCamera += OnView3DLeftCamera;
                view.ViewState.PropertyChanged += OnView3DStateChanged;
            }

            Rebuild3DSidebar();
        }

        HighlightCapsule.Visibility = is3D ? Visibility.Collapsed : Visibility.Visible;
        PrimaryCapsule.Visibility = is3D ? Visibility.Collapsed : Visibility.Visible;
        MarkupCapsuleCircle.Visibility = is3D ? Visibility.Collapsed : Visibility.Visible;
        if (_scene3DCapsule is not null)
        {
            _scene3DCapsule.Visibility = is3D ? Visibility.Visible : Visibility.Collapsed;
        }

        ApplySearchLayout();
        if (is3D != _scrollEdgeFor3D)
        {
            // The 3D frame always lies under the toolbar row: keep the scroll-edge band on so the title stays legible.
            _scrollEdgeFor3D = is3D;
            ApplyScrollEdge(is3D ? 1 : ViewModel.Session.Compositor.CanvasScrollOffsetY);
        }

        UpdateTitleBand(is3D);
        Update3DOverlays();
        UpdateGizmoButtons();
        UpdateScrubber();
        UpdateTitleBarRegions();
        if (is3D && _pending3DSwitches is { } switches && view is not null)
        {
            _pending3DSwitches = null;
            Apply3DSwitchesSoon(switches);
        }
    }

    private void Update3DOverlays()
    {
        var view = _view3D;
        var top = (_canvas?.TopInset ?? TitleRowHeight) + 10;
        if (_scene3DWarningBar is not null)
        {
            var warnings = view?.VisibleWarnings ?? [];
            _scene3DWarningBar.Margin = new Thickness(16, top, 16, 0);
            _scene3DWarningBar.Message = warnings.Count switch
            {
                0 => string.Empty,
                1 => warnings[0],
                <= 3 => string.Join(Environment.NewLine, warnings),
                _ => string.Join(Environment.NewLine, warnings.Take(3)) + Environment.NewLine + string.Format(CultureInfo.CurrentCulture, "…and {0} more.", warnings.Count - 3),
            };
            _scene3DWarningBar.IsOpen = warnings.Count > 0;
        }

        if (_lockBadge is not null && _lockBadgeText is not null)
        {
            var locked = view is { IsCameraLocked: true };
            _lockBadge.Margin = new Thickness(16, top, 0, 0);
            _lockBadge.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            _lockBadgeText.Text = locked && view!.ActiveCamera is { } camera ? $"{Core.Scene3D.ScenePath.GetName(camera.Path)} is locked" : "Camera locked";
        }

        if (_scene3DNoticeBar is not null && view is null)
        {
            _scene3DNoticeBar.IsOpen = false;
        }
    }

    private void UpdateScrubber()
    {
        if (_scrubberCapsule is null || _timeSlider is null || _timeText is null || _playGlyph is null || _loopGlyph is null)
        {
            return;
        }

        var clock = _view3D?.Clock;
        var show = clock is { HasAnimation: true } && ViewModel.Is3D;
        _scrubberCapsule.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            return;
        }

        _syncingScrubber = true;
        try
        {
            if (_timeSlider.Minimum != clock!.StartTimeCode || _timeSlider.Maximum != clock.EndTimeCode)
            {
                _timeSlider.Minimum = clock.StartTimeCode;
                _timeSlider.Maximum = clock.EndTimeCode;
                _timeSlider.StepFrequency = Math.Max(0.01, (clock.EndTimeCode - clock.StartTimeCode) / 1000.0);
            }

            _timeSlider.Value = clock.CurrentTimeCode;
        }
        finally
        {
            _syncingScrubber = false;
        }

        _timeText.Text = string.Format(CultureInfo.CurrentCulture, "{0:0.#} · {1:0.00} / {2:0.00} s", clock.CurrentTimeCode, clock.TimeCodeToSeconds(clock.CurrentTimeCode), clock.DurationSeconds);
        _playGlyph.Glyph = clock.IsPlaying ? "\uE769" : "\uE768";
        _loopGlyph.Glyph = clock.IsPlaying && clock.PlayOnce ? "\uE8ED" : "\uE8EE";
        _loopGlyph.Foreground = clock.IsPlaying
            ? Helpers.ThemeResources.Brush(RootGrid, "AccentTextFillColorPrimaryBrush")
            : Helpers.ThemeResources.Brush(RootGrid, "SecondaryTextBrush");
    }

    /// <summary>
    /// The procedural sky behind the title block is light grey in both themes: back the title and subtitle with the
    /// toolbar-row tint so the secondary subtitle stays legible (VISUAL-SPEC §1 secondary text contrast).
    /// </summary>
    private void UpdateTitleBand(bool is3D)
    {
        if (is3D && Helpers.ThemeResources.Lookup(RootGrid, "ToolbarRowScrolledBrush") is SolidColorBrush band)
        {
            TitleProxyButton.Background = new SolidColorBrush(band.Color with { A = 0xC8 });
        }
        else
        {
            TitleProxyButton.ClearValue(Control.BackgroundProperty);
        }
    }

    private void UpdateGizmoButtons()
    {
        var mode = _view3D?.ViewState.GizmoMode ?? TransformGizmoMode.None;
        if (_gizmoMove is not null && _gizmoRotate is not null && _gizmoScale is not null)
        {
            _gizmoMove.IsChecked = mode == TransformGizmoMode.Translate;
            _gizmoRotate.IsChecked = mode == TransformGizmoMode.Rotate;
            _gizmoScale.IsChecked = mode == TransformGizmoMode.Scale;
        }
    }

    private void SetGizmoMode(TransformGizmoMode mode)
    {
        if (_view3D is { } view)
        {
            view.ViewState.GizmoMode = mode;
            view.Invalidate();
        }

        UpdateGizmoButtons();
    }

    private void OnViewport3DChanged()
    {
        Apply3DChrome();
        _appearanceFlyoutRefresh?.Invoke();
    }

    private void OnView3DPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Scene3DDocumentView.StatusText):
                ViewModel.Refresh3DState();
                break;
            case nameof(Scene3DDocumentView.VisibleWarnings):
            case nameof(Scene3DDocumentView.IsCameraLocked):
            case nameof(Scene3DDocumentView.ActiveCameraPath):
                Update3DOverlays();
                SyncCameraCards();
                break;
            case nameof(Scene3DDocumentView.Clock):
                UpdateScrubber();
                break;
        }
    }

    private void OnView3DStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Scene3DViewState.GizmoMode))
        {
            UpdateGizmoButtons();
        }
    }

    private void OnView3DSceneChanged(object? sender, SceneChange change)
    {
        ViewModel.Refresh3DState();
        Update3DOverlays();
        On3DSceneChangedForSidebar(change);
        _inspector?.Refresh3D();
    }

    private void OnView3DSelectionChanged(object? sender, EventArgs e)
    {
        Sync3DSelection();
        On3DSelectionChangedForEditing();
    }

    private void OnView3DForked(object? sender, EventArgs e) => ShowScene3DNotice(Scene3DEditPolicy.ForkNotice);

    private void OnView3DLeftCamera(object? sender, string camera)
        => ShowScene3DNotice($"You are now in the viewport camera. “{camera}” has not moved.");

    /// <summary>Shows a brief informational notice over the 3D canvas (fork notice, view-only reason).</summary>
    /// <param name="message">The message.</param>
    internal void ShowScene3DNotice(string message)
    {
        if (_scene3DNoticeBar is null)
        {
            return;
        }

        _scene3DNoticeBar.Message = message;
        _scene3DNoticeBar.IsOpen = true;
        _noticeTimer ??= DispatcherQueue.CreateTimer();
        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromSeconds(5);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick -= OnNoticeTimerTick;
        _noticeTimer.Tick += OnNoticeTimerTick;
        _noticeTimer.Start();
    }

    private void OnNoticeTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_scene3DNoticeBar is not null)
        {
            _scene3DNoticeBar.IsOpen = false;
        }
    }

    /// <summary>Runs a 3D edit and reports a failure (view-only documents say why).</summary>
    private async Task Run3DEditAsync(Func<Scene3DDocumentView, Task> edit)
    {
        if (_view3D is not { } view)
        {
            return;
        }

        try
        {
            await edit(view);
        }
        catch (InvalidOperationException ex)
        {
            ShowScene3DNotice(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ViewModel.ReportFailureAsync("The change couldn’t be made.", ex);
        }
    }

    private void ShowCameraMenu()
    {
        if (_view3D is not { } view || _cameraMenuButton is null)
        {
            return;
        }

        var flyout = BuildCameraMenu(view);
        flyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;

        // Drawn inside the window like the Appearance popover (it always fits under the toolbar).
        flyout.ShouldConstrainToRootBounds = true;
        flyout.ShowAt(_cameraMenuButton);
    }

    private MenuFlyout BuildCameraMenu(Scene3DDocumentView view)
    {
        var flyout = new MenuFlyout();
        var perspective = new RadioMenuFlyoutItem { Text = "Viewport Perspective", GroupName = "camera3d", IsChecked = view.ViewState.IsViewportCameraActive };
        perspective.Click += (_, _) => view.LookThrough(null);
        flyout.Items.Add(perspective);
        var cameras = view.Snapshot.Cameras;
        if (cameras.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            foreach (var camera in cameras)
            {
                var path = camera.Path;
                var item = new RadioMenuFlyoutItem
                {
                    Text = Core.Scene3D.ScenePath.GetName(path) + (camera.Kind == CameraKind.Immersive ? " (Immersive)" : string.Empty),
                    GroupName = "camera3d",
                    IsChecked = view.ActiveCameraPath == path,
                };
                if (camera.IsLocked)
                {
                    item.Icon = Glyph("\uE72E", 14);
                }

                ToolTipService.SetToolTip(item, path);
                item.Click += (_, _) => view.LookThrough(path);
                flyout.Items.Add(item);
            }
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        var add = new MenuFlyoutItem { Text = "Add Camera at Viewpoint", Icon = Glyph("\uE710", 14) };
        add.Click += (_, _) => _ = Run3DEditAsync(v => v.AddCameraAtViewpointAsync(CameraKind.Standard, Viewport3D?.Aspect ?? 16.0 / 9));
        flyout.Items.Add(add);
        var immersive = new MenuFlyoutItem { Text = "Add Immersive Camera at Viewpoint" };
        immersive.Click += (_, _) => _ = Run3DEditAsync(v => v.AddCameraAtViewpointAsync(CameraKind.Immersive, Viewport3D?.Aspect ?? 16.0 / 9));
        flyout.Items.Add(immersive);
        return flyout;
    }

    private Action? _appearanceFlyoutRefresh;

    private void ShowAppearancePopover()
    {
        if (_view3D is not { } view || _appearanceButton is null)
        {
            return;
        }

        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, Content = BuildAppearancePanel(view) };
        flyout.Closed += (_, _) => _appearanceFlyoutRefresh = null;
        flyout.ShowAt(_appearanceButton);
    }

    /// <summary>
    /// The Appearance popover (M4-DESIGN §6): Exposure (EV −5…+5), Gamma (1.0–3.0), Photoreal (disables Renderer and
    /// Environment), the Renderer picker (each backend disabled with its reason when unavailable), the Environment picker and
    /// Shadow Distance (only for the Raytracer with Photoreal off).
    /// </summary>
    private StackPanel BuildAppearancePanel(Scene3DDocumentView view)
    {
        var panel = new StackPanel { Width = 290, Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = "Appearance", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 0, 0, 4) });

        (Slider Slider, TextBlock Value) LabeledSlider(string label, double min, double max, double step, double value, Func<double, string> format)
        {
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock { Text = label, FontSize = 12 });
            var text = new TextBlock { Text = format(value), FontSize = 12, Foreground = Helpers.ThemeResources.Brush(RootGrid, "SecondaryTextBrush") };
            Grid.SetColumn(text, 1);
            header.Children.Add(text);
            var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step, Value = value, IsThumbToolTipEnabled = false };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, label);
            panel.Children.Add(header);
            panel.Children.Add(slider);
            return (slider, text);
        }

        var exposure = LabeledSlider("Exposure", -5, 5, 0.1, view.Appearance.Exposure, v => string.Format(CultureInfo.CurrentCulture, "{0:+0.0;−0.0;0.0} EV", v));
        exposure.Slider.ValueChanged += (_, e) =>
        {
            view.Appearance = view.Appearance with { Exposure = Math.Round(e.NewValue, 2) };
            exposure.Value.Text = string.Format(CultureInfo.CurrentCulture, "{0:+0.0;−0.0;0.0} EV", e.NewValue);
        };
        var gamma = LabeledSlider("Gamma", 1, 3, 0.05, view.Appearance.Gamma, v => v.ToString("0.00", CultureInfo.CurrentCulture));
        gamma.Slider.ValueChanged += (_, e) =>
        {
            view.Appearance = view.Appearance with { Gamma = Math.Round(e.NewValue, 2) };
            gamma.Value.Text = e.NewValue.ToString("0.00", CultureInfo.CurrentCulture);
        };

        var photoreal = new ToggleSwitch { Header = "Photoreal", IsOn = view.Appearance.PhotorealRendering, OnContent = "On", OffContent = "Off" };
        ToolTipService.SetToolTip(photoreal, "Progressive full-quality path tracing with the stage lights and the default environment.");
        panel.Children.Add(photoreal);

        var rendererBox = new ComboBox { Header = "Renderer", HorizontalAlignment = HorizontalAlignment.Stretch };
        var reasons = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Helpers.ThemeResources.Brush(RootGrid, "SecondaryTextBrush") };
        var environmentBox = new ComboBox { Header = "Environment", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (_, label) in Environments)
        {
            environmentBox.Items.Add(new ComboBoxItem { Content = label });
        }

        environmentBox.SelectedIndex = Array.FindIndex(Environments, e => e.Preset == view.Environment);
        panel.Children.Add(rendererBox);
        panel.Children.Add(reasons);
        panel.Children.Add(environmentBox);
        var (shadow, shadowValue) = LabeledSlider("Shadow Distance", 0, 100, 1, ShadowSliderFromDistance(view.Appearance.ShadowDistance), _ => FormatShadowDistance(view.Appearance.ShadowDistance));
        var shadowHeader = (FrameworkElement)panel.Children[^2];
        shadowHeader.Margin = new Thickness(0, 6, 0, 0);

        var reset = new HyperlinkButton { Content = "Reset to Defaults", Padding = new Thickness(0, 4, 0, 0) };
        panel.Children.Add(reset);

        var syncing = false;
        void Refresh()
        {
            syncing = true;
            try
            {
                var settings = view.Appearance;
                rendererBox.Items.Clear();
                var lines = new List<string>();
                foreach (var (backend, label) in Renderers)
                {
                    string? reason = null;
                    var available = Viewport3D?.IsBackendAvailable(backend, out reason) ?? backend == RendererBackend3D.Direct3D12Pbr;
                    var item = new ComboBoxItem { Content = label, IsEnabled = available };
                    if (!available && reason is not null)
                    {
                        ToolTipService.SetToolTip(item, reason);
                        lines.Add($"{label}: {reason}");
                    }

                    rendererBox.Items.Add(item);
                }

                rendererBox.SelectedIndex = Array.FindIndex(Renderers, r => r.Backend == view.Backend);
                rendererBox.IsEnabled = settings.IsRendererSelectable;
                environmentBox.IsEnabled = settings.IsRendererSelectable;
                reasons.Text = settings.PhotorealRendering
                    ? "Photoreal uses the path tracer with the stage lights and the default environment (Settings › 3D)."
                    : string.Join(Environment.NewLine, lines);
                reasons.Visibility = reasons.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                var shadowEnabled = settings.IsShadowDistanceEnabled(view.Backend);
                shadow.IsEnabled = shadowEnabled;
                shadowValue.Text = FormatShadowDistance(settings.ShadowDistance);
                shadowHeader.Opacity = shadowEnabled ? 1 : 0.5;
                ToolTipService.SetToolTip(shadow, shadowEnabled ? "Limits the shadow-ray length in scene units." : "Available for the Raytracer with Photoreal off.");
                photoreal.IsOn = settings.PhotorealRendering;
                exposure.Slider.Value = settings.Exposure;
                gamma.Slider.Value = settings.Gamma;
                shadow.Value = ShadowSliderFromDistance(settings.ShadowDistance);
                environmentBox.SelectedIndex = Array.FindIndex(Environments, e => e.Preset == view.Environment);
            }
            finally
            {
                syncing = false;
            }
        }

        photoreal.Toggled += (_, _) =>
        {
            if (!syncing)
            {
                view.Appearance = view.Appearance with { PhotorealRendering = photoreal.IsOn };
                Refresh();
            }
        };
        rendererBox.SelectionChanged += (_, _) =>
        {
            if (!syncing && rendererBox.SelectedIndex >= 0)
            {
                view.Backend = Renderers[rendererBox.SelectedIndex].Backend;
                Refresh();
            }
        };
        environmentBox.SelectionChanged += (_, _) =>
        {
            if (!syncing && environmentBox.SelectedIndex >= 0)
            {
                view.Environment = Environments[environmentBox.SelectedIndex].Preset;
            }
        };
        shadow.ValueChanged += (_, e) =>
        {
            if (!syncing)
            {
                view.Appearance = view.Appearance with { ShadowDistance = ShadowDistanceFromSlider(e.NewValue) };
                shadowValue.Text = FormatShadowDistance(view.Appearance.ShadowDistance);
            }
        };
        reset.Click += (_, _) =>
        {
            view.Appearance = Viewport3DSettings.Default;
            view.Environment = ViewModel.Services.GetService(typeof(Core.Abstractions.Preferences.IPreferencesStore)) is Core.Abstractions.Preferences.IPreferencesStore store
                ? store.Current.Default3DEnvironment
                : EnvironmentPreset.Studio;
            Refresh();
        };
        Refresh();
        _appearanceFlyoutRefresh = Refresh;
        return panel;
    }

    private static string FormatShadowDistance(double distance) => string.Format(CultureInfo.CurrentCulture, distance < 1 ? "{0:0.00#} units" : "{0:0.0#} units", distance);

    /// <summary>Shadow Distance slider position (0–100) → scene units, logarithmic 0.01…100.</summary>
    private static double ShadowDistanceFromSlider(double position) => Math.Round(Math.Pow(10, (position / 25.0) - 2.0), 4);

    private static double ShadowSliderFromDistance(double distance) => Math.Clamp((Math.Log10(Math.Max(distance, 0.01)) + 2.0) * 25.0, 0, 100);

    /// <summary>The 3D shortcuts that are plain keys (Space, W/E/R/Q, Esc); returns whether the key was used.</summary>
    private bool Handle3DKey(KeyRoutedEventArgs e)
    {
        if (!ViewModel.Is3D || _view3D is not { } view || e.Handled || IsVersionHistoryOpen)
        {
            return false;
        }

        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or PasswordBox or NumberBox or RichEditBox or ComboBox or Slider or ButtonBase)
        {
            return false;
        }

        if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows))
        {
            return false;
        }

        switch (e.Key)
        {
            case VirtualKey.Space:
                view.TogglePlay(once: IsKeyDown(VirtualKey.Menu));
                return true;
            case VirtualKey.W:
                SetGizmoMode(TransformGizmoMode.Translate);
                return true;
            case VirtualKey.E:
                SetGizmoMode(TransformGizmoMode.Rotate);
                return true;
            case VirtualKey.R:
                SetGizmoMode(TransformGizmoMode.Scale);
                return true;
            case VirtualKey.Q:
                SetGizmoMode(TransformGizmoMode.None);
                return true;
            case VirtualKey.Escape when MenuBarHost.Visibility != Visibility.Visible && Cancel3DInteraction():
                return true;
            case VirtualKey.Escape when view.Selection.Count > 0 && MenuBarHost.Visibility != Visibility.Visible:
                view.Select([]);
                return true;
            default:
                return false;
        }
    }

    /// <summary>View › Zoom to Selection (Ctrl+3 for 3D documents).</summary>
    private void ZoomToSelection3D() => Viewport3D?.ZoomToSelection();

    /// <summary>The 3D entries of the View menu.</summary>
    private IEnumerable<MenuFlyoutItemBase> Build3DViewMenu()
    {
        var vm = ViewModel;
        yield return Icon(Radio("Object Hierarchy", "sidebar", vm.SidebarMode == SidebarMode.ObjectHierarchy, () => vm.SidebarMode = SidebarMode.ObjectHierarchy, "Ctrl+Alt+7", vm.Is3D), "E81E");
        yield return Icon(Radio("Cameras", "sidebar", vm.SidebarMode == SidebarMode.Cameras, () => vm.SidebarMode = SidebarMode.Cameras, "Ctrl+Alt+8", vm.Is3D), "E722");
        if (!vm.Is3D || _view3D is not { } view)
        {
            yield break;
        }

        yield return new MenuFlyoutSeparator();
        yield return Icon(Item("Zoom to Fit", () => Viewport3D?.ZoomToFit(), "Ctrl+0"), "E9A6");
        yield return Icon(Item("Zoom to Selection", ZoomToSelection3D, "Ctrl+3", enabled: view.Selection.Count > 0), "E71E");
        var camera = new MenuFlyoutSubItem { Text = "Camera" };
        var source = BuildCameraMenu(view);
        var entries = source.Items.ToList();
        source.Items.Clear();
        foreach (var item in entries)
        {
            camera.Items.Add(item);
        }

        yield return camera;
        var renderer = new MenuFlyoutSubItem { Text = "Renderer", IsEnabled = view.Appearance.IsRendererSelectable };
        foreach (var (backend, label) in Renderers)
        {
            string? reason = null;
            var available = Viewport3D?.IsBackendAvailable(backend, out reason) ?? backend == RendererBackend3D.Direct3D12Pbr;
            var b = backend;
            var entry = Radio(label, "renderer3d", view.Backend == backend, () => view.Backend = b, enabled: available);
            if (reason is not null)
            {
                ToolTipService.SetToolTip(entry, reason);
            }

            renderer.Items.Add(entry);
        }

        yield return renderer;
        yield return Toggle("Photoreal", view.Appearance.PhotorealRendering, () => view.Appearance = view.Appearance with { PhotorealRendering = !view.Appearance.PhotorealRendering });
        if (view.HasAnimation)
        {
            yield return Item(view.Clock!.IsPlaying ? "Pause Animation" : "Play Animation", () => view.TogglePlay(), "Space");
        }
    }

    /// <summary>Records the 3D test switches; they are applied once a 3D document is active.</summary>
    private void Apply3DSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.Keys.Any(k => k.StartsWith("3d-", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _logger.LogInformation("3D test switches recorded ({State}).", _view3D is not null ? "3D view ready" : "waiting for a 3D view");
        if (_view3D is not null)
        {
            Apply3DSwitchesSoon(switches);
        }
        else
        {
            _pending3DSwitches = switches;
        }
    }

    /// <summary>
    /// Screenshot/test switches for 3D documents: <c>--3d-renderer pbr|storm|raytracer</c>, <c>--3d-photoreal</c>,
    /// <c>--3d-environment studio|neutral|outdoor|stage</c>, <c>--3d-exposure &lt;ev&gt;</c>, <c>--3d-select &lt;prim path&gt;</c>,
    /// <c>--3d-camera &lt;camera path&gt;</c>, <c>--3d-time &lt;time code&gt;</c>, <c>--3d-play</c>, <c>--3d-orbit &lt;dx&gt;x&lt;dy&gt;</c> (pixels),
    /// <c>--3d-gizmo move|rotate|scale</c>, <c>--3d-popover appearance|camera</c> and <c>--3d-inspector</c> (opens the Inspector).
    /// </summary>
    private void Apply3DSwitchesSoon(IReadOnlyDictionary<string, string> switches)
    {
        // Held in a field: a DispatcherQueueTimer referenced only by this method can be collected before it ticks.
        var timer = _switchTimer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(1200);
        timer.IsRepeating = true;
        var attempts = 0;
        var viewAttempts = 0;
        timer.Tick += (t, _) => Helpers.UiThread.Guard(() =>
        {
            if (_view3D is not { } view)
            {
                // Larger stages (USDZ packages, big PLYs) can still be opening on the first tick: keep waiting (~30 s).
                if (++viewAttempts >= 25)
                {
                    _logger.LogWarning("3D test switches ignored: no 3D document view appeared.");
                    t.Stop();
                }

                return;
            }

            string? Value(string key) => switches.TryGetValue(key, out var v) ? v : null;
            if (Value("3d-renderer") is { } renderer)
            {
                var backend = renderer.ToLowerInvariant() switch
                {
                    "storm" => RendererBackend3D.OpenUsdStorm,
                    "raytracer" or "dxr" => RendererBackend3D.Raytracer,
                    _ => RendererBackend3D.Direct3D12Pbr,
                };

                // Storm becomes available once the one-time probe finished: wait for it (up to ~20 s).
                string? reason = null;
                if (Viewport3D?.IsBackendAvailable(backend, out reason) != true && ++attempts < 16)
                {
                    _logger.LogDebug("Waiting for the {Backend} renderer: {Reason}", backend, reason);
                    return;
                }

                view.Backend = backend;
            }

            t.Stop();

            if (switches.ContainsKey("3d-photoreal"))
            {
                view.Appearance = view.Appearance with { PhotorealRendering = true };
            }

            if (Value("3d-exposure") is { } ev && double.TryParse(ev, NumberStyles.Float, CultureInfo.InvariantCulture, out var exposure))
            {
                view.Appearance = view.Appearance with { Exposure = Math.Clamp(exposure, -5, 5) };
            }

            if (Value("3d-environment") is { } environment)
            {
                view.Environment = environment.ToLowerInvariant() switch
                {
                    "neutral" => EnvironmentPreset.Neutral,
                    "outdoor" => EnvironmentPreset.Outdoor,
                    "stage" or "stagelights" => EnvironmentPreset.StageLights,
                    _ => EnvironmentPreset.Studio,
                };
            }

            if (Value("3d-orbit") is { } orbit && orbit.Split(',', 'x', 'X') is [var sx, var sy]
                && double.TryParse(sx, NumberStyles.Float, CultureInfo.InvariantCulture, out var dx)
                && double.TryParse(sy, NumberStyles.Float, CultureInfo.InvariantCulture, out var dy))
            {
                if (view.Orbit.Orbit(dx, dy))
                {
                    view.OnNavigated();
                }
            }

            if (Value("3d-camera") is { } camera)
            {
                view.LookThrough(camera);
            }

            if (Value("3d-select") is { } select)
            {
                view.Select(select.Split(';', StringSplitOptions.RemoveEmptyEntries));
            }

            if (Value("3d-time") is { } time && double.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out var timeCode))
            {
                view.Scrub(timeCode);
            }

            if (switches.ContainsKey("3d-play"))
            {
                view.TogglePlay();
            }

            if (Value("3d-gizmo") is { } gizmo)
            {
                SetGizmoMode(gizmo.ToLowerInvariant() switch
                {
                    "move" => TransformGizmoMode.Translate,
                    "rotate" => TransformGizmoMode.Rotate,
                    "scale" => TransformGizmoMode.Scale,
                    _ => TransformGizmoMode.None,
                });
            }

            if (Value("3d-popover") is { } popover)
            {
                KeepStartupPopoverOpen(popover);
            }

            if (Value("3d-inspector") is not null && _inspector is null)
            {
                ViewModel.ToggleInspectorCommand.Execute(null);
            }

            if (Value("3d-steps") is { } steps)
            {
                _ = Run3DStepsAsync(steps);
            }
        });
        timer.Start();
    }

    /// <summary>
    /// Test switch <c>--3d-popover</c>: opens the Appearance popover or the camera menu and re-opens it for ~28 s,
    /// because activation changes while the window starts (or is brought to the front for a capture) light-dismiss it.
    /// </summary>
    private void KeepStartupPopoverOpen(string popover)
    {
        var timer = _popoverTimer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(700);
        timer.IsRepeating = true;
        var attempts = 0;
        timer.Tick += (t, _) => Helpers.UiThread.Guard(() =>
        {
            if (++attempts > 40 || _view3D is null || RootGrid.XamlRoot is not { } root)
            {
                t.Stop();
                return;
            }

            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0)
            {
                return;
            }

            switch (popover.ToLowerInvariant())
            {
                case "appearance":
                    ShowAppearancePopover();
                    break;
                case "camera":
                    ShowCameraMenu();
                    break;
                default:
                    t.Stop();
                    break;
            }
        });
        timer.Start();
    }
}
