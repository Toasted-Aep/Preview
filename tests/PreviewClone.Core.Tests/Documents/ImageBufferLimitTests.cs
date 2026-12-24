using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Core.Tests.Documents;

/// <summary>The size limit of pixel buffers and the rules for pictures that were opened with fewer bits because of it.</summary>
public sealed class ImageBufferLimitTests
{
    /// <summary>
    /// 278 megapixels with 16 bits per channel need 2.2 GB. This used to be an OverflowException, and between 2 GB minus 57 bytes
    /// and 2 GB an OutOfMemoryException, which ends the App.
    /// </summary>
    [Theory]
    [InlineData(20000, 13900)]
    [InlineData(65536, 4096)]
    [InlineData(16384, 16384)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void Create_OverTwoGigabytes_ThrowsAReportableException(int width, int height)
    {
        Assert.False(ImageBufferLimit.Fits(width, height, PixelFormatKind.Rgba16Straight));
        var error = Assert.Throws<ImageTooLargeException>(() => ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Straight));
        Assert.False(error.IsOutOfMemory);
        Assert.Contains("16 bits per channel", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Use_LimitsTheFlowAndWhatItStarts_AndIsRestored()
    {
        var outside = ImageBufferLimit.MaxBytes;
        using (ImageBufferLimit.Use(1000))
        {
            using (ImageBufferLimit.Use(400))
            {
                Assert.NotNull(await Task.Run(() => ImageFrameBuffer.Create(10, 10, PixelFormatKind.Bgra8Premultiplied), TestContext.Current.CancellationToken));
                await Assert.ThrowsAsync<ImageTooLargeException>(() => Task.Run(() => ImageFrameBuffer.Create(10, 11, PixelFormatKind.Bgra8Premultiplied)));
            }

            Assert.Equal(1000, ImageBufferLimit.MaxBytes);
        }

        Assert.Equal(outside, ImageBufferLimit.MaxBytes);
        Assert.Equal(Array.MaxLength, outside);
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageBufferLimit.Use(0));
    }

    [Fact]
    public void Clone_KeepsTheLimit()
    {
        var frame = ImageFrameBuffer.Create(10, 10, PixelFormatKind.Rgba16Straight);
        using var limit = ImageBufferLimit.Use(799);
        Assert.Throws<ImageTooLargeException>(frame.Clone);
    }

    [Fact]
    public async Task AutoSave_NeverTouchesAPictureThatWasOpenedWithFewerBits()
    {
        await using var document = Document(reduced: true, @"C:\Pictures\scan.png");
        document.PersistenceMode = PersistenceMode.AutoSaveWithLocalSnapshots;
        Assert.Equal(AutoSaveBlockReason.ForkedCopy, AutoSaveEligibility.Evaluate(document));

        document.GetPayload<ImageDocState>().IsDepthReduced = false;
        Assert.Equal(AutoSaveBlockReason.None, AutoSaveEligibility.Evaluate(document));
    }

    [Fact]
    public async Task Policy_FirstEditForks_AndUndoUnforks()
    {
        await using var document = Document(reduced: true, @"C:\Pictures\scan.png");
        document.PersistenceMode = PersistenceMode.AutoSaveWithLocalSnapshots;
        Assert.True(ReducedDepthPolicy.ProtectsFile(document));
        Assert.False(ReducedDepthPolicy.SaveRequiresSaveAs(document));
        Assert.Equal(PersistenceMode.AutoSaveWithLocalSnapshots, ReducedDepthPolicy.Resolve(document, PersistenceMode.AutoSaveWithLocalSnapshots));

        document.UndoStack.MarkDirty();
        Assert.True(ReducedDepthPolicy.SaveRequiresSaveAs(document));
        document.PersistenceMode = ReducedDepthPolicy.Resolve(document, PersistenceMode.AutoSaveWithLocalSnapshots);
        Assert.Equal(PersistenceMode.CopyOnEditForked, document.PersistenceMode);
        Assert.Equal(PersistenceMode.CopyOnEditForked, ReducedDepthPolicy.Resolve(document, PersistenceMode.AutoSaveWithLocalSnapshots));

        document.UndoStack.MarkSaved();
        Assert.Equal(PersistenceMode.AutoSaveWithLocalSnapshots, ReducedDepthPolicy.Resolve(document, PersistenceMode.AutoSaveWithLocalSnapshots));
    }

    [Fact]
    public async Task Policy_LeavesOtherDocumentsAlone()
    {
        await using var plain = Document(reduced: false, @"C:\Pictures\scan.png");
        plain.UndoStack.MarkDirty();
        Assert.Equal(PersistenceMode.ExplicitSave, ReducedDepthPolicy.Resolve(plain, PersistenceMode.AutoSaveWithLocalSnapshots));

        await using var locked = Document(reduced: true, @"C:\Pictures\scan.png");
        locked.UndoStack.MarkDirty();
        locked.PersistenceMode = PersistenceMode.ReadOnly;
        Assert.Equal(PersistenceMode.ReadOnly, ReducedDepthPolicy.Resolve(locked, PersistenceMode.ExplicitSave));

        await using var untitled = Document(reduced: true, path: null);
        untitled.UndoStack.MarkDirty();
        Assert.False(ReducedDepthPolicy.ProtectsFile(untitled));

        await using var forked = Document(reduced: false, @"C:\Pictures\scan.png");
        forked.PersistenceMode = PersistenceMode.CopyOnEditForked;
        Assert.Equal(PersistenceMode.CopyOnEditForked, ReducedDepthPolicy.Resolve(forked, PersistenceMode.ExplicitSave));
    }

    private static PreviewDocument Document(bool reduced, string? path)
        => new(new ImageDocState([ImageFrameBuffer.Create(4, 4, PixelFormatKind.Bgra8Premultiplied)]) { IsDepthReduced = reduced }, path);
}
