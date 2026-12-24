using System.Text;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Security;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Ordinary saves of password-protected PDFs. PDFium writes metadata streams in clear text into an encrypted file and does not
/// know crypt filters other than the default one; the saved file has to hold every part as the original did, protected the
/// way the encryption dictionary says. QPDF and the raw bytes are the judges.
/// </summary>
public sealed class EncryptedSaveTests(PdfFixture fixture)
{
    private const string User = "open-pw";
    private const string Owner = "owner-pw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task Save_KeepsEveryPart_AndProtectsTheMetadata(string profile, bool objectStreams)
    {
        var original = EncryptedPdfFactory.Encrypt(ProtectedPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, objectStreams: objectStreams);

        // A second and a third save start from the file the save before wrote.
        await AssertSavesAsync(original, original, saves: 3);
    }

    [Theory]
    [InlineData("AES-128 V4 R4 open metadata")]
    [InlineData("AES-256 V5 R6 open metadata")]
    public async Task Save_OfAFileThatLeavesEveryPacketOpen_KeepsAllOfThemOpen(string profile)
    {
        // The standard means the document's own packet only with /EncryptMetadata false; some writers leave all of them open.
        var original = EncryptedPdfFactory.Encrypt(
            ProtectedPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, openStreams: [ProtectedPdfs.PagePacketNumber, ProtectedPdfs.ImagePacketNumber]);
        Assert.Equal(2, CountMarkers(original));
        var bytes = original;
        for (var save = 1; save <= 3; save++)
        {
            bytes = await SaveAsync(bytes);

            Assert.Equal((save, 2), (save, CountMarkers(bytes)));
            Assert.Contains(ProtectedPdfs.Packet("the document"), Encoding.Latin1.GetString(bytes), StringComparison.Ordinal);
            AssertSame(ProtectedPdfs.ReadParts(ProtectedPdfs.Create()), ReadPlain(bytes), $"save {save}");
        }
    }

    // ------------------------------------------------------------------ crypt filters

    [Theory]
    [InlineData("RC4-128 V4 R4")]
    [InlineData("AES-128 V4 R4")]
    [InlineData("AES-256 V5 R6")]
    public async Task Save_KeepsStreamsThatNameTheirOwnCryptFilter(string profile)
    {
        // Identity: page content, a metadata packet and an attachment that the file leaves unencrypted on purpose.
        var original = EncryptedPdfFactory.Encrypt(
            ProtectedPdfs.Create(),
            EncryptionProfile.Find(profile),
            User,
            Owner,
            identityStreams: [ProtectedPdfs.FirstContentNumber, ProtectedPdfs.SecondContentNumber, ProtectedPdfs.ImagePacketNumber, ProtectedPdfs.AttachmentNumber]);

        await AssertSavesAsync(original, original, saves: 2);
    }

    [Theory]
    [InlineData("RC4-128 V4 R4", FixtureEmbeddedFiles.Open)]
    [InlineData("RC4-128 V4 R4", FixtureEmbeddedFiles.OnlyThey)]
    [InlineData("AES-128 V4 R4", FixtureEmbeddedFiles.Open)]
    [InlineData("AES-128 V4 R4", FixtureEmbeddedFiles.OwnFilter)]
    [InlineData("AES-128 V4 R4", FixtureEmbeddedFiles.OnlyThey)]
    [InlineData("AES-256 V5 R6", FixtureEmbeddedFiles.Open)]
    [InlineData("AES-256 V5 R6", FixtureEmbeddedFiles.OwnFilter)]
    [InlineData("AES-256 V5 R6", FixtureEmbeddedFiles.OnlyThey)]
    public async Task Save_KeepsAttachmentsWithAFilterOfTheirOwn(string profile, FixtureEmbeddedFiles embeddedFiles)
    {
        var original = EncryptedPdfFactory.Encrypt(ProtectedPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, embeddedFiles: embeddedFiles);

        AssertSame(ProtectedPdfs.ReadParts(ProtectedPdfs.Create()), ReadPlain(original), "original");
        await AssertSavesAsync(original, original, saves: 2);
    }

    // ------------------------------------------------------------------ files an earlier version damaged

    [Theory]
    [InlineData("RC4-128 V2 R3", false)]
    [InlineData("AES-128 V4 R4", false)]
    [InlineData("AES-128 V4 R4", true)]
    [InlineData("AES-256 V5 R6", false)]
    [InlineData("AES-256 V5 R6", true)]
    public async Task Save_EncryptsMetadataAgain_ThatAnEarlierSaveLeftReadable(string profile, bool incremental)
    {
        var intact = EncryptedPdfFactory.Encrypt(ProtectedPdfs.Create(), EncryptionProfile.Find(profile), User, Owner);
        var damaged = EncryptedPdfFactory.Encrypt(
            ProtectedPdfs.Create(), EncryptionProfile.Find(profile), User, Owner, openStreams: [ProtectedPdfs.DocumentPacketNumber, ProtectedPdfs.PagePacketNumber, ProtectedPdfs.ImagePacketNumber]);
        Assert.Equal(2, CountMarkers(damaged));

        // An incremental save would keep the readable packets in the older part of the file.
        await AssertSavesAsync(damaged, intact, saves: 2, incremental);
    }

    [Theory]
    [InlineData("AES-128 V4 R4")]
    [InlineData("AES-256 V5 R6")]
    public async Task Save_LeavesADestroyedPacketAlone(string profile)
    {
        // What two saves by an earlier version made of a packet: the clear text, "decrypted". Nothing can bring it back, and
        // it must not change with every further save either.
        var plain = ProtectedPdfs.Create();
        var original = EncryptedPdfFactory.Encrypt(plain, EncryptionProfile.Find(profile), User, Owner);
        var security = PdfFileReader.Open(original, User).Protection!.Security;
        var garbage = ((PdfStream)security.Decrypt(new PdfStream(new PdfDictionary(), Encoding.Latin1.GetBytes(ProtectedPdfs.Packet("the document"))), ProtectedPdfs.DocumentPacketNumber, 0)).RawData;
        var update = new PdfIncrementalUpdate(PdfFileReader.Open(plain));
        update.Replace(ProtectedPdfs.DocumentPacketNumber, new PdfStream(new PdfDictionary { ["Type"] = new PdfName("Metadata"), ["Subtype"] = new PdfName("XML") }, garbage));
        var damaged = EncryptedPdfFactory.Encrypt(update.Build(), EncryptionProfile.Find(profile), User, Owner);

        await AssertSavesAsync(damaged, damaged, saves: 3);
    }

    // ------------------------------------------------------------------ incremental saves

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task IncrementalSave_KeepsTheSourceBytes_AndProtectsWhatItAppends(string profile, bool objectStreams)
    {
        var original = EncryptedPdfFactory.Encrypt(
            ProtectedPdfs.Create(),
            EncryptionProfile.Find(profile),
            User,
            Owner,
            objectStreams: objectStreams,
            identityStreams: EncryptionProfile.Find(profile).V >= 4 ? [ProtectedPdfs.SecondContentNumber] : null);

        var saved = await SaveAsync(original, incremental: true);

        Assert.True(saved.AsSpan().StartsWith(original));
        AssertParts(original, saved, "incremental", isIncremental: true);
    }

    // ------------------------------------------------------------------ pages that leave or enter a document

    public static TheoryData<string, FixtureEmbeddedFiles> MixedProtection() => new()
    {
        { "RC4-128 V2 R3", FixtureEmbeddedFiles.AsStreams },
        { "AES-128 V4 R4", FixtureEmbeddedFiles.OwnFilter },
        { "AES-128 V4 R4 open metadata", FixtureEmbeddedFiles.Open },
        { "AES-256 V5 R6", FixtureEmbeddedFiles.Open },
    };

    [Theory]
    [MemberData(nameof(MixedProtection))]
    public async Task ExtractPages_KeepsPageAndImageMetadata_Protected(string profile, FixtureEmbeddedFiles embeddedFiles)
    {
        var original = EncryptMixed(profile, embeddedFiles);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(original), User));
        await fixture.Editor.RotatePagesAsync(handle, [0], 1, Ct);
        var path = fixture.NewPath("pages.pdf");

        await fixture.Editor.ExtractPagesAsync(handle, [0, 1], path, Ct);

        var extracted = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(0, CountMarkers(extracted));
        Assert.Empty(QpdfCheck.Decrypt(extracted, User).Problems);
        AssertPages(ReadPlain(extracted));
    }

    [Theory]
    [MemberData(nameof(MixedProtection))]
    public async Task InsertPages_OfAnEncryptedFile_KeepsTheirContent_AndProtectsThemLikeTheRest(string profile, FixtureEmbeddedFiles embeddedFiles)
    {
        var source = fixture.WriteTemp(EncryptMixed(profile, embeddedFiles));
        foreach (var target in new byte[]?[] { null, EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR6, User, Owner), EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.Rc4R3, User, Owner) })
        {
            var document = target is null ? await fixture.OpenStandardAsync() : await fixture.OpenAsync(fixture.WriteTemp(target), User);
            var handle = fixture.Handle(document);

            Assert.Equal(2, await fixture.Editor.InsertPagesFromFileAsync(handle, 0, source, null, User, Ct));

            var path = fixture.NewPath("joined.pdf");
            await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
            var saved = await File.ReadAllBytesAsync(path, Ct);
            if (target is null)
            {
                AssertPages(ProtectedPdfs.ReadParts(saved));
                Assert.DoesNotContain("/Crypt", Encoding.Latin1.GetString(saved), StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(0, CountMarkers(saved));
                Assert.Empty(QpdfCheck.Decrypt(saved, User).Problems);
                AssertPages(ReadPlain(saved));
            }
        }
    }

    [Fact]
    public async Task InsertPages_OfAPlainFile_ProtectsTheirMetadata()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(EncryptedPdfFactory.Encrypt(SecretPdfs.Create(), EncryptionProfile.AesR4, User, Owner)), User));

        await fixture.Editor.InsertPagesFromFileAsync(handle, 1, fixture.WriteTemp(ProtectedPdfs.Create()), null, null, Ct);

        // The pages have no counterpart in the document's own file: they are protected in every save, also the next ones.
        for (var save = 1; save <= 2; save++)
        {
            var path = fixture.NewPath("joined.pdf");
            await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
            var saved = await File.ReadAllBytesAsync(path, Ct);
            Assert.Equal(0, CountMarkers(saved));
            AssertPages(ReadPlain(saved));
            handle = fixture.Handle(await fixture.OpenAsync(path, Owner));
        }
    }

    // ------------------------------------------------------------------ other ways through a save

    [Theory]
    [MemberData(nameof(MixedProtection))]
    public async Task UndoOfAnEdit_AndEditsOfTheFileStructure_KeepEveryPart(string profile, FixtureEmbeddedFiles embeddedFiles)
    {
        var original = EncryptMixed(profile, embeddedFiles);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(original), User));

        // Undo loads a snapshot; a structure edit loads the file it wrote. Both are saves by PDFium.
        var snapshot = await handle.CaptureSnapshotAsync(Ct);
        await fixture.Editor.DeletePagesAsync(handle, [1], Ct);
        await handle.RestoreSnapshotAsync(snapshot, Ct);
        await handle.EditFileAsync((_, update) => update.Add(new PdfDictionary { ["Test"] = new PdfString("new"u8.ToArray(), false) }), Ct);
        await handle.RestoreSnapshotAsync(await handle.CaptureSnapshotAsync(Ct), Ct);

        var path = fixture.NewPath("saved.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
        AssertParts(original, await File.ReadAllBytesAsync(path, Ct), "after undo");
        Assert.Equal(EncryptionProfile.Find(profile).EncryptMetadata ? 0 : 1, CountMarkers(snapshot));
    }

    [Theory]
    [MemberData(nameof(MixedProtection))]
    public async Task ChangingThePassword_KeepsEveryPart(string profile, FixtureEmbeddedFiles embeddedFiles)
    {
        QpdfCheck.Require();
        var original = EncryptMixed(profile, embeddedFiles);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(original), User));
        var editor = new PdfiumStructureEditor(new QpdfSecurityService(QpdfNative.GetDefaultProbeDirectories()));
        var path = fixture.NewPath("new-password.pdf");

        await editor.SaveAsync(handle, path, new PdfSaveOptions(Encryption: new PdfEncryptionOptions("nova-1", "nova-2", PdfPermissions.Print)), Ct);

        var saved = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(0, CountMarkers(saved));
        var truth = ReadPlain(original);
        foreach (var (part, content) in ProtectedPdfs.ReadParts(QpdfCheck.Decrypt(saved, "nova-1").Plain))
        {
            // QPDF, which writes the new file, ignores /EFF when it reads the old one.
            if (part != "attachment" || embeddedFiles == FixtureEmbeddedFiles.AsStreams)
            {
                Assert.Equal((part, truth[part]), (part, content));
            }
        }
    }

    [Fact]
    public async Task Flattening_AndEmbeddedText_KeepEveryPart()
    {
        var original = EncryptMixed("AES-256 V5 R6", FixtureEmbeddedFiles.Open);
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(original), User));
        var path = fixture.NewPath("flat.pdf");

        await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions(FlattenAnnotations: true), Ct);

        var saved = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(0, CountMarkers(saved));
        AssertPages(ReadPlain(saved), withAttachment: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_OfAPlainFile_KeepsCompressedMetadata(bool incremental)
    {
        // PDFium writes compressed packets without their /Filter, whether the file is encrypted or not.
        var bytes = ProtectedPdfs.Create();
        for (var save = 1; save <= 2; save++)
        {
            var handle = fixture.Handle(await fixture.OpenAsync(bytes));
            await M3TestHelpers.RenderAsync(handle);
            await fixture.Editor.RotatePagesAsync(handle, [0], 1, Ct);
            var path = fixture.NewPath("plain.pdf");
            await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions(Incremental: incremental), Ct);
            bytes = await File.ReadAllBytesAsync(path, Ct);
            AssertSame(ProtectedPdfs.ReadParts(ProtectedPdfs.Create()), ProtectedPdfs.ReadParts(bytes), $"save {save}");
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A file with a page, an image packet and an attachment that are not protected with the default method.</summary>
    private static byte[] EncryptMixed(string profile, FixtureEmbeddedFiles embeddedFiles)
        => EncryptedPdfFactory.Encrypt(
            ProtectedPdfs.Create(),
            EncryptionProfile.Find(profile),
            User,
            Owner,
            identityStreams: EncryptionProfile.Find(profile).V >= 4 ? [ProtectedPdfs.SecondContentNumber] : null,
            embeddedFiles: embeddedFiles);

    private static void AssertPages(IReadOnlyDictionary<string, string> actual, bool withAttachment = false)
    {
        foreach (var (part, content) in ProtectedPdfs.ReadParts(ProtectedPdfs.Create()))
        {
            if (part is "document metadata" || (part == "attachment" && !withAttachment))
            {
                continue; // Belongs to the document, not to its pages.
            }

            if (part is "first page")
            {
                Assert.Contains("First page", actual[part], StringComparison.Ordinal);
                continue;
            }

            Assert.Equal((part, content), (part, actual.GetValueOrDefault(part)));
        }
    }

    private async Task AssertSavesAsync(byte[] original, byte[] expected, int saves, bool incremental = false)
    {
        var bytes = original;
        for (var save = 1; save <= saves; save++)
        {
            bytes = await SaveAsync(bytes, save % 2 == 0 ? Owner : User, incremental && save == 1);
            AssertParts(expected, bytes, $"save {save}");
        }
    }

    private async Task<byte[]> SaveAsync(byte[] file, string password = User, bool incremental = false)
    {
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(file), password));
        await fixture.Editor.RotatePagesAsync(handle, [1], 1, Ct);

        // Rendering loads the page with everything on it, as the canvas does.
        await M3TestHelpers.RenderAsync(handle, 0);
        await M3TestHelpers.RenderAsync(handle, 1);
        var path = fixture.NewPath("saved.pdf");
        await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions(Incremental: incremental), Ct);
        return await File.ReadAllBytesAsync(path, Ct);
    }

    /// <summary>The saved file holds what the expected one holds, and shows no more of it to somebody without the password.</summary>
    private static void AssertParts(byte[] expected, byte[] saved, string what, bool isIncremental = false)
    {
        if (!isIncremental || CountMarkers(expected) == 0)
        {
            Assert.Equal((what, CountMarkers(expected)), (what, CountMarkers(saved)));
        }

        var truth = ReadPlain(expected);
        AssertSame(truth, ReadPlain(saved), what);

        // QPDF ignores /EFF: it is asked about every part it reads correctly in the original.
        var report = QpdfCheck.Decrypt(saved, User);
        var seen = ProtectedPdfs.ReadParts(report.Plain);
        var judged = 0;
        foreach (var (part, content) in ProtectedPdfs.ReadParts(QpdfCheck.Decrypt(expected, User).Plain))
        {
            if (truth[part] == content)
            {
                Assert.Equal((what, "QPDF", part, content), (what, "QPDF", part, seen[part]));
                judged++;
            }
        }

        Assert.True(judged >= truth.Count - 1, $"QPDF could only judge {judged} of {truth.Count} parts.");

        // PDFium does not list its own cross-reference stream when it saves a file with object streams incrementally.
        var problems = report.Problems.Where(p => !isIncremental || !p.Contains("reported number of objects", StringComparison.Ordinal)).ToList();
        Assert.True(problems.Count == 0, what + ": " + string.Join(" | ", problems));
        if (ProtectedPdfs.ReadStoredTimeStamp(saved) is var token && (token is not null || !isIncremental))
        {
            Assert.Equal((what, ProtectedPdfs.TimeStampToken), (what, token));
        }
    }

    private static IReadOnlyDictionary<string, string> ReadPlain(byte[] file)
        => ProtectedPdfs.ReadParts(PdfPlainCopy.Create(PdfFileReader.Open(file, User), requireAllObjects: true));

    private static void AssertSame(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual, string what)
    {
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var (part, content) in expected)
        {
            Assert.Equal((what, part, content), (what, part, actual[part]));
        }
    }

    private static int CountMarkers(byte[] file)
        => Encoding.Latin1.GetString(file).Split(ProtectedPdfs.Marker).Length - 1;
}
