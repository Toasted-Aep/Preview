using System.Diagnostics;
using System.Globalization;
using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.HostilePdfs;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Files made to exhaust the reader. Every test has a time limit: without the limits in the product code these cases run for
/// minutes to centuries, take all memory, or end the process with a stack overflow.
/// </summary>
public sealed class HostilePdfTests(PdfFixture fixture)
{
    /// <summary>Generous on purpose: the cases take well under a second, also on a busy machine.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ the encryption dictionary

    public static TheoryData<string> EncryptedProfiles() => ["RC4-128 V2 R3", "AES-128 V4 R4", "AES-256 V5 R6"];

    [Theory]
    [MemberData(nameof(EncryptedProfiles))]
    public async Task Unlock_AnEncryptionDictionaryThatContainsItself_IsReportedAsDamaged(string profile)
    {
        var bytes = EncryptionThatContainsItself(EncryptionProfile.Find(profile));

        var reader = await WithinAsync(() => PdfFileReader.Open(bytes, User));

        Assert.False(reader.IsReadable);
        Assert.Contains("damaged", reader.UnlockFailure, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unlock_AnEncryptionDictionaryWithTooManyValues_IsReportedAsDamaged()
    {
        // No cycle: fifteen arrays that each hold the next one eight times.
        var bytes = WithEncryption(EncryptionProfile.AesR6, (update, encrypt, free) =>
        {
            for (var i = 0; i < 15; i++)
            {
                update.Replace(free + i, new PdfArray(Enumerable.Range(0, 8).Select(_ => (PdfObject)new PdfReference(free + i + 1, 0)).ToList()));
            }

            encrypt["Extra"] = new PdfReference(free, 0);
        });

        var reader = await WithinAsync(() => PdfFileReader.Open(bytes, User));

        Assert.Contains("damaged", reader.UnlockFailure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CF")]
    [InlineData("StdCF")]
    [InlineData("StmF")]
    public async Task Unlock_ACryptFilterThatRefersToItself_IsRefused(string entry)
    {
        var bytes = WithEncryption(EncryptionProfile.AesR6, (update, encrypt, free) =>
        {
            var self = new PdfReference(free, 0);
            update.Replace(free, entry == "StmF" ? self : new PdfDictionary { ["StdCF"] = self, ["CFM"] = self, ["Length"] = self, ["Next"] = new PdfArray([self, self, self]) });
            if (entry == "StdCF")
            {
                encrypt["CF"] = new PdfDictionary { ["StdCF"] = self };
            }
            else
            {
                encrypt[entry] = self;
            }
        });

        var reader = await WithinAsync(() => PdfFileReader.Open(bytes, User));

        Assert.False(reader.IsReadable);
        Assert.NotNull(reader.UnlockFailure);
    }

    [Fact]
    public async Task Unlock_AFileIdentifierThatContainsItself_DoesNotMatterForAes256()
    {
        var bytes = WithEncryption(
            EncryptionProfile.AesR6,
            (update, _, free) => update.Replace(free, new PdfArray([new PdfReference(free, 0), new PdfReference(free, 0), new PdfReference(free, 0)])),
            trailer =>
            {
                var start = trailer.IndexOf("/ID", StringComparison.Ordinal);
                var end = trailer.IndexOf(']', start) + 1;
                var size = int.Parse(trailer[(trailer.IndexOf("/Size ", StringComparison.Ordinal) + 6)..].Split('/', '>')[0], CultureInfo.InvariantCulture);
                return trailer[..start] + $"/ID {size - 1} 0 R" + trailer[end..];
            });

        var reader = await WithinAsync(() => PdfFileReader.Open(bytes, User));

        // The key of revision 6 does not depend on the identifier, and nothing usable is left of it.
        Assert.NotNull(reader.Protection);
        Assert.Null(reader.Protection.FileId);
    }

    [Fact]
    public void Unlock_KeepsUnknownEntriesOfTheEncryptionDictionary_InWhatIsWrittenBack()
    {
        var bytes = WithEncryption(EncryptionProfile.AesR6, (update, encrypt, free) =>
        {
            update.Replace(free, new PdfDictionary { ["Vendor"] = new PdfName("Acme"), ["Limits"] = new PdfReference(free + 1, 0) });
            update.Replace(free + 1, new PdfArray([new PdfNumber(7, true), PdfBoolean.True]));
            encrypt["AcmeExtra"] = new PdfReference(free, 0);
            encrypt["AcmeTwice"] = new PdfArray([new PdfReference(free + 1, 0), new PdfReference(free + 1, 0)]);
        });

        var output = PdfSanitizer.Rewrite(bytes, new PdfSanitizeOptions { Password = User }, out var statistics);

        Assert.True(statistics.IsProtected);
        var original = PdfFileReader.Open(bytes);
        var written = PdfFileReader.Open(output);
        var before = original.ResolveDictionary(original.Trailer["Encrypt"])!;
        var after = written.ResolveDictionary(written.Trailer["Encrypt"])!;
        Assert.Equal(before.Entries.Select(e => e.Key), after.Entries.Select(e => e.Key));
        foreach (var key in new[] { "O", "U", "OE", "UE", "Perms" })
        {
            Assert.Equal(((PdfString)before[key]!).Bytes, ((PdfString)after[key]!).Bytes);
        }

        var extra = Assert.IsType<PdfDictionary>(after["AcmeExtra"]);
        Assert.Equal("Acme", extra.GetName("Vendor"));
        Assert.Equal(7, Assert.IsType<PdfNumber>(Assert.IsType<PdfArray>(extra["Limits"])[0]).AsLong);
        Assert.Equal(2, Assert.IsType<PdfArray>(after["AcmeTwice"]).Items.OfType<PdfArray>().Count());
        Assert.NotNull(PdfFileReader.Open(output, Owner).Protection);
    }

    [Fact]
    public async Task Redact_AFileWhoseEncryptionContainsItself_Finishes_AndSaysThatItIsNotVerified()
    {
        var handle = await OpenAsync(EncryptionThatContainsItself(EncryptionProfile.AesR6));

        var (report, written) = await WithinAsync(RedactAsync(handle, Ct));

        Assert.False(report.Verified);
        Assert.Contains(report.Warnings, w => w.Contains("encrypted", StringComparison.Ordinal));
        Assert.True(PdfFileReader.Open(written).IsEncrypted);
        Assert.Empty(SecretPdfs.FindLeaksInRawBytes(written));
        var reopened = await OpenAsync(written);
        Assert.DoesNotContain(SecretPdfs.Secret, await reopened.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        Assert.Contains(SecretPdfs.Survivor, await reopened.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATextBoxWithItsOwnBorderColour_InSuchAFile_DoesNotBlockOtherDocuments()
    {
        var hostile = await OpenAsync(EncryptionThatContainsItself(EncryptionProfile.AesR6));
        var other = fixture.Handle(await fixture.OpenStandardAsync());

        var write = fixture.Editor.WriteAnnotationsAsync(hostile, 0, [TextBox("note")], Ct);
        await WithinAsync(M3TestHelpers.RenderAsync(other));
        await WithinAsync(write);

        Assert.Equal(ColorRgba.MarkupRed, Assert.Single(await hostile.GetAnnotationsAsync(0, Ct), a => a.Kind == AnnotationKind.FreeText).BorderColor);
    }

    // ------------------------------------------------------------------ objects that need other objects

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadObject_AChainOfStreamsThatNeedEachOther_DoesNotOverflowTheStack(bool encrypted)
    {
        // The length (and, once decrypted, the filter) of every stream is the next stream.
        const int Count = 60_000;
        var bodies = Enumerable.Range(4, Count).Select(n => $"<< /Length {n + 1} 0 R /Filter {n + 1} 0 R /DecodeParms {n + 1} 0 R >>\nstream\nabc\nendstream").Append("3");
        var plain = Plain("/Contents 4 0 R", "/Metadata 4 0 R", bodies);
        var bytes = encrypted ? EncryptedPdfFactory.Encrypt(plain, EncryptionProfile.AesR4, User, Owner) : plain;

        var reader = await WithinAsync(() =>
        {
            var opened = PdfFileReader.Open(bytes, User);
            foreach (var number in opened.ObjectNumbers)
            {
                opened.GetObject(number);
            }

            return opened;
        });

        Assert.Single(reader.GetPages());
        Assert.IsType<PdfStream>(reader.GetObject(4));
    }

    [Fact]
    public async Task ReadObject_ObjectStreamsStoredInEachOther_DoNotOverflowTheStack()
    {
        // The table says: the catalog is in stream 2, which is in stream 3, which is in stream 4 ...
        const int Count = 200_000;
        var table = new byte[(Count + 1) * 5];
        for (var n = 1; n <= Count; n++)
        {
            table[n * 5] = 2;
            table[(n * 5) + 1] = (byte)((n + 1) >> 16);
            table[(n * 5) + 2] = (byte)((n + 1) >> 8);
            table[(n * 5) + 3] = (byte)(n + 1);
        }

        var data = RedactionPdfs.Deflate(table);
        var head = $"%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n";
        var bytes = Encoding.Latin1.GetBytes(
            $"{head}{Count + 1} 0 obj\n<< /Type /XRef /Size {Count + 1} /W [1 3 1] /Root 1 0 R /Filter /FlateDecode /Length {data.Length} >>\nstream\n{Encoding.Latin1.GetString(data)}\nendstream\nendobj\nstartxref\n{head.Length}\n%%EOF\n");

        var reader = await WithinAsync(() => PdfFileReader.Open(bytes, null));

        Assert.True(reader.UsedRecovery);
        Assert.Equal("Catalog", reader.GetCatalog()!.GetName("Type"));
    }

    [Fact]
    public async Task ReadObject_ADamagedObjectThatManyObjectsNeed_IsReadOnce()
    {
        // Object 4 never ends as a stream, and every other stream takes its length from it.
        var padding = new string(' ', 400_000);
        var bodies = new List<string> { $"<< /A 1 {padding} >>\nstrea" };
        bodies.AddRange(Enumerable.Repeat("[" + string.Concat(Enumerable.Repeat("4 0 R ", 200)) + "]", 200));
        var text = Encoding.Latin1.GetString(Plain(string.Empty, string.Empty, bodies)).Replace("strea\nendobj", "stream\n", StringComparison.Ordinal);
        var reader = PdfFileReader.Open(Encoding.Latin1.GetBytes(text), null);

        await WithinAsync(() => reader.ObjectNumbers.Select(reader.GetObject).OfType<PdfArray>().SelectMany(a => a.Items).Count(i => reader.Resolve(i) is not null));
    }

    [Fact]
    public async Task ReadObject_StreamsThatOverlap_DoNotMultiplyTheFile()
    {
        // Every stream claims everything up to the only end of a stream in the file: 6,000 times 3 MB.
        const int Count = 6_000;
        var text = new StringBuilder("%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n");
        for (var n = 3; n < Count; n++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{n} 0 obj\n<< >>\nstream\n");
        }

        text.Append('x', 3_000_000).Append("\nendstream\nendobj\ntrailer\n<< /Root 1 0 R >>\n");
        var bytes = Encoding.Latin1.GetBytes(text.ToString());

        // Counted for this thread only: other tests run at the same time.
        var (error, allocated) = await WithinAsync(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var exception = Record.Exception(() =>
            {
                var reader = PdfFileReader.Open(bytes, null);
                foreach (var number in reader.ObjectNumbers)
                {
                    reader.GetObject(number);
                }
            });
            return (exception, GC.GetAllocatedBytesForCurrentThread() - before);
        });

        Assert.IsType<NotSupportedException>(error);
        Assert.True(allocated < 1L << 30, $"the overlapping streams were copied ({allocated >> 20} MB)");
    }

    [Fact]
    public async Task ReadObject_ADictionaryWithVeryManyKeys_IsReadInLinearTime()
    {
        const int Count = 200_000;
        var body = new StringBuilder("<< ");
        for (var i = 0; i < Count; i++)
        {
            body.Append(CultureInfo.InvariantCulture, $"/K{i} {i} ");
        }

        var bytes = EncryptedPdfFactory.Encrypt(Plain(string.Empty, "/Big 4 0 R", ["(placeholder)"]), EncryptionProfile.AesR6, User, Owner);
        var update = new PdfIncrementalUpdate(PdfFileReader.Open(bytes, User));
        update.Replace(4, new PdfKeyword(body.Append(">>").ToString()));
        bytes = update.Build();

        var output = await WithinAsync(() => PdfSanitizer.Rewrite(bytes, new PdfSanitizeOptions { Password = User, RedactedText = ["something"] }, out _));

        var reader = PdfFileReader.Open(output, User);
        var big = Assert.IsType<PdfDictionary>(reader.Resolve(reader.GetCatalog()!["Big"]));
        Assert.Equal(Count, big.Count);
        Assert.Equal(Count - 1, Assert.IsType<PdfNumber>(big[$"K{Count - 1}"]).AsLong);
    }

    [Fact]
    public async Task Rewrite_AVeryHighObjectNumber_DoesNotFillTheTableWithFreeEntries()
    {
        var text = Encoding.Latin1.GetString(EncryptedPdfFactory.Encrypt(Plain(string.Empty, "/Big 4 0 R", ["(here)"]), EncryptionProfile.AesR6, User, Owner));
        var bytes = Encoding.Latin1.GetBytes(text.Insert(text.IndexOf("4 0 obj", StringComparison.Ordinal), "2147483000 0 obj\n(high)\nendobj\n4000000 0 obj\n(low)\nendobj\n").Replace("startxref", "startxxxx", StringComparison.Ordinal));

        var plain = await WithinAsync(() => PdfPlainCopy.Create(PdfFileReader.Open(bytes, User)));

        Assert.True(plain.Length < 100_000, $"the copy has {plain.Length:N0} bytes");
        var reader = PdfFileReader.Open(plain);
        Assert.False(reader.UsedRecovery);
        Assert.NotNull(reader.GetObject(4_000_000));
        Assert.Single(reader.GetPages());
        Assert.Equal(1, (await OpenAsync(plain, null)).PageCount);
    }

    // ------------------------------------------------------------------ trees that lead back to themselves

    [Fact]
    public async Task Rewrite_AFieldValueThatContainsItself_DoesNotOverflowTheStack()
    {
        var bytes = Plain(
            "/Annots [4 0 R 7 0 R]",
            "/AcroForm << /Fields [4 0 R] >>",
            [
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (a) /Rect [0 0 9 9] /V 5 0 R /Parent 6 0 R /AP << /N 5 0 R >> >>",
                "[5 0 R 5 0 R [5 0 R 5 0 R] (Quillfeather)]",
                "<< /T (parent) /Kids [4 0 R] /Parent 6 0 R >>",
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (b) /Rect [0 0 9 9] /Parent 6 0 R /AP << /N 5 0 R >> >>",
            ]);

        var output = await WithinAsync(() => PdfSanitizer.Rewrite(bytes, new PdfSanitizeOptions { RedactedText = ["Quillfeather"] }, out _));

        Assert.DoesNotContain("Quillfeather", Encoding.Latin1.GetString(output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rewrite_AFieldWithVeryManyDeletedKids_IsPrunedInLinearTime()
    {
        const int Count = 60_000;
        var kids = new StringBuilder();
        for (var n = 0; n < Count; n++)
        {
            kids.Append(CultureInfo.InvariantCulture, $"{n + 6} 0 R ");
        }

        // The last kid stays, so every deleted one asks again whether the whole field is empty.
        var bodies = new List<string> { $"<< /T (parent) /Kids [{kids}5 0 R] /Parent 4 0 R >>", "<< /T (kept) /Parent 4 0 R >>" };
        bodies.AddRange(Enumerable.Repeat($"<< /{PdfSanitizer.RedactedMarkerKey} true /Parent 4 0 R >>", Count));
        var bytes = Plain(string.Empty, "/AcroForm << /Fields [4 0 R] >>", bodies);

        var statistics = await WithinAsync(() =>
        {
            PdfSanitizer.Rewrite(bytes, out var result);
            return result;
        });

        Assert.Equal(Count, statistics.RedactedObjectsDeleted);
        Assert.Equal(0, statistics.FieldsPruned);
    }

    [Fact]
    public async Task PageTree_WithCycles_IsWalkedOnce()
    {
        var bytes = Plain("/Kids [2 0 R 3 0 R]", string.Empty, []);
        var cyclic = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(bytes)
            .Replace("/Kids [3 0 R]", "/Kids [2 0 R]", StringComparison.Ordinal)
            .Replace("/Type /Pages", "/Parent 2 0 R", StringComparison.Ordinal));

        foreach (var file in new[] { bytes, cyclic })
        {
            var reader = PdfFileReader.Open(file);
            await WithinAsync(() => (reader.GetPages(), PdfFileStructure.GetPageRefs(reader), reader.GetInherited(reader.ResolveDictionary(new PdfReference(3, 0))!, "Rotate"), PageTreeScanner.TryScan(file)));
        }
    }

    [Fact]
    public async Task FindFigure_InAParentTreeThatContainsItself_Ends()
    {
        var bytes = Plain(
            "/StructParents 7",
            "/StructTreeRoot 4 0 R",
            [
                "<< /Type /StructTreeRoot /ParentTree 5 0 R /K 6 0 R >>",
                "<< /Kids [5 0 R 5 0 R 5 0 R] >>",
                "<< /S /P /P 6 0 R /K [6 0 R 6 0 R [6 0 R] 6 0 R] >>",
            ]);
        var reader = PdfFileReader.Open(bytes);

        Assert.Null(await WithinAsync(() => PdfFileStructure.FindFigure(reader, 0, 0)));
    }

    // ------------------------------------------------------------------ content that draws itself many times

    [Fact]
    public async Task ImagePlacements_OfFormsNestedToDrawBillionsOfTimes_AreGivenUp()
    {
        var reader = PdfFileReader.Open(NestedForms());
        var own = Assert.IsType<PdfReference>(reader.ResolveDictionary(reader.ResolveDictionary(reader.GetPages()[0]["Resources"])!["XObject"])!["Own"]);

        Assert.Null(await WithinAsync(() => PdfFileStructure.GetImagePlacements(reader, 0)));

        // When it cannot be counted, the image is treated as shared: a copy is changed, never the original.
        Assert.True(await WithinAsync(() => PdfContentDraws.IsShared(reader, own.Number)));
    }

    [Fact]
    public async Task PageContent_ThatRepeatsOneStreamVeryOften_IsGivenUp()
    {
        var data = Encoding.Latin1.GetString(RedactionPdfs.Deflate(new byte[4_000_000]));
        var bytes = Plain($"/Contents [{string.Concat(Enumerable.Repeat("4 0 R ", 50_000))}]", string.Empty, [$"<< /Filter /FlateDecode /Length {data.Length} >>\nstream\n{data}\nendstream"]);
        var reader = PdfFileReader.Open(bytes);

        Assert.Null(await WithinAsync(() => reader.GetPageContent(reader.GetPages()[0])));
    }

    // ------------------------------------------------------------------ data that grows when it is decoded

    [Theory]
    [InlineData("/Predictor 15 /Colors 2000000000 /BitsPerComponent 2000000000 /Columns 2000000000")]
    [InlineData("/Predictor 15 /Columns 1073741823")]
    [InlineData("/Predictor 2 /Columns 2147483647")]
    public async Task Decode_APredictorWithAbsurdRows_StaysSmall(string parameters)
    {
        var parms = (PdfDictionary)new PdfLexer(Encoding.Latin1.GetBytes($"<< {parameters} >>")).ReadObject()!;
        var stream = new PdfStream(new PdfDictionary { ["Filter"] = new PdfName("FlateDecode"), ["DecodeParms"] = parms }, RedactionPdfs.Deflate(new byte[64]));

        // The counter belongs to a thread, so it is read on the one that decodes.
        var allocated = await WithinAsync(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            PdfFilters.Decode(stream);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });

        Assert.True(allocated < 10_000_000, $"{allocated:N0} bytes");
    }

    [Fact]
    public async Task Decode_AVeryLongFilterChain_IsRefused()
    {
        // Stored blocks: every layer costs a pass over 4 MB.
        var data = HostilePdfs.Bomb(new byte[4_000_000], 1);
        var stream = new PdfStream(new PdfDictionary { ["Filter"] = new PdfArray([new PdfName("FlateDecode"), .. Enumerable.Repeat(new PdfName("Crypt"), 2_000_000)]) }, data);

        Assert.Null(await WithinAsync(() => PdfFilters.Decode(stream)));
    }

    [Fact]
    public async Task OpenMetadata_ThatInflatesAThousandfoldTwice_IsNotInflatedToSeeWhatItIs()
    {
        // 12 packets of about 500 KB that become 512 MB each: only the first bytes tell whether a packet is XML.
        var packet = RedactionPdfs.Deflate([.. Encoding.ASCII.GetBytes("<x/>"), .. new byte[500_000_000]]);
        var body = $"<< /Type /Metadata /Filter /FlateDecode /Length {packet.Length} >>\nstream\n{Encoding.Latin1.GetString(packet)}\nendstream";
        var bytes = EncryptedPdfFactory.Encrypt(Plain(string.Empty, string.Empty, Enumerable.Repeat(body, 12)), EncryptionProfile.AesR4OpenMetadata, User, Owner);

        var reader = PdfFileReader.Open(bytes, User);
        var watch = Stopwatch.StartNew();
        await WithinAsync(() => Enumerable.Range(4, 12).Count(n => reader.GetObject(n) is PdfStream));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"reading the packets took {watch.Elapsed}");
    }

    [Fact]
    public async Task RawInspector_AStreamFullOfStreamKeywords_IsSearchedInLinearTime()
    {
        var data = new StringBuilder();
        for (var i = 0; i < 300_000; i++)
        {
            data.Append("stream\nendstream ");
        }

        var bytes = Plain("/Contents 4 0 R", string.Empty, [$"<< /Length {data.Length} >>\nstream\n{data}\nendstream", "(the needle)"]);

        Assert.Equal(1, await WithinAsync(() => PdfRawInspector.CountContained(bytes, ["the needle", "not in the file"])));
    }

    // ------------------------------------------------------------------ cancellation

    [Fact]
    public async Task Work_OnALargeFile_StopsSoonAfterItIsCancelled()
    {
        // About 40 MB of small objects: every step below takes much longer than the time until the token fires.
        var body = "[" + string.Concat(Enumerable.Repeat("(some text) /Name 12.5 ", 4_000)) + "]";
        var bytes = EncryptedPdfFactory.Encrypt(Plain(string.Empty, "/All 4 0 R", [$"[{string.Concat(Enumerable.Range(5, 400).Select(n => $"{n} 0 R "))}]", .. Enumerable.Repeat(body, 400)]), EncryptionProfile.AesR6, User, Owner);
        var steps = new Dictionary<string, Action<CancellationToken>>
        {
            ["rewrite"] = ct => PdfSanitizer.Rewrite(bytes, new PdfSanitizeOptions { Password = User, RedactedText = ["nowhere"], Cancellation = ct }, out _),
            ["plain copy"] = ct => PdfPlainCopy.Create(PdfFileReader.Open(bytes, User, PdfWorkBudget.ForObjects(bytes.Length, ct))),
            ["search"] = ct => PdfRawInspector.CountContained(bytes, ["nowhere to be found"], PdfWorkBudget.ForSearch(bytes.Length, ct)),
        };

        foreach (var (name, step) in steps)
        {
            using var source = new CancellationTokenSource();
            var watch = Stopwatch.StartNew();
            source.CancelAfter(100);
            var error = await WithinAsync(() => Record.Exception(() => step(source.Token)));

            Assert.True(error is OperationCanceledException, $"{name}: {error?.GetType().Name ?? "ran to the end"} after {watch.Elapsed}");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{name} went on for {watch.Elapsed}");
        }
    }

    [Fact]
    public async Task AFileView_ThatWasReadByACancelledOperation_StillServesTheNextOne()
    {
        var handle = await OpenAsync(M3Pdfs.CreateImagePdf(tagged: true), null);
        using var source = new CancellationTokenSource();
        await handle.ReadFileAsync((_, reader) => reader.GetPages().Count, source.Token);
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handle.ReadFileAsync((_, reader) => reader.GetPages().Count, source.Token));
        Assert.True(await handle.ReadFileAsync((_, reader) => reader.ObjectNumbers.Count(n => reader.GetObject(n) is not null), Ct) > 0);
    }

    // ------------------------------------------------------------------ helpers

    private static AnnotationRecord TextBox(string text)
        => new(Guid.NewGuid(), AnnotationKind.FreeText, 0, new RectD(40, 100, 200, 60), ColorRgba.Black, ColorRgba.White, 1, text, null, null, null, null, null, false) { BorderColor = ColorRgba.MarkupRed };

    /// <summary>Runs work on another thread and fails when it does not end in time.</summary>
    private static Task<T> WithinAsync<T>(Func<T> work) => WithinAsync(Task.Run(work));

    private static async Task<T> WithinAsync<T>(Task<T> work)
    {
        await WithinAsync((Task)work);
        return await work;
    }

    private static async Task WithinAsync(Task work)
    {
        if (await Task.WhenAny(work, Task.Delay(s_limit, Ct)) != work)
        {
            Ct.ThrowIfCancellationRequested();
            Assert.Fail($"still running after {s_limit.TotalSeconds:F0} s");
        }

        await work;
    }

    private async Task<PdfiumDocumentHandle> OpenAsync(byte[] bytes, string? password = User)
        => fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(bytes), password));

    private async Task<(RedactionReport Report, byte[] Bytes)> RedactAsync(PdfiumDocumentHandle handle, CancellationToken ct = default)
    {
        var secret = await RedactionTestHelpers.FindAsync(handle, 0, SecretPdfs.Secret);
        var order = Enumerable.Range(0, handle.PageCount).Select(_ => Guid.NewGuid()).ToArray();
        var path = fixture.NewPath("redacted.pdf");
        var report = await new PdfiumRedactionService().RedactToFileAsync(
            handle, [new RedactionRect(Guid.NewGuid(), order[0], secret)], RedactionOptions.Default with { PageOrder = order }, path, ct);
        return (report, await File.ReadAllBytesAsync(path, Ct));
    }
}
