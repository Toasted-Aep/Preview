using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Transforms;

/// <summary>
/// Managed implementation of <see cref="IImageTransformService"/> for every <see cref="PixelFormatKind"/>. Crop,
/// rotate and flip move whole pixels (bit-exact, no resampling); resize uses <see cref="Resampler"/> (premultiplied,
/// float results never clipped); format conversion goes through linear-light premultiplied RGBA with the sRGB transfer
/// for integer formats (8 to 16 bits and back is a direct rounding). Every method returns a new tightly packed buffer and leaves the input untouched. Thread-safe.
/// </summary>
public sealed class ImageTransformService : IImageTransformService
{
    /// <summary>The largest dimension <see cref="Resize"/> accepts.</summary>
    public const int MaxDimension = AdjustSizeCalculator.MaxPixelDimension;

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="rect"/> does not intersect the image.</exception>
    public ImageFrameBuffer Crop(ImageFrameBuffer source, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(source);
        var clipped = rect.Intersect(new PixelRect(0, 0, source.Width, source.Height));
        if (clipped.IsEmpty)
        {
            throw new ArgumentException($"The crop rectangle {rect} does not intersect the {source.Width}x{source.Height} image.", nameof(rect));
        }

        var bpp = source.BytesPerPixel;
        var result = ImageFrameBuffer.Create(clipped.Width, clipped.Height, source.Format, source.DpiX, source.DpiY);
        result.FrameDelay = source.FrameDelay;
        for (var y = 0; y < clipped.Height; y++)
        {
            source.GetRowReadOnly(clipped.Y + y).Slice(clipped.X * bpp, clipped.Width * bpp).CopyTo(result.GetRow(y));
        }

        return result;
    }

    /// <inheritdoc />
    public ImageFrameBuffer Rotate90(ImageFrameBuffer source, int quarterTurnsClockwise)
    {
        ArgumentNullException.ThrowIfNull(source);
        var turns = ((quarterTurnsClockwise % 4) + 4) % 4;
        return source.BytesPerPixel switch
        {
            1 => Rotate<byte>(source, turns),
            2 => Rotate<ushort>(source, turns),
            4 => Rotate<uint>(source, turns),
            8 => Rotate<ulong>(source, turns),
            16 => Rotate<Pixel128>(source, turns),
            _ => throw new NotSupportedException($"Unsupported pixel size {source.BytesPerPixel}."),
        };
    }

    /// <inheritdoc />
    public ImageFrameBuffer Flip(ImageFrameBuffer source, FlipAxis axis)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.BytesPerPixel switch
        {
            1 => FlipCore<byte>(source, axis),
            2 => FlipCore<ushort>(source, axis),
            4 => FlipCore<uint>(source, axis),
            8 => FlipCore<ulong>(source, axis),
            16 => FlipCore<Pixel128>(source, axis),
            _ => throw new NotSupportedException($"Unsupported pixel size {source.BytesPerPixel}."),
        };
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not in [1, <see cref="MaxDimension"/>].</exception>
    public ImageFrameBuffer Resize(ImageFrameBuffer source, int width, int height, ResampleFilter filter)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaxDimension);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxDimension);
        if (!Enum.IsDefined(filter))
        {
            throw new ArgumentOutOfRangeException(nameof(filter), filter, "Unknown resample filter.");
        }

        return width == source.Width && height == source.Height
            ? source.Clone()
            : Resampler.Resize(source, width, height, filter);
    }

    /// <inheritdoc />
    public ImageFrameBuffer ConvertFormat(ImageFrameBuffer source, PixelFormatKind format)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(format))
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown pixel format.");
        }

        return PixelConverter.Convert(source, format);
    }

    /// <summary>
    /// Physically normalises pixels stored with an EXIF <paramref name="orientation"/> so that row 0 is the visual top
    /// (mirror first when required, then rotate clockwise; see <see cref="ExifOrientationExtensions.ToFlipThenRotate"/>).
    /// </summary>
    /// <param name="source">The stored pixels.</param>
    /// <param name="orientation">The orientation tag of the source.</param>
    /// <returns>The upright pixels (the same instance when no transform is required).</returns>
    public ImageFrameBuffer NormalizeOrientation(ImageFrameBuffer source, ExifOrientation orientation)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!orientation.RequiresTransform())
        {
            return source;
        }

        var (flip, turns) = orientation.ToFlipThenRotate();
        var result = flip ? Flip(source, FlipAxis.Horizontal) : source;
        return turns != 0 ? Rotate90(result, turns) : result;
    }

    private static ImageFrameBuffer Rotate<T>(ImageFrameBuffer source, int turns)
        where T : unmanaged
    {
        if (turns == 0)
        {
            return source.Clone();
        }

        int w = source.Width, h = source.Height;
        var swap = turns != 2;
        var result = ImageFrameBuffer.Create(swap ? h : w, swap ? w : h, source.Format, swap ? source.DpiY : source.DpiX, swap ? source.DpiX : source.DpiY);
        result.FrameDelay = source.FrameDelay;
        for (var y = 0; y < h; y++)
        {
            var src = MemoryMarshal.Cast<byte, T>(source.GetRowReadOnly(y));
            switch (turns)
            {
                case 1:
                    {
                        // (x, y) -> (h - 1 - y, x)
                        var dx = h - 1 - y;
                        for (var x = 0; x < w; x++)
                        {
                            MemoryMarshal.Cast<byte, T>(result.GetRow(x))[dx] = src[x];
                        }

                        break;
                    }

                case 2:
                    {
                        // (x, y) -> (w - 1 - x, h - 1 - y)
                        var dst = MemoryMarshal.Cast<byte, T>(result.GetRow(h - 1 - y));
                        src.CopyTo(dst);
                        dst.Reverse();
                        break;
                    }

                default:
                    {
                        // (x, y) -> (y, w - 1 - x)
                        for (var x = 0; x < w; x++)
                        {
                            MemoryMarshal.Cast<byte, T>(result.GetRow(w - 1 - x))[y] = src[x];
                        }

                        break;
                    }
            }
        }

        return result;
    }

    private static ImageFrameBuffer FlipCore<T>(ImageFrameBuffer source, FlipAxis axis)
        where T : unmanaged
    {
        var result = ImageFrameBuffer.Create(source.Width, source.Height, source.Format, source.DpiX, source.DpiY);
        result.FrameDelay = source.FrameDelay;
        for (var y = 0; y < source.Height; y++)
        {
            if (axis == FlipAxis.Vertical)
            {
                source.GetRowReadOnly(y).CopyTo(result.GetRow(source.Height - 1 - y));
            }
            else
            {
                var dst = MemoryMarshal.Cast<byte, T>(result.GetRow(y));
                MemoryMarshal.Cast<byte, T>(source.GetRowReadOnly(y)).CopyTo(dst);
                dst.Reverse();
            }
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private readonly struct Pixel128
    {
        private readonly ulong _low;
        private readonly ulong _high;
    }
}
