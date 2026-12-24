using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Addresses an image object on a page: the page index and the object's index in the page's top-level object list.</summary>
/// <param name="PageIndex">The page index.</param>
/// <param name="ObjectIndex">The page-object index (as enumerated by PDFium <c>FPDFPage_GetObject</c>).</param>
public readonly record struct PdfImageObjectRef(int PageIndex, int ObjectIndex)
{
    /// <summary>Gets a value indicating whether both indices are non-negative.</summary>
    public bool IsValid => PageIndex >= 0 && ObjectIndex >= 0;
}

/// <summary>An image object on a page (M3 Remove Background on PDF images, Alt-Text for figures).</summary>
/// <param name="Ref">The object address.</param>
/// <param name="Quad">The image's unit square mapped to page points (four corners: TopLeft, TopRight, BottomRight, BottomLeft).</param>
/// <param name="Bounds">The axis-aligned bounds in page points.</param>
/// <param name="PixelWidth">The image's intrinsic width.</param>
/// <param name="PixelHeight">The image's intrinsic height.</param>
/// <param name="HasSoftMask">Whether the image already has an <c>/SMask</c> (or stencil mask).</param>
/// <param name="Mcid">The marked-content id of the image in a tagged PDF, or <see langword="null"/>.</param>
public sealed record PdfImageObjectInfo(PdfImageObjectRef Ref, QuadD Quad, RectD Bounds, int PixelWidth, int PixelHeight, bool HasSoftMask, int? Mcid)
{
    /// <summary>Gets the image filter (e.g. "DCTDecode", "FlateDecode"), or <see langword="null"/>.</summary>
    public string? Filter { get; init; }

    /// <summary>Gets the bits per component, or 0 when unknown.</summary>
    public int BitsPerComponent { get; init; }
}

/// <summary>
/// The original state of a replaced image object, kept by the undo command so <see cref="IPdfImageObjectEditor.RestoreImageAsync"/>
/// can put the original streams back byte-exact. <see cref="EngineState"/> is opaque to every layer but the PDF engine.
/// </summary>
/// <param name="Ref">The object address.</param>
/// <param name="EngineState">Engine-private data (e.g. the original image and mask streams).</param>
public sealed record PdfImageObjectSnapshot(PdfImageObjectRef Ref, object EngineState);

/// <summary>
/// Reads and replaces PDF image objects (M3-DESIGN §4): Remove Background on a selected PDF image replaces the object's pixels
/// with the cut-out and writes the alpha as an <c>/SMask</c> (same technique as the M2 stencil-mask fix) as one undoable
/// structural edit (<see cref="ReplaceImageAsync"/> returns the snapshot that <see cref="RestoreImageAsync"/> undoes).
/// </summary>
public interface IPdfImageObjectEditor
{
    /// <summary>Lists the image objects of a page in painting order.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="pageIndex">The page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The images.</returns>
    Task<IReadOnlyList<PdfImageObjectInfo>> GetImageObjectsAsync(IPdfDocumentHandle handle, int pageIndex, CancellationToken ct = default);

    /// <summary>Decodes an image object at its intrinsic size (BGRA8 straight alpha; an existing soft mask becomes alpha).</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The pixels.</returns>
    Task<ImageFrameBuffer> ReadImageAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, CancellationToken ct = default);

    /// <summary>Replaces an image object's pixels (same placement); the buffer's alpha is written as an <c>/SMask</c>.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="image">The image.</param>
    /// <param name="pixels">The new pixels with alpha (any size; placement is kept).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshot to undo the replacement.</returns>
    Task<PdfImageObjectSnapshot> ReplaceImageAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, ImageFrameBuffer pixels, CancellationToken ct = default);

    /// <summary>Restores an image object from a snapshot (undo).</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="snapshot">The snapshot from <see cref="ReplaceImageAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when restored.</returns>
    Task RestoreImageAsync(IPdfDocumentHandle handle, PdfImageObjectSnapshot snapshot, CancellationToken ct = default);
}

/// <summary>The outcome of <see cref="IPdfAltTextService.SetFigureAltTextAsync"/>.</summary>
public enum PdfAltTextResult
{
    /// <summary>The <c>/Alt</c> entry was written (or removed).</summary>
    Written,

    /// <summary>The PDF is not tagged: alt text needs a tagged PDF (no structure is fabricated in M3).</summary>
    NotTagged,

    /// <summary>The PDF is tagged but no <c>Figure</c> structure element owns the image's MCID.</summary>
    NoFigure,
}

/// <summary>Alt text of figures in tagged PDFs (M3-DESIGN §5): <c>/Alt</c> on the <c>Figure</c> StructElem owning the image's MCID.</summary>
public interface IPdfAltTextService
{
    /// <summary>Returns whether the document is tagged (has a structure tree and <c>/MarkInfo /Marked true</c>).</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> when tagged.</returns>
    Task<bool> IsTaggedAsync(IPdfDocumentHandle handle, CancellationToken ct = default);

    /// <summary>Returns the alt text of the figure owning an image, or <see langword="null"/>.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="image">The image.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The alt text.</returns>
    Task<string?> GetFigureAltTextAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, CancellationToken ct = default);

    /// <summary>Writes (or, with <see langword="null"/>, removes) the alt text of the figure owning an image.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="image">The image.</param>
    /// <param name="altText">The alt text.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcome.</returns>
    Task<PdfAltTextResult> SetFigureAltTextAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, string? altText, CancellationToken ct = default);
}
