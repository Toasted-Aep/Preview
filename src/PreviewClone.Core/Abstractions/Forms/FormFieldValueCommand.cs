using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;

namespace PreviewClone.Core.Abstractions.Forms;

/// <summary>
/// The undoable edit of one AcroForm value: execute writes the new value through <see cref="IFormFieldService"/> and keeps
/// the previous value it returns; undo writes that previous value back. Consecutive edits of the same field within
/// <see cref="MergeWindow"/> coalesce into one undo step (typing).
/// </summary>
public sealed class FormFieldValueCommand : DocumentCommand
{
    /// <summary>The window within which edits of the same field merge.</summary>
    public static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(2);

    private readonly IFormFieldService _service;
    private readonly IPdfDocumentHandle _handle;
    private readonly TimeProvider _time;
    private FormFieldValue? _previous;
    private DateTimeOffset _executedAt;

    /// <summary>Initializes a new command.</summary>
    /// <param name="service">The form field service.</param>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="field">The field.</param>
    /// <param name="value">The new value.</param>
    /// <param name="time">The clock used for merging (default <see cref="TimeProvider.System"/>).</param>
    public FormFieldValueCommand(IFormFieldService service, IPdfDocumentHandle handle, PdfFormFieldInfo field, FormFieldValue value, TimeProvider? time = null)
        : base($"Fill “{field?.Name}”", CommandCategory.Structural)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        Field = field ?? throw new ArgumentNullException(nameof(field));
        Value = value ?? throw new ArgumentNullException(nameof(value));
        _time = time ?? TimeProvider.System;
        if (!value.AppliesTo(field.Kind))
        {
            throw new ArgumentException($"The value does not apply to a {field.Kind} field.", nameof(value));
        }
    }

    /// <summary>Gets the field.</summary>
    public PdfFormFieldInfo Field { get; }

    /// <summary>Gets the new value.</summary>
    public FormFieldValue Value { get; private set; }

    /// <summary>Gets the value before the first execution, or <see langword="null"/> before it ran.</summary>
    public FormFieldValue? PreviousValue => _previous;

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        var previous = await _service.SetValueAsync(_handle, Field, Value, ct).ConfigureAwait(false);
        _previous ??= previous;
        _executedAt = _time.GetUtcNow();
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        if (_previous is null)
        {
            throw new InvalidOperationException("The command has not been executed.");
        }

        await _service.SetValueAsync(_handle, Field, _previous, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next)
    {
        if (next is not FormFieldValueCommand other || !ReferenceEquals(other._handle, _handle) || other.Field.Name != Field.Name
            || other.Field.PageIndex != Field.PageIndex || _time.GetUtcNow() - _executedAt > MergeWindow)
        {
            return false;
        }

        Value = other.Value;
        _executedAt = _time.GetUtcNow();
        return true;
    }
}
