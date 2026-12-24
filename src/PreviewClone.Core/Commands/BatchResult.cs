using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Commands;

/// <summary>The outcome of a batch action for one document.</summary>
public enum BatchItemOutcome
{
    /// <summary>The command executed and was pushed on the document's stack.</summary>
    Succeeded,

    /// <summary>The action did not apply, the document is read-only, or there was nothing to do.</summary>
    Skipped,

    /// <summary>Creating or executing the command failed.</summary>
    Failed,
}

/// <summary>The result of a batch action for one document.</summary>
/// <param name="DocumentId">The document identifier.</param>
/// <param name="Outcome">The outcome.</param>
/// <param name="Error">The failure, for <see cref="BatchItemOutcome.Failed"/>.</param>
/// <param name="Reason">A human-readable reason, for <see cref="BatchItemOutcome.Skipped"/>.</param>
public sealed record BatchItemResult(Guid DocumentId, BatchItemOutcome Outcome, Exception? Error = null, string? Reason = null)
{
    /// <summary>Creates a success result.</summary>
    /// <param name="documentId">The document identifier.</param>
    /// <returns>The result.</returns>
    public static BatchItemResult Succeeded(Guid documentId) => new(documentId, BatchItemOutcome.Succeeded);

    /// <summary>Creates a skipped result.</summary>
    /// <param name="documentId">The document identifier.</param>
    /// <param name="reason">Why the document was skipped.</param>
    /// <returns>The result.</returns>
    public static BatchItemResult Skipped(Guid documentId, string reason) => new(documentId, BatchItemOutcome.Skipped, null, reason);

    /// <summary>Creates a failure result.</summary>
    /// <param name="documentId">The document identifier.</param>
    /// <param name="error">The failure.</param>
    /// <returns>The result.</returns>
    public static BatchItemResult Failed(Guid documentId, Exception error)
        => new(documentId, BatchItemOutcome.Failed, error ?? throw new ArgumentNullException(nameof(error)), error.Message);
}

/// <summary>The result of a batch action.</summary>
/// <param name="Scope">The scope the action was applied with.</param>
/// <param name="Items">One result per target document, in sidebar order.</param>
public sealed record BatchResult(BatchScope Scope, IReadOnlyList<BatchItemResult> Items)
{
    /// <summary>Gets the number of successful items.</summary>
    public int SucceededCount => Items.Count(i => i.Outcome == BatchItemOutcome.Succeeded);

    /// <summary>Gets the number of skipped items.</summary>
    public int SkippedCount => Items.Count(i => i.Outcome == BatchItemOutcome.Skipped);

    /// <summary>Gets the number of failed items.</summary>
    public int FailedCount => Items.Count(i => i.Outcome == BatchItemOutcome.Failed);

    /// <summary>Gets a value indicating whether at least one item failed.</summary>
    public bool HasFailures => Items.Any(i => i.Outcome == BatchItemOutcome.Failed);

    /// <summary>Gets a value indicating whether every item succeeded (and there was at least one).</summary>
    public bool AllSucceeded => Items.Count > 0 && Items.All(i => i.Outcome == BatchItemOutcome.Succeeded);
}

/// <summary>One resolved target of a batch action.</summary>
/// <param name="Document">The document.</param>
/// <param name="PageIds">The target pages in page order, or empty for the whole document.</param>
public sealed record BatchTarget(PreviewDocument Document, IReadOnlyList<Guid> PageIds);
