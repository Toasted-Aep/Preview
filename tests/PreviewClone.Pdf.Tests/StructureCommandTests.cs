using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;
using PreviewClone.Pdf.Commands;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Every structural edit runs as an undoable command on the document's own stack and is verified by saving, reopening
/// and comparing page count, sizes, rotation, CropBox and text, both after execute and after undo.
/// </summary>
public sealed class StructureCommandTests(PdfFixture fixture)
{
    private static readonly string[] s_originalTexts = ["Hello World from PDFium", "The quick brown fox jumps over the lazy dog", "hello again"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PdfDocState State(PreviewDocument document) => (PdfDocState)document.Payload;

    private async Task AssertOriginalAsync(PreviewDocument document)
    {
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.Equal(s_originalTexts, pages.Select(p => p.Text));
        Assert.Equal([(612d, 792d), (595d, 842d), (792d, 612d)], pages.Select(p => (p.Width, p.Height)));
        Assert.All(pages, p => Assert.Equal(0, p.RotationDegrees));
        Assert.All(pages, p => Assert.Null(p.CropBox));
        Assert.Equal(3, fixture.Engine.GetHandle(document).PageCount);
        Assert.Equal(3, State(document).PageCount);
    }

    [Fact]
    public async Task Reorder_AndUndo()
    {
        var document = await fixture.OpenStandardAsync();
        var ids = State(document).PageOrder.Select(p => p.Id).ToArray();

        await document.UndoStack.ExecuteAsync(new PdfReorderPagesCommand(document, fixture.Editor, [2, 0, 1]), Ct);

        Assert.Equal([ids[2], ids[0], ids[1]], State(document).PageOrder.Select(p => p.Id));
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.Equal([s_originalTexts[2], s_originalTexts[0], s_originalTexts[1]], pages.Select(p => p.Text));
        Assert.True(document.IsDirty);

        Assert.True(await document.UndoStack.UndoAsync(Ct));
        Assert.Equal(ids, State(document).PageOrder.Select(p => p.Id));
        await AssertOriginalAsync(document);
    }

    [Fact]
    public async Task Delete_AndUndo_RestoresPagesIntoTheSameHandle()
    {
        var document = await fixture.OpenStandardAsync();
        var handle = fixture.Engine.GetHandle(document);
        var ids = State(document).PageOrder.Select(p => p.Id).ToArray();

        await document.UndoStack.ExecuteAsync(new PdfDeletePagesCommand(document, fixture.Editor, [ids[1]]), Ct);

        Assert.Equal(2, handle.PageCount);
        Assert.Equal([ids[0], ids[2]], State(document).PageOrder.Select(p => p.Id));
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.Equal([s_originalTexts[0], s_originalTexts[2]], pages.Select(p => p.Text));
        Assert.Equal((792d, 612d), (pages[1].Width, pages[1].Height));

        await document.UndoStack.UndoAsync(Ct);
        Assert.Same(handle, fixture.Engine.GetHandle(document));
        Assert.Equal(ids, State(document).PageOrder.Select(p => p.Id));
        await AssertOriginalAsync(document);

        await document.UndoStack.RedoAsync(Ct);
        Assert.Equal(2, handle.PageCount);
    }

    [Fact]
    public async Task DeletingEveryPage_IsRejectedAndLeavesTheDocumentUntouched()
    {
        var document = await fixture.OpenStandardAsync();
        var ids = State(document).PageOrder.Select(p => p.Id).ToArray();

        await Assert.ThrowsAsync<InvalidOperationException>(() => document.UndoStack.ExecuteAsync(new PdfDeletePagesCommand(document, fixture.Editor, ids), Ct));

        Assert.False(document.UndoStack.CanUndo);
        await AssertOriginalAsync(document);
    }

    [Fact]
    public async Task InsertBlankPage_AndUndo()
    {
        var document = await fixture.OpenStandardAsync();

        await document.UndoStack.ExecuteAsync(new PdfInsertBlankPageCommand(document, fixture.Editor, 1, new SizeD(300, 400)), Ct);

        Assert.Equal(4, State(document).PageCount);
        Assert.Equal(new SizeD(300, 400), State(document).PageOrder[1].Geometry.MediaBox.Size);
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.Equal(4, pages.Count);
        Assert.Equal((300d, 400d, string.Empty), (pages[1].Width, pages[1].Height, pages[1].Text));
        Assert.Equal(s_originalTexts[1], pages[2].Text);

        await document.UndoStack.UndoAsync(Ct);
        await AssertOriginalAsync(document);
    }

    [Fact]
    public async Task InsertPagesFromFile_AndUndo()
    {
        var document = await fixture.OpenStandardAsync();
        var source = fixture.WriteTemp(PdfByteBuilder.CreateNavigationPdf(), "source.pdf");

        await document.UndoStack.ExecuteAsync(new PdfInsertPagesFromFileCommand(document, fixture.Editor, 1, source, [3, 0]), Ct);

        Assert.Equal(5, State(document).PageCount);
        Assert.Equal(5, fixture.Engine.GetHandle(document).PageCount);
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.Equal([s_originalTexts[0], "Navigation page 4", "Navigation page 1", s_originalTexts[1], s_originalTexts[2]], pages.Select(p => p.Text));

        await document.UndoStack.UndoAsync(Ct);
        await AssertOriginalAsync(document);
    }

    [Fact]
    public async Task Rotate_NormalisesQuarterTurns_AndUndoIsExact()
    {
        var document = await fixture.OpenStandardAsync();
        var ids = State(document).PageOrder.Select(p => p.Id).ToArray();

        await document.UndoStack.ExecuteAsync(new PdfRotatePagesCommand(document, fixture.Editor, [ids[0]], 1), Ct);
        await document.UndoStack.ExecuteAsync(new PdfRotatePagesCommand(document, fixture.Editor, [ids[2]], -5), Ct);

        Assert.Equal(PageRotation.Rotate90, State(document).PageOrder[0].Geometry.Rotation);
        Assert.Equal(PageRotation.Rotate270, State(document).PageOrder[2].Geometry.Rotation);
        Assert.Equal(ids, State(document).PageOrder.Select(p => p.Id));
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.Equal([90, 0, 270], pages.Select(p => p.RotationDegrees));
        Assert.Equal(PageRotation.Rotate90, (await fixture.Engine.GetHandle(document).GetPageGeometryAsync(0, Ct)).Rotation);

        await document.UndoStack.UndoAsync(Ct);
        await document.UndoStack.UndoAsync(Ct);
        await AssertOriginalAsync(document);
    }

    [Fact]
    public async Task SetCropBox_AndClear_AndUndo()
    {
        var document = await fixture.OpenStandardAsync();
        var ids = State(document).PageOrder.Select(p => p.Id).ToArray();
        var crop = new RectD(50, 100, 300, 400);

        await document.UndoStack.ExecuteAsync(new PdfSetCropBoxCommand(document, fixture.Editor, [ids[0], ids[1]], crop), Ct);

        Assert.Equal(crop, State(document).CropBoxes[ids[0]]);
        Assert.Equal(new SizeD(300, 400), State(document).GetEffectiveGeometry(State(document).PageOrder[0]).EffectiveBox.Size);
        var pages = await fixture.SaveAndSnapshotAsync(document);
        Assert.True(pages[0].CropBox!.Value.IsNear(crop, 0.01));
        Assert.True(pages[1].CropBox!.Value.IsNear(crop, 0.01));
        Assert.Null(pages[2].CropBox);
        var rendered = await fixture.Engine.GetHandle(document).RenderAsync(PdfRenderRequest.ForDisplay(0, 1), Ct);
        Assert.Equal((300, 400), (rendered.Width, rendered.Height));

        await document.UndoStack.ExecuteAsync(new PdfSetCropBoxCommand(document, fixture.Editor, [ids[0]], null), Ct);
        Assert.False(State(document).CropBoxes.ContainsKey(ids[0]));
        Assert.Null((await fixture.SaveAndSnapshotAsync(document))[0].CropBox);

        await document.UndoStack.UndoAsync(Ct);
        await document.UndoStack.UndoAsync(Ct);
        Assert.Empty(State(document).CropBoxes);
        await AssertOriginalAsync(document);
    }

    [Fact]
    public async Task BatchRouter_DrivesRotateAndCropActions_OnSelectedDocuments()
    {
        var first = await fixture.OpenStandardAsync();
        var second = await fixture.OpenStandardAsync();
        var group = new DocumentGroup();
        group.Add(first);
        group.Add(second);
        group.SelectAll();
        var actions = new PdfBatchActions(fixture.Editor);
        var router = new BatchCommandRouter();

        var result = await router.ExecuteAsync(actions.RotateRight, group, Ct);
        var crop = await router.ExecuteAsync(actions.CreateCrop(new RectD(0, 0, 200, 200)), group, Ct);

        Assert.True(result.AllSucceeded, string.Join("; ", result.Items.Select(i => i.Reason ?? i.Error?.Message)));
        Assert.True(crop.AllSucceeded, string.Join("; ", crop.Items.Select(i => i.Reason ?? i.Error?.Message)));
        foreach (var document in new[] { first, second })
        {
            Assert.All(State(document).PageOrder, p => Assert.Equal(PageRotation.Rotate90, p.Geometry.Rotation));
            Assert.Equal(3, State(document).CropBoxes.Count);
            var pages = await fixture.SaveAndSnapshotAsync(document);
            Assert.All(pages, p => Assert.Equal(90, p.RotationDegrees));
            Assert.All(pages, p => Assert.True(p.CropBox!.Value.IsNear(new RectD(0, 0, 200, 200), 0.01)));
            await document.UndoStack.UndoAsync(Ct);
            await document.UndoStack.UndoAsync(Ct);
            await AssertOriginalAsync(document);
        }

        Assert.Contains(actions.All, a => a.Name == "Rotate Left");
    }
}
