using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.Imaging;

public sealed class AlphaGuardrailTests
{
    private static PreviewDocument ImageDoc(string? formatId, string path = @"C:\pictures\photo.jpg")
        => new(new ImageDocState { SourceFormatId = formatId }, path);

    [Theory]
    [InlineData(WellKnownFormatIds.Jpeg)]
    [InlineData(WellKnownFormatIds.Bmp)]
    [InlineData(WellKnownFormatIds.RadianceHdr)]
    [InlineData(WellKnownFormatIds.Raw)]
    public void OpaqueFormats_RequireConversionForRasterEdits(string formatId)
    {
        var decision = new AlphaGuardrail().Evaluate(ImageDoc(formatId), CommandCategory.Raster);

        Assert.Equal(AlphaGuardrailOutcome.RequiresConversionToPng, decision.Outcome);
        Assert.True(decision.IsConversionRequired);
        Assert.Contains("photo.jpg", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("PNG", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Png)]
    [InlineData(WellKnownFormatIds.Tiff)]
    [InlineData(WellKnownFormatIds.WebP)]
    [InlineData(WellKnownFormatIds.Heic)]
    [InlineData(WellKnownFormatIds.Gif)]
    public void AlphaCapableFormats_DoNotRequireConversion(string formatId)
    {
        Assert.Same(AlphaGuardrailDecision.NotRequired, new AlphaGuardrail().Evaluate(ImageDoc(formatId), CommandCategory.Raster));
    }

    [Theory]
    [InlineData(CommandCategory.Color)]
    [InlineData(CommandCategory.Vector)]
    [InlineData(CommandCategory.Structural)]
    [InlineData(CommandCategory.Metadata)]
    public void NonRasterOperations_NeverRequireConversion(CommandCategory category)
    {
        Assert.False(new AlphaGuardrail().Evaluate(ImageDoc(WellKnownFormatIds.Jpeg), category).IsConversionRequired);
    }

    [Fact]
    public void UnsavedImagesAndPdfs_NeverRequireConversion()
    {
        var guardrail = new AlphaGuardrail();

        Assert.False(guardrail.Evaluate(ImageDoc(null), CommandCategory.Raster).IsConversionRequired);
        Assert.False(guardrail.Evaluate(new PreviewDocument(new PdfDocState()), CommandCategory.Raster).IsConversionRequired);
        Assert.Throws<ArgumentNullException>(() => guardrail.Evaluate(null!, CommandCategory.Raster));
    }

    [Fact]
    public void CodecRegistry_OverridesTheBuiltInTable()
    {
        var registry = new FakeCodecRegistry(
            Descriptor(WellKnownFormatIds.Bmp, "BMP (32-bit)", supportsAlpha: true),
            Descriptor(WellKnownFormatIds.WebP, "WebP (lossy only)", supportsAlpha: false));
        var guardrail = new AlphaGuardrail(registry);

        Assert.False(guardrail.Evaluate(ImageDoc(WellKnownFormatIds.Bmp), CommandCategory.Raster).IsConversionRequired);
        var webp = guardrail.Evaluate(ImageDoc(WellKnownFormatIds.WebP), CommandCategory.Raster);
        Assert.True(webp.IsConversionRequired);
        Assert.StartsWith("WebP (lossy only)", webp.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatsUnknownToRegistry_FallBackToBuiltInTable()
    {
        var guardrail = new AlphaGuardrail(new FakeCodecRegistry());

        Assert.True(guardrail.Evaluate(ImageDoc(WellKnownFormatIds.Jpeg), CommandCategory.Raster).IsConversionRequired);
        Assert.False(guardrail.Evaluate(ImageDoc(WellKnownFormatIds.Png), CommandCategory.Raster).IsConversionRequired);
        Assert.True(guardrail.Evaluate(ImageDoc("x-unknown"), CommandCategory.Raster).IsConversionRequired);
    }

    [Fact]
    public void Decision_FactoryValidatesReason()
    {
        Assert.Throws<ArgumentException>(() => AlphaGuardrailDecision.RequiresConversionToPng(" "));
        Assert.Equal("why", AlphaGuardrailDecision.RequiresConversionToPng("why").Reason);
        Assert.False(AlphaGuardrailDecision.NotRequired.IsConversionRequired);
        Assert.Null(AlphaGuardrailDecision.NotRequired.Reason);
    }

    private static ImageFormatDescriptor Descriptor(string id, string name, bool supportsAlpha)
        => new(id, name, [$".{id}"], CodecTier.Standard, true, true, supportsAlpha, false, false, [8], false);

    private sealed class FakeCodecRegistry(params ImageFormatDescriptor[] formats) : IImageCodecRegistry
    {
        public IReadOnlyList<ImageFormatDescriptor> Formats { get; } = formats;

        public ImageFormatDescriptor? FindByExtension(string extension) => Formats.FirstOrDefault(f => f.Extensions.Contains(extension));

        public ImageFormatDescriptor? Sniff(ReadOnlySpan<byte> header) => null;

        public Task<DecodedImage> DecodeAsync(Stream stream, string? formatHint, CancellationToken ct) => throw new NotSupportedException();

        public Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, CancellationToken ct) => throw new NotSupportedException();
    }
}

public sealed class WellKnownFormatIdsTests
{
    [Theory]
    [InlineData(WellKnownFormatIds.Jpeg, "jpeg")]
    [InlineData(WellKnownFormatIds.Png, "png")]
    [InlineData(WellKnownFormatIds.Tiff, "tiff")]
    [InlineData(WellKnownFormatIds.Gif, "gif")]
    [InlineData(WellKnownFormatIds.Bmp, "bmp")]
    [InlineData(WellKnownFormatIds.Ico, "ico")]
    [InlineData(WellKnownFormatIds.Heic, "heic")]
    [InlineData(WellKnownFormatIds.WebP, "webp")]
    [InlineData(WellKnownFormatIds.Jpeg2000, "jpeg2000")]
    [InlineData(WellKnownFormatIds.OpenExr, "openexr")]
    [InlineData(WellKnownFormatIds.RadianceHdr, "hdr")]
    [InlineData(WellKnownFormatIds.Psd, "psd")]
    [InlineData(WellKnownFormatIds.Tga, "tga")]
    [InlineData(WellKnownFormatIds.JpegXr, "jpegxr")]
    [InlineData(WellKnownFormatIds.Dds, "dds")]
    [InlineData(WellKnownFormatIds.Raw, "raw")]
    [InlineData(WellKnownFormatIds.Pdf, "pdf")]
    public void Identifiers_MatchTheContract(string actual, string expected)
    {
        Assert.Equal(expected, actual);
        Assert.True(WellKnownFormatIds.IsWellKnown(actual));
    }

    [Fact]
    public void All_ListsSeventeenDistinctIdentifiers()
    {
        Assert.Equal(17, WellKnownFormatIds.All.Count);
        Assert.Equal(17, WellKnownFormatIds.All.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void IsWellKnown_IsCaseSensitiveAndNullSafe()
    {
        Assert.False(WellKnownFormatIds.IsWellKnown("JPEG"));
        Assert.False(WellKnownFormatIds.IsWellKnown("jpg"));
        Assert.False(WellKnownFormatIds.IsWellKnown(null));
    }

    [Fact]
    public void SupportsAlphaByDefault_CoversOpaqueContainers()
    {
        Assert.False(WellKnownFormatIds.SupportsAlphaByDefault(WellKnownFormatIds.Jpeg));
        Assert.False(WellKnownFormatIds.SupportsAlphaByDefault(WellKnownFormatIds.Bmp));
        Assert.False(WellKnownFormatIds.SupportsAlphaByDefault(WellKnownFormatIds.Pdf));
        Assert.False(WellKnownFormatIds.SupportsAlphaByDefault(null));
        Assert.True(WellKnownFormatIds.SupportsAlphaByDefault(WellKnownFormatIds.Png));
        Assert.True(WellKnownFormatIds.SupportsAlphaByDefault(WellKnownFormatIds.OpenExr));
    }

    [Fact]
    public void ImageEncodeOptions_ClampsQuality()
    {
        Assert.Equal(1.0, new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: 3).Quality);
        Assert.Equal(0.0, new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: -1).Quality);
        Assert.Equal(0.9, new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: double.NaN).Quality);
        Assert.Equal(0.9, new ImageEncodeOptions(WellKnownFormatIds.Jpeg).Quality);
    }
}
