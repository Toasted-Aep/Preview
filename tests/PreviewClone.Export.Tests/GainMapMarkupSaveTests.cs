using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Color;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;

namespace PreviewClone.Export.Tests;

/// <summary>
/// Markup burned into an Ultra HDR JPEG stays at its SDR colour on an HDR display: the saved gain map is neutral under it.
/// Every test saves with the App's codecs, opens the file again and applies its gain map with the reference math.
/// </summary>
public sealed class GainMapMarkupSaveTests : IDisposable
{
    private const int Side = 128;

    private static readonly ColorRgba Red = new(255, 0, 0, 255);
    private static readonly GainMapMetadata Common = new(new GainMapChannel(0, 2), 0, 2);

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();
    private readonly ImageTransformService _transforms = new();

    /// <summary>An edit made before the save.</summary>
    public enum Edit
    {
        /// <summary>None.</summary>
        None,

        /// <summary>A quarter turn.</summary>
        Rotate,

        /// <summary>A mirror.</summary>
        Flip,

        /// <summary>A crop that does not fall on gain-map texels.</summary>
        Crop,

        /// <summary>A resize.</summary>
        Resize,
    }

    /// <summary>A kind of gain map.</summary>
    public enum Kind
    {
        /// <summary>One channel, boosts from 1 to 4.</summary>
        Common,

        /// <summary>One channel at the size of the image.</summary>
        FullSize,

        /// <summary>One channel that also darkens, with an encoding gamma.</summary>
        Darkening,

        /// <summary>One channel whose smallest boost is above 1, so it cannot express a neutral value.</summary>
        AlwaysBrighter,

        /// <summary>One channel whose largest boost is below 1.</summary>
        AlwaysDarker,

        /// <summary>Three channels with their own ranges.</summary>
        Colour,
    }

    public void Dispose()
    {
        _codecs.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(Kind.Common, Edit.None)]
    [InlineData(Kind.Common, Edit.Rotate)]
    [InlineData(Kind.Common, Edit.Flip)]
    [InlineData(Kind.Common, Edit.Crop)]
    [InlineData(Kind.Common, Edit.Resize)]
    [InlineData(Kind.FullSize, Edit.None)]
    [InlineData(Kind.FullSize, Edit.Rotate)]
    [InlineData(Kind.Darkening, Edit.None)]
    [InlineData(Kind.AlwaysBrighter, Edit.None)]
    [InlineData(Kind.AlwaysDarker, Edit.None)]
    [InlineData(Kind.Colour, Edit.None)]
    [InlineData(Kind.Colour, Edit.Crop)]
    public async Task RedMarkup_IsAtSdrWhiteLevel_AtAnyHeadroom(Kind kind, Edit edit)
    {
        await using var document = await OpenAsync(await WriteAsync(kind));
        await ApplyAsync(document, edit);
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(37, 21, 30, 26, Red));

        var saved = await ReadAsync(document.FilePath!);
        Assert.NotNull(saved.GainMap);
        AssertNeutral(saved, 38, 22, 28, 24);
        for (var y = 25; y < 43; y++)
        {
            for (var x = 41; x < 63; x++)
            {
                var red = At(saved, x, y, headroom: 8);
                Assert.InRange(red.R, 0.95, 1.05);
                Assert.InRange(red.G, -0.02, 0.02);
                Assert.InRange(red.B, -0.02, 0.02);
            }
        }
    }

    [Theory]
    [InlineData(Kind.Common)]
    [InlineData(Kind.FullSize)]
    [InlineData(Kind.Darkening)]
    [InlineData(Kind.AlwaysBrighter)]
    [InlineData(Kind.AlwaysDarker)]
    [InlineData(Kind.Colour)]
    public async Task OutsideTheMarkup_TheHdrRenditionIsUnchanged(Kind kind)
    {
        await using var document = await OpenAsync(await WriteAsync(kind));
        var original = document.GetPayload<ImageDocState>().GainMap!;
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(37, 21, 30, 26, Red));

        // One map texel around the markup shares its interpolation; everything further away keeps its boost.
        var saved = (await ReadAsync(document.FilePath!)).GainMap!;
        var margin = Side / original.Map.Width * 2;
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                if (x >= 37 - margin && x < 67 + margin && y >= 21 - margin && y < 47 + margin)
                {
                    continue;
                }

                for (var channel = 0; channel < 3; channel++)
                {
                    Assert.InRange(LogBoost(saved, x, y, channel) - LogBoost(original, x, y, channel), -0.06, 0.06);
                }
            }
        }
    }

    [Theory]
    [InlineData(1, 40)]
    [InlineData(40, 1)]
    public async Task HairlineMarkup_IsNeutralToo(int width, int height)
    {
        // Much thinner than a gain-map texel (4 × 4 pixels): averaging the coverage would leave most of the boost.
        await using var document = await OpenAsync(await WriteAsync(Kind.Common));
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(70, 50, width, height, Red));

        AssertNeutral(await ReadAsync(document.FilePath!), 70, 50, width, height);
    }

    [Fact]
    public async Task TranslucentMarkup_ReducesTheBoostByItsCoverage()
    {
        await using var document = await OpenAsync(await WriteAsync(Kind.FullSize, _ => 255));
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new TranslucentBlack(new PixelRect(32, 32, 64, 64), 102));

        var saved = (await ReadAsync(document.FilePath!)).GainMap!;
        Assert.InRange(LogBoost(saved, 64, 64, 0), 1.17, 1.23); // 2 stops × (1 − 0.4)
        Assert.InRange(LogBoost(saved, 10, 10, 0), 1.97, 2.0);
    }

    [Fact]
    public async Task WithoutMarkup_TheEncodedMapIsCopiedByteForByte()
    {
        await using var document = await OpenAsync(await WriteAsync(Kind.Common));
        var original = document.GetPayload<ImageDocState>().GainMap!;
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, rasterizer: null);

        var saved = (await ReadAsync(document.FilePath!)).GainMap!;
        Assert.NotNull(original.EncodedMap);
        Assert.Equal(original.EncodedMap, saved.EncodedMap);
    }

    [Fact]
    public async Task MarkupThatCoversNoPixel_KeepsTheEncodedMap()
    {
        await using var document = await OpenAsync(await WriteAsync(Kind.Common));
        var original = document.GetPayload<ImageDocState>().GainMap!;
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(0, 0, 0, 0, Red));

        Assert.Equal(original.EncodedMap, (await ReadAsync(document.FilePath!)).GainMap!.EncodedMap);
    }

    [Fact]
    public async Task TheDocumentKeepsItsOriginalMap()
    {
        await using var document = await OpenAsync(await WriteAsync(Kind.Common));
        var image = document.GetPayload<ImageDocState>();
        var original = image.GainMap!;
        var pixels = original.Map.Pixels.ToArray();
        await TestDocs.MakeDirtyAsync(document);

        await SaveAsync(document, new SolidRectRasterizer(37, 21, 30, 26, Red));

        // The markup stays editable in the open document: moving it and saving again must find the picture's own boost.
        Assert.Same(original, image.GainMap);
        Assert.Equal(pixels, original.Map.Pixels);
    }

    [Fact]
    public async Task Export_NeutralisesTheMapToo()
    {
        await using var document = await OpenAsync(await WriteAsync(Kind.Common));
        var target = Path.Combine(_folder, "exported.jpg");

        var result = await new ExportService(_codecs, rasterizer: new SolidRectRasterizer(37, 21, 30, 26, Red))
            .ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Jpeg, target, Quality: 0.9), null, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Message);
        AssertNeutral(await ReadAsync(target), 38, 22, 28, 24);
    }

    /// <summary>Asserts that the HDR rendition equals the SDR base at every headroom in a region.</summary>
    private static void AssertNeutral(DecodedImage saved, int left, int top, int width, int height)
    {
        foreach (var headroom in new[] { 1.0, 1.5, 2.0, 4.0, 8.0 })
        {
            for (var y = top; y < top + height; y++)
            {
                for (var x = left; x < left + width; x++)
                {
                    var sdr = Base(saved, x, y);
                    var hdr = At(saved, x, y, headroom);
                    Assert.InRange(hdr.R - sdr.R, -0.04, 0.04);
                    Assert.InRange(hdr.G - sdr.G, -0.04, 0.04);
                    Assert.InRange(hdr.B - sdr.B, -0.04, 0.04);
                }
            }
        }
    }

    /// <summary>Blends translucent black over a rectangle.</summary>
    private sealed class TranslucentBlack(PixelRect rect, byte alpha) : IOverlayRasterizer
    {
        public bool HasMarkup(PreviewDocument document, int frameIndex) => true;

        public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
        {
            var output = frame.Clone();
            for (var y = rect.Y; y < rect.Y + rect.Height; y++)
            {
                for (var x = rect.X; x < rect.X + rect.Width; x++)
                {
                    var pixel = output.GetPixel(x, y);
                    for (var i = 0; i < 3; i++)
                    {
                        pixel[i] = (byte)(pixel[i] * (255 - alpha) / 255);
                    }

                    pixel[3] = (byte)(alpha + (pixel[3] * (255 - alpha) / 255));
                }
            }

            return Task.FromResult(output);
        }
    }

    private static LinearRgb Base(DecodedImage image, int x, int y)
    {
        var p = image.Frames[0].GetPixel(x, y);
        return new LinearRgb(ColorSpaces.SrgbToLinear(p[2] / 255.0), ColorSpaces.SrgbToLinear(p[1] / 255.0), ColorSpaces.SrgbToLinear(p[0] / 255.0));
    }

    private static LinearRgb At(DecodedImage image, int x, int y, double headroom)
    {
        var map = image.GainMap!;
        var gain = GainMapMath.Sample(map.Map, x, y, image.Frames[0].Width, image.Frames[0].Height);
        return GainMapMath.Apply(Base(image, x, y), gain, GainMapMath.Weight(headroom, map.Metadata), map.Metadata);
    }

    private static double LogBoost(GainMapImage map, int x, int y, int channel)
    {
        var gain = GainMapMath.Sample(map.Map, x, y, Side, Side);
        return GainMapMath.LogBoost(channel == 0 ? gain.R : channel == 1 ? gain.G : gain.B, map.Metadata.GetChannel(channel));
    }

    private async Task ApplyAsync(PreviewDocument document, Edit edit)
    {
        var edits = new ImageEditService(_transforms, new AlphaGuardrail());
        IDocumentCommand? command = edit switch
        {
            Edit.Rotate => edits.CreateRotate(document, 1),
            Edit.Flip => edits.CreateFlip(document, FlipAxis.Horizontal),
            Edit.Crop => edits.CreateCrop(document, new PixelRect(5, 9, 110, 101)).Command,
            Edit.Resize => new ResizeImageCommand(document.GetPayload<ImageDocState>(), 200, 200, 96, 96, ResampleFilter.Lanczos, _transforms),
            _ => null,
        };
        if (command is not null)
        {
            await document.UndoStack.ExecuteAsync(command);
        }
    }

    /// <summary>Writes an Ultra HDR JPEG: a bright picture with a smooth gain map.</summary>
    private async Task<string> WriteAsync(Kind kind, Func<int, byte>? value = null)
    {
        var (metadata, size, colour) = kind switch
        {
            Kind.FullSize => (Common, Side, false),
            Kind.Darkening => (new GainMapMetadata(new GainMapChannel(-1, 2.3, 1.4), 0, 2.3), Side / 4, false),
            Kind.AlwaysBrighter => (new GainMapMetadata(new GainMapChannel(0.5, 2.5), 0, 2.5), Side / 4, false),
            Kind.AlwaysDarker => (new GainMapMetadata(new GainMapChannel(-2, -0.5), 0, 2), Side / 4, false),
            Kind.Colour => (new GainMapMetadata(new GainMapChannel(0, 2), new GainMapChannel(-0.5, 1.5, 1.2), new GainMapChannel(0.2, 1), 0, 2), Side / 4, true),
            _ => (Common, Side / 4, false),
        };
        value ??= t => (byte)(110 + (t * 140 / (2 * size)));
        var map = ImageFrameBuffer.Create(size, size, colour ? PixelFormatKind.Bgra8Premultiplied : PixelFormatKind.Gray8);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var pixel = map.GetPixel(x, y);
                pixel.Fill(value(x + y));
                if (colour)
                {
                    pixel[3] = 255;
                }
            }
        }

        var path = Path.Combine(_folder, "photo.jpg");
        await using var stream = File.Create(path);
        await _codecs.EncodeAsync(
            [ImageFrameBuffer.CreateFilled(Side, Side, 235, 240, 250, 255)],
            stream,
            new ImageEncodeOptions(WellKnownFormatIds.Jpeg, 0.95) { GainMap = new GainMapImage(map, metadata) },
            TestContext.Current.CancellationToken);
        return path;
    }

    private async Task<DecodedImage> ReadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await _codecs.DecodeAsync(stream, WellKnownFormatIds.Jpeg, TestContext.Current.CancellationToken);
    }

    private Task<PreviewDocument> OpenAsync(string path)
        => new ImageEngine(_codecs, new OverlaySceneGraphFactory()).OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);

    private Task SaveAsync(PreviewDocument document, IOverlayRasterizer? rasterizer)
        => new DocumentPersistenceService(_codecs, rasterizer: rasterizer).SaveAsync(document, TestContext.Current.CancellationToken);
}
