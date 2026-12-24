using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Interaction;

/// <summary>
/// Computes where a signature chosen from the Sign menu lands on a page: centred on the click point, or on the centre of
/// the visible part of the page, at a default ink height relative to the page, kept inside the page.
/// </summary>
public static class SignaturePlacement
{
    /// <summary>The default ink height as a fraction of the page height.</summary>
    public const double DefaultHeightFraction = 0.06;

    /// <summary>The largest default width as a fraction of the page width.</summary>
    public const double MaxWidthFraction = 0.4;

    /// <summary>Returns the default placement rectangle of a signature on a page.</summary>
    /// <param name="signature">The signature.</param>
    /// <param name="pageBounds">The page (effective box) or image rectangle in document units.</param>
    /// <param name="visibleArea">The visible part of the page in document units, or <see langword="null"/> for the whole page.</param>
    /// <param name="clickPoint">The point the user clicked (document units), or <see langword="null"/> for the visible centre.</param>
    /// <returns>The rectangle (aspect ratio of the signature), inside <paramref name="pageBounds"/> whenever it fits.</returns>
    public static RectD GetDefaultRect(VectorSignature signature, RectD pageBounds, RectD? visibleArea = null, PointD? clickPoint = null)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var page = pageBounds.Normalize();
        if (page.IsEmpty)
        {
            throw new ArgumentException("The page bounds must not be empty.", nameof(pageBounds));
        }

        var visible = visibleArea is { } area && area.Normalize().IntersectsWith(page) ? area.Normalize().Intersect(page) : page;
        var aspect = signature.Bounds.Width / signature.Bounds.Height;
        var height = page.Height * DefaultHeightFraction;
        if (aspect > 0 && height * aspect > page.Width * MaxWidthFraction)
        {
            height = page.Width * MaxWidthFraction / aspect;
        }

        var center = clickPoint is { IsFinite: true } p ? p : visible.Center;
        var rect = Model.SignatureItem.RectAt(signature, center, Math.Max(height, 1e-3));
        return KeepInside(rect, page);
    }

    /// <summary>Moves a rectangle (without resizing) so that it lies inside <paramref name="bounds"/> where possible.</summary>
    /// <param name="rect">The rectangle.</param>
    /// <param name="bounds">The bounds.</param>
    /// <returns>The moved rectangle.</returns>
    public static RectD KeepInside(RectD rect, RectD bounds)
    {
        rect = rect.Normalize();
        bounds = bounds.Normalize();
        var x = rect.Width >= bounds.Width ? bounds.X + ((bounds.Width - rect.Width) / 2) : Math.Clamp(rect.X, bounds.X, bounds.Right - rect.Width);
        var y = rect.Height >= bounds.Height ? bounds.Y + ((bounds.Height - rect.Height) / 2) : Math.Clamp(rect.Y, bounds.Y, bounds.Bottom - rect.Height);
        return new RectD(x, y, rect.Width, rect.Height);
    }
}
