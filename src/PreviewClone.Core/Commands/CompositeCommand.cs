using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace PreviewClone.Core.Commands;

/// <summary>
/// Executes child commands in order and undoes them in reverse order as one undo step. Execution is all-or-nothing:
/// if child <c>k</c> fails, children <c>k-1 … 0</c> are undone and the original exception is rethrown (wrapped in an
/// <see cref="AggregateException"/> together with rollback failures, if any). Undo is symmetric: if a child fails to
/// undo, the children already undone are re-executed.
/// </summary>
public sealed class CompositeCommand : DocumentCommand
{
    private readonly IDocumentCommand[] _children;

    /// <summary>Initializes a composite command.</summary>
    /// <param name="description">The user-facing description.</param>
    /// <param name="children">The children, in execution order.</param>
    /// <param name="category">
    /// The category; when omitted, the common category of the children, or <see cref="CommandCategory.Structural"/> when
    /// they differ or there are none.
    /// </param>
    public CompositeCommand(string description, IEnumerable<IDocumentCommand> children, CommandCategory? category = null)
        : this(description, Materialize(children), category)
    {
    }

    private CompositeCommand(string description, IDocumentCommand[] children, CommandCategory? category)
        : base(description, category ?? InferCategory(children))
    {
        _children = children;
    }

    /// <summary>Gets the children in execution order.</summary>
    public IReadOnlyList<IDocumentCommand> Children => _children;

    /// <summary>Gets a value indicating whether the composite has no children (a no-op).</summary>
    public bool IsEmpty => _children.Length == 0;

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        for (var k = 0; k < _children.Length; k++)
        {
            try
            {
                await _children[k].ExecuteAsync(ct);
            }
            catch (Exception ex)
            {
                var rollbackErrors = new List<Exception>();
                for (var j = k - 1; j >= 0; j--)
                {
                    try
                    {
                        await _children[j].UndoAsync(CancellationToken.None);
                    }
                    catch (Exception rollbackError)
                    {
                        rollbackErrors.Add(rollbackError);
                    }
                }

                ThrowWithRollbackErrors(ex, rollbackErrors, "executing");
            }
        }
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        for (var k = _children.Length - 1; k >= 0; k--)
        {
            try
            {
                await _children[k].UndoAsync(ct);
            }
            catch (Exception ex)
            {
                var restoreErrors = new List<Exception>();
                for (var j = k + 1; j < _children.Length; j++)
                {
                    try
                    {
                        await _children[j].ExecuteAsync(CancellationToken.None);
                    }
                    catch (Exception restoreError)
                    {
                        restoreErrors.Add(restoreError);
                    }
                }

                ThrowWithRollbackErrors(ex, restoreErrors, "undoing");
            }
        }
    }

    /// <inheritdoc />
    public override string ToString() => $"{Description} ({Category}, {_children.Length} children)";

    [DoesNotReturn]
    private static void ThrowWithRollbackErrors(Exception original, List<Exception> rollbackErrors, string phase)
    {
        if (rollbackErrors.Count == 0)
        {
            ExceptionDispatchInfo.Capture(original).Throw();
        }

        rollbackErrors.Insert(0, original);
        throw new AggregateException($"A child command failed while {phase} a composite command and restoring the previous state also failed.", rollbackErrors);
    }

    private static IDocumentCommand[] Materialize(IEnumerable<IDocumentCommand> children)
    {
        ArgumentNullException.ThrowIfNull(children);
        var array = children.ToArray();
        if (Array.IndexOf(array, null) >= 0)
        {
            throw new ArgumentException("Children must not contain null.", nameof(children));
        }

        return array;
    }

    private static CommandCategory InferCategory(IDocumentCommand[] children)
    {
        if (children.Length == 0)
        {
            return CommandCategory.Structural;
        }

        var first = children[0].Category;
        return children.All(c => c.Category == first) ? first : CommandCategory.Structural;
    }
}
