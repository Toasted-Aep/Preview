using System.Runtime.CompilerServices;
using PreviewClone.App.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Canvas;

/// <summary>One uploaded tile of an image frame.</summary>
/// <param name="Column">The tile column.</param>
/// <param name="Row">The tile row.</param>
/// <param name="PixelBounds">The tile rectangle in frame pixels.</param>
/// <param name="Buffer">The renderable pixels.</param>
public sealed record ImageTile(int Column, int Row, PixelRect PixelBounds, ImageFrameBuffer Buffer);

/// <summary>
/// The tiles of one image frame (sliced off the UI thread). Frames are immutable once displayed, so tiles are cached per
/// frame object: transforms that produce a new frame produce new tiles automatically.
/// </summary>
public sealed class ImageTileSet
{
    private static readonly ConditionalWeakTable<ImageFrameBuffer, ImageTileSet> Cache = new();
    private static long _nextIdentity;

    private ImageTileSet(ImageFrameBuffer frame)
    {
        Frame = frame;
        Identity = Interlocked.Increment(ref _nextIdentity);
    }

    /// <summary>Gets the frame.</summary>
    public ImageFrameBuffer Frame { get; }

    /// <summary>Gets a process-unique identity used as the tile revision.</summary>
    public long Identity { get; }

    /// <summary>Gets the tiles, or <see langword="null"/> while slicing.</summary>
    public IReadOnlyList<ImageTile>? Tiles { get; private set; }

    /// <summary>Gets the slicing failure, if any.</summary>
    public Exception? Error { get; private set; }

    /// <summary>Gets the slicing task.</summary>
    public Task Ready { get; private set; } = Task.CompletedTask;

    /// <summary>Returns the (possibly still slicing) tile set of <paramref name="frame"/>, starting the slicing once.</summary>
    /// <param name="frame">The frame.</param>
    /// <returns>The tile set.</returns>
    public static ImageTileSet For(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (Cache)
        {
            if (Cache.TryGetValue(frame, out var existing))
            {
                return existing;
            }

            var set = new ImageTileSet(frame);
            set.Ready = Task.Run(set.Slice);
            Cache.AddOrUpdate(frame, set);
            return set;
        }
    }

    private void Slice()
    {
        try
        {
            // 16-bit frames that are shown through 8-bit copies are narrowed tile by tile, never as a whole.
            var narrow = Frame.Format.IsInteger16() && !FrameBufferConversions.ShowsSixteenBits(Frame);
            var renderable = Frame.Format.IsInteger16() ? Frame : FrameBufferConversions.ToRenderable(Frame);
            var size = TileMath.ImageTileSize;
            var columns = (renderable.Width + size - 1) / size;
            var rows = (renderable.Height + size - 1) / size;
            var tiles = new List<ImageTile>(columns * rows);
            for (var row = 0; row < rows; row++)
            {
                for (var col = 0; col < columns; col++)
                {
                    var x = col * size;
                    var y = row * size;
                    var w = Math.Min(size, renderable.Width - x);
                    var h = Math.Min(size, renderable.Height - y);
                    var buffer = columns == 1 && rows == 1 ? renderable : FrameBufferConversions.Crop(renderable, x, y, w, h);
                    tiles.Add(new ImageTile(col, row, new PixelRect(x, y, w, h), narrow ? SixteenBitPixels.ToEightBit(buffer) : buffer));
                }
            }

            Tiles = tiles;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or OutOfMemoryException or InvalidOperationException)
        {
            Error = ex;
        }
    }
}
