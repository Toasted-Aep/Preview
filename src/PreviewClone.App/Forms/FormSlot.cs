using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Forms;

/// <summary>
/// One fillable place on a page in Form Filling mode: a native AcroForm widget (<see cref="Acro"/>) or a virtual field on a
/// flat page (<see cref="Virtual"/>, detected or added by double-click). Bounds are in document space (PDF points, y-up).
/// </summary>
/// <param name="Key">The stable key (AutoFill field id, editor identity).</param>
/// <param name="PageIndex">The page index.</param>
/// <param name="Bounds">The widget or field rectangle in document space.</param>
/// <param name="Acro">The AcroForm widget, or <see langword="null"/>.</param>
/// <param name="Virtual">The virtual field, or <see langword="null"/>.</param>
internal sealed record FormSlot(string Key, int PageIndex, RectD Bounds, PdfFormFieldInfo? Acro, VirtualFormField? Virtual)
{
    /// <summary>Gets a value indicating whether the slot is a check box or radio button (click toggles).</summary>
    public bool IsCheck => Acro?.Kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton || Virtual?.Kind == DetectedFormFieldKind.Checkbox;

    /// <summary>Gets a value indicating whether the slot takes typed text (AutoFill target).</summary>
    public bool IsTextLike => Acro?.Kind == PdfFormFieldKind.TextField || Virtual?.Kind is DetectedFormFieldKind.Text or DetectedFormFieldKind.Comb;

    /// <summary>Gets a value indicating whether the slot is a signature place (AcroForm /Sig or a detected signature line).</summary>
    public bool IsSignature => Acro?.Kind == PdfFormFieldKind.Signature || Virtual?.Kind == DetectedFormFieldKind.Signature;

    /// <summary>Gets a value indicating whether the slot can be edited (signature places open the Sign menu instead).</summary>
    public bool IsEditable => IsSignature || (Acro is { } acro ? acro.IsEditable : Virtual is not null);

    /// <summary>Gets the comb cell count (0 when the field is not a comb).</summary>
    public int CombCells => Acro is { } acro
        ? (acro.Flags.HasFlag(PdfFormFieldFlags.Comb) && acro.MaxLength is > 1 ? acro.MaxLength.Value : 0)
        : Virtual?.CombCells ?? 0;

    /// <summary>Gets the primary AutoFill label: the AcroForm tooltip (/TU) or name, or the nearby text of a virtual field.</summary>
    public string? Label => Acro is { } acro ? (string.IsNullOrWhiteSpace(acro.AlternateName) ? acro.Name : acro.AlternateName) : Virtual?.Label;

    /// <summary>Gets the secondary AutoFill label (the AcroForm field name when a tooltip exists).</summary>
    public string? AlternateLabel => Acro is { } acro && !string.IsNullOrWhiteSpace(acro.AlternateName) ? acro.Name : null;

    /// <summary>Gets the accessible name of the slot's editor.</summary>
    public string AccessibleName => string.IsNullOrWhiteSpace(Label) ? (IsCheck ? "Check box" : "Form field") : Label!;

    /// <summary>Creates the key of an AcroForm widget.</summary>
    /// <param name="field">The widget.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(PdfFormFieldInfo field) => $"a:{field.PageIndex}:{field.WidgetIndex}:{field.Name}";
}

/// <summary>
/// The undoable AcroForm edit of Form Filling: delegates to <see cref="FormFieldValueCommand"/> (merging consecutive edits of a
/// field) and reports the page after every execute/undo/redo so the canvas re-renders the regenerated appearance.
/// </summary>
internal sealed class FormValueEditCommand : DocumentCommand
{
    private readonly Action<int> _changed;

    /// <summary>Initializes a new instance of the <see cref="FormValueEditCommand"/> class.</summary>
    /// <param name="inner">The value command.</param>
    /// <param name="changed">Receives the page index after the value changed (any thread).</param>
    public FormValueEditCommand(FormFieldValueCommand inner, Action<int> changed)
        : base((inner ?? throw new ArgumentNullException(nameof(inner))).Description, inner.Category)
    {
        Inner = inner;
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
    }

    /// <summary>Gets the wrapped value command.</summary>
    public FormFieldValueCommand Inner { get; }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        await Inner.ExecuteAsync(ct).ConfigureAwait(false);
        _changed(Inner.Field.PageIndex);
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        await Inner.UndoAsync(ct).ConfigureAwait(false);
        _changed(Inner.Field.PageIndex);
    }

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next) => next is FormValueEditCommand other && Inner.TryMergeWith(other.Inner);
}

/// <summary>The result of an AutoFill run.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Filled">The number of fields filled.</param>
internal sealed record AutoFillOutcome(AutoFillOutcomeKind Kind, int Filled);

/// <summary>What an AutoFill run did.</summary>
internal enum AutoFillOutcomeKind
{
    /// <summary>Fields were filled (one undo step).</summary>
    Filled,

    /// <summary>The personal information profile is empty.</summary>
    NoProfile,

    /// <summary>No empty field matched the profile confidently.</summary>
    NothingMatched,

    /// <summary>There is no document or no field yet.</summary>
    NoFields,
}

/// <summary>Arguments of <see cref="FormFillingController.SignatureFieldRequested"/>.</summary>
/// <param name="PageIndex">The page index.</param>
/// <param name="Target">The signature place in document space.</param>
/// <param name="Anchor">The element to show the Sign menu at.</param>
internal sealed record SignatureFieldRequest(int PageIndex, RectD Target, Microsoft.UI.Xaml.FrameworkElement Anchor);

/// <summary>Raised by the Settings card when the personal information profile was saved or deleted.</summary>
internal static class PersonalInfoEvents
{
    /// <summary>Raised on the UI thread after the profile changed.</summary>
    public static event EventHandler? Changed;

    /// <summary>Raises <see cref="Changed"/>.</summary>
    public static void RaiseChanged() => Changed?.Invoke(null, EventArgs.Empty);
}
