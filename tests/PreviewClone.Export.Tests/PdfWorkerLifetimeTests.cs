using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Overlay;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Export.Tests;

/// <summary>
/// The last PDF engine of a process is closed while the next one starts. Twice that ended the test process inside
/// <c>FPDF_LoadPage</c>: the old PDFium thread destroyed the library, which is one per process, under the new thread.
/// These tests are here and not in Pdf.Tests because the fixture there keeps one engine open for the whole run.
/// </summary>
public sealed class PdfWorkerLifetimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ClosingTheLastEngine_WhileTheNextOneStarts_NeverTakesTheLibraryAway()
    {
        var pdf = SecretPdfs.Create();
        var time = Stopwatch.StartNew();
        var rounds = 0;
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(
            async () =>
            {
                // The other tests of the process can keep the PDFium thread busy for a while.
                while (time.Elapsed < TimeSpan.FromSeconds(4) || (Volatile.Read(ref rounds) <= 20 && time.Elapsed < TimeSpan.FromSeconds(60)))
                {
                    await using var services = new ServiceCollection()
                        .AddSingleton<IOverlaySceneGraphFactory, OverlaySceneGraphFactory>()
                        .AddPreviewClonePdf()
                        .BuildServiceProvider();
                    var engine = services.GetRequiredService<IPdfEngine>();
                    await using var document = await engine.OpenAsync(new StreamDocumentSource(new MemoryStream(pdf), "round.pdf"), DocumentOpenOptions.Default, Ct);
                    var hits = await engine.GetHandle(document).SearchAsync(SecretPdfs.Secret, new PdfSearchOptions(MatchCase: true, PageIndices: [0]), Ct);
                    Assert.Single(hits);
                    Interlocked.Increment(ref rounds);
                }
            },
            Ct)));

        Assert.True(rounds > 20, $"Only {rounds} engines were opened and closed.");
    }
}
