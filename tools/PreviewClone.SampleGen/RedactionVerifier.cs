using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.SampleGen;

/// <summary>
/// Verifies a PDF saved with permanent redactions (M2-DESIGN §4):
/// <c>--verify-redaction &lt;file&gt; --gone &lt;text&gt;... --kept &lt;text&gt;...</c>. Every <c>--gone</c> text must be absent from the
/// raw file and from every decoded stream, referenced or orphaned (<see cref="PdfRawInspector"/>), and from the extracted text;
/// every <c>--kept</c> text must still be extractable. Exit code 0 = verified.
/// </summary>
internal static class RedactionVerifier
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: --verify-redaction <file> --gone <text>... --kept <text>...");
            return 2;
        }

        var path = Path.GetFullPath(args[0]);
        var gone = new List<string>();
        var kept = new List<string>();
        for (var i = 1; i < args.Length - 1; i += 2)
        {
            (args[i] == "--gone" ? gone : args[i] == "--kept" ? kept : throw new ArgumentException($"Unknown option {args[i]}.")).Add(args[i + 1]);
        }

        var bytes = await File.ReadAllBytesAsync(path);
        var streams = PdfRawInspector.ScanStreams(bytes);
        Console.WriteLine($"{Path.GetFileName(path)}: {bytes.Length} bytes, {streams.Count} streams ({streams.Count(s => s.Decoded is null)} undecodable)");

        await using var services = new ServiceCollection().AddPreviewCloneOverlay().AddPreviewClonePdf().BuildServiceProvider();
        var engine = services.GetRequiredService<IPdfEngine>();
        var doc = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, CancellationToken.None);
        string text;
        try
        {
            var handle = engine.GetHandle(doc);
            var pages = new List<string>();
            for (var p = 0; p < handle.PageCount; p++)
            {
                pages.Add(await handle.GetPageTextAsync(p));
            }

            text = string.Join("\n", pages);
        }
        finally
        {
            await doc.DisposeAsync();
        }

        var ok = true;
        foreach (var g in gone)
        {
            var inRaw = PdfRawInspector.ContainsText(bytes, g);
            var inText = text.Contains(g, StringComparison.Ordinal);
            Console.WriteLine($"GONE  \"{g}\": raw/streams={(inRaw ? "FOUND" : "absent")}, extracted text={(inText ? "FOUND" : "absent")}");
            ok &= !inRaw && !inText;
        }

        foreach (var k in kept)
        {
            var inText = text.Contains(k, StringComparison.Ordinal);
            Console.WriteLine($"KEPT  \"{k}\": extracted text={(inText ? "present" : "MISSING")}");
            ok &= inText;
        }

        Console.WriteLine(ok ? "REDACTION VERIFIED" : "REDACTION VERIFICATION FAILED");
        return ok ? 0 : 1;
    }
}
