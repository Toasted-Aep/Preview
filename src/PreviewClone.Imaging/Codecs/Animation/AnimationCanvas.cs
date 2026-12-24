using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Codecs.Animation;

/// <summary>One GIF frame to store: a part of the canvas, and whether that part is cleared before the next frame.</summary>
/// <param name="Left">The left edge on the canvas.</param>
/// <param name="Top">The top edge on the canvas.</param>
/// <param name="Width">The width of the stored part.</param>
/// <param name="Height">The height of the stored part.</param>
/// <param name="Pixels">The stored pixels (0xFFRRGGBB, 0 = transparent: the canvas shows through).</param>
/// <param name="Shown">What the viewer sees in the same part (0 = nothing); the neighbours a dithering quantiser should use.</param>
/// <param name="ClearAfter">Whether the part is restored to transparent before the next frame (disposal code 2).</param>
internal sealed record AnimationPatch(int Left, int Top, int Width, int Height, uint[] Pixels, uint[] Shown, bool ClearAfter);

/// <summary>
/// Turns full pictures into the patches of a GIF animation. A viewer draws each patch over what is already on the canvas,
/// so a pixel can only become transparent again when the previous patch is cleared first. A patch is cleared exactly when a
/// pixel that is opaque in its picture is transparent in the next one; every other picture is drawn over the last, which
/// never flickers. Pixels that do not change are not stored again.
/// </summary>
internal static class AnimationCanvas
{
    /// <summary>The number of colours a GIF frame can hold, transparency included.</summary>
    public const int MaxColours = 256;

    /// <summary>Returns the size of the canvas that holds every frame.</summary>
    /// <param name="frames">The frames.</param>
    /// <returns>The canvas size.</returns>
    public static (int Width, int Height) Measure(IReadOnlyList<ImageFrameBuffer> frames) => (frames.Max(f => f.Width), frames.Max(f => f.Height));

    /// <summary>Plans the patches, one per frame.</summary>
    /// <param name="frames">The pictures (any pixel format). Smaller pictures sit in the top-left corner of the canvas.</param>
    /// <param name="keepAlpha">Whether transparency is kept; otherwise the pictures are flattened over white.</param>
    /// <param name="repeats">Whether the animation starts again after the last frame.</param>
    /// <param name="ct">Cancels between frames.</param>
    /// <returns>The patches.</returns>
    public static IEnumerable<AnimationPatch> Plan(IReadOnlyList<ImageFrameBuffer> frames, bool keepAlpha, bool repeats, CancellationToken ct)
    {
        var (width, height) = Measure(frames);
        var canvas = new uint[checked(width * height)];
        var current = new uint[canvas.Length];
        var next = new uint[canvas.Length];
        Read(frames[0], keepAlpha, width, current);
        for (var i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var hasNext = frames.Count > 1 && (i + 1 < frames.Count || repeats);
            if (hasNext)
            {
                Array.Clear(next);
                Read(frames[(i + 1) % frames.Count], keepAlpha, width, next);
            }

            var (left, top, right, bottom, clear) = Bounds(canvas, current, hasNext ? next : null, width, height);
            if (i == 0)
            {
                // The first patch covers the whole canvas, so programs that show only the first stored image get it all.
                (left, top, right, bottom) = (0, 0, width, height);
            }
            else if (right <= left)
            {
                (left, top, right, bottom) = (0, 0, 1, 1);
            }

            yield return Cut(canvas, current, width, left, top, right - left, bottom - top, clear);

            current.CopyTo(canvas, 0);
            if (clear)
            {
                for (var y = top; y < bottom; y++)
                {
                    canvas.AsSpan((y * width) + left, right - left).Clear();
                }
            }

            (current, next) = (next, current);
        }
    }

    private static (int Left, int Top, int Right, int Bottom, bool Clear) Bounds(uint[] canvas, uint[] current, uint[]? next, int width, int height)
    {
        int left = width, top = height, right = 0, bottom = 0;
        var clear = false;
        for (var y = 0; y < height; y++)
        {
            var offset = y * width;
            for (var x = 0; x < width; x++)
            {
                var pixel = current[offset + x];
                var vanishes = next is not null && pixel != 0 && next[offset + x] == 0;
                if (!vanishes && pixel == canvas[offset + x])
                {
                    continue;
                }

                clear |= vanishes;
                left = Math.Min(left, x);
                right = Math.Max(right, x + 1);
                top = Math.Min(top, y);
                bottom = y + 1;
            }
        }

        return (left, top, right, bottom, clear);
    }

    private static AnimationPatch Cut(uint[] canvas, uint[] current, int width, int left, int top, int patchWidth, int patchHeight, bool clear)
    {
        var shown = new uint[patchWidth * patchHeight];
        var changes = new uint[shown.Length];
        var skipped = false;
        for (var y = 0; y < patchHeight; y++)
        {
            var source = ((top + y) * width) + left;
            for (var x = 0; x < patchWidth; x++)
            {
                var pixel = current[source + x];
                var target = (y * patchWidth) + x;
                shown[target] = pixel;
                if (pixel != 0 && pixel != canvas[source + x])
                {
                    changes[target] = pixel;
                }
                else
                {
                    skipped |= pixel != 0;
                }
            }
        }

        // Leaving unchanged pixels out makes them transparent, which takes one palette entry. It is not worth it when that
        // entry would push the patch over the limit although the full patch fits.
        var useChanges = skipped && (CountColours(changes, MaxColours) <= MaxColours || CountColours(shown, MaxColours) > MaxColours);
        return new AnimationPatch(left, top, patchWidth, patchHeight, useChanges ? changes : shown, shown, clear);
    }

    /// <summary>Counts the distinct pixel values (transparency counts as one), stopping above <paramref name="limit"/>.</summary>
    /// <param name="pixels">The pixels.</param>
    /// <param name="limit">The limit.</param>
    /// <returns>The count, or <paramref name="limit"/> + 1 when there are more.</returns>
    public static int CountColours(ReadOnlySpan<uint> pixels, int limit)
    {
        var seen = new HashSet<uint>();
        var last = 0u;
        var any = false;
        foreach (var pixel in pixels)
        {
            if (any && pixel == last)
            {
                continue;
            }

            (last, any) = (pixel, true);
            if (seen.Add(pixel) && seen.Count > limit)
            {
                return seen.Count;
            }
        }

        return seen.Count;
    }

    /// <summary>Copies a frame onto the canvas as 0xFFRRGGBB pixels; GIF has no partial transparency, so half covered pixels become opaque.</summary>
    private static void Read(ImageFrameBuffer frame, bool keepAlpha, int canvasWidth, uint[] target)
    {
        var flattened = EncodePreparation.FlattenIfNeeded(frame, keepAlpha);
        var straight = flattened.Format == PixelFormatKind.Bgra8Straight ? flattened : PixelConverter.Convert(flattened, PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < straight.Height; y++)
        {
            var row = MemoryMarshal.Cast<byte, uint>(straight.GetRowReadOnly(y))[..straight.Width];
            var output = target.AsSpan(y * canvasWidth, straight.Width);
            for (var x = 0; x < row.Length; x++)
            {
                output[x] = row[x] >= 0x80000000u ? row[x] | 0xFF000000u : 0u;
            }
        }
    }
}
