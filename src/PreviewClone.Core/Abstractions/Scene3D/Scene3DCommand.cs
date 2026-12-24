using PreviewClone.Core.Commands;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>
/// The merge key of one continuous gesture, e.g. one drag on an Inspector label: every edit with the same key is one undo step
/// however long the user pauses, and two gestures never merge even when they follow each other at once.
/// </summary>
/// <param name="Scope">What is edited (prim, channel, …).</param>
/// <param name="Gesture">The number of the gesture, unique within the process.</param>
public sealed record EditGestureKey(object Scope, long Gesture);

/// <summary>
/// An undoable 3D edit on a document's <see cref="UnifiedCommandStack"/> (<see cref="CommandCategory.Scene3D"/>): one edit or a
/// list applied as a single undo step (e.g. Alt+Drag = duplicate + move). Execute applies the edits in order through the
/// session; if one fails the already applied ones are reverted and the exception propagates. Undo reverts in reverse order.
/// </summary>
public sealed class Scene3DCommand : DocumentCommand
{
    private readonly IScene3DSession _session;
    private readonly List<Scene3DEdit> _edits;
    private readonly TimeProvider _timeProvider;
    private Scene3DEdit[]? _applied;

    /// <summary>Initializes a command.</summary>
    /// <param name="session">The document's session.</param>
    /// <param name="edits">The edits (at least one), applied in order.</param>
    /// <param name="description">The description, or <see langword="null"/> for the first edit's.</param>
    /// <param name="mergeKey">Consecutive commands with an equal non-null key within <see cref="MergeWindow"/> merge into one
    /// undo step; with an <see cref="EditGestureKey"/> (one Inspector scrub) they merge however long the gesture takes. Only
    /// single <see cref="SetTransformEdit"/>, <see cref="SetMaterialInputEdit"/> or <see cref="SetCameraEdit"/> commands merge.</param>
    /// <param name="timeProvider">The clock (<see cref="TimeProvider.System"/> when omitted).</param>
    /// <exception cref="ArgumentException">No edits were given.</exception>
    public Scene3DCommand(IScene3DSession session, IReadOnlyList<Scene3DEdit> edits, string? description = null, object? mergeKey = null, TimeProvider? timeProvider = null)
        : base(description ?? FirstDescription(edits), CommandCategory.Scene3D)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _edits = [.. edits];
        if (_edits.Any(static e => e is null))
        {
            throw new ArgumentException("Edits must not be null.", nameof(edits));
        }

        MergeKey = mergeKey;
        _timeProvider = timeProvider ?? TimeProvider.System;
        LastMergedAt = _timeProvider.GetUtcNow();
    }

    /// <summary>Initializes a command for one edit.</summary>
    /// <param name="session">The document's session.</param>
    /// <param name="edit">The edit.</param>
    /// <param name="mergeKey">The merge key (see the other constructor).</param>
    /// <param name="timeProvider">The clock.</param>
    public Scene3DCommand(IScene3DSession session, Scene3DEdit edit, object? mergeKey = null, TimeProvider? timeProvider = null)
        : this(session, [edit ?? throw new ArgumentNullException(nameof(edit))], null, mergeKey, timeProvider)
    {
    }

    /// <summary>Gets the maximum gap between merged edits (750 ms).</summary>
    public static TimeSpan MergeWindow { get; } = PropertyChangeCommand<int>.DefaultMergeWindow;

    /// <summary>Gets the merge key, or <see langword="null"/>.</summary>
    public object? MergeKey { get; }

    /// <summary>Gets the edits as requested (merging replaces the last after-state).</summary>
    public IReadOnlyList<Scene3DEdit> Edits => _edits;

    /// <summary>Gets the edits as applied by the session (after the first execution), or <see langword="null"/>.</summary>
    public IReadOnlyList<Scene3DEdit>? AppliedEdits => _applied;

    private DateTimeOffset LastMergedAt { get; set; }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        var applied = new List<Scene3DEdit>(_edits.Count);
        try
        {
            foreach (var edit in _edits)
            {
                applied.Add(await _session.ApplyAsync(edit, ct).ConfigureAwait(false));
            }
        }
        catch
        {
            for (var i = applied.Count - 1; i >= 0; i--)
            {
                await _session.RevertAsync(applied[i], CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        _applied = [.. applied];
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        var applied = _applied ?? throw new InvalidOperationException("The command has not been executed.");
        for (var i = applied.Length - 1; i >= 0; i--)
        {
            await _session.RevertAsync(applied[i], ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next)
    {
        if (next is not Scene3DCommand other
            || ReferenceEquals(other, this)
            || MergeKey is null
            || !Equals(MergeKey, other.MergeKey)
            || !ReferenceEquals(_session, other._session)
            || _edits.Count != 1
            || other._edits.Count != 1
            || _applied is not { Length: 1 }
            || other._applied is not { Length: 1 })
        {
            return false;
        }

        // The edits of one gesture belong together however long the user pauses; typed values only within the window.
        var gap = other.LastMergedAt - LastMergedAt;
        if (MergeKey is not EditGestureKey && (gap < TimeSpan.Zero || gap > MergeWindow))
        {
            return false;
        }

        Scene3DEdit? merged = (_applied[0], other._applied[0]) switch
        {
            (SetTransformEdit a, SetTransformEdit b) when a.Path == b.Path => a with { After = b.After },
            (SetMaterialInputEdit a, SetMaterialInputEdit b) when a.MaterialPath == b.MaterialPath && a.Channel == b.Channel && !a.IsResetValue && !b.IsResetValue => a with { After = b.After },
            (SetCameraEdit a, SetCameraEdit b) when a.Before.Path == b.Before.Path => a with { After = b.After },
            _ => null,
        };

        if (merged is null)
        {
            return false;
        }

        _applied[0] = merged;
        _edits[0] = merged;
        LastMergedAt = other.LastMergedAt;
        return true;
    }

    private static string FirstDescription(IReadOnlyList<Scene3DEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count == 0)
        {
            throw new ArgumentException("A 3D command needs at least one edit.", nameof(edits));
        }

        return edits[0]?.Description ?? throw new ArgumentException("Edits must not be null.", nameof(edits));
    }
}
