using System.Runtime.CompilerServices;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning.Internal;

/// <summary>
/// Serialises everything that writes a document's file (manual saves through <see cref="VersioningPersistenceService"/>,
/// Auto-Save flushes, restores): one asynchronous lock per document, released with the returned handle.
/// </summary>
internal static class DocumentSaveGate
{
    private static readonly ConditionalWeakTable<PreviewDocument, SemaphoreSlim> Gates = new();

    /// <summary>Waits for the document's gate. The continuation keeps the caller's synchronization context.</summary>
    /// <param name="document">The document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The handle that releases the gate.</returns>
    public static async Task<IDisposable> EnterAsync(PreviewDocument document, CancellationToken ct)
    {
        var gate = Gates.GetValue(document, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(true);
        return new Releaser(gate);
    }

    /// <summary>Returns whether a save, flush or restore of the document is running.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> while the gate is held.</returns>
    public static bool IsBusy(PreviewDocument document) => Gates.TryGetValue(document, out var gate) && gate.CurrentCount == 0;

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
