using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;

namespace PreviewClone.App.Ai;

/// <summary>Copy Subject (M3-DESIGN §4), for the full window and Quick Look.</summary>
internal static class SubjectCopier
{
    /// <summary>
    /// Cuts out a subject: object extraction with a point as prompt (images: the frame; PDFs: the rendered page at 2×, so that any
    /// region works), or everything in the foreground.
    /// </summary>
    /// <param name="vision">Finds the subject.</param>
    /// <param name="engines">Renders pages.</param>
    /// <param name="document">The document.</param>
    /// <param name="page">The page (ignored for images).</param>
    /// <param name="frameIndex">The frame of an image.</param>
    /// <param name="point">A point of the subject in document space, or <see langword="null"/>.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The subject with a transparent background and the tier that found it, or <see langword="null"/> for other documents.</returns>
    public static async Task<(ImageFrameBuffer Picture, VisionTier Tier)?> CutAsync(IVisionService vision, EngineServices engines, PreviewDocument document, int page, int frameIndex, PointD? point, CancellationToken ct)
    {
        ImageFrameBuffer frame;
        PointD? prompt = point;
        if (document.Payload is ImageDocState { Frames.Count: > 0 } image)
        {
            frame = image.Frames[Math.Clamp(frameIndex, 0, image.Frames.Count - 1)];
        }
        else if (engines.GetPdfHandle(document) is { } handle)
        {
            var geometry = await handle.GetPageGeometryAsync(page, ct);
            frame = await handle.RenderAsync(new PdfRenderRequest(page, 2.0, null, PdfRenderFlags.None, PdfRenderPurpose.Export), ct);
            RedactionTextFilter.BlackOut(frame, RedactionTextFilter.BoxesForPage(document, page), geometry); // staged boxes stay black in the cut-out
            if (point is { } p)
            {
                prompt = OcrGeometry.PagePointsToPixels(geometry, frame.Width, frame.Height).Transform(p);
            }
        }
        else
        {
            return null;
        }

        var mask = prompt is { } at && at.X >= 0 && at.Y >= 0 && at.X < frame.Width && at.Y < frame.Height
            ? await Task.Run(() => vision.ExtractObjectAsync(frame, ObjectPrompt.FromPoint(at), ct), ct)
            : await Task.Run(() => vision.ExtractForegroundAsync(frame, ForegroundOptions.Default, ct), ct);
        var cut = await Task.Run(() => SubjectCutout.ApplyAndCrop(frame, mask), ct);
        ct.ThrowIfCancellationRequested();
        return (cut, mask.Tier);
    }
}
