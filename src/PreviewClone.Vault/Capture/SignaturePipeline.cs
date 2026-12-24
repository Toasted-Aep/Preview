using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Signatures;

namespace PreviewClone.Vault.Capture;

/// <summary>
/// The camera/image signature pipeline of M3-DESIGN §7, pure C#: grayscale → paper quad (detected, caller corners, or the
/// full frame) → perspective correction (homography; true aspect ratio from the pinhole model) → illumination flattening →
/// Sauvola → speck removal → baseline and skew → boundary tracing with holes → Potrace-style polygon + Bézier fitting →
/// deskew (exact, applied to the vectors) → normalised <see cref="VectorSignature"/>.
/// </summary>
internal static class SignaturePipeline
{
    /// <summary>Frames larger than this are averaged down before processing.</summary>
    internal const long MaxSourcePixels = 24_000_000;

    /// <summary>The longest side of the rectified working image.</summary>
    internal const int MaxWorkSide = 3000;

    /// <summary>Runs the pipeline.</summary>
    /// <param name="image">The frame.</param>
    /// <param name="options">The options.</param>
    /// <param name="createdAt">The capture time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    /// <exception cref="InvalidDataException">No ink was found.</exception>
    public static SignatureCaptureResult Run(ImageFrameBuffer image, SignatureCaptureOptions options, DateTimeOffset createdAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        var warnings = new List<string>();
        var gray = GrayImage.FromFrame(image, MaxSourcePixels, out var factor);
        ct.ThrowIfCancellationRequested();

        PointD[] corners;
        var detected = false;
        var rectify = true;
        if (options.PaperCorners is { } user)
        {
            corners = user.Select(p => new PointD(p.X / factor, p.Y / factor)).ToArray();
            if (PaperDetector.PolygonSignedArea(corners) < 0)
            {
                (corners[1], corners[3]) = (corners[3], corners[1]);
            }
        }
        else if (PaperDetector.Detect(gray) is { } found)
        {
            corners = found;
            detected = true;
        }
        else
        {
            corners = [new(0, 0), new(gray.Width, 0), new(gray.Width, gray.Height), new(0, gray.Height)];
            rectify = false;
            if (options.Source == SignatureSource.Camera)
            {
                warnings.Add("The edges of the paper were not found, so the whole picture was used.");
            }
        }

        ct.ThrowIfCancellationRequested();
        GrayImage work;
        double linearScale;
        if (rectify)
        {
            var ratio = PaperDetector.EstimateAspectRatio(corners, gray.Width, gray.Height);
            var side = Math.Max(corners[0].DistanceTo(corners[3]), corners[1].DistanceTo(corners[2]));
            var height = side;
            var width = side * ratio;
            var fit = Math.Min(1, MaxWorkSide / Math.Max(width, height));
            var w = Math.Max(16, (int)Math.Round(width * fit));
            var h = Math.Max(16, (int)Math.Round(height * fit));
            var toSource = Homography.FromPoints([new(0, 0), new(w, 0), new(w, h), new(0, h)], corners);
            work = toSource.Warp(gray, w, h);
            linearScale = h / (side * factor);
        }
        else
        {
            work = gray;
            linearScale = 1.0 / factor;
        }

        ct.ThrowIfCancellationRequested();
        var (width2, height2) = (work.Width, work.Height);
        var flat = InkMask.FlattenIllumination(work);
        var window = Math.Clamp(Math.Min(width2, height2) / 8, 15, 151) | 1;
        var mask = InkMask.Sauvola(flat, window);
        var margin = rectify ? Math.Max(2, (int)Math.Round(0.012 * Math.Min(width2, height2))) : 0;
        ClearBorder(mask, width2, height2, margin);
        ct.ThrowIfCancellationRequested();

        var minPixels = (int)Math.Round(options.MinComponentPixels * linearScale * linearScale);
        var removed = InkMask.RemoveSpecks(mask, width2, height2, minPixels, out var kept);
        if (kept == 0)
        {
            throw new InvalidDataException("No ink was found in the image.");
        }

        var (inkBounds, inkCount) = InkBounds(mask, width2, height2);
        if (inkCount < 0.0005 * width2 * height2)
        {
            warnings.Add("Very little ink was found; check the lighting and contrast.");
        }

        if (inkBounds.Left <= margin + 1 || inkBounds.Top <= margin + 1 || inkBounds.Right >= width2 - margin - 1 || inkBounds.Bottom >= height2 - margin - 1)
        {
            warnings.Add("The signature touches the edge of the paper; part of it may be cut off.");
        }

        var baseline = BaselineEstimator.Estimate(mask, width2, height2)!.Value;
        var skew = baseline.AngleDegrees;
        ct.ThrowIfCancellationRequested();

        var tolerance = Math.Max(0.05, options.FitTolerancePixels * linearScale);
        var outlines = new List<BezierContour>();
        foreach (var contour in ContourTracer.Trace(mask, width2, height2))
        {
            ct.ThrowIfCancellationRequested();
            outlines.Add(PotraceFitter.Fit(contour, tolerance));
        }

        var center = inkBounds.Center;
        var deskew = Matrix2D.CreateRotation(-skew, center);
        outlines = outlines.Select(o => o.Transform(deskew)).ToList();
        var baselineY = deskew.Transform(new PointD(center.X, baseline.YAt(center.X))).Y;
        var signature = SignatureGeometry.CreateFromOutlines(outlines, options.Name, options.Source, createdAt, baselineY);
        var quad = corners.Select(p => new PointD(p.X * factor, p.Y * factor)).ToArray();
        var diagnostics = new SignatureCaptureDiagnostics(quad, detected, baselineY, skew, kept, removed, outlines.Sum(o => o.Segments.Count), warnings);
        return new SignatureCaptureResult(signature, diagnostics);
    }

    private static void ClearBorder(bool[] mask, int width, int height, int margin)
    {
        if (margin <= 0)
        {
            return;
        }

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (x < margin || y < margin || x >= width - margin || y >= height - margin)
                {
                    mask[(y * width) + x] = false;
                }
            }
        }
    }

    private static (RectD Bounds, int Count) InkBounds(bool[] mask, int width, int height)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, count = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (mask[(y * width) + x])
                {
                    count++;
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }
        }

        return (RectD.FromLTRB(minX, minY, maxX + 1, maxY + 1), count);
    }
}
