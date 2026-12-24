using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// Computes where each PDF page sits in view space (DIPs at 100 % zoom) for a <see cref="PdfLayoutMode"/>.
/// Pure and deterministic.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="PdfLayoutMode.ContinuousScroll"/>: pages stacked vertically, centred horizontally,
/// <see cref="PdfPageLayoutOptions.PageSpacing"/> apart.</item>
/// <item><see cref="PdfLayoutMode.SinglePage"/>: one page at a time, centred horizontally at the top margin.</item>
/// <item><see cref="PdfLayoutMode.TwoPages"/>: one spread at a time. Spreads are (0,1), (2,3)… or, with
/// <see cref="PdfPageLayoutOptions.TwoPagesCoverAlone"/>, (0), (1,2)…; the left page ends and the right page starts
/// <see cref="PdfPageLayoutOptions.SpreadGap"/>/2 from the content centre line, pages are vertically centred.</item>
/// </list>
/// The content width is at least <c>viewportWidth</c> (pass the canvas width divided by the zoom so pages stay
/// centred while zooming).
/// </remarks>
public sealed class PdfPageLayoutEngine
{
    /// <summary>Initializes a new engine.</summary>
    /// <param name="options">The layout options (defaults when <see langword="null"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is negative or the scale is not positive.</exception>
    public PdfPageLayoutEngine(PdfPageLayoutOptions? options = null)
    {
        Options = options ?? PdfPageLayoutOptions.Default;
        if (Options.PageSpacing < 0 || Options.SpreadGap < 0 || Options.Margin < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Spacing and margins must not be negative.");
        }

        if (!(Options.DipsPerPoint > 0) || !double.IsFinite(Options.DipsPerPoint))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DipsPerPoint must be positive and finite.");
        }
    }

    /// <summary>Gets the options.</summary>
    public PdfPageLayoutOptions Options { get; }

    /// <summary>Computes the layout.</summary>
    /// <param name="pageDisplaySizesPoints">Each page's display size in points (<see cref="PdfPageGeometry.DisplaySizePoints"/>).</param>
    /// <param name="mode">The layout mode.</param>
    /// <param name="viewportWidth">The viewport width in view DIPs (minimum content width).</param>
    /// <param name="currentPageIndex">The current page (selects the displayed page/spread in paged modes; clamped).</param>
    /// <returns>The layout.</returns>
    public PdfPageLayout Compute(IReadOnlyList<SizeD> pageDisplaySizesPoints, PdfLayoutMode mode, double viewportWidth, int currentPageIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(pageDisplaySizesPoints);
        var count = pageDisplaySizesPoints.Count;
        var width = double.IsFinite(viewportWidth) ? Math.Max(0, viewportWidth) : 0;
        var margin = Options.Margin;
        if (count == 0)
        {
            return new PdfPageLayout(mode, [], new SizeD(width, 0), [], 0, margin);
        }

        var sizes = new SizeD[count];
        for (var i = 0; i < count; i++)
        {
            var s = pageDisplaySizesPoints[i];
            sizes[i] = new SizeD(SanitizeLength(s.Width) * Options.DipsPerPoint, SanitizeLength(s.Height) * Options.DipsPerPoint);
        }

        var current = Math.Clamp(currentPageIndex, 0, count - 1);
        return mode switch
        {
            PdfLayoutMode.SinglePage => LayoutSinglePage(sizes, width, current),
            PdfLayoutMode.TwoPages => LayoutTwoPages(sizes, width, current),
            _ => LayoutContinuous(sizes, width),
        };
    }

    private PdfPageLayout LayoutContinuous(SizeD[] sizes, double viewportWidth)
    {
        var margin = Options.Margin;
        var maxWidth = sizes.Max(s => s.Width);
        var contentWidth = Math.Max(viewportWidth, maxWidth + (2 * margin));
        var slots = new RectD[sizes.Length];
        var spreads = new IReadOnlyList<int>[sizes.Length];
        var y = margin;
        for (var i = 0; i < sizes.Length; i++)
        {
            slots[i] = new RectD((contentWidth - sizes[i].Width) / 2, y, sizes[i].Width, sizes[i].Height);
            spreads[i] = [i];
            y += sizes[i].Height;
            if (i < sizes.Length - 1)
            {
                y += Options.PageSpacing;
            }
        }

        return new PdfPageLayout(PdfLayoutMode.ContinuousScroll, slots, new SizeD(contentWidth, y + margin), spreads, 0, margin);
    }

    private PdfPageLayout LayoutSinglePage(SizeD[] sizes, double viewportWidth, int current)
    {
        var margin = Options.Margin;
        var slots = new RectD[sizes.Length];
        var spreads = new IReadOnlyList<int>[sizes.Length];
        for (var i = 0; i < sizes.Length; i++)
        {
            var contentWidth = Math.Max(viewportWidth, sizes[i].Width + (2 * margin));
            slots[i] = new RectD((contentWidth - sizes[i].Width) / 2, margin, sizes[i].Width, sizes[i].Height);
            spreads[i] = [i];
        }

        var size = new SizeD(
            Math.Max(viewportWidth, sizes[current].Width + (2 * margin)),
            sizes[current].Height + (2 * margin));
        return new PdfPageLayout(PdfLayoutMode.SinglePage, slots, size, spreads, current, margin);
    }

    private PdfPageLayout LayoutTwoPages(SizeD[] sizes, double viewportWidth, int current)
    {
        var margin = Options.Margin;
        var gap = Options.SpreadGap;
        var spreads = new List<IReadOnlyList<int>>();
        var start = 0;
        if (Options.TwoPagesCoverAlone)
        {
            // Book mode: the cover sits alone on the right-hand side.
            spreads.Add([0]);
            start = 1;
        }

        for (var i = start; i < sizes.Length; i += 2)
        {
            spreads.Add(i + 1 < sizes.Length ? [i, i + 1] : [i]);
        }

        var slots = new RectD[sizes.Length];
        var contentSizes = new SizeD[spreads.Count];
        for (var s = 0; s < spreads.Count; s++)
        {
            var pages = spreads[s];
            var coverAlone = Options.TwoPagesCoverAlone && s == 0;
            int? left = coverAlone ? null : pages[0];
            int? right = coverAlone ? pages[0] : pages.Count > 1 ? pages[1] : null;
            var leftWidth = left is { } l ? sizes[l].Width : 0;
            var rightWidth = right is { } r ? sizes[r].Width : 0;
            var height = Math.Max(left is { } lh ? sizes[lh].Height : 0, right is { } rh ? sizes[rh].Height : 0);
            var halfWidth = Math.Max(leftWidth, rightWidth) + (gap / 2);
            var contentWidth = Math.Max(viewportWidth, (2 * halfWidth) + (2 * margin));
            var center = contentWidth / 2;
            if (left is { } li)
            {
                slots[li] = new RectD(center - (gap / 2) - sizes[li].Width, margin + ((height - sizes[li].Height) / 2), sizes[li].Width, sizes[li].Height);
            }

            if (right is { } ri)
            {
                slots[ri] = new RectD(center + (gap / 2), margin + ((height - sizes[ri].Height) / 2), sizes[ri].Width, sizes[ri].Height);
            }

            contentSizes[s] = new SizeD(contentWidth, height + (2 * margin));
        }

        var spreadArray = spreads.ToArray();
        var currentSpread = Array.FindIndex(spreadArray, p => p.Contains(current));
        return new PdfPageLayout(PdfLayoutMode.TwoPages, slots, contentSizes[currentSpread], spreadArray, currentSpread, margin);
    }

    private static double SanitizeLength(double value) => double.IsFinite(value) && value > 0 ? value : 0;
}
