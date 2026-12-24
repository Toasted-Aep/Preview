using PreviewClone.Core.Documents;

namespace PreviewClone.App.Overlay;

/// <content>
/// Per-frame image markup: the overlay page of a multi-frame image is its active frame. When the frame changes (sidebar,
/// slideshow keys, or an undo that switches to the frame it reverts) a text edit in progress is committed to its own
/// frame, a gesture in progress is cancelled, items of other frames leave the selection (so Delete or a style change never
/// touches markup that is not shown) and new markup goes to the frame now shown.
/// </content>
public sealed partial class Win2DOverlayPresenter
{
    private int _shownFrame;

    /// <summary>Returns the shown frame of <paramref name="image"/> when <paramref name="pageIndex"/> is its overlay page; otherwise <see langword="null"/>.</summary>
    /// <param name="image">The image payload of the current document.</param>
    /// <param name="pageIndex">The overlay page index.</param>
    /// <returns>The frame, or <see langword="null"/>.</returns>
    private ImageFrameBuffer? ShownImageFrame(ImageDocState image, int pageIndex)
        => _document is { } document && image.Frames.Count > 0 && pageIndex == ImageFrameMarkup.ActiveFrame(document) ? image.Frames[pageIndex] : null;

    /// <summary>Follows a change of the active frame of a multi-frame image (called on every view change).</summary>
    private void SyncShownFrame()
    {
        if (_document is not { Payload: ImageDocState } document)
        {
            return;
        }

        var frame = ImageFrameMarkup.ActiveFrame(document);
        if (frame == _shownFrame)
        {
            return;
        }

        _shownFrame = frame;
        EndTextEdit(commit: true);
        _controller?.Cancel();
        if (_graph is { } graph && !graph.Selection.IsEmpty)
        {
            var kept = graph.GetSelectedItems().Where(i => i.PageIndex == frame).Select(i => i.Id).ToArray();
            if (kept.Length != graph.Selection.SelectedIds.Count)
            {
                graph.Selection.SetSelection(kept);
            }
        }

        if (_controller is { } controller)
        {
            controller.CurrentPageIndex = frame;
        }

        Invalidate();
    }
}
