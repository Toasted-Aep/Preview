using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Security;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// AES-256 encryption, decryption and linearization through the real QPDF DLL that the build copies from
/// <c>native/qpdf/&lt;rid&gt;/</c> to the test output. Every result is checked independently: the encryption dictionary with
/// the project's own PDF reader, and opening, passwords, permissions and page text with PDFium.
/// </summary>
public sealed class QpdfSecurityTests(PdfFixture fixture)
{
    private const string ExpectedVersion = "12.4.4";
    private static readonly string[] StandardText = ["Hello World from PDFium", "The quick brown fox jumps over the lazy dog", "hello again"];

    private static readonly Lazy<QpdfSecurityService> Installed = new(() => new QpdfSecurityService());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void InstalledQpdf_LoadsFromTheRidFolder_AndIsTheVerifiedRelease()
    {
        var security = RequireQpdf();

        Assert.Equal(ExpectedVersion, security.Version);
        Assert.Null(security.UnavailableReason);
        Assert.Equal(ExpectedVersion, QpdfSecurityService.RecommendedVersion);
    }

    [Fact]
    public async Task Encrypt_WithAnOpenPassword_WritesAes256_ThatNeedsThePasswordToOpen()
    {
        var security = RequireQpdf();
        var source = await WriteStandardPdfAsync();
        var output = fixture.NewPath("encrypted.pdf");

        await security.EncryptAsync(source, output, new PdfEncryptionOptions("open sesame", "the owner", PdfPermissions.All), null, Ct);

        AssertAes256(File.ReadAllBytes(output));
        Assert.False(PdfRawInspector.ContainsText(File.ReadAllBytes(output), "quick brown fox"), "The page text is still readable in the encrypted file.");
        var missing = await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(output));
        Assert.False(missing.WasPasswordIncorrect);
        var wrong = await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(output, "open says me"));
        Assert.True(wrong.WasPasswordIncorrect);

        var document = await fixture.OpenAsync(output, "open sesame");
        var handle = fixture.Handle(document);
        var info = await handle.GetSecurityAsync(Ct);
        Assert.True(info.IsEncrypted);
        Assert.Equal("AES-256", info.EncryptionMethod);
        Assert.True(handle.HasOpenPassword);
        await AssertStandardTextAsync(handle);

        // The owner password opens it too.
        await AssertStandardTextAsync(fixture.Handle(await fixture.OpenAsync(output, "the owner")));
    }

    [Fact]
    public async Task Encrypt_WithAUnicodePassword_OpensWithThatPasswordOnly()
    {
        var security = RequireQpdf();
        var source = await WriteStandardPdfAsync();
        var output = fixture.NewPath("unicode.pdf");
        const string password = "Pässwörd ğüşİ 密码 🔐";

        await security.EncryptAsync(source, output, new PdfEncryptionOptions(password, null, PdfPermissions.All), null, Ct);

        AssertAes256(File.ReadAllBytes(output));
        await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(output, "Passwort"));
        await AssertStandardTextAsync(fixture.Handle(await fixture.OpenAsync(output, password)));
    }

    [Fact]
    public async Task Encrypt_WithPermissionsOnly_OpensWithoutAPassword_ButReportsTheRestrictions()
    {
        var security = RequireQpdf();
        var source = await WriteStandardPdfAsync();
        var output = fixture.NewPath("restricted.pdf");
        var allowed = PdfPermissions.Print | PdfPermissions.ExtractForAccessibility;

        await security.EncryptAsync(source, output, new PdfEncryptionOptions(null, null, allowed), null, Ct);

        AssertAes256(File.ReadAllBytes(output));
        var handle = fixture.Handle(await fixture.OpenAsync(output));
        Assert.False(handle.HasOpenPassword);
        var info = await handle.GetSecurityAsync(Ct);
        Assert.True(info.IsEncrypted);
        Assert.True(info.Allows(PdfPermissions.Print));
        Assert.False(info.Allows(PdfPermissions.PrintHighQuality));
        Assert.False(info.Allows(PdfPermissions.Copy));
        Assert.False(info.Allows(PdfPermissions.Modify));
        Assert.False(info.Allows(PdfPermissions.Annotate));
        Assert.True(info.IsEditLocked);
        await AssertStandardTextAsync(handle);
    }

    [Fact]
    public async Task Encrypt_WithoutAnyPasswordOrRestriction_IsRefused_AndWritesNothing()
    {
        var security = RequireQpdf();
        var source = await WriteStandardPdfAsync();
        var output = fixture.NewPath("never.pdf");

        await Assert.ThrowsAsync<ArgumentException>(() => security.EncryptAsync(source, output, new PdfEncryptionOptions(null, null, PdfPermissions.All), null, Ct));

        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task Decrypt_WithThePassword_WritesAPlainCopy_AndAWrongPasswordLeavesNoFile()
    {
        var security = RequireQpdf();
        var encrypted = fixture.NewPath("locked.pdf");
        await security.EncryptAsync(await WriteStandardPdfAsync(), encrypted, new PdfEncryptionOptions("secret", null, PdfPermissions.All), null, Ct);
        var refused = fixture.NewPath("refused.pdf");

        var error = await Assert.ThrowsAsync<PasswordRequiredException>(() => security.DecryptAsync(encrypted, refused, "not it", Ct));

        Assert.True(error.WasPasswordIncorrect);
        Assert.False(File.Exists(refused));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(refused)!));

        var plain = fixture.NewPath("plain.pdf");
        await security.DecryptAsync(encrypted, plain, "secret", Ct);

        Assert.False(PdfFileReader.Open(File.ReadAllBytes(plain)).IsEncrypted);
        var handle = fixture.Handle(await fixture.OpenAsync(plain));
        Assert.False(handle.HasOpenPassword);
        Assert.False((await handle.GetSecurityAsync(Ct)).IsEncrypted);
        await AssertStandardTextAsync(handle);
    }

    [Fact]
    public async Task Encrypt_AnEncryptedFile_WithItsCurrentPassword_ChangesThePassword()
    {
        var security = RequireQpdf();
        var first = fixture.NewPath("first.pdf");
        await security.EncryptAsync(await WriteStandardPdfAsync(), first, new PdfEncryptionOptions("old", null, PdfPermissions.All), null, Ct);
        var second = fixture.NewPath("second.pdf");

        await Assert.ThrowsAsync<PasswordRequiredException>(() => security.EncryptAsync(first, second, new PdfEncryptionOptions("new", null, PdfPermissions.All), null, Ct));
        Assert.False(File.Exists(second));
        await security.EncryptAsync(first, second, new PdfEncryptionOptions("new", null, PdfPermissions.All), "old", Ct);

        AssertAes256(File.ReadAllBytes(second));
        await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(second, "old"));
        await AssertStandardTextAsync(fixture.Handle(await fixture.OpenAsync(second, "new")));
    }

    [Fact]
    public async Task Linearize_WritesAFastWebViewFile_WithTheSamePages()
    {
        var security = RequireQpdf();
        var source = await WriteStandardPdfAsync();
        var output = fixture.NewPath("web.pdf");

        await security.LinearizeAsync(source, output, null, Ct);

        var bytes = File.ReadAllBytes(output);
        AssertLinearized(bytes);
        Assert.False(PdfFileReader.Open(bytes).IsEncrypted);
        await AssertStandardTextAsync(fixture.Handle(await fixture.OpenAsync(output)));
    }

    [Fact]
    public async Task EditorSave_WithEncryptionAndLinearization_WritesOneEncryptedFastWebViewFile_WithTheMarkup()
    {
        var security = RequireQpdf();
        var editor = new PdfiumStructureEditor(security);
        var document = await fixture.OpenAsync(await WriteStandardPdfAsync());
        var handle = fixture.Handle(document);
        var output = fixture.NewPath("saved.pdf");
        var options = new PdfSaveOptions(Encryption: new PdfEncryptionOptions("reader", "owner", PdfPermissions.Print | PdfPermissions.Copy), Linearize: true);

        await editor.SaveAsync(handle, output, options, Ct);

        var bytes = File.ReadAllBytes(output);
        AssertAes256(bytes);
        AssertLinearized(bytes);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(output)!));
        await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(output));
        var reopened = fixture.Handle(await fixture.OpenAsync(output, "reader"));
        var info = await reopened.GetSecurityAsync(Ct);
        Assert.True(info.Allows(PdfPermissions.Copy));
        Assert.False(info.Allows(PdfPermissions.Modify));
        await AssertStandardTextAsync(reopened);
    }

    [Fact]
    public async Task EditorSave_OfAnEncryptedDocument_ReEncryptsWithTheNewPassword()
    {
        var security = RequireQpdf();
        var locked = fixture.NewPath("locked.pdf");
        await security.EncryptAsync(await WriteStandardPdfAsync(), locked, new PdfEncryptionOptions("before", null, PdfPermissions.All), null, Ct);
        var handle = fixture.Handle(await fixture.OpenAsync(locked, "before"));
        var output = fixture.NewPath("after.pdf");

        await new PdfiumStructureEditor(security).SaveAsync(handle, output, new PdfSaveOptions(Encryption: new PdfEncryptionOptions("after", null, PdfPermissions.All)), Ct);

        AssertAes256(File.ReadAllBytes(output));
        await Assert.ThrowsAsync<PasswordRequiredException>(() => fixture.OpenAsync(output, "before"));
        await AssertStandardTextAsync(fixture.Handle(await fixture.OpenAsync(output, "after")));
    }

    [Fact]
    public async Task Encrypt_ADamagedFile_FailsCleanly_AndWritesNothing()
    {
        var security = RequireQpdf();
        var source = fixture.WriteTemp("%PDF-1.7\nthis is not a pdf at all\n%%EOF"u8.ToArray(), "broken.pdf");
        var output = fixture.NewPath("never.pdf");

        await Assert.ThrowsAnyAsync<Exception>(() => security.EncryptAsync(source, output, new PdfEncryptionOptions("pw", null, PdfPermissions.All), null, Ct));

        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(output)!));
    }

    private static QpdfSecurityService RequireQpdf()
    {
        var security = Installed.Value;
        if (!security.IsAvailable)
        {
            Assert.Skip("QPDF is not installed in native/qpdf/<rid> (run scripts/Fetch-Qpdf.ps1): " + security.UnavailableReason);
        }

        return security;
    }

    private async Task<string> WriteStandardPdfAsync()
    {
        fixture.RequirePdfium();
        return fixture.WriteTemp(await TestPdfFactory.CreateAsync(fixture.Worker, TestPdfFactory.StandardPages), "source.pdf");
    }

    private static async Task AssertStandardTextAsync(Engine.PdfiumDocumentHandle handle)
    {
        Assert.Equal(StandardText.Length, handle.PageCount);
        for (var i = 0; i < StandardText.Length; i++)
        {
            Assert.Contains(StandardText[i], await handle.GetPageTextAsync(i, Ct), StringComparison.Ordinal);
        }
    }

    private static void AssertAes256(byte[] bytes)
    {
        var reader = PdfFileReader.Open(bytes);
        Assert.True(reader.IsEncrypted, "The file has no /Encrypt dictionary.");
        var encrypt = reader.ResolveDictionary(reader.Trailer["Encrypt"]);
        Assert.NotNull(encrypt);
        Assert.Equal("Standard", Assert.IsType<PdfName>(encrypt["Filter"]).Value);
        Assert.Equal(5, Assert.IsType<PdfNumber>(encrypt["V"]).AsLong);
        Assert.Equal(6, Assert.IsType<PdfNumber>(encrypt["R"]).AsLong);
        Assert.Equal(256, Assert.IsType<PdfNumber>(encrypt["Length"]).AsLong);
        var filters = reader.ResolveDictionary(encrypt["CF"]);
        Assert.NotNull(filters);
        var standard = reader.ResolveDictionary(filters["StdCF"]);
        Assert.NotNull(standard);
        Assert.Equal("AESV3", Assert.IsType<PdfName>(standard["CFM"]).Value);
    }

    private static void AssertLinearized(byte[] bytes)
    {
        // A linearized file starts with the linearization parameter dictionary as its first object (ISO 32000-1 annex F).
        var head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 1024));
        Assert.Matches(@"^%PDF-\d\.\d[\s\S]*?\d+ 0 obj\s*<<\s*/Linearized 1(\.0)?\b", head);
        var length = System.Text.RegularExpressions.Regex.Match(head, @"/L (\d+)");
        Assert.True(length.Success, "The linearization dictionary has no /L entry.");
        Assert.Equal(bytes.Length, long.Parse(length.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }
}
