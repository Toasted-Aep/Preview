namespace PreviewClone.Core.Abstractions.Export;

/// <summary>How a save or export target keeps the HDR content of an image (shown next to the format in the Export sheet).</summary>
public enum ExportHdrSupport
{
    /// <summary>The source has no HDR content (or is not an image), so there is nothing to preserve.</summary>
    NotApplicable,

    /// <summary>
    /// The SDR base image is written together with the document's gain map (Ultra HDR JPEG). HDR displays still show the
    /// HDR rendition; the map's original encoded bytes are re-muxed losslessly when they are still valid.
    /// </summary>
    GainMap,

    /// <summary>
    /// The HDR rendition is written as floating-point pixels (OpenEXR, Radiance HDR, or TIFF / JPEG XR at 16 bits or
    /// more): gain-map images are baked at their full headroom, float images keep their extended range.
    /// </summary>
    FloatPixels,

    /// <summary>The target cannot store HDR: the SDR rendition is written and highlights above SDR white are lost.</summary>
    SdrOnly,
}

/// <summary>Helpers for <see cref="ExportHdrSupport"/>.</summary>
public static class ExportHdrSupportExtensions
{
    /// <summary>Returns whether the target keeps the image's HDR content (gain map or float pixels).</summary>
    /// <param name="support">The resolved support.</param>
    /// <returns><see langword="true"/> for <see cref="ExportHdrSupport.GainMap"/> and <see cref="ExportHdrSupport.FloatPixels"/>.</returns>
    public static bool PreservesHdr(this ExportHdrSupport support) => support is ExportHdrSupport.GainMap or ExportHdrSupport.FloatPixels;

    /// <summary>Returns whether HDR content is lost by the target (the Export sheet shows a warning).</summary>
    /// <param name="support">The resolved support.</param>
    /// <returns><see langword="true"/> for <see cref="ExportHdrSupport.SdrOnly"/>.</returns>
    public static bool LosesHdr(this ExportHdrSupport support) => support == ExportHdrSupport.SdrOnly;
}
