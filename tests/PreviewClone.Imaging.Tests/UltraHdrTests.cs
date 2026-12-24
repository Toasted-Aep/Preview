using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs.GainMaps;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

/// <summary>Ultra HDR / ISO 21496-1 gain-map decode, re-mux and edit tests on hand-built fixtures.</summary>
public sealed class UltraHdrTests
{
    private static readonly byte[] GrayMap = UltraHdrFixture.Jpeg(UltraHdrFixture.MapFrame(16, 16, (255, 255, 255), (0, 0, 0)), grayscale: true);
    private static readonly byte[] BaseJpeg = UltraHdrFixture.Jpeg(UltraHdrFixture.BaseFrame());

    private static byte[] ScalarFile(MpfMode mpf = MpfMode.BigEndian)
        => UltraHdrFixture.Assemble(BaseJpeg, GrayMap, UltraHdrFixture.PrimaryXmp(), UltraHdrFixture.ScalarXmp(), null, mpf);

    [Fact]
    public async Task Decode_ScalarXmp_PopulatesGainMapAndHeadroom()
    {
        Assert.Equal(1, JpegSegments.ReadComponentCount(GrayMap));

        var image = await Fixtures.DecodeAsync(ScalarFile(), "photo.jpg");

        var gainMap = Assert.IsType<GainMapImage>(image.GainMap);
        Assert.True(image.HasGainMap);
        Assert.True(image.IsHdr);
        Assert.Equal(4.0, image.PeakHeadroom, 9);
        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, image.Frames[0].Format);
        Assert.Equal((64, 64), (image.Frames[0].Width, image.Frames[0].Height));
        Assert.Equal(PixelFormatKind.Gray8, gainMap.Map.Format);
        Assert.Equal((16, 16), (gainMap.Map.Width, gainMap.Map.Height));
        var meta = gainMap.Metadata;
        Assert.True(meta.IsSingleChannel);
        Assert.Equal(new GainMapChannel(0, 2, 1, 1.0 / 64, 1.0 / 64), meta.Red);
        Assert.Equal((0.0, 2.0, false), (meta.HdrCapacityMin, meta.HdrCapacityMax, meta.BaseRenditionIsHdr));
        Assert.True(gainMap.CanRemux);
        Assert.Contains("hdrgm:GainMapMax", System.Text.Encoding.UTF8.GetString(gainMap.EncodedMetadata!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Decode_PerChannelXmpWithRgbMap_ParsesEachChannel()
    {
        var rgbMap = UltraHdrFixture.Jpeg(UltraHdrFixture.MapFrame(16, 16, (0, 128, 255), (0, 128, 255)));
        var file = UltraHdrFixture.Assemble(BaseJpeg, rgbMap, UltraHdrFixture.PrimaryXmp(), UltraHdrFixture.PerChannelXmp(), null);

        var gainMap = Assert.IsType<GainMapImage>((await Fixtures.DecodeAsync(file)).GainMap);

        Assert.True(gainMap.IsMultiChannel);
        Assert.False(gainMap.Metadata.IsSingleChannel);
        Assert.Equal((0.0, 2.0, 1.0), (gainMap.Metadata.Red.GainMapMin, gainMap.Metadata.Red.GainMapMax, gainMap.Metadata.Red.Gamma));
        Assert.Equal((-0.5, 1.0, 2.0), (gainMap.Metadata.Green.GainMapMin, gainMap.Metadata.Green.GainMapMax, gainMap.Metadata.Green.Gamma));
        Assert.Equal((0.0, 0.5, 1.0), (gainMap.Metadata.Blue.GainMapMin, gainMap.Metadata.Blue.GainMapMax, gainMap.Metadata.Blue.Gamma));
        Assert.Equal(GainMapChannel.DefaultOffset, gainMap.Metadata.Green.OffsetHdr);
        var texel = GainMapMath.Texel(gainMap.Map, 8, 8);
        Assert.True(texel.IsNear(new LinearRgb(1.0, 128 / 255.0, 0.0), 0.03), texel.ToString());
    }

    [Fact]
    public async Task Decode_IsoAndXmp_PrefersIso()
    {
        var file = UltraHdrFixture.Assemble(BaseJpeg, GrayMap, UltraHdrFixture.PrimaryXmp(), UltraHdrFixture.ScalarXmp(), UltraHdrFixture.IsoPayload(gainMapMax: 3, capacityMax: 3));

        var image = await Fixtures.DecodeAsync(file);

        var gainMap = Assert.IsType<GainMapImage>(image.GainMap);
        Assert.Equal(3.0, gainMap.Metadata.Red.GainMapMax, 9);
        Assert.Equal(3.0, gainMap.Metadata.HdrCapacityMax, 9);
        Assert.Equal(8.0, image.PeakHeadroom, 6);
        Assert.Equal(UltraHdrFixture.IsoPayload(3, 3), gainMap.EncodedMetadata);
    }

    [Fact]
    public async Task Decode_IsoOnlyWithoutXmp_DecodesGainMap()
    {
        var file = UltraHdrFixture.Assemble(BaseJpeg, GrayMap, primaryXmp: null, secondaryXmp: null, UltraHdrFixture.IsoPayload(gainMapMax: 1.5, capacityMax: 1.5));

        var gainMap = Assert.IsType<GainMapImage>((await Fixtures.DecodeAsync(file)).GainMap);

        Assert.Equal(1.5, gainMap.Metadata.Blue.GainMapMax, 9);
        Assert.Equal(1.0 / 64, gainMap.Metadata.Blue.OffsetSdr, 12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsoMetadata_EncodeThenParse_RoundTrips(bool hdrBase)
    {
        var metadata = new GainMapMetadata(
            new GainMapChannel(-0.25, 2.5, 1.0, 0.015625, 0.03125),
            new GainMapChannel(0, 2, 2.2, 0.015625, 0.015625),
            new GainMapChannel(0.125, 1.75, 0.5, 0, 0.0625),
            0.5, 3.25, hdrBase);

        var payload = IsoGainMapMetadata.Encode(metadata);

        Assert.True(IsoGainMapMetadata.TryParse(payload, out var parsed));
        Assert.Equal(metadata, parsed);
        Assert.False(IsoGainMapMetadata.TryParse(payload.AsSpan(0, payload.Length - 1), out _));
    }

    [Fact]
    public async Task ApplyGainMathAtWeightOne_MarkerPixelsReachExpectedHdrValues()
    {
        var image = await Fixtures.DecodeAsync(ScalarFile());
        var gainMap = image.GainMap!;
        var frame = image.Frames[0];
        var weight = GainMapMath.Weight(4.0, gainMap.Metadata);
        Assert.Equal(1.0, weight, 12);

        LinearRgb HdrAt(int x, int y)
        {
            var (b, g, r, _) = Fixtures.Pixel(frame, x, y);
            var sdr = new LinearRgb(ColorSpaces.SrgbByteToLinear((byte)r), ColorSpaces.SrgbByteToLinear((byte)g), ColorSpaces.SrgbByteToLinear((byte)b));
            return GainMapMath.Apply(sdr, GainMapMath.Sample(gainMap.Map, x, y, frame.Width, frame.Height), weight, gainMap.Metadata);
        }

        var left = ColorSpaces.SrgbToLinear(UltraHdrFixture.LeftValue / 255.0);
        var right = ColorSpaces.SrgbToLinear(UltraHdrFixture.RightValue / 255.0);
        var expectedLeft = ((left + (1.0 / 64)) * 4.0) - (1.0 / 64);
        Assert.Equal(expectedLeft, HdrAt(8, 32).G, expectedLeft * 0.04);
        Assert.Equal(right, HdrAt(56, 32).G, right * 0.04);
        Assert.True(HdrAt(8, 32).R > 0.5, "The boosted half must exceed what the SDR base alone can show.");
    }

    [Fact]
    public async Task Encode_JpegWithGainMap_RemuxesOriginalMapByteForByte()
    {
        var original = await Fixtures.DecodeAsync(ScalarFile());
        var options = new ImageEncodeOptions(WellKnownFormatIds.Jpeg, Quality: 0.8) { GainMap = original.GainMap };

        var written = await Fixtures.EncodeAsync(options, original.Frames[0]);
        var reread = await Fixtures.DecodeAsync(written);

        var encodedMap = original.GainMap!.EncodedMap!;
        Assert.Equal(encodedMap, reread.GainMap!.EncodedMap);
        Assert.True(written.AsSpan(written.Length - encodedMap.Length).SequenceEqual(encodedMap));
        Assert.Equal(original.GainMap.Metadata, reread.GainMap.Metadata);
        var header = JpegSegments.ReadHeader(written);
        var mpf = JpegSegments.Find(written, header, JpegSegments.App2, JpegSegments.MpfIdentifier)!.Value;
        Assert.True(MpfIndex.TryParse(JpegSegments.Body(written, mpf, JpegSegments.MpfIdentifier), out var entries));
        Assert.Equal(2, entries.Length);
        Assert.Equal((uint)written.Length, entries[0].Size + entries[1].Size);
        Assert.Equal(written.Length - encodedMap.Length, mpf.PayloadOffset + 4 + (int)entries[1].Offset);
        Assert.True(Fixtures.MeanAbsoluteError(original.Frames[0], reread.Frames[0]) < 3);
    }

    [Fact]
    public async Task Encode_GainMapWithoutEncodedBytes_WritesDecodableUltraHdrWithXmpAndIso()
    {
        var map = ImageFrameBuffer.Create(8, 8, PixelFormatKind.Gray8);
        map.Pixels.AsSpan().Fill(200);
        var metadata = new GainMapMetadata(new GainMapChannel(0, 1.5), 0, 1.5);
        var options = new ImageEncodeOptions(WellKnownFormatIds.Jpeg) { GainMap = new GainMapImage(map, metadata) };

        var written = await Fixtures.EncodeAsync(options, UltraHdrFixture.BaseFrame(32, 32));
        var reread = (await Fixtures.DecodeAsync(written)).GainMap!;

        Assert.Equal(metadata, reread.Metadata);
        Assert.Equal((8, 8, PixelFormatKind.Gray8), (reread.Map.Width, reread.Map.Height, reread.Map.Format));
        Assert.InRange(reread.Map.GetPixel(4, 4)[0], 197, 203);
        var header = JpegSegments.ReadHeader(reread.EncodedMap!);
        Assert.NotNull(JpegSegments.Find(reread.EncodedMap!, header, JpegSegments.App1, JpegSegments.XmpIdentifier));
        Assert.NotNull(JpegSegments.Find(reread.EncodedMap!, header, JpegSegments.App2, JpegSegments.IsoIdentifier));
        Assert.True(IsoGainMapMetadata.TryParse(reread.EncodedMetadata!, out _));
    }

    [Fact]
    public async Task Decode_LittleEndianMpf_LocatesGainMap()
        => Assert.NotNull((await Fixtures.DecodeAsync(ScalarFile(MpfMode.LittleEndian))).GainMap);

    [Theory]
    [InlineData(MpfMode.BadOffset)]
    [InlineData(MpfMode.None)]
    public async Task Decode_UnlocatableGainMap_FallsBackToSdr(MpfMode mpf)
    {
        var image = await Fixtures.DecodeAsync(ScalarFile(mpf));

        Assert.Null(image.GainMap);
        Assert.True(image.HasGainMap);
        Assert.False(image.IsHdr);
        Assert.Equal(1.0, image.PeakHeadroom);
        Assert.Equal((64, 64), (image.Frames[0].Width, image.Frames[0].Height));
    }

    [Fact]
    public async Task Decode_MalformedMpfWithContainerDirectory_UsesContainerLength()
    {
        var secondaryLength = UltraHdrFixture.InsertAfterSoi(GrayMap, UltraHdrFixture.XmpSegment(UltraHdrFixture.ScalarXmp())).Length;
        var file = UltraHdrFixture.Assemble(BaseJpeg, GrayMap, UltraHdrFixture.PrimaryXmp(secondaryLength), UltraHdrFixture.ScalarXmp(), null, MpfMode.BadOffset);

        var gainMap = Assert.IsType<GainMapImage>((await Fixtures.DecodeAsync(file)).GainMap);

        Assert.Equal(secondaryLength, gainMap.EncodedMap!.Length);
    }

    [Theory]
    [InlineData("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF")]                    // not well-formed
    [InlineData(null)]                                                                // inverted GainMapMin/Max (below)
    public async Task Decode_MalformedOrInvalidXmp_FallsBackToSdr(string? xmp)
    {
        var file = UltraHdrFixture.Assemble(BaseJpeg, GrayMap, UltraHdrFixture.PrimaryXmp(), xmp ?? UltraHdrFixture.ScalarXmp(gainMapMin: "3", gainMapMax: "1"), null);

        var image = await Fixtures.DecodeAsync(file);

        Assert.Null(image.GainMap);
        Assert.False(image.IsHdr);
        Assert.Single(image.Frames);
    }

    [Theory]
    [InlineData("2", "2000")] // 2^2000 headroom overflows to infinity
    [InlineData("4000", "2")] // 2^4000 boost
    public async Task Decode_AbsurdHeadroomOrBoost_FallsBackToSdrInsteadOfFailingToOpen(string gainMapMax, string capacityMax)
    {
        var file = UltraHdrFixture.Assemble(BaseJpeg, GrayMap, UltraHdrFixture.PrimaryXmp(), UltraHdrFixture.ScalarXmp(gainMapMax: gainMapMax, capacityMax: capacityMax), null);

        var image = await Fixtures.DecodeAsync(file);
        await using var document = await new ImageEngine(Fixtures.Registry, new FakeOverlayFactory()).OpenAsync(new StreamDocumentSource(new MemoryStream(file), "absurd.jpg"), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);

        Assert.Null(image.GainMap);
        Assert.Equal(1.0, image.PeakHeadroom);
        Assert.Equal(1.0, document.GetPayload<ImageDocState>().PeakHeadroom);
    }

    [Fact]
    public async Task Decode_TruncatedGainMap_FallsBackToSdr()
    {
        var file = ScalarFile();

        var image = await Fixtures.DecodeAsync(file.AsSpan(0, file.Length - 200).ToArray());

        Assert.Null(image.GainMap);
        Assert.Equal((64, 64), (image.Frames[0].Width, image.Frames[0].Height));
    }

    [Fact]
    public async Task Decode_ExifRotation_OrientsGainMapWithBase()
    {
        var file = UltraHdrFixture.Assemble(UltraHdrFixture.Jpeg(UltraHdrFixture.BaseFrame(64, 32)),
            UltraHdrFixture.Jpeg(UltraHdrFixture.MapFrame(16, 8, (255, 255, 255), (0, 0, 0)), grayscale: true),
            UltraHdrFixture.PrimaryXmp(), UltraHdrFixture.ScalarXmp(), null);

        var image = await Fixtures.DecodeAsync(Fixtures.InsertExifOrientation(file, 6));

        var gainMap = Assert.IsType<GainMapImage>(image.GainMap);
        Assert.Equal((32, 64), (image.Frames[0].Width, image.Frames[0].Height));
        Assert.Equal((8, 16), (gainMap.Map.Width, gainMap.Map.Height));
        Assert.True(gainMap.Map.GetPixel(4, 2)[0] > 200, "Rotating 90 degrees clockwise moves the boosted left half to the top.");
        Assert.Null(gainMap.EncodedMap);
        Assert.NotNull(gainMap.EncodedMetadata);
    }

    [Fact]
    public async Task OpenAsync_UltraHdr_StoresGainMapOnStateWithHdrCapability()
    {
        var engine = new ImageEngine(Fixtures.Registry, new FakeOverlayFactory());

        await using var document = await engine.OpenAsync(new StreamDocumentSource(new MemoryStream(ScalarFile()), "hdr.jpg"), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);

        var state = document.GetPayload<ImageDocState>();
        Assert.NotNull(state.GainMap);
        Assert.True(state.IsHdrContent);
        Assert.Equal(4.0, state.PeakHeadroom, 9);
        Assert.True(document.Capabilities.HasFlag(DocumentCapabilities.Hdr));
        Assert.Contains(document.Metadata.Entries, e => e.Key == "GainMap" && e.Value!.Contains("16 × 16", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RotateAndCropCommands_KeepGainMapAligned_UndoRestoresOriginal()
    {
        var image = await Fixtures.DecodeAsync(ScalarFile());
        var state = new ImageDocState([image.Frames[0]]) { GainMap = image.GainMap };
        var original = state.GainMap!;
        var transforms = new ImageTransformService();

        var rotate = new RotateImageCommand(state, 1, transforms);
        await rotate.ExecuteAsync(TestContext.Current.CancellationToken);
        Assert.True(state.GainMap!.Map.GetPixel(8, 2)[0] > 200, "The boosted left half is on top after a clockwise turn.");
        Assert.Null(state.GainMap.EncodedMap);
        await rotate.UndoAsync(TestContext.Current.CancellationToken);
        Assert.Same(original, state.GainMap);

        await new CropImageCommand(state, new PixelRect(0, 0, 32, 64), transforms).ExecuteAsync(TestContext.Current.CancellationToken);
        Assert.Equal((8, 16), (state.GainMap!.Map.Width, state.GainMap.Map.Height));
        Assert.True(state.GainMap.Map.GetPixel(7, 8)[0] > 200, "Only the boosted half remains.");
        Assert.Same(original.Metadata, state.GainMap.Metadata);
    }
}
