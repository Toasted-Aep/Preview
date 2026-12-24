using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Tests.Session;

/// <summary>
/// Closing a window gave up every PDF that was slow, also a healthy one with unsaved changes, whose save then failed.
/// </summary>
public sealed class SlowPdfPolicyTests
{
    private readonly WindowSession _closing = new();
    private readonly WindowSession _other = new();

    [Fact]
    public async Task ASlowPdfWithChanges_IsWaitedFor()
    {
        var slow = Open(_closing);
        await EditAsync(slow);
        await EditAsync(Open(_closing));

        Assert.False(MayGiveUp(slow));
    }

    [Fact]
    public async Task ASlowPdfWithoutChanges_IsGivenUp_AndSoIsOneWhoseChangesTheUserGaveUp()
    {
        var slow = Open(_closing);
        await EditAsync(Open(_closing));
        Assert.True(MayGiveUp(slow));

        await EditAsync(slow);
        Assert.False(MayGiveUp(slow));
        Assert.True(MayGiveUp(slow, discarded: slow));
    }

    [Fact]
    public async Task ASlowPdfOfAnotherWindow_IsLeftAlone()
    {
        await EditAsync(Open(_closing));

        Assert.False(MayGiveUp(Open(_other)));
    }

    [Fact]
    public async Task ASlowPdfWhoseFirstEditStillRuns_IsWaitedFor()
    {
        var slow = Open(_closing);
        var edit = new WaitingCommand();
        var running = slow.UndoStack.ExecuteAsync(edit, TestContext.Current.CancellationToken);
        Assert.False(slow.IsDirty);

        Assert.False(MayGiveUp(slow));

        edit.End.SetResult();
        await running;
    }

    [Fact]
    public async Task AFileThatIsBeingOpened_IsGivenUpOnlyWhenChangesWaitForIt()
    {
        var pdf = Open(_closing);
        Assert.False(MayGiveUp(null));

        await EditAsync(pdf);
        Assert.True(MayGiveUp(null));
    }

    [Fact]
    public async Task AFileWhosePagesAreBeingInserted_IsWaitedFor()
    {
        var pdf = Open(_closing);
        await EditAsync(pdf);
        var insert = new WaitingCommand();
        var running = pdf.UndoStack.ExecuteAsync(insert, TestContext.Current.CancellationToken);

        Assert.False(MayGiveUp(null));

        insert.End.SetResult();
        await running;
    }

    private static PreviewDocument Open(WindowSession session)
    {
        var document = new PreviewDocument(new PdfDocState([PdfPageRef.Create(0, PdfPageGeometry.Letter)]), @"C:\docs\same name.pdf");
        var group = new DocumentGroup();
        group.Add(document);
        session.AddGroup(group);
        return document;
    }

    private static async Task EditAsync(PreviewDocument document)
    {
        var edit = new WaitingCommand();
        edit.End.SetResult();
        await document.UndoStack.ExecuteAsync(edit, TestContext.Current.CancellationToken);
        Assert.True(document.IsDirty);
    }

    private bool MayGiveUp(PreviewDocument? slow, PreviewDocument? discarded = null)
        => SlowPdfPolicy.MayGiveUp(slow, _closing, d => d != discarded && (d.IsDirty || d.UndoStack.IsBusy));

    private sealed class WaitingCommand() : DocumentCommand("edit", CommandCategory.Structural)
    {
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask ExecuteAsync(CancellationToken ct = default) => new(End.Task);

        public override ValueTask UndoAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
