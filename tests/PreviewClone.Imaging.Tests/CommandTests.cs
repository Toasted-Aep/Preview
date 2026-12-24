using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Commands.Batch;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

public sealed class CommandTests
{
    private readonly ImageTransformService _transforms = new();

    private static PreviewDocument CreateDocument(string formatId = WellKnownFormatIds.Png, params ImageFrameBuffer[] frames)
    {
        var state = new ImageDocState(frames.Length > 0 ? frames : [Fixtures.Gradient(12, 8)]) { SourceFormatId = formatId };
        return new PreviewDocument(state, null);
    }

    private ImageEditService CreateEditService() => new(_transforms, new AlphaGuardrail(Fixtures.Registry));

    public static TheoryData<string> CommandKinds => new() { "crop", "rotate", "flip", "resize", "erase" };

    [Theory]
    [MemberData(nameof(CommandKinds))]
    public async Task Undo_RestoresByteIdenticalPixels_AndRedoReappliesTheSameResult(string kind)
    {
        await using var document = CreateDocument();
        var state = document.GetPayload<ImageDocState>();
        var original = state.Frames[0];
        var snapshot = original.Clone();
        IDocumentCommand command = kind switch
        {
            "crop" => new CropImageCommand(state, new PixelRect(2, 1, 6, 5), _transforms),
            "rotate" => new RotateImageCommand(state, 1, _transforms),
            "flip" => new FlipImageCommand(state, FlipAxis.Vertical, _transforms),
            "resize" => new ResizeImageCommand(state, 30, 20, 192, 192, ResampleFilter.Bicubic, _transforms),
            _ => new EraseSelectionCommand(state, new RectSelection(new RectD(0, 0, 4, 4))),
        };

        await document.UndoStack.ExecuteAsync(command, TestContext.Current.CancellationToken);
        var edited = state.Frames[0];
        Assert.NotSame(original, edited);
        Assert.False(snapshot.ContentEquals(edited) && snapshot.Width == edited.Width);
        Assert.True(document.IsDirty);

        Assert.True(await document.UndoStack.UndoAsync(TestContext.Current.CancellationToken));
        Assert.Same(original, state.Frames[0]);
        Assert.True(snapshot.ContentEquals(state.Frames[0]));
        Assert.Equal(96, state.DpiX);
        Assert.False(document.IsDirty);

        Assert.True(await document.UndoStack.RedoAsync(TestContext.Current.CancellationToken));
        Assert.Same(edited, state.Frames[0]);
    }

    [Fact]
    public async Task Rotate_SwapsResolution_AndCrop_AppliesToEveryFrame()
    {
        var a = Fixtures.Gradient(6, 4);
        a.DpiX = 72;
        a.DpiY = 144;
        var b = ImageFrameBuffer.CreateFilled(6, 4, 9, 9, 9, 255, PixelFormatKind.Bgra8Premultiplied);
        await using var document = CreateDocument(WellKnownFormatIds.Tiff, a, b);
        var state = document.GetPayload<ImageDocState>();

        await document.UndoStack.ExecuteAsync(new RotateImageCommand(state, -1, _transforms), TestContext.Current.CancellationToken);
        Assert.Equal((4, 6), (state.PixelWidth, state.PixelHeight));
        Assert.Equal((144d, 72d), (state.DpiX, state.DpiY));

        await document.UndoStack.ExecuteAsync(new CropImageCommand(state, new PixelRect(1, 1, 2, 3), _transforms), TestContext.Current.CancellationToken);
        Assert.All(state.Frames, f => Assert.Equal((2, 3), (f.Width, f.Height)));
    }

    [Fact]
    public async Task Resize_WithoutResampling_ChangesDpiOnlyAndSharesPixels()
    {
        await using var document = CreateDocument();
        var state = document.GetPayload<ImageDocState>();
        var original = state.Frames[0];
        var request = AdjustSizeRequest.FromSource(state.PixelWidth, state.PixelHeight, state.DpiX, state.DpiY, LengthUnit.Inches) with { Width = 12.0 / 300.0, Resample = false };
        var result = new AdjustSizeCalculator().Calculate(request);
        Assert.False(result.ChangesPixels);

        var command = CreateEditService().CreateResize(document, result);
        Assert.NotNull(command);
        await document.UndoStack.ExecuteAsync(command, TestContext.Current.CancellationToken);

        var frame = state.Frames[0];
        Assert.Same(original.Pixels, frame.Pixels);
        Assert.Equal((12, 8), (frame.Width, frame.Height));
        Assert.InRange(state.DpiX, 299.9, 300.1);
        Assert.InRange(frame.DpiY, 299.9, 300.1);
    }

    [Fact]
    public async Task DeleteAndReorderFrames_AreUndoable()
    {
        var frames = Enumerable.Range(0, 4).Select(i => ImageFrameBuffer.CreateFilled(2, 2, (byte)i, 0, 0, 255)).ToArray();
        await using var document = CreateDocument(WellKnownFormatIds.Gif, frames);
        var state = document.GetPayload<ImageDocState>();

        await document.UndoStack.ExecuteAsync(new DeleteFramesCommand(state, [1, 3]), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { frames[0], frames[2] }, state.Frames);

        await document.UndoStack.ExecuteAsync(ReorderFramesCommand.Move(state, 0, 1), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { frames[2], frames[0] }, state.Frames);

        await document.UndoStack.UndoAsync(TestContext.Current.CancellationToken);
        await document.UndoStack.UndoAsync(TestContext.Current.CancellationToken);
        Assert.Equal(frames, state.Frames);
        Assert.Throws<InvalidOperationException>(() => new DeleteFramesCommand(state, [0, 1, 2, 3]));
        Assert.Throws<ArgumentException>(() => new ReorderFramesCommand(state, [0, 0, 1, 2]));
    }

    [Fact]
    public async Task Guardrail_EraseOnJpeg_RequiresPngConversionBeforeMutating()
    {
        await using var document = CreateDocument(WellKnownFormatIds.Jpeg);
        var state = document.GetPayload<ImageDocState>();
        var before = state.Frames[0];
        var service = CreateEditService();
        var selection = new EllipseSelection(new RectD(0, 0, 6, 6));

        var blocked = service.CreateEraseSelection(document, selection);

        Assert.True(blocked.RequiresConversionToPng);
        Assert.Null(blocked.Command);
        Assert.False(string.IsNullOrWhiteSpace(blocked.Guardrail.Reason));
        Assert.Same(before, state.Frames[0]);
        Assert.False(document.CanUndo);
        Assert.False(service.CreateCrop(document, new PixelRect(0, 0, 6, 6)).RequiresConversionToPng); // rectangular crop adds no alpha
        Assert.True(service.CreateCrop(document, new PixelRect(0, 0, 6, 6), selection).RequiresConversionToPng);

        await document.UndoStack.ExecuteAsync(service.CreateConvertToPng(document), TestContext.Current.CancellationToken);
        var allowed = service.CreateEraseSelection(document, selection);
        Assert.False(allowed.RequiresConversionToPng);
        await document.UndoStack.ExecuteAsync(allowed.Command!, TestContext.Current.CancellationToken);

        Assert.Equal(WellKnownFormatIds.Png, state.SourceFormatId);
        Assert.True(state.SourceHasAlpha);
        Assert.Equal(0, Fixtures.Pixel(state.Frames[0], 3, 3).A);
        Assert.Equal(255, Fixtures.Pixel(state.Frames[0], 10, 7).A);
    }

    [Fact]
    public async Task BatchActions_ApplyToEverySelectedImageOnItsOwnStack()
    {
        await using var first = CreateDocument(WellKnownFormatIds.Png, Fixtures.Gradient(6, 4));
        await using var second = CreateDocument(WellKnownFormatIds.Jpeg, Fixtures.Gradient(10, 2));
        var group = new DocumentGroup();
        group.Add(first);
        group.Add(second, activate: false);
        group.SelectAll();
        var router = new BatchCommandRouter();

        var rotate = await router.ExecuteAsync(new RotateImageBatchAction(1, _transforms), group, TestContext.Current.CancellationToken);
        var flip = await router.ExecuteAsync(new FlipImageBatchAction(FlipAxis.Horizontal, _transforms), group, TestContext.Current.CancellationToken);
        var resize = await router.ExecuteAsync(new ResizeImageBatchAction(new ResizeImageSpec(50, 0, LengthUnit.Percent), _transforms), group, TestContext.Current.CancellationToken);

        Assert.True(rotate.AllSucceeded);
        Assert.True(flip.AllSucceeded);
        Assert.True(resize.AllSucceeded);
        Assert.Equal((2, 3), (first.GetPayload<ImageDocState>().PixelWidth, first.GetPayload<ImageDocState>().PixelHeight));
        Assert.Equal((1, 5), (second.GetPayload<ImageDocState>().PixelWidth, second.GetPayload<ImageDocState>().PixelHeight));
        Assert.Equal(3, first.UndoStack.UndoCount);
        Assert.Equal(3, second.UndoStack.UndoCount);
        Assert.False(new FlipImageBatchAction(FlipAxis.Vertical, _transforms).AppliesTo(new PreviewDocument(new PdfDocState())));
    }
}
