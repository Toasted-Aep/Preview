using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    /// <summary>How far (points) from a glyph a hit test may land and still select it.</summary>
    private const double CharHitTolerancePoints = 4;

    /// <summary>Characters of context before a search hit in its excerpt.</summary>
    private const int ExcerptBefore = 30;

    /// <summary>Characters of context after a search hit in its excerpt.</summary>
    private const int ExcerptAfter = 50;

    /// <summary>Returns the extracted text of a page (cached until the next edit).</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The text; index <c>i</c> of <see cref="PageText.Text"/> is PDFium character index <c>i</c>.</returns>
    public PageText GetPageText(int index)
    {
        if (_texts.TryGetValue(index, out var cached))
        {
            return cached;
        }

        var textPage = GetTextPage(index);
        var count = Math.Max(0, PdfiumNative.FPDFText_CountChars(textPage));
        var chars = new char[count];
        for (var i = 0; i < count; i++)
        {
            // One UTF-16 unit per PDFium character keeps string indices identical to PDFium character indices (needed by
            // FPDFText_CountRects/GetCharIndexAtPos). Code points above the BMP cannot occur in one unit; PDFium reports
            // them as surrogate halves on Windows, which are kept as-is.
            var codePoint = PdfiumNative.FPDFText_GetUnicode(textPage, i);
            chars[i] = codePoint <= 0xFFFF ? (char)codePoint : '�';
        }

        if (_texts.Count >= MaxCachedTexts)
        {
            _texts.Clear();
        }

        var text = new PageText(new string(chars));
        _texts[index] = text;
        return text;
    }

    /// <summary>Returns the rectangles (PDF user space) covering a character range.</summary>
    /// <param name="index">The page index.</param>
    /// <param name="start">The first character.</param>
    /// <param name="count">The number of characters.</param>
    /// <returns>The rectangles.</returns>
    public IReadOnlyList<RectD> GetTextRects(int index, int start, int count)
    {
        var textPage = GetTextPage(index);
        var total = Math.Max(0, PdfiumNative.FPDFText_CountChars(textPage));
        if (count <= 0 || start < 0 || start >= total)
        {
            return [];
        }

        count = Math.Min(count, total - start);
        var rectCount = PdfiumNative.FPDFText_CountRects(textPage, start, count);
        var rects = new List<RectD>(Math.Max(0, rectCount));
        for (var i = 0; i < rectCount; i++)
        {
            double left, top, right, bottom;
            if (PdfiumNative.FPDFText_GetRect(textPage, i, &left, &top, &right, &bottom) != 0)
            {
                var rect = RectD.FromLTRB(left, bottom, right, top);
                if (!rect.IsEmpty)
                {
                    rects.Add(rect);
                }
            }
        }

        return rects;
    }

    /// <summary>Returns the character at (or near) a point in PDF user space, or -1.</summary>
    /// <param name="index">The page index.</param>
    /// <param name="point">The point.</param>
    /// <returns>The character index, or -1.</returns>
    public int GetCharIndexAt(int index, PointD point)
    {
        var textPage = GetTextPage(index);
        var hit = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, point.X, point.Y, CharHitTolerancePoints, CharHitTolerancePoints);
        return hit >= 0 ? hit : -1;
    }

    /// <summary>Finds text on the requested pages.</summary>
    /// <param name="query">The query; whitespace runs match any whitespace (including line breaks).</param>
    /// <param name="options">The options.</param>
    /// <param name="ct">Checked between pages.</param>
    /// <returns>The hits in page order.</returns>
    public IReadOnlyList<PdfSearchHit> Search(string query, PdfSearchOptions options, CancellationToken ct)
    {
        var hits = new List<PdfSearchHit>();
        var needle = PageText.NormalizeQuery(query);
        if (needle.Length == 0 || options.MaxHits <= 0)
        {
            return hits;
        }

        var comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var count = PageCount;
        IEnumerable<int> pages = options.PageIndices is { } subset
            ? subset.Where(p => (uint)p < (uint)count).Distinct().Order()
            : Enumerable.Range(0, count);
        foreach (var pageIndex in pages)
        {
            ct.ThrowIfCancellationRequested();
            var text = GetPageText(pageIndex);
            var haystack = text.Normalized;
            var from = 0;
            while (from <= haystack.Length - needle.Length)
            {
                var found = haystack.IndexOf(needle, from, comparison);
                if (found < 0)
                {
                    break;
                }

                if (options.WholeWord && !text.IsWholeWord(found, needle.Length))
                {
                    from = found + 1;
                    continue;
                }

                var (charIndex, charCount) = text.MapRange(found, needle.Length);
                var (excerpt, matchStart) = text.ExcerptWithMatch(found, needle.Length, ExcerptBefore, ExcerptAfter);
                hits.Add(new PdfSearchHit(pageIndex, charIndex, charCount, GetTextRects(pageIndex, charIndex, charCount), excerpt)
                {
                    ExcerptMatchStart = matchStart,
                    ExcerptMatchLength = needle.Length,
                });
                if (hits.Count >= options.MaxHits)
                {
                    return hits;
                }

                from = found + needle.Length;
            }
        }

        return hits;
    }
}

/// <summary>
/// The text of one page plus a whitespace-normalized copy used for searching (runs of whitespace, including PDFium's
/// generated line breaks, collapse to one space) with a map back to PDFium character indices.
/// </summary>
internal sealed class PageText
{
    private string? _normalized;
    private int[]? _map;

    /// <summary>Initializes the page text.</summary>
    /// <param name="text">The raw text (one unit per PDFium character).</param>
    public PageText(string text)
    {
        Text = text;
    }

    /// <summary>Gets the raw text; index <c>i</c> is PDFium character <c>i</c>.</summary>
    public string Text { get; }

    /// <summary>Gets the whitespace-normalized text.</summary>
    public string Normalized
    {
        get
        {
            EnsureNormalized();
            return _normalized!;
        }
    }

    /// <summary>Normalizes a search query the same way as page text.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The normalized query (empty when it has no visible characters).</returns>
    public static string NormalizeQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(query.Length);
        foreach (var c in query.Trim())
        {
            if (IsSpace(c))
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>Maps a range of <see cref="Normalized"/> to a PDFium character range.</summary>
    /// <param name="start">The normalized start.</param>
    /// <param name="length">The normalized length (≥ 1).</param>
    /// <returns>The first PDFium character and the character count.</returns>
    public (int CharIndex, int CharCount) MapRange(int start, int length)
    {
        EnsureNormalized();
        var first = _map![start];
        var last = _map[start + length - 1];
        return (first, last - first + 1);
    }

    /// <summary>Returns whether a normalized range is bounded by non-word characters.</summary>
    /// <param name="start">The normalized start.</param>
    /// <param name="length">The normalized length.</param>
    /// <returns>Whether the range is a whole word (or words).</returns>
    public bool IsWholeWord(int start, int length)
    {
        var text = Normalized;
        var before = start == 0 || !char.IsLetterOrDigit(text[start - 1]);
        var end = start + length;
        var after = end >= text.Length || !char.IsLetterOrDigit(text[end]);
        return before && after;
    }

    /// <summary>Builds a one-line excerpt around a normalized range.</summary>
    /// <param name="start">The normalized start.</param>
    /// <param name="length">The normalized length.</param>
    /// <param name="before">Context characters before.</param>
    /// <param name="after">Context characters after.</param>
    /// <returns>The excerpt, with ellipses where it was cut.</returns>
    public string Excerpt(int start, int length, int before, int after)
    {
        var text = Normalized;
        var from = Math.Max(0, start - before);
        var to = Math.Min(text.Length, start + length + after);
        var excerpt = text[from..to].Trim();
        return (from > 0 ? "…" : string.Empty) + excerpt + (to < text.Length ? "…" : string.Empty);
    }

    /// <summary>
    /// Builds a one-line excerpt around a normalized range like <see cref="Excerpt"/>, but cut at word boundaries, and reports
    /// where the range starts inside it.
    /// </summary>
    /// <param name="start">The normalized start.</param>
    /// <param name="length">The normalized length.</param>
    /// <param name="before">Context characters before.</param>
    /// <param name="after">Context characters after.</param>
    /// <returns>The excerpt and the start of the range in it (the range keeps its length: queries never start or end with whitespace).</returns>
    public (string Excerpt, int MatchStart) ExcerptWithMatch(int start, int length, int before, int after)
    {
        var text = Normalized;
        var from = Math.Max(0, start - before);
        var to = Math.Min(text.Length, start + length + after);

        // Cut at word boundaries (the Search Results rows never start or end inside a word), unless that would lose the
        // whole context on that side.
        if (from > 0 && text[from - 1] != ' ')
        {
            var space = text.IndexOf(' ', from, start - from);
            from = space >= 0 ? space + 1 : from;
        }

        if (to < text.Length && text[to] != ' ')
        {
            var end = start + length;
            var space = to > end ? text.LastIndexOf(' ', to - 1, to - end) : -1;
            to = space >= 0 ? space : to;
        }

        var raw = text[from..to];
        var leading = raw.Length - raw.TrimStart().Length;
        var excerpt = (from > 0 ? "…" : string.Empty) + raw.Trim() + (to < text.Length ? "…" : string.Empty);
        return (excerpt, (from > 0 ? 1 : 0) + (start - from) - leading);
    }

    private static bool IsSpace(char c) => char.IsWhiteSpace(c) || c == '\0' || char.IsControl(c);

    private void EnsureNormalized()
    {
        if (_normalized is not null)
        {
            return;
        }

        var builder = new System.Text.StringBuilder(Text.Length);
        var map = new List<int>(Text.Length);
        for (var i = 0; i < Text.Length; i++)
        {
            var c = Text[i];
            if (IsSpace(c))
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                    map.Add(i);
                }
            }
            else
            {
                builder.Append(c);
                map.Add(i);
            }
        }

        _map = [.. map];
        _normalized = builder.ToString();
    }
}
