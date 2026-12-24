using PreviewClone.Core.Abstractions.Pdf;

namespace PreviewClone.Core.Abstractions.Forms;

/// <summary>A value written to an AcroForm field: text (text/combo), a checked state (checkbox/radio) or selected options (list/combo).</summary>
public sealed record FormFieldValue
{
    private FormFieldValue()
    {
    }

    /// <summary>Gets the text, or <see langword="null"/>.</summary>
    public string? Text { get; private init; }

    /// <summary>Gets the checked state, or <see langword="null"/>.</summary>
    public bool? IsChecked { get; private init; }

    /// <summary>Gets the selected options, or <see langword="null"/>.</summary>
    public IReadOnlyList<string>? Selection { get; private init; }

    /// <summary>Creates a text value (text fields, editable combo boxes).</summary>
    /// <param name="text">The text (null becomes empty).</param>
    /// <returns>The value.</returns>
    public static FormFieldValue FromText(string? text) => new() { Text = text ?? string.Empty };

    /// <summary>Creates a checked-state value (check boxes, radio buttons).</summary>
    /// <param name="isChecked">The state.</param>
    /// <returns>The value.</returns>
    public static FormFieldValue FromChecked(bool isChecked) => new() { IsChecked = isChecked };

    /// <summary>Creates a selection value (list boxes, combo boxes).</summary>
    /// <param name="options">The selected option texts (export values or display texts).</param>
    /// <returns>The value.</returns>
    public static FormFieldValue FromSelection(IEnumerable<string> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new() { Selection = options.ToArray() };
    }

    /// <summary>Returns the current value of a field as reported by <see cref="IPdfDocumentHandle.GetFormFieldsAsync"/>.</summary>
    /// <param name="field">The field.</param>
    /// <returns>The value.</returns>
    public static FormFieldValue FromField(PdfFormFieldInfo field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.Kind switch
        {
            PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton => FromChecked(field.IsChecked ?? false),
            PdfFormFieldKind.ListBox => FromSelection(string.IsNullOrEmpty(field.Value) ? [] : [field.Value]),
            _ => FromText(field.Value),
        };
    }

    /// <summary>
    /// Returns whether this value can be written to a field of <paramref name="kind"/>. A radio button also accepts a text
    /// value: the export value of the group's option to choose (<c>""</c> for none), which is what
    /// <see cref="IFormFieldService.SetValueAsync"/> returns as the previous value of a radio widget so that undo restores
    /// the sibling that was chosen before.
    /// </summary>
    /// <param name="kind">The field kind.</param>
    /// <returns><see langword="true"/> when compatible.</returns>
    public bool AppliesTo(PdfFormFieldKind kind) => kind switch
    {
        PdfFormFieldKind.TextField => Text is not null,
        PdfFormFieldKind.CheckBox => IsChecked is not null,
        PdfFormFieldKind.RadioButton => IsChecked is not null || Text is not null,
        PdfFormFieldKind.ComboBox => Text is not null || Selection is { Count: <= 1 },
        PdfFormFieldKind.ListBox => Selection is not null,
        _ => false,
    };
}

/// <summary>
/// Reads and writes native AcroForm values through the PDF handle (M3-DESIGN §1/§6): PDFium
/// <c>FPDFAnnot_SetStringValue</c> / <c>FORM_</c> APIs with appearance regeneration, on the PDFium worker. Writes are
/// made undoable by <see cref="FormFieldValueCommand"/> on the document's <c>UnifiedCommandStack</c>.
/// </summary>
public interface IFormFieldService
{
    /// <summary>Returns the AcroForm fields (one entry per widget) of one page or of the whole document, in widget (tab) order.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="pageIndex">The page, or <see langword="null"/> for all pages.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The fields.</returns>
    Task<IReadOnlyList<PdfFormFieldInfo>> GetFieldsAsync(IPdfDocumentHandle handle, int? pageIndex = null, CancellationToken ct = default);

    /// <summary>Writes a field value (text/checkbox/radio/combo/list) and regenerates its appearance.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="field">The field (as returned by <see cref="GetFieldsAsync"/>).</param>
    /// <param name="value">The value (must <see cref="FormFieldValue.AppliesTo"/> the field kind).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The previous value (for undo).</returns>
    /// <exception cref="InvalidOperationException">The field is read-only or the value does not apply to its kind.</exception>
    Task<FormFieldValue> SetValueAsync(IPdfDocumentHandle handle, PdfFormFieldInfo field, FormFieldValue value, CancellationToken ct = default);
}
