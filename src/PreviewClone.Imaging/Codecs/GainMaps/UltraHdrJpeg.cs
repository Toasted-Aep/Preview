using System.Xml.Linq;
using PreviewClone.Core.Color;

namespace PreviewClone.Imaging.Codecs.GainMaps;

/// <summary>The outcome of <see cref="UltraHdrJpeg.Read"/>.</summary>
/// <param name="GainMap">The decoded gain map, or <see langword="null"/>.</param>
/// <param name="Failure">Why a gain map that the file advertises could not be used, or <see langword="null"/>.</param>
internal sealed record UltraHdrReadResult(GainMapImage? GainMap, string? Failure)
{
    /// <summary>Gets the result for a file without any gain-map signalling.</summary>
    public static UltraHdrReadResult None { get; } = new(null, null);
}

/// <summary>
/// Reads and writes Ultra HDR / ISO 21496-1 JPEG gain maps: a primary JPEG whose APP2 MPF index (or Google container
/// directory) locates a secondary gain-map JPEG appended after it, with metadata in the ISO 21496-1 APP2 box (preferred)
/// and/or <c>hdrgm:</c> XMP.
/// </summary>
/// <remarks>
/// <para><see cref="GainMapImage.EncodedMap"/> is the complete secondary JPEG exactly as stored in the file, including
/// its own metadata segments, so saving re-muxes it byte for byte. <see cref="GainMapImage.EncodedMetadata"/> is the
/// ISO 21496-1 payload (after the identifier) when the file has one, otherwise the UTF-8 XMP packet that supplied the
/// metadata.</para>
/// <para>Malformed or inconsistent signalling never throws: <see cref="Read"/> reports a failure and the caller shows the
/// SDR base image.</para>
/// </remarks>
internal static class UltraHdrJpeg
{
    /// <summary>Extracts and decodes the gain map of an Ultra HDR JPEG.</summary>
    /// <param name="data">The complete file bytes.</param>
    /// <param name="wic">The WIC factory owner (decodes the gain-map plane).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The gain map, or a failure description, or <see cref="UltraHdrReadResult.None"/>.</returns>
    public static UltraHdrReadResult Read(byte[] data, WicFactory wic, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        var header = JpegSegments.ReadHeader(data);
        if (header.Count == 0)
        {
            return UltraHdrReadResult.None;
        }

        var primaryXmp = LoadXmp(data, header, out _);
        var primaryIso = JpegSegments.Find(data, header, JpegSegments.App2, JpegSegments.IsoIdentifier);
        var mpf = JpegSegments.Find(data, header, JpegSegments.App2, JpegSegments.MpfIdentifier);
        var advertised = primaryIso is not null || (primaryXmp is not null && HdrgmXmp.HasVersion(primaryXmp));
        var candidates = new List<byte[]>();
        if (mpf is { } m && MpfIndex.TryParse(JpegSegments.Body(data, m, JpegSegments.MpfIdentifier), out var entries))
        {
            var endianField = (long)m.PayloadOffset + JpegSegments.MpfIdentifier.Length;
            for (var i = 1; i < entries.Length; i++)
            {
                var start = endianField + entries[i].Offset;
                if (entries[i].Size >= 4 && start > m.End && start + entries[i].Size <= data.LongLength
                    && JpegSegments.StartsWithSoi(data.AsSpan((int)start, (int)entries[i].Size)))
                {
                    candidates.Add(data.AsSpan((int)start, (int)entries[i].Size).ToArray());
                }
            }
        }

        if (candidates.Count == 0 && primaryXmp is not null && HdrgmXmp.ReadContainerGainMapLength(primaryXmp) is { } length
            && length < data.LongLength && JpegSegments.StartsWithSoi(data.AsSpan((int)(data.LongLength - length))))
        {
            candidates.Add(data.AsSpan((int)(data.LongLength - length)).ToArray());
        }

        if (candidates.Count == 0)
        {
            return advertised || mpf is not null
                ? new UltraHdrReadResult(null, "The gain-map image could not be located (missing or malformed MPF index and container directory).")
                : UltraHdrReadResult.None;
        }

        string? lastError = null;
        foreach (var secondary in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var (metadata, encodedMetadata, error) = ReadMetadata(secondary, data, header, primaryXmp);
            if (metadata is null)
            {
                lastError = error;
                continue;
            }

            try
            {
                var map = GainMapJpegCodec.Decode(wic, secondary, ct);
                return new UltraHdrReadResult(new GainMapImage(map, metadata, secondary, encodedMetadata), null);
            }
            catch (InvalidDataException ex)
            {
                lastError = ex.Message;
            }
        }

        return new UltraHdrReadResult(null, lastError ?? "No valid gain-map metadata was found.");
    }

    /// <summary>
    /// Writes an Ultra HDR JPEG: <paramref name="baseJpeg"/> with primary XMP (<c>hdrgm:Version</c> and a container
    /// directory), an ISO 21496-1 version box and an MPF index, followed by the gain-map JPEG. The original gain-map JPEG
    /// is copied byte for byte when <see cref="GainMapImage.EncodedMap"/> carries metadata equal to
    /// <see cref="GainMapImage.Metadata"/>; a bare encoded map gets XMP and ISO segments inserted without re-encoding its
    /// scan; only a map without encoded bytes is encoded (JPEG, quality <see cref="GainMapJpegCodec.EncodeQuality"/>).
    /// </summary>
    /// <param name="baseJpeg">The encoded SDR base image. Existing XMP, MPF and ISO 21496-1 segments are replaced.</param>
    /// <param name="gainMap">The gain map.</param>
    /// <param name="wic">The WIC factory owner (only used when the map must be encoded).</param>
    /// <returns>The complete Ultra HDR file.</returns>
    /// <exception cref="InvalidDataException"><paramref name="baseJpeg"/> is not a complete JPEG stream.</exception>
    public static byte[] Write(ReadOnlySpan<byte> baseJpeg, GainMapImage gainMap, WicFactory wic)
    {
        ArgumentNullException.ThrowIfNull(gainMap);
        var secondary = BuildSecondary(gainMap, wic);
        var xmp = JpegSegments.Build(JpegSegments.App1, JpegSegments.XmpIdentifier, HdrgmXmp.BuildPrimary(secondary.Length));
        var iso = JpegSegments.Build(JpegSegments.App2, JpegSegments.IsoIdentifier, IsoGainMapMetadata.VersionOnlyPayload);
        var placeholder = MpfIndex.BuildSegment(0, 0, 0);
        var source = baseJpeg.ToArray();
        var primary = JpegSegments.Rebuild(source, [xmp, iso, placeholder], segment => IsGainMapSignalling(source, segment));

        var mpf = JpegSegments.Find(primary, JpegSegments.ReadHeader(primary), JpegSegments.App2, JpegSegments.MpfIdentifier)
            ?? throw new InvalidOperationException("The MPF segment was not written.");
        var endianField = mpf.PayloadOffset + JpegSegments.MpfIdentifier.Length;
        MpfIndex.BuildSegment((uint)primary.Length, (uint)secondary.Length, (uint)(primary.Length - endianField)).CopyTo(primary.AsSpan(mpf.Offset));

        var result = new byte[primary.Length + secondary.Length];
        primary.CopyTo(result, 0);
        secondary.CopyTo(result, primary.Length);
        return result;
    }

    private static byte[] BuildSecondary(GainMapImage gainMap, WicFactory wic)
    {
        if (gainMap.EncodedMap is { Length: > 0 } encoded && JpegSegments.StartsWithSoi(encoded))
        {
            var header = JpegSegments.ReadHeader(encoded);
            if (header.Count > 0 && header[^1].Marker == JpegSegments.Sos)
            {
                var (existing, _, _) = ReadMetadata(encoded, null, null, null);
                return existing is not null && existing.Equals(gainMap.Metadata) ? encoded : InjectMetadata(encoded, gainMap);
            }
        }

        return InjectMetadata(GainMapJpegCodec.Encode(wic, gainMap.Map), gainMap);
    }

    private static byte[] InjectMetadata(byte[] mapJpeg, GainMapImage gainMap)
    {
        var isoPayload = gainMap.EncodedMetadata is { Length: > 0 } stored
            && IsoGainMapMetadata.TryParse(stored, out var parsed) && gainMap.Metadata.Equals(parsed)
                ? stored
                : IsoGainMapMetadata.Encode(gainMap.Metadata);
        var xmp = JpegSegments.Build(JpegSegments.App1, JpegSegments.XmpIdentifier, HdrgmXmp.BuildSecondary(gainMap.Metadata));
        var iso = JpegSegments.Build(JpegSegments.App2, JpegSegments.IsoIdentifier, isoPayload);
        return JpegSegments.Rebuild(mapJpeg, [xmp, iso], segment => IsGainMapSignalling(mapJpeg, segment));
    }

    private static bool IsGainMapSignalling(ReadOnlySpan<byte> jpeg, JpegSegment segment)
        => JpegSegments.Is(jpeg, segment, JpegSegments.App1, JpegSegments.XmpIdentifier)
            || JpegSegments.Is(jpeg, segment, JpegSegments.App2, JpegSegments.MpfIdentifier)
            || JpegSegments.Is(jpeg, segment, JpegSegments.App2, JpegSegments.IsoIdentifier);

    /// <summary>
    /// Reads metadata: the ISO 21496-1 box of the gain-map image (or a full box in the primary), then the gain-map XMP,
    /// then the primary XMP.
    /// </summary>
    private static (GainMapMetadata? Metadata, byte[]? Encoded, string? Error) ReadMetadata(
        byte[] secondary, byte[]? primary, List<JpegSegment>? primaryHeader, XDocument? primaryXmp)
    {
        var header = JpegSegments.ReadHeader(secondary);
        string? error = null;
        if (TryIso(secondary, header, out var iso, out var isoBytes))
        {
            return (iso, isoBytes, null);
        }

        if (primary is not null && primaryHeader is not null && TryIso(primary, primaryHeader, out iso, out isoBytes))
        {
            return (iso, isoBytes, null);
        }

        if (LoadXmp(secondary, header, out var secondaryPacket) is { } secondaryXmp)
        {
            if (HdrgmXmp.TryParseMetadata(secondaryXmp, out var metadata, out error))
            {
                return (metadata, secondaryPacket, null);
            }
        }
        else if (secondaryPacket is not null)
        {
            error = "The gain-map XMP is not well-formed.";
        }

        if (primaryXmp is not null && primary is not null && primaryHeader is not null
            && HdrgmXmp.TryParseMetadata(primaryXmp, out var primaryMetadata, out var primaryError))
        {
            LoadXmp(primary, primaryHeader, out var primaryPacket);
            return (primaryMetadata, primaryPacket, null);
        }
        else if (primaryXmp is not null && error is null)
        {
            HdrgmXmp.TryParseMetadata(primaryXmp, out _, out error);
        }

        return (null, null, error ?? "No gain-map metadata was found.");
    }

    private static bool TryIso(byte[] jpeg, List<JpegSegment> header, out GainMapMetadata? metadata, out byte[]? payload)
    {
        foreach (var segment in header)
        {
            if (JpegSegments.Is(jpeg, segment, JpegSegments.App2, JpegSegments.IsoIdentifier))
            {
                var body = JpegSegments.Body(jpeg, segment, JpegSegments.IsoIdentifier);
                if (!IsoGainMapMetadata.IsVersionOnly(body) && IsoGainMapMetadata.TryParse(body, out metadata))
                {
                    payload = body.ToArray();
                    return true;
                }
            }
        }

        metadata = null;
        payload = null;
        return false;
    }

    private static XDocument? LoadXmp(byte[] jpeg, List<JpegSegment> header, out byte[]? packet)
    {
        packet = null;
        foreach (var segment in header)
        {
            if (JpegSegments.Is(jpeg, segment, JpegSegments.App1, JpegSegments.XmpIdentifier))
            {
                packet = JpegSegments.Body(jpeg, segment, JpegSegments.XmpIdentifier).ToArray();
                return HdrgmXmp.Load(packet);
            }
        }

        return null;
    }
}
