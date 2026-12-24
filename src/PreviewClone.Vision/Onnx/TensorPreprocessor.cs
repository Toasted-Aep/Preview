using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Vision.Imaging;

namespace PreviewClone.Vision.Onnx;

/// <summary>
/// How a source image was placed into a model input: scaled by <see cref="ScaleX"/>/<see cref="ScaleY"/> into the top-left
/// <see cref="ContentWidth"/> × <see cref="ContentHeight"/> of the <see cref="InputWidth"/> × <see cref="InputHeight"/> tensor (the
/// rest is padding when letterboxed; SAM's convention).
/// </summary>
/// <param name="SourceWidth">The source width.</param>
/// <param name="SourceHeight">The source height.</param>
/// <param name="InputWidth">The tensor width.</param>
/// <param name="InputHeight">The tensor height.</param>
/// <param name="ContentWidth">The width covered by the image.</param>
/// <param name="ContentHeight">The height covered by the image.</param>
public readonly record struct InputPlacement(int SourceWidth, int SourceHeight, int InputWidth, int InputHeight, int ContentWidth, int ContentHeight)
{
    /// <summary>Gets the horizontal source → input scale.</summary>
    public double ScaleX => (double)ContentWidth / SourceWidth;

    /// <summary>Gets the vertical source → input scale.</summary>
    public double ScaleY => (double)ContentHeight / SourceHeight;

    /// <summary>Gets whether part of the input is padding.</summary>
    public bool IsLetterboxed => ContentWidth != InputWidth || ContentHeight != InputHeight;

    /// <summary>Computes the placement of a source image into a model input.</summary>
    /// <param name="sourceWidth">The source width.</param>
    /// <param name="sourceHeight">The source height.</param>
    /// <param name="spec">The input spec.</param>
    /// <returns>The placement.</returns>
    public static InputPlacement For(int sourceWidth, int sourceHeight, ModelInputSpec spec)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceHeight);
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.Letterbox)
        {
            return new(sourceWidth, sourceHeight, spec.Width, spec.Height, spec.Width, spec.Height);
        }

        var scale = Math.Min((double)spec.Width / sourceWidth, (double)spec.Height / sourceHeight);
        var cw = Math.Clamp((int)Math.Round(sourceWidth * scale), 1, spec.Width);
        var ch = Math.Clamp((int)Math.Round(sourceHeight * scale), 1, spec.Height);
        return new(sourceWidth, sourceHeight, spec.Width, spec.Height, cw, ch);
    }
}

/// <summary>Converts RGB pixels into a normalised float tensor per <see cref="ModelInputSpec"/>.</summary>
public static class TensorPreprocessor
{
    /// <summary>Returns the tensor shape for an input spec (batch 1, three channels).</summary>
    /// <param name="spec">The spec.</param>
    /// <returns>The shape.</returns>
    public static long[] Shape(ModelInputSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Layout == TensorLayout.Nchw ? [1, 3, spec.Height, spec.Width] : [1, spec.Height, spec.Width, 3];
    }

    /// <summary>
    /// Resizes (area/bilinear) or letterboxes interleaved 8-bit RGB into the input size, converts to [0, 1], subtracts the mean
    /// and divides by the standard deviation per channel (in the spec's channel order) and lays the result out as NCHW or NHWC.
    /// Padding is written as 0 (= the mean colour after normalisation).
    /// </summary>
    /// <param name="rgb">Interleaved RGB bytes (<paramref name="width"/> × <paramref name="height"/> × 3).</param>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <param name="spec">The input spec.</param>
    /// <returns>The tensor data and the placement.</returns>
    public static (float[] Tensor, InputPlacement Placement) Prepare(byte[] rgb, int width, int height, ModelInputSpec spec)
    {
        ArgumentNullException.ThrowIfNull(rgb);
        ArgumentNullException.ThrowIfNull(spec);
        if (rgb.LongLength != (long)width * height * 3)
        {
            throw new ArgumentException("The RGB buffer does not match the size.", nameof(rgb));
        }

        var placement = InputPlacement.For(width, height, spec);
        var resized = ImageResampler.ResizeArea(rgb, width, height, 3, placement.ContentWidth, placement.ContentHeight);
        var w = spec.Width;
        var h = spec.Height;
        var plane = w * h;
        var tensor = new float[plane * 3];
        var bgr = spec.Order == ChannelOrder.Bgr;
        var nchw = spec.Layout == TensorLayout.Nchw;
        Span<float> scale = stackalloc float[3];
        Span<float> offset = stackalloc float[3];
        for (var c = 0; c < 3; c++)
        {
            scale[c] = 1f / (255f * spec.Std[c]);
            offset[c] = spec.Mean[c] / spec.Std[c];
        }

        var s0 = scale[0];
        var s1 = scale[1];
        var s2 = scale[2];
        var o0 = offset[0];
        var o1 = offset[1];
        var o2 = offset[2];
        var cw = placement.ContentWidth;
        Parallel.For(0, placement.ContentHeight, y =>
        {
            for (var x = 0; x < cw; x++)
            {
                var si = ((y * cw) + x) * 3;
                var r = resized[si];
                var g = resized[si + 1];
                var b = resized[si + 2];
                var c0 = bgr ? b : r;
                var c2 = bgr ? r : b;
                var v0 = (c0 * s0) - o0;
                var v1 = (g * s1) - o1;
                var v2 = (c2 * s2) - o2;
                var p = (y * w) + x;
                if (nchw)
                {
                    tensor[p] = v0;
                    tensor[plane + p] = v1;
                    tensor[(2 * plane) + p] = v2;
                }
                else
                {
                    tensor[p * 3] = v0;
                    tensor[(p * 3) + 1] = v1;
                    tensor[(p * 3) + 2] = v2;
                }
            }
        });
        return (tensor, placement);
    }
}
