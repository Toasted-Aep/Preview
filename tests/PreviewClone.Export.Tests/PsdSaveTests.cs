using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;

namespace PreviewClone.Export.Tests;

/// <summary>Saving a PSD with partly transparent pixels in place (review finding F4): the App saves again and again.</summary>
public sealed class PsdSaveTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();
    private readonly ImageTransformService _transforms = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    [InlineData(8)]
    [InlineData(16)]
    public async Task TwelveSavesInPlace_ChangeNoColour(int bits)
    {
        var frame = ImageFrameBuffer.Create(23, 17, bits == 16 ? PixelFormatKind.Rgba16Straight : PixelFormatKind.Bgra8Premultiplied);
        var random = new Random(99);
        for (var i = 0; i < frame.Width * frame.Height; i++)
        {
            if (bits == 16)
            {
                var pixel = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan(i * 8, 8));
                pixel[0] = (ushort)random.Next(65536);
                pixel[1] = (ushort)random.Next(65536);
                pixel[2] = (ushort)random.Next(65536);
                pixel[3] = i == 0 ? (ushort)34455 : (ushort)random.Next(65536);
            }
            else
            {
                var alpha = random.Next(256);
                random.NextBytes(frame.Pixels.AsSpan(i * 4, 3));
                for (var c = 0; c < 3; c++)
                {
                    frame.Pixels[(i * 4) + c] = (byte)(frame.Pixels[(i * 4) + c] * alpha / 255);
                }

                frame.Pixels[(i * 4) + 3] = (byte)alpha;
            }
        }

        var path = Path.Combine(_folder, "flat.psd");
        await using (var file = File.Create(path))
        {
            await _codecs.EncodeAsync([frame], file, new ImageEncodeOptions(WellKnownFormatIds.Psd, 1, true, bits), Ct);
        }

        var service = new DocumentPersistenceService(_codecs);
        for (var turn = 1; turn <= 12; turn++)
        {
            // Opened again each time, like a user who comes back to the file.
            await using var document = await new ImageEngine(_codecs, new OverlaySceneGraphFactory()).OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);
            var state = document.GetPayload<ImageDocState>();
            await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, 1, _transforms), Ct);
            Assert.True((await service.SaveDocumentAsync(document, Ct)).Written);
            if (turn % 4 == 0)
            {
                Assert.True(frame.ContentEquals(state.Frames[0]), $"The picture changed within {turn} saves.");
            }
        }

        await using var stream = File.OpenRead(path);
        Assert.True(frame.ContentEquals((await _codecs.DecodeAsync(stream, WellKnownFormatIds.Psd, Ct)).Frames[0]));
    }
}
