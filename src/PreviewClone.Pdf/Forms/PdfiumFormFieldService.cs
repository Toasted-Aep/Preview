using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.Pdf.Forms;

/// <summary>
/// Native AcroForm reads and writes (M3-DESIGN §6) on the PDFium worker: values go through PDFium's interactive-form layer,
/// which regenerates the widgets' <c>/AP</c> streams, so the change shows in every viewer and is saved by the normal save
/// path. Each write is a mutation of the handle (its <see cref="PdfiumDocumentHandle.Revision"/> advances); undo is the
/// <see cref="FormFieldValueCommand"/>, which writes the returned previous value back.
/// </summary>
/// <remarks>
/// Radio buttons report and accept the value of their whole group as text: <see cref="SetValueAsync"/> returns
/// <see cref="FormFieldValue.FromText"/> with the export value of the previously chosen button (empty for none), and
/// accepts such a value, so undoing a radio click restores the sibling that was chosen before. Clearing a radio group (no
/// button chosen) is written as a small incremental file edit because PDFium's radio buttons only ever turn on.
/// </remarks>
public sealed class PdfiumFormFieldService : IFormFieldService
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<PdfFormFieldInfo>> GetFieldsAsync(IPdfDocumentHandle handle, int? pageIndex = null, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        if (pageIndex is { } single)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(single, nameof(pageIndex));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(single, document.PageCount, nameof(pageIndex));
        }

        var (fields, kids) = await document.InvokeAsync(
            d =>
            {
                var all = new List<PdfFormFieldInfo>();
                if (!d.HasForms)
                {
                    return (all, new List<int>());
                }

                IEnumerable<int> pages = pageIndex is { } p ? [p] : Enumerable.Range(0, d.PageCount);
                foreach (var page in pages)
                {
                    ct.ThrowIfCancellationRequested();
                    all.AddRange(d.ReadFormFields(page));
                }

                // Text fields whose widget is a kid may inherit /MaxLen from the parent field (PDFium reads widget keys only).
                var needInherited = new List<int>();
                for (var i = 0; i < all.Count; i++)
                {
                    if (all[i] is { Kind: PdfFormFieldKind.TextField, MaxLength: null, WidgetIndex: >= 0 } f && d.WidgetHasParent(f.PageIndex, f.WidgetIndex))
                    {
                        needInherited.Add(i);
                    }
                }

                return (all, needInherited);
            },
            ct).ConfigureAwait(false);

        if (kids.Count > 0)
        {
            await document.ReadFileAsync(
                (_, reader) =>
                {
                    foreach (var i in kids)
                    {
                        if (ManagedFormEdits.ReadInheritedInteger(reader, fields[i].PageIndex, fields[i].WidgetIndex, "MaxLen") is > 0 and var max)
                        {
                            fields[i] = fields[i] with { MaxLength = max };
                        }
                    }

                    return true;
                },
                ct).ConfigureAwait(false);
        }

        return fields;
    }

    /// <inheritdoc/>
    public Task<FormFieldValue> SetValueAsync(IPdfDocumentHandle handle, PdfFormFieldInfo field, FormFieldValue value, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(value);
        if (!field.IsEditable)
        {
            throw new InvalidOperationException($"The form field “{field.Name}” is read-only.");
        }

        if (!value.AppliesTo(field.Kind))
        {
            throw new InvalidOperationException($"The value does not apply to the {field.Kind} field “{field.Name}”.");
        }

        if (field.PageIndex < 0 || field.PageIndex >= document.PageCount)
        {
            throw new InvalidOperationException($"The form field “{field.Name}” refers to page {field.PageIndex + 1}, which does not exist.");
        }

        return document.MutateAsync(
            d =>
            {
                var result = d.SetFormFieldValue(field, value);
                if (result.GroupOff is { } off)
                {
                    document.EditFileOnWorker(d, (_, update) =>
                    {
                        ManagedFormEdits.TurnRadioGroupOff(update, off.PageIndex, off.AnnotIndex);
                        return true;
                    });
                }

                return result.Previous;
            },
            ct);
    }

    private static PdfiumDocumentHandle Resolve(IPdfDocumentHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return handle as PdfiumDocumentHandle
            ?? throw new ArgumentException("The handle was not created by the PDFium engine.", nameof(handle));
    }
}
