using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.M3;

public sealed class M3DtoValidationTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void VectorSignature_RequiresInkAndANameAndTracksModification()
    {
        var stroke = new SignatureStroke([new StrokePoint(0, 0), new StrokePoint(1, 1)]);
        Assert.Throws<ArgumentException>(() => new VectorSignature(Guid.NewGuid(), "x", Created, [], [], new RectD(0, 0, 1, 1), 0.75, SignatureSource.Drawn));
        Assert.Throws<ArgumentException>(() => new VectorSignature(Guid.NewGuid(), " ", Created, [stroke], [], new RectD(0, 0, 1, 1), 0.75, SignatureSource.Drawn));
        Assert.Throws<ArgumentException>(() => new SignatureStroke([new StrokePoint(0, 0, 1.5)]));

        var signature = new VectorSignature(Guid.NewGuid(), "Mine", Created, [stroke], [], new RectD(0, 0, 2, 1), 0.75, SignatureSource.Drawn);
        Assert.Equal(Created, signature.ModifiedAt);
        Assert.Equal(VectorSignature.DefaultStrokeWidth, signature.StrokeWidth);

        var renamed = signature.Rename("Initials", Created.AddDays(1));
        Assert.Equal(("Initials", Created.AddDays(1)), (renamed.Name, renamed.ModifiedAt));
        Assert.Throws<ArgumentOutOfRangeException>(() => signature with { StrokeWidth = 0 });
    }

    [Fact]
    public void VirtualFormField_ValidatesCombsAndMapsDetections()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VirtualFormField(Guid.NewGuid(), 0, new RectD(0, 0, 10, 10), DetectedFormFieldKind.Comb, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VirtualFormField(Guid.NewGuid(), 0, new RectD(0, 0, 10, 10), DetectedFormFieldKind.Text, 3));

        var comb = new VirtualFormField(Guid.NewGuid(), 1, new RectD(0, 0, 40, 10), DetectedFormFieldKind.Comb, 4);
        Assert.Equal([0.0, 10, 20, 30], comb.GetCombCells().Select(c => c.X));

        var detected = new DetectedFormField(DetectedFormFieldKind.Text, new RectD(100, 200, 300, 20), 0, "Name", 0.9);
        var field = VirtualFormField.FromDetected(detected, 2, Matrix2D.CreateScale(0.5));
        TestSupport.Near(new RectD(50, 100, 150, 10), field.Bounds);
        Assert.Equal(("Name", 0.9, VirtualFormFieldOrigin.Detected), (field.Label, field.Confidence, field.Origin));
    }

    [Fact]
    public void VisionDtos_ValidateTheirRanges()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DetectedFormField(DetectedFormFieldKind.Checkbox, new RectD(0, 0, 5, 5), 0, null, 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FormDetectOptions(0, 150));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OcrOptions(MinConfidence: 2));
        Assert.Null(new OcrOptions("  ").LanguageTag);
        Assert.Throws<ArgumentException>(() => new OcrWord(string.Empty, QuadD.FromRect(new RectD(0, 0, 1, 1))));
        Assert.Throws<ArgumentException>(() => new ObjectPrompt([]));
        Assert.Empty(new ObjectPrompt([], new RectD(0, 0, 5, 5)).Points);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextLayer(0, CoordinateSpaceKind.SceneWorldMeters, [], TextLayerSource.Ocr, null, VisionTier.CpuFallback));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VisionReadiness(VisionCapability.TextRecognition, VisionTier.Unavailable, false, null) { DownloadSizeBytes = -1 });

        var readiness = new VisionReadiness(VisionCapability.ForegroundExtraction, VisionTier.CpuFallback, true, "lower quality")
        {
            RequiresDownload = true, DownloadSizeBytes = 42_000_000, ModelId = "cutout", Licence = "MIT",
        };
        Assert.Equal((true, 42_000_000L, "cutout", "MIT"), (readiness.RequiresDownload, readiness.DownloadSizeBytes, readiness.ModelId, readiness.Licence));
    }

    [Fact]
    public void OcrResult_FilterByConfidenceRebuildsLines()
    {
        var words = new[] { new OcrWord("good", QuadD.FromRect(new RectD(0, 0, 10, 5)), 0.9), new OcrWord("bad", QuadD.FromRect(new RectD(10, 0, 10, 5)), 0.2) };
        var result = new OcrResult([OcrLine.FromWords(words), OcrLine.FromWords([words[1]])], "en", VisionTier.DirectMlFallback);

        var filtered = result.FilterByConfidence(0.5);

        Assert.Equal("good", filtered.Text);
        Assert.Equal(1, filtered.WordCount);
        Assert.Equal("good bad\nbad", result.Text);
        Assert.True(OcrResult.Empty(VisionTier.CpuFallback).IsEmpty);
    }

    [Fact]
    public void AlphaMask_ValidatesSizeAndMeasuresCoverage()
    {
        Assert.Throws<ArgumentException>(() => new AlphaMask(2, 2, new byte[3], VisionTier.CpuFallback));

        var mask = new AlphaMask(4, 2, [0, 255, 255, 0, 0, 200, 0, 0], VisionTier.CpuFallback);
        TestSupport.Near(3 / 8.0, mask.Coverage, 1e-12);
        Assert.Equal(new PixelRect(1, 0, 2, 2), mask.GetBounds());
        Assert.Null(AlphaMask.Filled(3, 3, 0).GetBounds());
        TestSupport.Near(0.75, mask.IntersectionOverUnion(new AlphaMask(4, 2, [0, 255, 255, 0, 0, 255, 255, 0], VisionTier.NpuNative)), 1e-12);
        Assert.Equal(255, mask[1, 0]);
        Assert.Equal(0, mask[9, 9]);

        var selection = mask.ToSelection();
        Assert.Equal(SelectionKind.Subject, selection.Tool);
        Assert.NotSame(mask.Alpha, selection.Alpha);
    }

    [Fact]
    public void ModelDescriptor_EnforcesPermissiveLicencesAndIntegrityFields()
    {
        var spec = ModelInputSpec.ImageNet(320, 320);
        var sha = new string('A', 64);
        var model = new ModelDescriptor("u2netp-lite", "Cutout", VisionCapability.ForegroundExtraction, "Apache-2.0", new Uri("https://models.example/u2netp.onnx"), 4_500_000, sha, spec);

        Assert.Equal(new string('a', 64), model.Sha256);
        Assert.True(ModelDescriptor.IsPermissiveLicence("mit"));
        Assert.Throws<ArgumentException>(() => new ModelDescriptor("x", "X", VisionCapability.ForegroundExtraction, "CC-BY-NC-4.0", model.Uri, 1, sha, spec));
        Assert.Throws<ArgumentException>(() => new ModelDescriptor("x", "X", VisionCapability.ForegroundExtraction, "MIT", new Uri("http://models.example/x.onnx"), 1, sha, spec));
        Assert.Throws<ArgumentException>(() => new ModelDescriptor("../x", "X", VisionCapability.ForegroundExtraction, "MIT", model.Uri, 1, sha, spec));
        Assert.Throws<ArgumentException>(() => new ModelDescriptor("x", "X", VisionCapability.ForegroundExtraction, "MIT", model.Uri, 1, "abc", spec));
        Assert.NotNull(new ModelDescriptor("x", "X", VisionCapability.ForegroundExtraction, "MIT", new Uri("http://127.0.0.1:5000/x.onnx"), 1, sha, spec));
        Assert.Throws<ArgumentException>(() => new ModelInputSpec(8, 8, [0f, 0f, 0f], [1f, 0f, 1f]));
    }

    [Fact]
    public void PersonalInfoProfile_ComposesNamesAndRawValues()
    {
        var profile = new PersonalInfoProfile
        {
            GivenName = " Alex ", MiddleName = "J.", FamilyName = "Sample", DateOfBirth = new DateOnly(1990, 3, 7),
            Custom = new Dictionary<string, string> { ["Badge"] = "B-7" },
        };

        Assert.Equal("Alex J. Sample", profile.FullName);
        Assert.Equal("1990-03-07", profile.GetRawValue(PersonalInfoKeys.DateOfBirth));
        Assert.Equal("B-7", profile.GetRawValue("custom:Badge"));
        Assert.Null(profile.GetRawValue(PersonalInfoKeys.Email));
        Assert.True(PersonalInfoProfile.Empty.IsEmpty);
        Assert.False(profile.IsEmpty);
    }

    [Fact]
    public void FileIdentity_FromPathIsDeterministicAndFlagged()
    {
        var a = FileIdentity.FromPath(@"C:\Docs\Report.pdf");

        Assert.True(a.IsPathKeyed);
        Assert.Equal(0UL, a.VolumeSerialNumber);
        Assert.Equal(a, FileIdentity.FromPath("c:/docs/report.pdf"));
        Assert.NotEqual(a, FileIdentity.FromPath(@"C:\Docs\Other.pdf"));
        Assert.False(new FileIdentity(1, 2).IsPathKeyed);
    }

    [Fact]
    public void AnnotationAndFormDtos_HaveBackwardCompatibleDefaults()
    {
        var record = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Stamp, 0, new RectD(0, 0, 10, 10), new ColorRgba(0, 0, 0, 255), null, 1, null, null, null, null, null, null, false);
        Assert.True(record.HasBorder);
        Assert.Equal(0, record.CombCells);
        Assert.False(record.IsSignatureStamp);
        Assert.True((record with { PrivateMarker = AnnotationPrivateMarkers.Signature }).IsSignatureStamp);
        Assert.Throws<ArgumentOutOfRangeException>(() => record with { CombCells = -1 });
        Assert.Throws<ArgumentException>(() => new AnnotationVectorAppearance([], new ColorRgba(0, 0, 0, 255)));

        var field = new PdfFormFieldInfo("sig", PdfFormFieldKind.Signature, 0, new RectD(0, 0, 1, 1), null, false, false, null, null);
        Assert.Equal(-1, field.WidgetIndex);
        Assert.False(field.IsEditable);
        Assert.True((field with { Kind = PdfFormFieldKind.TextField, Flags = PdfFormFieldFlags.Comb, MaxLength = 6 }).IsEditable);
        Assert.Null(PdfSaveOptions.Default.InvisibleText);
    }

    [Fact]
    public void VersionSnapshotRequestAndPruneReport_Validate()
    {
        Assert.Throws<ArgumentException>(() => new VersionSnapshotRequest(" ", VersionReasons.Opened));
        Assert.Equal(VersionMark.LastOpened, new VersionSnapshotRequest(@"C:\a.pdf", VersionReasons.Opened, VersionMark.LastOpened, SkipIfUnchanged: true).Mark);
        Assert.Equal(0, PruneReport.Empty.VersionsRemoved);
        var info = new VersionInfo(new VersionId(1), @"C:\a.pdf", Created, VersionReasons.Saved, 10, "h") { Mark = VersionMark.LastSaved, StoredBytes = 4, DocumentKind = DocumentKind.Pdf };
        Assert.Equal((VersionMark.LastSaved, 4L, DocumentKind.Pdf), (info.Mark, info.StoredBytes, info.DocumentKind));
    }
}
