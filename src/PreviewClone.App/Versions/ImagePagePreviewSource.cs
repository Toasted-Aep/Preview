using PreviewClone.App.Imaging;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Versions;

/// <summary>
/// Image frames of a document, reduced to the pane size. For the live document the committed Adjust Color stack and the
/// markup (burned in by the overlay rasterizer, as on Save) are applied so the pane shows what Save would write.
/// </summary>
internal sealed class ImagePagePreviewSource : IPagePreviewSource
{
    private static readonly CpuImageAdjustmentProcessor s_adjuster = new();
    private readonly PreviewDocument _document;
    private readonly ImageDocState _image;
    private readonly IOverlayRasterizer? _rasterizer;

    /// <summary>Initializes a new instance of the <see cref="ImagePagePreviewSource"/> class.</summary>
    /// <param name="document">The image document.</param>
    /// <param name="rasterizer">The overlay rasterizer for markup, or <see langword="null"/> to show the pixels only.</param>
    public ImagePagePreviewSource(PreviewDocument document, IOverlayRasterizer? rasterizer)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _image = document.Payload as ImageDocState ?? throw new ArgumentException("The document is not an image.", nameof(document));
        _rasterizer = rasterizer;
    }

    /// <inheritdoc />
    public int PageCount => _image.Frames.Count;

    /// <inheritdoc />
    public bool IsPaper => false;

    /// <inheritdoc />
    public SizeD GetPageSize(int index)
    {
        var frame = _image.Frames[index];
        return new SizeD(Math.Max(1, frame.Width), Math.Max(1, frame.Height));
    }

    /// <inheritdoc />
    public async Task<ImageFrameBuffer> RenderAsync(int index, int pixelWidth, CancellationToken ct)
    {
        var frame = _image.Frames[index];
        if (_rasterizer is not null && !_document.IsDisposed && _rasterizer.HasMarkup(_document, index))
        {
            frame = await _rasterizer.RasterizeAsync(_document, index, frame, ct).ConfigureAwait(true);
        }

        var adjustments = _image.Adjustments;
        var maxSide = (int)Math.Ceiling(Math.Max(1, pixelWidth) * Math.Max(frame.Width, frame.Height) / (double)Math.Max(1, frame.Width));
        return await Task.Run(
            () =>
            {
                var reduced = FrameBufferConversions.CreateThumbnail(frame, Math.Max(1, maxSide));
                return adjustments is null || adjustments.IsIdentity
                    ? reduced
                    : s_adjuster.Apply(reduced, adjustments, gainMap: null, headroom: 1.0, ct);
            },
            ct).ConfigureAwait(true);
    }
}
