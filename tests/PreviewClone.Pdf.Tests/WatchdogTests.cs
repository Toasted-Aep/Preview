using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Files that keep PDFium busy without end. A 7 KB file with a tree of form fields whose nodes share their children stopped
/// every PDF of the app, because all of them share the thread it blocked.
/// </summary>
/// <remarks>
/// Every test has a PDFium thread of its own with its own copies of the library, so that a blocked one does not disturb the
/// other tests.
/// </remarks>
public sealed class WatchdogTests(PdfFixture fixture)
{
    private static int s_copies;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABlockedPdf_IsGivenUp_AndTheOthersGoOnWithTheirChanges()
    {
        var host = CreateHost(copies: 2, giveUpAfter: 1.5);
        await using var worker = new PdfiumWorker(host, null);
        var states = Record(worker);
        var (engine, editor) = Services(worker);
        var pages = await TestPdfFactory.CreateAsync(worker, TestPdfFactory.StandardPages);
        var unchanged = await OpenAsync(engine, pages, "unchanged.pdf");
        var changed = await OpenAsync(engine, pages, "changed.pdf");
        var pageCount = changed.PageCount;
        await editor.DeletePagesAsync(changed, [0], Ct);
        await editor.RotatePagesAsync(changed, [0], 1, Ct);
        var rotation = (await changed.GetPageGeometryAsync(0, Ct)).Rotation;
        var text = await unchanged.GetPageTextAsync(1, Ct);
        var blocked = await OpenBlockingAsync(worker, "blocked.pdf");

        var never = blocked.GetPageTextAsync(0, Ct);
        var alsoBlocked = blocked.GetPageGeometryAsync(0, Ct);
        var waiting = unchanged.GetPageTextAsync(1, Ct);
        var clock = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<PdfNotRespondingException>(() => never).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.0, 10);
        Assert.Equal("blocked.pdf", failure.FileName);
        Assert.Contains("“blocked.pdf” does not respond", failure.Message, StringComparison.Ordinal);

        // What waited goes on in the other copy; the blocked document does not get another chance.
        Assert.Equal(text, await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await Assert.ThrowsAsync<PdfNotRespondingException>(() => alsoBlocked);
        await Assert.ThrowsAsync<PdfNotRespondingException>(() => blocked.GetPageTextAsync(0, Ct));
        await blocked.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // The changes that were not saved yet are still there and can be saved.
        Assert.Equal(pageCount - 1, changed.PageCount);
        Assert.Equal(rotation, (await changed.GetPageGeometryAsync(0, Ct)).Rotation);
        await editor.RotatePagesAsync(changed, [1], 1, Ct);
        var path = fixture.NewPath("changed.pdf");
        await editor.SaveAsync(changed, path, PdfSaveOptions.Default, Ct);
        var reopened = fixture.Handle(await fixture.OpenAsync(path));
        Assert.Equal((pageCount - 1, rotation), (reopened.PageCount, (await reopened.GetPageGeometryAsync(0, Ct)).Rotation));

        Assert.Equal([new PdfWorkStatus(PdfWorkState.Slow, "blocked.pdf"), new PdfWorkStatus(PdfWorkState.Stopped, "blocked.pdf")], states);
    }

    [Fact]
    public async Task TheUser_CanStopWaiting_AndClosingNeverWaits()
    {
        var host = CreateHost(copies: 2, giveUpAfter: 600);
        await using var worker = new PdfiumWorker(host, null);
        Assert.False(worker.StopWaiting());
        var (engine, _) = Services(worker);
        var pages = await TestPdfFactory.CreateAsync(worker, TestPdfFactory.StandardPages);
        var closed = await OpenAsync(engine, pages, "closed.pdf");
        var other = await OpenAsync(engine, pages, "other.pdf");
        var blocked = await OpenBlockingAsync(worker, "blocked.pdf");

        var never = blocked.GetPageTextAsync(0, Ct);
        await closed.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(new PdfWorkStatus(PdfWorkState.Slow, "blocked.pdf"), worker.Status);
        Assert.False(never.IsCompleted);

        Assert.True(worker.StopWaiting());
        await Assert.ThrowsAsync<PdfNotRespondingException>(() => never).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.NotEmpty(await other.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.False(worker.StopWaiting());
    }

    [Fact]
    public async Task AChangedDocument_IsLeftToTheUserLonger()
    {
        // Its changes are lost with it. An unchanged one would be given up after half a second.
        var host = CreateHost(copies: 2, giveUpAfter: 0.5, giveUpChangedAfter: 4);
        await using var worker = new PdfiumWorker(host, null);
        var (engine, _) = Services(worker);
        var other = await OpenAsync(engine, await TestPdfFactory.CreateAsync(worker, TestPdfFactory.StandardPages), "blocked.pdf");
        var blocked = await OpenBlockingAsync(worker, "blocked.pdf");
        await blocked.MutateAsync(_ => true, Ct); // A real edit of its page would already block.
        Assert.False(blocked.KeepsOthersWaiting);

        var never = blocked.GetPageTextAsync(0, Ct);
        await host.WhenSlow.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(blocked.KeepsOthersWaiting);
        Assert.False(other.KeepsOthersWaiting); // It has the same name.
        await Task.Delay(1500, Ct);
        Assert.False(never.IsCompleted);

        await Assert.ThrowsAsync<PdfNotRespondingException>(() => never).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.False(blocked.KeepsOthersWaiting);
        Assert.NotEmpty(await other.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task AFileThatEatsMemory_IsGivenUpEarly_AndStopped()
    {
        // A picture made of itself: every level draws the next one twice, and PDFium keeps an object for each.
        const long Limit = 300_000_000;
        var host = CreateHost(copies: 2, giveUpAfter: 600, maxMemory: Limit);
        await using var worker = new PdfiumWorker(host, null);
        var (engine, _) = Services(worker);
        var other = await OpenAsync(engine, await TestPdfFactory.CreateAsync(worker, TestPdfFactory.StandardPages), "other.pdf");
        var blocked = await OpenAsync(engine, NestedFormsPdf(34), "blocked.pdf");
        Assert.InRange(StuckThread.PrivateBytes(), 1, long.MaxValue);
        var id = (int)await worker.InvokeAsync(StuckThread.CurrentId, Ct);

        await Assert.ThrowsAsync<PdfNotRespondingException>(() => blocked.GetPageTextAsync(0, Ct)).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.NotEmpty(await other.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // The thread does nothing any more. The memory of the process says little: other tests run in it.
        var (state, reason, time) = Look();
        for (var i = 0; i < 100 && reason != ThreadWaitReason.Suspended; i++)
        {
            await Task.Delay(100, Ct);
            (state, reason, time) = Look();
        }

        Assert.Equal((System.Diagnostics.ThreadState.Wait, ThreadWaitReason.Suspended), (state, reason!.Value));
        await Task.Delay(1000, Ct);
        Assert.Equal((state, reason, time), Look());
        GC.Collect(); // The runtime can still stop all its threads.
        Assert.NotEmpty(await other.GetPageTextAsync(1, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        (System.Diagnostics.ThreadState State, ThreadWaitReason? Reason, TimeSpan Time) Look()
        {
            using var process = Process.GetCurrentProcess();
            var thread = process.Threads.Cast<ProcessThread>().Single(t => t.Id == id);
            return (thread.ThreadState, thread.ThreadState == System.Diagnostics.ThreadState.Wait ? thread.WaitReason : null, thread.TotalProcessorTime);
        }
    }

    [Fact]
    public async Task WithoutAnotherCopy_PdfsAreUnavailable_UntilTheCallComesBack()
    {
        var host = CreateHost(copies: 1, giveUpAfter: 0.6, freeze: false);
        await using var worker = new PdfiumWorker(host, null);
        var states = Record(worker);
        var (engine, _) = Services(worker);
        var other = await OpenAsync(engine, await TestPdfFactory.CreateAsync(worker, TestPdfFactory.StandardPages), "other.pdf");
        var text = await other.GetPageTextAsync(0, Ct);

        // 2^25 paths take some seconds, not for ever.
        var slow = await OpenBlockingAsync(worker, "slow.pdf", levels: 25);
        await Assert.ThrowsAsync<PdfNotRespondingException>(() => slow.GetPageTextAsync(0, Ct)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(PdfWorkState.Unavailable, states[^1].State);
        var refused = await Assert.ThrowsAsync<PdfNotRespondingException>(() => other.GetPageTextAsync(0, Ct)).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Contains("until Preview Clone is started again", refused.Message, StringComparison.Ordinal);

        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Assert.Equal(text, await other.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct));
                break;
            }
            catch (PdfNotRespondingException) when (clock.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(200, Ct);
            }
        }
    }

    [Fact]
    public async Task LongWorkThatMakesProgress_IsNotGivenUp()
    {
        var host = CreateHost(copies: 2, giveUpAfter: 0.8);
        await using var worker = new PdfiumWorker(host, null);
        var states = Record(worker);

        // Managed work is limited elsewhere, and a save calls back for every block it writes.
        await worker.InvokeAsync(() => Thread.Sleep(1500), Ct);
        var written = await worker.InvokeAsync(
            () =>
            {
                var document = NativeDocument.CreateNew();
                document.AppendBlankPages(new Core.Geometry.SizeD(200, 200), 3000);
                using var stream = new SlowStream();
                document.Save(stream, PdfiumConstants.SaveNoIncremental);
                document.ReleaseOnWorker();
                return stream.Elapsed;
            },
            Ct);

        Assert.True(written > TimeSpan.FromSeconds(1.2), $"The save took {written}.");
        Assert.DoesNotContain(states, s => s.State is PdfWorkState.Stopped or PdfWorkState.Unavailable);
    }

    [Fact]
    public async Task AFormWhosePathsNeverEnd_IsLeftAlone_AndTheRestOfTheFileWorks()
    {
        var bytes = SharedFieldsPdf(40);
        Assert.InRange(bytes.Length, 1, 10_000);
        var document = await fixture.OpenAsync(bytes).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var handle = fixture.Handle(document);

        Assert.True(handle.IsWithoutForms);
        Assert.Contains("A page", await handle.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct), StringComparison.Ordinal);
        Assert.Empty(await handle.GetFormFieldsAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await handle.RenderAsync(new PdfRenderRequest(0, 1, null, PdfRenderRequest.DefaultDisplayFlags, PdfRenderPurpose.Display), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(document.Capabilities.HasFlag(DocumentCapabilities.FormFill));

        // Undo, an edit of the file structure and a save open the file again: they must not forget it.
        await fixture.Editor.RotatePagesAsync(handle, [0], 1, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await handle.RestoreSnapshotAsync(await handle.CaptureSnapshotAsync(Ct), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await handle.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var path = fixture.NewPath("saved.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default with { FlattenAnnotations = true }, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var saved = PdfFileReader.Open(await File.ReadAllBytesAsync(path, Ct));
        Assert.NotNull(saved.ResolveDictionary(saved.GetCatalog()!["AcroForm"])!["Fields"]);
    }

    /// <summary>The field tree of an encrypted file can be read only with its password when it is in object streams.</summary>
    [Fact]
    public async Task SuchAForm_IsAlsoFoundInAnEncryptedFile()
    {
        var bytes = EncryptedPdfFactory.Encrypt(SharedFieldsPdf(40), EncryptionProfile.AesR6, "open", "owner", objectStreams: true);
        var path = fixture.WriteTemp(bytes, "locked.pdf");
        var options = DocumentOpenOptions.Default with { Password = "open" };
        var handle = fixture.Handle(await fixture.Engine.OpenAsync(new FileDocumentSource(path), options, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));

        Assert.True(handle.IsWithoutForms);
        Assert.Contains("A page", await handle.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsertingPagesOfSuchAFile_DoesNotBlockTheDocument()
    {
        var target = fixture.Handle(await fixture.OpenStandardAsync());
        var count = target.PageCount;
        var path = fixture.WriteTemp(SharedFieldsPdf(40), "fields.pdf");

        Assert.Equal(1, await fixture.Editor.InsertPagesFromFileAsync(target, 0, path, null, null, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal(count + 1, target.PageCount);
        Assert.Contains("A page", await target.GetPageTextAsync(0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADamagedFileWithThousandsOfOpenStreams_IsRefused_AndACutOffOneIsNot()
    {
        // PDFium looks for the end of each of them in the whole rest of the file.
        var good = Encoding.Latin1.GetString(SharedFieldsPdf(1));
        var hostile = good.Replace("startxref", "startxre_", StringComparison.Ordinal) + string.Concat(Enumerable.Repeat("7 0 obj <</L 1>> stream\n1 1 \n", 40_000));
        var path = fixture.WriteTemp(Encoding.Latin1.GetBytes(hostile), "streams.pdf");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.OpenAsync(path)).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.StartsWith("“streams.pdf” was not opened: it is damaged", error.Message, StringComparison.Ordinal);
        var target = fixture.Handle(await fixture.OpenStandardAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Editor.InsertPagesFromFileAsync(target, 0, path, null, null, Ct)).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var cutOff = Encoding.Latin1.GetBytes(good.Replace("startxref", "startxre_", StringComparison.Ordinal) + "99 0 obj <</Length 9000000>> stream\n" + new string('x', 5_000_000));
        Assert.Equal(1, fixture.Handle(await fixture.OpenAsync(cutOff)).PageCount);
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(200_000, false)]
    public async Task AFontWithAHugeCodeTable_IsRefused(int ranges, bool isFine)
    {
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var table = b.Add(PdfByteBuilder.Stream("begincmap\n100 begincodespacerange\n" + string.Concat(Enumerable.Range(0, ranges).Select(i => $"<{i:X8}><{i + 3:X8}>\n")) + "endcodespacerange\nendcmap"));
        var font = b.Add($"<< /Type /Font /Subtype /Type0 /BaseFont /X /Encoding {table} 0 R /DescendantFonts [<< /Type /Font /Subtype /CIDFontType2 /BaseFont /X /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> >>] >>");
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 24 Tf 40 700 Td <0001> Tj ET"));
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R >>")} 0 R] >>");
        var path = fixture.WriteTemp(b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R >>")), "font.pdf");
        if (isFine)
        {
            await fixture.OpenAsync(path);
            return;
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.OpenAsync(path)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.StartsWith("“font.pdf” was not opened: one of its fonts", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(12, true)]
    [InlineData(20, false)]
    public void TheFormCheck_CountsPaths_NotFields(int levels, bool isFine)
        => Assert.Equal(isFine, HostileContent.CanReadForm(PdfFileReader.Open(SharedFieldsPdf(levels)), Ct));

    /// <summary>Notes the states a worker reports, without waiting for them.</summary>
    private static List<PdfWorkStatus> Record(PdfiumWorker worker)
    {
        var states = new List<PdfWorkStatus>();
        worker.StatusChanged += (_, _) =>
        {
            lock (states)
            {
                states.Add(worker.Status);
            }
        };
        return states;
    }

    private (PdfiumEngine Engine, PdfiumStructureEditor Editor) Services(PdfiumWorker worker)
        => (new PdfiumEngine(worker, new FakeOverlayFactory(), fixture.Security), new PdfiumStructureEditor(fixture.Security));

    private async Task<PdfiumDocumentHandle> OpenAsync(PdfiumEngine engine, byte[] bytes, string name)
        => (PdfiumDocumentHandle)engine.GetHandle(await engine.OpenAsync(new FileDocumentSource(fixture.WriteTemp(bytes, name)), DocumentOpenOptions.Default, Ct));

    /// <summary>Opens the file whose form never ends without the check that keeps PDFium away from it.</summary>
    private static async Task<PdfiumDocumentHandle> OpenBlockingAsync(PdfiumWorker worker, string name, int levels = 40)
    {
        using var buffer = NativeMemoryBuffer.FromBytes(SharedFieldsPdf(levels));
        var native = await worker.InvokeAsync(() => NativeDocument.Load(buffer, null, name), Ct);
        return new PdfiumDocumentHandle(worker, native, 1, Path.GetFullPath(name), null, false);
    }

    private static PdfiumHost CreateHost(int copies, double giveUpAfter, bool freeze = true, long maxMemory = long.MaxValue, double giveUpChangedAfter = 0)
    {
        // Another file is another module with its own globals. The files stay: a loaded one cannot be deleted.
        var source = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), "native", PdfiumLibrary.SpareFileName);
        Assert.True(File.Exists(source), source);
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "watchdog")).FullName;
        var libraries = Enumerable.Range(0, copies).Select(_ =>
        {
            var file = Path.Combine(folder, $"pdfium-{Interlocked.Increment(ref s_copies)}.dll");
            if (!File.Exists(file))
            {
                File.Copy(source, file);
            }

            return PdfiumLibrary.FromFile(file);
        }).ToArray();
        return new PdfiumHost(libraries, new PdfiumWatchdogOptions
        {
            SlowAfter = TimeSpan.FromSeconds(0.4),
            GiveUpAfter = TimeSpan.FromSeconds(giveUpAfter),
            GiveUpChangedAfter = TimeSpan.FromSeconds(giveUpChangedAfter),
            Interval = TimeSpan.FromSeconds(0.1),
            FreezesLostThreads = freeze,
            MaxMemoryOfOneCall = maxMemory,
        });
    }

    /// <summary>A form of levels with two fields each, which share the two fields of the next level: 2^levels paths.</summary>
    private static byte[] SharedFieldsPdf(int levels)
    {
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var font = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var content = b.Add(PdfByteBuilder.Stream("BT /F1 24 Tf 40 700 Td (A page) Tj ET"));
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {content} 0 R >>");
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        var (left, right) = (b.Add("<< /FT /Tx /T (a) >>"), b.Add("<< /FT /Tx /T (b) >>"));
        for (var i = 1; i < levels; i++)
        {
            (left, right) = (b.Add($"<< /T (a) /Kids [{left} 0 R {right} 0 R] >>"), b.Add($"<< /T (b) /Kids [{left} 0 R {right} 0 R] >>"));
        }

        return b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R /AcroForm << /Fields [{left} 0 R {right} 0 R] >> >>"));
    }

    /// <summary>Forms that each draw the next one twice: 2^levels objects.</summary>
    private static byte[] NestedFormsPdf(int levels)
    {
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var form = b.Add(Form(string.Empty, "0 0 1 1 re f"));
        for (var i = 1; i < levels; i++)
        {
            form = b.Add(Form($"/Resources << /XObject << /A {form} 0 R >> >>", "/A Do /A Do"));
        }

        var content = b.Add(PdfByteBuilder.Stream("/A Do"));
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] /Resources << /XObject << /A {form} 0 R >> >> /Contents {content} 0 R >>")} 0 R] >>");
        return b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R >>"));

        static string Form(string keys, string content)
            => $"<< /Type /XObject /Subtype /Form /BBox [0 0 612 792] {keys} /Length {content.Length} >>\nstream\n{content}\nendstream";
    }

    /// <summary>A stream on a slow disk.</summary>
    private sealed class SlowStream : MemoryStream
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public TimeSpan Elapsed => _clock.Elapsed;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Thread.Sleep(100);
            base.Write(buffer);
        }
    }
}
