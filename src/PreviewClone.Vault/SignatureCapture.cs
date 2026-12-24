using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Signatures;
using PreviewClone.Vault.Capture;

namespace PreviewClone.Vault;

/// <summary>
/// Turns captured input into normalised <see cref="VectorSignature"/>s (M3-DESIGN §7). Drawn strokes are smoothed with the Core
/// geometry (Catmull–Rom → Schneider fit) and keep pressure; the pen width is 6 % of the ink height, so a signature looks the
/// same whatever the canvas size. Camera and image input runs the pure C# vectorisation pipeline (paper detection,
/// perspective correction, illumination flattening, Sauvola, speck removal, baseline/deskew, boundary tracing with holes,
/// Potrace-style polygon optimisation and Bézier fitting). Stateless and thread-safe.
/// </summary>
public sealed class SignatureCapture : ISignatureCapture
{
    private readonly TimeProvider time;

    /// <summary>Initializes the capture service.</summary>
    /// <param name="timeProvider">The clock used for <see cref="VectorSignature.CreatedAt"/>.</param>
    public SignatureCapture(TimeProvider? timeProvider = null) => time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc/>
    public SignatureCaptureResult FromStrokes(IReadOnlyList<IReadOnlyList<StrokePoint>> strokes, string name)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var total = 0;
        var valid = new List<IReadOnlyList<StrokePoint>>();
        foreach (var stroke in strokes)
        {
            if (stroke is null)
            {
                continue;
            }

            total += stroke.Count;
            var points = stroke.Where(p => p.IsValid).ToArray();
            if (points.Length > 0)
            {
                valid.Add(points);
            }
        }

        if (valid.Count == 0)
        {
            throw new ArgumentException("The signature has no ink.", nameof(strokes));
        }

        var positions = valid.Select(s => (IReadOnlyList<PointD>)s.Select(p => p.Position).ToArray()).ToArray();
        var bounds = RectD.BoundingBox(positions.SelectMany(p => p));
        var extent = Math.Max(bounds.Height, bounds.Width * 0.1);
        if (!(extent > 1e-6))
        {
            extent = 1;
        }

        var baseWidth = VectorSignature.DefaultStrokeWidth * extent;
        var tolerance = Math.Clamp(extent / 400, 0.02, 1.0);
        var signature = SignatureGeometry.CreateFromStrokes(valid, name, baseWidth, time.GetUtcNow(), tolerance);
        var warnings = new List<string>();
        if (valid.Sum(s => s.Count) < total)
        {
            warnings.Add("Some pen samples were invalid and were ignored.");
        }

        var diagnostics = new SignatureCaptureDiagnostics(
            PaperQuad: null,
            PaperDetected: false,
            BaselineY: SignatureNormalizer.EstimateBaseline(positions),
            SkewDegrees: 0,
            ComponentCount: valid.Count,
            RemovedSpecks: 0,
            SegmentCount: signature.Strokes.Sum(s => Math.Max(0, s.Points.Count - 1)),
            Warnings: warnings);
        return new SignatureCaptureResult(signature, diagnostics);
    }

    /// <inheritdoc/>
    public Task<SignatureCaptureResult> FromImageAsync(ImageFrameBuffer image, SignatureCaptureOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        var createdAt = time.GetUtcNow();
        return Task.Run(() => SignaturePipeline.Run(image, options, createdAt, ct), ct);
    }
}
