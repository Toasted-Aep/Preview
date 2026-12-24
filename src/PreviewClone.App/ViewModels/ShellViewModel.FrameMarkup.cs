using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Helpers;
using PreviewClone.App.Imaging;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.ViewModels;

/// <content>
/// Per-frame image markup in the sidebar: every frame thumbnail of a multi-frame image (and the thumbnail of a single image)
/// shows that frame's own markup, drawn after the Adjust Color stack like Save / Export burn it in. Thumbnails are rebuilt
/// whenever the document's undo stack changes, so each markup command refreshes them; the selected thumbnail follows the
/// frame shown on the canvas.
/// </content>
internal sealed partial class ShellViewModel
{
    private Win2DOverlayRasterizer? _thumbnailMarkup;
    private bool _thumbnailMarkupResolved;

    /// <summary>Gets the App's markup rasterizer, or <see langword="null"/> when another one is registered.</summary>
    private Win2DOverlayRasterizer? ThumbnailMarkup
    {
        get
        {
            if (!_thumbnailMarkupResolved)
            {
                _thumbnailMarkupResolved = true;
                _thumbnailMarkup = Services.GetService<IOverlayRasterizer>() as Win2DOverlayRasterizer;
            }

            return _thumbnailMarkup;
        }
    }

    /// <summary>
    /// Keeps the selected frame thumbnail on the frame the canvas shows when the frame changes outside the sidebar (an undo
    /// or redo that switches to the frame it reverts, revealing an annotation of another frame, scripted steps).
    /// </summary>
    private void OnFrameViewStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DocumentViewState.ActiveIndex))
        {
            return;
        }

        UiThread.Post(() =>
        {
            if (_document is not { Payload: ImageDocState } doc || !ReferenceEquals(sender, doc.ViewState))
            {
                return;
            }

            var changed = false;
            foreach (var item in Thumbnails)
            {
                if (item.Kind == ThumbnailKind.Frame && item.IsSelected != (item.Index == doc.ViewState.ActiveIndex))
                {
                    item.IsSelected = item.Index == doc.ViewState.ActiveIndex;
                    changed = true;
                }
            }

            if (changed)
            {
                ThumbnailSelectionSynced?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    /// <summary>Creates the thumbnail of frame <paramref name="frameIndex"/> with the committed adjustments and the frame's markup. Call on the UI thread.</summary>
    /// <param name="document">The image document.</param>
    /// <param name="image">Its payload.</param>
    /// <param name="frameIndex">The frame index.</param>
    /// <param name="maxSide">The thumbnail's longest side in pixels.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The thumbnail.</returns>
    private async Task<Microsoft.UI.Xaml.Media.ImageSource> CreateFrameThumbnailAsync(PreviewDocument document, ImageDocState image, int frameIndex, int maxSide, CancellationToken ct)
    {
        var frame = image.Frames[frameIndex];
        var adjustments = image.Adjustments;
        var small = await Task.Run(
            () =>
            {
                var thumbnail = FrameBufferConversions.CreateThumbnail(frame, maxSide);
                return adjustments is null || adjustments.IsIdentity
                    ? thumbnail
                    : s_thumbnailAdjuster.Apply(thumbnail, adjustments, gainMap: null, headroom: 1.0, ct);
            },
            ct).ConfigureAwait(true);

        if (ThumbnailMarkup is { } markup && markup.HasMarkup(document, frameIndex))
        {
            try
            {
                small = await markup.RasterizeScaledAsync(document, frameIndex, frame.Width, frame.Height, small, ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                _logger.LogDebug(ex, "Drawing the markup of frame {Frame} into its thumbnail failed.", frameIndex + 1);
            }
        }

        return FrameBufferConversions.ToWriteableBitmap(small);
    }
}
