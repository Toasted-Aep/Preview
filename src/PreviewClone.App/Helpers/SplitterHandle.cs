using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace PreviewClone.App.Helpers;

/// <summary>A thin vertical drag handle with the west-east resize cursor (sidebar separator).</summary>
public sealed partial class SplitterHandle : Grid
{
    private double _startX;
    private bool _dragging;

    /// <summary>Initializes a new instance of the <see cref="SplitterHandle"/> class.</summary>
    public SplitterHandle()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => EndDrag();
    }

    /// <summary>Raised when a drag starts.</summary>
    public event EventHandler? DragStarted;

    /// <summary>Raised while dragging with the horizontal offset (DIPs) from the drag start.</summary>
    public event EventHandler<double>? DragDelta;

    /// <summary>Raised when a drag ends.</summary>
    public event EventHandler? DragCompleted;

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _startX = e.GetCurrentPoint(null).Position.X;
        _dragging = CapturePointer(e.Pointer);
        if (_dragging)
        {
            DragStarted?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging)
        {
            DragDelta?.Invoke(this, e.GetCurrentPoint(null).Position.X - _startX);
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ReleasePointerCapture(e.Pointer);
        EndDrag();
    }

    private void EndDrag()
    {
        if (_dragging)
        {
            _dragging = false;
            DragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }
}
