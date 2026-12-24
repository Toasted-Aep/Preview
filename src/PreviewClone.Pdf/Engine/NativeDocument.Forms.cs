using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <summary>Where a radio group must be switched off by a file-structure edit (PDFium's form UI cannot clear a radio group).</summary>
/// <param name="PageIndex">The page of a widget of the group.</param>
/// <param name="AnnotIndex">The widget's annotation index on that page.</param>
internal readonly record struct RadioGroupOffRequest(int PageIndex, int AnnotIndex);

/// <summary>The outcome of <see cref="NativeDocument.SetFormFieldValue"/>.</summary>
/// <param name="Previous">The value before the change (for undo).</param>
/// <param name="GroupOff">A radio group that still has to be switched off, or <see langword="null"/>.</param>
internal readonly record struct FormSetResult(FormFieldValue Previous, RadioGroupOffRequest? GroupOff);

/// <remarks>
/// <para><b>AcroForm values (M3-DESIGN §6).</b> Values are written through PDFium's interactive-form layer exactly as a user
/// would type them: the widget is focused (<c>FORM_SetFocusedAnnot</c>), text is replaced (<c>FORM_SelectAllText</c> +
/// <c>FORM_ReplaceSelection</c>, which honours <c>/MaxLen</c> and comb cells), choices are selected
/// (<c>FORM_SetIndexSelected</c>), check boxes and radio buttons are toggled with the space key (<c>FORM_OnChar</c>), and
/// <c>FORM_ForceToKillFocus</c> commits. Committing makes PDFium regenerate the <c>/AP</c> streams of every widget of the
/// field (text with the <c>/DA</c> font and size, per-cell comb placement, check/radio <c>/AS</c> states), so the saved file
/// shows the value in every viewer without <c>/NeedAppearances</c>. JavaScript actions do not run (no JS platform).</para>
/// <para>Two states the form UI cannot reach are handled specially: a non-editable combo box is cleared by making it
/// editable for the duration of the edit; a radio group is switched off by a file-structure edit
/// (<see cref="RadioGroupOffRequest"/>).</para>
/// </remarks>
internal sealed unsafe partial class NativeDocument
{
    private const char SpaceKey = ' ';
    private const char BackspaceKey = '';

    /// <summary>Reads the form field widgets of a page, including the M3 editing properties.</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The fields in widget (tab) order (empty when the document has no form environment).</returns>
    public IReadOnlyList<PdfFormFieldInfo> ReadFormFields(int index)
    {
        var page = GetPage(index);
        var fields = new List<PdfFormFieldInfo>();
        if (FormHandle == 0)
        {
            return fields;
        }

        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (var i = 0; i < count; i++)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == 0)
            {
                continue;
            }

            try
            {
                if (PdfiumNative.FPDFAnnot_GetSubtype(annot) == PdfiumConstants.AnnotWidget)
                {
                    fields.Add(ReadFieldInfo(annot, index, i));
                }
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }

        return fields;
    }

    /// <summary>Returns whether a widget's field dictionary is a kid of a parent field (inheritable keys may live there).</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="annotIndex">The widget's annotation index.</param>
    /// <returns>Whether the widget has a <c>/Parent</c>.</returns>
    public bool WidgetHasParent(int pageIndex, int annotIndex)
    {
        var page = GetPage(pageIndex);
        var annot = PdfiumNative.FPDFPage_GetAnnot(page, annotIndex);
        if (annot == 0)
        {
            return false;
        }

        try
        {
            fixed (byte* key = "Parent\0"u8)
            {
                return PdfiumNative.FPDFAnnot_HasKey(annot, key) != 0;
            }
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    /// <summary>
    /// Sets the value of the field a widget belongs to (see the type remarks) and returns the previous value. Radio buttons
    /// return the previous value of their <em>group</em> as <see cref="FormFieldValue.FromText"/> (the export value of the
    /// chosen button, empty for none) so that undo restores the previously chosen sibling; they also accept such a text
    /// value.
    /// </summary>
    /// <param name="field">The field (located by <see cref="PdfFormFieldInfo.WidgetIndex"/>, falling back to name and export value).</param>
    /// <param name="value">The value.</param>
    /// <returns>The previous value and any pending radio-group change.</returns>
    /// <exception cref="InvalidOperationException">The field is missing, read-only, or the value does not fit it.</exception>
    public FormSetResult SetFormFieldValue(PdfFormFieldInfo field, FormFieldValue value)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(value);
        if (FormHandle == 0)
        {
            throw new InvalidOperationException("The document has no interactive form.");
        }

        using var pin = PinPage(field.PageIndex);
        var page = pin.Page;
        var annotIndex = LocateWidget(page, field);
        if (annotIndex < 0)
        {
            throw new InvalidOperationException($"The form field “{field.Name}” was not found on page {field.PageIndex + 1}.");
        }

        var annot = PdfiumNative.FPDFPage_GetAnnot(page, annotIndex);
        if (annot == 0)
        {
            throw new InvalidOperationException($"PDFium could not open the widget of “{field.Name}”.");
        }

        try
        {
            var form = FormHandle;
            var kind = MapFieldKind(PdfiumNative.FPDFAnnot_GetFormFieldType(form, annot));
            var flags = PdfiumNative.FPDFAnnot_GetFormFieldFlags(form, annot);
            if ((flags & PdfiumConstants.FormFlagReadOnly) != 0 || kind is PdfFormFieldKind.PushButton or PdfFormFieldKind.Signature or PdfFormFieldKind.Unknown)
            {
                throw new InvalidOperationException($"The form field “{field.Name}” is read-only.");
            }

            return kind switch
            {
                PdfFormFieldKind.TextField => SetText(page, annot, field, value),
                PdfFormFieldKind.CheckBox => SetCheckBox(page, annot, field, value),
                PdfFormFieldKind.RadioButton => SetRadio(page, annot, field, value, annotIndex),
                PdfFormFieldKind.ComboBox => SetCombo(page, annot, field, value, flags),
                PdfFormFieldKind.ListBox => SetList(page, annot, field, value, flags),
                _ => throw new InvalidOperationException($"The form field “{field.Name}” cannot be edited."),
            };
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private PdfFormFieldInfo ReadFieldInfo(nint annot, int pageIndex, int annotIndex)
    {
        var form = FormHandle;
        var kind = MapFieldKind(PdfiumNative.FPDFAnnot_GetFormFieldType(form, annot));
        var name = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldName(form, annot, (char*)buffer, length));
        var value = ReadFieldValue(annot);
        var flags = PdfiumNative.FPDFAnnot_GetFormFieldFlags(form, annot);
        var options = kind is PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox ? ReadOptions(annot) : null;
        bool? isChecked = kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton
            ? PdfiumNative.FPDFAnnot_IsChecked(form, annot) != 0
            : null;
        FsRectF rect;
        var bounds = PdfiumNative.FPDFAnnot_GetRect(annot, &rect) != 0
            ? RectD.FromLTRB(rect.Left, rect.Bottom, rect.Right, rect.Top)
            : RectD.Empty;

        int? maxLength = null;
        float number;
        fixed (byte* key = "MaxLen\0"u8)
        {
            if (kind == PdfFormFieldKind.TextField && PdfiumNative.FPDFAnnot_GetNumberValue(annot, key, &number) != 0 && number > 0)
            {
                maxLength = (int)Math.Min(number, int.MaxValue);
            }
        }

        float fontSize;
        var alternate = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldAlternateName(form, annot, (char*)buffer, length));
        var export = kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton
            ? NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldExportValue(form, annot, (char*)buffer, length))
            : string.Empty;
        return new PdfFormFieldInfo(
            name,
            kind,
            pageIndex,
            bounds,
            value.Length == 0 ? null : value,
            (flags & PdfiumConstants.FormFlagReadOnly) != 0,
            (flags & PdfiumConstants.FormFlagRequired) != 0,
            options,
            isChecked)
        {
            MaxLength = maxLength,
            Flags = MapFieldFlags(kind, flags),
            AlternateName = alternate.Length == 0 ? null : alternate,
            ExportValue = export.Length == 0 ? null : export,
            WidgetIndex = annotIndex,
            FontSize = PdfiumNative.FPDFAnnot_GetFontSize(form, annot, &fontSize) != 0 && float.IsFinite(fontSize) && fontSize >= 0 ? fontSize : null,
            IsHidden = (PdfiumNative.FPDFAnnot_GetFlags(annot) & (PdfiumConstants.AnnotFlagInvisible | PdfiumConstants.AnnotFlagHidden | PdfiumConstants.AnnotFlagNoView)) != 0,
        };
    }

    /// <summary>Maps the raw <c>/Ff</c> bits of a field to the editing flags (bit meanings depend on the field type).</summary>
    internal static PdfFormFieldFlags MapFieldFlags(PdfFormFieldKind kind, int flags)
    {
        var result = PdfFormFieldFlags.None;
        void Set(int bit, PdfFormFieldFlags flag)
        {
            if ((flags & bit) != 0)
            {
                result |= flag;
            }
        }

        switch (kind)
        {
            case PdfFormFieldKind.TextField:
                Set(PdfiumConstants.FormFlagTextMultiline, PdfFormFieldFlags.Multiline);
                Set(PdfiumConstants.FormFlagTextPassword, PdfFormFieldFlags.Password);
                Set(PdfiumConstants.FormFlagTextComb, PdfFormFieldFlags.Comb);
                Set(PdfiumConstants.FormFlagTextDoNotScroll, PdfFormFieldFlags.DoNotScroll);
                break;
            case PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox:
                Set(PdfiumConstants.FormFlagChoiceEdit, PdfFormFieldFlags.Editable);
                Set(PdfiumConstants.FormFlagChoiceMultiSelect, PdfFormFieldFlags.MultiSelect);
                break;
            case PdfFormFieldKind.RadioButton:
                Set(PdfiumConstants.FormFlagButtonNoToggleToOff, PdfFormFieldFlags.NoToggleToOff);
                break;
        }

        return result;
    }

    private string ReadFieldValue(nint annot)
    {
        var form = FormHandle;
        return NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldValue(form, annot, (char*)buffer, length));
    }

    private List<string> ReadOptions(nint annot)
    {
        var form = FormHandle;
        var count = Math.Clamp(PdfiumNative.FPDFAnnot_GetOptionCount(form, annot), 0, 100_000);
        var options = new List<string>(count);
        for (var o = 0; o < count; o++)
        {
            var optionIndex = o;
            options.Add(NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetOptionLabel(form, annot, optionIndex, (char*)buffer, length)));
        }

        return options;
    }

    private string ReadFieldName(nint annot)
    {
        var form = FormHandle;
        return NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldName(form, annot, (char*)buffer, length));
    }

    private string ReadExportValue(nint annot)
    {
        var form = FormHandle;
        return NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldExportValue(form, annot, (char*)buffer, length));
    }

    /// <summary>Finds the widget of a field: its recorded annotation index when that still matches, otherwise by name.</summary>
    private int LocateWidget(nint page, PdfFormFieldInfo field)
    {
        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        if (field.WidgetIndex >= 0 && field.WidgetIndex < count && WidgetMatches(page, field.WidgetIndex, field, requireExport: true))
        {
            return field.WidgetIndex;
        }

        var byName = -1;
        for (var i = 0; i < count; i++)
        {
            if (!WidgetMatches(page, i, field, requireExport: false))
            {
                continue;
            }

            if (field.ExportValue is null || WidgetMatches(page, i, field, requireExport: true))
            {
                return i;
            }

            byName = byName < 0 ? i : byName;
        }

        return byName;
    }

    private bool WidgetMatches(nint page, int index, PdfFormFieldInfo field, bool requireExport)
    {
        var annot = PdfiumNative.FPDFPage_GetAnnot(page, index);
        if (annot == 0)
        {
            return false;
        }

        try
        {
            if (PdfiumNative.FPDFAnnot_GetSubtype(annot) != PdfiumConstants.AnnotWidget || ReadFieldName(annot) != field.Name)
            {
                return false;
            }

            return !requireExport || field.ExportValue is null || ReadExportValue(annot) == field.ExportValue;
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private void WithFocus(nint annot, string fieldName, Action action)
    {
        if (PdfiumNative.FORM_SetFocusedAnnot(FormHandle, annot) == 0)
        {
            throw new InvalidOperationException($"PDFium could not focus the form field “{fieldName}”.");
        }

        try
        {
            action();
        }
        finally
        {
            // Committing (killing focus) saves the value and regenerates the appearance streams of the field's widgets.
            PdfiumNative.FORM_ForceToKillFocus(FormHandle);
        }
    }

    private void ReplaceText(nint page, string text)
    {
        PdfiumNative.FORM_SelectAllText(FormHandle, page);
        fixed (char* chars = text)
        {
            PdfiumNative.FORM_ReplaceSelection(FormHandle, page, chars);
        }
    }

    private FormSetResult SetText(nint page, nint annot, PdfFormFieldInfo field, FormFieldValue value)
    {
        var text = value.Text ?? throw new InvalidOperationException($"The text field “{field.Name}” needs a text value.");
        var previous = FormFieldValue.FromText(ReadFieldValue(annot));
        WithFocus(annot, field.Name, () => ReplaceText(page, NormalizeLineBreaks(text)));
        return new FormSetResult(previous, null);
    }

    private FormSetResult SetCheckBox(nint page, nint annot, PdfFormFieldInfo field, FormFieldValue value)
    {
        var wanted = value.IsChecked ?? throw new InvalidOperationException($"The check box “{field.Name}” needs a checked state.");
        var current = PdfiumNative.FPDFAnnot_IsChecked(FormHandle, annot) != 0;
        if (current != wanted)
        {
            WithFocus(annot, field.Name, () => PdfiumNative.FORM_OnChar(FormHandle, page, SpaceKey, 0));
        }

        return new FormSetResult(FormFieldValue.FromChecked(current), null);
    }

    private FormSetResult SetRadio(nint page, nint annot, PdfFormFieldInfo field, FormFieldValue value, int annotIndex)
    {
        var groupValue = ReadFieldValue(annot);
        var previous = FormFieldValue.FromText(IsOffState(groupValue) ? string.Empty : groupValue);
        var request = new RadioGroupOffRequest(field.PageIndex, annotIndex);
        if (value.IsChecked is { } isChecked)
        {
            var current = PdfiumNative.FPDFAnnot_IsChecked(FormHandle, annot) != 0;
            if (isChecked && !current)
            {
                WithFocus(annot, field.Name, () => PdfiumNative.FORM_OnChar(FormHandle, page, SpaceKey, 0));
            }

            return new FormSetResult(previous, !isChecked && current ? request : null);
        }

        var export = value.Text ?? throw new InvalidOperationException($"The radio button “{field.Name}” needs a checked state or an export value.");
        if (IsOffState(export))
        {
            return new FormSetResult(previous, IsOffState(groupValue) ? null : request);
        }

        if (export == groupValue)
        {
            return new FormSetResult(previous, null);
        }

        if (!CheckRadioByExport(field.Name, export, field.PageIndex))
        {
            throw new InvalidOperationException($"The radio group “{field.Name}” has no button with the value “{export}”.");
        }

        return new FormSetResult(previous, null);
    }

    private static bool IsOffState(string value) => value.Length == 0 || value == "Off";

    /// <summary>Checks the radio button of a group whose export value matches (the field's page first, then all pages).</summary>
    private bool CheckRadioByExport(string fieldName, string export, int preferredPage)
    {
        var pages = new[] { preferredPage }.Concat(Enumerable.Range(0, PageCount).Where(p => p != preferredPage));
        foreach (var pageIndex in pages)
        {
            using var pin = PinPage(pageIndex);
            var count = PdfiumNative.FPDFPage_GetAnnotCount(pin.Page);
            for (var i = 0; i < count; i++)
            {
                var annot = PdfiumNative.FPDFPage_GetAnnot(pin.Page, i);
                if (annot == 0)
                {
                    continue;
                }

                try
                {
                    if (PdfiumNative.FPDFAnnot_GetSubtype(annot) == PdfiumConstants.AnnotWidget
                        && PdfiumNative.FPDFAnnot_GetFormFieldType(FormHandle, annot) == PdfiumConstants.FormFieldRadioButton
                        && ReadFieldName(annot) == fieldName
                        && ReadExportValue(annot) == export)
                    {
                        var page = pin.Page;
                        WithFocus(annot, fieldName, () => PdfiumNative.FORM_OnChar(FormHandle, page, SpaceKey, 0));
                        return true;
                    }
                }
                finally
                {
                    PdfiumNative.FPDFPage_CloseAnnot(annot);
                }
            }
        }

        return false;
    }

    private FormSetResult SetCombo(nint page, nint annot, PdfFormFieldInfo field, FormFieldValue value, int flags)
    {
        var text = value.Text ?? (value.Selection is { Count: > 0 } selection ? selection[0] : value.Selection is not null ? string.Empty : null)
            ?? throw new InvalidOperationException($"The combo box “{field.Name}” needs a text or selection value.");
        var previous = FormFieldValue.FromText(ReadFieldValue(annot));
        var options = ReadOptions(annot);
        var index = options.IndexOf(text);
        var editable = (flags & PdfiumConstants.FormFlagChoiceEdit) != 0;
        if (index >= 0)
        {
            WithFocus(annot, field.Name, () => PdfiumNative.FORM_SetIndexSelected(FormHandle, page, index, 1));
        }
        else if (editable || text.Length == 0)
        {
            // Custom text: a typed key (backspace over the selected text) detaches the edit from the list selection, so the
            // commit saves the text instead of the still-selected choice. A non-editable combo box cannot be deselected
            // through the form UI at all, so it is made editable for the duration of this edit.
            if (!editable)
            {
                PdfiumNative.FPDFAnnot_SetFormFieldFlags(FormHandle, annot, flags | PdfiumConstants.FormFlagChoiceEdit);
            }

            try
            {
                WithFocus(annot, field.Name, () =>
                {
                    PdfiumNative.FORM_SelectAllText(FormHandle, page);
                    PdfiumNative.FORM_OnChar(FormHandle, page, BackspaceKey, 0);
                    if (text.Length > 0)
                    {
                        fixed (char* chars = text)
                        {
                            PdfiumNative.FORM_ReplaceSelection(FormHandle, page, chars);
                        }
                    }
                });
            }
            finally
            {
                if (!editable)
                {
                    PdfiumNative.FPDFAnnot_SetFormFieldFlags(FormHandle, annot, flags);
                }
            }
        }
        else
        {
            throw new InvalidOperationException($"“{text}” is not one of the choices of “{field.Name}”.");
        }

        return new FormSetResult(previous, null);
    }

    private FormSetResult SetList(nint page, nint annot, PdfFormFieldInfo field, FormFieldValue value, int flags)
    {
        var selection = value.Selection
            ?? (value.Text is { } text ? (text.Length == 0 ? [] : [text]) : throw new InvalidOperationException($"The list box “{field.Name}” needs a selection."));
        var options = ReadOptions(annot);
        var wanted = new HashSet<int>();
        foreach (var option in selection)
        {
            var index = options.IndexOf(option);
            if (index < 0)
            {
                throw new InvalidOperationException($"“{option}” is not one of the choices of “{field.Name}”.");
            }

            wanted.Add(index);
        }

        if (wanted.Count > 1 && (flags & PdfiumConstants.FormFlagChoiceMultiSelect) == 0)
        {
            throw new InvalidOperationException($"The list box “{field.Name}” allows a single selection only.");
        }

        var previous = new List<string>();
        for (var i = 0; i < options.Count; i++)
        {
            if (PdfiumNative.FPDFAnnot_IsOptionSelected(FormHandle, annot, i) != 0)
            {
                previous.Add(options[i]);
            }
        }

        WithFocus(annot, field.Name, () =>
        {
            // Deselect first so a single-selection list never holds two items in between.
            for (var i = 0; i < options.Count; i++)
            {
                if (!wanted.Contains(i) && PdfiumNative.FORM_IsIndexSelected(FormHandle, page, i) != 0)
                {
                    PdfiumNative.FORM_SetIndexSelected(FormHandle, page, i, 0);
                }
            }

            foreach (var i in wanted.Order())
            {
                if (PdfiumNative.FORM_IsIndexSelected(FormHandle, page, i) == 0)
                {
                    PdfiumNative.FORM_SetIndexSelected(FormHandle, page, i, 1);
                }
            }
        });

        return new FormSetResult(FormFieldValue.FromSelection(previous), null);
    }

    /// <summary>Normalizes line breaks to CR LF, the form the PDFium edit control treats as one line break.</summary>
    private static string NormalizeLineBreaks(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\r\n", StringComparison.Ordinal);
}
