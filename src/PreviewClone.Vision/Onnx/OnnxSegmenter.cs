using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Vision.Imaging;

namespace PreviewClone.Vision.Onnx;

/// <summary>
/// ONNX Tier 2 segmentation: a cutout (salient object / matting) model for foreground extraction and a SAM-class encoder +
/// prompt decoder (standard SAM ONNX decoder inputs) for point/box-prompted object extraction.
/// </summary>
public sealed class OnnxSegmenter
{
    private readonly OnnxRunner _runner;

    /// <summary>Creates a segmenter.</summary>
    /// <param name="runner">The shared runner.</param>
    public OnnxSegmenter(OnnxRunner runner) => _runner = runner ?? throw new ArgumentNullException(nameof(runner));

    /// <summary>Runs a cutout model: image in (per <paramref name="spec"/>), first output = one-channel subject map.</summary>
    /// <param name="session">The cutout session.</param>
    /// <param name="spec">The model input spec.</param>
    /// <param name="image">The image.</param>
    /// <param name="refine">Whether to refine with the guided filter at full resolution.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask (tier from the session's execution provider).</returns>
    public static async Task<AlphaMask> ExtractForegroundAsync(OnnxModelSession session, ModelInputSpec spec, ImageFrameBuffer image, bool refine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(image);
        var rgb = PixelConverter.ToRgb24(image);
        var (tensor, placement) = TensorPreprocessor.Prepare(rgb, image.Width, image.Height, spec);
        var outputs = await session.RunAsync(
            new Dictionary<string, OnnxTensor> { [session.InputNames[0]] = new(tensor, TensorPreprocessor.Shape(spec)) },
            ct).ConfigureAwait(false);
        var output = outputs.TryGetValue(session.OutputNames[0], out var first) ? first : outputs.Values.First();
        var plane = LastPlane(output, 0);
        var probabilities = MaskPostprocessor.ToProbabilities(plane);
        ct.ThrowIfCancellationRequested();
        var guide = refine ? GrayFromRgb(rgb) : null;
        return MaskPostprocessor.ToSourceMask(probabilities, output.Width, output.Height, placement, guide, TierOf(session));
    }

    /// <summary>Loads the cutout session for a model file and runs it.</summary>
    /// <param name="modelPath">The model file.</param>
    /// <param name="spec">The input spec.</param>
    /// <param name="image">The image.</param>
    /// <param name="refine">Whether to refine.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask.</returns>
    public Task<AlphaMask> ExtractForegroundAsync(string modelPath, ModelInputSpec spec, ImageFrameBuffer image, bool refine, CancellationToken ct)
        => ExtractForegroundAsync(_runner.GetSession(modelPath), spec, image, refine, ct);

    /// <summary>
    /// Runs a SAM-class model pair. The encoder takes the letterboxed image (top-left placement) and produces image embeddings;
    /// the decoder takes <c>image_embeddings</c>, <c>point_coords</c> (input-frame pixels), <c>point_labels</c> (1 = include,
    /// 2/3 = box corners, −1 = padding), <c>mask_input</c>, <c>has_mask_input</c> and <c>orig_im_size</c> and returns
    /// <c>masks</c> logits (at source size or at a low resolution covering the input) and optionally <c>iou_predictions</c>.
    /// </summary>
    /// <param name="encoder">The encoder session.</param>
    /// <param name="encoderSpec">The encoder input spec.</param>
    /// <param name="decoder">The decoder session.</param>
    /// <param name="image">The image.</param>
    /// <param name="prompt">The prompt in source pixels.</param>
    /// <param name="refine">Whether to refine with the guided filter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mask.</returns>
    public static async Task<AlphaMask> ExtractObjectAsync(OnnxModelSession encoder, ModelInputSpec encoderSpec, OnnxModelSession decoder, ImageFrameBuffer image, ObjectPrompt prompt, bool refine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        ArgumentNullException.ThrowIfNull(encoderSpec);
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(prompt);
        var rgb = PixelConverter.ToRgb24(image);
        var (input, placement) = PrepareEncoderInput(encoder, encoderSpec, rgb, image.Width, image.Height);
        var encoded = await encoder.RunAsync(new Dictionary<string, OnnxTensor> { [encoder.InputNames[0]] = input }, ct).ConfigureAwait(false);
        var embeddings = encoded.TryGetValue("image_embeddings", out var e) ? e : encoded[encoder.OutputNames[0]];

        var inputs = BuildDecoderInputs(decoder, embeddings, placement, prompt);
        var decoded = await decoder.RunAsync(inputs, ct).ConfigureAwait(false);
        var masks = decoded.TryGetValue("masks", out var m) ? m : decoded[decoder.OutputNames[0]];
        var best = 0;
        if (decoded.TryGetValue("iou_predictions", out var iou) && iou.Data.Length > 1)
        {
            for (var i = 1; i < iou.Data.Length; i++)
            {
                best = iou.Data[i] > iou.Data[best] ? i : best;
            }
        }

        var plane = LastPlane(masks, best);
        var probabilities = MaskPostprocessor.ToProbabilities(plane);
        ct.ThrowIfCancellationRequested();
        var guide = refine ? GrayFromRgb(rgb) : null;
        var tier = TierOf(encoder) == VisionTier.DirectMlFallback && TierOf(decoder) == VisionTier.DirectMlFallback ? VisionTier.DirectMlFallback : VisionTier.CpuFallback;
        return MaskPostprocessor.ToSourceMask(probabilities, masks.Width, masks.Height, placement, guide, tier);
    }

    /// <summary>
    /// Prepares the SAM encoder input. Encoders exported with built-in preprocessing declare a rank-3 <c>[H, W, 3]</c> input of raw
    /// 0–255 RGB (they normalise and pad to the square themselves): the image is resized so its longest side matches the spec and
    /// passed unpadded. Otherwise the spec's normalised, top-left letterboxed tensor is used.
    /// </summary>
    /// <param name="encoder">The encoder session.</param>
    /// <param name="spec">The encoder spec.</param>
    /// <param name="rgb">The source RGB bytes.</param>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <returns>The input tensor and the placement.</returns>
    internal static (OnnxTensor Input, InputPlacement Placement) PrepareEncoderInput(OnnxModelSession encoder, ModelInputSpec spec, byte[] rgb, int width, int height)
    {
        var shape = encoder.GetInputShape(encoder.InputNames[0]);
        if (shape.Count == 3 && shape[2] == 3)
        {
            var placement = InputPlacement.For(width, height, spec with { Letterbox = true });
            var resized = ImageResampler.ResizeArea(rgb, width, height, 3, placement.ContentWidth, placement.ContentHeight);
            var data = new float[resized.Length];
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = resized[i];
            }

            return (new OnnxTensor(data, [placement.ContentHeight, placement.ContentWidth, 3]), placement);
        }

        var (tensor, letterboxed) = TensorPreprocessor.Prepare(rgb, width, height, spec);
        return (new OnnxTensor(tensor, TensorPreprocessor.Shape(spec)), letterboxed);
    }

    /// <summary>Builds the standard SAM decoder inputs (only those the decoder declares are passed).</summary>
    /// <param name="decoder">The decoder.</param>
    /// <param name="embeddings">The encoder output.</param>
    /// <param name="placement">The encoder input placement.</param>
    /// <param name="prompt">The prompt in source pixels.</param>
    /// <returns>The inputs.</returns>
    internal static Dictionary<string, OnnxTensor> BuildDecoderInputs(OnnxModelSession decoder, OnnxTensor embeddings, InputPlacement placement, ObjectPrompt prompt)
    {
        var coords = new List<float>();
        var labels = new List<float>();
        foreach (var p in prompt.Points)
        {
            coords.Add((float)(p.X * placement.ScaleX));
            coords.Add((float)(p.Y * placement.ScaleY));
            labels.Add(1f);
        }

        if (prompt.Box is { } box)
        {
            var b = box.Normalize();
            coords.AddRange([(float)(b.X * placement.ScaleX), (float)(b.Y * placement.ScaleY), (float)(b.Right * placement.ScaleX), (float)(b.Bottom * placement.ScaleY)]);
            labels.AddRange([2f, 3f]);
        }
        else
        {
            coords.AddRange([0f, 0f]);
            labels.Add(-1f);
        }

        var n = labels.Count;
        var maskSide = 256L;
        if (decoder.InputNames.Contains("mask_input"))
        {
            var shape = decoder.GetInputShape("mask_input");
            maskSide = shape.Count == 4 && shape[^1] > 0 ? shape[^1] : 4 * Math.Max(1, embeddings.Width);
        }

        var all = new Dictionary<string, OnnxTensor>(StringComparer.Ordinal)
        {
            ["image_embeddings"] = embeddings,
            ["point_coords"] = new([.. coords], [1, n, 2]),
            ["point_labels"] = new([.. labels], [1, n]),
            ["mask_input"] = new(new float[maskSide * maskSide], [1, 1, maskSide, maskSide]),
            ["has_mask_input"] = new([0f], [1]),
            ["orig_im_size"] = new([placement.SourceHeight, placement.SourceWidth], [2]),
        };
        var inputs = new Dictionary<string, OnnxTensor>(StringComparer.Ordinal);
        foreach (var name in decoder.InputNames)
        {
            if (!all.TryGetValue(name, out var value))
            {
                throw new InvalidOperationException($"The SAM decoder input '{name}' is not a standard SAM decoder input.");
            }

            inputs[name] = value;
        }

        return inputs;
    }

    private static float[] LastPlane(OnnxTensor tensor, int planeIndex)
    {
        var size = tensor.Width * tensor.Height;
        var planes = Math.Max(1, tensor.Data.Length / Math.Max(1, size));
        var index = Math.Clamp(planeIndex, 0, planes - 1);
        return tensor.Data.AsSpan(index * size, size).ToArray();
    }

    private static byte[] GrayFromRgb(byte[] rgb)
    {
        var gray = new byte[rgb.Length / 3];
        for (var i = 0; i < gray.Length; i++)
        {
            gray[i] = (byte)(((rgb[i * 3] * 77) + (rgb[(i * 3) + 1] * 150) + (rgb[(i * 3) + 2] * 29) + 128) >> 8);
        }

        return gray;
    }

    private static VisionTier TierOf(OnnxModelSession session)
        => session.Provider == OnnxExecutionProvider.DirectML ? VisionTier.DirectMlFallback : VisionTier.CpuFallback;
}
