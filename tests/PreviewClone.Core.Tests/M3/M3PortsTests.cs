using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Core.Tests.M3;

public sealed class M3PortsTests
{
    private static CancellationToken Ct => TestSupport.Ct;

    [Fact]
    public async Task NullVisionService_ReportsUnavailableAndAnalysisMembersThrowNotSupported()
    {
        IVisionService vision = NullVisionService.Instance;
        EventHandler<VisionReadinessChangedEventArgs> handler = (_, _) => { };
        vision.ReadinessChanged += handler;
        vision.ReadinessChanged -= handler;
        var frame = ImageFrameBuffer.Create(4, 4, PixelFormatKind.Bgra8Premultiplied);

        var readiness = await vision.GetReadinessAsync(VisionCapability.TextSummarization, Ct);

        Assert.Equal(VisionTier.Unavailable, readiness.Tier);
        await Assert.ThrowsAsync<NotSupportedException>(() => vision.RecognizeTextAsync(frame, OcrOptions.Default, Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => vision.ExtractForegroundAsync(frame, ForegroundOptions.Default, Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => vision.ExtractObjectAsync(frame, ObjectPrompt.FromPoint(new PointD(1, 1)), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => vision.DescribeImageAsync(frame, Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => vision.DetectFormFieldsAsync(frame, new FormDetectOptions(150, 150), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => vision.SummarizeAsync("text", Ct));
    }

    [Fact]
    public void FormFieldValue_KnowsWhichFieldKindsItAppliesTo()
    {
        Assert.True(FormFieldValue.FromText("x").AppliesTo(PdfFormFieldKind.TextField));
        Assert.True(FormFieldValue.FromChecked(true).AppliesTo(PdfFormFieldKind.RadioButton));
        Assert.True(FormFieldValue.FromSelection(["a", "b"]).AppliesTo(PdfFormFieldKind.ListBox));
        Assert.False(FormFieldValue.FromSelection(["a", "b"]).AppliesTo(PdfFormFieldKind.ComboBox));
        Assert.False(FormFieldValue.FromText("x").AppliesTo(PdfFormFieldKind.Signature));
        Assert.True(FormFieldValue.FromText("Choice2").AppliesTo(PdfFormFieldKind.RadioButton));
        Assert.False(FormFieldValue.FromText("x").AppliesTo(PdfFormFieldKind.CheckBox));
        Assert.Equal(true, FormFieldValue.FromField(Field(PdfFormFieldKind.CheckBox) with { IsChecked = true }).IsChecked);
        Assert.Equal(string.Empty, FormFieldValue.FromText(null).Text);
    }

    [Fact]
    public void IntegrationContracts_HaveSafeDefaults()
    {
        var profile = new PersonalInfoProfile { Custom = null! };
        Assert.Empty(profile.Custom);
        Assert.True(profile.IsEmpty);
        Assert.Equal(0, new PreviewClone.Core.Abstractions.Rendering.GpuAdapterInfo("WARP", 0, true, "12_1").Luid);
        var options = new FormDetectOptions(150, 150) { TextLines = [], ExistingWidgets = [new RectD(1, 2, 3, 4)] };
        Assert.Single(options.ExistingWidgets!);
        Assert.Null(new FormDetectOptions(150, 150).TextLines);
    }

    [Fact]
    public async Task FormFieldValueCommand_UndoRestoresThePreviousValueAndTypingMerges()
    {
        var service = new FakeFormFieldService("old");
        var handle = new FakeHandle();
        var clock = new ManualTimeProvider();
        var field = Field(PdfFormFieldKind.TextField);
        var first = new FormFieldValueCommand(service, handle, field, FormFieldValue.FromText("A"), clock);
        var second = new FormFieldValueCommand(service, handle, field, FormFieldValue.FromText("AB"), clock);

        await first.ExecuteAsync(Ct);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await second.ExecuteAsync(Ct);
        Assert.True(first.TryMergeWith(second));
        await first.UndoAsync(Ct);

        Assert.Equal("old", service.Current);
        Assert.Equal("AB", first.Value.Text);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False(first.TryMergeWith(new FormFieldValueCommand(service, handle, field, FormFieldValue.FromText("ABC"), clock)));
        Assert.Throws<ArgumentException>(() => new FormFieldValueCommand(service, handle, field, FormFieldValue.FromChecked(true)));
    }

    [Fact]
    public async Task VersionStore_DefaultPruneOverloadPassesNoProtectedVersions()
    {
        var store = new FakeVersionStore();

        await ((IVersionStore)store).PruneAsync(RetentionPolicy.Default, Ct);

        Assert.NotNull(store.LastProtected);
        Assert.Empty(store.LastProtected);
    }

    [Fact]
    public async Task NullVersionTracker_IsANoOp()
    {
        IVersionTracker tracker = NullVersionTracker.Instance;
        var doc = new PreviewDocument(new PdfDocState(), @"C:\docs\a.pdf");

        await tracker.OnDocumentOpenedAsync(doc, Ct);
        await tracker.OnBeforeSaveAsync(doc, @"C:\docs\a.pdf", VersionReasons.AutoSave, Ct);
        await tracker.OnAfterSaveAsync(doc, @"C:\docs\a.pdf", Ct);
        await tracker.OnBeforeRestoreAsync(doc, Ct);
        tracker.OnDocumentClosed(doc);

        Assert.Empty(tracker.GetProtectedVersions());
    }

    [Fact]
    public void AutoSaveEligibility_BlocksStagedRedactionsReadOnlyAndUnsavedDocuments()
    {
        var pdf = new PdfDocState();
        var doc = new PreviewDocument(pdf, @"C:\docs\a.pdf");
        Assert.Equal(AutoSaveBlockReason.None, AutoSaveEligibility.Evaluate(doc));
        Assert.False(AutoSaveEligibility.ShouldFlush(doc)); // not dirty

        pdf.StagedRedactions.Add(new RedactionRect(Guid.NewGuid(), Guid.NewGuid(), new RectD(0, 0, 10, 10)));
        Assert.Equal(AutoSaveBlockReason.StagedRedactions, AutoSaveEligibility.Evaluate(doc));

        Assert.Equal(AutoSaveBlockReason.NoFile, AutoSaveEligibility.Evaluate(new PreviewDocument(new ImageDocState())));
        var readOnly = new PreviewDocument(new ImageDocState(), @"C:\a.png") { PersistenceMode = PersistenceMode.ReadOnly };
        Assert.Equal(AutoSaveBlockReason.ReadOnly, AutoSaveEligibility.Evaluate(readOnly));
        Assert.Equal(AutoSaveBlockReason.UnsupportedKind, AutoSaveEligibility.Evaluate(new PreviewDocument(new Scene3DState { SourceFormat = Format3D.Ply }, @"C:\a.ply")));
    }

    private static PdfFormFieldInfo Field(PdfFormFieldKind kind) => new("person.name", kind, 0, new RectD(10, 10, 100, 20), null, false, false, null, null);

    private sealed class FakeFormFieldService(string initial) : IFormFieldService
    {
        public string? Current { get; private set; } = initial;

        public Task<IReadOnlyList<PdfFormFieldInfo>> GetFieldsAsync(IPdfDocumentHandle handle, int? pageIndex = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PdfFormFieldInfo>>([]);

        public Task<FormFieldValue> SetValueAsync(IPdfDocumentHandle handle, PdfFormFieldInfo field, FormFieldValue value, CancellationToken ct = default)
        {
            var previous = FormFieldValue.FromText(Current);
            Current = value.Text;
            return Task.FromResult(previous);
        }
    }

    private sealed class FakeVersionStore : IVersionStore
    {
        public IReadOnlyCollection<VersionId>? LastProtected { get; private set; }

        public Task<PruneReport> PruneAsync(RetentionPolicy policy, IReadOnlyCollection<VersionId> protectedVersions, CancellationToken ct = default)
        {
            LastProtected = protectedVersions;
            return Task.FromResult(PruneReport.Empty);
        }

        public Task<VersionId> SnapshotAsync(string path, string reason, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<VersionInfo>> ListAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task RestoreAsync(VersionId id, string targetPath, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<VersionInfo?> SnapshotAsync(VersionSnapshotRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<VersionInfo?> GetAsync(VersionId id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(VersionId id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task DeleteAsync(VersionId id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> DeleteAllAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<VersionStoreStats> StatsAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<VersionInfo>> ListByIdentityAsync(FileIdentity identity, CancellationToken ct = default) => throw new NotSupportedException();

        public Task MarkAsync(VersionId id, VersionMark mark, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeHandle : IPdfDocumentHandle
    {
        public int PageCount => 1;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PdfPageGeometry> GetPageGeometryAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string?> GetPageLabelAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ImageFrameBuffer> RenderAsync(PdfRenderRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfSearchHit>> SearchAsync(string query, PdfSearchOptions options, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfOutlineNode>> GetOutlineAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfLinkInfo>> GetLinksAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfFormFieldInfo>> GetFormFieldsAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<PdfSecurityInfo> GetSecurityAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> GetTextCharIndexAtAsync(int pageIndex, PointD point, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RectD>> GetTextRectsAsync(int pageIndex, int start, int count, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
