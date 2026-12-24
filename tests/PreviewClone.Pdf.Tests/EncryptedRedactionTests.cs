using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.RedactionTestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Redaction of password-protected PDFs: the redacted text must be gone from every place of the file after an independent
/// decryption by QPDF, while both passwords, the permissions, the <c>/Encrypt</c> dictionary and the <c>/ID</c> stay as they
/// were.
/// </summary>
public sealed class EncryptedRedactionTests(PdfFixture fixture)
{
    private const string User = "open-pw";
    private const string Owner = "owner-pw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every revision, with classic objects and with object streams (PDF 1.5 and later writers).</summary>
    public static TheoryData<string, bool> Profiles()
    {
        var data = new TheoryData<string, bool>();
        foreach (var profile in EncryptionProfile.All)
        {
            data.Add(profile.Name, false);
            data.Add(profile.Name, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Fixture_IsAValidEncryptedFile_ForPdfiumAndQpdf(string profile, bool objectStreams)
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(signature: true), EncryptionProfile.Find(profile), User, Owner, objectStreams: objectStreams);

        // Only a file that leaves its metadata open shows the secret (in the XMP packet).
        Assert.Equal(EncryptionProfile.Find(profile).EncryptMetadata, SecretPdfs.FindLeaksInRawBytes(bytes).Count == 0);
        foreach (var password in new[] { User, Owner })
        {
            var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), password));
            Assert.Contains(SecretPdfs.Secret, await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
            if (password == Owner && profile == EncryptionProfile.Rc4R3Short.Name)
            {
                // QPDF derives /O with a 128-bit key whatever /Length says; PDFium (above) follows the specification.
                continue;
            }

            var report = QpdfCheck.Decrypt(bytes, password);
            Assert.Empty(report.Problems);
            Assert.NotEmpty(SecretPdfs.FindLeaks(report.Plain));
        }
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task RedactToFile_RemovesTheSecretEverywhere_KeepsTheProtection_AndIsVerified(string profile, bool objectStreams)
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, objectStreams: objectStreams);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));

        var (report, written) = await RedactSecretAsync(handle);

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.True(report.Warnings.Count == 0, string.Join(" | ", report.Warnings) + " Leaks: " + string.Join(", ", SecretPdfs.FindLeaks(QpdfCheck.Decrypt(written, User).Plain)));
        await AssertProtectedAndCleanAsync(bytes, written, profile == EncryptionProfile.Rc4R3Short.Name);
    }

    // ------------------------------------------------------------------ helpers

    private async Task AssertProtectedAndCleanAsync(byte[] original, byte[] written, bool isShortKey = false)
    {
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(written));
        AssertSameProtection(original, written);
        await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(fixture.WriteTemp(written)));
        foreach (var password in new[] { User, Owner })
        {
            if (password == User || !isShortKey)
            {
                var report = QpdfCheck.Decrypt(written, password);
                Assert.Empty(report.Problems);
                Assert.Empty(SecretPdfs.FindLeaks(report.Plain));
                var before = QpdfCheck.Decrypt(original, password);
                Assert.Equal((before.AllowExtract, before.AllowModify, before.AllowPrintHigh), (report.AllowExtract, report.AllowModify, report.AllowPrintHigh));
            }

            var reopened = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), password));
            var originalHandle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(original), password));
            Assert.Equal(await originalHandle.GetSecurityAsync(Ct), await reopened.GetSecurityAsync(Ct));
            Assert.Equal(2, reopened.PageCount);
            var text = await reopened.GetPageTextAsync(0, Ct);
            Assert.Contains(SecretPdfs.Survivor, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Quillfeather", text, StringComparison.Ordinal);
            Assert.Contains("Second page", await reopened.GetPageTextAsync(1, Ct), StringComparison.Ordinal);
            var titles = (await reopened.GetOutlineAsync(Ct)).Select(n => n.Title).ToList();
            Assert.Equal(["About", "Grüße  — Ende"], titles);
        }
    }

    /// <summary>The encryption dictionary, the file identifier and what PDFium reports about permissions are unchanged.</summary>
    private static void AssertSameProtection(byte[] original, byte[] written)
    {
        Assert.Equal(Describe(original, "Encrypt"), Describe(written, "Encrypt"));
        Assert.Equal(Describe(original, "ID"), Describe(written, "ID"));

        static string Describe(byte[] file, string key)
        {
            var reader = PdfFileReader.Open(file, User);
            using var output = new MemoryStream();
            PdfWriter.Write(output, Sorted(reader.Resolve(reader.Trailer[key])!), _ => null);
            return Encoding.Latin1.GetString(output.ToArray());
        }

        static PdfObject Sorted(PdfObject value)
        {
            if (value is not PdfDictionary dictionary)
            {
                return value;
            }

            var sorted = new PdfDictionary();
            foreach (var (key, entry) in dictionary.Entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                sorted[key] = Sorted(entry);
            }

            return sorted;
        }
    }

    private async Task<(RedactionReport Report, byte[] Bytes)> RedactSecretAsync(PdfiumDocumentHandle handle)
    {
        var secret = await FindAsync(handle, 0, SecretPdfs.Secret);
        var order = Enumerable.Range(0, handle.PageCount).Select(_ => Guid.NewGuid()).ToArray();
        var path = fixture.NewPath("redacted.pdf");
        var report = await new PdfiumRedactionService().RedactToFileAsync(
            handle, [new RedactionRect(Guid.NewGuid(), order[0], secret)], RedactionOptions.Default with { PageOrder = order }, path, Ct);
        return (report, await File.ReadAllBytesAsync(path, Ct));
    }
}
