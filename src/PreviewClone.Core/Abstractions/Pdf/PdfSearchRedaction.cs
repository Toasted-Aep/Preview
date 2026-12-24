using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>
/// Keeps text under <b>staged</b> redaction boxes out of the Search Results list, like recognised (Live Text) words under
/// staged boxes are kept out of OCR search hits. A hit whose rectangles touch a box of its page is dropped. A hit elsewhere
/// on a page with staged boxes keeps only its matched text: the context of an excerpt can come from anywhere in the page's
/// reading order, so it could quote the text being redacted.
/// </summary>
public static class PdfSearchRedaction
{
    /// <summary>Returns whether a hit touches one of the given boxes.</summary>
    /// <param name="hit">The hit (rectangles in page space).</param>
    /// <param name="boxes">The staged redaction boxes of the hit's page (page space).</param>
    /// <returns>Whether the hit is (partly) under a box.</returns>
    public static bool IsUnderBox(PdfSearchHit hit, IReadOnlyList<RectD> boxes)
    {
        ArgumentNullException.ThrowIfNull(hit);
        ArgumentNullException.ThrowIfNull(boxes);
        foreach (var quad in hit.Quads)
        {
            var bounds = quad.Normalize();
            foreach (var box in boxes)
            {
                if (bounds.IntersectsWith(box.Normalize()))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the hit with an excerpt reduced to its matched text (with ellipses for the removed context), or the hit itself
    /// when its excerpt has no context.
    /// </summary>
    /// <param name="hit">The hit.</param>
    /// <param name="query">The query (locates the match when the hit has no match offsets).</param>
    /// <param name="matchCase">Whether the search was case-sensitive.</param>
    /// <returns>The hit without context.</returns>
    public static PdfSearchHit WithoutContext(PdfSearchHit hit, string? query, bool matchCase = false)
    {
        ArgumentNullException.ThrowIfNull(hit);
        var snippet = PdfSearchSnippet.From(hit, query, matchCase);
        if (snippet.Match.Length == 0)
        {
            // The match could not be located in the excerpt: show none of it.
            return hit with { Excerpt = "…", ExcerptMatchStart = -1, ExcerptMatchLength = 0 };
        }

        if (snippet.Before.Length == 0 && snippet.After.Length == 0)
        {
            return hit;
        }

        return hit with { Excerpt = "…" + snippet.Match + "…", ExcerptMatchStart = 1, ExcerptMatchLength = snippet.Match.Length };
    }

    /// <summary>
    /// Applies the redaction rule to a batch of hits: drops hits under a staged box of their page and removes the excerpt
    /// context of the other hits on pages with staged boxes. Hits on pages without boxes are returned unchanged.
    /// </summary>
    /// <param name="hits">The hits.</param>
    /// <param name="boxesOnPage">Returns the staged redaction boxes of a page index (empty when none).</param>
    /// <param name="query">The query.</param>
    /// <param name="matchCase">Whether the search was case-sensitive.</param>
    /// <returns>The hits to show, in their original order.</returns>
    public static IReadOnlyList<PdfSearchHit> Apply(IReadOnlyList<PdfSearchHit> hits, Func<int, IReadOnlyList<RectD>> boxesOnPage, string? query, bool matchCase = false)
    {
        ArgumentNullException.ThrowIfNull(hits);
        ArgumentNullException.ThrowIfNull(boxesOnPage);
        List<PdfSearchHit>? result = null;
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var boxes = boxesOnPage(hit.PageIndex);
            var shown = boxes.Count == 0 ? hit : IsUnderBox(hit, boxes) ? null : WithoutContext(hit, query, matchCase);
            if (result is null && !ReferenceEquals(shown, hit))
            {
                result = new List<PdfSearchHit>(hits.Count);
                for (var j = 0; j < i; j++)
                {
                    result.Add(hits[j]);
                }
            }

            if (result is not null && shown is not null)
            {
                result.Add(shown);
            }
        }

        return result ?? hits;
    }
}
