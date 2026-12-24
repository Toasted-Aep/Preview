using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PreviewClone.App.Helpers;
using Windows.Foundation;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// A scrolling area of any length that draws only what is visible: files with a million lines cost no more than short ones. Selecting
/// with the mouse, scrolling while dragging, and copying are here; what is drawn is up to the derived class.
/// </summary>
internal abstract partial class ScrolledCanvas : UserControl, IDisposable
{
    private readonly Grid _root = new();
    private readonly Grid _extent = new() { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScrollViewer _scroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, ZoomMode = ZoomMode.Disabled };
    private CanvasControl? _canvas;
    private DispatcherQueueTimer? _dragTimer;
    private Point _dragPoint;
    private bool _isDragging;
    private long _lastClick;
    private int _clicks;

    /// <summary>Initializes a new instance of the <see cref="ScrolledCanvas"/> class.</summary>
    /// <param name="name">The name for screen readers.</param>
    protected ScrolledCanvas(string name)
    {
        AutomationProperties.SetName(this, name);
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        _canvas = new CanvasControl { IsHitTestVisible = false };
        _canvas.Draw += OnDraw;
        _scroller.Content = _extent;
        _scroller.IsTabStop = false;
        _root.Children.Add(_canvas);
        _root.Children.Add(_scroller);
        Content = _root;
        _scroller.ViewChanged += (_, _) => Invalidate();
        _scroller.SizeChanged += (_, _) => UiThread.Guard(() =>
        {
            OnViewportChanged();
            Invalidate();
        });
        ActualThemeChanged += (_, _) => Invalidate();
        _extent.PointerPressed += OnPressed;
        _extent.PointerMoved += OnMoved;
        _extent.PointerReleased += OnReleased;
        _extent.PointerCaptureLost += (_, _) => EndDrag();
        KeyDown += OnKey;
        var copy = new MenuFlyoutItem { Text = "Copy", KeyboardAcceleratorTextOverride = "Ctrl+C" };
        copy.Click += (_, _) => CopySelection();
        var all = new MenuFlyoutItem { Text = "Select All", KeyboardAcceleratorTextOverride = "Ctrl+A" };
        all.Click += (_, _) => SelectAll();
        var menu = new MenuFlyout { Items = { copy, all } };
        menu.Opening += (_, _) => copy.IsEnabled = HasSelection;
        ContextFlyout = menu;
    }

    /// <summary>Gets the part of the content that is visible.</summary>
    public Rect Viewport => new(_scroller.HorizontalOffset, _scroller.VerticalOffset, Math.Max(0, _scroller.ViewportWidth), Math.Max(0, _scroller.ViewportHeight));

    /// <summary>Gets a value indicating whether something is selected.</summary>
    public abstract bool HasSelection { get; }

    /// <summary>Selects everything.</summary>
    public abstract void SelectAll();

    /// <summary>Copies what is selected.</summary>
    /// <returns>Whether there was something.</returns>
    public bool CopySelection()
    {
        if (!HasSelection)
        {
            return false;
        }

        Ai.ClipboardWriter.SetText(GetSelectedText());
        return true;
    }

    /// <summary>Returns the selected text.</summary>
    /// <returns>The text.</returns>
    public abstract string GetSelectedText();

    /// <inheritdoc />
    public void Dispose()
    {
        _dragTimer?.Stop();
        if (_canvas is not null)
        {
            _canvas.Draw -= OnDraw;
            _root.Children.Remove(_canvas);
            _canvas.RemoveFromVisualTree();
            _canvas = null;
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Draws the visible part again.</summary>
    public void Invalidate() => _canvas?.Invalidate();

    /// <summary>Scrolls to a place.</summary>
    /// <param name="x">The left edge, or <see langword="null"/> to leave it.</param>
    /// <param name="y">The top edge, or <see langword="null"/> to leave it.</param>
    public void ScrollTo(double? x, double? y) => _scroller.ChangeView(x, y, null, true);

    /// <summary>Changes the size of the content.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    protected void SetExtent(double width, double height)
    {
        _extent.Width = Math.Max(0, width);
        _extent.Height = Math.Max(0, height);
    }

    /// <summary>The visible area changed its size.</summary>
    protected virtual void OnViewportChanged()
    {
    }

    /// <summary>Draws the visible part.</summary>
    /// <param name="session">Draws in DIP from the top left corner of the view.</param>
    /// <param name="viewport">What is visible of the content.</param>
    protected abstract void Draw(CanvasDrawingSession session, Rect viewport);

    /// <summary>The user pressed the mouse button.</summary>
    /// <param name="point">Where, in the content.</param>
    /// <param name="clicks">1, or 2 and 3 for a double and triple click.</param>
    /// <param name="extends">Whether Shift is down.</param>
    protected abstract void BeginSelection(Point point, int clicks, bool extends);

    /// <summary>The user drags.</summary>
    /// <param name="point">Where, in the content.</param>
    protected abstract void ExtendSelection(Point point);

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args) => UiThread.Guard(() => Draw(args.DrawingSession, Viewport));

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_extent);
        Focus(FocusState.Pointer);
        if (!point.Properties.IsLeftButtonPressed || point.PointerDeviceType == PointerDeviceType.Touch)
        {
            return;
        }

        var now = Environment.TickCount64;
        var isNear = Math.Abs(point.Position.X - _dragPoint.X) < 4 && Math.Abs(point.Position.Y - _dragPoint.Y) < 4;
        _clicks = now - _lastClick < 500 && isNear ? (_clicks % 3) + 1 : 1;
        _lastClick = now;
        _dragPoint = point.Position;
        BeginSelection(point.Position, _clicks, e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift));
        _isDragging = _clicks == 1 && _extent.CapturePointer(e.Pointer);
        Invalidate();
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        _dragPoint = e.GetCurrentPoint(_extent).Position;
        ExtendSelection(_dragPoint);
        Invalidate();
        var view = Viewport;
        if (_dragPoint.Y < view.Top || _dragPoint.Y > view.Bottom)
        {
            _dragTimer ??= UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(30), isRepeating: true, static canvas => canvas.ScrollWhileDragging());
            _dragTimer.Start();
        }
        else
        {
            _dragTimer?.Stop();
        }
    }

    private void ScrollWhileDragging()
    {
        var view = Viewport;
        var distance = _dragPoint.Y < view.Top ? _dragPoint.Y - view.Top : _dragPoint.Y > view.Bottom ? _dragPoint.Y - view.Bottom : 0;
        if (!_isDragging || distance == 0)
        {
            _dragTimer?.Stop();
            return;
        }

        var target = Math.Clamp(view.Top + (distance * 0.5), 0, _scroller.ScrollableHeight);
        _dragPoint.Y += target - view.Top;
        ScrollTo(null, target);
        ExtendSelection(_dragPoint);
        Invalidate();
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        EndDrag();
        _extent.ReleasePointerCapture(e.Pointer);
    }

    private void EndDrag()
    {
        _isDragging = false;
        _dragTimer?.Stop();
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        var isControl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var view = Viewport;
        switch (e.Key)
        {
            case VirtualKey.A when isControl:
                SelectAll();
                Invalidate();
                break;
            case VirtualKey.C when isControl:
                CopySelection();
                break;
            case VirtualKey.PageDown:
                ScrollTo(null, view.Top + (view.Height * 0.9));
                break;
            case VirtualKey.PageUp:
                ScrollTo(null, Math.Max(0, view.Top - (view.Height * 0.9)));
                break;
            case VirtualKey.Home:
                ScrollTo(0, 0);
                break;
            case VirtualKey.End:
                ScrollTo(null, _scroller.ScrollableHeight);
                break;
            default:
                return;
        }

        e.Handled = true;
    }
}
