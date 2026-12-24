using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Scene3D;
using PreviewClone.Scene3D.Export.Heif;
using PreviewClone.Scene3D.Export.MediaFoundation;

namespace PreviewClone.SampleGen;

/// <summary>
/// <c>--verify-m4-exports &lt;folder&gt; [nativeDir]</c>: reads back every file the App's 3D Export sheet wrote (M4-DESIGN §10):
/// USD/USDA/USDC/USDZ reopen through the scene layer, images decode through the Imaging codecs, PDFs render through PDFium,
/// MP4/MOV are probed and decoded by the Media Foundation source reader, and spatial HEIC files are parsed (ster group) and
/// both eyes decoded by the Media Foundation HEVC decoder.
/// </summary>
internal static class M4ExportVerifier
{
    /// <summary>Verifies every export in a folder.</summary>
    /// <param name="args">The folder and an optional native engine folder.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        var folder = Path.GetFullPath(args.Length > 0 ? args[0] : ".");
        var native = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine("native", "Preview3DEngine", "bin", "win-x64"));
        await using var services = new ServiceCollection().AddPreviewCloneOverlay().AddPreviewClonePdf().AddPreviewCloneImaging().BuildServiceProvider();
        var codecs = services.GetRequiredService<IImageCodecRegistry>();
        var pdf = services.GetRequiredService<IPdfEngine>();
        using var engine = new Scene3DEngine(new Scene3DEngineOptions { NativeDirectory = native }, null, null);
        var failures = 0;
        var checkedFiles = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var relative = Path.GetRelativePath(folder, path);
            if (relative.Contains("_unpacked", StringComparison.OrdinalIgnoreCase) && extension is not (".usda" or ".usdc" or ".usd"))
            {
                continue;
            }

            try
            {
                string? summary = extension switch
                {
                    ".usd" or ".usda" or ".usdc" or ".usdz" => await UsdAsync(engine, path),
                    ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".exr" => await ImageAsync(codecs, path),
                    ".heic" => await HeicAsync(codecs, path),
                    ".pdf" => await PdfAsync(pdf, path),
                    ".mp4" or ".mov" => Movie(path),
                    _ => null,
                };
                if (summary is not null)
                {
                    checkedFiles++;
                    Console.WriteLine($"OK   {relative}: {summary}");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures++;
                checkedFiles++;
                Console.Error.WriteLine($"FAIL {relative}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"{checkedFiles} file(s) read back, {failures} failure(s).");
        return failures == 0 && checkedFiles > 0 ? 0 : 1;
    }

    private static async Task<string> UsdAsync(Scene3DEngine engine, string path)
    {
        var document = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, CancellationToken.None);
        try
        {
            var session = engine.GetSession(document);
            var s = session.Snapshot;
            if (s.Prims.Count == 0 || (s.Meshes.Count == 0 && s.SplatClouds.Count == 0 && s.Volumes.Count == 0))
            {
                throw new InvalidDataException("the stage has no renderable content");
            }

            var textured = s.Materials.Count(m => m.BaseColorTexture is not null);
            return string.Create(CultureInfo.InvariantCulture,
                $"reopened: {s.Prims.Count} prims, {s.Meshes.Count} meshes, {s.SplatClouds.Sum(c => c.Count)} splats, {textured} textured materials, {session.Warnings.Count} warnings");
        }
        finally
        {
            await document.DisposeAsync();
        }
    }

    private static async Task<string> ImageAsync(IImageCodecRegistry codecs, string path)
    {
        await using var stream = File.OpenRead(path);
        var decoded = await codecs.DecodeAsync(stream, Path.GetExtension(path), CancellationToken.None);
        var frame = decoded.Frames[0];
        return string.Create(CultureInfo.InvariantCulture, $"decoded {frame.Width}x{frame.Height} {frame.Format}, {Describe(frame)}");
    }

    private static async Task<string> HeicAsync(IImageCodecRegistry codecs, string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        var heif = HeifFileReader.Read(bytes);
        if (heif.Groups.FirstOrDefault(g => g.Type == "ster") is not { } stereo)
        {
            return await ImageAsync(codecs, path);
        }

        if (!HevcFrameDecoder.IsAvailable(out var reason))
        {
            return $"spatial: ster group {string.Join(",", stereo.EntityIds)} parsed (decode skipped: {reason})";
        }

        var eyes = new List<string>();
        foreach (var id in stereo.EntityIds)
        {
            var ispe = heif.GetProperty(id, "ispe") ?? throw new InvalidDataException($"item {id} has no ispe");
            var (width, height) = ((int)IsoBmff.U32(ispe.Payload, 4), (int)IsoBmff.U32(ispe.Payload, 8));
            var configuration = HevcDecoderConfiguration.Parse(heif.GetProperty(id, "hvcC")!.Payload);
            var frame = HevcFrameDecoder.Decode(configuration, heif.ReadItemData(bytes, id), width, height);
            eyes.Add(string.Create(CultureInfo.InvariantCulture, $"eye {id} {frame.Width}x{frame.Height} {Describe(frame)}"));
        }

        return $"spatial HEIC: brands {string.Join(",", heif.CompatibleBrands)}, ster group [{string.Join(",", stereo.EntityIds)}], {string.Join("; ", eyes)}";
    }

    private static async Task<string> PdfAsync(IPdfEngine engine, string path)
    {
        var document = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, CancellationToken.None);
        try
        {
            var handle = engine.GetHandle(document);
            var page = await handle.RenderAsync(new PdfRenderRequest(0, 0.5, null, PdfRenderRequest.DefaultDisplayFlags, PdfRenderPurpose.Display));
            return string.Create(CultureInfo.InvariantCulture, $"{handle.PageCount} page(s), page 1 rendered {page.Width}x{page.Height}, {Describe(page)}");
        }
        finally
        {
            await document.DisposeAsync();
        }
    }

    private static string Movie(string path)
    {
        var probe = MediaFoundationVideoReader.Probe(path, decodeFrames: 2);
        var brand = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path).AsSpan(8, 4));
        if (probe.FrameCount == 0 || probe.DecodedFrames.Count == 0)
        {
            throw new InvalidDataException("no frames decoded");
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"Media Foundation: ftyp '{brand}', {probe.Width}x{probe.Height} @ {probe.FramesPerSecond:0.##} fps, {probe.FrameCount} frames, first frame {Describe(probe.DecodedFrames[0])}");
    }

    private static string Describe(ImageFrameBuffer frame)
    {
        // Mean of the 8-bit channels (or the raw bytes for wider formats): a blank render would show as a flat value.
        var bytes = frame.Pixels;
        double sum = 0;
        var step = Math.Max(1, bytes.Length / 65536);
        var count = 0;
        for (var i = 0; i < bytes.Length; i += step)
        {
            sum += bytes[i];
            count++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"mean byte {sum / Math.Max(count, 1):0.#}");
    }
}
