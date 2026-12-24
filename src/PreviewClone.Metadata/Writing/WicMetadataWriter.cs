using System.Globalization;
using Microsoft.Extensions.Logging;
using SharpGen.Runtime;
using SharpGen.Runtime.Win32;
using Vortice.WIC;

namespace PreviewClone.Metadata.Writing;

/// <summary>
/// Writes EXIF / XMP / IPTC metadata into JPEG and TIFF files through the Windows Imaging Component without degrading
/// pixels:
/// <list type="number">
/// <item>In place with <c>IWICFastMetadataEncoder</c> (on a temporary copy) when the existing metadata padding allows.</item>
/// <item>Otherwise a re-encode that copies every decoded frame and its metadata blocks into a new container with the
/// updated metadata and fresh padding. For JPEG the new metadata segments are then spliced into the original byte
/// stream (<see cref="JpegSegmentSplicer"/>) so the entropy-coded data is never recompressed; for TIFF the pixels are
/// copied losslessly and verified after decoding.</item>
/// </list>
/// The original file is replaced atomically only after the result has been verified.
/// </summary>
internal sealed class WicMetadataWriter
{
    private const uint PaddingBytes = 4096;

    private readonly ILogger _logger;

    /// <summary>Initializes the writer.</summary>
    /// <param name="logger">The logger.</param>
    public WicMetadataWriter(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>Returns the metadata layout of a WIC container the writer supports, or <see langword="null"/>.</summary>
    public static WicMetadataLayout? GetLayout(Guid containerFormat)
    {
        if (containerFormat == ContainerFormatGuids.Jpeg)
        {
            return WicMetadataLayout.Jpeg;
        }

        if (containerFormat == ContainerFormatGuids.Tiff)
        {
            return WicMetadataLayout.Tiff;
        }

        return null;
    }

    /// <summary>Returns the WIC container format of a file, or <see langword="null"/> when WIC cannot decode it.</summary>
    public static Guid? TryGetContainerFormat(string path)
    {
        try
        {
            using var factory = new IWICImagingFactory();
            using var decoder = factory.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnDemand);
            return decoder.ContainerFormat;
        }
        catch (SharpGenException)
        {
            return null;
        }
    }

    /// <summary>Applies <paramref name="edit"/> to <paramref name="path"/>.</summary>
    /// <param name="path">The JPEG or TIFF file.</param>
    /// <param name="edit">The change.</param>
    /// <param name="verify">Checks a candidate file; returns an error message, or <see langword="null"/> when it is correct.</param>
    /// <param name="ct">Cancellation token.</param>
    public void Apply(string path, MetadataEdit edit, Func<string, string?> verify, CancellationToken ct)
    {
        using var factory = new IWICImagingFactory();
        WicMetadataLayout layout;
        using (var probe = factory.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnDemand))
        {
            layout = GetLayout(probe.ContainerFormat)
                ?? throw new NotSupportedException("The Windows Imaging Component cannot write metadata into this file format.");
        }

        ct.ThrowIfCancellationRequested();
        string? fastFailure = TryFastPath(factory, path, layout, edit, verify, ct);
        if (fastFailure is null)
        {
            return;
        }

        _logger.LogDebug("In-place metadata update of {Path} not possible ({Reason}); re-encoding losslessly.", path, fastFailure);
        ct.ThrowIfCancellationRequested();
        ReEncode(factory, path, layout, edit, verify, ct);
    }

    private string? TryFastPath(IWICImagingFactory factory, string path, WicMetadataLayout layout, MetadataEdit edit, Func<string, string?> verify, CancellationToken ct)
    {
        var temp = AtomicFile.CreateTempPath(path);
        var keepTemp = false;
        try
        {
            File.Copy(path, temp);
            using (var decoder = factory.CreateDecoderFromFileName(temp, FileAccess.ReadWrite, DecodeOptions.CacheOnDemand))
            {
                var frames = FramesToEdit(edit, decoder.FrameCount);
                for (uint i = 0; i < frames; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    using var frame = decoder.GetFrame(i);
                    using var encoder = factory.CreateFastMetadataEncoderFromFrameDecode(frame);
                    using var writer = encoder.MetadataQueryWriter;
                    var failure = ApplyEdit(factory, writer.NativePointer, layout, edit, isPrimaryFrame: i == 0, bestEffortIptc: false);
                    if (failure is not null)
                    {
                        return failure;
                    }

                    encoder.Commit();
                }
            }

            var problem = verify(temp);
            if (problem is not null)
            {
                return problem;
            }

            ct.ThrowIfCancellationRequested();
            AtomicFile.Replace(temp, path);
            keepTemp = true;
            return null;
        }
        catch (SharpGenException ex)
        {
            return string.Create(CultureInfo.InvariantCulture, $"WIC 0x{ex.ResultCode.Code:X8}");
        }
        finally
        {
            if (!keepTemp)
            {
                AtomicFile.TryDelete(temp);
            }
        }
    }

    private void ReEncode(IWICImagingFactory factory, string path, WicMetadataLayout layout, MetadataEdit edit, Func<string, string?> verify, CancellationToken ct)
    {
        byte[] encoded;
        try
        {
            encoded = EncodeCopy(factory, path, layout, edit, ct);
        }
        catch (SharpGenException ex)
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Could not {edit.Description}: the Windows Imaging Component failed with 0x{ex.ResultCode.Code:X8}."),
                ex);
        }

        if (layout.IsJpeg)
        {
            encoded = JpegSegmentSplicer.Splice(File.ReadAllBytes(path), encoded);
        }

        var temp = AtomicFile.CreateTempPath(path);
        try
        {
            File.WriteAllBytes(temp, encoded);
            ct.ThrowIfCancellationRequested();
            if (!layout.IsJpeg && !PixelsEqual(factory, path, temp))
            {
                throw new InvalidOperationException($"Could not {edit.Description} without changing pixels; the file was left unchanged.");
            }

            var problem = verify(temp);
            if (problem is not null)
            {
                throw new InvalidOperationException($"Could not {edit.Description}: {problem}");
            }

            AtomicFile.Replace(temp, path);
            temp = null;
        }
        finally
        {
            AtomicFile.TryDelete(temp);
        }
    }

    private byte[] EncodeCopy(IWICImagingFactory factory, string path, WicMetadataLayout layout, MetadataEdit edit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        using (var decoder = factory.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnLoad))
        using (var encoder = factory.CreateEncoder(decoder.ContainerFormat, output))
        {
            var frameCount = decoder.FrameCount;
            var editFrames = FramesToEdit(edit, frameCount);
            for (uint i = 0; i < frameCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var frame = decoder.GetFrame(i);
                using var frameEncode = encoder.CreateNewFrame(out var options);
                try
                {
                    frameEncode.Initialize(options).CheckError();
                }
                finally
                {
                    options?.Dispose();
                }

                var copied = WicNative.CopyMetadataBlocks(frame.NativePointer, frameEncode.NativePointer);
                if (copied < 0)
                {
                    throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The existing metadata could not be copied (0x{copied:X8})."));
                }

                using (var writer = frameEncode.MetadataQueryWriter)
                {
                    if (i < editFrames)
                    {
                        var failure = ApplyEdit(factory, writer.NativePointer, layout, edit, isPrimaryFrame: i == 0, bestEffortIptc: true);
                        if (failure is not null)
                        {
                            throw new InvalidOperationException($"Could not {edit.Description}: {failure}.");
                        }
                    }

                    AddPadding(writer.NativePointer, layout);
                }

                var size = frame.Size;
                frameEncode.SetSize((uint)size.Width, (uint)size.Height).CheckError();
                frame.GetResolution(out var dpiX, out var dpiY);
                if (dpiX > 0 && dpiY > 0)
                {
                    frameEncode.SetResolution(dpiX, dpiY);
                }

                var pixelFormat = frame.PixelFormat;
                frameEncode.SetPixelFormat(ref pixelFormat);
                CopyPalette(factory, frame, frameEncode);
                CopyColorContexts(factory, frame, frameEncode);
                frameEncode.WriteSource(frame).CheckError();
                frameEncode.Commit();
            }

            encoder.Commit();
        }

        return output.ToArray();
    }

    private static uint FramesToEdit(MetadataEdit edit, uint frameCount)
        => edit is RemoveLocationEdit ? frameCount : Math.Min(1u, frameCount);

    /// <summary>Applies the edit to a query writer. Returns a failure description, or <see langword="null"/>.</summary>
    private string? ApplyEdit(IWICImagingFactory factory, nint writer, WicMetadataLayout layout, MetadataEdit edit, bool isPrimaryFrame, bool bestEffortIptc)
    {
        using var values = new PropVariantBuilder();
        switch (edit)
        {
            case RemoveLocationEdit:
                if (!TryRemove(writer, layout.Gps, out var gpsFailure))
                {
                    return gpsFailure;
                }

                foreach (var name in XmpGpsProperties.Names)
                {
                    // A missing XMP block or property is fine; anything left behind is caught by verification.
                    TryRemove(writer, $"{layout.Xmp}/exif:{name}", out _);
                }

                return null;

            case SetKeywordsEdit keywords when isPrimaryFrame:
                TryRemove(writer, layout.XpKeywords, out _);
                if (!TryRemove(writer, $"{layout.Xmp}/dc:subject", out var subjectFailure))
                {
                    return subjectFailure;
                }

                if (keywords.Keywords.Count > 0)
                {
                    using var bag = factory.CreateQueryWriter(WicNative.MetadataFormatXmpBag, null);
                    for (var i = 0; i < keywords.Keywords.Count; i++)
                    {
                        var item = values.WideString(keywords.Keywords[i]);
                        var hrItem = WicNative.SetMetadataByName(bag.NativePointer, string.Create(CultureInfo.InvariantCulture, $"/{{ulong={i}}}"), ref item);
                        if (hrItem < 0)
                        {
                            return Describe("XMP keyword", hrItem);
                        }
                    }

                    var bagValue = PropVariantBuilder.Unknown(bag.NativePointer);
                    var hrBag = WicNative.SetMetadataByName(writer, $"{layout.Xmp}/dc:subject", ref bagValue);
                    if (hrBag < 0)
                    {
                        return Describe("XMP keywords", hrBag);
                    }
                }

                var iptcFailure = WriteIptcKeywords(writer, layout, keywords.Keywords, values);
                if (iptcFailure is not null)
                {
                    if (!bestEffortIptc)
                    {
                        return iptcFailure;
                    }

                    _logger.LogDebug("IPTC keywords were not written: {Reason}.", iptcFailure);
                }

                return null;

            case SetAltTextEdit alt when isPrimaryFrame:
            {
                var altFailure = WriteXmpLangAlt(factory, writer, AltTextQuery(layout), alt.AltText, "XMP alt text", values);
                if (altFailure is not null)
                {
                    return altFailure;
                }

                if (alt.UpdateDescription)
                {
                    var descriptionFailure = WriteXmpLangAlt(factory, writer, $"{layout.Xmp}/dc:description", alt.AltText, "XMP description", values);
                    if (descriptionFailure is not null)
                    {
                        return descriptionFailure;
                    }
                }

                if (alt.UpdateExifDescription)
                {
                    if (!TryRemove(writer, layout.ImageDescription, out var exifFailure))
                    {
                        return exifFailure;
                    }

                    if (!string.IsNullOrEmpty(alt.AltText))
                    {
                        var ascii = values.AnsiString(alt.AltText);
                        var hrExif = WicNative.SetMetadataByName(writer, layout.ImageDescription, ref ascii);
                        if (hrExif < 0)
                        {
                            return Describe("EXIF image description", hrExif);
                        }
                    }
                }

                return null;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// The WIC query of <c>Iptc4xmpCore:AltTextAccessibility</c>. The schema is named by its URI so the query does not depend
    /// on WIC knowing the <c>Iptc4xmpCore</c> prefix.
    /// </summary>
    private static string AltTextQuery(WicMetadataLayout layout)
        => $"{layout.Xmp}/{{wstr={XmpAltText.Namespace}}}:{XmpAltText.Property}";

    /// <summary>Replaces (or, for an empty value, removes) an XMP language alternative with a single <c>x-default</c> item.</summary>
    private static string? WriteXmpLangAlt(IWICImagingFactory factory, nint writer, string query, string? value, string what, PropVariantBuilder values)
    {
        if (!TryRemove(writer, query, out var removeFailure))
        {
            return removeFailure;
        }

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        using var altWriter = factory.CreateQueryWriter(WicNative.MetadataFormatXmpAlt, null);
        var text = values.WideString(value);
        var hrText = WicNative.SetMetadataByName(altWriter.NativePointer, "/x-default", ref text);
        if (hrText < 0)
        {
            return Describe(what, hrText);
        }

        var altValue = PropVariantBuilder.Unknown(altWriter.NativePointer);
        var hrAlt = WicNative.SetMetadataByName(writer, query, ref altValue);
        return hrAlt < 0 ? Describe(what, hrAlt) : null;
    }

    private static string? WriteIptcKeywords(nint writer, WicMetadataLayout layout, IReadOnlyList<string> keywords, PropVariantBuilder values)
    {
        var name = $"{layout.Iptc}/Keywords";
        if (keywords.Count == 0)
        {
            return TryRemove(writer, name, out var failure) ? null : failure;
        }

        var vector = values.AnsiStringVector(keywords);
        var hr = WicNative.SetMetadataByName(writer, name, ref vector);
        return hr < 0 ? Describe("IPTC keywords", hr) : null;
    }

    private static void AddPadding(nint writer, WicMetadataLayout layout)
    {
        foreach (var block in layout.PaddedBlocks)
        {
            var padding = PropVariantBuilder.UInt32(PaddingBytes);
            _ = WicNative.SetMetadataByName(writer, $"{block}/PaddingSchema:Padding", ref padding);
        }
    }

    private static bool TryRemove(nint writer, string name, out string? failure)
    {
        var hr = WicNative.RemoveMetadataByName(writer, name);
        if (hr >= 0 || hr == WicNative.PropertyNotFound)
        {
            failure = null;
            return true;
        }

        failure = Describe(name, hr);
        return false;
    }

    private static string Describe(string what, int hr) => string.Create(CultureInfo.InvariantCulture, $"{what} (WIC 0x{hr:X8})");

    private static void CopyPalette(IWICImagingFactory factory, IWICBitmapFrameDecode frame, IWICBitmapFrameEncode frameEncode)
    {
        var bits = PixelFormat.WICBitsPerPixel(factory, frame.PixelFormat);
        if (bits > 8)
        {
            return;
        }

        try
        {
            using var palette = factory.CreatePalette();
            frame.CopyPalette(palette);
            frameEncode.SetPalette(palette);
        }
        catch (SharpGenException)
        {
            // Gray and bilevel formats have no palette.
        }
    }

    private static void CopyColorContexts(IWICImagingFactory factory, IWICBitmapFrameDecode frame, IWICBitmapFrameEncode frameEncode)
    {
        IWICColorContext[] contexts;
        try
        {
            contexts = frame.TryGetColorContexts(factory) ?? [];
        }
        catch (SharpGenException)
        {
            return;
        }

        try
        {
            if (contexts.Length > 0)
            {
                frameEncode.SetColorContexts(contexts);
            }
        }
        catch (SharpGenException)
        {
            // The encoder may not store profiles for this pixel format; pixels are unaffected.
        }
        finally
        {
            foreach (var c in contexts)
            {
                c.Dispose();
            }
        }
    }

    /// <summary>Decodes both files with WIC and compares every frame in its native pixel format.</summary>
    internal static bool PixelsEqual(IWICImagingFactory factory, string a, string b)
    {
        using var da = factory.CreateDecoderFromFileName(a, FileAccess.Read, DecodeOptions.CacheOnDemand);
        using var db = factory.CreateDecoderFromFileName(b, FileAccess.Read, DecodeOptions.CacheOnDemand);
        if (da.FrameCount != db.FrameCount)
        {
            return false;
        }

        for (uint i = 0; i < da.FrameCount; i++)
        {
            using var fa = da.GetFrame(i);
            using var fb = db.GetFrame(i);
            if (fa.Size != fb.Size || fa.PixelFormat != fb.PixelFormat)
            {
                return false;
            }

            var bits = PixelFormat.WICBitsPerPixel(factory, fa.PixelFormat);
            var stride = (uint)(((fa.Size.Width * bits) + 7) / 8);
            var bytesA = new byte[stride * (uint)fa.Size.Height];
            var bytesB = new byte[bytesA.Length];
            fa.CopyPixels(stride, bytesA);
            fb.CopyPixels(stride, bytesB);
            if (!bytesA.AsSpan().SequenceEqual(bytesB))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>The metadata query paths of one container format.</summary>
/// <param name="IsJpeg">Whether the container is JPEG (metadata segments can be spliced).</param>
/// <param name="Ifd">The IFD0 block.</param>
/// <param name="Exif">The EXIF sub-IFD.</param>
/// <param name="Gps">The GPS sub-IFD.</param>
/// <param name="Xmp">The XMP block.</param>
/// <param name="Iptc">The IPTC block.</param>
internal sealed record WicMetadataLayout(bool IsJpeg, string Ifd, string Exif, string Gps, string Xmp, string Iptc)
{
    /// <summary>Gets the JPEG layout.</summary>
    public static WicMetadataLayout Jpeg { get; } = new(true, "/app1/ifd", "/app1/ifd/exif", "/app1/ifd/gps", "/xmp", "/app13/irb/8bimiptc/iptc");

    /// <summary>Gets the TIFF layout.</summary>
    public static WicMetadataLayout Tiff { get; } = new(false, "/ifd", "/ifd/exif", "/ifd/gps", "/ifd/xmp", "/ifd/iptc");

    /// <summary>Gets the EXIF ImageDescription (tag 270) path.</summary>
    public string ImageDescription => $"{Ifd}/{{ushort=270}}";

    /// <summary>Gets the Windows XPKeywords (tag 40094) path.</summary>
    public string XpKeywords => $"{Ifd}/{{ushort=40094}}";

    /// <summary>Gets the blocks that receive padding on re-encode so later edits can be made in place.</summary>
    public IReadOnlyList<string> PaddedBlocks => [Ifd, Exif, Xmp];
}
