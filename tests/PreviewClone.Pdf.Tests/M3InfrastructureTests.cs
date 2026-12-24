using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Forms;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>Milestone 3 plumbing: new PDFium bindings, incremental file edits and DI registrations.</summary>
public sealed class M3InfrastructureTests(PdfFixture fixture)
{
    [Fact]
    public void EveryM3PdfiumExport_IsBoundAndExistsInTheShippedLibrary()
    {
        fixture.RequirePdfium();
        string[] m3 =
        [
            "FORM_SetFocusedAnnot", "FORM_ForceToKillFocus", "FORM_SelectAllText", "FORM_ReplaceSelection", "FORM_OnChar",
            "FORM_SetIndexSelected", "FORM_IsIndexSelected", "FPDFAnnot_IsOptionSelected", "FPDFAnnot_GetFormFieldExportValue",
            "FPDFAnnot_GetFormFieldAlternateName", "FPDFAnnot_GetFontSize", "FPDFAnnot_GetNumberValue", "FPDFAnnot_GetFormControlCount",
            "FPDFAnnot_GetFormControlIndex", "FPDFAnnot_SetFormFieldFlags", "FPDFAnnot_GetAP", "FPDFImageObj_GetImageFilterCount",
            "FPDFImageObj_GetImageFilter", "FPDFCatalog_IsTagged", "FPDFPageObj_GetMarkedContentID", "FPDFText_LoadStandardFont",
            "FPDFFont_Close",
        ];
        var bound = PdfiumNative.FunctionNames.ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain(m3, name => !bound.Contains(name));
        Assert.True(NativeLibrary.TryLoad(PdfiumNative.LibraryName, typeof(PdfiumNative).Assembly, null, out var module));
        Assert.DoesNotContain(m3, name => !NativeLibrary.TryGetExport(module, name, out _));
    }

    [Fact]
    public void IncrementalUpdate_AppendsReplacedAndNewObjects_AndKeepsTheOriginalBytes()
    {
        var original = M3Pdfs.CreateImagePdf(tagged: false);
        var reader = PdfFileReader.Open(original);
        var update = new PdfIncrementalUpdate(reader);
        var (pageNumber, page) = PdfFileStructure.GetPageRefs(reader)[0];
        page["PreviewCloneTest"] = update.Add(PdfIncrementalUpdate.TextString("Grüße"));
        update.Replace(pageNumber, page);

        var updated = update.Build();

        Assert.True(updated.AsSpan(0, original.Length).SequenceEqual(original));
        Assert.Contains("/Prev ", Encoding.Latin1.GetString(updated, original.Length, updated.Length - original.Length), StringComparison.Ordinal);
        var reread = PdfFileReader.Open(updated);
        var value = reread.Resolve(PdfFileStructure.GetPageRefs(reread)[0].Page["PreviewCloneTest"]);
        Assert.Equal("Grüße", Assert.IsType<PdfString>(value).ToText());
    }

    [Fact]
    public async Task IncrementalUpdate_OfAFileThatWasNotUnlocked_RefusesNewText_ButKeepsNameOnlyEditsOpenable()
    {
        var reader = PdfFileReader.Open(PdfByteBuilder.CreateEncryptedPdf("secret", "owner-pw"));
        Assert.Throws<NotSupportedException>(new PdfIncrementalUpdate(reader).RequirePlainText);

        // A names-only change (like switching a radio group off) is written back under the same object number and stays valid.
        var update = new PdfIncrementalUpdate(reader);
        var (pageNumber, page) = PdfFileStructure.GetPageRefs(reader)[0];
        page["PreviewCloneTest"] = new PdfName("Off");
        update.Replace(pageNumber, page);
        var updated = update.Build();

        Assert.True(PdfFileReader.Open(updated).IsEncrypted);
        var reopened = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(updated), "secret"));
        Assert.Equal(1, reopened.PageCount);
        Assert.True(reopened.HasOpenPassword);
    }

    [Fact]
    public void AddPreviewClonePdf_RegistersTheM3Services()
    {
        using var provider = new ServiceCollection().AddPreviewClonePdf().BuildServiceProvider();

        Assert.IsType<PdfiumFormFieldService>(provider.GetRequiredService<IFormFieldService>());
        Assert.IsType<PdfiumImageObjectEditor>(provider.GetRequiredService<IPdfImageObjectEditor>());
        Assert.IsType<PdfiumAltTextService>(provider.GetRequiredService<IPdfAltTextService>());
    }
}
