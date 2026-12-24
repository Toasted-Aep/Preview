using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Export.Tests;

/// <summary>
/// Finish step "per-frame image markup": markup drawn on individual frames of a GIF and pages of a TIFF is burned into
/// exactly those frames by Save and Export, and the files are re-decoded with the real WIC / Magick codecs to check every
/// frame's pixels, the frame count and order, GIF delays and per-page resolution. HDR frames get linearised markup.
/// </summary>
public sealed class MultiFrameMarkupRoundTripTests : IDisposable
{
    private static readonly ColorRgba Red = new(255, 0, 0, 255);
    private static readonly ColorRgba Blue = new(0, 0, 255, 255);

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();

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

    private static RectangleItem Box(int frame, RectD rect, ColorRgba fill)
        => new() { PageIndex = frame, Rect = rect, Style = OverlayStyle.Default with { StrokeWidth = 0, FillColor = fill } };

    private static byte[] Bgra(ImageFrameBuffer frame, int x, int y) => frame.GetPixel(x, y).ToArray();

    private static byte[] Opaque(byte r, byte g, byte b) => [b, g, r, 255];

    private async Task<DecodedImage> DecodeAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await _codecs.DecodeAsync(stream, _codecs.FindByExtension(Path.GetExtension(path))?.Id, default);
    }

    private async Task<string> WriteSourceAsync(string name, IReadOnlyList<ImageFrameBuffer> frames, string formatId)
    {
        var path = Path.Combine(_folder, name);
        await using var stream = File.Create(path);
        await _codecs.EncodeAsync(frames, stream, new ImageEncodeOptions(formatId), default);
        return path;
    }

    private static ImageFrameBuffer Solid(int w, int h, byte r, byte g, byte b, double dpi = 96, int? delayMs = null)
    {
        var frame = ImageFrameBuffer.CreateFilled(w, h, b, g, r, 255);
        frame.DpiX = dpi;
        frame.DpiY = dpi;
        frame.FrameDelay = delayMs is { } d ? TimeSpan.FromMilliseconds(d) : null;
        return frame;
    }

    private static PreviewDocument Open(string path, DecodedImage decoded, out OverlaySceneGraph graph)
    {
        graph = new OverlaySceneGraph(DocumentKind.Image);
        var first = decoded.Frames[0];
        var image = new ImageDocState(decoded.Frames) { SourceFormatId = decoded.Format.Id, SourceHasAlpha = decoded.HasAlpha, DpiX = first.DpiX, DpiY = first.DpiY };
        return new PreviewDocument(image, path, graph);
    }

    [Fact]
    public async Task Gif_MarkupOnFrames1And3_IsBurnedIntoThoseFramesOnly_DelaysKept()
    {
        var source = await WriteSourceAsync(
            "anim.gif",
            [Solid(24, 16, 255, 255, 255, delayMs: 100), Solid(24, 16, 255, 255, 0, delayMs: 200), Solid(24, 16, 0, 255, 255, delayMs: 300), Solid(24, 16, 0, 255, 0, delayMs: 400)],
            WellKnownFormatIds.Gif);
        var doc = Open(source, await DecodeAsync(source), out var graph);
        Assert.Equal(4, doc.GetPayload<ImageDocState>().Frames.Count);
        graph.Add(Box(1, new RectD(2, 2, 8, 6), Red));
        graph.Add(Box(3, new RectD(12, 6, 8, 6), Blue));
        await TestDocs.MakeDirtyAsync(doc);
        var rasterizer = new CpuMarkupRasterizer();

        await new DocumentPersistenceService(_codecs, rasterizer: rasterizer).SaveAsync(doc, default);

        Assert.Equal([1, 3], rasterizer.Rasterized.Order());
        var saved = await DecodeAsync(source);
        Assert.Equal(WellKnownFormatIds.Gif, saved.Format.Id);
        Assert.Equal(4, saved.Frames.Count);
        Assert.Equal(
            new TimeSpan?[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(400) },
            saved.Frames.Select(f => f.FrameDelay));

        // Frame 0 and 2: untouched everywhere (order kept: white, yellow, cyan, green backgrounds).
        Assert.Equal(Opaque(255, 255, 255), Bgra(saved.Frames[0], 4, 4));
        Assert.Equal(Opaque(255, 255, 255), Bgra(saved.Frames[0], 15, 8));
        Assert.Equal(Opaque(0, 255, 255), Bgra(saved.Frames[2], 4, 4));
        Assert.Equal(Opaque(0, 255, 255), Bgra(saved.Frames[2], 15, 8));

        // Frame 1: red box only; frame 3: blue box only.
        Assert.Equal(Opaque(255, 0, 0), Bgra(saved.Frames[1], 4, 4));
        Assert.Equal(Opaque(255, 255, 0), Bgra(saved.Frames[1], 15, 8));
        Assert.Equal(Opaque(255, 255, 0), Bgra(saved.Frames[1], 22, 14));
        Assert.Equal(Opaque(0, 0, 255), Bgra(saved.Frames[3], 15, 8));
        Assert.Equal(Opaque(0, 255, 0), Bgra(saved.Frames[3], 4, 4));
        Assert.Equal(Opaque(0, 255, 0), Bgra(saved.Frames[3], 22, 1));
    }

    [Fact]
    public async Task Tiff_MarkupOnPages1And3_IsBurnedPerPage_SizesAndResolutionsKept()
    {
        var source = await WriteSourceAsync(
            "scan.tif",
            [Solid(24, 16, 255, 255, 255, dpi: 72), Solid(20, 20, 230, 230, 230, dpi: 150), Solid(16, 24, 200, 200, 200, dpi: 300)],
            WellKnownFormatIds.Tiff);
        var decoded = await DecodeAsync(source);
        Assert.Equal([72.0, 150.0, 300.0], decoded.Frames.Select(f => Math.Round(f.DpiX)));
        var doc = Open(source, decoded, out var graph);
        graph.Add(Box(0, new RectD(1, 1, 6, 6), Red));   // page 1
        graph.Add(Box(2, new RectD(8, 16, 6, 6), Blue)); // page 3, below page 1's height: uses page 3's own size
        await TestDocs.MakeDirtyAsync(doc);
        var rasterizer = new CpuMarkupRasterizer();

        await new DocumentPersistenceService(_codecs, rasterizer: rasterizer).SaveAsync(doc, default);

        Assert.Equal([0, 2], rasterizer.Rasterized.Order());
        var saved = await DecodeAsync(source);
        Assert.Equal(3, saved.Frames.Count);
        Assert.Equal([(24, 16), (20, 20), (16, 24)], saved.Frames.Select(f => (f.Width, f.Height)));
        Assert.Equal([72.0, 150.0, 300.0], saved.Frames.Select(f => Math.Round(f.DpiX)));
        Assert.Equal(Opaque(255, 0, 0), Bgra(saved.Frames[0], 3, 3));
        Assert.Equal(Opaque(255, 255, 255), Bgra(saved.Frames[0], 12, 12));
        Assert.Equal(Opaque(230, 230, 230), Bgra(saved.Frames[1], 3, 3));
        Assert.Equal(Opaque(230, 230, 230), Bgra(saved.Frames[1], 10, 18));
        Assert.Equal(Opaque(0, 0, 255), Bgra(saved.Frames[2], 10, 18));
        Assert.Equal(Opaque(200, 200, 200), Bgra(saved.Frames[2], 3, 3));
    }

    [Fact]
    public async Task Export_MultiFrameTarget_BurnsEveryFrame_SingleFrameTarget_UsesTheActiveFrame()
    {
        var source = await WriteSourceAsync(
            "loop.gif",
            [Solid(12, 12, 255, 255, 255, delayMs: 50), Solid(12, 12, 255, 255, 0, delayMs: 60), Solid(12, 12, 0, 255, 255, delayMs: 70), Solid(12, 12, 0, 255, 0, delayMs: 80)],
            WellKnownFormatIds.Gif);
        var doc = Open(source, await DecodeAsync(source), out var graph);
        graph.Add(Box(1, new RectD(0, 0, 6, 6), Red));
        graph.Add(Box(3, new RectD(6, 6, 6, 6), Blue));
        var export = new ExportService(_codecs, rasterizer: new CpuMarkupRasterizer());

        var tiff = Path.Combine(_folder, "loop.tif");
        Assert.True((await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Tiff, tiff), null, default)).Succeeded);
        var pages = (await DecodeAsync(tiff)).Frames;
        Assert.Equal(4, pages.Count);
        Assert.Equal(Opaque(255, 255, 255), Bgra(pages[0], 2, 2));
        Assert.Equal(Opaque(255, 0, 0), Bgra(pages[1], 2, 2));
        Assert.Equal(Opaque(0, 255, 255), Bgra(pages[2], 9, 9));
        Assert.Equal(Opaque(0, 0, 255), Bgra(pages[3], 9, 9));

        doc.ViewState.ActiveIndex = 3;
        var png = Path.Combine(_folder, "frame.png");
        Assert.True((await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, png), null, default)).Succeeded);
        var single = Assert.Single((await DecodeAsync(png)).Frames);
        Assert.Equal(Opaque(0, 0, 255), Bgra(single, 9, 9));
        Assert.Equal(Opaque(0, 255, 0), Bgra(single, 2, 2));
    }

    [Fact]
    public async Task HdrFrames_GetLinearisedMarkupPerFrame()
    {
        static ImageFrameBuffer Hdr(float value)
        {
            var frame = ImageFrameBuffer.Create(8, 8, PixelFormatKind.Rgba16Float);
            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var px = frame.GetPixel(x, y);
                    BinaryPrimitives.WriteHalfLittleEndian(px, (Half)value);
                    BinaryPrimitives.WriteHalfLittleEndian(px[2..], (Half)value);
                    BinaryPrimitives.WriteHalfLittleEndian(px[4..], (Half)value);
                    BinaryPrimitives.WriteHalfLittleEndian(px[6..], (Half)1f);
                }
            }

            return frame;
        }

        static float Channel(ImageFrameBuffer frame, int x, int y, int channel) => (float)BinaryPrimitives.ReadHalfLittleEndian(frame.GetPixel(x, y)[(channel * 2)..]);

        var graph = new OverlaySceneGraph(DocumentKind.Image);
        var image = new ImageDocState([Hdr(3f), Hdr(3f)]) { SourceFormatId = WellKnownFormatIds.Tiff, IsHdrContent = true, PeakHeadroom = 4 };
        var doc = new PreviewDocument(image, Path.Combine(_folder, "hdr.tif"), graph);
        graph.Add(Box(1, new RectD(0, 0, 4, 8), Red));
        graph.Add(Box(1, new RectD(4, 0, 4, 8), new ColorRgba(188, 0, 0, 255)));
        var codecs = new FakeCodecRegistry(TestDocs.Tiff with { SupportsHdr = true, BitDepths = [8, 16, 32] });
        var export = new ExportService(codecs, rasterizer: new CpuMarkupRasterizer());

        Assert.True((await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Tiff, Path.Combine(_folder, "out.tif"), BitDepth: 16), null, default)).Succeeded);

        var frames = Assert.Single(codecs.Encodes).Frames;
        Assert.Equal(PixelFormatKind.Rgba16Float, frames[1].Format);
        Assert.Equal(3f, Channel(frames[0], 1, 1, 0)); // frame 0 has no markup: the HDR value survives
        Assert.Equal(1f, Channel(frames[1], 1, 1, 0)); // #FF0000 lands at SDR-white red, as on an 8-bit image
        Assert.Equal(0f, Channel(frames[1], 1, 1, 1));
        Assert.Equal((float)ColorSpaces.SrgbToLinear(188 / 255.0), Channel(frames[1], 6, 1, 0), 2e-3f); // decoded, not the raw 0.737
    }

    /// <summary>
    /// A CPU stand-in for the App's Win2D rasterizer: fills the closed figures of the <see cref="OverlayGeometryBuilder"/>
    /// primitives of the requested frame (even-odd at pixel centres) on 8-bit frames, and records which frames it drew.
    /// </summary>
    private sealed class CpuMarkupRasterizer : IOverlayRasterizer
    {
        public List<int> Rasterized { get; } = [];

        public bool HasMarkup(PreviewDocument document, int frameIndex)
            => document.Overlay is OverlaySceneGraph graph && graph.GetItemsOnPage(frameIndex).Count > 0;

        public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
        {
            Assert.False(frame.Format.IsFloatingPoint(), "Float frames must reach the rasterizer as an 8-bit sRGB layer.");
            Rasterized.Add(frameIndex);
            var drawing = OverlayGeometryBuilder.Default.BuildPage((OverlaySceneGraph)document.Overlay, frameIndex, OverlayRenderContext.ForImage(frame.Width, frame.Height));
            var output = frame.Clone();
            foreach (var primitive in drawing.Primitives)
            {
                if (primitive is PathPrimitive { Fill: { } fill } path)
                {
                    var figures = path.Path.Flatten(0.05).Where(f => f.Points.Count > 2).Select(f => f.Points).ToArray();
                    for (var y = 0; y < output.Height; y++)
                    {
                        for (var x = 0; x < output.Width; x++)
                        {
                            if (figures.Aggregate(false, (inside, figure) => inside ^ Contains(figure, x + 0.5, y + 0.5)))
                            {
                                var px = output.GetPixel(x, y);
                                px[0] = fill.B;
                                px[1] = fill.G;
                                px[2] = fill.R;
                                px[3] = 255;
                            }
                        }
                    }
                }
            }

            return Task.FromResult(output);
        }

        private static bool Contains(IReadOnlyList<PointD> polygon, double x, double y)
        {
            var inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var (a, b) = (polygon[i], polygon[j]);
                if ((a.Y > y) != (b.Y > y) && x < ((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X)
                {
                    inside = !inside;
                }
            }

            return inside;
        }
    }
}
