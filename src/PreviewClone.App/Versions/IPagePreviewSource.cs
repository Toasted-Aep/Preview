using PreviewClone.Core.Geometry;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Versions;

/// <summary>Pages (PDF pages or image frames) shown by a <see cref="PagePreviewPane"/>, rendered on demand by the normal engines.</summary>
internal interface IPagePreviewSource
{
    /// <summary>Gets the number of pages / frames.</summary>
    int PageCount { get; }

    /// <summary>Gets a value indicating whether pages are drawn as paper (white with a shadow) rather than as images.</summary>
    bool IsPaper { get; }

    /// <summary>Gets a sentence shown above the pages when what they show needs explaining, or <see langword="null"/>.</summary>
    string? Note => null;

    /// <summary>Returns the natural size of a page (points for PDFs, pixels for images); only the aspect ratio matters.</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The size.</returns>
    SizeD GetPageSize(int index);

    /// <summary>Renders a page about <paramref name="pixelWidth"/> pixels wide.</summary>
    /// <param name="index">The page index.</param>
    /// <param name="pixelWidth">The target width in device pixels.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The pixels.</returns>
    Task<ImageFrameBuffer> RenderAsync(int index, int pixelWidth, CancellationToken ct);
}
