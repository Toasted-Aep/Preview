using System.Buffers.Binary;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Model;

namespace PreviewClone.App;

/// <summary>
/// Scripted check of per-frame image markup and HDR markup colours (test switch <c>--frame-markup-steps frames|hdr</c>). It
/// runs the same undoable overlay commands the markup tools run (scoped to their frame exactly as the presenter scopes
/// them), never synthesised mouse or keyboard input, exports a copy into the data root through the App's own export bus
/// and Win2D rasterizer, and logs each check (<c>FRAMEMK &lt;step&gt; …</c>) so a driver script can verify and capture.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The pause between steps, long enough for the canvas, the sidebar thumbnails and a window capture.</summary>
    private const int FrameMarkupStepDelayMilliseconds = 1500;

    private static readonly ColorRgba FrameMarkupRed = new(255, 0, 0, 255);
    private static readonly ColorRgba FrameMarkupBlue = new(0, 0x7A, 0xFF, 255);

    /// <summary>Applies <c>--frame-markup-steps</c> to the startup image.</summary>
    /// <param name="switches">The command-line switches.</param>
    private void ApplyFrameMarkupSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("frame-markup-steps", out var scenario) || string.IsNullOrWhiteSpace(scenario))
        {
            return;
        }

        RunGuarded(
            async () =>
            {
                await WaitForStartupDocumentAsync();
                await Task.Delay(FrameMarkupStepDelayMilliseconds * 2);
                if (ViewModel.ActiveDocument is not { Payload: ImageDocState image, Overlay: OverlaySceneGraph graph } doc)
                {
                    _logger.LogWarning("FRAMEMK: no image with an overlay scene graph is open.");
                    return;
                }

                switch (scenario.Trim().ToLowerInvariant())
                {
                    case "frames":
                        await RunFrameMarkupStepsAsync(doc, image, graph);
                        break;
                    case "frames-save":
                        await RunFrameMarkupStepsAsync(doc, image, graph);
                        await RunFrameMarkupSaveCheckAsync(doc, image);
                        break;
                    case "hdr":
                        await RunHdrMarkupStepsAsync(doc, image, graph);
                        break;
                    default:
                        _logger.LogWarning("FRAMEMK: unknown scenario \"{Scenario}\" (frames|hdr).", scenario);
                        break;
                }
            },
            "Frame markup steps");
    }

    /// <summary>Executes <paramref name="items"/> as one undoable Add on <paramref name="frame"/>, with that frame shown (like drawing there).</summary>
    private async Task AddOnFrameAsync(PreviewDocument doc, OverlaySceneGraph graph, int frame, string description, params OverlayItem[] items)
    {
        doc.ViewState.ActiveIndex = frame;
        await Task.Delay(FrameMarkupStepDelayMilliseconds);
        var command = new AddOverlayItemsCommand(graph, items.Select(i => i with { PageIndex = frame }), select: false, description: description);
        await doc.UndoStack.ExecuteAsync(ImageFrameMarkup.ScopeToFrame(doc, command));
    }

    private static RectangleItem FrameBox(RectD rect, ColorRgba stroke, ColorRgba? fill = null, double width = 6)
        => new() { Rect = rect, Style = OverlayStyle.Default with { StrokeColor = stroke, StrokeWidth = width, FillColor = fill } };

    private async Task RunFrameMarkupStepsAsync(PreviewDocument doc, ImageDocState image, OverlaySceneGraph graph)
    {
        if (image.Frames.Count < 4)
        {
            _logger.LogWarning("FRAMEMK: the frames scenario needs an image with at least 4 frames ({Count}).", image.Frames.Count);
            return;
        }

        var w = image.Frames[1].Width;
        var h = image.Frames[1].Height;
        await AddOnFrameAsync(doc, graph, 1, "Rectangle", FrameBox(new RectD(w * 0.10, h * 0.15, w * 0.45, h * 0.45), FrameMarkupRed, FrameMarkupRed));
        await AddOnFrameAsync(
            doc,
            graph,
            3,
            "Oval",
            new OvalItem { Rect = new RectD(w * 0.45, h * 0.35, w * 0.45, h * 0.50), Style = OverlayStyle.Default with { StrokeColor = FrameMarkupBlue, StrokeWidth = 8 } },
            new ArrowItem { Start = new PointD(w * 0.15, h * 0.85), End = new PointD(w * 0.45, h * 0.60), Style = OverlayStyle.Default with { StrokeColor = FrameMarkupBlue, StrokeWidth = 6 } });
        _logger.LogInformation(
            "FRAMEMK added: items per frame = {Counts}.",
            string.Join(",", Enumerable.Range(0, image.Frames.Count).Select(i => graph.GetItemsOnPage(i).Count)));

        // Undo from another frame switches to the frame the change belongs to; redo does the same.
        doc.ViewState.ActiveIndex = 0;
        await Task.Delay(FrameMarkupStepDelayMilliseconds);
        await doc.UndoStack.UndoAsync();
        var afterUndo = (Active: doc.ViewState.ActiveIndex, OnFrame3: graph.GetItemsOnPage(3).Count);
        doc.ViewState.ActiveIndex = 0;
        await Task.Delay(FrameMarkupStepDelayMilliseconds);
        await doc.UndoStack.RedoAsync();
        var afterRedo = (Active: doc.ViewState.ActiveIndex, OnFrame3: graph.GetItemsOnPage(3).Count);
        var undoOk = afterUndo == (3, 0) && afterRedo == (3, 2);
        _logger.LogInformation("FRAMEMK undo-switch {Result}: after undo active={UndoActive} frame3Items={UndoItems}; after redo active={RedoActive} frame3Items={RedoItems}.", undoOk ? "OK" : "FAILED", afterUndo.Active, afterUndo.OnFrame3, afterRedo.Active, afterRedo.OnFrame3);

        // Export a GIF copy through the App's export bus (Win2D rasterizer) and check every frame's pixels.
        if (_services.GetRequiredService<EngineServices>() is { ExportService: { } export, CodecRegistry: { } codecs })
        {
            var target = Path.Combine(_services.GetRequiredService<AppPaths>().Root, "frame-markup-export.gif");
            var result = await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Gif, target), null, CancellationToken.None);
            DecodedImage decoded;
            await using (var stream = File.OpenRead(target))
            {
                decoded = await codecs.DecodeAsync(stream, WellKnownFormatIds.Gif, CancellationToken.None);
            }

            var probe = (X: (int)(w * 0.30), Y: (int)(h * 0.35)); // inside frame 1's filled red box
            var report = string.Join(" ", decoded.Frames.Select((f, i) => $"f{i}={Rgb(f, probe.X, probe.Y)}"));
            var redOnlyOnFrame1 = decoded.Frames.Count == image.Frames.Count
                && IsRed(decoded.Frames[1], probe.X, probe.Y)
                && !IsRed(decoded.Frames[0], probe.X, probe.Y) && !IsRed(decoded.Frames[2], probe.X, probe.Y) && !IsRed(decoded.Frames[3], probe.X, probe.Y);
            _logger.LogInformation(
                "FRAMEMK export {Result}: {Status}, {Count} frames, delays {Delays} ms, probe ({X},{Y}) {Report}.",
                redOnlyOnFrame1 ? "OK" : "FAILED",
                result.Status,
                decoded.Frames.Count,
                string.Join("/", decoded.Frames.Select(f => f.FrameDelay?.TotalMilliseconds ?? 0)),
                probe.X,
                probe.Y,
                report);
        }

        doc.ViewState.ActiveIndex = 1;
        _logger.LogInformation("FRAMEMK ready (frame 2 of {Count} shown).", image.Frames.Count);
    }

    private async Task RunHdrMarkupStepsAsync(PreviewDocument doc, ImageDocState image, OverlaySceneGraph graph)
    {
        var frame = image.Frames[0];
        var w = frame.Width;
        var h = frame.Height;
        var mid = new ColorRgba(0xBC, 0x40, 0x40, 255);
        await AddOnFrameAsync(
            doc,
            graph,
            0,
            "Rectangles",
            FrameBox(new RectD(w * 0.08, h * 0.10, w * 0.30, h * 0.30), FrameMarkupRed, FrameMarkupRed),
            FrameBox(new RectD(w * 0.45, h * 0.10, w * 0.30, h * 0.30), mid, mid),
            FrameBox(new RectD(w * 0.55, h * 0.45, w * 0.35, h * 0.40), FrameMarkupRed, width: 8));
        _logger.LogInformation("FRAMEMK hdr added (format {Format}, HDR {Hdr}, headroom {Headroom}).", frame.Format, image.IsHdrContent, image.PeakHeadroom);

        if (_services.GetRequiredService<EngineServices>() is { ExportService: { } export, CodecRegistry: { } codecs })
        {
            var target = Path.Combine(_services.GetRequiredService<AppPaths>().Root, "hdr-markup-export.exr");
            var result = await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.OpenExr, target, BitDepth: 16), null, CancellationToken.None);
            DecodedImage decoded;
            await using (var stream = File.OpenRead(target))
            {
                decoded = await codecs.DecodeAsync(stream, WellKnownFormatIds.OpenExr, CancellationToken.None);
            }

            var written = decoded.Frames[0];
            var red = Linear(written, (int)(w * 0.20), (int)(h * 0.25));
            var midValue = Linear(written, (int)(w * 0.60), (int)(h * 0.25));
            var expectedMid = PreviewClone.Core.Color.ColorSpaces.SrgbByteToLinear(0xBC);
            var ok = written.Format.IsFloatingPoint()
                && Math.Abs(red.R - 1) < 0.01 && red.G < 0.01 && red.B < 0.01
                && Math.Abs(midValue.R - expectedMid) < 0.01;
            _logger.LogInformation(
                "FRAMEMK hdr-export {Result}: {Status}, {Format}, #FF0000 -> ({R:0.000},{G:0.000},{B:0.000}), #BC4040 R -> {Mid:0.000} (linear {Expected:0.000}, raw code value 0.737).",
                ok ? "OK" : "FAILED",
                result.Status,
                written.Format,
                red.R,
                red.G,
                red.B,
                midValue.R,
                expectedMid);
        }

        _logger.LogInformation("FRAMEMK ready (HDR image).");
    }

    private static string Rgb(ImageFrameBuffer frame, int x, int y)
    {
        var px = frame.GetPixel(x, y);
        return $"({px[2]},{px[1]},{px[0]})";
    }

    private static bool IsRed(ImageFrameBuffer frame, int x, int y)
    {
        var px = frame.GetPixel(x, y);
        return px[2] > 230 && px[1] < 30 && px[0] < 30;
    }

    private static (float R, float G, float B) Linear(ImageFrameBuffer frame, int x, int y)
    {
        var px = frame.GetPixel(x, y);
        return frame.Format == PixelFormatKind.Rgba32Float
            ? (BinaryPrimitives.ReadSingleLittleEndian(px), BinaryPrimitives.ReadSingleLittleEndian(px[4..]), BinaryPrimitives.ReadSingleLittleEndian(px[8..]))
            : ((float)BinaryPrimitives.ReadHalfLittleEndian(px), (float)BinaryPrimitives.ReadHalfLittleEndian(px[2..]), (float)BinaryPrimitives.ReadHalfLittleEndian(px[4..]));
    }
}
