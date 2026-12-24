using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Geometry;

/// <summary>
/// The geometry the App needs to register Markup surfaces with the renderer's Liquid Glass pass (M2-DESIGN §2):
/// <see cref="GlassCapsuleKind.Loupe"/> lenses for the loupe markup items and the <see cref="GlassCapsuleKind.MarkupPill"/>
/// for the Markup toolbar capsule (VISUAL-SPEC §1 and §7). All bounds are canvas view DIPs.
/// </summary>
public static class OverlayGlassGeometry
{
    /// <summary>The height of the Markup toolbar row that hosts the pill (VISUAL-SPEC §7).</summary>
    public const double MarkupRowHeightDips = 44;

    /// <summary>The height of the Markup pill (the standard capsule height, VISUAL-SPEC §1).</summary>
    public const double MarkupPillHeightDips = 32;

    /// <summary>The corner radius of the Markup pill: half its height, a full capsule.</summary>
    public const double MarkupPillCornerRadiusDips = MarkupPillHeightDips / 2;

    /// <summary>The first identifier of loupe capsules; loupe ids live in [2^30, 2^31) so they never meet the App's small toolbar ids.</summary>
    public const int LoupeCapsuleIdBase = 1 << 30;

    /// <summary>Returns the Markup pill bounds: horizontally centred in the canvas column and vertically centred in the Markup row.</summary>
    /// <param name="canvasWidthDips">The width of the canvas column.</param>
    /// <param name="pillWidthDips">The measured width of the pill's content.</param>
    /// <param name="rowTopDips">The top of the Markup row (normally the bottom of the 52 DIP toolbar row).</param>
    /// <returns>The pill bounds.</returns>
    public static RectD LayoutMarkupPill(double canvasWidthDips, double pillWidthDips, double rowTopDips)
    {
        var width = Math.Max(MarkupPillHeightDips, double.IsFinite(pillWidthDips) ? pillWidthDips : 0);
        var x = (Math.Max(0, double.IsFinite(canvasWidthDips) ? canvasWidthDips : 0) - width) / 2;
        var y = rowTopDips + ((MarkupRowHeightDips - MarkupPillHeightDips) / 2);
        return new RectD(x, y, width, MarkupPillHeightDips);
    }

    /// <summary>Creates the Markup pill capsule from its bounds (corner radius = half the height).</summary>
    /// <param name="id">The capsule identifier (unique in the glass scene).</param>
    /// <param name="boundsDips">The pill bounds in canvas view DIPs (for example from <see cref="LayoutMarkupPill"/> or the measured XAML element).</param>
    /// <param name="isAccentFilled">Whether the capsule is drawn as solid accent with a glass rim.</param>
    /// <returns>The capsule.</returns>
    public static GlassCapsule CreateMarkupPill(int id, RectD boundsDips, bool isAccentFilled = false)
    {
        var bounds = boundsDips.Normalize();
        return new GlassCapsule(id, bounds, bounds.Height / 2, GlassCapsuleKind.MarkupPill, isAccentFilled);
    }

    /// <summary>
    /// How far (in DIPs) below the glass the overlay strip reaches, so the glass blur finds markup on both sides of the edge of
    /// the band or a capsule.
    /// </summary>
    public const double ToolbarStripBlurReachDips = 20;

    /// <summary>The largest vertical gap (in DIPs) between toolbar rows whose capsules still belong to the toolbar strip.</summary>
    private const double ToolbarStripRowGapDips = 16;

    /// <summary>
    /// Returns the height of the strip at the top of the canvas in which markup lies under the glass toolbar (the band with
    /// its fade, the capsules on it and on the rows directly below it such as the Markup pill). Markup in the strip is composited
    /// by the canvas under the glass (<see cref="CanvasOverlayLayer"/>) instead of by the overlay layer above it, so it is blurred
    /// like the page. Loupes and popovers are not part of the toolbar.
    /// </summary>
    /// <param name="scene">The glass scene of the next frame.</param>
    /// <returns>The height in canvas view DIPs, or 0 when the glass pass is disabled.</returns>
    public static double GetToolbarStripHeight(GlassScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!scene.Enabled)
        {
            return 0;
        }

        var bottom = scene.ToolbarBandHeightDips > 0 ? scene.ToolbarBandHeightDips + GlassScene.ToolbarBandFadeDips : 0;
        foreach (var capsule in scene.Capsules
            .Where(c => c.Kind is GlassCapsuleKind.Toolbar or GlassCapsuleKind.MarkupPill)
            .OrderBy(c => c.BoundsDips.Y))
        {
            if (capsule.BoundsDips.Bottom > bottom && capsule.BoundsDips.Y <= bottom + ToolbarStripRowGapDips)
            {
                bottom = capsule.BoundsDips.Bottom;
            }
        }

        return bottom > 0 ? bottom + ToolbarStripBlurReachDips : 0;
    }

    /// <summary>
    /// Returns the view-space bounds of a loupe lens: the bounding box of its circle mapped through
    /// <paramref name="documentToView"/>, or <see langword="null"/> when it is degenerate.
    /// </summary>
    /// <param name="loupe">The loupe item.</param>
    /// <param name="documentToView">The page's document → canvas view DIP transform.</param>
    /// <returns>The bounds, or <see langword="null"/>.</returns>
    public static RectD? GetLoupeBounds(LoupeItem loupe, Matrix2D documentToView)
    {
        ArgumentNullException.ThrowIfNull(loupe);
        var center = documentToView.Transform(loupe.Center);
        var ax = documentToView.Transform(new PointD(loupe.Center.X + loupe.Radius, loupe.Center.Y));
        var ay = documentToView.Transform(new PointD(loupe.Center.X, loupe.Center.Y + loupe.Radius));
        var ux = new PointD(ax.X - center.X, ax.Y - center.Y);
        var uy = new PointD(ay.X - center.X, ay.Y - center.Y);

        // Half extents of the mapped circle (an ellipse in general).
        var hx = Math.Sqrt((ux.X * ux.X) + (uy.X * uy.X));
        var hy = Math.Sqrt((ux.Y * ux.Y) + (uy.Y * uy.Y));
        if (!(hx > 0) || !(hy > 0) || !double.IsFinite(hx) || !double.IsFinite(hy))
        {
            return null;
        }

        return new RectD(center.X - hx, center.Y - hy, 2 * hx, 2 * hy);
    }

    /// <summary>Creates the glass capsule of a loupe lens (a circle: corner radius = half the shorter side).</summary>
    /// <param name="id">The capsule identifier.</param>
    /// <param name="loupe">The loupe item.</param>
    /// <param name="documentToView">The page's document → canvas view DIP transform.</param>
    /// <returns>The capsule, or <see langword="null"/> when the lens is degenerate.</returns>
    public static GlassCapsule? CreateLoupeCapsule(int id, LoupeItem loupe, Matrix2D documentToView)
        => GetLoupeBounds(loupe, documentToView) is { } bounds
            ? new GlassCapsule(id, bounds, Math.Min(bounds.Width, bounds.Height) / 2, GlassCapsuleKind.Loupe)
            : null;

    /// <summary>
    /// Creates the capsules of every loupe on a page that intersects <paramref name="viewportDips"/>, with stable,
    /// unique identifiers derived from the item ids (<see cref="GetLoupeCapsuleId"/>, probing on a collision).
    /// </summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="mapper">The page's coordinate mapper (document → canvas view DIPs).</param>
    /// <param name="viewportDips">The visible canvas area, or <see langword="null"/> to keep every loupe.</param>
    /// <param name="usedIds">Identifiers already taken in the scene (toolbar capsules, other pages); updated with the new ones.</param>
    /// <returns>The capsules, bottom to top in z-order.</returns>
    public static IReadOnlyList<GlassCapsule> CreateLoupeCapsules(OverlaySceneGraph graph, int pageIndex, IDocumentCoordinateMapper mapper, RectD? viewportDips = null, ISet<int>? usedIds = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(mapper);
        usedIds ??= new HashSet<int>();
        var result = new List<GlassCapsule>();
        foreach (var loupe in graph.GetItemsOnPage(pageIndex).OfType<LoupeItem>())
        {
            if (GetLoupeBounds(loupe, mapper.DocumentToScreen) is not { } bounds
                || (viewportDips is { } viewport && !viewport.IntersectsWith(bounds)))
            {
                continue;
            }

            var id = GetLoupeCapsuleId(loupe.Id);
            while (!usedIds.Add(id))
            {
                id = id == int.MaxValue ? LoupeCapsuleIdBase : id + 1;
            }

            result.Add(new GlassCapsule(id, bounds, Math.Min(bounds.Width, bounds.Height) / 2, GlassCapsuleKind.Loupe));
        }

        return result;
    }

    /// <summary>Returns the stable capsule identifier of a loupe item, in [<see cref="LoupeCapsuleIdBase"/>, 2^31).</summary>
    /// <param name="itemId">The loupe item id.</param>
    /// <returns>The identifier.</returns>
    public static int GetLoupeCapsuleId(Guid itemId)
    {
        Span<byte> bytes = stackalloc byte[16];
        itemId.TryWriteBytes(bytes);
        var hash = BitConverter.ToUInt32(bytes) ^ BitConverter.ToUInt32(bytes[4..]) ^ BitConverter.ToUInt32(bytes[8..]) ^ BitConverter.ToUInt32(bytes[12..]);
        return LoupeCapsuleIdBase | (int)(hash & (LoupeCapsuleIdBase - 1));
    }
}
