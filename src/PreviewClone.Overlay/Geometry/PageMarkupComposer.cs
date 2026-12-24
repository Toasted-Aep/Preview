using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Geometry;

/// <summary>
/// One step of drawing a page's markup over its rendered pixels: either highlight fills that are blended with the pixels
/// (<see cref="Highlights"/>) or primitives that are painted on top (<see cref="Primitives"/>). Exactly one list is non-empty.
/// </summary>
/// <param name="Highlights">The highlight fills in document space.</param>
/// <param name="Primitives">The primitives in document space, in drawing order.</param>
public sealed record PageMarkupStep(IReadOnlyList<DarkHighlightFill> Highlights, IReadOnlyList<OverlayPrimitive> Primitives);

/// <summary>
/// Plans and blends the markup of a small page rendition (sidebar thumbnails) so it matches the canvas: the page is rendered
/// without its overlay-managed markup, highlights are blended with the page pixels (screen in Dark Appearance like the canvas
/// highlight pass, multiply on light paper) and everything else is painted on top by the presenter's drawing code.
/// </summary>
public static class PageMarkupComposer
{
    /// <summary>
    /// Splits page primitives into composition steps. In Dark Appearance all highlights come first, because the canvas blends
    /// them with the page below the overlay layer; on light paper they keep their place in the drawing order.
    /// </summary>
    /// <param name="primitives">The primitives of <see cref="OverlayGeometryBuilder.BuildPage"/> in drawing order.</param>
    /// <param name="isDarkAppearance">Whether the page is shown in Dark Appearance.</param>
    /// <returns>The steps in order; empty when there is nothing to draw.</returns>
    public static IReadOnlyList<PageMarkupStep> Plan(IReadOnlyList<OverlayPrimitive> primitives, bool isDarkAppearance)
    {
        ArgumentNullException.ThrowIfNull(primitives);
        var steps = new List<PageMarkupStep>();
        var blend = isDarkAppearance ? OverlayBlendHint.Screen : OverlayBlendHint.Multiply;
        var highlights = new List<DarkHighlightFill>();
        var painted = new List<OverlayPrimitive>();
        foreach (var primitive in primitives)
        {
            if (DarkHighlightFill.TryCreate(primitive, blend, out var fill))
            {
                if (!isDarkAppearance)
                {
                    FlushPainted();
                }

                if (fill.Quads.Count > 0)
                {
                    highlights.Add(fill);
                }
            }
            else
            {
                if (!isDarkAppearance)
                {
                    FlushHighlights();
                }

                painted.Add(primitive);
            }
        }

        FlushHighlights();
        FlushPainted();
        return steps;

        void FlushHighlights()
        {
            if (highlights.Count > 0)
            {
                steps.Add(new PageMarkupStep(highlights.ToArray(), []));
                highlights.Clear();
            }
        }

        void FlushPainted()
        {
            if (painted.Count > 0)
            {
                steps.Add(new PageMarkupStep([], painted.ToArray()));
                painted.Clear();
            }
        }
    }

    /// <summary>Returns the transform from page points to the pixels of a rendition of the whole page.</summary>
    /// <param name="page">The page geometry the rendition was made with.</param>
    /// <param name="width">The rendition width in pixels.</param>
    /// <param name="height">The rendition height in pixels.</param>
    /// <returns>The document → pixel transform.</returns>
    public static Matrix2D GetDocumentToPixels(PdfPageGeometry page, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(page);
        var size = page.DisplaySizePoints;
        return page.PageToDisplay * Matrix2D.CreateScale(width / Math.Max(1e-6, size.Width), height / Math.Max(1e-6, size.Height));
    }

    /// <summary>
    /// Blends highlight fills into the page pixels in place: the canvas's screen blend in Dark Appearance, multiply on light
    /// paper. Later fills blend over earlier ones.
    /// </summary>
    /// <param name="target">The page rendition (<see cref="PixelFormatKind.Bgra8Premultiplied"/>), modified in place.</param>
    /// <param name="highlights">The fills in document space.</param>
    /// <param name="documentToPixels">The transform of <see cref="GetDocumentToPixels"/>.</param>
    /// <param name="isDarkAppearance">Whether the page is shown in Dark Appearance.</param>
    public static void BlendHighlights(ImageFrameBuffer target, IReadOnlyList<DarkHighlightFill> highlights, Matrix2D documentToPixels, bool isDarkAppearance)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(highlights);
        foreach (var fill in highlights)
        {
            var layer = new CanvasHighlightLayer(fill.Quads, fill.Color) { ItemId = fill.ItemId };
            if (isDarkAppearance)
            {
                CanvasHighlightMath.Apply(target, layer, documentToPixels);
            }
            else
            {
                CanvasHighlightMath.ApplyMultiply(target, layer, documentToPixels);
            }
        }
    }
}
