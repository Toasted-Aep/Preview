using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

/// <summary>
/// Pictures at the size limit of a pixel buffer (review finding F2). The real limit is 268 megapixels with 16 bits per channel;
/// these tests lower it with <see cref="ImageBufferLimit.Use"/>, so that a 40 × 30 picture is "too large".
/// </summary>
public sealed class LargeImageLimitTests : IDisposable
{
    private const int Width = 40;
    private const int Height = 30;
    private const int SixteenBitBytes = Width * Height * 8;
    private const int EightBitBytes = Width * Height * 4;

    private readonly ImageCodecRegistry _codecs = new();
    private readonly ImageTransformService _transforms = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _codecs.Dispose();

    /// <summary>WIC (PNG, TIFF) and Magick.NET (PSD, JPEG 2000) both open the picture with 8 bits instead of failing.</summary>
    [Theory]
    [InlineData(WellKnownFormatIds.Png)]
    [InlineData(WellKnownFormatIds.Tiff)]
    [InlineData(WellKnownFormatIds.Psd)]
    [InlineData(WellKnownFormatIds.Jpeg2000)]
    public async Task Open_SixteenBitsDoNotFit_DecodesEightAndSaysSo(string format)
    {
        var source = Pattern(Width, Height);
        var file = await EncodeAsync(format, source);

        using var limit = ImageBufferLimit.Use(SixteenBitBytes - 1);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), format, Ct);

        Assert.True(decoded.IsDepthReduced);
        var frame = Assert.Single(decoded.Frames);
        Assert.Equal((Width, Height, PixelFormatKind.Bgra8Premultiplied), (frame.Width, frame.Height, frame.Format));
        var tolerance = format == WellKnownFormatIds.Jpeg2000 ? 12 : 1;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var wide = MemoryMarshal.Cast<byte, ushort>(source.GetPixel(x, y));
                var narrow = frame.GetPixel(x, y);
                Assert.InRange(narrow[2] - (wide[0] / 257.0), -tolerance, tolerance);
                Assert.InRange(narrow[1] - (wide[1] / 257.0), -tolerance, tolerance);
                Assert.InRange(narrow[0] - (wide[2] / 257.0), -tolerance, tolerance);
                Assert.Equal(255, narrow[3]);
            }
        }
    }

    [Theory]
    [InlineData(WellKnownFormatIds.Png)]
    [InlineData(WellKnownFormatIds.Psd)]
    public async Task Open_SixteenBitsFitExactly_KeepsThem(string format)
    {
        var source = Pattern(Width, Height);
        var file = await EncodeAsync(format, source);

        using var limit = ImageBufferLimit.Use(SixteenBitBytes);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), format, Ct);

        Assert.False(decoded.IsDepthReduced);
        Assert.Equal(PixelFormatKind.Rgba16Straight, decoded.Frames[0].Format);
        Assert.True(source.ContentEquals(decoded.Frames[0]));
    }

    /// <summary>A gray picture needs a quarter of the memory, so it keeps its 16 bits where a colour one does not.</summary>
    [Fact]
    public async Task Open_Gray_KeepsSixteenBits()
    {
        var gray = ImageFrameBuffer.Create(Width, Height, PixelFormatKind.Gray16);
        var file = await EncodeAsync(WellKnownFormatIds.Png, gray);

        using var limit = ImageBufferLimit.Use(EightBitBytes);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(file), WellKnownFormatIds.Png, Ct);

        Assert.False(decoded.IsDepthReduced);
        Assert.Equal(PixelFormatKind.Gray16, decoded.Frames[0].Format);
    }

    /// <summary>One page that is too large does not cost the other pages their 16 bits, but the file counts as reduced.</summary>
    [Fact]
    public async Task Open_MultiPageTiff_ReducesOnlyThePageThatDoesNotFit()
    {
        using var stream = new MemoryStream();
        await _codecs.EncodeAsync([Pattern(10, 10), Pattern(Width, Height)], stream, new ImageEncodeOptions(WellKnownFormatIds.Tiff, 1, false, 16), Ct);

        using var limit = ImageBufferLimit.Use(SixteenBitBytes - 1);
        var decoded = await _codecs.DecodeAsync(new MemoryStream(stream.ToArray()), WellKnownFormatIds.Tiff, Ct);

        Assert.True(decoded.IsDepthReduced);
        Assert.Equal([PixelFormatKind.Rgba16Straight, PixelFormatKind.Bgra8Premultiplied], decoded.Frames.Select(f => f.Format));
    }

    /// <summary>Not even 8 bits fit: the message says why, and no second decoder tries the same with several times the memory.</summary>
    [Theory]
    [InlineData(WellKnownFormatIds.Png)]
    [InlineData(WellKnownFormatIds.Psd)]
    public async Task Open_NothingFits_FailsWithTheReason(string format)
    {
        var file = await EncodeAsync(format, Pattern(Width, Height));

        using var limit = ImageBufferLimit.Use(EightBitBytes - 1);
        var error = await Assert.ThrowsAsync<ImageTooLargeException>(() => _codecs.DecodeAsync(new MemoryStream(file), format, Ct));

        Assert.False(error.IsOutOfMemory);
        Assert.Contains("40", error.Message, StringComparison.Ordinal);
        Assert.Contains("8 bits per channel", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Document_KnowsThatTheFileHasMoreBits()
    {
        var file = await EncodeAsync(WellKnownFormatIds.Png, Pattern(Width, Height));

        using var limit = ImageBufferLimit.Use(SixteenBitBytes - 1);
        await using var document = await OpenAsync(file);

        Assert.True(document.GetPayload<ImageDocState>().IsDepthReduced);
        var depth = document.Metadata.Entries.Single(e => e.Key == "DepthPerChannel").Value;
        Assert.Contains("8 bits per channel", depth, StringComparison.Ordinal);
        Assert.Contains("16", depth, StringComparison.Ordinal);
    }

    /// <summary>
    /// A 16-bit picture that just fits: edits of the same size work, an edit whose result does not fit is refused as a whole,
    /// and the document can still be edited and undone afterwards.
    /// </summary>
    [Fact]
    public async Task Edits_AtTheLimit_WorkOrLeaveTheDocumentUnchanged()
    {
        var source = Pattern(Width, Height);
        var file = await EncodeAsync(WellKnownFormatIds.Png, source);
        using var limit = ImageBufferLimit.Use(SixteenBitBytes);
        await using var document = await OpenAsync(file);
        var state = document.GetPayload<ImageDocState>();

        await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, 1, _transforms), Ct);
        await document.UndoStack.ExecuteAsync(new FlipImageCommand(state, FlipAxis.Horizontal, _transforms), Ct);
        var before = state.Frames[0];

        await Assert.ThrowsAsync<ImageTooLargeException>(() => document.UndoStack.ExecuteAsync(new ResizeImageCommand(state, Height * 2, Width * 2, 96, 96, ResampleFilter.Bicubic, _transforms), Ct));

        Assert.Same(before, state.Frames[0]);
        Assert.Equal(2, document.UndoStack.UndoCount);
        Assert.False(document.UndoStack.IsBusy);
        await document.UndoStack.ExecuteAsync(new CropImageCommand(state, new PixelRect(2, 3, 10, 12), _transforms), Ct);
        Assert.Equal((10, 12, PixelFormatKind.Rgba16Straight), (state.PixelWidth, state.PixelHeight, state.Frames[0].Format));
        while (await document.UndoStack.UndoAsync(Ct))
        {
        }

        Assert.True(source.ContentEquals(state.Frames[0]));
        Assert.False(document.IsDirty);
    }

    /// <summary>
    /// The PC runs out of memory in the middle of an edit. The App ends on an OutOfMemoryException, so the command has to report
    /// it as a failure of this one edit.
    /// </summary>
    [Fact]
    public async Task Edit_RunsOutOfMemory_IsReportedAndLeavesTheDocumentUnchanged()
    {
        var frame = Pattern(Width, Height);
        await using var document = new PreviewDocument(new ImageDocState([frame]), null, new FakeOverlayFactory().Create(DocumentKind.Image));
        var state = document.GetPayload<ImageDocState>();

        var error = await Assert.ThrowsAsync<ImageTooLargeException>(() => document.UndoStack.ExecuteAsync(new HungryCommand(state), Ct));

        Assert.True(error.IsOutOfMemory);
        Assert.IsType<OutOfMemoryException>(error.InnerException);
        Assert.Same(frame, Assert.Single(state.Frames));
        Assert.False(document.IsDirty);
        await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, 1, _transforms), Ct);
        Assert.Equal(Height, state.PixelWidth);
    }

    private static ImageFrameBuffer Pattern(int width, int height)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Straight);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < width * height; i++)
        {
            values[i * 4] = (ushort)(i * 50);
            values[(i * 4) + 1] = (ushort)(65535 - (i * 41));
            values[(i * 4) + 2] = (ushort)(20000 + (i * 7));
            values[(i * 4) + 3] = 65535;
        }

        return frame;
    }

    private async Task<byte[]> EncodeAsync(string format, ImageFrameBuffer frame)
    {
        using var stream = new MemoryStream();
        await _codecs.EncodeAsync([frame], stream, new ImageEncodeOptions(format, 1, false, 16), Ct);
        return stream.ToArray();
    }

    private Task<PreviewDocument> OpenAsync(byte[] file)
        => new ImageEngine(_codecs, new FakeOverlayFactory()).OpenAsync(new StreamDocumentSource(new MemoryStream(file), "big.png"), DocumentOpenOptions.Default, Ct);

    private sealed class HungryCommand(ImageDocState state) : ImageFramesCommand("Hungry", state)
    {
        internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct) => throw new OutOfMemoryException();
    }
}
