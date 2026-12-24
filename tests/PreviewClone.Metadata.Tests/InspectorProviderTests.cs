using ImageMagick;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Metadata.Inspector;

namespace PreviewClone.Metadata.Tests;

public sealed class InspectorProviderTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void General_Image_ReportsDimensionsResolutionDepthAndAlpha()
    {
        var doc = TestFixtures.CreateImageDocument(null, 600, 300, 300);
        doc.GetPayload<ImageDocState>().SourceHasAlpha = true;

        var fields = new GeneralInspectorSectionProvider().Build(doc, null);

        Assert.Equal("Untitled", Value(fields, "Name"));
        Assert.Equal("JPEG image", Value(fields, "Kind"));
        Assert.Equal("Not saved", Value(fields, "Size"));
        Assert.Equal("600 × 300 pixels", Value(fields, "Dimensions"));
        Assert.Equal("300 dpi", Value(fields, "Resolution"));
        Assert.Equal("2 × 1 in", Value(fields, "Print Size"));
        Assert.Equal("8 bits per channel", Value(fields, "Depth"));
        Assert.Equal("Yes", Value(fields, "Alpha Channel"));
        Assert.All(fields, f => Assert.False(f.IsEditable));
    }

    [Fact]
    public void General_Pdf_ReportsPagesPageSizeAndDocumentInfo()
    {
        var doc = TestFixtures.CreatePdfDocument(3);
        doc.Metadata.Entries.Add(new MetadataEntry(MetadataNamespace.Pdf, "Pdf.Title", "Title", "Annual Report", false));

        var fields = new GeneralInspectorSectionProvider().Build(doc, null);

        Assert.Equal("PDF document", Value(fields, "Kind"));
        Assert.Equal("3", Value(fields, "Pages"));
        Assert.Equal("612 × 792 pt (8.5 × 11 in)", Value(fields, "Page Size"));
        Assert.Equal("Annual Report", Value(fields, "Title"));
        Assert.Equal("None", Value(fields, "Security"));
    }

    [Fact]
    public async Task MoreInfo_Image_GroupsEntriesAndOffersRemoveLocationForWritableFiles()
    {
        var path = TestFixtures.CreateImage(_dir.File("geo.jpg"), MagickFormat.Jpeg, iptcKeywords: ["k"]);
        var doc = TestFixtures.CreateImageDocument(path);
        var metadata = await new MetadataService().ReadAsync(path, TestContext.Current.CancellationToken);
        doc.Metadata = metadata;
        var provider = new MoreInfoInspectorSectionProvider();

        var fields = provider.Build(doc, null);

        Assert.Contains(fields, f => f.Group == MoreInfoInspectorSectionProvider.TiffGroup && f.Label == "Make");
        Assert.Contains(fields, f => f.Group == MoreInfoInspectorSectionProvider.IptcGroup);
        Assert.Equal("37° 46′ 29.64″ N", fields.Single(f => f.Label == "Latitude").Value);
        Assert.Equal("122° 25′ 9.84″ W", fields.Single(f => f.Label == "Longitude").Value);
        var remove = fields.Single(f => f.Label == MoreInfoInspectorSectionProvider.RemoveLocationLabel);
        Assert.True(remove.IsEditable);
        Assert.Equal(MoreInfoInspectorSectionProvider.GpsGroup, remove.Group);

        doc.PersistenceMode = PersistenceMode.ReadOnly;
        Assert.False(provider.Build(doc, null).Single(f => f.Label == MoreInfoInspectorSectionProvider.RemoveLocationLabel).IsEditable);
    }

    [Fact]
    public void MoreInfo_Pdf_ReportsSecurityAndPermissions()
    {
        var security = new PdfSecurityInfo(true, true, true, PdfPermissions.Print | PdfPermissions.Copy, "AES-256");
        var doc = TestFixtures.CreatePdfDocument(1, security);

        var fields = new MoreInfoInspectorSectionProvider().Build(doc, null);
        var securityFields = fields.Where(f => f.Group == MoreInfoInspectorSectionProvider.SecurityGroup).ToDictionary(f => f.Label, f => f.Value);

        Assert.Equal("Yes", securityFields["Encrypted"]);
        Assert.Equal("AES-256", securityFields["Encryption Method"]);
        Assert.Equal("Yes", securityFields["Requires Password to Open"]);
        Assert.Equal("Allowed", securityFields["Printing"]);
        Assert.Equal("Allowed", securityFields["Content Copying"]);
        Assert.Equal("Not Allowed", securityFields["Document Changes"]);
        Assert.Equal("Not Allowed", securityFields["Commenting"]);
    }

    [Fact]
    public void Keywords_ListsKeywordsAndAltTextWithEditability()
    {
        var path = TestFixtures.CreateImage(_dir.File("kw.jpg"), MagickFormat.Jpeg, withGps: false);
        var doc = TestFixtures.CreateImageDocument(path);
        doc.Metadata.Keywords.Add("cat");
        doc.Metadata.Keywords.Add("Cat");
        doc.Metadata.Keywords.Add("garden");
        doc.Metadata.AltText = "A cat in a garden";
        var provider = new KeywordsInspectorSectionProvider(new WindowsSearchKeywordService());

        var fields = provider.Build(doc, null);

        var keywords = fields.Where(f => f.Group == KeywordsInspectorSectionProvider.KeywordsGroup).ToArray();
        Assert.Equal(["cat", "garden"], keywords.Select(f => f.Value));
        Assert.All(keywords, f => Assert.True(f.IsEditable));
        Assert.Equal("A cat in a garden", fields.Single(f => f.Label == KeywordsInspectorSectionProvider.AltTextLabel).Value);
        Assert.Equal("Keywords are saved to Windows Search tags", fields.Single(f => f.Group == KeywordsInspectorSectionProvider.SearchGroup).Value);

        var pdf = TestFixtures.CreatePdfDocument();
        pdf.Metadata.Keywords.Add("finance");
        Assert.All(provider.Build(pdf, null).Where(f => f.Group == KeywordsInspectorSectionProvider.KeywordsGroup), f => Assert.False(f.IsEditable));
    }

    [Fact]
    public void Annotations_ListsOverlayRecordsInReadingOrderGroupedByPage()
    {
        var doc = TestFixtures.CreatePdfDocument(2);
        var overlay = (InMemoryOverlaySceneGraph)doc.Overlay;
        overlay.Add(Record(AnnotationKind.Note, 1, new RectD(10, 700, 20, 20), "second page"));
        overlay.Add(Record(AnnotationKind.Highlight, 0, new RectD(50, 100, 100, 12), "low on page"));
        overlay.Add(Record(AnnotationKind.Square, 0, new RectD(50, 600, 100, 50), null));

        var provider = new AnnotationsInspectorSectionProvider();
        var fields = provider.Build(doc, null);
        var ordered = AnnotationsInspectorSectionProvider.GetOrderedRecords(doc);

        Assert.Equal(["Rectangle", "Highlight", "Note"], fields.Select(f => f.Label));
        Assert.Equal(["Page 1", "Page 1", "Page 2"], fields.Select(f => f.Group));
        Assert.Equal("low on page", fields[1].Value);
        Assert.Equal("Tester", fields[0].Value);
        Assert.Equal([AnnotationKind.Square, AnnotationKind.Highlight, AnnotationKind.Note], ordered.Select(r => r.Kind));
        Assert.All(fields, f => Assert.True(f.IsEditable));
    }

    [Fact]
    public void Crop_Image_ReportsSelectionInEveryUnit()
    {
        var doc = TestFixtures.CreateImageDocument(null, 600, 300, 300);
        doc.GetPayload<ImageDocState>().ActiveSelection = new RectSelection(new RectD(30, 60, 300, 150));
        var provider = new CropInspectorSectionProvider();

        var fields = provider.Build(doc, null);

        Assert.Equal("300 px", Field(fields, "px", "Width"));
        Assert.Equal("30 px", Field(fields, "px", "Left"));
        Assert.Equal("1 in", Field(fields, "in", "Width"));
        Assert.Equal("0.5 in", Field(fields, "in", "Height"));
        Assert.Equal("2.54 cm", Field(fields, "cm", "Width"));
        Assert.Equal("25.4 mm", Field(fields, "mm", "Width"));
        Assert.Equal("72 pt", Field(fields, "pt", "Width"));
        Assert.Equal("Rectangle 300 × 150 pixels", fields.Single(f => f.Group == CropInspectorSectionProvider.SelectionGroup).Value);
    }

    [Fact]
    public void Crop_Pdf_ReportsCurrentPageCropBox()
    {
        var doc = TestFixtures.CreatePdfDocument(2);
        var pdf = doc.GetPayload<PdfDocState>();
        pdf.CropBoxes[pdf.PageOrder[1].Id] = new RectD(72, 72, 144, 288);
        doc.ViewState.ActiveIndex = 1;
        var provider = new CropInspectorSectionProvider();

        var values = provider.GetTelemetry(doc, null, LengthUnit.Inches);

        Assert.NotNull(values);
        Assert.Equal(1, values!.Value.Left, 6);
        Assert.Equal(2, values.Value.Width, 6);
        Assert.Equal(4, values.Value.Height, 6);
        Assert.Equal("Crop box", provider.Build(doc, null).Single(f => f.Group == CropInspectorSectionProvider.SelectionGroup).Value);
    }

    [Fact]
    public void InspectorService_ReturnsApplicableTabsInSpecOrder()
    {
        IInspectorSectionProvider[] providers =
        [
            new CropInspectorSectionProvider(), new AnnotationsInspectorSectionProvider(), new GeneralInspectorSectionProvider(),
            new KeywordsInspectorSectionProvider(), new MoreInfoInspectorSectionProvider(),
        ];
        var service = new InspectorService(providers);
        var scene = new PreviewDocument(new Scene3DState());

        Assert.Equal(
            [InspectorTab.General, InspectorTab.MoreInfo, InspectorTab.Keywords, InspectorTab.Annotations, InspectorTab.Crop],
            service.GetTabs(TestFixtures.CreateImageDocument(null)));
        Assert.Equal(
            [InspectorTab.General, InspectorTab.MoreInfo, InspectorTab.Keywords, InspectorTab.Annotations, InspectorTab.Crop],
            service.GetTabs(TestFixtures.CreatePdfDocument()));
        Assert.Equal([InspectorTab.General], service.GetTabs(scene));
        Assert.Empty(service.Build(scene, InspectorTab.Crop));
        Assert.NotEmpty(service.Build(scene, InspectorTab.General));
    }

    private static AnnotationRecord Record(AnnotationKind kind, int page, RectD bounds, string? contents)
        => new(Guid.NewGuid(), kind, page, bounds, ColorRgba.MarkupRed, null, 1, contents, "Tester", null, null, null, null, false);

    private static string? Value(IReadOnlyList<InspectorField> fields, string label) => fields.Single(f => f.Label == label && f.Group is null).Value;

    private static string? Field(IReadOnlyList<InspectorField> fields, string group, string label) => fields.Single(f => f.Group == group && f.Label == label).Value;
}
