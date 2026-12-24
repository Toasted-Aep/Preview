using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    /// <summary>Gets a value indicating whether the document was loaded from bytes (incremental saves are possible).</summary>
    public bool HasSourceBytes => _buffer is not null;

    /// <summary>Reorders the pages so that new position <c>i</c> holds the page previously at <c>newOrder[i]</c>.</summary>
    /// <param name="newOrder">A permutation of <c>0 … PageCount-1</c>.</param>
    public void ReorderPages(IReadOnlyList<int> newOrder)
    {
        ArgumentNullException.ThrowIfNull(newOrder);
        var count = PageCount;
        ValidatePermutation(newOrder, count);
        InvalidatePages();
        try
        {
            // current[k] = original index of the page now at position k. FPDF_MovePages keeps the relative order of the
            // moved pages, so moving one page at a time into its final slot (left to right) realises any permutation.
            var current = Enumerable.Range(0, count).ToList();
            for (var target = 0; target < count; target++)
            {
                var position = current.IndexOf(newOrder[target], target);
                if (position == target)
                {
                    continue;
                }

                var index = position;
                if (PdfiumNative.FPDF_MovePages(Handle, &index, 1, target) == 0)
                {
                    throw new InvalidOperationException($"PDFium could not move page {position + 1} to position {target + 1}.");
                }

                var moved = current[position];
                current.RemoveAt(position);
                current.Insert(target, moved);
            }
        }
        finally
        {
            InvalidatePages();
        }
    }

    /// <summary>Deletes pages.</summary>
    /// <param name="pages">The page indices (any order, duplicates ignored).</param>
    /// <exception cref="InvalidOperationException">Every page would be deleted.</exception>
    public void DeletePages(IReadOnlyList<int> pages)
    {
        var distinct = ValidatePageList(pages);
        if (distinct.Count >= PageCount)
        {
            throw new InvalidOperationException("A PDF document must keep at least one page.");
        }

        InvalidatePages();
        foreach (var index in distinct.OrderDescending())
        {
            PdfiumNative.FPDFPage_Delete(Handle, index);
        }

        InvalidatePages();
    }

    /// <summary>Inserts an empty page.</summary>
    /// <param name="index">The insertion index (0 … PageCount).</param>
    /// <param name="sizePoints">The page size in points.</param>
    public void InsertBlankPage(int index, SizeD sizePoints)
    {
        EnsureAlive();
        if ((uint)index > (uint)PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"The insertion index must be between 0 and {PageCount}.");
        }

        if (!double.IsFinite(sizePoints.Width) || !double.IsFinite(sizePoints.Height) || sizePoints.Width < 1 || sizePoints.Height < 1
            || sizePoints.Width > 14_400 || sizePoints.Height > 14_400)
        {
            throw new ArgumentOutOfRangeException(nameof(sizePoints), sizePoints, "Page sizes must be between 1 and 14400 points.");
        }

        InvalidatePages();
        var page = PdfiumNative.FPDFPage_New(Handle, index, sizePoints.Width, sizePoints.Height);
        if (page == 0)
        {
            throw new InvalidOperationException("PDFium could not create the page.");
        }

        PdfiumNative.FPDF_ClosePage(page);
    }

    /// <summary>Copies pages of another document into this one.</summary>
    /// <param name="source">The source document.</param>
    /// <param name="pages">The source page indices in insertion order, or <see langword="null"/> for every page.</param>
    /// <param name="index">The insertion index (0 … PageCount).</param>
    /// <returns>The number of pages inserted.</returns>
    public int ImportPages(NativeDocument source, IReadOnlyList<int>? pages, int index)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureAlive();
        if ((uint)index > (uint)PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"The insertion index must be between 0 and {PageCount}.");
        }

        var sourceCount = source.PageCount;
        int[] indices;
        if (pages is null)
        {
            indices = [.. Enumerable.Range(0, sourceCount)];
        }
        else
        {
            indices = [.. pages];
            foreach (var p in indices)
            {
                if ((uint)p >= (uint)sourceCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(pages), p, $"Source page indices must be between 0 and {sourceCount - 1}.");
                }
            }
        }

        if (indices.Length == 0)
        {
            return 0;
        }

        InvalidatePages();
        source.InvalidatePages();
        var before = PageCount;
        fixed (int* p = indices)
        {
            if (PdfiumNative.FPDF_ImportPagesByIndex(Handle, source.Handle, p, (uint)indices.Length, index) == 0)
            {
                throw new InvalidOperationException("PDFium could not import the pages.");
            }
        }

        AdoptMetadataOf(source);
        InvalidatePages();
        return PageCount - before;
    }

    /// <summary>Rotates pages clockwise by quarter turns (the result is normalised to 0–270°).</summary>
    /// <param name="pages">The page indices.</param>
    /// <param name="quarterTurnsClockwise">The quarter turns (negative = counter-clockwise).</param>
    public void RotatePages(IReadOnlyList<int> pages, int quarterTurnsClockwise)
    {
        var distinct = ValidatePageList(pages);
        var delta = ((quarterTurnsClockwise % 4) + 4) % 4;
        if (delta == 0)
        {
            return;
        }

        try
        {
            foreach (var index in distinct)
            {
                var page = GetPage(index);
                var rotation = ((PdfiumNative.FPDFPage_GetRotation(page) & 3) + delta) % 4;
                PdfiumNative.FPDFPage_SetRotation(page, rotation);
            }
        }
        finally
        {
            InvalidatePages();
        }
    }

    /// <summary>Sets or clears the CropBox of pages.</summary>
    /// <param name="pages">The page indices.</param>
    /// <param name="cropBox">The crop box in user space, or <see langword="null"/> to show the whole MediaBox.</param>
    public void SetCropBox(IReadOnlyList<int> pages, RectD? cropBox)
    {
        var distinct = ValidatePageList(pages);
        if (cropBox is { } requested && (requested.Normalize().IsEmpty || !double.IsFinite(requested.X) || !double.IsFinite(requested.Y)
            || !double.IsFinite(requested.Width) || !double.IsFinite(requested.Height)))
        {
            throw new ArgumentException("The crop box must be a finite, non-empty rectangle.", nameof(cropBox));
        }

        try
        {
            foreach (var index in distinct)
            {
                var page = GetPage(index);

                // PDFium has no API to remove /CropBox; a CropBox equal to the MediaBox is equivalent (ISO 32000-1 §14.11.2)
                // and is reported as "no crop" by ReadGeometry.
                var box = cropBox?.Normalize() ?? ReadMediaBoxForCropReset(page, index);
                PdfiumNative.FPDFPage_SetCropBox(page, (float)box.Left, (float)box.Top, (float)box.Right, (float)box.Bottom);
            }
        }
        finally
        {
            InvalidatePages();
        }
    }

    /// <summary>
    /// Returns the media box a cleared crop box must equal. <c>FPDFPage_GetMediaBox</c> reads only the page's own
    /// <c>/MediaBox</c>; for an inherited one the crop box is first widened so PDFium's effective box (crop box ∩ media box,
    /// with inheritance) is exactly the inherited media box. Only called while the crop box is being replaced anyway.
    /// </summary>
    /// <param name="page">The loaded page.</param>
    /// <param name="index">The page index.</param>
    /// <returns>The media box in PDF user space.</returns>
    private RectD ReadMediaBoxForCropReset(nint page, int index)
    {
        float left, bottom, right, top;
        if (PdfiumNative.FPDFPage_GetMediaBox(page, &left, &bottom, &right, &top) != 0)
        {
            return RectD.FromLTRB(left, bottom, right, top).Normalize();
        }

        const float Huge = 1e7f;
        PdfiumNative.FPDFPage_SetCropBox(page, -Huge, -Huge, Huge, Huge);
        FsRectF effective;
        return PdfiumNative.FPDF_GetPageBoundingBox(page, &effective) != 0
            ? RectD.FromLTRB(effective.Left, effective.Bottom, effective.Right, effective.Top).Normalize()
            : ReadGeometry(index).MediaBox;
    }

    /// <summary>Flattens the annotations and form fields of every page into page content.</summary>
    public void FlattenAllPages()
    {
        var count = PageCount;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var page = GetPage(i);
                ShowMissingTexts(i);
                EnsureAppearanceStreams(page);
                if (PdfiumNative.FPDFPage_Flatten(page, 0 /* FLAT_NORMALDISPLAY */) == PdfiumConstants.FlattenFail)
                {
                    throw new InvalidOperationException($"PDFium could not flatten page {i + 1}.");
                }

                // Flattening rewrites the page's content stream and resources; drop the cached page before the next one.
                InvalidatePages();
            }
        }
        finally
        {
            InvalidatePages();
        }
    }

    /// <summary>Copies the viewer preferences of another document (page layout, page mode, …).</summary>
    /// <param name="source">The source document.</param>
    public void CopyViewerPreferencesFrom(NativeDocument source)
    {
        ArgumentNullException.ThrowIfNull(source);
        EnsureAlive();
        PdfiumNative.FPDF_CopyViewerPreferences(Handle, source.Handle);
    }

    /// <summary>Throws unless <paramref name="order"/> is a permutation of <c>0 … count-1</c>.</summary>
    /// <param name="order">The candidate.</param>
    /// <param name="count">The page count.</param>
    internal static void ValidatePermutation(IReadOnlyList<int> order, int count)
    {
        if (order.Count != count)
        {
            throw new ArgumentException($"The new order must list all {count} pages exactly once.", nameof(order));
        }

        var seen = new bool[count];
        foreach (var index in order)
        {
            if ((uint)index >= (uint)count || seen[index])
            {
                throw new ArgumentException($"The new order must be a permutation of 0 to {count - 1}.", nameof(order));
            }

            seen[index] = true;
        }
    }

    /// <summary>
    /// PDFium creates missing appearance streams (for annotations written without one) when it builds a page's annotation
    /// list for rendering; flattening only copies existing appearance streams. Rendering one pixel with annotations
    /// enabled triggers the generation.
    /// </summary>
    private static void EnsureAppearanceStreams(nint page)
    {
        uint pixel = 0;
        var bitmap = PdfiumNative.FPDFBitmap_CreateEx(1, 1, PdfiumConstants.BitmapBgra, &pixel, 4);
        if (bitmap == 0)
        {
            return;
        }

        try
        {
            var matrix = new FsMatrix(0.01f, 0, 0, 0.01f, 0, 0);
            var clip = new FsRectF(0, 0, 1, 1);
            PdfiumNative.FPDF_RenderPageBitmapWithMatrix(bitmap, page, &matrix, &clip, PdfiumConstants.Annot);
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(bitmap);
        }
    }

    private List<int> ValidatePageList(IReadOnlyList<int> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var count = PageCount;
        var distinct = new List<int>(pages.Count);
        var seen = new HashSet<int>();
        foreach (var index in pages)
        {
            if ((uint)index >= (uint)count)
            {
                throw new ArgumentOutOfRangeException(nameof(pages), index, $"Page indices must be between 0 and {count - 1}.");
            }

            if (seen.Add(index))
            {
                distinct.Add(index);
            }
        }

        return distinct;
    }
}
