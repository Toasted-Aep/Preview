using System.Buffers.Binary;
using System.Globalization;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs.GainMaps;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// Finds out what a picture file holds besides the frames that were decoded from it (<see cref="FileOnlyContent"/>): the decoders
/// return the finished picture and say nothing about the rest, and a save writes only what the document holds. Reads headers and
/// directories, never pixels; damaged files give what could be read of them and never an exception.
/// </summary>
internal static class FileContentInspector
{
    private const int MaxDirectories = 4096;

    private static ReadOnlySpan<byte> StartOfJpeg => [0xFF, 0xD8, 0xFF];

    /// <summary>Returns what the file holds and the decoded frames do not.</summary>
    /// <param name="data">The file.</param>
    /// <param name="formatId">Its format.</param>
    /// <param name="frameCount">The number of decoded frames.</param>
    /// <param name="hasDecodedGainMap">Whether the gain map of an HDR JPEG was decoded (a save writes it again).</param>
    /// <returns>The content that a save would lose.</returns>
    public static FileOnlyContent Inspect(ReadOnlySpan<byte> data, string formatId, int frameCount, bool hasDecodedGainMap) => formatId switch
    {
        WellKnownFormatIds.Psd => InspectPsd(data),
        WellKnownFormatIds.Tiff => InspectTiff(data, frameCount),
        WellKnownFormatIds.Jpeg => InspectJpeg(data, hasDecodedGainMap),
        WellKnownFormatIds.Png => InspectPng(data),
        WellKnownFormatIds.OpenExr => InspectExr(data),
        WellKnownFormatIds.Dds => InspectDds(data),
        WellKnownFormatIds.Jpeg2000 => InspectJpeg2000(data),
        WellKnownFormatIds.Ico => U16(data, 4, bigEndian: false) > frameCount ? FileOnlyContent.ExtraPictures : FileOnlyContent.None,
        _ => FileOnlyContent.None,
    };

    /// <summary>Returns the number of mip levels a DDS file stores for each of its pictures (at least 1).</summary>
    /// <param name="data">The file.</param>
    /// <returns>The count.</returns>
    public static int DdsMipLevels(ReadOnlySpan<byte> data)
    {
        const uint HasMipCount = 0x20000;
        return (U32(data, 8, bigEndian: false) & HasMipCount) != 0 ? (int)Math.Clamp(U32(data, 28, bigEndian: false), 1, 32) : 1;
    }

    // ---- Photoshop --------------------------------------------------------------------------------------------------------

    private static FileOnlyContent InspectPsd(ReadOnlySpan<byte> data)
    {
        var isBig = U16(data, 4) == 2; // PSB: some lengths have 8 bytes
        var found = U16(data, 22) == 32 ? FileOnlyContent.FinerValues : FileOnlyContent.None;
        var mode = U16(data, 24);
        int colors = U16(data, 12);
        switch (mode)
        {
            case 0 or 1 or 2:
                colors = 1;
                break;
            case 3:
                colors = 3;
                break;
            case 4 or 9: // CMYK, Lab
                colors = mode == 4 ? 4 : 3;
                found |= FileOnlyContent.PrintColors;
                break;
            case 8: // duotone: gray, with the inks in the colour data
                colors = 1;
                found |= FileOnlyContent.PrintColors;
                break;
            default: // multichannel: every channel is an ink
                found |= FileOnlyContent.PrintColors;
                break;
        }

        long at = 26;
        at += 4 + U32(data, at); // colour data
        at += 4 + U32(data, at); // image resources
        var section = Length(data, ref at, isBig);
        var end = Math.Min(data.Length, at + section);
        var hasTransparency = false;
        if (section > 0)
        {
            var infoLength = Length(data, ref at, isBig);
            var infoEnd = Math.Min(end, at + infoLength);
            found |= InspectLayers(data[..(int)infoEnd], at, isBig, bigEndian: true, ref hasTransparency);
            at = infoEnd;
            at += 4 + U32(data, at); // global layer mask
            found |= InspectBlocks(data[..(int)end], at, isBig, bigEndian: true, ref hasTransparency);
        }

        var extra = U16(data, 12) - colors - (hasTransparency ? 1 : 0);
        return extra > 0 ? found | FileOnlyContent.ExtraChannels : found;
    }

    /// <summary>Looks through additional layer information blocks: files with 16 or 32 bits keep their layers in one of them.</summary>
    private static FileOnlyContent InspectBlocks(ReadOnlySpan<byte> data, long at, bool isBig, bool bigEndian, ref bool hasTransparency)
    {
        const int MaxPadding = 3;
        var found = FileOnlyContent.None;
        var skipped = 0;
        while (at + 12 <= data.Length && skipped <= MaxPadding)
        {
            if (Key(data, at, bigEndian) is not ("8BIM" or "8B64"))
            {
                at++; // Blocks are padded, and not every writer agrees on how much.
                skipped++;
                continue;
            }

            skipped = 0;
            var key = Key(data, at + 4, bigEndian);
            at += 8;
            var hasLongLength = isBig && key is "LMsk" or "Lr16" or "Lr32" or "Layr" or "Mt16" or "Mt32" or "Mtrn" or "Alph" or "FMsk" or "lnk2" or "FEid" or "FXid" or "PxSD";
            var length = hasLongLength ? Length(data, ref at, isLong: true, bigEndian) : Length(data, ref at, isLong: false, bigEndian);
            if (key is "Layr" or "Lr16" or "Lr32")
            {
                found |= InspectLayers(data[..(int)Math.Min(data.Length, at + length)], at, isBig, bigEndian, ref hasTransparency);
            }
            else if (key is "Mtrn" or "Mt16" or "Mt32")
            {
                hasTransparency = true;
            }

            at += Math.Max(0, length);
        }

        return found;
    }

    /// <summary>
    /// Returns <see cref="FileOnlyContent.Layers"/> unless there is no layer, or a single one that is the whole picture (as the App
    /// writes it for pictures with transparency).
    /// </summary>
    private static FileOnlyContent InspectLayers(ReadOnlySpan<byte> data, long at, bool isBig, bool bigEndian, ref bool hasTransparency)
    {
        if (at + 2 > data.Length)
        {
            return FileOnlyContent.None;
        }

        var count = (short)U16(data, at, bigEndian);
        hasTransparency |= count < 0;
        if (count == 0)
        {
            return FileOnlyContent.None;
        }

        if (Math.Abs((int)count) > 1)
        {
            return FileOnlyContent.Layers;
        }

        at += 2;
        var (top, left, bottom, right) = (I32(data, at, bigEndian), I32(data, at + 4, bigEndian), I32(data, at + 8, bigEndian), I32(data, at + 12, bigEndian));
        int channels = U16(data, at + 16, bigEndian);
        at += 18;
        for (var i = 0; i < channels; i++, at += isBig ? 10 : 6)
        {
            if ((short)U16(data, at, bigEndian) < -1)
            {
                return FileOnlyContent.Layers; // a mask
            }
        }

        // In a TIFF file the size of the canvas is not at hand here: a layer that starts at the corner counts as fitting.
        var isPsd = data.Length > 26 && data[..4].SequenceEqual("8BPS"u8);
        var fits = isPsd ? top >= 0 && left >= 0 && bottom <= U32(data, 14) && right <= U32(data, 18) : top >= 0 && left >= 0;
        const int HiddenFlag = 2;
        if (!fits || Key(data, at + 4, bigEndian) != "norm" || Byte(data, at + 8) != 255 || (Byte(data, at + 10) & HiddenFlag) != 0)
        {
            return FileOnlyContent.Layers;
        }

        at += 12;
        var end = Math.Min(data.Length, at + 4 + U32(data, at, bigEndian));
        at += 4;
        at += 4 + U32(data, at, bigEndian); // mask data
        at += 4 + U32(data, at, bigEndian); // blending ranges
        at += (Byte(data, at) + 4) / 4 * 4; // name, padded to four bytes with its length
        while (at + 12 <= end)
        {
            // What describes the layer in the list only; every other block is a text, an effect, a vector or an adjustment.
            if (Key(data, at + 4, bigEndian) is not ("luni" or "lyid" or "lnsr" or "clbl" or "infx" or "knko" or "lspf" or "lclr" or "shmd" or "fxrp" or "lyvr" or "tsly" or "lmgm" or "vmgm" or "cinf"))
            {
                return FileOnlyContent.Layers;
            }

            at += 12 + (((long)U32(data, at + 8, bigEndian) + 1) / 2 * 2);
        }

        return FileOnlyContent.None;
    }

    // ---- TIFF ------------------------------------------------------------------------------------------------------------

    private static FileOnlyContent InspectTiff(ReadOnlySpan<byte> data, int frameCount)
    {
        var bigEndian = Byte(data, 0) == 'M';
        var isBig = U16(data, 2, bigEndian) == 43;
        var found = FileOnlyContent.None;
        var seen = new HashSet<long>();
        var next = isBig ? (long)U64(data, 8, bigEndian) : U32(data, 4, bigEndian);
        while (next > 0 && next < data.Length && seen.Count < MaxDirectories && seen.Add(next))
        {
            found |= InspectTiffDirectory(data, next, bigEndian, isBig, frameCount, out next);
        }

        // Thumbnails, smaller versions and mask pages are not shown as pages.
        return seen.Count > frameCount ? found | FileOnlyContent.ExtraPictures : found;
    }

    /// <summary>Returns whether the first page of a TIFF file has 16-bit floating-point samples.</summary>
    /// <param name="data">The file.</param>
    /// <returns>Whether it has.</returns>
    public static bool IsHalfFloatTiff(ReadOnlySpan<byte> data)
    {
        const int BitsPerSample = 258, SampleFormat = 339, FloatingPoint = 3;
        var bigEndian = Byte(data, 0) == 'M';
        var isBig = U16(data, 2, bigEndian) == 43;
        var directory = isBig ? (long)U64(data, 8, bigEndian) : U32(data, 4, bigEndian);
        return directory > 0 && directory < data.Length
            && FirstShort(data, directory, BitsPerSample, bigEndian, isBig) == 16
            && FirstShort(data, directory, SampleFormat, bigEndian, isBig) == FloatingPoint;
    }

    /// <summary>Returns the first value of a tag that holds 16-bit numbers, or 0.</summary>
    private static int FirstShort(ReadOnlySpan<byte> data, long directory, int tag, bool bigEndian, bool isBig)
    {
        var (header, size, inline) = isBig ? (8, 20, 8) : (2, 12, 4);
        var count = Math.Clamp(isBig ? (long)U64(data, directory, bigEndian) : U16(data, directory, bigEndian), 0, (data.Length - directory) / size);
        for (var entry = directory + header; count > 0; count--, entry += size)
        {
            if (U16(data, entry, bigEndian) == tag)
            {
                var values = isBig ? U64(data, entry + 4, bigEndian) : U32(data, entry + 4, bigEndian);
                var at = entry + (isBig ? 12 : 8);
                return U16(data, values * 2 <= (ulong)inline ? at : isBig ? (long)U64(data, at, bigEndian) : U32(data, at, bigEndian), bigEndian);
            }
        }

        return 0;
    }

    private static FileOnlyContent InspectTiffDirectory(ReadOnlySpan<byte> data, long directory, bool bigEndian, bool isBig, int frameCount, out long next)
    {
        const int Photometric = 262, Description = 270, SamplesPerPixel = 277, SubDirectories = 330, NumberOfInks = 334, ExtraSamples = 338,
            ModelPixelScale = 33550, MetaMorphPlanes = 33629, ModelTiePoint = 33922, ModelTransformation = 34264, GeoKeys = 34735, PhotoshopLayers = 37724;
        var found = FileOnlyContent.None;
        var count = isBig ? (long)U64(data, directory, bigEndian) : U16(data, directory, bigEndian);
        var (header, size) = isBig ? (8, 20) : (2, 12);
        count = Math.Clamp(count, 0, (data.Length - directory) / size);
        long photometric = -1, samples = 1, inks = 4, extras = 0, firstExtra = 0;
        for (var i = 0L; i < count; i++)
        {
            var entry = directory + header + (i * size);
            int tag = U16(data, entry, bigEndian);
            var values = isBig ? (long)U64(data, entry + 4, bigEndian) : U32(data, entry + 4, bigEndian);
            var length = values is > 0 and < int.MaxValue ? values * SizeOf(U16(data, entry + 2, bigEndian)) : 0;
            var at = entry + (isBig ? 12 : 8);
            if (length > (isBig ? 8 : 4))
            {
                at = isBig ? (long)U64(data, at, bigEndian) : U32(data, at, bigEndian);
            }

            if (at < 0 || at >= data.Length)
            {
                continue;
            }

            var value = data.Slice((int)at, (int)Math.Min(length, data.Length - at));
            long number = SizeOf(U16(data, entry + 2, bigEndian)) == 4 ? U32(data, at, bigEndian) : U16(data, at, bigEndian);
            switch (tag)
            {
                case Photometric:
                    photometric = number;
                    break;
                case SamplesPerPixel:
                    samples = number;
                    break;
                case NumberOfInks:
                    inks = number;
                    break;
                case ExtraSamples:
                    (extras, firstExtra) = (values, number);
                    break;
                case SubDirectories when values > 0 && number > 0:
                    found |= FileOnlyContent.ExtraPictures;
                    break;
                case Description when ImageJPictures(value) > frameCount:
                case MetaMorphPlanes when values > frameCount:
                    found |= FileOnlyContent.ExtraPictures; // Scientific stacks: one directory for all pictures.
                    break;
                case GeoKeys or ModelPixelScale or ModelTiePoint or ModelTransformation:
                    found |= FileOnlyContent.MapPosition;
                    break;
                case PhotoshopLayers when value.StartsWith("Adobe Photoshop Document Data Block\0"u8):
                    var ignored = false;
                    // In the byte order of the program that wrote it, which need not be the one of the file.
                    found |= InspectBlocks(value, 36, isBig: false, bigEndian: value[36..].StartsWith("8BIM"u8), ref ignored);
                    break;
            }
        }

        var isGray = photometric is 0 or 1;
        if (photometric is 5 or 8 or 9 or 10)
        {
            found |= FileOnlyContent.PrintColors; // inks, Lab
        }

        // One extra channel is read as transparency and written again; WIC leaves an unnamed one of a gray picture out.
        extras = Math.Max(extras, samples - photometric switch { 0 or 1 or 3 or 4 => 1, 5 => inks, _ => 3 });
        var kept = extras > 0 && (!isGray || firstExtra is 1 or 2) ? 1 : 0;
        if (photometric >= 0 && extras > kept)
        {
            found |= FileOnlyContent.ExtraChannels;
        }

        var link = directory + header + (count * size);
        next = isBig ? (long)U64(data, link, bigEndian) : U32(data, link, bigEndian);
        return found;
    }

    /// <summary>Returns the number of pictures ImageJ notes in the description of a stack with one directory, or 0.</summary>
    private static int ImageJPictures(ReadOnlySpan<byte> description)
    {
        if (!description.StartsWith("ImageJ="u8) || description.IndexOf("\nimages="u8) is var at && at < 0)
        {
            return 0;
        }

        var number = description[(at + 8)..];
        var end = number.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        return int.TryParse(end < 0 ? number : number[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var pictures) ? pictures : 0;
    }

    private static int SizeOf(ushort type) => type switch { 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, 5 or 10 or 12 or 16 or 17 or 18 => 8, _ => 1 };

    // ---- JPEG ------------------------------------------------------------------------------------------------------------

    private static FileOnlyContent InspectJpeg(ReadOnlySpan<byte> data, bool hasDecodedGainMap)
    {
        var found = JpegSegments.ReadComponentCount(data) == 4 ? FileOnlyContent.PrintColors : FileOnlyContent.None;
        var header = JpegSegments.ReadHeader(data);
        var end = EndOfJpeg(data, 0);
        if (end < 0)
        {
            return found;
        }

        // Pictures listed in the Multi-Picture directory: other views, a gain map, or previews that cameras add for their own
        // screen. Those are made from the picture and would be out of date after an edit.
        const uint TypeMask = 0xFFFFFF;
        const uint PreviewClass = 0x01;
        var pictures = 0;
        if (JpegSegments.Find(data, header, JpegSegments.App2, JpegSegments.MpfIdentifier) is { } mpf
            && MpfIndex.TryParse(JpegSegments.Body(data, mpf, JpegSegments.MpfIdentifier), out var entries))
        {
            var origin = (long)mpf.PayloadOffset + JpegSegments.MpfIdentifier.Length;
            foreach (var entry in entries.Where(e => e.Offset != 0))
            {
                var start = origin + entry.Offset;
                if (start + 4 > data.Length || !JpegSegments.StartsWithSoi(data[(int)start..]))
                {
                    continue;
                }

                end = (int)Math.Max(end, Math.Min(data.Length, start + entry.Size));
                pictures += (entry.Attribute & TypeMask) >> 16 == PreviewClass ? 0 : 1;
            }
        }

        // What follows is a video (motion photo), or further pictures of a phone. Old cameras put a preview there without saying
        // so; that is told apart by the directory that phones write.
        var rest = data[end..];
        if (FindVideo(rest) is >= 0 and var video)
        {
            found |= FileOnlyContent.Video;
            rest = rest[..video];
        }

        if (rest.Length > 0 && (rest.IndexOf("SEFT"u8) >= 0 || data[..end].IndexOf("Container:Directory"u8) >= 0))
        {
            for (var at = rest.IndexOf(StartOfJpeg); at >= 0;)
            {
                pictures++;
                var stop = EndOfJpeg(rest, at);
                var following = stop < 0 ? -1 : rest[stop..].IndexOf(StartOfJpeg);
                at = following < 0 ? -1 : stop + following;
            }
        }

        return pictures > (hasDecodedGainMap ? 1 : 0) ? found | FileOnlyContent.ExtraPictures : found;
    }

    /// <summary>Returns the position behind the end marker of the JPEG that starts at <paramref name="start"/>, or -1.</summary>
    private static int EndOfJpeg(ReadOnlySpan<byte> data, int start)
    {
        var at = start + 2;
        var isInScan = false;
        while (at + 2 <= data.Length)
        {
            if (isInScan)
            {
                var skip = data[at..].IndexOf((byte)0xFF);
                if (skip < 0 || at + skip + 2 > data.Length)
                {
                    return -1;
                }

                at += skip;
            }
            else if (data[at] != 0xFF)
            {
                return -1;
            }

            var marker = data[at + 1];
            if (marker == 0xD9)
            {
                return at + 2;
            }

            if (marker is 0x00 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                at += 2;
                continue;
            }

            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            isInScan = marker == JpegSegments.Sos;
            at += 2 + Math.Max(2, (int)U16(data, at + 2));
        }

        return -1;
    }

    /// <summary>Returns where an MP4 or QuickTime video starts, or -1.</summary>
    private static int FindVideo(ReadOnlySpan<byte> data)
    {
        for (var from = 0; data[from..].IndexOf("ftyp"u8) is >= 0 and var found; from += found + 4)
        {
            var box = from + found - 4;
            if (box >= 0 && U32(data, box) is >= 8 and <= 256 && data.Length >= box + 12 && data.Slice(box + 8, 4).IndexOfAnyExceptInRange((byte)' ', (byte)'~') < 0)
            {
                return box;
            }
        }

        return -1;
    }

    // ---- PNG, OpenEXR, DDS, JPEG 2000 -------------------------------------------------------------------------------------

    private static FileOnlyContent InspectPng(ReadOnlySpan<byte> data)
    {
        var found = FileOnlyContent.None;
        for (var at = 8L; at + 12 <= data.Length; at += 12 + U32(data, at))
        {
            switch (Key(data, at + 4, bigEndian: true))
            {
                case "acTL" when U32(data, at + 8) > 1:
                    found |= FileOnlyContent.Animation;
                    break;
                case "mkBF" or "mkTS" or "mkBT": // Adobe Fireworks keeps its layers in chunks of its own.
                    found |= FileOnlyContent.Layers;
                    break;
                case "IEND":
                    return found;
            }
        }

        return found;
    }

    private static FileOnlyContent InspectExr(ReadOnlySpan<byte> data)
    {
        const uint DeepData = 0x800, MultiPart = 0x1000;
        const uint FloatSamples = 2;
        var found = (U32(data, 4, bigEndian: false) & (DeepData | MultiPart)) != 0 ? FileOnlyContent.ExtraPictures : FileOnlyContent.None;
        var at = 8;
        while (at < data.Length && data[at] != 0)
        {
            var name = Text(data, ref at);
            _ = Text(data, ref at);
            var size = U32(data, at, bigEndian: false);
            at += 4;
            if (size > data.Length - at)
            {
                break;
            }

            if (name == "channels")
            {
                var list = data.Slice(at, (int)size);
                for (var c = 0; c < list.Length && list[c] != 0; c += 16)
                {
                    var channel = Text(list, ref c);
                    if (channel is not ("R" or "G" or "B" or "A" or "Y" or "RY" or "BY"))
                    {
                        found |= FileOnlyContent.ExtraChannels;
                    }
                    else if (U32(list, c, bigEndian: false) == FloatSamples)
                    {
                        found |= FileOnlyContent.FinerValues; // The decoder and the encoder work with 16-bit floating point.
                    }
                }
            }

            at += (int)size;
        }

        return found;
    }

    private static FileOnlyContent InspectDds(ReadOnlySpan<byte> data)
    {
        const uint CubeMap = 0x200, Volume = 0x200000;
        var capabilities = U32(data, 112, bigEndian: false);
        var hasExtendedHeader = data.Length > 148 && data.Slice(84, 4).SequenceEqual("DX10"u8);
        return (capabilities & CubeMap) != 0
            || ((capabilities & Volume) != 0 && U32(data, 24, bigEndian: false) > 1)
            || (hasExtendedHeader && (U32(data, 140, bigEndian: false) > 1 || (U32(data, 136, bigEndian: false) & 0x4) != 0))
                ? FileOnlyContent.ExtraPictures
                : FileOnlyContent.None;
    }

    private static FileOnlyContent InspectJpeg2000(ReadOnlySpan<byte> data)
    {
        if (U16(data, 0) == 0xFF4F)
        {
            return InspectCodestream(data);
        }

        var found = FileOnlyContent.None;
        var pictures = 0;
        for (var at = 0L; at + 8 <= data.Length;)
        {
            var size = (long)U32(data, at);
            var header = 8;
            if (size == 1)
            {
                (size, header) = ((long)Math.Min(U64(data, at + 8, bigEndian: true), long.MaxValue / 2), 16);
            }
            else if (size == 0)
            {
                size = data.Length - at;
            }

            if (size < header)
            {
                break;
            }

            var body = data.Slice((int)Math.Min(data.Length, at + header), (int)Math.Clamp(size - header, 0, Math.Max(0, data.Length - at - header)));
            switch (Key(data, at + 4, bigEndian: true))
            {
                case "jp2c":
                    pictures++;
                    found |= InspectCodestream(body);
                    break;
                case "jp2h" when body.IndexOf("colr\x01"u8) is >= 0 and var color && U32(body, color + 7) == 12:
                    found |= FileOnlyContent.PrintColors;
                    break;
            }

            at += size;
        }

        return pictures > 1 ? found | FileOnlyContent.ExtraPictures : found;
    }

    /// <summary>More than four components cannot all be colours and transparency.</summary>
    private static FileOnlyContent InspectCodestream(ReadOnlySpan<byte> data)
        => U16(data, 2) == 0xFF51 && U16(data, 40) > 4 ? FileOnlyContent.ExtraChannels : FileOnlyContent.None;

    // ---- Bytes -----------------------------------------------------------------------------------------------------------
    // Everything outside the data reads as 0.

    private static byte Byte(ReadOnlySpan<byte> data, long at) => at >= 0 && at < data.Length ? data[(int)at] : (byte)0;

    private static ushort U16(ReadOnlySpan<byte> data, long at, bool bigEndian = true)
        => at < 0 || at + 2 > data.Length ? (ushort)0
            : bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data[(int)at..]) : BinaryPrimitives.ReadUInt16LittleEndian(data[(int)at..]);

    private static uint U32(ReadOnlySpan<byte> data, long at, bool bigEndian = true)
        => at < 0 || at + 4 > data.Length ? 0
            : bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[(int)at..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[(int)at..]);

    private static int I32(ReadOnlySpan<byte> data, long at, bool bigEndian) => unchecked((int)U32(data, at, bigEndian));

    private static ulong U64(ReadOnlySpan<byte> data, long at, bool bigEndian)
        => at < 0 || at + 8 > data.Length ? 0
            : bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(data[(int)at..]) : BinaryPrimitives.ReadUInt64LittleEndian(data[(int)at..]);

    /// <summary>Reads a length of four or eight bytes, limited to the data that is there, and moves behind it.</summary>
    private static long Length(ReadOnlySpan<byte> data, ref long at, bool isLong, bool bigEndian = true)
    {
        var length = isLong ? U64(data, at, bigEndian) : U32(data, at, bigEndian);
        at += isLong ? 8 : 4;
        return (long)Math.Min(length, (ulong)Math.Max(0, data.Length - at));
    }

    /// <summary>Reads a four-letter code; little-endian files store it backwards.</summary>
    private static string Key(ReadOnlySpan<byte> data, long at, bool bigEndian)
    {
        Span<char> key = stackalloc char[4];
        for (var i = 0; i < 4; i++)
        {
            key[i] = (char)Byte(data, at + (bigEndian ? i : 3 - i));
        }

        return new string(key);
    }

    private static string Text(ReadOnlySpan<byte> data, ref int at)
    {
        var rest = at < data.Length ? data[at..] : [];
        var length = rest.IndexOf((byte)0);
        length = length < 0 ? rest.Length : length;
        at += length + 1;
        return System.Text.Encoding.ASCII.GetString(rest[..length]);
    }
}
