using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Tests;

public sealed class ExportFormatDefaultsTests
{
    private static readonly ExportFormatInfo[] Formats =
    [
        Raster("jpeg", "JPEG", ".jpg"),
        Raster("jp2", "JPEG-2000", ".jp2"),
        Raster("exr", "OpenEXR", ".exr"),
        new("pdf", "PDF", ".pdf", CodecTier.Standard, [DocumentKind.Image, DocumentKind.Pdf], false, false, [8], true, true),
        Raster("png", "PNG", ".png"),
        Raster("tiff", "TIFF", ".tiff"),
        Raster("webp", "WebP", ".webp"),
    ];

    [Fact]
    public void APdf_StartsInPdf_NotInTheFirstListedFormat()
        => Assert.Equal("pdf", ExportFormatDefaults.ForDocument(Formats, DocumentKind.Pdf, @"C:\docs\Report.pdf")?.Id);

    [Theory]
    [InlineData(@"C:\pics\photo.png", "png")]
    [InlineData(@"C:\pics\photo.PNG", "png")]
    [InlineData(@"C:\pics\photo.jpeg", "jpeg")]
    [InlineData(@"C:\pics\scan.tif", "tiff")]
    [InlineData(@"C:\pics\sky.exr", "exr")]
    [InlineData("Untitled.webp", "webp")]
    public void AnImage_StartsInItsOwnFormat(string path, string expected)
        => Assert.Equal(expected, ExportFormatDefaults.ForDocument(Formats, DocumentKind.Image, path)?.Id);

    [Theory]
    [InlineData(@"C:\pics\photo.heic")]
    [InlineData(@"C:\pics\noextension")]
    [InlineData(null)]
    public void AnImageInAFormatThatCannotBeWritten_StartsInTheFirstFormat(string? path)
        => Assert.Equal("jpeg", ExportFormatDefaults.ForDocument(Formats, DocumentKind.Image, path)?.Id);

    [Fact]
    public void APdf_WithoutAPdfWriter_StartsInTheFirstFormat_AndAnEmptyListHasNone()
    {
        Assert.Equal("jpeg", ExportFormatDefaults.ForDocument(Formats.Where(f => !f.IsPdf).ToArray(), DocumentKind.Pdf, "a.pdf")?.Id);
        Assert.Null(ExportFormatDefaults.ForDocument([], DocumentKind.Image, "a.png"));
    }

    private static ExportFormatInfo Raster(string id, string name, string extension)
        => new(id, name, extension, CodecTier.Standard, [DocumentKind.Image, DocumentKind.Pdf], true, true, [8], true, false);
}
