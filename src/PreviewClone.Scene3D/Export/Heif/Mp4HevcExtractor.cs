namespace PreviewClone.Scene3D.Export.Heif;

/// <summary>An encoded HEVC frame taken out of an MPEG-4 file.</summary>
/// <param name="Configuration">The sample entry's decoder configuration.</param>
/// <param name="Sample">The first sample (length-prefixed NAL units).</param>
/// <param name="Width">The sample entry width.</param>
/// <param name="Height">The sample entry height.</param>
internal sealed record HevcEncodedFrame(HevcDecoderConfiguration Configuration, byte[] Sample, int Width, int Height);

/// <summary>
/// Extracts the first video sample and its <c>hvcC</c> from an MPEG-4 file written by the Media Foundation sink writer (the
/// spatial photo path encodes each eye as a one-frame HEVC MP4, then moves the coded image into the HEIF).
/// </summary>
internal static class Mp4HevcExtractor
{
    /// <summary>Extracts the first HEVC sample.</summary>
    /// <param name="mp4">The file bytes.</param>
    /// <returns>The frame.</returns>
    /// <exception cref="InvalidDataException">The file has no HEVC video track or is malformed.</exception>
    public static HevcEncodedFrame Extract(byte[] mp4)
    {
        ArgumentNullException.ThrowIfNull(mp4);
        ReadOnlySpan<byte> data = mp4;
        var moov = IsoBmff.Find(data, 0, data.Length, "moov") ?? throw new InvalidDataException("The MP4 has no 'moov' box.");
        foreach (var trak in IsoBmff.ReadBoxes(data, moov.ContentOffset, moov.End).Where(b => b.Type == "trak"))
        {
            var mdia = IsoBmff.RequireChild(data, trak, "mdia");
            var hdlr = IsoBmff.RequireChild(data, mdia, "hdlr");
            if (IsoBmff.FourCC(data, hdlr.ContentOffset + 8) != "vide")
            {
                continue;
            }

            var stbl = IsoBmff.RequireChild(data, IsoBmff.RequireChild(data, mdia, "minf"), "stbl");
            var stsd = IsoBmff.RequireChild(data, stbl, "stsd");
            var entry = IsoBmff.ReadBoxes(data, stsd.ContentOffset + 8, stsd.End).FirstOrDefault();
            if (entry.Type is not ("hvc1" or "hev1"))
            {
                throw new InvalidDataException($"The video track is '{entry.Type}', not HEVC.");
            }

            // VisualSampleEntry: 6 reserved + 2 data_reference_index + 16 pre-defined/reserved, then width and height.
            var width = IsoBmff.U16(data, entry.ContentOffset + 24);
            var height = IsoBmff.U16(data, entry.ContentOffset + 26);
            var hvcc = IsoBmff.RequireChild(data, entry, "hvcC", skip: 78);
            var configuration = HevcDecoderConfiguration.Parse(data.Slice(hvcc.ContentOffset, hvcc.ContentLength));

            var stsz = IsoBmff.RequireChild(data, stbl, "stsz");
            var sampleSize = IsoBmff.U32(data, stsz.ContentOffset + 4);
            var sampleCount = IsoBmff.U32(data, stsz.ContentOffset + 8);
            if (sampleCount == 0)
            {
                throw new InvalidDataException("The video track has no samples.");
            }

            var size = sampleSize != 0 ? sampleSize : IsoBmff.U32(data, stsz.ContentOffset + 12);
            long offset;
            if (IsoBmff.FindChild(data, stbl, "stco") is { } stco)
            {
                offset = IsoBmff.U32(data, stco.ContentOffset + 8);
            }
            else
            {
                var co64 = IsoBmff.RequireChild(data, stbl, "co64");
                offset = (long)IsoBmff.U64(data, co64.ContentOffset + 8);
            }

            return new HevcEncodedFrame(configuration, IsoBmff.Slice(data, offset, size).ToArray(), width, height);
        }

        throw new InvalidDataException("The MP4 has no video track.");
    }
}
