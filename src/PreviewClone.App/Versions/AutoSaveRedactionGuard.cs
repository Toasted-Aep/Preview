using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Versions;

/// <summary>
/// Persistence decorator that keeps staged redactions out of Auto-Save (M3-DESIGN §8): a save of a PDF that holds staged
/// redactions is refused unless it runs inside <see cref="ApproveExplicitSave"/>, which the shell's explicit Save / Save As
/// path opens after the permanent-redaction confirmation. It sits between the Export persistence service and the
/// Versioning decorator, so an idle Auto-Save flush that raced with a newly staged redaction fails (the document stays
/// dirty) instead of applying the redaction without consent. Everything else is forwarded unchanged.
/// </summary>
internal sealed class AutoSaveRedactionGuard : IDocumentPersistenceService
{
    private static readonly Lock s_sync = new();
    private static readonly Dictionary<PreviewDocument, int> s_approved = new(ReferenceEqualityComparer.Instance);

    /// <summary>Initializes a new instance of the <see cref="AutoSaveRedactionGuard"/> class.</summary>
    /// <param name="inner">The decorated persistence service.</param>
    public AutoSaveRedactionGuard(IDocumentPersistenceService inner) => Inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>Gets the decorated service.</summary>
    public IDocumentPersistenceService Inner { get; }

    /// <summary>
    /// Marks <paramref name="document"/> as being saved explicitly by the user (staged redactions confirmed) until the
    /// returned scope is disposed.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The approval scope.</returns>
    public static IDisposable ApproveExplicitSave(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (s_sync)
        {
            s_approved[document] = s_approved.GetValueOrDefault(document) + 1;
        }

        return new Approval(document);
    }

    /// <summary>Returns whether an explicit save of <paramref name="document"/> is in progress.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> inside <see cref="ApproveExplicitSave"/>.</returns>
    public static bool IsExplicitSaveApproved(PreviewDocument document)
    {
        lock (s_sync)
        {
            return s_approved.ContainsKey(document);
        }
    }

    /// <summary>
    /// Wraps the current (last non-keyed) <see cref="IDocumentPersistenceService"/> registration. Call after the Export layer
    /// registered persistence and <b>before</b> <c>AddPreviewCloneVersioning()</c>, whose decorator must stay outermost (the
    /// Auto-Save coordinator relies on it and on its per-document save gate).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection Decorate(IServiceCollection services)
    {
        return PersistenceDecoration.Decorate(services, static (_, inner) => new AutoSaveRedactionGuard(inner));
    }

    /// <inheritdoc />
    public Task SaveAsync(PreviewDocument document, CancellationToken ct)
    {
        EnsureAllowed(document);
        return Inner.SaveAsync(document, ct);
    }

    /// <inheritdoc />
    public Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        EnsureAllowed(document);
        return Inner.SaveAsAsync(document, path, ct);
    }

    /// <inheritdoc />
    public Task RevertAsync(PreviewDocument document, CancellationToken ct) => Inner.RevertAsync(document, ct);

    /// <inheritdoc />
    public Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct)
    {
        EnsureAllowed(document);
        return Inner.SaveDocumentAsync(document, ct);
    }

    /// <inheritdoc />
    public Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        EnsureAllowed(document);
        return Inner.SaveDocumentAsAsync(document, path, ct);
    }

    private static void EnsureAllowed(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (PreviewClone.Export.DocumentPersistenceService.HasStagedRedactions(document) && !IsExplicitSaveApproved(document))
        {
            throw new InvalidOperationException(
                $"“{document.DisplayName}” has staged redactions. They are applied permanently only by an explicit Save, never by Auto-Save.");
        }
    }

    private sealed class Approval(PreviewDocument document) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (s_sync)
            {
                var count = s_approved.GetValueOrDefault(document) - 1;
                if (count <= 0)
                {
                    s_approved.Remove(document);
                }
                else
                {
                    s_approved[document] = count;
                }
            }
        }
    }
}
