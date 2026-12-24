using System.Diagnostics;
using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.App.QuickLook.Viewers;
using PreviewClone.App.Services;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.QuickLook;
using PreviewClone.Core.Session;
using PreviewClone.QuickLook.Input;
using Windows.Graphics;

namespace PreviewClone.App.QuickLook;

/// <summary>
/// The Quick Look window. It floats above Explorer without taking the keyboard from it, has no taskbar button and is not in Alt+Tab.
/// It is made once, before it is needed, and then only shown and hidden.
/// </summary>
/// <remarks>
/// This part opens, sizes and closes the window and changes files. <c>.Chrome.cs</c> has the title bar, the keyboard and the
/// automated checks, <c>.FullScreen.cs</c> the full screen and the index sheet, <c>.Shell.cs</c> what the documents ask of a window.
/// </remarks>
internal sealed partial class QuickLookPeekWindow : Window
{
    /// <summary>The height of the title bar.</summary>
    public const double TitleBarHeight = QuickLookWindowSizer.TitleBarHeight;

    // A file that is ready within this time opens in a window of its size at once; otherwise the window opens first.
    private static readonly TimeSpan s_firstWait = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan s_rehearsal = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan s_busyAfter = TimeSpan.FromMilliseconds(300);
    private readonly IServiceProvider _services;
    private readonly IQuickLookOwner _owner;
    private readonly ILogger _logger;
    private readonly QuickLookWindowSizer _sizer = new();
    private readonly Grid _root = new();
    private readonly Grid _viewerHost = new();
    private readonly ProgressRing _busy = new() { Width = 32, Height = 32, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly OverlappedPresenter _overlapped;
    private readonly WindowSubclass _subclass;
    private readonly QuickLookContent _content;
    private D3D12GlassSurfaceHost? _glass;
    private DocumentViewer? _documents;
    private QuickLookViewer? _viewer;
    private QuickLookSelection? _selection;
    private CancellationTokenSource? _loading;
    private QuickLookPresentation _presentation = QuickLookPresentation.Closed;
    private QuickLookKind _kind;
    private bool _cameFromWindow;
    private bool _isEditing;
    private bool _isSizing;
    private bool _isPlaced;
    private bool _isFloating = true;
    private bool _closeForGood;
    private bool _isPreparing;
    private bool _isLoading; // the title names a file that is not shown yet
    private bool _isBusy; // a file is being written, or a command has not ended
    private bool _hidesWhenDone;
    private long _pressedAt;
    private double _visibleAfter;
    private double _contentAfter;

    /// <summary>Initializes a new instance of the <see cref="QuickLookPeekWindow"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="owner">The background host.</param>
    public QuickLookPeekWindow(IServiceProvider services, IQuickLookOwner owner)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _logger = services.GetRequiredService<ILogger<QuickLookPeekWindow>>();
        Title = "Quick Look";
        ViewModel = new ShellViewModel(services, new WindowSession()) { Host = this };
        ViewModel.Session.SidebarMode = SidebarMode.Hidden; // no thumbnails are made for a sidebar nobody sees
        Content = _root;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ViewModel.Session.Hwnd = Hwnd;
        _content = new QuickLookContent(services, this);

        ExtendsContentIntoTitleBar = true;
        _overlapped = OverlappedPresenter.Create();
        _overlapped.IsMaximizable = false;
        _overlapped.IsMinimizable = false;
        _overlapped.IsAlwaysOnTop = true;
        _overlapped.SetBorderAndTitleBar(true, false);
        AppWindow.SetPresenter(_overlapped);
        AppWindow.IsShownInSwitchers = false;
        var style = NativeMethods.GetWindowLongPtr(Hwnd, NativeMethods.ExtendedStyle);
        NativeMethods.SetWindowLongPtr(Hwnd, NativeMethods.ExtendedStyle, (style | NativeMethods.ToolWindowStyle) & ~NativeMethods.AppWindowStyle);
        services.GetRequiredService<AppearanceService>().Attach(this, _root);
        BuildChrome();
        _subclass = new WindowSubclass(Hwnd, OnMessage) { ObserverFailed = ex => _logger.LogWarning(ex, "A window message could not be handled.") };
        AppWindow.Closing += (_, e) =>
        {
            // Alt+F4 closes the look at the file, not the window that is kept for the next one.
            e.Cancel = !_closeForGood;
            if (!_closeForGood)
            {
                RequestHide();
            }
        };
        _root.Loaded += (_, _) => StartGlass();
    }

    /// <summary>Gets the window handle.</summary>
    public nint Hwnd { get; }

    /// <summary>Gets the documents of the window, with the commands of a full one.</summary>
    public ShellViewModel ViewModel { get; }

    /// <summary>Gets a value indicating whether the window is visible.</summary>
    public bool IsOpen => _presentation != QuickLookPresentation.Closed;

    /// <summary>Gets a value indicating whether the file must stay, because the user edits it, is asked something, or it is being written.</summary>
    private bool IsHeld => _isEditing || _isAsking || _isBusy;

    /// <summary>Gets the file that is shown.</summary>
    public string? CurrentPath => _selection?.Current;

    /// <summary>Gets where the content begins: below the title bar, or at the top.</summary>
    internal double ContentTop => _viewerHost.Padding.Top;

    /// <summary>Gets the viewer for documents.</summary>
    internal DocumentViewer Documents
    {
        get
        {
            if (_documents is null)
            {
                _documents = new DocumentViewer(_services, ViewModel, Hwnd, PromptPasswordAsync, _glass) { Notify = ShowNotice };
                _documents.SetInFront(IsOpen && _isFloating);
                _documents.Element.Visibility = Visibility.Collapsed;
                _viewerHost.Children.Insert(0, _documents.Element); // stays there: the canvas keeps its GPU resources
            }

            return _documents;
        }
    }

    /// <summary>Puts an element into the window before its viewer is ready: a web view only starts in a window.</summary>
    /// <param name="element">The element.</param>
    internal void Attach(FrameworkElement element)
    {
        element.Visibility = Visibility.Visible;
        element.Opacity = 0;
        _viewerHost.Children.Add(element);
    }

    /// <summary>Loads the window without showing it: Windows draws it, but keeps it invisible.</summary>
    /// <param name="rehearsal">
    /// Files to show in it meanwhile. The first file of a kind takes up to a second, because the graphics driver and the libraries
    /// are loaded; this way the user does not wait for that.
    /// </param>
    public void Prepare(IReadOnlyList<string> rehearsal)
    {
        ArgumentNullException.ThrowIfNull(rehearsal);
        _isPreparing = true;
        SetCloaked(true);
        AppWindow.MoveAndResize(new RectInt32(0, 0, 900, 700));
        AppWindow.Show(activateWindow: false);
        _root.UpdateLayout();
        UiThread.Post(() => UiThread.Run(() => RehearseAsync(rehearsal)), Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
    }

    private async Task RehearseAsync(IReadOnlyList<string> files)
    {
        var rehearsal = new CancellationTokenSource();
        var ct = rehearsal.Token;
        try
        {
            foreach (var path in files)
            {
                if (!_isPreparing)
                {
                    return; // the user is quicker
                }

                _loading = rehearsal;
                _kind = QuickLookClassifier.Classify(path, isFolder: false);
                var viewer = await _content.LoadAsync(path, _kind, ct);
                if (ct.IsCancellationRequested)
                {
                    if (!ReferenceEquals(viewer, _documents))
                    {
                        viewer.Dispose();
                    }

                    return;
                }

                SetViewer(viewer);
                viewer.OnShown();
                await Task.Delay(s_rehearsal, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // The user opens a file.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation(ex, "The rehearsal ended early.");
        }

        if (_isPreparing && !_closeForGood)
        {
            EndPreparing();
            ReportState(); // now nothing is visible, and the memory can be given back
        }
    }

    private void EndPreparing()
    {
        if (_isPreparing && !_closeForGood)
        {
            _isPreparing = false;
            AppWindow.Hide();
            _loading?.Cancel();
            SetViewer(null);
            SetCloaked(false);
        }
    }

    /// <summary>Opens the window.</summary>
    /// <param name="selection">The files.</param>
    /// <param name="presentation">Window or full screen.</param>
    /// <param name="near">The window the key was pressed in; Quick Look opens on its screen.</param>
    /// <param name="pressedAt">When the key was pressed.</param>
    public void Open(QuickLookSelection selection, QuickLookPresentation presentation, nint near, long pressedAt)
    {
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        EndPreparing(); // the key can come before the window is ready
        _presentation = presentation;
        _cameFromWindow = false;
        _pressedAt = pressedAt;
        _visibleAfter = _contentAfter = 0;
        _isPlaced = false;
        _sizer.Reset();
        PlaceOn(near);
        ReportState();
        UiThread.Run(() => ShowItemAsync());
    }

    /// <summary>Shows what the user selected in Explorer while the window is open.</summary>
    /// <param name="selection">The files.</param>
    public void Follow(QuickLookSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (_selection is { } before && before.Items.SequenceEqual(selection.Items, StringComparer.OrdinalIgnoreCase))
        {
            return; // only the focus moved; the file the user went to with the arrows stays
        }

        var isSame = string.Equals(CurrentPath, selection.Current, StringComparison.OrdinalIgnoreCase);
        _selection = selection;
        if (isSame)
        {
            if (IsIndexSheetOpen && selection.HasSeveral)
            {
                _indexSheet!.Open(selection);
            }
            else if (IsIndexSheetOpen)
            {
                ShowFromIndexSheet(0);
            }

            UpdateChrome();
            ReportState();
            return;
        }

        HideIndexSheet();
        UiThread.Run(() => ShowItemAsync());
    }

    /// <summary>Changes between window and full screen, or closes.</summary>
    /// <param name="presentation">The new presentation.</param>
    public void SetPresentation(QuickLookPresentation presentation)
    {
        if (presentation == QuickLookPresentation.Closed)
        {
            RequestHide();
        }
        else if (IsOpen && presentation != _presentation)
        {
            _cameFromWindow = presentation == QuickLookPresentation.FullScreen;
            _presentation = presentation;
            ApplyPresentation();
            ReportState();
        }
    }

    /// <summary>Asks before changes are lost, waits until nothing is written any more, and then hides the window.</summary>
    /// <returns><see langword="false"/> when the user wants to go on editing.</returns>
    public async Task<bool> RequestCloseAsync()
    {
        if (IsOpen && IsHeld)
        {
            TakeKeyboard(); // for the question that is open, or comes now
        }

        while (_isAsking || _isBusy)
        {
            await Task.Delay(50);
        }

        if (IsOpen && _isEditing && ReferenceEquals(_viewer, _documents) && ViewModel.ActiveDocument is { } document)
        {
            await CommitTextAsync();
            await document.UndoStack.WhenIdleAsync();
            if (document.IsDirty && !await AskAsync(ConfirmDiscardAsync))
            {
                return false;
            }
        }

        Hide();
        return true;
    }

    /// <summary>Hides the window and lets go of the file, whatever the user is doing with it.</summary>
    public void Hide()
    {
        if (!IsOpen)
        {
            return;
        }

        _loading?.Cancel();
        _hidesWhenDone = false;
        EndEditing();
        _presentation = QuickLookPresentation.Closed;
        _documents?.SetInFront(false);
        SetCloaked(true); // the way back from full screen makes the window visible
        LeaveFullScreen();
        AppWindow.Hide();
        SetCloaked(false);
        HideIndexSheet();
        SetViewer(null);
        _selection = null;
        ReportState();
    }

    /// <summary>Releases the canvas and everything else that is made again for the next file.</summary>
    public void ReleaseContent()
    {
        if (IsOpen || _isPreparing || _documents is null)
        {
            return;
        }

        _viewerHost.Children.Remove(_documents.Element);
        _glass?.DetachCanvas();
        _documents.Dispose();
        _documents = null;
    }

    /// <summary>Closes the window, because Quick Look was switched off or the App ends.</summary>
    public void CloseForGood()
    {
        Hide();
        _closeForGood = true;
        _isPreparing = false;
        _loading?.Cancel();
        _chromeTimer?.Stop();
        ReleaseContent();
        PreviewClone.QuickLook.Shell.PreviewHandler.CloseAll(TimeSpan.FromSeconds(10)); // only as long as another program still loads a file
        _subclass.Dispose();
        if (_glass is not null)
        {
            GlassHosts.Unregister(_glass);
            _glass.Dispose();
        }

        ViewModel.Dispose();
        Close();
    }

    /// <summary>Puts the window above all others, or behind the one the user went to.</summary>
    /// <param name="isFloating">Whether it is above all others.</param>
    /// <param name="front">The window the user went to.</param>
    public void SetFloating(bool isFloating, nint front)
    {
        if (_isFloating == isFloating || !IsOpen)
        {
            return;
        }

        _isFloating = isFloating;
        _documents?.SetInFront(isFloating);
        NativeMethods.SetWindowPos(Hwnd, isFloating ? NativeMethods.TopMost : NativeMethods.NotTopMost, 0, 0, 0, 0, NativeMethods.OrderOnly);
        if (!isFloating && front != 0)
        {
            NativeMethods.SetWindowPos(Hwnd, front, 0, 0, 0, 0, NativeMethods.OrderOnly);
        }
    }

    /// <summary>Shows another file of the selection, or the next one in Explorer.</summary>
    /// <param name="steps">How many files forward; negative for back.</param>
    internal void Move(int steps)
    {
        if (_selection is not { } selection || IsHeld || IsIndexSheetOpen)
        {
            return;
        }

        if (!selection.HasSeveral)
        {
            _owner.MoveInExplorer(steps);
            return;
        }

        var next = selection.Move(steps);
        if (!ReferenceEquals(next, selection))
        {
            _selection = next;
            _slideshow.OnItemShown(Now);
            UiThread.Run(() => ShowItemAsync());
        }
    }

    /// <summary>Shows a file again that was changed, or whose viewer has to change.</summary>
    /// <returns>A task completing when it is visible.</returns>
    internal Task ReloadAsync() => ShowItemAsync();

    /// <summary>Editing began or ended: until it ends, no key changes the file.</summary>
    /// <param name="isEditing">Whether it began.</param>
    internal void SetEditing(bool isEditing)
    {
        _isEditing = isEditing;
        ReportState();
        ApplyInsets();
        UpdateChrome();
    }

    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Gets the scale of the screen.</summary>
    internal double Scale => NativeMethods.GetDpiForWindow(Hwnd) / 96.0;

    private async Task ShowItemAsync()
    {
        if (_selection is not { } selection)
        {
            return;
        }

        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        _isLoading = true;
        try
        {
            await ShowItemAsync(selection.Current, loading.Token);
        }
        finally
        {
            if (ReferenceEquals(_loading, loading))
            {
                _isLoading = false;
                SetWaiting(false);
                _slideshow.OnItemShown(Now); // every file gets its full time, however long it took
            }
        }
    }

    /// <summary>Shows that the file takes longer. The buttons would otherwise act on the one that is still visible.</summary>
    private void SetWaiting(bool isWaiting)
    {
        if (_busy.IsActive != isWaiting)
        {
            _busy.IsActive = isWaiting;
            _busy.Visibility = Ui.Visible(isWaiting);
            UpdateChrome();
        }
    }

    private async Task ShowItemAsync(string path, CancellationToken ct)
    {
        var isFirst = !AppWindow.IsVisible; // also when the user goes on before the first file was visible
        _kind = QuickLookClassifier.Classify(path, Directory.Exists(path));
        ReportState();
        HideNotice();
        UpdateChrome();
        var load = _content.LoadAsync(path, _kind, ct);
        if (await Task.WhenAny(load, Task.Delay(isFirst ? s_firstWait : s_busyAfter, CancellationToken.None)) != load && !ct.IsCancellationRequested)
        {
            if (isFirst)
            {
                var size = await _content.EstimateSizeAsync(path, _kind);
                if (!ct.IsCancellationRequested)
                {
                    Reveal(size, canGrow: _kind != QuickLookKind.Image, keepsShape: true);
                }
            }

            if (!ct.IsCancellationRequested)
            {
                SetWaiting(true);
            }
        }

        QuickLookViewer viewer;
        try
        {
            viewer = await load;
        }
        catch (OperationCanceledException)
        {
            return; // the user went on
        }
        catch (Exception ex)
        {
            // Memory that one file asked for and did not get is no reason to end the App: what was read of it is gone again.
            _logger.LogWarning(ex, "Quick Look could not show {Path}.", path);
            viewer = new InfoCardView(path, "There is no preview: " + (ex is OutOfMemoryException ? "The file is too large." : ex.Message));
        }

        if (ct.IsCancellationRequested || !IsOpen)
        {
            if (!ReferenceEquals(viewer, _documents))
            {
                viewer.Dispose();
            }
            else if (!IsOpen && ViewModel.HasDocument)
            {
                await _documents.CloseAsync(); // it came just after the window was closed
            }

            return;
        }

        SetViewer(viewer);
        if (!IsIndexSheetOpen)
        {
            Reveal(viewer.NaturalSize, viewer.CanGrow, viewer.KeepsShape);
            viewer.OnShown(); // behind the index sheet a video would play unseen; it starts when the sheet closes
        }

        _contentAfter = _contentAfter == 0 ? Stopwatch.GetElapsedTime(_pressedAt).TotalMilliseconds : _contentAfter;
        _logger.LogDebug("Quick Look: {Kind} visible {Visible:F0} ms, content {Content:F0} ms after the key.", _kind, _visibleAfter, _contentAfter);
    }

    private void SetViewer(QuickLookViewer? viewer)
    {
        var before = _viewer;
        _viewer = viewer;
        if (before is not null && !ReferenceEquals(before, viewer))
        {
            before.Changed -= OnViewerChanged;
            before.OnHidden();
            if (ReferenceEquals(before, _documents))
            {
                before.Element.Visibility = Visibility.Collapsed;
            }
            else
            {
                _viewerHost.Children.Remove(before.Element);
                before.Dispose();
            }
        }

        if (_documents is { } documents && !ReferenceEquals(viewer, documents) && (ReferenceEquals(before, documents) || ViewModel.HasDocument))
        {
            UiThread.Run(documents.CloseAsync); // also a document that was never visible
        }

        if (viewer is not null)
        {
            if (!ReferenceEquals(before, viewer))
            {
                viewer.Changed += OnViewerChanged;
            }

            if (viewer.Element.Parent is null)
            {
                _viewerHost.Children.Add(viewer.Element);
            }

            viewer.Element.Visibility = Visibility.Visible;
            viewer.Element.Opacity = 1;
        }

        UpdateGlass();
        ApplyInsets();
        UpdateChrome();
    }

    /// <summary>Glass needs the canvas behind it. Over the other viewers and the index sheet the capsules are acrylic.</summary>
    private void UpdateGlass() => _glass?.SetSuspended(!ReferenceEquals(_viewer, _documents) || _viewer is null || IsIndexSheetOpen);

    private void OnViewerChanged(object? sender, EventArgs e) => UpdateStatus();

    // ---------------------------------------------------------------- place and size

    /// <summary>Moves the hidden window to the screen it will open on, so that it already has the right scale.</summary>
    private void PlaceOn(nint near)
    {
        var area = DisplayArea.GetFromWindowId(near != 0 ? Win32Interop.GetWindowIdFromWindow(near) : AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        AppWindow.Move(new PointInt32(area.X + (area.Width / 4), area.Y + (area.Height / 4)));
    }

    /// <summary>Gives the window the size of its content, and shows it when it is hidden.</summary>
    private void Reveal(SizeD content, bool canGrow, bool keepsShape)
    {
        if (!IsOpen)
        {
            return;
        }

        var isVisible = AppWindow.IsVisible;
        UpdateEnlarging();
        if (_presentation == QuickLookPresentation.FullScreen)
        {
            ApplyPresentation();
        }
        else
        {
            Resize(content, canGrow, keepsShape);
        }

        if (isVisible)
        {
            return;
        }

        _isFloating = true;
        _documents?.SetInFront(true);
        AnimateIn();

        // With several files the arrow keys go through them, and in full screen nothing else is visible: then the keyboard comes
        // here. Otherwise it stays in Explorer.
        var takesKeyboard = _selection is { HasSeveral: true } || _presentation == QuickLookPresentation.FullScreen;
        AppWindow.Show(activateWindow: false);
        NativeMethods.SetWindowPos(Hwnd, NativeMethods.TopMost, 0, 0, 0, 0, NativeMethods.OrderOnly);
        if (takesKeyboard)
        {
            TakeKeyboard();
        }

        _visibleAfter = Stopwatch.GetElapsedTime(_pressedAt).TotalMilliseconds;
    }

    private void Resize(SizeD content, bool canGrow, bool keepsShape)
    {
        var scale = Scale;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var size = _sizer.GetSize(content, new SizeD(area.Width / scale, area.Height / scale), canGrow, keepsShape);

        // The window has an invisible border for the mouse at the left, the right and the bottom.
        var borderX = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        var borderY = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        var width = (int)Math.Round(size.Width * scale) + borderX;
        var height = (int)Math.Round(size.Height * scale) + borderY;
        var position = AppWindow.Position;
        var centreX = _isPlaced ? position.X + (AppWindow.Size.Width / 2) : area.X + (area.Width / 2);
        var centreY = _isPlaced ? position.Y + (AppWindow.Size.Height / 2) : area.Y + (area.Height / 2);
        _isPlaced = true;
        AppWindow.MoveAndResize(new RectInt32(
            Math.Clamp(centreX - (width / 2), area.X, Math.Max(area.X, area.X + area.Width - width)),
            Math.Clamp(centreY - (height / 2), area.Y, Math.Max(area.Y, area.Y + area.Height - height)),
            width,
            height));
        _root.UpdateLayout(); // otherwise the first frames show the file for the size before
    }

    /// <summary>Makes a window that is smaller than this larger, around its centre and as far as the screen allows.</summary>
    private void EnlargeTo(double width, double height)
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var (position, size, client) = (AppWindow.Position, AppWindow.Size, AppWindow.ClientSize);
        var wide = Math.Min(area.Width, Math.Max(size.Width, (int)Math.Round(width * Scale) + size.Width - client.Width));
        var high = Math.Min(area.Height, Math.Max(size.Height, (int)Math.Round(height * Scale) + size.Height - client.Height));
        if (wide != size.Width || high != size.Height)
        {
            AppWindow.MoveAndResize(new RectInt32(
                Math.Clamp(position.X - ((wide - size.Width) / 2), area.X, area.X + area.Width - wide),
                Math.Clamp(position.Y - ((high - size.Height) / 2), area.Y, area.Y + area.Height - high),
                wide,
                high));
            _root.UpdateLayout();
        }
    }

    private void OnMessage(uint message, nint w, nint l)
    {
        const uint Sizing = 0x0214, ExitSizeMove = 0x0232;
        if (message == Sizing)
        {
            _isSizing = true;
            UpdateEnlarging();
        }
        else if (message == ExitSizeMove && _isSizing)
        {
            // Dragged to another size by its border: from now on every file keeps this size.
            _isSizing = false;
            _sizer.OnUserResized(new SizeD(AppWindow.ClientSize.Width / Scale, AppWindow.ClientSize.Height / Scale));
        }
    }

    /// <summary>In a window the user made larger, and in full screen, a small picture becomes larger, too.</summary>
    private void UpdateEnlarging()
    {
        if (_documents is not null)
        {
            _documents.Canvas.EnlargesPictures = _presentation == QuickLookPresentation.FullScreen || _isSizing || _sizer.UserSize is not null;
        }
    }

    private void AnimateIn()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(_viewerHost);
        var size = new Vector2((float)(AppWindow.ClientSize.Width / Scale), (float)(AppWindow.ClientSize.Height / Scale));
        visual.CenterPoint = new Vector3(size / 2, 0);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.InitialValue = new Vector3(0.94f, 0.94f, 1);
        spring.FinalValue = Vector3.One;
        spring.DampingRatio = 0.72f;
        spring.Period = TimeSpan.FromMilliseconds(38);
        visual.StartAnimation(nameof(Visual.Scale), spring);
        _glass?.TrackAnimation(TimeSpan.FromMilliseconds(700)); // the canvas moves under the glass
    }

    private void SetCloaked(bool isCloaked)
    {
        var value = isCloaked ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(Hwnd, NativeMethods.DwmwaCloak, ref value, sizeof(int));
    }

    private void TakeKeyboard()
    {
        ForegroundRights.Activate(Hwnd);
        _root.Focus(FocusState.Programmatic);
    }

    private void StartGlass()
    {
        if (_glass is not null || _root.XamlRoot is not { } root)
        {
            return;
        }

        _glass = new D3D12GlassSurfaceHost(_services.GetRequiredService<GlassPolicyMonitor>(), DispatcherQueue, _root, _services.GetRequiredService<ILogger<D3D12GlassSurfaceHost>>());
        _glass.SetToolbarBandHeight(TitleBarHeight);
        GlassHosts.Register(root, _glass);
        foreach (var capsule in _capsules)
        {
            capsule.AttachToHost();
        }

        _ = Documents; // the canvas and its GPU resources are the slowest part of the first look
    }

    /// <summary>Tells the host what the keys mean now.</summary>
    internal void ReportState() => _owner.OnStateChanged(new QuickLookState(_presentation, IsHeld, _cameFromWindow, _selection is { HasSeveral: true }, _kind == QuickLookKind.Folder));

    /// <summary>While this is set, neither a key nor Explorer changes the file.</summary>
    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
        ReportState();
        if (!isBusy && _hidesWhenDone)
        {
            _hidesWhenDone = false;
            RequestHide();
        }
    }
}
