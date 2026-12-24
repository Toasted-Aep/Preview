using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Scene3D.Export;

namespace PreviewClone.Scene3D.Tests.Export;

/// <summary>
/// A deterministic offline renderer: the top half encodes the request (time code, or the stereo eye through the sign of the
/// off-axis projection), the bottom half is a fixed blue, so orientation, timing and eye order survive any encode round trip.
/// </summary>
internal sealed class FakeRenderer : IScene3DRenderer
{
    public static readonly (byte R, byte G, byte B) Bottom = (30, 60, 200);

    public List<Scene3DOfflineRequest> Requests { get; } = [];

    public List<SceneSnapshot> Scenes { get; } = [];

    public List<ImageFrameBuffer> Outputs { get; } = [];

    public Func<Scene3DOfflineRequest, CancellationToken, Task>? BeforeRender { get; set; }

    public bool IsDisposed { get; private set; }

    public RendererBackend3D Backend => RendererBackend3D.Direct3D12Pbr;

    public ICanvasContent CanvasContent => throw new NotSupportedException("Offline test renderer.");

    public static (byte R, byte G, byte B) TopColor(Scene3DOfflineRequest request)
    {
        if (request.ProjectionOverride is { } projection)
        {
            return projection.M31 > 0 ? ((byte)220, (byte)40, (byte)40) : ((byte)40, (byte)200, (byte)60);
        }

        return ((byte)Math.Clamp(30 + (request.TimeCode * 20), 0, 255), 120, 60);
    }

    public bool IsAvailable(RendererBackend3D backend, out string? reason)
    {
        reason = null;
        return true;
    }

    public void SetScene(SceneSnapshot snapshot) => Scenes.Add(snapshot);

    public void ApplyChange(SceneChange change, SceneSnapshot snapshot) => Scenes.Add(snapshot);

    public void Render(Scene3DFrameRequest request) => throw new NotSupportedException();

    public ScenePickResult? Pick(PointD pixel, PickMode mode) => null;

    public async Task<ImageFrameBuffer> RenderToImageAsync(Scene3DOfflineRequest request, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (BeforeRender is not null)
        {
            await BeforeRender(request, ct);
        }

        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        var frame = Draw(request);
        Outputs.Add(frame);
        return frame;
    }

    public void Dispose() => IsDisposed = true;

    private static ImageFrameBuffer Draw(Scene3DOfflineRequest request)
    {
        var top = TopColor(request);
        if (request.OutputFormat == PixelFormatKind.Rgba16Float)
        {
            var hdr = ImageFrameBuffer.Create(request.Width, request.Height, PixelFormatKind.Rgba16Float);
            for (var y = 0; y < request.Height; y++)
            {
                var row = hdr.GetRow(y);
                var (r, g, b) = y < request.Height / 2 ? (top.R / 255f, top.G / 255f, top.B / 255f) : (2.5f, 0.5f, 0.25f);
                for (var x = 0; x < request.Width; x++)
                {
                    var o = x * 8;
                    BitConverter.TryWriteBytes(row[o..], (Half)r);
                    BitConverter.TryWriteBytes(row[(o + 2)..], (Half)g);
                    BitConverter.TryWriteBytes(row[(o + 4)..], (Half)b);
                    BitConverter.TryWriteBytes(row[(o + 6)..], (Half)1f);
                }
            }

            return hdr;
        }

        var frame = ImageFrameBuffer.Create(request.Width, request.Height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < request.Height; y++)
        {
            var row = frame.GetRow(y);
            var upper = y < request.Height / 2;
            var (r, g, b) = upper ? top : Bottom;
            var a = !upper && request.TransparentBackground ? (byte)0 : (byte)255;
            for (var x = 0; x < request.Width; x++)
            {
                row[x * 4] = a == 0 ? (byte)0 : b;
                row[(x * 4) + 1] = a == 0 ? (byte)0 : g;
                row[(x * 4) + 2] = a == 0 ? (byte)0 : r;
                row[(x * 4) + 3] = a;
            }
        }

        return frame;
    }
}

/// <summary>Hands out <see cref="FakeRenderer"/>s and remembers them.</summary>
internal sealed class FakeRendererFactory : IScene3DRendererFactory
{
    public List<FakeRenderer> Created { get; } = [];

    public Action<FakeRenderer>? OnCreate { get; set; }

    public bool IsAvailable(RendererBackend3D backend, out string? reason)
    {
        reason = null;
        return true;
    }

    public IScene3DRenderer Create(RendererBackend3D backend = RendererBackend3D.Direct3D12Pbr)
    {
        var renderer = new FakeRenderer();
        OnCreate?.Invoke(renderer);
        Created.Add(renderer);
        return renderer;
    }
}

/// <summary>The overlay graph the PDF engine needs to open a document (no markup in these tests).</summary>
internal sealed class InMemoryOverlayFactory : PreviewClone.Core.Abstractions.Overlay.IOverlaySceneGraphFactory
{
    public PreviewClone.Core.Abstractions.Overlay.IOverlaySceneGraph Create(DocumentKind kind) => new PreviewClone.Core.Abstractions.Overlay.InMemoryOverlaySceneGraph();
}

/// <summary>Shared fixtures and helpers of the export tests.</summary>
internal static class ExportTestSupport
{
    /// <summary>An animated cube, a standard camera and an Immersive camera (10 time codes per second, 0…10).</summary>
    public const string SceneUsda = """
        #usda 1.0
        (
            defaultPrim = "World"
            upAxis = "Y"
            metersPerUnit = 0.01
            startTimeCode = 0
            endTimeCode = 10
            timeCodesPerSecond = 10
        )

        def Xform "World"
        {
            def Xform "Mover"
            {
                double3 xformOp:translate.timeSamples = {
                    0: (-2, 0, 0),
                    10: (2, 0, 0),
                }
                uniform token[] xformOpOrder = ["xformOp:translate"]

                def Mesh "Box"
                {
                    int[] faceVertexCounts = [4, 4, 4, 4, 4, 4]
                    int[] faceVertexIndices = [0, 1, 3, 2, 2, 3, 5, 4, 4, 5, 7, 6, 6, 7, 1, 0, 1, 7, 5, 3, 6, 0, 2, 4]
                    point3f[] points = [(-1, -1, 1), (1, -1, 1), (-1, 1, 1), (1, 1, 1), (-1, 1, -1), (1, 1, -1), (-1, -1, -1), (1, -1, -1)]
                    color3f[] primvars:displayColor = [(0.9, 0.5, 0.1)]
                    uniform token subdivisionScheme = "none"
                }
            }

            def Camera "Cam"
            {
                float focalLength = 35
                float horizontalAperture = 36
                float verticalAperture = 24
                float2 clippingRange = (0.1, 1000)
                double3 xformOp:translate = (0, 0, 12)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def Camera "Stereo"
            {
                float focalLength = 35
                float horizontalAperture = 36
                float verticalAperture = 27
                float2 clippingRange = (0.1, 1000)
                float focusDistance = 12
                custom bool previewClone:immersive = true
                custom double previewClone:interpupillaryDistance = 63
                custom double previewClone:convergenceDistance = 12
                custom int2 previewClone:resolution = (128, 96)
                double3 xformOp:translate = (0, 0, 12)
                uniform token[] xformOpOrder = ["xformOp:translate"]
            }

            def DistantLight "Key"
            {
                float inputs:intensity = 2
            }
        }
        """;

    private static readonly Lazy<ImageCodecRegistry> s_codecs = new(() => new ImageCodecRegistry());
    private static readonly Lazy<ServiceProvider> s_pdf = new(() => new ServiceCollection()
        .AddSingleton<PreviewClone.Core.Abstractions.Overlay.IOverlaySceneGraphFactory, InMemoryOverlayFactory>()
        .AddPreviewClonePdf()
        .BuildServiceProvider());

    /// <summary>Gets the real Imaging codecs.</summary>
    public static IImageCodecRegistry Codecs => s_codecs.Value;

    /// <summary>Gets the real PDF document factory.</summary>
    public static IPdfDocumentFactory PdfFactory => s_pdf.Value.GetRequiredService<IPdfDocumentFactory>();

    /// <summary>Gets the real PDF engine.</summary>
    public static IPdfEngine PdfEngine => s_pdf.Value.GetRequiredService<IPdfEngine>();

    /// <summary>Opens <see cref="SceneUsda"/> natively (skips without the native engine).</summary>
    public static async Task<(Scene3DEngine Engine, PreviewDocument Document, Scene3DSession Session)> OpenSceneAsync(TempDirectory temp, string usda = SceneUsda)
    {
        var engine = NativeTestEnvironment.CreateEngine();
        NativeTestEnvironment.RequireNative(engine);
        var path = temp.Write("scene.usda", usda);
        var (document, session) = await NativeTestEnvironment.OpenAsync(engine, path);
        return (engine, document, session);
    }

    /// <summary>Creates a service over a fake renderer and the real codecs and PDF engine.</summary>
    public static Scene3DExportService CreateService(FakeRendererFactory factory, IScene3DEngine? engine = null)
        => new(factory, Codecs, PdfFactory, engine);

    /// <summary>A front view of the scene.</summary>
    public static CameraState FrontCamera() => new(new Vector3(0, 0, 12), Vector3.Zero, Vector3.UnitY, 0.8f, 0.1f, 1000f);

    /// <summary>Asserts a BGRA pixel matches a colour within a tolerance.</summary>
    public static void AssertColor(ImageFrameBuffer frame, int x, int y, (byte R, byte G, byte B) expected, int tolerance)
    {
        var pixel = frame.GetPixel(x, y);
        var actual = (R: pixel[2], G: pixel[1], B: pixel[0]);
        Assert.True(
            Math.Abs(actual.R - expected.R) <= tolerance && Math.Abs(actual.G - expected.G) <= tolerance && Math.Abs(actual.B - expected.B) <= tolerance,
            $"Pixel ({x},{y}) is {actual}, expected {expected} ± {tolerance}.");
    }

    /// <summary>Converts any decoded frame to BGRA8 for pixel checks.</summary>
    public static ImageFrameBuffer ToBgra(ImageFrameBuffer frame)
        => frame.Format is PixelFormatKind.Bgra8Premultiplied or PixelFormatKind.Bgra8Straight
            ? frame
            : new PreviewClone.Imaging.Transforms.ImageTransformService().ConvertFormat(frame, PixelFormatKind.Bgra8Premultiplied);

    /// <summary>Opens a PDF with the real engine.</summary>
    public static Task<PreviewDocument> OpenPdfAsync(string path)
        => PdfEngine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, TestContext.Current.CancellationToken);
}
