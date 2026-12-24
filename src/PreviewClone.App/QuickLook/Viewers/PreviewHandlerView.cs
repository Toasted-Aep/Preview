using System.Drawing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Shell;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// The preview of another program for a type this App does not know. It is a window of its own above the content of ours, so that
/// nothing of ours can be drawn over it.
/// </summary>
internal sealed class PreviewHandlerView : QuickLookViewer
{
    private readonly QuickLookPeekWindow _window;
    private readonly PreviewHandler _handler;
    private readonly Grid _root = new();
    private bool _isShown;

    private PreviewHandlerView(QuickLookPeekWindow window, PreviewHandler handler)
    {
        _window = window;
        _handler = handler;
        _root.LayoutUpdated += OnLayoutUpdated;
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override SizeD NaturalSize => new(860, 1000);

    /// <inheritdoc />
    public override string Detail => $"Preview of another program, {_handler.WindowCount} windows";

    /// <summary>Opens a file.</summary>
    /// <param name="window">The Quick Look window.</param>
    /// <param name="handler">The other program.</param>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer.</returns>
    public static async Task<PreviewHandlerView> OpenAsync(QuickLookPeekWindow window, Guid handler, string path, CancellationToken ct)
        => new(window, await PreviewHandler.OpenAsync(handler, path, window.Hwnd, new Rectangle(0, 0, 800, 600), ct));

    /// <inheritdoc />
    public override void OnShown()
    {
        _isShown = true;
        Place();
    }

    /// <inheritdoc />
    public override void OnHidden()
    {
        _isShown = false;
        Place();
    }

    /// <inheritdoc />
    public override void OnPresentationChanged(bool isFullScreen) => _root.Margin = new Thickness(0, 0, 0, isFullScreen ? 96 : 0); // room for the controls

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _root.LayoutUpdated -= OnLayoutUpdated;
        _handler.Dispose();
    }

    private void OnLayoutUpdated(object? sender, object e) => UiThread.Guard(Place);

    private Rectangle _last;
    private bool _wasShown;

    private void Place()
    {
        if (_root.ActualWidth <= 0 || _root.XamlRoot is null)
        {
            return;
        }

        // Not from TransformToVisual: while the window opens, its content is a little smaller for a moment.
        var scale = _window.Scale;
        var place = new Rectangle(0, (int)Math.Round(_window.ContentTop * scale), (int)Math.Round(_root.ActualWidth * scale), (int)Math.Round(_root.ActualHeight * scale));
        if (place != _last || _isShown != _wasShown)
        {
            (_last, _wasShown) = (place, _isShown);
            _handler.Place(place, _isShown);
        }
    }
}
