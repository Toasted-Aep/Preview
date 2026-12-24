using PreviewClone.Core.Color;
using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Overlay.Geometry;

/// <summary>
/// The dark-aware text highlight used while a PDF page is shown in Dark Appearance (M2-DESIGN §3, SPEC §4). A multiply
/// highlight would vanish on the dark paper floor (#1E1E1E), so the highlight becomes a muted, mid-lightness tint of the
/// same hue, screen-blended at reduced opacity:
/// <list type="bullet">
/// <item><description>Fill: the highlight colour in OKLCH with its hue kept, chroma × <see cref="ChromaScale"/> and lightness set to
/// <see cref="FillLightness"/>, then gamut-fitted to sRGB (opaque).</description></item>
/// <item><description>Opacity: the item's opacity × <see cref="FillOpacity"/>.</description></item>
/// <item><description>Blend: <see cref="OverlayBlendHint.Screen"/>.</description></item>
/// </list>
/// On the default dark paper the default yellow highlight yields a muted olive band of about 0.4 sRGB while the
/// #EDEDED ink stays near white, a text/band contrast of roughly 5:1. Source-over at the same opacity (the presenter
/// fallback) gives a similar band and keeps the ink above 0.75, so the text stays legible either way.
/// </summary>
public static class DarkAwareHighlight
{
    /// <summary>The OKLab lightness of the dark-aware fill.</summary>
    public const double FillLightness = 0.62;

    /// <summary>The factor applied to the highlight colour's OKLCH chroma (less saturated on dark paper).</summary>
    public const double ChromaScale = 0.6;

    /// <summary>The opacity factor applied on top of the item's own opacity.</summary>
    public const double FillOpacity = 0.55;

    /// <summary>The blend the presenter should use for dark-aware highlight primitives.</summary>
    public const OverlayBlendHint Blend = OverlayBlendHint.Screen;

    /// <summary>Returns the dark-aware fill for a highlight colour (hue kept, chroma scaled, lightness fixed, opaque).</summary>
    /// <param name="highlight">The highlight colour picked by the user (its alpha is ignored).</param>
    /// <returns>The opaque fill colour.</returns>
    public static ColorRgba MapFill(ColorRgba highlight)
    {
        var lch = ColorSpaces.ToOkLch(ColorSpaces.SrgbToOkLab(highlight.WithAlpha(255)));
        var mapped = ColorSpaces.FitChromaToSrgbGamut(new OkLch(FillLightness, lch.C * ChromaScale, lch.H));
        return ColorSpaces.OkLabToSrgb(ColorSpaces.ToOkLab(mapped));
    }
}
