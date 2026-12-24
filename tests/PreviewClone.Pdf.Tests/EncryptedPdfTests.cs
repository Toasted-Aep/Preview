using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Security;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.RedactionTestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// The ways into and around an encrypted PDF that <see cref="EncryptedRedactionTests"/> does not cover: which password
/// opened it, unusual and damaged files, files whose key cannot be derived, and the other edits that write objects.
/// </summary>
public sealed class EncryptedPdfTests(PdfFixture fixture)
{
    private const string User = "open-pw";
    private const string Owner = "owner-pw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ passwords

    public static TheoryData<string> AllProfiles() => [.. EncryptionProfile.All.Select(p => p.Name)];

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public async Task Redact_ADocumentOpenedWithTheOwnerPassword_KeepsBothPasswords(string profile)
    {
        var bytes = Encrypt(profile);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), Owner));

        var (report, written) = await RedactSecretAsync(handle);

        Assert.True(report.Verified && report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
        foreach (var password in new[] { User, Owner })
        {
            var reopened = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), password));
            Assert.Contains(SecretPdfs.Survivor, await reopened.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        }

        Assert.Empty(SecretPdfs.FindLeaks(QpdfCheck.Decrypt(written, User).Plain));
    }

    [Theory]
    [InlineData("RC4-128 V2 R3")]
    [InlineData("AES-128 V4 R4")]
    [InlineData("AES-256 V5 R6")]
    public async Task Redact_ADocumentWithOnlyAnOwnerPassword_StaysOpenableWithoutOne_AndRestricted(string profile)
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Find(profile), string.Empty, Owner);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes)));
        var security = await handle.GetSecurityAsync(Ct);
        Assert.False(security.Permissions.HasFlag(PdfPermissions.Modify));

        var (report, written) = await RedactSecretAsync(handle);

        Assert.True(report.Verified && report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
        Assert.Equal(security, await fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written))).GetSecurityAsync(Ct));
        Assert.True(fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), Owner)).PageCount == 2);
        Assert.Empty(SecretPdfs.FindLeaks(QpdfCheck.Decrypt(written, Owner).Plain));
    }

    [Theory]
    [InlineData("AES-128 V4 R4", "Grüße-ß")]
    [InlineData("AES-256 V5 R5", "Grüße-ß")]
    [InlineData("AES-256 V5 R6", "şifre-日本")]
    public void Unlock_AcceptsPasswordsBeyondAscii(string profile, string password)
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Find(profile), password, Owner);

        Assert.NotNull(PdfFileReader.Open(bytes, password).Protection);
        Assert.Null(PdfFileReader.Open(bytes, password + "x").Protection);
        Assert.Null(PdfFileReader.Open(bytes, null).Protection);
    }

    // ------------------------------------------------------------------ files written by others

    [Fact]
    public async Task Redact_AFileThatQpdfEncrypted_WithObjectStreams()
    {
        var security = RequireQpdf();
        var source = fixture.WriteTemp(EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR4, User, Owner, objectStreams: true));
        var path = fixture.NewPath("qpdf.pdf");
        await security.EncryptAsync(source, path, new PdfEncryptionOptions("nova-1", "nova-2", PdfPermissions.Print), User, Ct);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        Assert.Contains("/ObjStm", Encoding.Latin1.GetString(bytes), StringComparison.Ordinal);
        var handle = fixture.Handle(await fixture.OpenAsync(path, "nova-1"));

        var (report, written) = await RedactSecretAsync(handle);

        Assert.True(report.Verified && report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(written));
        foreach (var password in new[] { "nova-1", "nova-2" })
        {
            var check = QpdfCheck.Decrypt(written, password);
            Assert.Empty(check.Problems);
            Assert.Empty(SecretPdfs.FindLeaks(check.Plain));
            Assert.False(check.AllowModify);
        }
    }

    [Fact]
    public async Task Redact_KeepsAStreamThatTheFileLeavesUnencrypted()
    {
        // The second page's content uses the Identity crypt filter: it is stored in clear text and has to stay readable.
        foreach (var profile in new[] { EncryptionProfile.AesR4, EncryptionProfile.AesR6 })
        {
            var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), profile, User, Owner, identityStreams: [SecretPdfs.SecondContentNumber]);
            var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));

            var (report, written) = await RedactSecretAsync(handle);

            Assert.True(report.Verified && report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
            var check = QpdfCheck.Decrypt(written, User);
            Assert.Empty(check.Problems);
            Assert.Empty(SecretPdfs.FindLeaks(check.Plain));
            var reader = PdfFileReader.Open(check.Plain);
            var second = PdfFileStructure.GetPageRefs(reader)[1].Page;
            var content = Assert.IsType<PdfStream>(reader.Resolve(second["Contents"]));
            Assert.Contains("(Second page) Tj", Encoding.Latin1.GetString(PdfFilters.Decode(content, reader.Resolve)!), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Redact_KeepsASignatureValueUnencrypted()
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(signature: true), EncryptionProfile.AesR6, User, Owner);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));

        var (_, written) = await RedactSecretAsync(handle);

        var raw = PdfFileReader.Open(written); // not unlocked: the strings as they are stored
        var signature = raw.ObjectNumbers.Select(raw.GetObject).OfType<PdfDictionary>().Single(d => d.GetName("Type") == "Sig");
        Assert.Equal([0x33, .. new byte[31]], Assert.IsType<PdfString>(signature["Contents"]).Bytes);
        Assert.NotEqual("Signer", Assert.IsType<PdfString>(signature["Name"]).ToText());
    }

    [Fact]
    public void Rewrite_ReadsObjectStreams_AndRecoversADamagedFile_WhenThePasswordIsKnown()
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR6, User, Owner, objectStreams: true);
        var damaged = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(bytes).Replace("startxref", "startxxxx", StringComparison.Ordinal));
        foreach (var (input, recovered) in new[] { (bytes, false), (damaged, true) })
        {
            var output = PdfSanitizer.Rewrite(input, new PdfSanitizeOptions { Password = User, RedactedText = [SecretPdfs.Secret] }, out var statistics);

            Assert.True(statistics.IsProtected);
            Assert.False(statistics.TextScanSkipped);
            Assert.Equal(recovered, statistics.UsedRecovery);
            var check = QpdfCheck.Decrypt(output, Owner);
            Assert.Empty(check.Problems);

            // The page content still shows the text (only the redactor removes that); every string is scrubbed.
            Assert.DoesNotContain(SecretPdfs.FindLeaks(check.Plain), l => l.EndsWith("string", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Reader_ReadsACrossReferenceStreamWithoutAType_AsPdfiumWritesThem()
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR6, User, Owner, objectStreams: true);
        var expected = PdfFileReader.Open(bytes, User).ObjectNumbers.ToList();
        var untyped = PdfFileReader.Open(Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(bytes).Replace("/Type /XRef", "           ", StringComparison.Ordinal)), User);

        Assert.False(untyped.UsedRecovery);
        Assert.Equal(expected, untyped.ObjectNumbers);

        // Behind an update section it must not be skipped either, which would lose every older object.
        var update = new PdfIncrementalUpdate(untyped);
        update.Add(new PdfDictionary { ["Test"] = new PdfString("new"u8.ToArray(), false) });
        var updated = PdfFileReader.Open(update.Build(), User);
        Assert.False(updated.UsedRecovery);
        Assert.Equal(expected.Count + 1, updated.ObjectNumbers.Count());
    }

    [Fact]
    public void Protect_UsesAFreshInitializationVectorEveryTime()
    {
        var reader = PdfFileReader.Open(Encrypt(EncryptionProfile.AesR6.Name), User);
        var value = new PdfDictionary { ["A"] = new PdfString("same text"u8.ToArray(), false), ["B"] = new PdfString("same text"u8.ToArray(), false) };

        var stored = Enumerable.Range(0, 8)
            .Select(_ => (PdfDictionary)reader.Protection!.Security.Encrypt(value, 4, 0))
            .SelectMany(d => d.Entries.Select(e => Convert.ToHexString(((PdfString)e.Value).Bytes[..16])))
            .ToList();

        Assert.Equal(16, stored.Distinct().Count());
        Assert.DoesNotContain(new string('0', 32), stored);
    }

    // ------------------------------------------------------------------ the key is not known

    [Fact]
    public void Rewrite_WithoutTheKey_RefusesObjectStreams_AndNeverWritesPlainText()
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR6, User, Owner, objectStreams: true);
        Assert.ThrowsAny<Exception>(() => PdfSanitizer.Rewrite(bytes, new PdfSanitizeOptions { Password = "wrong" }, out _));

        var plainObjects = Encrypt(EncryptionProfile.AesR6.Name);
        var output = PdfSanitizer.Rewrite(plainObjects, new PdfSanitizeOptions { Password = "wrong", RedactedText = [SecretPdfs.Secret] }, out var statistics);
        Assert.True(statistics.TextScanSkipped);
        Assert.False(statistics.IsProtected);
        Assert.True(PdfFileReader.Open(output).IsEncrypted);
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(output));
    }

    [Theory]
    [InlineData("/Filter /Standard", "/Filter /Acme#20DRM", "'Acme DRM' is not supported")]
    [InlineData("/V 5", "/V 6", "version 6")]
    [InlineData("/CFM /AESV3", "/CFM /AESV9", "'StdCF'")]
    public void Unlock_SaysWhyAFileCannotBeRead_WithoutTheSecret(string from, string to, string reason)
    {
        var text = Encoding.Latin1.GetString(Encrypt(EncryptionProfile.AesR6.Name));
        Assert.Contains(from, text, StringComparison.Ordinal);
        var reader = PdfFileReader.Open(Encoding.Latin1.GetBytes(text.Replace(from, to, StringComparison.Ordinal)), User);

        Assert.False(reader.IsReadable);
        Assert.Null(reader.Protection);
        Assert.Contains(reason, reader.UnlockFailure, StringComparison.Ordinal);
        Assert.DoesNotContain(User, reader.UnlockFailure, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(new PdfIncrementalUpdate(reader).RequirePlainText);
        Assert.Throws<InvalidOperationException>(() => PdfPlainCopy.Create(reader));
    }

    [Fact]
    public void Verification_IsRefused_WhenTheWrittenFileCannotBeOpenedAgain()
    {
        var written = PdfSanitizer.Rewrite(Encrypt(EncryptionProfile.AesR6.Name), new PdfSanitizeOptions { Password = User }, out var statistics);
        var report = RedactionReport.Empty with { Verified = true };

        Assert.True(PdfiumRedactionService.CheckWritten(report, written, statistics, ["not in the file"], User, Ct).Verified);
        Assert.False(PdfiumRedactionService.CheckWritten(report, written, statistics, ["not in the file"], "wrong", Ct).Verified);
        Assert.False(PdfiumRedactionService.CheckWritten(report, written[..(written.Length / 2)], statistics, ["not in the file"], User, Ct).Verified);

        // The search looks into the decrypted file: the secret is still there, because nothing was redacted.
        var found = PdfiumRedactionService.CheckWritten(report, written, statistics, [SecretPdfs.Secret], User, Ct);
        Assert.Contains("still occur", Assert.Single(found.Warnings), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ unsaved changes and other save paths

    [Fact]
    public async Task Redact_IncludesUnsavedChanges_AndLeavesTheOpenDocumentAndItsFileAlone()
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR6, User, Owner, objectStreams: true);
        var path = fixture.WriteTemp(bytes);
        var handle = fixture.Handle(await fixture.OpenAsync(path, User));
        await fixture.Editor.RotatePagesAsync(handle, [1], 1, Ct);
        await fixture.Editor.InsertBlankPageAsync(handle, 2, new SizeD(200, 300), Ct);
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Square, 0, new RectD(300, 400, 80, 40), ColorRgba.Black, null, 1, $"Seen {SecretPdfs.Secret}", null, null, null, null, null, false)], Ct);

        var (report, written) = await RedactSecretAsync(handle);

        Assert.True(report.Verified && report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
        var check = QpdfCheck.Decrypt(written, User);
        Assert.Empty(check.Problems);
        Assert.Empty(SecretPdfs.FindLeaks(check.Plain));
        var reopened = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), User));
        Assert.Equal(3, reopened.PageCount);
        Assert.Equal(PageRotation.Rotate90, (await reopened.GetPageGeometryAsync(1, Ct)).Rotation);
        Assert.Contains(SecretPdfs.Secret, await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, Ct));
    }

    [Fact]
    public async Task ApplyInPlace_ThenASanitizedSave_ScrubsTheEncryptedFile()
    {
        foreach (var flatten in new[] { false, true })
        {
            var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR4, User, Owner, objectStreams: true);
            var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));
            await RedactAsync(handle, (0, await FindAsync(handle, 0, SecretPdfs.Secret)));
            var path = fixture.NewPath("in-place.pdf");

            await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions { Sanitize = true, FlattenAnnotations = flatten }, Ct);

            var check = QpdfCheck.Decrypt(await File.ReadAllBytesAsync(path, Ct), Owner);
            Assert.Empty(check.Problems);
            var leaks = SecretPdfs.FindLeaks(check.Plain);
            if (flatten)
            {
                // The form field shows the secret next to the redaction box; flattening made that visible copy page content.
                var reader = PdfFileReader.Open(check.Plain);
                leaks = leaks.Where(l => reader.ResolveDictionary(new PdfReference(int.Parse(l.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture), 0))?.GetName("Subtype") != "Form").ToList();
            }

            Assert.Empty(leaks);
            Assert.Contains(SecretPdfs.Survivor, await fixture.Handle(await fixture.OpenAsync(path, User)).GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------ pages leaving the document

    [Theory]
    [InlineData("RC4-40 V1 R2")]
    [InlineData("AES-128 V4 R4 open metadata")]
    [InlineData("AES-256 V5 R6")]
    public async Task ExtractPages_KeepsTheProtection(string profile)
    {
        var bytes = EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, objectStreams: true);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));
        var path = fixture.NewPath("page.pdf");

        await fixture.Editor.ExtractPagesAsync(handle, [0], path, Ct);

        var written = await File.ReadAllBytesAsync(path, Ct);
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(written));
        foreach (var password in new[] { User, Owner })
        {
            var check = QpdfCheck.Decrypt(written, password);
            Assert.Empty(check.Problems);
            var before = QpdfCheck.Decrypt(bytes, password);
            Assert.Equal((before.AllowExtract, before.AllowModify, before.AllowPrintHigh), (check.AllowExtract, check.AllowModify, check.AllowPrintHigh));
            var page = fixture.Handle(await fixture.OpenAsync(path, password));
            Assert.Equal(1, page.PageCount);
            Assert.Contains(SecretPdfs.Secret, await page.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ExtractedPages_CanBeInsertedElsewhere_WithoutAskingForThePasswordAgain()
    {
        var source = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(Encrypt(EncryptionProfile.AesR6.Name)), User));
        var path = fixture.NewPath("page.pdf");
        await fixture.Editor.ExtractPagesAsync(source, [0], path, Ct);
        var target = fixture.Handle(await fixture.OpenStandardAsync());
        var pages = target.PageCount;

        Assert.Equal(1, await fixture.Editor.InsertPagesFromFileAsync(target, 0, path, null, null, Ct));

        Assert.Equal(pages + 1, target.PageCount);
        Assert.Contains(SecretPdfs.Secret, await target.GetPageTextAsync(0, Ct), StringComparison.Ordinal);

        // Another file still needs its own password, even when the password happens to be the same.
        var other = fixture.WriteTemp(Encrypt(EncryptionProfile.AesR6.Name));
        await Assert.ThrowsAsync<Core.Abstractions.Engines.PasswordRequiredException>(() => fixture.Editor.InsertPagesFromFileAsync(target, 0, other, null, null, Ct));
    }

    // ------------------------------------------------------------------ edits that write objects

    public static TheoryData<string> EditProfiles() => ["RC4-128 V2 R3", "AES-128 V4 R4", "AES-256 V5 R6"];

    [Theory]
    [MemberData(nameof(EditProfiles))]
    public async Task AltText_IsWrittenToAnEncryptedDocument(string profile)
    {
        var bytes = EncryptedPdfFactory.Encrypt(M3Pdfs.CreateImagePdf(tagged: true), EncryptionProfile.Find(profile), User, Owner, objectStreams: true);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));
        var service = new PdfiumAltTextService();
        var image = new PdfImageObjectRef(0, 0);

        Assert.Equal(PdfAltTextResult.Written, await service.SetFigureAltTextAsync(handle, image, "Kırmızı ve mavi", Ct));

        Assert.Equal("Kırmızı ve mavi", await service.GetFigureAltTextAsync(handle, image, Ct));
        var written = await SaveAsync(handle);
        Assert.Equal("Kırmızı ve mavi", await service.GetFigureAltTextAsync(fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), Owner)), image, Ct));
        var check = QpdfCheck.Decrypt(written, User);

        // PDFium does not list its own cross-reference stream when it saves a file with object streams incrementally.
        Assert.DoesNotContain(check.Problems, p => !p.Contains("reported number of objects", StringComparison.Ordinal));
        var reader = PdfFileReader.Open(check.Plain);
        var figure = reader.ObjectNumbers.Select(reader.GetObject).OfType<PdfDictionary>().Single(d => d.GetName("S") == "Figure");
        Assert.Equal("Kırmızı ve mavi", Assert.IsType<PdfString>(reader.Resolve(figure["Alt"])).ToText());
    }

    [Theory]
    [MemberData(nameof(EditProfiles))]
    public async Task ReplaceImage_WorksInAnEncryptedDocument_AndCanBeUndone(string profile)
    {
        var bytes = EncryptedPdfFactory.Encrypt(M3Pdfs.CreateImagePdf(tagged: false, greenBackground: true), EncryptionProfile.Find(profile), User, Owner, objectStreams: true);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));
        var editor = new PdfiumImageObjectEditor();
        var image = new PdfImageObjectRef(0, 0);
        var before = await M3TestHelpers.RenderAsync(handle);

        var snapshot = await editor.ReplaceImageAsync(handle, image, M3ImageObjectTests.CutOut(), Ct);

        var written = await SaveAsync(handle);
        Assert.Empty(QpdfCheck.Decrypt(written, User).Problems);
        var reopened = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), User));
        var after = await M3TestHelpers.RenderAsync(reopened);
        Assert.Equal((0, 204, 0), M3TestHelpers.PixelAt(after, 150, 550));  // the green background shows through the cut-out
        Assert.Equal((220, 0, 0), M3TestHelpers.PixelAt(after, 250, 550));  // and the kept half still has its colour
        await editor.RestoreImageAsync(handle, snapshot, Ct);
        Assert.True((await M3TestHelpers.RenderAsync(handle)).ContentEquals(before));
    }

    [Theory]
    [MemberData(nameof(EditProfiles))]
    public async Task RecognizedText_OutsideWinAnsi_IsEmbeddedInAnEncryptedDocument(string profile)
    {
        var bytes = Encrypt(profile);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), User));
        var layer = M3AltTextAndOcrTextTests.Layer(0, ("日本語", new RectD(300, 300, 80, 16)));

        foreach (var sanitize in new[] { false, true })
        {
            var written = await SaveAsync(handle, PdfSaveOptions.Default with { InvisibleText = [layer], Sanitize = sanitize });

            Assert.Empty(QpdfCheck.Decrypt(written, User).Problems);
            var reopened = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), User));
            Assert.Contains("日本語", await reopened.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] Encrypt(string profile) => EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Find(profile), User, Owner);

    private static QpdfSecurityService RequireQpdf()
    {
        var security = new QpdfSecurityService();
        if (!security.IsAvailable)
        {
            Assert.Skip("QPDF is not installed in native/qpdf/<rid> (run scripts/Fetch-Qpdf.ps1): " + security.UnavailableReason);
        }

        return security;
    }

    private async Task<byte[]> SaveAsync(PdfiumDocumentHandle handle, PdfSaveOptions? options = null)
    {
        var path = fixture.NewPath("saved.pdf");
        await fixture.Editor.SaveAsync(handle, path, options ?? PdfSaveOptions.Default, Ct);
        return await File.ReadAllBytesAsync(path, Ct);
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
