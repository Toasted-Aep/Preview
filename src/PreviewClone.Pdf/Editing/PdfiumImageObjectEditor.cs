using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Reads and replaces PDF image objects (M3-DESIGN §4, Remove Background on a selected PDF image).
/// <see cref="PdfImageObjectRef.ObjectIndex"/> is the zero-based position of the image among the page's image objects in
/// content order, images inside form XObjects included (depth-first), exactly as <see cref="GetImageObjectsAsync"/> lists
/// them.
/// </summary>
/// <remarks>
/// <para>A replacement rewrites the image XObject <em>in place</em> (same object number) as 8-bit DeviceRGB samples plus an
/// 8-bit DeviceGray <c>/SMask</c> holding the cut-out's alpha (the M2 stencil-mask technique: colour and coverage in separate
/// images), appended as an incremental update. The page content is not regenerated, so the placement matrix, clipping,
/// marked content and the exact text positions of the page stay as they were. When the file draws the XObject in several
/// places, only the edited placement changes: it gets its own copy of the image (<see cref="PdfImagePlacementSplitter"/>
/// renames that one <c>Do</c> operand), the other placements keep the original. Inline images cannot be replaced. In an
/// encrypted file the new objects are encrypted with the file's own key; a file whose key is not known is refused.</para>
/// <para>The returned snapshot holds the document as it was before the edit; <see cref="RestoreImageAsync"/> puts it back
/// byte for byte (snapshot undo, like page deletion).</para>
/// </remarks>
public sealed class PdfiumImageObjectEditor : IPdfImageObjectEditor
{
    private const long MaxPixels = 40_000_000;

    /// <inheritdoc/>
    public Task<IReadOnlyList<PdfImageObjectInfo>> GetImageObjectsAsync(IPdfDocumentHandle handle, int pageIndex, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ValidatePage(document, pageIndex);
        return document.ReadFileAsync<IReadOnlyList<PdfImageObjectInfo>>(
            (d, reader) =>
            {
                var images = d.ReadImageObjects(pageIndex);
                var placements = MatchPlacements(reader, pageIndex, images);
                var result = new List<PdfImageObjectInfo>(images.Count);
                foreach (var image in images)
                {
                    ct.ThrowIfCancellationRequested();
                    var m = image.ImageToPage;
                    var quad = new QuadD(m.Transform(new PointD(0, 1)), m.Transform(new PointD(1, 1)), m.Transform(new PointD(1, 0)), m.Transform(new PointD(0, 0)));
                    var dictionary = placements?[image.Ordinal].Stream?.Dictionary;
                    result.Add(new PdfImageObjectInfo(
                        new PdfImageObjectRef(pageIndex, image.Ordinal),
                        quad,
                        quad.Bounds,
                        image.PixelWidth,
                        image.PixelHeight,
                        dictionary is not null && (dictionary.ContainsKey("SMask") || dictionary.ContainsKey("Mask")),
                        image.Mcid)
                    {
                        Filter = image.Filter,
                        BitsPerComponent = reader.Resolve(dictionary?["BitsPerComponent"]) is PdfNumber bpc ? (int)bpc.AsLong : (dictionary?.ContainsKey("ImageMask") == true ? 1 : 0),
                    });
                }

                return result;
            },
            ct);
    }

    /// <inheritdoc/>
    public Task<ImageFrameBuffer> ReadImageAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ValidatePage(document, image.PageIndex);
        return document.InvokeAsync(d => NativeDocument.DecodeImageObject(d.GetImageObject(image.PageIndex, image.ObjectIndex).Object), ct);
    }

    /// <inheritdoc/>
    public async Task<PdfImageObjectSnapshot> ReplaceImageAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, ImageFrameBuffer pixels, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ArgumentNullException.ThrowIfNull(pixels);
        ValidatePage(document, image.PageIndex);
        if ((long)pixels.Width * pixels.Height > MaxPixels)
        {
            throw new ArgumentException($"The image is too large ({pixels.Width} x {pixels.Height}).", nameof(pixels));
        }

        // Encode off the PDFium thread; only the structural edit runs on it.
        var (rgb, alpha) = await Task.Run(() => Split(pixels), ct).ConfigureAwait(false);
        var color = PdfImagePlacementSplitter.Deflate(rgb);
        var mask = alpha is null ? null : PdfImagePlacementSplitter.Deflate(alpha);
        var before = await document.EditFileAsync(
            (d, update) =>
            {
                var reader = update.Reader;
                var images = d.ReadImageObjects(image.PageIndex);
                if (image.ObjectIndex < 0 || image.ObjectIndex >= images.Count)
                {
                    throw new ArgumentOutOfRangeException(nameof(image), $"Page {image.PageIndex + 1} has no image object {image.ObjectIndex}.");
                }

                // One budget for everything that looks for the uses of the image: this runs on the PDFium thread.
                var budget = PdfWorkBudget.ForContent(reader.Data.Length, ct);
                var placement = MatchPlacements(reader, image.PageIndex, images, budget)?[image.ObjectIndex]
                    ?? throw new InvalidOperationException("The image could not be located in the file structure, so it cannot be replaced.");
                if (placement.IsInline || placement.Reference is not { } target || placement.Stream is not { } original)
                {
                    throw new NotSupportedException("This image is stored inline in the page content; only image XObjects can be replaced.");
                }

                update.RequirePlainText();
                var dictionary = new PdfDictionary
                {
                    ["Type"] = new PdfName("XObject"),
                    ["Subtype"] = new PdfName("Image"),
                    ["Width"] = new PdfNumber(pixels.Width, true),
                    ["Height"] = new PdfNumber(pixels.Height, true),
                    ["ColorSpace"] = new PdfName("DeviceRGB"),
                    ["BitsPerComponent"] = new PdfNumber(8, true),
                    ["Filter"] = new PdfName("FlateDecode"),
                };

                // Keep what describes the placement rather than the samples (optional content, structure, rendering hints).
                // The structure tree refers to the original object, so a copy for one placement does not claim that entry.
                var shared = PdfContentDraws.IsShared(reader, target.Number, budget);
                string[] kept = shared ? ["OC", "Interpolate", "Intent"] : ["OC", "StructParent", "Interpolate", "Intent", "Name", "ID"];
                foreach (var key in kept)
                {
                    if (original.Dictionary[key] is { } value)
                    {
                        dictionary[key] = value;
                    }
                }

                if (mask is not null)
                {
                    dictionary["SMask"] = update.Add(new PdfStream(
                        new PdfDictionary
                        {
                            ["Type"] = new PdfName("XObject"),
                            ["Subtype"] = new PdfName("Image"),
                            ["Width"] = new PdfNumber(pixels.Width, true),
                            ["Height"] = new PdfNumber(pixels.Height, true),
                            ["ColorSpace"] = new PdfName("DeviceGray"),
                            ["BitsPerComponent"] = new PdfNumber(8, true),
                            ["Filter"] = new PdfName("FlateDecode"),
                        },
                        mask));
                }

                var replacement = new PdfStream(dictionary, color);
                if (shared)
                {
                    PdfImagePlacementSplitter.Redirect(update, image.PageIndex, placement.Draw!, update.Add(replacement), budget);
                }
                else
                {
                    update.Replace(target.Number, replacement);
                }

                return reader.Data;
            },
            ct).ConfigureAwait(false);

        return new PdfImageObjectSnapshot(image, new DocumentSnapshot(before));
    }

    /// <inheritdoc/>
    public Task RestoreImageAsync(IPdfDocumentHandle handle, PdfImageObjectSnapshot snapshot, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.EngineState is DocumentSnapshot state
            ? document.RestoreSnapshotAsync(state.Bytes, ct)
            : throw new ArgumentException("The snapshot was not created by the PDFium engine.", nameof(snapshot));
    }

    /// <summary>Pairs PDFium's image objects with the file's image placements (same order; sizes cross-checked).</summary>
    private static IReadOnlyList<PdfImagePlacement>? MatchPlacements(PdfFileReader reader, int pageIndex, IReadOnlyList<NativeImageObject> images, PdfWorkBudget? budget = null)
    {
        var placements = PdfFileStructure.GetImagePlacements(reader, pageIndex, budget);
        if (placements is null || placements.Count != images.Count)
        {
            return null;
        }

        for (var i = 0; i < images.Count; i++)
        {
            if (!placements[i].IsInline && (placements[i].Width != images[i].PixelWidth || placements[i].Height != images[i].PixelHeight))
            {
                return null;
            }
        }

        return placements;
    }

    /// <summary>Splits pixels into RGB samples and an alpha plane (null when fully opaque).</summary>
    internal static (byte[] Rgb, byte[]? Alpha) Split(ImageFrameBuffer pixels)
    {
        pixels = Core.Color.SixteenBitPixels.ToEightBit(pixels);
        var width = pixels.Width;
        var height = pixels.Height;
        var rgb = new byte[(long)width * height * 3];
        var alpha = new byte[(long)width * height];
        var opaque = true;
        for (var y = 0; y < height; y++)
        {
            var row = pixels.GetRowReadOnly(y);
            for (var x = 0; x < width; x++)
            {
                var o = (((long)y * width) + x) * 3;
                var a = (long)y * width + x;
                switch (pixels.Format)
                {
                    case PixelFormatKind.Gray8:
                        rgb[o] = rgb[o + 1] = rgb[o + 2] = row[x];
                        alpha[a] = 255;
                        break;
                    case PixelFormatKind.Bgra8Straight:
                        rgb[o] = row[(x * 4) + 2];
                        rgb[o + 1] = row[(x * 4) + 1];
                        rgb[o + 2] = row[x * 4];
                        alpha[a] = row[(x * 4) + 3];
                        break;
                    case PixelFormatKind.Bgra8Premultiplied:
                        {
                            var pa = row[(x * 4) + 3];
                            alpha[a] = pa;
                            if (pa is not (0 or 255))
                            {
                                rgb[o] = (byte)Math.Min(255, ((row[(x * 4) + 2] * 255) + (pa / 2)) / pa);
                                rgb[o + 1] = (byte)Math.Min(255, ((row[(x * 4) + 1] * 255) + (pa / 2)) / pa);
                                rgb[o + 2] = (byte)Math.Min(255, ((row[x * 4] * 255) + (pa / 2)) / pa);
                            }
                            else
                            {
                                rgb[o] = row[(x * 4) + 2];
                                rgb[o + 1] = row[(x * 4) + 1];
                                rgb[o + 2] = row[x * 4];
                            }

                            break;
                        }

                    default:
                        throw new ArgumentException($"Pixels in {pixels.Format} cannot be written into a PDF image; convert them to 8-bit BGRA first.", nameof(pixels));
                }

                opaque &= alpha[a] == 255;
            }
        }

        return (rgb, opaque ? null : alpha);
    }

    private static void ValidatePage(PdfiumDocumentHandle document, int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= document.PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"The document has {document.PageCount} page(s).");
        }
    }

    private static PdfiumDocumentHandle Resolve(IPdfDocumentHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return handle as PdfiumDocumentHandle
            ?? throw new ArgumentException("The handle was not created by the PDFium engine.", nameof(handle));
    }

    /// <summary>The engine state of a <see cref="PdfImageObjectSnapshot"/>: the document bytes before the edit.</summary>
    private sealed class DocumentSnapshot(byte[] bytes)
    {
        public byte[] Bytes { get; } = bytes;
    }
}
