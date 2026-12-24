using System.Globalization;
using System.Security;
using System.Text;

namespace PreviewClone.Scene3D.Export.Heif;

/// <summary>
/// The stereo camera description written as XMP into a spatial HEIC (namespace <see cref="Namespace"/>, prefix
/// <c>previewClone</c>). Lengths are in metres unless the name says otherwise; focal lengths and principal points are in
/// pixels of the stored images; the principal points differ between the eyes because the frusta are off-axis.
/// </summary>
/// <param name="ImageWidth">The width of each eye image.</param>
/// <param name="ImageHeight">The height of each eye image.</param>
/// <param name="BaselineMeters">The eye separation (inter-pupillary distance).</param>
/// <param name="ConvergenceDistanceMeters">The zero-parallax distance.</param>
/// <param name="HorizontalFovDegrees">The horizontal field of view of each eye.</param>
/// <param name="VerticalFovDegrees">The vertical field of view of each eye.</param>
/// <param name="FocalLengthPixels">The focal length in pixels (square pixels: fx = fy).</param>
/// <param name="LeftPrincipalPointX">The left eye's principal point x.</param>
/// <param name="RightPrincipalPointX">The right eye's principal point x.</param>
/// <param name="PrincipalPointY">The principal point y of both eyes.</param>
/// <param name="CameraPath">The Immersive camera prim the photo was rendered from.</param>
internal sealed record SpatialPhotoMetadata(
    int ImageWidth,
    int ImageHeight,
    double BaselineMeters,
    double ConvergenceDistanceMeters,
    double HorizontalFovDegrees,
    double VerticalFovDegrees,
    double FocalLengthPixels,
    double LeftPrincipalPointX,
    double RightPrincipalPointX,
    double PrincipalPointY,
    string CameraPath)
{
    /// <summary>The XMP namespace URI (a reserved <c>.invalid</c> host: it identifies the schema and is never fetched).</summary>
    public const string Namespace = "http://ns.previewclone.invalid/xmp/spatial/1.0/";

    /// <summary>Serializes the XMP packet.</summary>
    /// <returns>The UTF-8 packet.</returns>
    public byte[] ToXmp()
    {
        static string F(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
        var builder = new StringBuilder();
        builder.Append("<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n");
        builder.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n");
        builder.Append(" <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n");
        builder.Append("  <rdf:Description rdf:about=\"\" xmlns:previewClone=\"").Append(Namespace).Append("\"\n");
        builder.Append("    previewClone:StereoLayout=\"ster-left-right\"\n");
        builder.Append("    previewClone:LeftItemId=\"").Append(HeifStereoWriter.LeftItemId).Append("\"\n");
        builder.Append("    previewClone:RightItemId=\"").Append(HeifStereoWriter.RightItemId).Append("\"\n");
        builder.Append("    previewClone:ImageWidth=\"").Append(ImageWidth).Append("\"\n");
        builder.Append("    previewClone:ImageHeight=\"").Append(ImageHeight).Append("\"\n");
        builder.Append("    previewClone:BaselineMeters=\"").Append(F(BaselineMeters)).Append("\"\n");
        builder.Append("    previewClone:ConvergenceDistanceMeters=\"").Append(F(ConvergenceDistanceMeters)).Append("\"\n");
        builder.Append("    previewClone:HorizontalFovDegrees=\"").Append(F(HorizontalFovDegrees)).Append("\"\n");
        builder.Append("    previewClone:VerticalFovDegrees=\"").Append(F(VerticalFovDegrees)).Append("\"\n");
        builder.Append("    previewClone:FocalLengthPixels=\"").Append(F(FocalLengthPixels)).Append("\"\n");
        builder.Append("    previewClone:LeftPrincipalPointX=\"").Append(F(LeftPrincipalPointX)).Append("\"\n");
        builder.Append("    previewClone:RightPrincipalPointX=\"").Append(F(RightPrincipalPointX)).Append("\"\n");
        builder.Append("    previewClone:PrincipalPointY=\"").Append(F(PrincipalPointY)).Append("\"\n");
        builder.Append("    previewClone:CameraPath=\"").Append(SecurityElement.Escape(CameraPath)).Append("\"/>\n");
        builder.Append(" </rdf:RDF>\n");
        builder.Append("</x:xmpmeta>\n");
        builder.Append("<?xpacket end=\"w\"?>");
        return Encoding.UTF8.GetBytes(builder.ToString());
    }
}

/// <summary>One coded eye of a stereo pair.</summary>
/// <param name="Configuration">The decoder configuration (one per item, so each eye stays independently decodable).</param>
/// <param name="Data">The item data: length-prefixed (4-byte) NAL units without parameter sets.</param>
internal sealed record HeifCodedImage(HevcDecoderConfiguration Configuration, byte[] Data);

/// <summary>
/// Writes a stereo HEIF (ISO/IEC 23008-12) without third-party code:
/// <c>ftyp</c> (major <c>heic</c>; compatible <c>mif1</c>, <c>heic</c>) · <c>meta</c> { <c>hdlr pict</c> · <c>pitm</c> (left) ·
/// <c>iloc</c> · <c>iinf</c> (two <c>hvc1</c> items + a <c>mime</c> XMP item) · <c>iref cdsc</c> (XMP describes both eyes) ·
/// <c>iprp</c> { <c>ipco</c>: hvcC ×2, <c>ispe</c>, <c>colr nclx</c> (BT.709, sRGB transfer, limited range), <c>pixi</c> ·
/// <c>ipma</c> } · <c>grpl</c> { <c>ster</c> entity group: left, right } } · <c>mdat</c>.
/// </summary>
/// <remarks>
/// Apple-ecosystem viewers may additionally expect, and this writer deliberately omits: Apple branding or Apple-namespace
/// metadata; per-item camera intrinsic/extrinsic properties (<c>cmin</c>/<c>cmex</c>) instead of XMP; and a horizontal
/// disparity adjustment hint. The intrinsics and baseline are only in the documented <see cref="SpatialPhotoMetadata"/> XMP,
/// so such viewers may show the file as a plain (left-eye) photo.
/// </remarks>
internal static class HeifStereoWriter
{
    /// <summary>The item ID of the left eye (also the primary item).</summary>
    public const uint LeftItemId = 1;

    /// <summary>The item ID of the right eye.</summary>
    public const uint RightItemId = 2;

    /// <summary>The item ID of the XMP metadata item.</summary>
    public const uint XmpItemId = 3;

    /// <summary>The ID of the <c>ster</c> entity group (distinct from every item ID).</summary>
    public const uint StereoGroupId = 100;

    /// <summary>Builds the file.</summary>
    /// <param name="left">The left eye.</param>
    /// <param name="right">The right eye.</param>
    /// <param name="width">The image width.</param>
    /// <param name="height">The image height.</param>
    /// <param name="xmp">The XMP packet.</param>
    /// <returns>The file bytes.</returns>
    public static byte[] Write(HeifCodedImage left, HeifCodedImage right, int width, int height, byte[] xmp)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(xmp);
        var ftyp = new IsoBoxWriter();
        ftyp.Box("ftyp", w =>
        {
            w.FourCC("heic");
            w.U32(0);
            w.FourCC("mif1");
            w.FourCC("heic");
        });
        var ftypBytes = ftyp.ToArray();

        // The meta box size does not depend on the offsets (fixed 32-bit fields): build once to measure, then for real.
        var measured = BuildMeta(left, right, width, height, xmp, 0);
        var dataStart = (uint)(ftypBytes.Length + measured.Length + 8);
        var meta = BuildMeta(left, right, width, height, xmp, dataStart);

        var file = new IsoBoxWriter();
        file.Bytes(ftypBytes);
        file.Bytes(meta);
        file.Box("mdat", w =>
        {
            w.Bytes(left.Data);
            w.Bytes(right.Data);
            w.Bytes(xmp);
        });
        return file.ToArray();
    }

    private static byte[] BuildMeta(HeifCodedImage left, HeifCodedImage right, int width, int height, byte[] xmp, uint dataStart)
    {
        var writer = new IsoBoxWriter();
        writer.FullBox("meta", 0, 0, meta =>
        {
            meta.FullBox("hdlr", 0, 0, w =>
            {
                w.U32(0);
                w.FourCC("pict");
                w.U32(0);
                w.U32(0);
                w.U32(0);
                w.CString(string.Empty);
            });
            meta.FullBox("pitm", 0, 0, w => w.U16((ushort)LeftItemId));
            meta.FullBox("iloc", 0, 0, w =>
            {
                w.U8(0x44); // offset_size = 4, length_size = 4
                w.U8(0x00); // base_offset_size = 0, reserved
                w.U16(3);
                var offset = dataStart;
                foreach (var (id, length) in new[] { (LeftItemId, left.Data.Length), (RightItemId, right.Data.Length), (XmpItemId, xmp.Length) })
                {
                    w.U16((ushort)id);
                    w.U16(0); // data_reference_index: this file
                    w.U16(1); // extent_count
                    w.U32(offset);
                    w.U32((uint)length);
                    offset += (uint)length;
                }
            });
            meta.FullBox("iinf", 0, 0, w =>
            {
                w.U16(3);
                w.FullBox("infe", 2, 0, e =>
                {
                    e.U16((ushort)LeftItemId);
                    e.U16(0);
                    e.FourCC("hvc1");
                    e.CString("Left");
                });
                w.FullBox("infe", 2, 0, e =>
                {
                    e.U16((ushort)RightItemId);
                    e.U16(0);
                    e.FourCC("hvc1");
                    e.CString("Right");
                });
                w.FullBox("infe", 2, 0, e =>
                {
                    e.U16((ushort)XmpItemId);
                    e.U16(0);
                    e.FourCC("mime");
                    e.CString("XMP");
                    e.CString("application/rdf+xml");
                });
            });
            meta.FullBox("iref", 0, 0, w => w.Box("cdsc", r =>
            {
                r.U16((ushort)XmpItemId);
                r.U16(2);
                r.U16((ushort)LeftItemId);
                r.U16((ushort)RightItemId);
            }));
            meta.Box("iprp", iprp =>
            {
                iprp.Box("ipco", ipco =>
                {
                    ipco.Box("hvcC", w => w.Bytes(left.Configuration.ToBytes()));   // 1
                    ipco.Box("hvcC", w => w.Bytes(right.Configuration.ToBytes()));  // 2
                    ipco.FullBox("ispe", 0, 0, w =>                                // 3
                    {
                        w.U32((uint)width);
                        w.U32((uint)height);
                    });
                    ipco.Box("colr", w =>                                          // 4
                    {
                        w.FourCC("nclx");
                        w.U16(1);   // colour_primaries: BT.709
                        w.U16(13);  // transfer_characteristics: IEC 61966-2-1 (sRGB)
                        w.U16(1);   // matrix_coefficients: BT.709
                        w.U8(0);    // full_range_flag = 0 (limited range, as encoded)
                    });
                    ipco.FullBox("pixi", 0, 0, w =>                                // 5
                    {
                        w.U8(3);
                        w.U8(8);
                        w.U8(8);
                        w.U8(8);
                    });
                });
                iprp.FullBox("ipma", 0, 0, w =>
                {
                    w.U32(2);
                    foreach (var (id, hvcC) in new[] { (LeftItemId, (byte)1), (RightItemId, (byte)2) })
                    {
                        w.U16((ushort)id);
                        w.U8(4);
                        w.U8((byte)(0x80 | hvcC)); // essential
                        w.U8(3);
                        w.U8(4);
                        w.U8(5);
                    }
                });
            });
            meta.Box("grpl", grpl => grpl.FullBox("ster", 0, 0, w =>
            {
                w.U32(StereoGroupId);
                w.U32(2);
                w.U32(LeftItemId);
                w.U32(RightItemId);
            }));
        });
        return writer.ToArray();
    }
}
