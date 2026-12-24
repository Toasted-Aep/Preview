using System.Runtime.CompilerServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;

namespace PreviewClone.App.Ai;

/// <summary>
/// Keeps content under <b>staged</b> redaction boxes inside the app on the Milestone 3 paths that copy or send content
/// (Live Text selection / Copy / Look Up / Summarize, OCR search hits, Copy Subject on a PDF page): M2 already routes
/// export, print and drag-out through a redacted copy. Boxes are the document's <see cref="PdfDocState.StagedRedactions"/>
/// plus the overlay's staged redaction items (PDF user space, like the text layers of PDF pages).
/// </summary>
internal static class RedactionTextFilter
{
    private static readonly ConditionalWeakTable<TextLayer, Filtered> Cache = new();

    /// <summary>Returns the staged redaction boxes of a PDF page in page points (empty for images and unredacted pages).</summary>
    /// <param name="document">The document.</param>
    /// <param name="pageIndex">The page index (document order).</param>
    /// <returns>The boxes.</returns>
    public static IReadOnlyList<RectD> BoxesForPage(PreviewDocument document, int pageIndex)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Payload is not PdfDocState pdf || pageIndex < 0 || pageIndex >= pdf.PageCount)
        {
            return [];
        }

        var pageId = pdf.PageOrder[pageIndex].Id;
        var boxes = new List<RectD>();
        foreach (var staged in pdf.StagedRedactions)
        {
            if (staged.PageId == pageId)
            {
                boxes.Add(staged.BoundsInPagePoints.Normalize());
            }
        }

        if (document.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph)
        {
            foreach (var item in graph.Items)
            {
                if (item is PreviewClone.Overlay.Model.StagedRedactionItem redaction && (item.PageId == pageId || (item.PageId is null && item.PageIndex == pageIndex)))
                {
                    boxes.Add(redaction.Rect);
                }
            }
        }
        else
        {
            foreach (var record in document.Overlay.ToAnnotationRecords())
            {
                if (record.Kind == AnnotationKind.Redact && record.PageIndex == pageIndex)
                {
                    boxes.Add(record.Bounds.Normalize());
                }
            }
        }

        return boxes.Where(b => !b.IsEmpty).ToArray();
    }

    /// <summary>
    /// Returns a text that changes whenever a staged redaction box of the document is added, moved, resized or removed (the
    /// same boxes <see cref="BoxesForPage"/> reads), so a search can tell whether its redaction filtering is out of date.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The signature (empty when nothing is staged or the document is not a PDF).</returns>
    public static string Signature(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Payload is not PdfDocState pdf)
        {
            return string.Empty;
        }

        var text = new System.Text.StringBuilder();
        void Append(string page, RectD box)
            => text.Append(page).Append(':').Append(FormattableString.Invariant($"{box.X:R},{box.Y:R},{box.Width:R},{box.Height:R}")).Append(';');

        foreach (var staged in pdf.StagedRedactions)
        {
            Append(staged.PageId.ToString("N"), staged.BoundsInPagePoints.Normalize());
        }

        if (document.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph)
        {
            foreach (var item in graph.Items)
            {
                if (item is PreviewClone.Overlay.Model.StagedRedactionItem redaction)
                {
                    Append(item.PageId?.ToString("N") ?? item.PageIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), redaction.Rect);
                }
            }
        }
        else
        {
            foreach (var record in document.Overlay.ToAnnotationRecords())
            {
                if (record.Kind == AnnotationKind.Redact)
                {
                    Append(record.PageIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), record.Bounds.Normalize());
                }
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Returns <paramref name="layer"/> without the words whose quads touch a staged redaction box of its page (lines left
    /// without words are dropped), or the layer itself when nothing is staged there. Results are cached per layer and box set.
    /// </summary>
    /// <param name="document">The document the layer belongs to.</param>
    /// <param name="layer">The layer (PDF page points or image pixels).</param>
    /// <returns>The filtered layer.</returns>
    public static TextLayer Apply(PreviewDocument document, TextLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.Space != CoordinateSpaceKind.PdfPagePoints || layer.IsEmpty)
        {
            return layer;
        }

        var pageIndex = layer.PageIndex;
        if (layer.PageId is { } id && document.Payload is PdfDocState pdf)
        {
            var found = pdf.PageOrder.ToList().FindIndex(p => p.Id == id);
            pageIndex = found >= 0 ? found : pageIndex;
        }

        var boxes = BoxesForPage(document, pageIndex);
        if (boxes.Count == 0)
        {
            return layer;
        }

        var signature = string.Join(';', boxes.Select(b => FormattableString.Invariant($"{b.X:R},{b.Y:R},{b.Width:R},{b.Height:R}")));
        if (Cache.TryGetValue(layer, out var cached) && cached.Signature == signature)
        {
            return cached.Layer;
        }

        var filtered = OcrGeometry.RemoveWordsIn(layer, boxes);
        Cache.AddOrUpdate(layer, new Filtered(signature, filtered));
        return filtered;
    }

    /// <summary>
    /// Paints the staged redaction boxes of a rendered PDF page opaque black (BGRA frames), so a cut-out taken from the
    /// render cannot carry the hidden pixels to the clipboard.
    /// </summary>
    /// <param name="frame">The rendered page.</param>
    /// <param name="boxes">The boxes in page points.</param>
    /// <param name="geometry">The page geometry used for the render.</param>
    public static void BlackOut(ImageFrameBuffer frame, IReadOnlyList<RectD> boxes, PdfPageGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (boxes.Count == 0)
        {
            return;
        }

        if (frame.Format is not (PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight))
        {
            throw new NotSupportedException("Only 8-bit BGRA page renders can be masked.");
        }

        var toPixels = OcrGeometry.PagePointsToPixels(geometry, frame.Width, frame.Height);
        foreach (var box in boxes)
        {
            var px = RectD.BoundingBox([toPixels.Transform(new PointD(box.X, box.Y)), toPixels.Transform(new PointD(box.Right, box.Y)), toPixels.Transform(new PointD(box.Right, box.Bottom)), toPixels.Transform(new PointD(box.X, box.Bottom))]);
            var x0 = Math.Clamp((int)Math.Floor(px.X) - 1, 0, frame.Width);
            var x1 = Math.Clamp((int)Math.Ceiling(px.Right) + 1, 0, frame.Width);
            var y0 = Math.Clamp((int)Math.Floor(px.Y) - 1, 0, frame.Height);
            var y1 = Math.Clamp((int)Math.Ceiling(px.Bottom) + 1, 0, frame.Height);
            for (var y = y0; y < y1; y++)
            {
                var row = frame.GetRow(y);
                for (var x = x0; x < x1; x++)
                {
                    row[(x * 4) + 0] = 0;
                    row[(x * 4) + 1] = 0;
                    row[(x * 4) + 2] = 0;
                    row[(x * 4) + 3] = 255;
                }
            }
        }
    }

    private sealed record Filtered(string Signature, TextLayer Layer);
}
