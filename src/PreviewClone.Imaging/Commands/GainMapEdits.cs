using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Imaging.Commands;

/// <summary>
/// Keeps a gain map aligned with the first frame when a geometry command changes it. The transformed map no longer
/// matches <see cref="GainMapImage.EncodedMap"/>, so that is dropped and Save encodes the new map; the metadata (and
/// its encoded bytes) stay valid. Resize needs nothing: maps are sampled in normalised coordinates.
/// </summary>
internal static class GainMapEdits
{
    /// <summary>Rotates the map by quarter turns clockwise.</summary>
    /// <param name="gainMap">The gain map, or <see langword="null"/>.</param>
    /// <param name="quarterTurnsClockwise">The quarter turns.</param>
    /// <param name="transforms">The transform service.</param>
    /// <returns>The rotated map, or <see langword="null"/>.</returns>
    public static GainMapImage? Rotate(GainMapImage? gainMap, int quarterTurnsClockwise, IImageTransformService transforms)
        => gainMap is null || quarterTurnsClockwise % 4 == 0 ? gainMap : Replace(gainMap, transforms.Rotate90(gainMap.Map, quarterTurnsClockwise));

    /// <summary>Mirrors the map.</summary>
    /// <param name="gainMap">The gain map, or <see langword="null"/>.</param>
    /// <param name="axis">The mirror axis.</param>
    /// <param name="transforms">The transform service.</param>
    /// <returns>The mirrored map, or <see langword="null"/>.</returns>
    public static GainMapImage? Flip(GainMapImage? gainMap, FlipAxis axis, IImageTransformService transforms)
        => gainMap is null ? null : Replace(gainMap, transforms.Flip(gainMap.Map, axis));

    /// <summary>
    /// Crops the map to the region covering <paramref name="rect"/> of a <paramref name="baseWidth"/> ×
    /// <paramref name="baseHeight"/> frame (outward to whole map texels, so alignment is kept within one texel).
    /// </summary>
    /// <param name="gainMap">The gain map, or <see langword="null"/>.</param>
    /// <param name="rect">The crop rectangle in base-frame pixels.</param>
    /// <param name="baseWidth">The base frame width before the crop.</param>
    /// <param name="baseHeight">The base frame height before the crop.</param>
    /// <param name="transforms">The transform service.</param>
    /// <returns>The cropped map, or <see langword="null"/>.</returns>
    public static GainMapImage? Crop(GainMapImage? gainMap, PixelRect rect, int baseWidth, int baseHeight, IImageTransformService transforms)
    {
        if (gainMap is null || baseWidth <= 0 || baseHeight <= 0)
        {
            return gainMap;
        }

        var map = gainMap.Map;
        var sx = (double)map.Width / baseWidth;
        var sy = (double)map.Height / baseHeight;
        var x0 = Math.Clamp((int)Math.Floor(rect.X * sx), 0, map.Width - 1);
        var y0 = Math.Clamp((int)Math.Floor(rect.Y * sy), 0, map.Height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling((rect.X + rect.Width) * sx), x0 + 1, map.Width);
        var y1 = Math.Clamp((int)Math.Ceiling((rect.Y + rect.Height) * sy), y0 + 1, map.Height);
        if (x0 == 0 && y0 == 0 && x1 == map.Width && y1 == map.Height)
        {
            return gainMap;
        }

        return Replace(gainMap, transforms.Crop(map, new PixelRect(x0, y0, x1 - x0, y1 - y0)));
    }

    /// <summary>Keeps the map only while the first frame is still the frame it belongs to.</summary>
    /// <param name="before">The state before the command.</param>
    /// <param name="frames">The frames after the command.</param>
    /// <returns>The gain map, or <see langword="null"/> when the first frame changed.</returns>
    public static GainMapImage? KeepIfFirstFrameUnchanged(ImageStateSnapshot before, ImageFrameBuffer[] frames)
        => before.GainMap is not null && before.Frames.Length > 0 && frames.Length > 0 && ReferenceEquals(before.Frames[0], frames[0])
            ? before.GainMap
            : null;

    private static GainMapImage Replace(GainMapImage gainMap, ImageFrameBuffer map) => gainMap with { Map = map, EncodedMap = null };
}
