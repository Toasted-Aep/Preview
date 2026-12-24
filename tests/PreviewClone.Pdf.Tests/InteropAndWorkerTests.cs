using System.Reflection;
using System.Runtime.InteropServices;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

public sealed class InteropAndWorkerTests(PdfFixture fixture)
{
    [Fact]
    public void EveryBoundPdfiumExport_ExistsInTheShippedLibrary()
    {
        fixture.RequirePdfium();
        Assert.True(NativeLibrary.TryLoad(PdfiumNative.LibraryName, typeof(PdfiumNative).Assembly, null, out var module), "pdfium could not be loaded.");

        var bound = PdfiumNative.FunctionNames;

        Assert.True(bound.Count > 100, $"Only {bound.Count} bindings were found.");
        var missing = bound.Where(name => !NativeLibrary.TryGetExport(module, name, out _)).ToArray();
        Assert.True(missing.Length == 0, "Missing pdfium exports: " + string.Join(", ", missing));

        // Every entry of the table has the method that calls it, and no method calls anything else.
        var methods = typeof(PdfiumNative).GetMethods(BindingFlags.Static | BindingFlags.Public).Select(m => m.Name).Where(n => n.StartsWith("FPDF", StringComparison.Ordinal) || n.StartsWith("FORM", StringComparison.Ordinal));
        Assert.Equal(bound.Order(StringComparer.Ordinal), methods.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ChromaticFillInspectionExports_AreBound_AndResolveInTheShippedLibrary()
    {
        // M2-DESIGN §3 bucket 3: every export the filled-path region inspection relies on.
        string[] required =
        [
            "FPDF_GetPageWidthF", "FPDF_GetPageHeightF", "FPDFPage_CountObjects", "FPDFPage_GetObject", "FPDFPageObj_GetType",
            "FPDFPageObj_GetMatrix", "FPDFPageObj_GetBounds", "FPDFPageObj_GetFillColor", "FPDFPath_GetDrawMode",
            "FPDFPath_CountSegments", "FPDFPath_GetPathSegment", "FPDFPathSegment_GetPoint", "FPDFPathSegment_GetType",
            "FPDFPathSegment_GetClose", "FPDFPageObj_GetClipPath", "FPDFClipPath_CountPaths", "FPDFClipPath_CountPathSegments",
            "FPDFClipPath_GetPathSegment", "FPDFFormObj_CountObjects", "FPDFFormObj_GetObject",
        ];
        fixture.RequirePdfium();
        Assert.True(NativeLibrary.TryLoad(PdfiumNative.LibraryName, typeof(PdfiumNative).Assembly, null, out var module), "pdfium could not be loaded.");
        var bound = PdfiumNative.FunctionNames.ToHashSet(StringComparer.Ordinal);

        var unbound = required.Where(name => !bound.Contains(name)).ToArray();
        var unresolved = required.Where(name => !NativeLibrary.TryGetExport(module, name, out _)).ToArray();
        Assert.True(unbound.Length == 0, "Not bound in PdfiumNative: " + string.Join(", ", unbound));
        Assert.True(unresolved.Length == 0, "Missing pdfium exports: " + string.Join(", ", unresolved));
    }

    [Fact]
    public async Task Worker_RunsEveryCallOnOneDedicatedThread_AndNeverContinuesOnIt()
    {
        fixture.RequirePdfium();
        var worker = fixture.Worker;
        var ids = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => worker.InvokeAsync(() => (Environment.CurrentManagedThreadId, worker.IsWorkerThread), TestContext.Current.CancellationToken))));

        Assert.All(ids, x => Assert.Equal(worker.WorkerThreadId, x.CurrentManagedThreadId));
        Assert.All(ids, x => Assert.True(x.IsWorkerThread));
        await worker.InvokeAsync(() => 0, TestContext.Current.CancellationToken);
        Assert.False(worker.IsWorkerThread);
    }

    [Fact]
    public async Task Worker_QueuedWorkCancelledBeforeItStarts_NeverRuns()
    {
        fixture.RequirePdfium();
        using var gate = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        var blocker = fixture.Worker.InvokeAsync(() => gate.Wait(TimeSpan.FromSeconds(10)), TestContext.Current.CancellationToken);
        var ran = false;
        var queued = fixture.Worker.InvokeAsync(() => ran = true, cts.Token);

        await cts.CancelAsync();
        gate.Set();
        await blocker;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False(ran);
    }

    [Fact]
    public async Task Worker_PropagatesExceptionsToTheCaller()
    {
        fixture.RequirePdfium();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Worker.InvokeAsync<int>(() => throw new InvalidOperationException("boom"), TestContext.Current.CancellationToken));
        Assert.Equal("boom", error.Message);
    }
}
