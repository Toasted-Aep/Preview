using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.App;

/// <summary>
/// Save half of the per-frame markup check (test switch <c>--frame-markup-steps frames-save</c>): after the frames steps it
/// saves the image in place through the same Save command the menu runs, decodes the file again from disk with the App's
/// codecs and logs whether each frame carries its own markup (<c>FRAMEMK save OK|FAILED</c>).
/// </summary>
public sealed partial class MainWindow
{
    private async Task RunFrameMarkupSaveCheckAsync(PreviewDocument doc, ImageDocState image)
    {
        if (doc.FilePath is not { Length: > 0 } path || _services.GetRequiredService<EngineServices>().CodecRegistry is not { } codecs)
        {
            _logger.LogWarning("FRAMEMK save: the document has no file or the codecs are not available.");
            return;
        }

        var frameCount = image.Frames.Count;
        var w = image.Frames[1].Width;
        var h = image.Frames[1].Height;
        var delays = string.Join("/", image.Frames.Select(f => f.FrameDelay?.TotalMilliseconds ?? 0));
        await ViewModel.SaveCommand.ExecuteAsync(null);
        await Task.Delay(FrameMarkupStepDelayMilliseconds);

        DecodedImage decoded;
        await using (var stream = File.OpenRead(path))
        {
            decoded = await codecs.DecodeAsync(stream, null, CancellationToken.None);
        }

        // Frame 1 carries the filled red box, frame 3 the blue oval and arrow; frames 0 and 2 carry nothing.
        var probe = (X: (int)(w * 0.30), Y: (int)(h * 0.35));
        var red = decoded.Frames.Select(f => f.Width > probe.X && f.Height > probe.Y && IsRed(f, probe.X, probe.Y)).ToArray();
        var blue = decoded.Frames.Select(CountMarkupBlue).ToArray();
        var ok = decoded.Frames.Count == frameCount
            && red.Select((r, i) => r == (i == 1)).All(x => x)
            && blue.Select((b, i) => i == 3 ? b > 200 : b < 20).All(x => x);
        _logger.LogInformation(
            "FRAMEMK save {Result}: dirty after save {Dirty}, {Count} frames on disk (was {Before}), delays {Delays} ms (were {DelaysBefore}), red box per frame {Red}, blue markup pixels per frame {Blue}.",
            ok ? "OK" : "FAILED",
            doc.IsDirty,
            decoded.Frames.Count,
            frameCount,
            string.Join("/", decoded.Frames.Select(f => f.FrameDelay?.TotalMilliseconds ?? 0)),
            delays,
            string.Join(",", red),
            string.Join(",", blue));
    }

    /// <summary>Counts pixels close to the markup blue (#007AFF) in an 8-bit BGRA or 16-bit frame.</summary>
    private static int CountMarkupBlue(ImageFrameBuffer frame)
    {
        frame = SixteenBitPixels.ToEightBit(frame);
        if (frame.BytesPerPixel != 4)
        {
            return 0;
        }

        var count = 0;
        for (var y = 0; y < frame.Height; y++)
        {
            var row = frame.GetRowReadOnly(y);
            for (var x = 0; x < frame.Width; x++)
            {
                int b = row[x * 4], g = row[(x * 4) + 1], r = row[(x * 4) + 2];
                if (b > 200 && r < 60 && g is > 80 and < 170)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
