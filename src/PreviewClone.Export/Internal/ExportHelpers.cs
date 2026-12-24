using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>Pixel inspection helpers shared by export and persistence.</summary>
internal static class ImagePixels
{
    /// <summary>Returns true when any pixel of any frame is not fully opaque.</summary>
    public static bool HasTransparency(IEnumerable<ImageFrameBuffer> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        foreach (var frame in frames)
        {
            if (HasTransparency(frame))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns true when any pixel of <paramref name="frame"/> is not fully opaque.</summary>
    public static bool HasTransparency(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!frame.Format.HasAlphaChannel() || frame.Format.IsInteger16())
        {
            return SixteenBitPixels.HasTransparency(frame);
        }

        for (var y = 0; y < frame.Height; y++)
        {
            var row = frame.GetRowReadOnly(y);
            switch (frame.Format)
            {
                case PixelFormatKind.Bgra8Premultiplied:
                case PixelFormatKind.Bgra8Straight:
                    for (var x = 3; x < row.Length; x += 4)
                    {
                        if (row[x] != 255)
                        {
                            return true;
                        }
                    }

                    break;
                case PixelFormatKind.Rgba16Float:
                    for (var x = 6; x + 1 < row.Length; x += 8)
                    {
                        if ((float)BinaryPrimitives.ReadHalfLittleEndian(row[x..]) < 1f)
                        {
                            return true;
                        }
                    }

                    break;
                case PixelFormatKind.Rgba32Float:
                    for (var x = 12; x + 3 < row.Length; x += 16)
                    {
                        if (BinaryPrimitives.ReadSingleLittleEndian(row[x..]) < 1f)
                        {
                            return true;
                        }
                    }

                    break;
            }
        }

        return false;
    }

    /// <summary>Returns the frame of a single-frame export: the active frame of the view state when valid, else the first.</summary>
    public static ImageFrameBuffer SelectFrame(PreviewDocument document, ImageDocState image)
    {
        if (image.Frames.Count == 0)
        {
            throw new InvalidOperationException($"\"{document.DisplayName}\" has no pixels to write.");
        }

        var index = document.ViewState.ActiveIndex;
        return index >= 0 && index < image.Frames.Count ? image.Frames[index] : image.Frames[0];
    }

    /// <summary>
    /// Returns whether one file of a format can hold the pages of a document. WebP stores several pictures only as an
    /// animation, which would flick through the pages, so pages become one file each (or the active page) there.
    /// </summary>
    public static bool HoldsPages(ImageFormatDescriptor format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return format.SupportsMultiFrame && format.Id != WellKnownFormatIds.WebP;
    }

    /// <summary>Returns whether one file of a format holds all of <paramref name="frames"/>: pages, or an animation for every multi-frame format.</summary>
    public static bool HoldsEveryFrame(ImageFormatDescriptor format, IEnumerable<ImageFrameBuffer> frames)
    {
        ArgumentNullException.ThrowIfNull(format);
        return HoldsPages(format) || (format.SupportsMultiFrame && frames.Any(f => f.FrameDelay is not null));
    }

    /// <summary>Picks the bit depth to request from a codec: the requested one when supported, else the closest lower, else the lowest.</summary>
    public static int ResolveBitDepth(IReadOnlyList<int> supported, int requested)
    {
        if (supported.Count == 0 || supported.Contains(requested))
        {
            return requested;
        }

        var lower = supported.Where(d => d <= requested).DefaultIfEmpty(supported.Min()).Max();
        return lower;
    }

    /// <summary>Returns the bit depth that best preserves the pixels of <paramref name="frames"/> in a format.</summary>
    public static int NativeBitDepth(IReadOnlyList<ImageFrameBuffer> frames, ImageFormatDescriptor format)
    {
        var bits = frames.Count == 0 ? 8 : frames.Max(f => f.Format.BitsPerChannel());
        return ResolveBitDepth(format.BitDepths, bits);
    }
}

/// <summary>Writes the overlay's annotations into the engine handle so they reach saved or exported PDFs.</summary>
internal static class PdfOverlayWriter
{
    /// <summary>
    /// Replaces the markup annotations of every page with the overlay's records. Pages without overlay records are
    /// only rewritten when the handle still holds annotations there (so deleted markup disappears from the file).
    /// </summary>
    public static Task WriteAsync(PreviewDocument document, IPdfStructureEditor editor, IPdfDocumentHandle handle, CancellationToken ct)
        => WriteAsync(document, editor, handle, includeStagedRedactions: true, ct);

    /// <summary>
    /// Replaces the markup annotations of every page with the overlay's records. When
    /// <paramref name="includeStagedRedactions"/> is <see langword="false"/> the staged redactions are left out: they are
    /// about to be applied permanently and must not survive as <c>/Redact</c> annotations (which would re-open as staged items).
    /// </summary>
    public static async Task WriteAsync(PreviewDocument document, IPdfStructureEditor editor, IPdfDocumentHandle handle, bool includeStagedRedactions, CancellationToken ct)
    {
        var byPage = document.Overlay.ToAnnotationRecords()
            .Where(r => includeStagedRedactions || r.Kind != Core.Abstractions.Annotations.AnnotationKind.Redact)
            .GroupBy(r => r.PageIndex)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Core.Abstractions.Annotations.AnnotationRecord>)g.ToArray());
        for (var page = 0; page < handle.PageCount; page++)
        {
            ct.ThrowIfCancellationRequested();
            if (byPage.TryGetValue(page, out var records))
            {
                await editor.WriteAnnotationsAsync(handle, page, records, ct).ConfigureAwait(false);
            }
            else if ((await handle.GetAnnotationsAsync(page, ct).ConfigureAwait(false)).Count > 0)
            {
                await editor.WriteAnnotationsAsync(handle, page, [], ct).ConfigureAwait(false);
            }
        }
    }
}
