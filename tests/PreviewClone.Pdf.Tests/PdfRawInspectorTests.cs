using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>The search of a written file for removed text (<see cref="PdfRawInspector"/>), however a string spells it.</summary>
public sealed class PdfRawInspectorTests
{
    [Theory]
    [InlineData("Case (4711) closed", "(Case \\(4711\\) closed)")]                          // escaped parentheses
    [InlineData("Case 4711 closed", "(Case 4\\067\\061\\061 closed)")]                       // octal escapes
    [InlineData("Case 4711 closed", "(Case 47\\\n11 closed)")]                               // a line continuation
    [InlineData("Case 4711 closed", "<43 61 73 65 20 34 37 31 31 20 63 6C 6F 73 65 64>")]    // spaced hexadecimal digits
    [InlineData("Akte (4711)", "(\\376\\377\\000A\\000k\\000t\\000e\\000 \\000\\(\\0004\\0007\\0001\\0001\\000\\))")] // UTF-16BE
    [InlineData("Case 4711", "/Case#204711")]                                                // a name
    public void CountContained_FindsTextInEveryStringSpelling(string text, string title)
    {
        var file = CreatePdfWithTitle(title);

        Assert.Equal(1, PdfRawInspector.CountContained(file, [text, "Not in the file"]));
        Assert.True(PdfRawInspector.ContainsText(file, text));
        Assert.False(PdfRawInspector.ContainsText(file, "Not in the file"));
    }

    [Fact]
    public void CountContained_DoesNotJoinSeparateStrings()
        => Assert.Equal(0, PdfRawInspector.CountContained(CreatePdfWithTitle("(Case 47) /Author (11 closed)"), ["Case 4711 closed"]));

    private static byte[] CreatePdfWithTitle(string title)
    {
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 612 792] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R /Info << /Title {title} >> >>");
        return b.Build(catalog);
    }
}
