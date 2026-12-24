using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Services;

/// <summary>
/// Measures how long opening a PDF takes in the running App: the engine open (file read, page-tree scan, markup import) and
/// the time until the first canvas tile of the document has been rendered ("first page painted"). Both are logged once per
/// opened document at Information level, with the process's private memory, so long-document performance can be checked
/// from the log of an ordinary run.
/// </summary>
internal static class PdfOpenTrace
{
    private static readonly ConditionalWeakTable<IPdfDocumentHandle, Entry> s_pending = [];

    /// <summary>Returns the timestamp to pass to <see cref="Opened"/> (call right before the engine opens the file).</summary>
    /// <returns>The <see cref="Stopwatch"/> timestamp.</returns>
    public static long Begin() => Stopwatch.GetTimestamp();

    /// <summary>Logs the engine open time of a PDF and starts waiting for its first painted tile.</summary>
    /// <param name="document">The opened document (non-PDF documents are ignored).</param>
    /// <param name="start">The timestamp from <see cref="Begin"/>.</param>
    /// <param name="logger">The logger.</param>
    public static void Opened(PreviewDocument document, long start, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(logger);
        if (document.EngineHandle is not IPdfDocumentHandle handle)
        {
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        logger.LogInformation(
            "PDF open timing: {Name} ({Pages} pages) opened by the engine in {Milliseconds:F0} ms; private memory {Memory:F0} MB.",
            document.DisplayName,
            handle.PageCount,
            elapsed.TotalMilliseconds,
            PrivateMegabytes());
        s_pending.AddOrUpdate(handle, new Entry(start, document.DisplayName, logger));
    }

    /// <summary>Called when a canvas tile of <paramref name="handle"/> was rendered: logs the first one per document.</summary>
    /// <param name="handle">The document handle of the tile.</param>
    public static void TileRendered(IPdfDocumentHandle handle)
    {
        if (handle is null || !s_pending.TryGetValue(handle, out var entry))
        {
            return;
        }

        s_pending.Remove(handle);
        entry.Logger.LogInformation(
            "PDF open timing: {Name} first page painted {Milliseconds:F0} ms after the open started; private memory {Memory:F0} MB.",
            entry.Name,
            Stopwatch.GetElapsedTime(entry.Start).TotalMilliseconds,
            PrivateMegabytes());
    }

    private static double PrivateMegabytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64 / 1048576.0;
    }

    private sealed record Entry(long Start, string Name, ILogger Logger);
}
