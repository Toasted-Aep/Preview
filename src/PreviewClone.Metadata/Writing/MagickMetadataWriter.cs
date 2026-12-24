using ImageMagick;

namespace PreviewClone.Metadata.Writing;

/// <summary>
/// Lossless metadata writer for PNG (which WIC cannot update) built on Magick.NET. The image is decoded and re-encoded
/// as PNG at its original bit depth, which is lossless; the result is decoded again and compared pixel for pixel with
/// the original before the file is replaced atomically.
/// </summary>
internal static class MagickMetadataWriter
{
    /// <summary>Returns whether the format is handled (only lossless PNG).</summary>
    public static bool Supports(MagickFormat format) => format is MagickFormat.Png or MagickFormat.Png8 or MagickFormat.Png24 or MagickFormat.Png32 or MagickFormat.Png48 or MagickFormat.Png64;

    /// <summary>Detects the Magick format of a file without decoding pixels.</summary>
    public static MagickFormat DetectFormat(string path)
    {
        try
        {
            var info = new MagickImageInfo(path);
            return info.Format;
        }
        catch (MagickException)
        {
            return MagickFormat.Unknown;
        }
    }

    /// <summary>Applies an edit to a PNG file.</summary>
    /// <param name="path">The PNG file.</param>
    /// <param name="edit">The change.</param>
    /// <param name="verify">Checks the candidate file; returns an error message, or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public static void Apply(string path, MetadataEdit edit, Func<string, string?> verify, CancellationToken ct)
    {
        using var image = new MagickImage(path);
        if (!Supports(image.Format))
        {
            throw new NotSupportedException($"Metadata cannot be written losslessly into {image.Format} files.");
        }

        var depth = image.Depth;
        ApplyExif(image, edit);
        ApplyXmp(image, edit);
        ApplyIptc(image, edit);
        ct.ThrowIfCancellationRequested();

        var temp = AtomicFile.CreateTempPath(path);
        try
        {
            image.Depth = depth;
            image.Settings.SetDefine(MagickFormat.Png, "preserve-colormap", "true");
            image.Write(temp, MagickFormat.Png);
            ct.ThrowIfCancellationRequested();

            using (var original = new MagickImage(path))
            using (var written = new MagickImage(temp))
            {
                if (original.Width != written.Width || original.Height != written.Height
                    || original.HasAlpha != written.HasAlpha
                    || original.Compare(written, ErrorMetric.Absolute) != 0)
                {
                    throw new InvalidOperationException($"Could not {edit.Description} without changing pixels; the file was left unchanged.");
                }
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

    private static void ApplyExif(MagickImage image, MetadataEdit edit)
    {
        var exif = image.GetExifProfile();
        switch (edit)
        {
            case RemoveLocationEdit when exif is not null:
                foreach (var value in exif.Values.ToList())
                {
                    if (value.Tag.ToString().StartsWith("GPS", StringComparison.Ordinal))
                    {
                        exif.RemoveValue(value.Tag);
                    }
                }

                image.SetProfile(exif);
                break;

            case SetKeywordsEdit when exif is not null:
                exif.RemoveValue(ExifTag.XPKeywords);
                image.SetProfile(exif);
                break;

            case SetAltTextEdit { UpdateExifDescription: true } alt:
                if (string.IsNullOrEmpty(alt.AltText))
                {
                    if (exif is not null)
                    {
                        exif.RemoveValue(ExifTag.ImageDescription);
                        image.SetProfile(exif);
                    }
                }
                else
                {
                    exif ??= new ExifProfile();
                    exif.SetValue(ExifTag.ImageDescription, alt.AltText);
                    image.SetProfile(exif);
                }

                break;
        }
    }

    private static void ApplyXmp(MagickImage image, MetadataEdit edit)
    {
        var existing = image.GetXmpProfile()?.ToByteArray();
        var updated = XmpEditor.Apply(existing, edit);
        if (updated is not null)
        {
            image.SetProfile(new XmpProfile(updated));
        }
    }

    private static void ApplyIptc(MagickImage image, MetadataEdit edit)
    {
        // PNG has no standard IPTC container: only an IPTC profile that already exists is kept in sync.
        if (edit is not SetKeywordsEdit keywords || image.GetIptcProfile() is not { } iptc)
        {
            return;
        }

        iptc.RemoveValue(IptcTag.Keyword);
        var data = new List<byte>(iptc.ToByteArray());
        foreach (var keyword in keywords.Keywords)
        {
            // Raw IIM dataset 2:25 (Keywords): tag marker, record, dataset, big-endian length, UTF-8 value.
            var bytes = System.Text.Encoding.UTF8.GetBytes(keyword);
            var length = Math.Min(bytes.Length, 0x7FFF);
            data.Add(0x1C);
            data.Add(2);
            data.Add(25);
            data.Add((byte)(length >> 8));
            data.Add((byte)length);
            data.AddRange(bytes.AsSpan(0, length).ToArray());
        }

        image.SetProfile(new IptcProfile(data.ToArray()));
    }
}
