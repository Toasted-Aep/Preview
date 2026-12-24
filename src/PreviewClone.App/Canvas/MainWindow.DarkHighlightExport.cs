using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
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
/// Scripted check that Dark Appearance never reaches an export (test switch <c>--dark-highlight-steps export</c>): it adds a
/// highlight through the same undoable command the Highlight tool runs, exports page 1 as a 72 DPI PNG through the App's
/// export bus and logs a hash of the decoded pixels plus the colour under the highlight. Run once in light and once with
/// <c>--dark</c>: the two lines must report the same hash and colour.
/// </summary>
public sealed partial class MainWindow
{
    private async Task RunDarkHighlightExportCheckAsync()
    {
        await WaitForStartupDocumentAsync();
        await Task.Delay(DarkHighlightStepDelayMilliseconds);
        if (ViewModel.ActiveDocument is not { Payload: PdfDocState { PageOrder.Count: > 0 } pdf, Overlay: OverlaySceneGraph graph } doc)
        {
            _logger.LogWarning("DARKHL export: no PDF with an overlay scene graph is open.");
            return;
        }

        if (_services.GetRequiredService<EngineServices>() is not { ExportService: { } export, CodecRegistry: { } codecs })
        {
            _logger.LogWarning("DARKHL export: the export service or the codecs are not available.");
            return;
        }

        var band = new RectD(72, 565, 160, 13);
        var item = new TextMarkupItem
        {
            MarkupKind = TextMarkupKind.Highlight,
            PageIndex = 0,
            PageId = pdf.PageOrder[0].Id,
            Quads = [band],
            Style = OverlayStyle.Default with { StrokeColor = ColorRgba.HighlightYellow, StrokeWidth = 1 },
        };
        await doc.UndoStack.ExecuteAsync(new AddOverlayItemsCommand(graph, [item], select: false, description: "Highlight"));
        await Task.Delay(DarkHighlightStepDelayMilliseconds);

        var target = Path.Combine(_services.GetRequiredService<AppPaths>().Root, ViewModel.IsDarkAppearance ? "highlight-export-dark.png" : "highlight-export-light.png");
        var result = await export.ExportAsync(new ExportJobSpec(doc, WellKnownFormatIds.Png, target, Dpi: 72, PageIndices: [0]), null, CancellationToken.None);
        if (!File.Exists(target))
        {
            _logger.LogWarning("DARKHL export: {Status}, no file at {Path}.", result.Status, target);
            return;
        }

        DecodedImage decoded;
        await using (var stream = File.OpenRead(target))
        {
            decoded = await codecs.DecodeAsync(stream, WellKnownFormatIds.Png, CancellationToken.None);
        }

        var frame = decoded.Frames[0];
        if (frame.BytesPerPixel != 4)
        {
            _logger.LogWarning("DARKHL export: unexpected decoded format {Format}.", frame.Format);
            return;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var y = 0; y < frame.Height; y++)
        {
            hash.AppendData(frame.GetRowReadOnly(y));
        }

        // The band in PDF user space (y up) at 72 DPI: one pixel per point, row = page height − y.
        var pageHeight = frame.Height;
        var cx = (int)(band.X + (band.Width / 2));
        var cy = Math.Clamp(pageHeight - (int)(band.Y + (band.Height / 2)), 0, frame.Height - 1);
        var px = frame.GetPixel(Math.Clamp(cx, 0, frame.Width - 1), cy);
        var yellow = 0;
        for (var y = 0; y < frame.Height; y++)
        {
            var row = frame.GetRowReadOnly(y);
            for (var x = 0; x < frame.Width; x++)
            {
                var b = row[(x * 4) + 0];
                var g = row[(x * 4) + 1];
                var r = row[(x * 4) + 2];
                if (r > 200 && g > 170 && b < 120)
                {
                    yellow++;
                }
            }
        }

        _logger.LogInformation(
            "DARKHL export: dark appearance {Dark}, {Status}, {Width}x{Height}, pixel hash {Hash}, band centre ({X},{Y}) = ({R},{G},{B}), highlight-yellow pixels {Yellow}.",
            ViewModel.IsDarkAppearance,
            result.Status,
            frame.Width,
            frame.Height,
            Convert.ToHexString(hash.GetHashAndReset())[..16],
            cx,
            cy,
            px[2],
            px[1],
            px[0],
            yellow);
        await doc.UndoStack.UndoAsync();
    }
}
