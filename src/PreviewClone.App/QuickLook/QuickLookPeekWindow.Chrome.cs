using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Shell;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace PreviewClone.App.QuickLook;

/// <summary>The title bar, the keyboard, and the automated checks.</summary>
internal sealed partial class QuickLookPeekWindow
{
    private const string MarkupGlyph = "F0 M1,9 A8,8 0 1 1 17,9 A8,8 0 1 1 1,9 Z M2.4,9 A6.6,6.6 0 1 1 15.6,9 A6.6,6.6 0 1 1 2.4,9 Z M9,4.2 L12.1,10.7 L9.7,10.7 L9.7,13.8 L8.3,13.8 L8.3,10.7 L5.9,10.7 Z";
    private const string TrimGlyph = "F0 M1,4 L6,4 L6,5.6 L2.6,5.6 L2.6,12.4 L6,12.4 L6,14 L1,14 Z M17,4 L12,4 L12,5.6 L15.4,5.6 L15.4,12.4 L12,12.4 L12,14 L17,14 Z M7.4,6 L11.4,9 L7.4,12 Z";
    private const double NarrowWidth = 620;
    private static readonly FontFamily s_icons = new("Segoe Fluent Icons");
    private readonly List<GlassCapsule> _capsules = [];
    private readonly Grid _titleBar = new() { Height = TitleBarHeight, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(8, 0, 8, 0), ColumnSpacing = 8 };
    private readonly TextBlock _title = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
    private readonly TextBlock _counter = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _extra = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _openText = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 14, 0) };
    private readonly FontIcon _rotateIcon = Glyph("\uE7AD");
    private GlassCapsule _several = null!;
    private GlassCapsule _actions = null!;
    private GlassCapsule _openCapsule = null!;
    private Button _previous = null!;
    private Button _next = null!;
    private Button _index = null!;
    private Button _trim = null!;
    private Button _rotate = null!;
    private Button _markup = null!;
    private Button _share = null!;
    private Button _open = null!;
    private DispatcherQueueTimer? _chromeTimer;
    private bool _isAltDown;

    /// <summary>Makes a button for a glass capsule.</summary>
    /// <param name="icon">The icon.</param>
    /// <param name="name">The name for the tooltip and screen readers.</param>
    /// <param name="click">What it does.</param>
    /// <returns>The button.</returns>
    internal static Button IconButton(UIElement icon, string name, Action click)
    {
        var button = new Button { Style = (Style)Application.Current.Resources["CapsuleButtonStyle"], Content = icon };
        Name(button, name);
        button.Click += (_, _) => UiThread.Guard(click);
        return button;
    }

    /// <summary>Names a control for its tooltip and for screen readers.</summary>
    /// <param name="element">The control.</param>
    /// <param name="name">The name.</param>
    internal static void Name(FrameworkElement element, string name)
    {
        ToolTipService.SetToolTip(element, name);
        AutomationProperties.SetName(element, name.Split(" (")[0]);
    }

    /// <summary>Makes an icon of the Windows icon font.</summary>
    /// <param name="glyph">The character.</param>
    /// <param name="size">The size.</param>
    /// <returns>The icon.</returns>
    internal static FontIcon Glyph(string glyph, double size = 15) => new() { Glyph = glyph, FontSize = size, FontFamily = s_icons };

    /// <summary>Makes a glass capsule with some controls. It becomes glass over a canvas, and acrylic elsewhere.</summary>
    /// <param name="children">The controls.</param>
    /// <returns>The capsule.</returns>
    internal static GlassCapsule Capsule(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }

        return new GlassCapsule { VerticalAlignment = VerticalAlignment.Center, Children = { panel } };
    }

    private static Viewbox PathGlyph(string data) => new() { Width = 17, Height = 17, Child = new PathIcon { Width = 18, Height = 18, Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data) } };

    private void BuildChrome()
    {
        _root.FollowTheme(() => _root.Background = _presentation == QuickLookPresentation.FullScreen ? new SolidColorBrush(Microsoft.UI.Colors.Black) : ThemeResources.Brush(_root, "CanvasBackdropBrush"));
        _root.Children.Add(_viewerHost);
        _root.Children.Add(_busy);
        _root.Children.Add(_titleBar);
        _root.IsTabStop = true;
        _root.PreviewKeyDown += OnKeyDown;
        _root.KeyDown += OnUnhandledKeyDown;
        _root.PointerPressed += OnPointerPressed;
        _root.SizeChanged += (_, _) => UpdateLayoutForWidth();

        for (var i = 0; i < 5; i++)
        {
            _titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        }

        var window = Capsule(
            IconButton(Glyph("\uE711", 13), "Close (Space)", RequestHide),
            IconButton(Glyph("\uE740", 14), "Full Screen (Alt+Space)", () => SetPresentation(QuickLookPresentation.FullScreen)));
        _previous = IconButton(Glyph("\uE76B", 13), "Previous", () => Move(-1));
        _next = IconButton(Glyph("\uE76C", 13), "Next", () => Move(1));
        _index = IconButton(Glyph("\uE80A", 14), "Index Sheet (Ctrl+Enter)", ToggleIndexSheet);
        _several = Capsule(_previous, _next, _index);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0), Children = { _title, _counter.WithBrush("SecondaryTextBrush") } };

        _trim = IconButton(PathGlyph(TrimGlyph), "Trim", BeginTrim);
        _rotate = IconButton(_rotateIcon, "Rotate Left", () => UiThread.Run(() => RotateAsync(_isAltDown)));
        _markup = IconButton(PathGlyph(MarkupGlyph), "Markup", BeginMarkup);
        _share = IconButton(Glyph("\uE72D"), "Share", ShowShare);
        _actions = Capsule(_trim, _rotate, _markup, _share);
        _open = IconButton(_openText, "Open", OpenFile);
        _open.Width = double.NaN;
        _open.MinWidth = 34;
        _openCapsule = Capsule(_open);
        _capsules.AddRange([window, _several, _actions, _openCapsule]);
        FrameworkElement[] columns = [window, _several, text, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _extra, _actions } }, _openCapsule];
        for (var i = 0; i < columns.Length; i++)
        {
            Grid.SetColumn(columns[i], i);
            _titleBar.Children.Add(columns[i]);
        }

        _titleBar.LayoutUpdated += (_, _) => UpdateDragRegion();
        BuildFullScreen();

        // Alt turns "Rotate Left" into "Rotate Right" while it is held, also when Explorer has the keyboard.
        _chromeTimer = UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(80), isRepeating: true, static window => window.OnChromeTick());
    }

    private void OnChromeTick()
    {
        var isAltDown = (NativeMethods.GetAsyncKeyState((int)VirtualKey.Menu) & 0x8000) != 0;
        if (isAltDown != _isAltDown)
        {
            _isAltDown = isAltDown;
            UpdateRotateButton();
        }

        OnFullScreenTick();
    }

    private void UpdateRotateButton()
    {
        _rotateIcon.RenderTransformOrigin = new Point(0.5, 0.5);
        _rotateIcon.RenderTransform = new ScaleTransform { ScaleX = _isAltDown ? 1 : -1 }; // the arrow of the icon turns right
        Name(_rotate, _isAltDown ? "Rotate Right" : "Rotate Left (Alt: Rotate Right)");
    }

    /// <summary>Shows the name, the counter and the buttons of the file.</summary>
    private void UpdateChrome()
    {
        if (_selection is not { } selection)
        {
            _chromeTimer?.Stop();
            return;
        }

        _chromeTimer?.Start();
        var path = selection.Current;
        var name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path));
        _title.Text = name.Length > 0 ? name : path;
        ToolTipService.SetToolTip(_title, path);
        Title = "Quick Look – " + _title.Text;
        _several.Visibility = Ui.Visible(selection.HasSeveral && !_isEditing);
        _previous.IsEnabled = selection.CanGoBack && !IsIndexSheetOpen;
        _next.IsEnabled = selection.CanGoForward && !IsIndexSheetOpen;
        var buttons = IsIndexSheetOpen ? QuickLookButtons.None : QuickLookClassifier.GetButtons(_kind);
        _trim.Visibility = Ui.Visible(buttons.HasFlag(QuickLookButtons.Trim) && _viewer is Viewers.MediaViewer { CanTrim: true });
        _rotate.Visibility = Ui.Visible(buttons.HasFlag(QuickLookButtons.Rotate) && (_kind == QuickLookKind.Image ? ReferenceEquals(_viewer, _documents) && _viewer is not null : _viewer is Viewers.MediaViewer { CanRotate: true }));
        _markup.Visibility = Ui.Visible(buttons.HasFlag(QuickLookButtons.Markup) && ReferenceEquals(_viewer, _documents) && _viewer is not null);
        _share.Visibility = Ui.Visible(buttons.HasFlag(QuickLookButtons.Share));
        _trim.IsEnabled = _rotate.IsEnabled = _markup.IsEnabled = !_busy.IsActive;
        _actions.Visibility = Ui.Visible(buttons != QuickLookButtons.None);
        IReadOnlyList<FrameworkElement> extra = IsIndexSheetOpen || _viewer is null ? [] : _viewer.TitleBarControls;
        if (!_extra.Children.SequenceEqual(extra))
        {
            _extra.Children.Clear();
            foreach (var control in extra)
            {
                _extra.Children.Add(control);
            }
        }

        UpdateOpenButton(path, buttons);
        UpdateRotateButton();
        UpdateStatus();
        _titleBar.Visibility = Ui.Visible(_presentation != QuickLookPresentation.FullScreen && !_isEditing);
    }

    private void UpdateOpenButton(string path, QuickLookButtons buttons)
    {
        var program = buttons.HasFlag(QuickLookButtons.OpenWithPreview) ? "Preview" : ShellFileInfo.GetDefaultProgram(path);
        var text = program is null ? "Open With…" : $"Open with {program}";
        _openText.Text = text;
        Name(_open, text + (program == "Preview" ? " (Enter)" : string.Empty));
        _openCapsule.Visibility = Ui.Visible(buttons != QuickLookButtons.None);
        _hud?.SetOpenText(text);
        UpdateLayoutForWidth();
    }

    /// <summary>Shows what changes while a file is visible: the counter, and the state of the zoom.</summary>
    private void UpdateStatus()
    {
        _counter.Text = _selection is { HasSeveral: true } several
            ? IsIndexSheetOpen ? string.Create(CultureInfo.CurrentCulture, $"{several.Items.Count} items") : string.Create(CultureInfo.CurrentCulture, $"Item {several.Index + 1} of {several.Items.Count}")
            : string.Empty;
        _counter.Visibility = Ui.Visible(_counter.Text.Length > 0);
        _hud?.Update(_selection, _slideshow.IsPlaying, IsIndexSheetOpen, _viewer);
    }

    private void UpdateLayoutForWidth()
    {
        // In a narrow window the program's name gives way to the name of the file.
        var isNarrow = _root.ActualWidth is > 0 and < NarrowWidth;
        if (_open is not null)
        {
            _open.Content = isNarrow ? _openIcon : _openText;
        }
    }

    private readonly FontIcon _openIcon = Glyph("\uE8A7");

    /// <summary>The title bar moves the window, except where it has buttons.</summary>
    private void UpdateDragRegion()
    {
        if (_root.XamlRoot is not { } root || _titleBar.ActualWidth <= 0)
        {
            return;
        }

        var scale = root.RasterizationScale;
        var controls = new List<RectInt32>();
        if (_titleBar.Visibility == Visibility.Visible)
        {
            foreach (var element in _capsules.Concat(_extra.Children.OfType<FrameworkElement>()).Where(c => c.Visibility == Visibility.Visible && c.ActualWidth > 0 && c.XamlRoot is not null))
            {
                var bounds = element.TransformToVisual(null).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                controls.Add(new RectInt32((int)(bounds.X * scale), (int)(bounds.Y * scale), (int)Math.Ceiling(bounds.Width * scale), (int)Math.Ceiling(bounds.Height * scale)));
            }
        }

        var key = (_titleBar.Visibility, _titleBar.ActualWidth, string.Join(';', controls));
        if (key == _dragRegion)
        {
            return;
        }

        _dragRegion = key;
        var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        source.SetRegionRects(NonClientRegionKind.Caption, _titleBar.Visibility == Visibility.Visible ? [new RectInt32(0, 0, (int)Math.Ceiling(_root.ActualWidth * scale), (int)Math.Round(TitleBarHeight * scale))] : []);
        source.SetRegionRects(NonClientRegionKind.Passthrough, [.. controls]);
    }

    private (Visibility, double, string) _dragRegion;

    private void ApplyInsets()
    {
        var isFullScreen = _presentation == QuickLookPresentation.FullScreen;
        var top = isFullScreen && !_isEditing ? 0 : TitleBarHeight; // the bar for editing is also there in full screen
        _viewerHost.Padding = new Thickness(0, _viewer is { ExtendsUnderTitleBar: true } ? 0 : top, 0, 0);
        if (_indexSheet is not null)
        {
            _indexSheet.Margin = new Thickness(0, isFullScreen ? 0 : TitleBarHeight, 0, 0);
        }

        _viewer?.OnPresentationChanged(isFullScreen);
        _documents?.Canvas.SetTopInset(top);
        _glass?.SetToolbarBandHeight(top);
    }

    /// <summary>Hides the window, unless the user edits the file or is asked something.</summary>
    internal void RequestHide()
    {
        if (!IsHeld)
        {
            Hide();
        }
        else if (IsOpen && !_isEditing && !_isAsking)
        {
            _hidesWhenDone = true; // the turned picture is still being written
        }
    }

    private void OpenFile() => UiThread.Run(async () =>
    {
        var isMarkedUp = _isEditing && ReferenceEquals(_viewer, _documents);
        if (CurrentPath is not { } path || _isAsking || _isBusy || (_isEditing && !isMarkedUp))
        {
            return;
        }

        if (!QuickLookClassifier.GetButtons(_kind).HasFlag(QuickLookButtons.OpenWithPreview))
        {
            Hide();
            await Launcher.LaunchUriAsync(new Uri(path)); // the same as a double click in Explorer
            return;
        }

        if (isMarkedUp && ViewModel.ActiveDocument is { } document)
        {
            SetBusy(true);
            try
            {
                await CommitTextAsync();
                await document.UndoStack.WhenIdleAsync();
            }
            finally
            {
                SetBusy(false);
            }
        }

        // Another file may still be visible while the one in the title loads, and a file that cannot be shown has no document.
        var isLive = !_isLoading && ReferenceEquals(_viewer, _documents) && ViewModel.HasDocument && string.Equals(_documents?.Path, path, StringComparison.OrdinalIgnoreCase);
        if (!isLive || _owner.IsOpenInPreview(path))
        {
            if (isLive && ViewModel.ActiveDocument is { IsDirty: true })
            {
                await ShowMessageAsync($"“{_title.Text}” is also open in a Preview window", "Finish your changes here with Done, or discard them with Cancel. Two windows with different changes would save over each other.");
                return;
            }

            Hide();
            _owner.OpenInPreview(path);
            return;
        }

        var view = _documents!.Canvas.CaptureView();
        if (isMarkedUp)
        {
            CloseMarkup(); // the full window goes on with everything that was drawn and can be undone
        }

        var group = ViewModel.Release();
        _documents.Refresh();
        foreach (var item in group?.Items ?? [])
        {
            _documents.Canvas.ForgetDocument(item); // the full window draws it with tiles of its own
        }

        Hide();
        if (group is not null)
        {
            _owner.Promote(group, view, isMarkedUp);
        }
    });

    /// <summary>Handles a key that was pressed in Explorer while this window is open.</summary>
    /// <param name="key">The key.</param>
    /// <param name="modifiers">The modifiers.</param>
    internal void HandleExplorerKey(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        if (!IsOpen || IsHeld)
        {
            return;
        }

        if (key is VirtualKey.Enter or VirtualKey.O)
        {
            TakeKeyboard(); // only the program in front may put another window in front
        }

        HandleKey(key, modifiers);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Alt and a click: 100 %, and back.
        if (e.KeyModifiers == VirtualKeyModifiers.Menu && !_isEditing && _viewer is { CanZoom: true } && e.GetCurrentPoint(_root).Position.Y > TitleBarHeight)
        {
            ToggleActualSize();
            e.Handled = true;
        }
    }

    private void ToggleActualSize()
    {
        if (_viewer is { CanZoom: true } viewer)
        {
            if (viewer.IsActualSize)
            {
                viewer.ZoomToFit();
            }
            else
            {
                viewer.ZoomToActualSize();
            }
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var modifiers = VirtualKeyModifiers.None;
        Add(VirtualKey.Control, VirtualKeyModifiers.Control);
        Add(VirtualKey.Menu, VirtualKeyModifiers.Menu);
        Add(VirtualKey.Shift, VirtualKeyModifiers.Shift);
        if (FocusManager.GetFocusedElement(_root.XamlRoot) is TextBox or RichEditBox or PasswordBox or ComboBox or ContentDialog || VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot).Any(p => p.Child is not ToolTip))
        {
            return; // somebody types, or a menu is open
        }

        if (_isEditing && e.Key == VirtualKey.Escape && ReferenceEquals(_viewer, _documents))
        {
            return; // first for the markup: Esc ends a stroke or a selection there (see OnUnhandledKeyDown)
        }

        e.Handled = HandleKey(e.Key, modifiers);

        void Add(VirtualKey key, VirtualKeyModifiers modifier)
        {
            if (InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                modifiers |= modifier;
            }
        }
    }

    /// <summary>Handles a key while Quick Look has the keyboard.</summary>
    /// <param name="key">The key.</param>
    /// <param name="modifiers">The modifiers.</param>
    /// <returns>Whether it meant something.</returns>
    internal bool HandleKey(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        const VirtualKey Plus = (VirtualKey)0xBB, Minus = (VirtualKey)0xBD;
        _hudVisibility.OnActivity(Now);
        if (_isEditing)
        {
            return HandleEditKey(key, modifiers);
        }

        var quickLookKey = key switch
        {
            VirtualKey.Space => QuickLookKey.Space,
            VirtualKey.Y => QuickLookKey.Y,
            VirtualKey.Escape => QuickLookKey.Escape,
            _ => QuickLookKey.Other,
        };
        if (QuickLookKeyPolicy.Decide(quickLookKey, (QuickLookModifiers)(int)modifiers, new QuickLookKeyContext(_presentation, CameFromWindow: _cameFromWindow)) is { } presentation)
        {
            SetPresentation(presentation);
            return true;
        }

        if (IsIndexSheetOpen)
        {
            return HandleIndexSheetKey(key, modifiers);
        }

        switch (key, modifiers)
        {
            case (VirtualKey.Enter, VirtualKeyModifiers.Control):
                ToggleIndexSheet();
                return true;
            case (VirtualKey.Left or VirtualKey.Up, VirtualKeyModifiers.None) when _viewer is not { WantsArrowKeys: true }:
                Move(-1);
                return true;
            case (VirtualKey.Right or VirtualKey.Down, VirtualKeyModifiers.None) when _viewer is not { WantsArrowKeys: true }:
                Move(1);
                return true;
            case (Plus or VirtualKey.Add, VirtualKeyModifiers.Control or (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)):
                _viewer?.ZoomIn();
                return true;
            case (Minus or VirtualKey.Subtract, VirtualKeyModifiers.Control):
                _viewer?.ZoomOut();
                return true;
            case (VirtualKey.Number0 or VirtualKey.NumberPad0, VirtualKeyModifiers.Control):
                _viewer?.ZoomToFit();
                return true;
            case (VirtualKey.C, VirtualKeyModifiers.Control):
                return _viewer?.Copy() == true;
            case (VirtualKey.Enter, VirtualKeyModifiers.None) or (VirtualKey.O, VirtualKeyModifiers.Control):
                OpenFile();
                return true;
            case (VirtualKey.K, VirtualKeyModifiers.None):
                return _viewer?.TogglePlay() == true;
            default:
                return false;
        }
    }

    // ---------------------------------------------------------------- automated checks

    /// <summary>Runs a command of an automated check.</summary>
    /// <param name="name">The name.</param>
    /// <param name="value">What it is about.</param>
    /// <returns>Whether the command exists.</returns>
    internal async Task<bool> RunCommandAsync(string name, string value)
    {
        switch (name)
        {
            case "key":
                var parts = value.Split('+');
                var modifiers = parts[..^1].Aggregate(VirtualKeyModifiers.None, (all, m) => all | Enum.Parse<VirtualKeyModifiers>(m));
                HandleKey(Enum.Parse<VirtualKey>(parts[^1]), modifiers);
                return true;
            case "resize":
                // As if the border had been dragged.
                var size = value.Split(' ').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                _sizer.OnUserResized(new SizeD(size[0], size[1]));
                UpdateEnlarging();
                AppWindow.Resize(new SizeInt32((int)(size[0] * Scale) + AppWindow.Size.Width - AppWindow.ClientSize.Width, (int)(size[1] * Scale) + AppWindow.Size.Height - AppWindow.ClientSize.Height));
                return true;
            case "click":
                var button = Descendants(_root).OfType<ButtonBase>().FirstOrDefault(b => AutomationProperties.GetName(b) == value && b.IsLoaded && b.ActualWidth > 0)
                    ?? throw new InvalidOperationException($"There is no button “{value}”. There are: {string.Join(", ", VisibleButtons())}");
                switch (FrameworkElementAutomationPeer.CreatePeerForElement(button))
                {
                    case { } peer when peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke:
                        invoke.Invoke();
                        break;
                    case { } peer when peer.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle:
                        toggle.Toggle();
                        break;
                }

                await Task.Delay(50);
                return true;
            case "picture":
                // The window as XAML draws it, also while the PC is locked. The canvas of documents is not in it.
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await bitmap.RenderAsync(_root);
                using (var image = Microsoft.Graphics.Canvas.CanvasBitmap.CreateFromBytes(Microsoft.Graphics.Canvas.CanvasDevice.GetSharedDevice(), await bitmap.GetPixelsAsync(), bitmap.PixelWidth, bitmap.PixelHeight, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized))
                {
                    using var file = File.Create(value);
                    await image.SaveAsync(file.AsRandomAccessStream(), Microsoft.Graphics.Canvas.CanvasBitmapFileFormat.Png);
                }

                return true;
            case "alt":
                _isAltDown = value == "down";
                _chromeTimer?.Stop();
                UpdateRotateButton();
                return true;
            case "pointer":
                _hudVisibility.OnActivity(Now);
                OnFullScreenTick();
                return true;
            case "wait":
                await Task.Delay(int.Parse(value, CultureInfo.InvariantCulture));
                return true;
            default:
                return await RunViewerCommandAsync(name, value);
        }
    }

    /// <summary>Describes the window for automated checks.</summary>
    /// <returns>Names and values.</returns>
    internal Dictionary<string, object?> Describe()
    {
        var style = NativeMethods.GetWindowLongPtr(Hwnd, NativeMethods.ExtendedStyle);
        return new Dictionary<string, object?>
        {
            ["hwnd"] = Hwnd.ToInt64(),
            ["open"] = IsOpen,
            ["visible"] = AppWindow.IsVisible,
            ["path"] = CurrentPath,
            ["title"] = _title.Text,
            ["counter"] = _counter.Text,
            ["kind"] = _kind.ToString(),
            ["viewer"] = _viewer?.GetType().Name,
            ["detail"] = _viewer?.Detail,
            ["width"] = AppWindow.ClientSize.Width / Scale,
            ["height"] = AppWindow.ClientSize.Height / Scale,
            ["items"] = _selection?.Items.Count ?? 0,
            ["buttons"] = VisibleButtons(),
            ["indexSheet"] = IsIndexSheetOpen,
            ["hud"] = _hud is { IsShown: true },
            ["playing"] = _slideshow.IsPlaying,
            ["toolWindow"] = (style & NativeMethods.ToolWindowStyle) != 0,
            ["topmost"] = (style & 0x8) != 0,
            ["foreground"] = NativeMethods.GetForegroundWindow() == Hwnd,
            ["visibleAfterMs"] = Math.Round(_visibleAfter, 1),
            ["contentAfterMs"] = Math.Round(_contentAfter, 1),
            ["answer"] = _testAnswer,
            ["dirty"] = ViewModel.ActiveDocument?.IsDirty == true,
        };
    }

    private string[] VisibleButtons() => [.. Descendants(_root).OfType<ButtonBase>().Where(IsShown).Select(AutomationProperties.GetName).Where(n => n.Length > 0)];

    private static bool IsShown(FrameworkElement element)
    {
        for (DependencyObject? e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: 0 })
            {
                return false;
            }
        }

        return element.ActualWidth > 0;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }
}
