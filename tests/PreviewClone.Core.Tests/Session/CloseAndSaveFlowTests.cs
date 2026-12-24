using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Tests.Session;

/// <summary>
/// The orders of events around closing and saving. The fake window writes down which document each call was about; questions,
/// pickers and writes stay open until the test ends them, so that every overlap can be played through.
/// </summary>
public sealed class CloseAndSaveFlowTests
{
    private readonly FakeWindow _w = new();

    // ---- The three reported defects -------------------------------------------------------------------------------------

    [Fact]
    public Task ClosingTwoTabsWhileASaveRuns_AsksAndSavesEachAboutItself() => UiThread.RunAsync(async () =>
    {
        var (big, a, b) = (_w.Open("big"), _w.Open("a"), _w.Open("b"));
        await Edit(big, a, b);
        var save = _w.Saves.SaveAsync(big, saveAs: false);

        var closeA = _w.CloseTab(a);
        var closeB = _w.CloseTab(b);
        await Settle();

        // Neither waits for the save of a third document, and only one question is open, about the first tab.
        Assert.Equal(["ask a"], _w.Asked);
        _w.Session.ActiveGroupId = _w.Session.Tabs.Single(t => t.Items.Contains(b)).GroupId; // whatever is on screen by now
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        _w.EndWrite(a);
        Assert.True(await closeA);
        await Settle();
        Assert.Equal(["ask a", "ask b"], _w.Asked);
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await closeB);

        Assert.Equal(["big", "a"], _w.Written);
        Assert.Equal([a, b], _w.Released);
        _w.EndWrite(big);
        Assert.Equal(DocumentSaveOutcome.Saved, await save);
        Assert.Same(big, Assert.Single(_w.Session.AllDocuments));
    });

    [Fact]
    public Task ClosingTheSameTabTwice_AsksOnce() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        var first = _w.CloseTab(a);
        var second = _w.CloseTab(a);
        var third = _w.Closes.CloseDocumentAsync(a); // File > Close of the only document in the tab
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await first);
        Assert.True(await second);
        Assert.True(await third);
        await Settle();
        Assert.Equal(["ask a"], _w.Asked);
        Assert.Equal([a], _w.Released);
        Assert.False(await _w.CloseTab(a)); // a click on a tab that is gone
    });

    [Fact]
    public Task ClosingATabAndTheWindow_AsksOncePerDocument() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        var tabA = _w.CloseTab(a);
        var tabB = _w.CloseTab(b);
        var window = _w.Closes.CloseWindowAsync();
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        _w.EndWrite(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        _w.EndWrite(b);
        Assert.True(await tabA);
        Assert.True(await tabB);
        Assert.True(await window);
        Assert.Equal(["ask a", "ask b"], _w.Asked);
        Assert.Equal(["a", "b"], _w.Written);
        Assert.True(_w.Closes.IsWindowClosed);
    });

    // ---- Cancel --------------------------------------------------------------------------------------------------------

    [Fact]
    public Task CancelOnATab_AlsoEndsTheWindowCloseThatWaited() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        var tab = _w.CloseTab(a);
        var other = _w.CloseTab(b);
        var window = _w.Closes.CloseWindowAsync();
        await Settle();
        _w.Answer(DocumentCloseAnswer.Cancel);
        Assert.False(await tab);
        await Settle();
        Assert.Equal(["ask a", "ask b"], _w.Asked); // the other tab is another request
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await other);
        Assert.False(await window);
        Assert.Same(a, Assert.Single(_w.Session.AllDocuments));
        Assert.True(a.IsDirty);

        // Nothing is stuck: the same requests ask again.
        var again = _w.Closes.CloseWindowAsync();
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await again);
    });

    [Fact]
    public Task CancelInTheFilePicker_KeepsTheTab() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a", path: null);
        await Edit(a);
        _w.PickedPath = null;
        var close = _w.CloseTab(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        Assert.False(await close);
        Assert.Empty(_w.Written);
        Assert.True(_w.Session.IsOpen(a));
    });

    [Fact]
    public Task FailedSave_KeepsTheTab() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.WriteError = new IOException("disk full");
        var close = _w.CloseTab(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        _w.EndWrite(a);
        Assert.False(await close);
        Assert.True(_w.Session.IsOpen(a));
        Assert.True(a.IsDirty);
        Assert.Equal(["failed a: disk full"], _w.Reports);
    });

    // ---- Waits and rechecks ---------------------------------------------------------------------------------------------

    [Fact]
    public Task ClosingWhileItsOwnSaveRuns_WaitsAndNeedsNoQuestion() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        var save = _w.Saves.SaveAsync(a, saveAs: false);
        var close = _w.CloseTab(a);
        await Settle();
        Assert.False(close.IsCompleted);
        Assert.Empty(_w.Asked);
        _w.EndWrite(a);
        Assert.Equal(DocumentSaveOutcome.Saved, await save);
        Assert.True(await close);
        Assert.Empty(_w.Asked);
    });

    [Fact]
    public Task ClosingAfterAFailedSave_Asks() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.WriteError = new IOException("disk full");
        _ = _w.Saves.SaveAsync(a, saveAs: false);
        var close = _w.CloseTab(a);
        _w.EndWrite(a);
        await Settle();
        Assert.Equal(["ask a"], _w.Asked);
        _w.Answer(DocumentCloseAnswer.Cancel);
        Assert.False(await close);
    });

    [Fact]
    public Task ClosingWhileAnEditRuns_AsksAboutThatEdit() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        var edit = new SlowCommand();
        var running = a.UndoStack.ExecuteAsync(edit);
        var close = _w.CloseTab(a); // still unchanged at this moment
        await Settle();
        Assert.False(close.IsCompleted);
        edit.End();
        await running;
        await Settle();
        Assert.Equal(["ask a"], _w.Asked);
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        _w.EndWrite(a);
        Assert.True(await close);
    });

    [Fact]
    public Task SavedWhileTheQuestionWaitedForAnotherSheet_IsNotAsked() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.SheetIsFree = new TaskCompletionSource();
        var close = _w.CloseTab(a);
        await Settle();
        a.UndoStack.MarkSaved(); // Auto-Save, or the Save command
        _w.SheetIsFree.SetResult();
        Assert.True(await close);
        Assert.Empty(_w.Asked);
        Assert.Empty(_w.Written);
    });

    [Fact]
    public Task EditedAgainWhileItsSaveForTheCloseRan_AsksAgain() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        var close = _w.CloseTab(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        await Edit(a); // the file being written does not hold this
        _w.EndWrite(a);
        await Settle();
        Assert.Equal(["ask a", "ask a"], _w.Asked);
        _w.Answer(DocumentCloseAnswer.Save);
        await Settle();
        _w.EndWrite(a);
        Assert.True(await close);
        Assert.Equal(["a", "a"], _w.Written);
    });

    [Fact]
    public Task DontSave_StillWaitsForARunningSave() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        var close = _w.CloseTab(a);
        await Settle();
        var export = _w.Work.BeginWork(a); // an export that started while the question was open
        _w.Answer(DocumentCloseAnswer.Discard);
        await Settle();
        Assert.False(close.IsCompleted);
        Assert.Empty(_w.Released);
        export.Dispose();
        Assert.True(await close);
        Assert.Equal([a], _w.Released);
    });

    [Fact]
    public Task AutoSave_ClosesWithoutAQuestion_UnlessItCannotSave() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        _w.AutoSaves.Add(a);
        var close = _w.Closes.CloseWindowAsync();
        await Settle();
        Assert.Equal(["ask b"], _w.Asked);
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await close);
    });

    [Fact]
    public Task TypedTextThatIsNoEditYet_IsAskedAbout() => UiThread.RunAsync(async () =>
    {
        // An open form field: the document counts as unchanged until its text is committed.
        var window = new FakeWindow();
        var a = window.Open("a");
        var b = window.Open("b");
        window.TypedText.UnionWith([a, b]);

        var tab = window.CloseTab(a);
        await Settle();
        Assert.Equal(["ask a"], window.Asked);
        window.Answer(DocumentCloseAnswer.Cancel);
        Assert.False(await tab);

        window.Asked.Clear();
        window.Session.RemoveGroup(window.Session.Tabs.First(t => t.Items.Contains(a)).GroupId);
        var close = window.Closes.CloseWindowAsync();
        await Settle();
        Assert.Equal(["ask b"], window.Asked);
        window.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await close);
    });

    [Fact]
    public Task WorkThatNeverEnds_HoldsAnUnchangedDocumentOnlyForTheLimit() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        _w.Closes.RunningWorkLimit = TimeSpan.FromMilliseconds(30);
        using var stuck = _w.Work.BeginWork(a);
        Assert.True(await _w.CloseTab(a));
        Assert.Empty(_w.Asked);
    });

    [Fact]
    public Task ASaveThatNeverEnds_LeavesTheTabOpenAndSaysSo() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.Closes.SaveLimit = TimeSpan.FromMilliseconds(30);
        var close = _w.CloseTab(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        Assert.False(await close);
        Assert.Equal(["still saving a"], _w.Reports);
        Assert.True(_w.Session.IsOpen(a));
    });

    [Fact]
    public Task ThePickerMayStayOpenLongerThanTheSaveLimit() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a", path: null);
        await Edit(a);
        _w.Closes.SaveLimit = TimeSpan.FromMilliseconds(5);
        _w.Picker = new TaskCompletionSource<string?>();
        var close = _w.CloseTab(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Save);
        await Task.Delay(100);
        Assert.False(close.IsCompleted);
        _w.EndWrite(a);
        _w.Picker.SetResult(@"C:\a.png");
        Assert.True(await close);
        Assert.Empty(_w.Reports);
    });

    // ---- The window ------------------------------------------------------------------------------------------------------

    [Fact]
    public Task DocumentsOpenedOrEditedDuringTheQuestions_AreAskedAboutToo() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(b);
        var window = _w.Closes.CloseWindowAsync(); // a is unchanged and already looked at
        await Settle();
        await Edit(a);
        var late = _w.Open("late");
        await Edit(late);
        _w.Answer(DocumentCloseAnswer.Discard);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await window);
        Assert.Equal(["ask b", "ask a", "ask late"], _w.Asked);
    });

    [Fact]
    public Task ADocumentClosedDuringTheWindowsQuestion_IsNotAskedAbout() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        var window = _w.Closes.CloseWindowAsync();
        await Settle();
        _w.Session.RemoveGroup(_w.Session.Tabs.Single(t => t.Items.Contains(b)).GroupId); // dragged into another window
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await window);
        Assert.Equal(["ask a"], _w.Asked);
    });

    [Fact]
    public Task ATabClosedAfterTheWindowsRequest_FollowsIt() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        var window = _w.Closes.CloseWindowAsync();
        var tab = _w.CloseTab(b);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await window);
        Assert.False(await tab); // the window releases it
        Assert.Equal(["ask a", "ask b"], _w.Asked);
        Assert.True(await _w.Closes.CloseWindowAsync());
    });

    // ---- Tabs with several documents -----------------------------------------------------------------------------------

    [Fact]
    public Task ClosingOneDocumentOfATab_LeavesTheOthers() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b", sameTab: true));
        await Edit(a, b);
        var close = _w.Closes.CloseDocumentAsync(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await close);
        Assert.Same(b, Assert.Single(_w.Session.AllDocuments));
        Assert.Equal([a], _w.Released);
    });

    [Fact]
    public Task ClosingATabWithSeveralDocuments_AsksAboutEach_AndCancelKeepsAll() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b", sameTab: true));
        await Edit(a, b);
        var close = _w.CloseTab(a);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Cancel);
        Assert.False(await close);
        Assert.Equal(["ask a", "ask b"], _w.Asked);
        Assert.Equal(2, _w.Session.AllDocuments.Count());
        Assert.True(a.IsDirty); // "Don't Save" took effect only together with the close
    });

    [Fact]
    public Task ClosingTheLastTwoDocumentsOneByOne_RemovesTheTab() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b", sameTab: true));
        await Edit(a);
        var first = _w.Closes.CloseDocumentAsync(a);
        var second = _w.Closes.CloseDocumentAsync(b);
        await Settle();
        _w.Answer(DocumentCloseAnswer.Discard);
        Assert.True(await first);
        Assert.True(await second);
        Assert.Empty(_w.Session.Tabs);
    });

    // ---- Saving ----------------------------------------------------------------------------------------------------------

    [Fact]
    public Task Save_WritesItsDocument_WhateverIsActive() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        Assert.Same(b, _w.Session.ActiveDocument);
        var save = _w.Saves.SaveAsync(a, saveAs: false);
        _w.EndWrite(a);
        Assert.Equal(DocumentSaveOutcome.Saved, await save);
        Assert.Equal(["a"], _w.Written);
        Assert.True(b.IsDirty);
    });

    [Fact]
    public Task SaveAs_ThatWasInThePickerWhenItsDocumentClosed_WritesNothing() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.Picker = new TaskCompletionSource<string?>();
        var save = _w.Saves.SaveAsync(a, saveAs: true);
        await Settle();
        _w.Session.RemoveGroup(_w.Session.Tabs[0].GroupId);
        _w.Picker.SetResult(@"C:\new.png");
        Assert.Equal(DocumentSaveOutcome.DocumentClosed, await save);
        Assert.Empty(_w.Written);
    });

    [Fact]
    public Task SavesOfOneDocument_RunOneAfterTheOther_AndDoNotPileUp() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        var first = _w.Saves.SaveAsync(a, saveAs: false);
        var second = _w.Saves.SaveAsync(a, saveAs: false);
        var third = _w.Saves.SaveAsync(a, saveAs: false);
        Assert.Same(second, third);
        await Settle();
        Assert.Equal(["a"], _w.Written);
        _w.EndWrite(a);
        await first;
        await Settle();
        Assert.Equal(["a", "a"], _w.Written);
        _w.EndWrite(a);
        await second;
        Assert.False(_w.Work.IsBusy(a));
    });

    [Fact]
    public Task ASecondSaveAs_JoinsTheOneWhosePickerIsOpen() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        _w.Picker = new TaskCompletionSource<string?>();
        var first = _w.Saves.SaveAsync(a, saveAs: true);
        Assert.Same(first, _w.Saves.SaveAsync(a, saveAs: true));
        _w.EndWrite(a);
        _w.Picker.SetResult(@"C:\new.png");
        Assert.Equal(DocumentSaveOutcome.Saved, await first);
        Assert.Equal([@"C:\new.png"], _w.Paths);
        _w.EndWrite(a);
        Assert.NotSame(first, _w.Saves.SaveAsync(a, saveAs: true));
    });

    [Fact]
    public Task SavesOfTwoDocuments_RunAtTheSameTime() => UiThread.RunAsync(async () =>
    {
        var (a, b) = (_w.Open("a"), _w.Open("b"));
        await Edit(a, b);
        var saves = new[] { _w.Saves.SaveAsync(a, saveAs: false), _w.Saves.SaveAsync(b, saveAs: false) };
        await Settle();
        Assert.Equal(["a", "b"], _w.Written);
        _w.EndWrite(b);
        _w.EndWrite(a);
        Assert.All(await Task.WhenAll(saves), o => Assert.Equal(DocumentSaveOutcome.Saved, o));
    });

    [Fact]
    public Task Save_WaitsForARunningEdit() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        var edit = new SlowCommand();
        var running = a.UndoStack.ExecuteAsync(edit);
        var save = _w.Saves.SaveAsync(a, saveAs: false);
        await Settle();
        Assert.Empty(_w.Written);
        edit.End();
        await running;
        _w.EndWrite(a);
        Assert.Equal(DocumentSaveOutcome.Saved, await save);
        Assert.False(a.IsDirty);
    });

    [Fact]
    public Task RedactionsStagedWhileThePickerWasOpen_AreConfirmedToo() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.Redactions = 1;
        _w.Picker = new TaskCompletionSource<string?>();
        var save = _w.Saves.SaveAsync(a, saveAs: true);
        await Settle();
        _w.Redactions = 3;
        _w.Picker.SetResult(@"C:\new.pdf");
        _w.EndWrite(a);
        Assert.Equal(DocumentSaveOutcome.Saved, await save);
        Assert.Equal(["redact a 1", "redact a 3"], _w.Reports);
    });

    [Fact]
    public Task ProtectedPicture_AsksForAFile_AndStaysOpenWhenThatIsCancelled() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        ((ImageDocState)a.Payload).FileOnlyContent = FileOnlyContent.Layers;
        await Edit(a);
        _w.PickedPath = null;
        Assert.Equal(DocumentSaveOutcome.Cancelled, await _w.Saves.SaveAsync(a, saveAs: false));
        Assert.Empty(_w.Written);
        _w.PickedPath = @"C:\copy.psd";
        var save = _w.Saves.SaveAsync(a, saveAs: false);
        await Settle();
        _w.EndWrite(a);
        Assert.Equal(DocumentSaveOutcome.Saved, await save);
        Assert.Equal([@"C:\copy.psd"], _w.Paths);
    });

    [Theory]
    [InlineData(true, WellKnownFormatIds.Jpeg, DocumentSaveOutcome.Saved, 1)]
    [InlineData(false, WellKnownFormatIds.Jpeg, DocumentSaveOutcome.Cancelled, 1)]
    [InlineData(false, WellKnownFormatIds.Png, DocumentSaveOutcome.Saved, 0)]
    public Task TransparencyThatTheFormatCannotStore_BecomesPng(bool accepts, string format, DocumentSaveOutcome expected, int questions) => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        ((ImageDocState)a.Payload).SourceFormatId = format;
        await Edit(a);
        _w.AcceptsPng = accepts;
        _w.PickedPath = @"C:\a.png";
        var save = _w.Saves.SaveAsync(a, saveAs: false);
        await Settle();
        _w.EndWrite(a, new DocumentWriteResult("no transparency"));
        await Settle();
        if (expected == DocumentSaveOutcome.Saved)
        {
            _w.EndWrite(a);
        }

        Assert.Equal(expected, await save);
        Assert.Equal(questions, _w.Reports.Count(r => r == "png a"));
    });

    [Fact]
    public Task AnErrorInTheWindow_IsReportedAndEndsTheSave() => UiThread.RunAsync(async () =>
    {
        var a = _w.Open("a");
        await Edit(a);
        _w.Picker = new TaskCompletionSource<string?>();
        var save = _w.Saves.SaveAsync(a, saveAs: true);
        _w.Picker.SetException(new InvalidOperationException("no picker"));
        Assert.Equal(DocumentSaveOutcome.Failed, await save);
        Assert.Equal(["failed a: no picker"], _w.Reports);
        Assert.False(_w.Work.IsBusy(a));
    });

    // ---- Every order of a small set of events ---------------------------------------------------------------------------

    /// <summary>
    /// Plays 400 random orders of closing, saving, editing and answering with a fixed seed. Whatever the order: a document is
    /// saved, given up by the user or still open; it is released once; no question is about a closed or unchanged document.
    /// </summary>
    [Fact]
    public Task RandomOrders_NeverLoseAChange() => UiThread.RunAsync(async () =>
    {
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var w = new FakeWindow();
            var docs = new[] { w.Open("a"), w.Open("b"), w.Open("c", sameTab: true) };
            var tasks = new List<Task>();
            for (var step = 0; step < 24; step++)
            {
                var doc = docs[random.Next(docs.Length)];
                switch (random.Next(8))
                {
                    case 0 or 1 when w.Session.IsOpen(doc) && !w.Closes.IsWindowClosed:
                        await Edit(doc);
                        break;
                    case 2 when w.Session.IsOpen(doc):
                        tasks.Add(w.Saves.SaveAsync(doc, saveAs: false));
                        break;
                    case 3:
                        tasks.Add(w.Closes.CloseDocumentAsync(doc));
                        break;
                    case 4 when w.Session.Tabs.Count > 0:
                        tasks.Add(w.Closes.CloseGroupAsync(w.Session.Tabs[random.Next(w.Session.Tabs.Count)].GroupId));
                        break;
                    case 5 when random.Next(4) == 0:
                        tasks.Add(w.Closes.CloseWindowAsync());
                        break;
                    case 6 when w.HasQuestion:
                        w.Answer((DocumentCloseAnswer)random.Next(3));
                        break;
                    case 7:
                        w.EndAnyWrite();
                        break;
                }

                await Settle();
            }

            var all = Task.WhenAll(tasks);
            for (var i = 0; i < 200 && !all.IsCompleted; i++)
            {
                if (w.HasQuestion)
                {
                    w.Answer(DocumentCloseAnswer.Save);
                }

                w.EndAnyWrite();
                await Settle();
            }

            Assert.True(all.IsCompletedSuccessfully, $"seed {seed}: something never ended");
            Assert.True(w.WrongQuestions.Count == 0, $"seed {seed}: {string.Join(", ", w.WrongQuestions)}");
            Assert.Equal(w.Released.Count, w.Released.Distinct().Count());
            foreach (var doc in docs.Where(d => d.UndoStack.IsDirty))
            {
                var isOpen = w.Session.IsOpen(doc) && !w.Closes.IsWindowClosed;
                Assert.True(isOpen || w.GivenUp.Contains(doc), $"seed {seed}: the change of {doc.DisplayName} was lost");
            }
        }
    });

    /// <summary>Lets everything run that can run without a further event.</summary>
    private static async Task Settle()
    {
        for (var i = 0; i < 60; i++)
        {
            await Task.Yield();
        }
    }

    private static async Task Edit(params PreviewDocument[] documents)
    {
        foreach (var document in documents)
        {
            await document.UndoStack.ExecuteAsync(new RecordingCommand("edit", []));
        }
    }

    /// <summary>
    /// Runs a test on one thread like the window does: continuations queue up behind each other, so an order played by a test is
    /// the same in every run.
    /// </summary>
    private sealed class UiThread : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public static Task RunAsync(Func<Task> test) => Task.Run(() =>
        {
            var ui = new UiThread();
            var previous = Current;
            SetSynchronizationContext(ui);
            try
            {
                var running = test();
                running.ContinueWith(_ => ui._queue.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                foreach (var (callback, state) in ui._queue.GetConsumingEnumerable())
                {
                    callback(state);
                }

                running.GetAwaiter().GetResult();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        });

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.Add((d, state));
            }
        }
    }

    private sealed class SlowCommand() : DocumentCommand("slow", CommandCategory.Raster)
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void End() => _ended.SetResult();

        public override ValueTask ExecuteAsync(CancellationToken ct = default) => new(_ended.Task);

        public override ValueTask UndoAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    /// <summary>A window whose sheets, pickers and files are played by the test.</summary>
    private sealed class FakeWindow : IDocumentCloseHost, IDocumentSaveHost
    {
        private readonly Dictionary<PreviewDocument, (TaskCompletionSource<DocumentWriteResult> End, SavePoint Point)> _writes = [];
        private readonly HashSet<PreviewDocument> _endAtOnce = [];
        private (PreviewDocument Document, TaskCompletionSource<DocumentCloseAnswer> Answer)? _question;

        public FakeWindow()
        {
            Saves = new DocumentSaveFlow(Session, Work, this);
            Closes = new DocumentCloseFlow(Session, Work, Saves, this);
        }

        public WindowSession Session { get; } = new();

        public DocumentWorkTracker Work { get; } = new();

        public DocumentSaveFlow Saves { get; }

        public DocumentCloseFlow Closes { get; }

        public List<string> Asked { get; } = [];

        public List<string> Written { get; } = [];

        public List<string?> Paths { get; } = [];

        public List<string> Reports { get; } = [];

        public List<string> WrongQuestions { get; } = [];

        public List<PreviewDocument> Released { get; } = [];

        public HashSet<PreviewDocument> GivenUp { get; } = [];

        public HashSet<PreviewDocument> AutoSaves { get; } = [];

        /// <summary>Gets the documents with typed text that is not a command yet.</summary>
        public HashSet<PreviewDocument> TypedText { get; } = [];

        public TaskCompletionSource? SheetIsFree { get; set; }

        public TaskCompletionSource<string?>? Picker { get; set; }

        public string? PickedPath { get; set; } = @"C:\picked.png";

        public bool AcceptsPng { get; set; } = true;

        public int Redactions { get; set; }

        public Exception? WriteError { get; set; }

        public bool HasQuestion => _question is not null;

        public PreviewDocument Open(string name, string? path = "", bool sameTab = false)
        {
            var document = new PreviewDocument(
                new ImageDocState([ImageFrameBuffer.Create(2, 2, PixelFormatKind.Bgra8Premultiplied)]),
                path is null ? null : $@"C:\{name}.png") { DisplayName = name };
            if (sameTab)
            {
                Session.Tabs[^1].Add(document);
            }
            else
            {
                var group = new DocumentGroup();
                group.Add(document);
                Session.AddGroup(group);
            }

            return document;
        }

        public Task<bool> CloseTab(PreviewDocument document)
            => Closes.CloseGroupAsync(Session.Tabs.FirstOrDefault(t => t.Items.Contains(document))?.GroupId ?? Guid.NewGuid());

        public void Answer(DocumentCloseAnswer answer)
        {
            var (document, source) = _question ?? throw new InvalidOperationException("No question is open.");
            _question = null;
            if (answer == DocumentCloseAnswer.Discard)
            {
                GivenUp.Add(document);
            }

            source.SetResult(answer);
        }

        /// <summary>Ends the write of the document that runs, or the next one as soon as it starts.</summary>
        public void EndWrite(PreviewDocument document, DocumentWriteResult? result = null)
        {
            if (!_writes.Remove(document, out var write))
            {
                _endAtOnce.Add(document);
                return;
            }

            End(document, write.End, write.Point, result ?? new DocumentWriteResult());
        }

        public void EndAnyWrite()
        {
            if (_writes.Count > 0)
            {
                EndWrite(_writes.Keys.First());
            }
        }

        public Task CommitPendingEditsAsync(PreviewDocument document)
            => TypedText.Remove(document) ? document.UndoStack.ExecuteAsync(new RecordingCommand("typed text", [])) : Task.CompletedTask;

        public Task<bool> TryAutoSaveAsync(PreviewDocument document)
        {
            if (AutoSaves.Contains(document))
            {
                document.UndoStack.MarkSaved();
            }

            return Task.FromResult(AutoSaves.Contains(document));
        }

        public async Task<DocumentCloseAnswer> AskAsync(PreviewDocument document, Func<bool> isStillNeeded)
        {
            await (SheetIsFree?.Task ?? Task.CompletedTask);
            if (!isStillNeeded())
            {
                return DocumentCloseAnswer.NotNeeded;
            }

            if (_question is not null || !Session.IsOpen(document) || !document.IsDirty)
            {
                WrongQuestions.Add(document.DisplayName);
            }

            Asked.Add($"ask {document.DisplayName}");
            var answer = new TaskCompletionSource<DocumentCloseAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            _question = (document, answer);
            return await answer.Task;
        }

        public Task ReportStillSavingAsync(PreviewDocument document) => Report($"still saving {document.DisplayName}");

        public async Task ReleaseAsync(PreviewDocument document)
        {
            Released.Add(document);
            await document.DisposeAsync();
        }

        public Task<DocumentSaveOutcome> SaveSceneAsync(PreviewDocument document, bool saveAs) => throw new NotSupportedException();

        public Task<DocumentSaveOutcome?> TrySaveVersionAsync(PreviewDocument document) => Task.FromResult<DocumentSaveOutcome?>(null);

        public int CountStagedRedactions(PreviewDocument document) => Redactions;

        public async Task<bool> ConfirmRedactionsAsync(PreviewDocument document, int count)
        {
            await Report($"redact {document.DisplayName} {count}");
            return true;
        }

        public Task<string?> PickSavePathAsync(PreviewDocument document, bool asPng) => Picker?.Task ?? Task.FromResult(PickedPath);

        public async Task<bool> ConfirmPngAsync(PreviewDocument document, string reason)
        {
            await Report($"png {document.DisplayName}");
            return AcceptsPng;
        }

        public Task<DocumentWriteResult> WriteAsync(PreviewDocument document, string? path)
        {
            Written.Add(document.DisplayName);
            Paths.Add(path);
            Assert.False(_writes.ContainsKey(document), "two writes of one document at a time");
            var end = new TaskCompletionSource<DocumentWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var point = document.UndoStack.GetCurrentSavePoint();
            if (_endAtOnce.Remove(document))
            {
                End(document, end, point, new DocumentWriteResult());
            }
            else
            {
                _writes.Add(document, (end, point));
            }

            return end.Task;
        }

        public Task ReportSaveFailureAsync(PreviewDocument document, Exception error) => Report($"failed {document.DisplayName}: {error.Message}");

        private void End(PreviewDocument document, TaskCompletionSource<DocumentWriteResult> end, SavePoint point, DocumentWriteResult result)
        {
            if (WriteError is { } error)
            {
                end.SetException(error);
                return;
            }

            if (result.NeedsPngReason is null)
            {
                document.UndoStack.MarkSaved(point);
            }

            end.SetResult(result);
        }

        private Task Report(string text)
        {
            Reports.Add(text);
            return Task.CompletedTask;
        }
    }
}
