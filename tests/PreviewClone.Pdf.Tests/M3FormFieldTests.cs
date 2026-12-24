using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Forms;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.M3TestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>Native AcroForm editing (M3-DESIGN §6) through <see cref="PdfiumFormFieldService"/>.</summary>
public sealed class M3FormFieldTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PdfiumFormFieldService _service = new();

    [Fact]
    public async Task GetFields_ReportsEveryKind_WithEditingProperties()
    {
        var handle = await OpenFormAsync();
        var fields = await _service.GetFieldsAsync(handle, null, Ct);

        Assert.Equal(["name", "notes", "zip", "agree", "color", "color", "country", "lang", "sig"], fields.Select(f => f.Name));
        Assert.Equal(
            [PdfFormFieldKind.TextField, PdfFormFieldKind.TextField, PdfFormFieldKind.TextField, PdfFormFieldKind.CheckBox, PdfFormFieldKind.RadioButton,
             PdfFormFieldKind.RadioButton, PdfFormFieldKind.ComboBox, PdfFormFieldKind.ListBox, PdfFormFieldKind.Signature],
            fields.Select(f => f.Kind));
        Assert.Equal(Enumerable.Range(0, 9), fields.Select(f => f.WidgetIndex));
        Assert.Equal("Full name", fields[0].AlternateName);
        Assert.Equal(12, fields[0].FontSize);
        Assert.True(fields[1].Flags.HasFlag(PdfFormFieldFlags.Multiline));
        Assert.True(fields[2].Flags.HasFlag(PdfFormFieldFlags.Comb));
        Assert.Equal(5, fields[2].MaxLength);
        Assert.Equal("Yes", fields[3].ExportValue);
        Assert.Equal(["Red", "Blue"], fields.Where(f => f.Kind == PdfFormFieldKind.RadioButton).Select(f => f.ExportValue));
        Assert.True(fields[4].Flags.HasFlag(PdfFormFieldFlags.NoToggleToOff));
        Assert.Equal(["Germany", "France", "Spain"], fields[6].Options);
        Assert.False(fields[8].IsEditable);
        Assert.All(fields.Take(8), f => Assert.True(f.IsEditable));
    }

    [Fact]
    public async Task TextFields_AreFilled_WithRegeneratedAppearances_ThatSurviveSaveAndReopen()
    {
        var handle = await OpenFormAsync();
        var fields = await _service.GetFieldsAsync(handle, 0, Ct);

        var previous = await _service.SetValueAsync(handle, fields[0], FormFieldValue.FromText("Jane Roe"), Ct);
        await _service.SetValueAsync(handle, fields[1], FormFieldValue.FromText("Line one\nLine two"), Ct);
        await _service.SetValueAsync(handle, fields[2], FormFieldValue.FromText("1234567"), Ct);

        Assert.Equal(string.Empty, previous.Text);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var after = await _service.GetFieldsAsync(reopened, 0, Ct);
        Assert.Equal("Jane Roe", after[0].Value);
        Assert.Equal(["Line one", "Line two"], after[1].Value!.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("12345", after[2].Value); // MaxLen 5 truncates, like typing would.

        // A fresh PDFium instance of the saved file draws the values from the saved appearance streams.
        var image = await RenderAsync(reopened);
        Assert.True(Count(image, 72, 700, 300, 724, Dark) > 40, "the name text is not drawn");
        Assert.True(Count(image, 72, 600, 300, 680, Dark) > 60, "the multiline text is not drawn");
        var cells = Enumerable.Range(0, 5).Select(c => Count(image, 72 + (c * 20), 560, 92 + (c * 20), 584, Dark)).ToArray();
        Assert.All(cells, ink => Assert.True(ink > 5, "every comb cell holds one digit: " + string.Join(',', cells)));
    }

    [Fact]
    public async Task CheckBox_TogglesAndReturnsThePreviousState()
    {
        var handle = await OpenFormAsync();
        var agree = (await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "agree");

        var previous = await _service.SetValueAsync(handle, agree, FormFieldValue.FromChecked(true), Ct);
        var again = await _service.SetValueAsync(handle, agree, FormFieldValue.FromChecked(true), Ct);

        Assert.False(previous.IsChecked);
        Assert.True(again.IsChecked);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        Assert.True((await _service.GetFieldsAsync(reopened, 0, Ct)).Single(f => f.Name == "agree").IsChecked);
        var image = await RenderAsync(reopened);
        Assert.True(Count(image, 72, 520, 90, 538, (b, g, r) => b > 150 && g < 80 && r < 80) > 50, "the checked appearance is not drawn");
    }

    [Fact]
    public async Task RadioGroup_UndoRestoresThePreviousSibling_AndCanBeSwitchedOff()
    {
        var handle = await OpenFormAsync();
        var fields = await _service.GetFieldsAsync(handle, 0, Ct);
        var red = fields.Single(f => f.ExportValue == "Red");
        var blue = fields.Single(f => f.ExportValue == "Blue");

        var none = await _service.SetValueAsync(handle, blue, FormFieldValue.FromChecked(true), Ct);
        var wasBlue = await _service.SetValueAsync(handle, red, FormFieldValue.FromChecked(true), Ct);
        Assert.Equal(string.Empty, none.Text);
        Assert.Equal("Blue", wasBlue.Text);

        await _service.SetValueAsync(handle, red, wasBlue, Ct); // undo: Blue again
        Assert.Equal([false, true], (await _service.GetFieldsAsync(handle, 0, Ct)).Where(f => f.Name == "color").Select(f => f.IsChecked == true));

        await _service.SetValueAsync(handle, blue, none, Ct); // undo the first click: nothing chosen (file-structure edit)
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var after = (await _service.GetFieldsAsync(reopened, 0, Ct)).Where(f => f.Name == "color").ToArray();
        Assert.All(after, f => Assert.False(f.IsChecked));
        Assert.Equal("Off", after[0].Value ?? "Off");
    }

    [Fact]
    public async Task ComboBox_SelectsAChoice_ClearsAndRejectsUnknownText()
    {
        var handle = await OpenFormAsync();
        var country = (await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "country");

        await _service.SetValueAsync(handle, country, FormFieldValue.FromText("France"), Ct);
        var previous = await _service.SetValueAsync(handle, country, FormFieldValue.FromText(string.Empty), Ct);

        Assert.Equal("France", previous.Text);
        Assert.Null((await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "country").Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SetValueAsync(handle, country, FormFieldValue.FromText("Atlantis"), Ct));
    }

    [Fact]
    public async Task EditableComboBox_AcceptsCustomText_ThatSurvivesSaveAndIsDrawn()
    {
        // Same-length patch (xref offsets stay valid): combo (bit 18) plus edit (bit 19).
        var bytes = M3Pdfs.CreateFormPdf();
        var text = System.Text.Encoding.Latin1.GetString(bytes).Replace("/Ff 131072 /T (country)", "/Ff 393216 /T (country)", StringComparison.Ordinal);
        var handle = fixture.Handle(await fixture.OpenAsync(System.Text.Encoding.Latin1.GetBytes(text)));
        var country = (await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "country");
        Assert.True(country.Flags.HasFlag(PdfFormFieldFlags.Editable));

        await _service.SetValueAsync(handle, country, FormFieldValue.FromText("Spain"), Ct);
        var previous = await _service.SetValueAsync(handle, country, FormFieldValue.FromText("Atlantis"), Ct);

        Assert.Equal("Spain", previous.Text);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        Assert.Equal("Atlantis", (await _service.GetFieldsAsync(reopened, 0, Ct)).Single(f => f.Name == "country").Value);
        var image = await RenderAsync(reopened);
        Assert.True(Count(image, 72, 440, 170, 464, Dark) > 30, "the custom combo text is not drawn");
    }

    [Fact]
    public async Task ListBox_SelectsAndDeselects_AndRefusesMultipleOnSingleSelection()
    {
        var handle = await OpenFormAsync();
        var lang = (await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "lang");

        await _service.SetValueAsync(handle, lang, FormFieldValue.FromSelection(["Turkish"]), Ct);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        Assert.Equal("Turkish", (await _service.GetFieldsAsync(reopened, 0, Ct)).Single(f => f.Name == "lang").Value);

        var previous = await _service.SetValueAsync(handle, lang, FormFieldValue.FromSelection([]), Ct);
        Assert.Equal(["Turkish"], previous.Selection);
        Assert.Null((await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "lang").Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SetValueAsync(handle, lang, FormFieldValue.FromSelection(["English", "German"]), Ct));
    }

    [Fact]
    public async Task SignatureField_IsReadOnly()
    {
        var handle = await OpenFormAsync();
        var sig = (await _service.GetFieldsAsync(handle, 0, Ct)).Single(f => f.Name == "sig");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SetValueAsync(handle, sig, FormFieldValue.FromText("x"), Ct));
    }

    [Fact]
    public async Task FormFieldValueCommand_UndoRestoresTheValue_AndBumpsTheRevision()
    {
        var handle = await OpenFormAsync();
        var name = (await _service.GetFieldsAsync(handle, 0, Ct))[0];
        var revision = handle.Revision;
        var command = new FormFieldValueCommand(_service, handle, name, FormFieldValue.FromText("Max Mustermann"));

        await command.ExecuteAsync(Ct);
        Assert.Equal("Max Mustermann", (await _service.GetFieldsAsync(handle, 0, Ct))[0].Value);
        Assert.True(handle.Revision > revision);
        await command.UndoAsync(Ct);
        Assert.Null((await _service.GetFieldsAsync(handle, 0, Ct))[0].Value);
    }

    [Fact]
    public async Task CraftedForm_HiddenZeroSizeAndPasswordFields_NeverAcceptAutoFill()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateCraftedAutoFillPdf()));
        var fields = (await _service.GetFieldsAsync(handle, null, Ct)).ToDictionary(f => f.Name);

        Assert.False(fields["name"].IsHidden);
        Assert.True(fields["dob"].IsHidden);
        Assert.True(fields["phone"].IsHidden);
        Assert.True(fields["pin"].Flags.HasFlag(PdfFormFieldFlags.Password));
        Assert.Equal(["email", "name"], fields.Values.Where(f => f.AcceptsAutoFill).Select(f => f.Name).Order()); // email: the App rejects it as off-page
    }

    private async Task<PdfiumDocumentHandle> OpenFormAsync()
        => fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateFormPdf()));
}
