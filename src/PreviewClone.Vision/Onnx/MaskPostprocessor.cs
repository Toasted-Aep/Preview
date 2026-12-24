using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Vision.Imaging;

namespace PreviewClone.Vision.Onnx;

/// <summary>Turns a model's one-channel output map into a source-resolution <see cref="AlphaMask"/>.</summary>
public static class MaskPostprocessor
{
    /// <summary>
    /// Converts raw outputs to probabilities: values already in [0, 1] are kept; otherwise (logits) the logistic sigmoid is
    /// applied.
    /// </summary>
    /// <param name="values">The raw values.</param>
    /// <returns>The probabilities.</returns>
    public static float[] ToProbabilities(ReadOnlySpan<float> values)
    {
        var result = values.ToArray();
        var isProbability = true;
        foreach (var v in result)
        {
            if (!(v >= 0f && v <= 1f))
            {
                isProbability = false;
                break;
            }
        }

        if (!isProbability)
        {
            for (var i = 0; i < result.Length; i++)
            {
                var v = result[i];
                result[i] = float.IsNaN(v) ? 0f : 1f / (1f + MathF.Exp(-Math.Clamp(v, -40f, 40f)));
            }
        }

        return result;
    }

    /// <summary>
    /// Maps an output plane back to the source image: an output at source size is used as is; otherwise the plane is taken to
    /// cover the model input, the padding is cropped away, and the content is resized to the source (bilinear) or refined at full
    /// resolution with the guided filter (radius 8 px at source scale, ε = 1e-3).
    /// </summary>
    /// <param name="probabilities">The probability plane (<paramref name="outWidth"/> × <paramref name="outHeight"/>).</param>
    /// <param name="outWidth">The plane width.</param>
    /// <param name="outHeight">The plane height.</param>
    /// <param name="placement">How the source was placed into the input.</param>
    /// <param name="guideGray">Full-resolution luma for refinement, or <see langword="null"/> for plain bilinear resizing.</param>
    /// <param name="tier">The tier that produced the mask.</param>
    /// <returns>The mask at source size.</returns>
    public static AlphaMask ToSourceMask(float[] probabilities, int outWidth, int outHeight, InputPlacement placement, byte[]? guideGray, VisionTier tier)
    {
        ArgumentNullException.ThrowIfNull(probabilities);
        if (probabilities.Length != outWidth * outHeight)
        {
            throw new ArgumentException("The plane does not match its size.", nameof(probabilities));
        }

        var sw = placement.SourceWidth;
        var sh = placement.SourceHeight;
        float[] content;
        int cw;
        int ch;
        if (outWidth == sw && outHeight == sh)
        {
            content = probabilities;
            cw = sw;
            ch = sh;
        }
        else
        {
            cw = Math.Clamp((int)Math.Round(outWidth * (double)placement.ContentWidth / placement.InputWidth), 1, outWidth);
            ch = Math.Clamp((int)Math.Round(outHeight * (double)placement.ContentHeight / placement.InputHeight), 1, outHeight);
            content = cw == outWidth && ch == outHeight ? probabilities : Crop(probabilities, outWidth, cw, ch);
        }

        byte[] alpha;
        if (guideGray is not null)
        {
            if (guideGray.LongLength != (long)sw * sh)
            {
                throw new ArgumentException("The guide does not match the source size.", nameof(guideGray));
            }

            alpha = GuidedFilter.RefineToFullResolution(guideGray, sw, sh, content, cw, ch);
        }
        else
        {
            alpha = ImageResampler.ToBytes(ImageResampler.ResizeBilinear(content, cw, ch, sw, sh));
        }

        return new AlphaMask(sw, sh, alpha, tier);
    }

    private static float[] Crop(float[] plane, int stride, int width, int height)
    {
        var result = new float[width * height];
        for (var y = 0; y < height; y++)
        {
            Array.Copy(plane, y * stride, result, y * width, width);
        }

        return result;
    }
}
