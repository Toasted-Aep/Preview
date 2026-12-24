using System.Text;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Codecs;

/// <summary>Back-end independent preparation of frames before encoding.</summary>
internal static class EncodePreparation
{
    /// <summary>Returns whether the encoded file keeps an alpha channel.</summary>
    /// <param name="options">The encode options.</param>
    /// <param name="descriptor">The target format.</param>
    /// <returns>Whether alpha is written.</returns>
    public static bool KeepsAlpha(ImageEncodeOptions options, ImageFormatDescriptor descriptor)
        => options.IncludeAlpha && descriptor.SupportsAlpha;

    /// <summary>Returns whether the frames are written as float (scene-referred) samples.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="options">The encode options.</param>
    /// <param name="descriptor">The target format.</param>
    /// <returns>Whether to write float samples.</returns>
    public static bool WritesFloat(ImageFrameBuffer frame, ImageEncodeOptions options, ImageFormatDescriptor descriptor)
    {
        if (!descriptor.SupportsHdr)
        {
            return false;
        }

        // OpenEXR and Radiance HDR only store float samples; TIFF and JPEG XR store float when asked for (16/32-bit)
        // and the source is float, otherwise integer samples.
        return descriptor.Id is WellKnownFormatIds.OpenExr or WellKnownFormatIds.RadianceHdr
            || (frame.Format.IsFloatingPoint() && options.BitDepth >= 16);
    }

    /// <summary>Returns the bits per channel an integer rendition of the frame is written with (8 or 16).</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="options">The encode options.</param>
    /// <param name="descriptor">The target format.</param>
    /// <returns>The depth.</returns>
    public static int IntegerDepth(ImageFrameBuffer frame, ImageEncodeOptions options, ImageFormatDescriptor descriptor)
        => options.BitDepth >= 16 && descriptor.BitDepths.Contains(16) && !(options.KeepFrameDepth && frame.Format.BitsPerChannel() == 8) ? 16 : 8;

    /// <summary>
    /// Returns whether an integer frame is written with a single gray channel: gray frames, and colour frames that hold only
    /// opaque grays while the document's ICC profile describes gray (it would be invalid in an RGB file). A gray frame with an
    /// RGB profile is written as RGB, so that the profile stays valid.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="options">The encode options.</param>
    /// <returns>Whether to write gray.</returns>
    public static bool StoresGray(ImageFrameBuffer frame, ImageEncodeOptions options)
    {
        var space = IccColorSpace(options.Profile);
        return space != "RGB " && !frame.Format.IsFloatingPoint()
            && (!frame.Format.HasAlphaChannel() || (space == "GRAY" && SixteenBitConverter.IsOpaqueGray(frame)));
    }

    /// <summary>
    /// Returns whether a PSD file is written in its gray mode, which can hold transparency as well: every pixel is gray and the
    /// profile does not describe RGB.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="options">The encode options.</param>
    /// <returns>Whether to write gray.</returns>
    public static bool StoresGrayWithAlpha(ImageFrameBuffer frame, ImageEncodeOptions options)
        => IccColorSpace(options.Profile) != "RGB " && SixteenBitConverter.IsGray(frame, mustBeOpaque: false);

    /// <summary>
    /// Returns the ICC profile to embed, or <see langword="null"/> when there is none or it describes other channels than the
    /// file will hold (a gray or CMYK profile next to RGB pixels makes the file invalid and its colours wrong).
    /// </summary>
    /// <param name="options">The encode options.</param>
    /// <param name="gray">Whether the pixels are written as gray.</param>
    /// <returns>The profile bytes.</returns>
    public static byte[]? EmbeddableProfile(ImageEncodeOptions options, bool gray)
        => options.Profile?.IccProfile is { Length: > 0 } icc && IccColorSpace(options.Profile) is var space
            && space != "CMYK" && (gray || space != "GRAY")
            ? icc
            : null;

    /// <summary>
    /// Returns the integer frame a back end should store: one gray channel when <paramref name="gray"/>, and never more bits
    /// than <paramref name="depth"/> (rounded to nearest here, because the back ends truncate or premultiply).
    /// </summary>
    /// <param name="frame">The integer frame.</param>
    /// <param name="depth">The depth of the file (see <see cref="IntegerDepth"/>).</param>
    /// <param name="gray">Whether to store gray (see <see cref="StoresGray"/>).</param>
    /// <returns>The frame in a gray format, <see cref="PixelFormatKind.Rgba16Straight"/> or an 8-bit colour format.</returns>
    public static ImageFrameBuffer ToStored(ImageFrameBuffer frame, int depth, bool gray)
    {
        if (gray)
        {
            frame = SixteenBitConverter.ToGray(frame);
            var target = depth == 16 ? PixelFormatKind.Gray16 : PixelFormatKind.Gray8;
            return frame.Format == target ? frame : PixelConverter.Convert(frame, target);
        }

        return frame.Format switch
        {
            PixelFormatKind.Gray8 => PixelConverter.Convert(frame, PixelFormatKind.Bgra8Premultiplied),
            PixelFormatKind.Gray16 => PixelConverter.Convert(frame, depth == 16 ? PixelFormatKind.Rgba16Straight : PixelFormatKind.Bgra8Straight),
            PixelFormatKind.Rgba16Straight when depth == 8 => PixelConverter.Convert(frame, PixelFormatKind.Bgra8Straight),
            _ => frame,
        };
    }

    /// <summary>Returns the data colour space signature of an ICC profile ("RGB ", "GRAY", "CMYK", ...), or an empty string.</summary>
    private static string IccColorSpace(ColorProfileInfo? profile)
        => profile?.IccProfile is { Length: >= 20 } icc ? Encoding.ASCII.GetString(icc, 16, 4) : string.Empty;

    /// <summary>
    /// Returns the frame to encode: flattened over white when the output has no alpha channel and the frame has
    /// transparency, otherwise the frame itself.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="keepAlpha">Whether the output keeps alpha.</param>
    /// <returns>The frame to hand to the back end.</returns>
    public static ImageFrameBuffer FlattenIfNeeded(ImageFrameBuffer frame, bool keepAlpha)
        => !keepAlpha && PixelAnalysis.HasTransparency(frame) ? PixelAnalysis.Flatten(frame) : frame;

    /// <summary>Returns the frames a single-image format writes (the first) or every frame for multi-frame formats.</summary>
    /// <param name="frames">The frames.</param>
    /// <param name="descriptor">The target format.</param>
    /// <returns>The frames to write.</returns>
    public static IReadOnlyList<ImageFrameBuffer> SelectFrames(IReadOnlyList<ImageFrameBuffer> frames, ImageFormatDescriptor descriptor)
        => descriptor.SupportsMultiFrame ? frames : [frames[0]];

    /// <summary>Returns the resolution to write.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="options">The options (override the frame's DPI when set).</param>
    /// <returns>The horizontal and vertical DPI.</returns>
    public static (double DpiX, double DpiY) Resolution(ImageFrameBuffer frame, ImageEncodeOptions options)
        => (AdjustSizeCalculator.SanitizeDpi(options.DpiX ?? frame.DpiX), AdjustSizeCalculator.SanitizeDpi(options.DpiY ?? options.DpiX ?? frame.DpiY));
}
