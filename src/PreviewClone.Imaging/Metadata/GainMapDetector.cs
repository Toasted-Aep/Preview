namespace PreviewClone.Imaging.Metadata;

/// <summary>
/// Detects HDR gain maps (ISO 21496-1, Google Ultra HDR / Adobe <c>hdrgm</c> XMP, Apple HDR gain map auxiliary images)
/// cheaply from the file bytes. JPEG gain maps are then decoded by <see cref="Codecs.GainMaps.UltraHdrJpeg"/>; the others
/// are reported and the SDR base image is shown.
/// </summary>
internal static class GainMapDetector
{
    private static readonly byte[][] Signatures =
    [
        "hdrgm:Version"u8.ToArray(),
        "http://ns.adobe.com/hdr-gain-map/"u8.ToArray(),
        "urn:iso:std:iso:ts:21496"u8.ToArray(),
        "urn:com:apple:photo:2020:aux:hdrgainmap"u8.ToArray(),
        "HDRGainMap"u8.ToArray(),
    ];

    /// <summary>Returns <see langword="true"/> when the file carries a known gain-map signature.</summary>
    /// <param name="data">The file bytes.</param>
    /// <returns>Whether a gain map is present.</returns>
    public static bool ContainsGainMap(ReadOnlySpan<byte> data)
    {
        foreach (var signature in Signatures)
        {
            if (data.IndexOf(signature) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
