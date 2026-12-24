using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Commands;

public sealed class BatchCommandRouterTests
{
    private readonly List<string> _log = [];
    private readonly BatchCommandRouter _router = new();

    private static PreviewDocument Image(string name) => new(new ImageDocState(), $@"C:\pictures\{name}.png");

    private static PreviewDocument Pdf(string name, int pages)
        => new(new PdfDocState(Enumerable.Range(0, pages).Select(i => PdfPageRef.Create(i, PdfPageGeometry.Letter))), $@"C:\docs\{name}.pdf");

    private static DocumentGroup Group(params PreviewDocument[] docs)
    {
        var group = new DocumentGroup();
        foreach (var doc in docs)
        {
            group.Add(doc);
        }

        return group;
    }

    [Fact]
    public void ResolveScope_FollowsSelection()
    {
        var a = Image("a");
        var b = Image("b");
        var group = Group(a, b);
        Assert.Equal(BatchScope.ActiveItem, _router.ResolveScope(group));

        group.Select(a.Id, SelectionModifier.Toggle);
        Assert.Equal(BatchScope.SelectedItems, _router.ResolveScope(group));
    }

    [Fact]
    public void ResolveScope_MultiplePagesOfActiveDocument_IsSelectedPages()
    {
        var pdf = Pdf("report", 4);
        var group = Group(pdf);
        var pages = pdf.GetPayload<PdfDocState>().PageOrder;

        pdf.ViewState.SetSelectedPages([pages[0].Id]);
        Assert.Equal(BatchScope.ActiveItem, _router.ResolveScope(group));

        pdf.ViewState.SetSelectedPages([pages[0].Id, pages[2].Id]);
        Assert.Equal(BatchScope.SelectedPages, _router.ResolveScope(group));
    }

    [Fact]
    public async Task SelectedItems_PushesOneCommandOnEachDocumentsOwnStack()
    {
        var a = Image("a");
        var b = Image("b");
        var c = Image("c");
        var group = Group(a, b, c);
        group.Select(a.Id);
        group.Select(c.Id, SelectionModifier.Toggle);
        var action = new FakeAction(_log);

        var result = await _router.ExecuteAsync(action, group, Ct);

        Assert.Equal(BatchScope.SelectedItems, result.Scope);
        Assert.True(result.AllSucceeded);
        Assert.Equal([a.Id, c.Id], result.Items.Select(i => i.DocumentId));
        Assert.Equal(1, a.UndoStack.UndoCount);
        Assert.Equal(0, b.UndoStack.UndoCount);
        Assert.Equal(1, c.UndoStack.UndoCount);
        Assert.True(a.IsDirty);
        Assert.False(b.IsDirty);
        Assert.All(action.Calls, call => Assert.Empty(call.PageIds));
        Assert.Equal(["exec:Rotate a.png", "exec:Rotate c.png"], _log);
    }

    [Fact]
    public async Task ItemFailures_AreReportedWithoutThrowing()
    {
        var ok = Image("ok");
        var notApplicable = Image("na");
        var readOnly = Image("ro");
        readOnly.PersistenceMode = PersistenceMode.ReadOnly;
        var createFails = Image("create");
        var executeFails = Image("exec");
        var nothing = Image("nothing");
        var group = Group(ok, notApplicable, readOnly, createFails, executeFails, nothing);
        group.SelectAll();
        var action = new FakeAction(_log)
        {
            Applies = d => d != notApplicable,
            ThrowOnCreate = d => d == createFails,
            FailOnExecute = d => d == executeFails,
            ReturnNull = d => d == nothing,
        };

        var result = await _router.ExecuteAsync(action, group, BatchScope.SelectedItems, null, Ct);

        Assert.Equal(6, result.Items.Count);
        Assert.Equal(BatchItemOutcome.Succeeded, result.Items[0].Outcome);
        Assert.Equal((BatchItemOutcome.Skipped, BatchCommandRouter.NotApplicableReason), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Equal((BatchItemOutcome.Skipped, BatchCommandRouter.ReadOnlyReason), (result.Items[2].Outcome, result.Items[2].Reason));
        Assert.Equal(BatchItemOutcome.Failed, result.Items[3].Outcome);
        Assert.IsType<InvalidOperationException>(result.Items[3].Error);
        Assert.Equal(BatchItemOutcome.Failed, result.Items[4].Outcome);
        Assert.Equal((BatchItemOutcome.Skipped, BatchCommandRouter.NothingToDoReason), (result.Items[5].Outcome, result.Items[5].Reason));
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(3, result.SkippedCount);
        Assert.Equal(2, result.FailedCount);
        Assert.True(result.HasFailures);
        Assert.False(result.AllSucceeded);
        Assert.False(executeFails.UndoStack.CanUndo);
        Assert.False(executeFails.IsDirty);
        Assert.True(ok.UndoStack.CanUndo);
    }

    [Fact]
    public async Task SelectedPages_PassesPagesInPageOrderAndPushesOneCommand()
    {
        var pdf = Pdf("report", 4);
        var group = Group(pdf);
        var pages = pdf.GetPayload<PdfDocState>().PageOrder;
        pdf.ViewState.SetSelectedPages([pages[3].Id, pages[1].Id]);
        var action = new FakeAction(_log);

        var result = await _router.ExecuteAsync(action, group, Ct);

        Assert.Equal(BatchScope.SelectedPages, result.Scope);
        Assert.Single(result.Items);
        Assert.Equal([pages[1].Id, pages[3].Id], action.Calls.Single().PageIds);
        Assert.Equal(1, pdf.UndoStack.UndoCount);
    }

    [Fact]
    public async Task SelectedPages_IgnoresIdsOfPagesThatNoLongerExist()
    {
        var pdf = Pdf("report", 3);
        var group = Group(pdf);
        var pages = pdf.GetPayload<PdfDocState>().PageOrder;
        pdf.ViewState.SetSelectedPages([Guid.NewGuid(), pages[2].Id, pages[0].Id]);
        var action = new FakeAction(_log);

        await _router.ExecuteAsync(action, group, BatchScope.SelectedPages, null, Ct);

        Assert.Equal([pages[0].Id, pages[2].Id], action.Calls.Single().PageIds);
    }

    [Fact]
    public async Task ActiveItem_PdfWithoutPageSelection_TargetsCurrentPage()
    {
        var pdf = Pdf("report", 4);
        pdf.ViewState.ActiveIndex = 2;
        var group = Group(pdf);
        var action = new FakeAction(_log);

        await _router.ExecuteAsync(action, group, Ct);

        Assert.Equal([pdf.GetPayload<PdfDocState>().PageOrder[2].Id], action.Calls.Single().PageIds);
    }

    [Fact]
    public void ResolveTargets_ImageActiveItem_TargetsWholeDocument()
    {
        var image = Image("photo");
        var group = Group(Image("other"), image);

        var targets = _router.ResolveTargets(group, BatchScope.ActiveItem);

        Assert.Same(image, Assert.Single(targets).Document);
        Assert.Empty(targets[0].PageIds);
    }

    [Fact]
    public void ResolveTargets_SelectedItemsInSidebarOrder()
    {
        var a = Image("a");
        var b = Image("b");
        var c = Image("c");
        var group = Group(a, b, c);
        group.Select(c.Id);
        group.Select(a.Id, SelectionModifier.Toggle);

        var targets = _router.ResolveTargets(group, BatchScope.SelectedItems);

        Assert.Equal([a, c], targets.Select(t => t.Document));
    }

    [Fact]
    public async Task EmptyGroup_ProducesEmptyResult()
    {
        var result = await _router.ExecuteAsync(new FakeAction(_log), new DocumentGroup(), BatchScope.SelectedItems, null, Ct);

        Assert.Empty(result.Items);
        Assert.False(result.AllSucceeded);
        Assert.False(result.HasFailures);
    }

    [Fact]
    public async Task Progress_IsReportedAfterEachDocument()
    {
        var group = Group(Image("a"), Image("b"), Image("c"), Image("d"));
        group.SelectAll();
        var progress = new SyncProgress();

        await _router.ExecuteAsync(new FakeAction(_log), group, BatchScope.SelectedItems, progress, Ct);

        Assert.Equal([0.25, 0.5, 0.75, 1.0], progress.Values);
    }

    [Fact]
    public async Task Cancellation_StopsTheBatch()
    {
        var group = Group(Image("a"), Image("b"));
        group.SelectAll();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _router.ExecuteAsync(new FakeAction(_log), group, BatchScope.SelectedItems, null, cts.Token));
        Assert.Empty(_log);
    }

    [Fact]
    public async Task NullArguments_Throw()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _router.ExecuteAsync(null!, new DocumentGroup(), BatchScope.ActiveItem, null, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _router.ExecuteAsync(new FakeAction(_log), null!, Ct));
        Assert.Throws<ArgumentNullException>(() => _router.ResolveScope(null!));
    }

    [Fact]
    public void BatchItemResult_Factories()
    {
        var id = Guid.NewGuid();
        var error = new InvalidOperationException("boom");

        Assert.Equal(new BatchItemResult(id, BatchItemOutcome.Succeeded), BatchItemResult.Succeeded(id));
        Assert.Equal("why", BatchItemResult.Skipped(id, "why").Reason);
        var failed = BatchItemResult.Failed(id, error);
        Assert.Same(error, failed.Error);
        Assert.Equal("boom", failed.Reason);
        Assert.Throws<ArgumentNullException>(() => BatchItemResult.Failed(id, null!));
    }

    private sealed class SyncProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    private sealed class FakeAction(List<string> log) : IBatchableAction
    {
        public string Name => "Rotate";

        public Func<PreviewDocument, bool> Applies { get; init; } = _ => true;

        public Func<PreviewDocument, bool> ThrowOnCreate { get; init; } = _ => false;

        public Func<PreviewDocument, bool> FailOnExecute { get; init; } = _ => false;

        public Func<PreviewDocument, bool> ReturnNull { get; init; } = _ => false;

        public List<(PreviewDocument Document, IReadOnlyList<Guid> PageIds)> Calls { get; } = [];

        public bool AppliesTo(PreviewDocument doc) => Applies(doc);

        public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
        {
            Calls.Add((doc, pageIds));
            if (ThrowOnCreate(doc))
            {
                throw new InvalidOperationException("Cannot create.");
            }

            if (ReturnNull(doc))
            {
                return ValueTask.FromResult<IDocumentCommand?>(null);
            }

            var cmd = new RecordingCommand($"{Name} {doc.DisplayName}", log) { FailOnExecute = FailOnExecute(doc) };
            return ValueTask.FromResult<IDocumentCommand?>(cmd);
        }
    }
}
