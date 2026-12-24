using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Interaction;

/// <summary>The text-selection rectangles of one page, as the App reads them from the PDF text layer.</summary>
/// <param name="PageIndex">The zero-based page index.</param>
/// <param name="PageId">The <see cref="Core.Documents.PdfPageRef.Id"/> of the page, or <see langword="null"/> to resolve it through <see cref="OverlaySceneGraph.PageIdResolver"/>.</param>
/// <param name="Quads">The selection rectangles in page points (for example <c>IPdfDocumentHandle.GetTextRectsAsync</c>).</param>
public sealed record TextSelectionQuads(int PageIndex, Guid? PageId, IReadOnlyList<RectD> Quads);

/// <summary>
/// Redaction Selection mode (SPEC §4, M2-DESIGN §4): turns a text selection into staged redaction boxes. The selection
/// rectangles are merged into one box per text line (rectangles that overlap vertically by at least
/// <see cref="SameLineOverlap"/> of the shorter one and are at most <see cref="MaxWordGap"/> line heights apart
/// horizontally), optionally padded, and added as <see cref="StagedRedactionItem"/>s in a single undo step.
/// </summary>
public static class RedactionSelection
{
    /// <summary>The minimum vertical overlap, as a fraction of the shorter rectangle, for two rectangles to share a line.</summary>
    public const double SameLineOverlap = 0.5;

    /// <summary>The largest horizontal gap, in line heights, bridged when merging rectangles of one line (word spacing, not columns).</summary>
    public const double MaxWordGap = 1.0;

    /// <summary>The undo description of the command.</summary>
    public const string UndoDescription = "Redact Selection";

    /// <summary>Merges selection rectangles into one rectangle per text line.</summary>
    /// <param name="quads">The selection rectangles (empty and non-finite ones are ignored).</param>
    /// <param name="padding">Extra margin added on every side of each line box, in page units (≥ 0).</param>
    /// <returns>The line boxes, ordered top to bottom for y-down and bottom to top for y-up spaces (by ascending Y), then left to right.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="padding"/> is negative or not finite.</exception>
    public static IReadOnlyList<RectD> MergeIntoLines(IEnumerable<RectD> quads, double padding = 0)
    {
        ArgumentNullException.ThrowIfNull(quads);
        if (!(padding >= 0) || !double.IsFinite(padding))
        {
            throw new ArgumentOutOfRangeException(nameof(padding), padding, "Padding must be finite and not negative.");
        }

        var lines = quads
            .Select(q => q.Normalize())
            .Where(q => !q.IsEmpty && double.IsFinite(q.X) && double.IsFinite(q.Y) && double.IsFinite(q.Width) && double.IsFinite(q.Height))
            .ToList();

        // Merge until stable: a rectangle can bridge two partial lines.
        bool merged;
        do
        {
            merged = false;
            for (var i = 0; i < lines.Count && !merged; i++)
            {
                for (var j = i + 1; j < lines.Count; j++)
                {
                    if (SameLine(lines[i], lines[j]))
                    {
                        lines[i] = lines[i].Union(lines[j]);
                        lines.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
            }
        }
        while (merged);

        return lines
            .Select(l => padding > 0 ? l.Inflate(padding) : l)
            .OrderBy(l => l.Y)
            .ThenBy(l => l.X)
            .ToArray();
    }

    /// <summary>Creates one staged redaction per merged text line of every page.</summary>
    /// <param name="pages">The selection rectangles per page.</param>
    /// <param name="padding">Extra margin around each line box, in page units.</param>
    /// <param name="pageIdResolver">Resolves a page identifier when <see cref="TextSelectionQuads.PageId"/> is <see langword="null"/>.</param>
    /// <returns>The new items (black fill and stroke, like the Redaction tool).</returns>
    public static IReadOnlyList<StagedRedactionItem> CreateItems(IEnumerable<TextSelectionQuads> pages, double padding = 0, Func<int, Guid?>? pageIdResolver = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var style = OverlayStyle.Default with { StrokeColor = ColorRgba.Black, FillColor = ColorRgba.Black };
        var items = new List<StagedRedactionItem>();
        foreach (var page in pages)
        {
            ArgumentNullException.ThrowIfNull(page);
            var pageId = page.PageId ?? pageIdResolver?.Invoke(page.PageIndex);
            foreach (var line in MergeIntoLines(page.Quads ?? [], padding))
            {
                items.Add(new StagedRedactionItem { Rect = line, PageIndex = page.PageIndex, PageId = pageId, Style = style });
            }
        }

        return items;
    }

    /// <summary>Creates the single undoable command that stages the selection's redactions.</summary>
    /// <param name="graph">The PDF document's scene graph.</param>
    /// <param name="pages">The selection rectangles per page.</param>
    /// <param name="padding">Extra margin around each line box, in page units.</param>
    /// <returns>The command (execute it on the document's undo stack), or <see langword="null"/> when the selection is empty.</returns>
    public static IDocumentCommand? CreateCommand(OverlaySceneGraph graph, IEnumerable<TextSelectionQuads> pages, double padding = 0)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var items = CreateItems(pages, padding, graph.PageIdResolver);
        return items.Count == 0 ? null : new AddOverlayItemsCommand(graph, items, select: true, UndoDescription);
    }

    /// <summary>Creates the single undoable command that stages the redactions of a one-page selection.</summary>
    /// <param name="graph">The PDF document's scene graph.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="pageId">The page identifier, or <see langword="null"/> to resolve it through the graph.</param>
    /// <param name="quads">The selection rectangles in page points.</param>
    /// <param name="padding">Extra margin around each line box, in page units.</param>
    /// <returns>The command, or <see langword="null"/> when the selection is empty.</returns>
    public static IDocumentCommand? CreateCommand(OverlaySceneGraph graph, int pageIndex, Guid? pageId, IEnumerable<RectD> quads, double padding = 0)
    {
        ArgumentNullException.ThrowIfNull(quads);
        return CreateCommand(graph, [new TextSelectionQuads(pageIndex, pageId, quads.ToArray())], padding);
    }

    private static bool SameLine(RectD a, RectD b)
    {
        var overlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        var shorter = Math.Min(a.Height, b.Height);
        if (overlap < SameLineOverlap * shorter)
        {
            return false;
        }

        var gap = Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right);
        return gap <= MaxWordGap * Math.Max(a.Height, b.Height);
    }
}
