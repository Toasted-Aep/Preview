using System.Text;
using ImageMagick;
using PreviewClone.Metadata.Inspector;
using PreviewClone.Metadata.Writing;
using XmpCore;

namespace PreviewClone.Metadata.Tests;

/// <summary>M3 §5 Alt-Text: XMP <c>Iptc4xmpCore:AltTextAccessibility</c> (+ <c>dc:description</c> only when empty).</summary>
public sealed class M3AltTextTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly MetadataService _service = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("alt.jpg", "Jpeg")]
    [InlineData("alt.tif", "Tiff")]
    [InlineData("alt.png", "Png")]
    public async Task WriteAltTextAsync_WritesAccessibilityPropertyAndMirrorsEmptyDescription_Losslessly(string name, string format)
    {
        var path = TestFixtures.CreateImage(_dir.File(name), Enum.Parse<MagickFormat>(format), withGps: false);
        var pixelsBefore = TestFixtures.DecodePixels(path);

        await _service.WriteAltTextAsync(path, "A red kite above a meadow", Ct);

        var written = MetadataService.ReadSnapshot(path);
        Assert.Equal("A red kite above a meadow", written.XmpAltText);
        Assert.Equal("A red kite above a meadow", written.XmpDescription);
        Assert.Equal("A red kite above a meadow", (await _service.ReadAsync(path, Ct)).AltText);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));

        await _service.WriteAltTextAsync(path, "  ", Ct);
        var cleared = MetadataService.ReadSnapshot(path);
        Assert.Null(cleared.XmpAltText);
        Assert.Null(cleared.XmpDescription);
        Assert.Null(cleared.Metadata.AltText);
        Assert.Equal(pixelsBefore, TestFixtures.DecodePixels(path));
    }

    [Fact]
    public async Task WriteAltTextAsync_ExistingCaption_IsNeverOverwritten()
    {
        var path = TestFixtures.CreateImage(_dir.File("caption.jpg"), MagickFormat.Jpeg, withGps: false, xmpDescription: "Harbour at dusk, photo by Example Studio");

        await _service.WriteAltTextAsync(path, "Boats moored in a calm harbour", Ct);
        var written = MetadataService.ReadSnapshot(path);
        Assert.Equal("Boats moored in a calm harbour", written.XmpAltText);
        Assert.Equal("Harbour at dusk, photo by Example Studio", written.XmpDescription);
        Assert.Equal("Boats moored in a calm harbour", written.Metadata.AltText);

        await _service.WriteAltTextAsync(path, null, Ct);
        var cleared = MetadataService.ReadSnapshot(path);
        Assert.Null(cleared.XmpAltText);
        Assert.Equal("Harbour at dusk, photo by Example Studio", cleared.XmpDescription);
    }

    [Fact]
    public async Task WriteAltTextAsync_DescriptionThatMirroredOldAltText_FollowsTheNewValue()
    {
        var path = TestFixtures.CreateImage(_dir.File("mirror.png"), MagickFormat.Png, withGps: false);
        await _service.WriteAltTextAsync(path, "First wording", Ct);

        await _service.WriteAltTextAsync(path, "Second wording", Ct);

        var snapshot = MetadataService.ReadSnapshot(path);
        Assert.Equal("Second wording", snapshot.XmpAltText);
        Assert.Equal("Second wording", snapshot.XmpDescription);
    }

    [Fact]
    public void Read_LegacyFileWithDescriptionOnly_FallsBackToDescription()
    {
        var path = TestFixtures.CreateImage(_dir.File("legacy.jpg"), MagickFormat.Jpeg, withGps: false, xmpDescription: "Old caption");

        var snapshot = MetadataService.ReadSnapshot(path);

        Assert.Null(snapshot.XmpAltText);
        Assert.Equal("Old caption", snapshot.Metadata.AltText);
    }

    [Fact]
    public void XmpAltText_PacketRoundTrip_UsesLangAltAndMirrorRules()
    {
        var packet = XmpAltText.Apply(null, "Chart of monthly rainfall");
        Assert.NotNull(packet);
        Assert.Contains(XmpAltText.Namespace, Encoding.UTF8.GetString(packet), StringComparison.Ordinal);
        Assert.Equal("Chart of monthly rainfall", XmpAltText.Read(packet));
        var meta = XmpMetaFactory.ParseFromBuffer(packet);
        Assert.Equal("Chart of monthly rainfall", meta.GetLocalizedText(XmpConstants.NsDC, "description", null, "x-default")?.Value);

        Assert.True(XmpAltText.ShouldMirrorDescription(null, null));
        Assert.True(XmpAltText.ShouldMirrorDescription("same", "same"));
        Assert.False(XmpAltText.ShouldMirrorDescription(null, "A caption"));
        Assert.False(XmpAltText.ShouldMirrorDescription("alt", "A caption"));
        Assert.Null(XmpAltText.Apply(null, null));
        Assert.Null(XmpAltText.Read([0x3C, 0x78]));
    }

    [Fact]
    public void XmpEditor_SetAltText_WithoutDescriptionFlag_LeavesDescription()
    {
        var original = Encoding.UTF8.GetBytes(TestFixtures.Xmp([], "Keep me", gps: false));

        var updated = XmpEditor.Apply(original, new SetAltTextEdit("New alt", UpdateDescription: false));

        var meta = XmpMetaFactory.ParseFromBuffer(updated!);
        Assert.Equal("New alt", XmpAltText.Read(meta));
        Assert.Equal("Keep me", meta.GetLocalizedText(XmpConstants.NsDC, "description", null, "x-default")?.Value);
    }

    [Fact]
    public async Task GeneralInspector_Image_ShowsEditableAltTextFromFile()
    {
        var path = TestFixtures.CreateImage(_dir.File("inspect.jpg"), MagickFormat.Jpeg, withGps: false);
        await _service.WriteAltTextAsync(path, "Hand-drawn map", Ct);
        var doc = TestFixtures.CreateImageDocument(path);
        doc.Metadata = await _service.ReadAsync(path, Ct);

        var field = Assert.Single(new GeneralInspectorSectionProvider().Build(doc, null), f => f.Label == GeneralInspectorSectionProvider.AltTextLabel);

        Assert.Equal("Hand-drawn map", field.Value);
        Assert.True(field.IsEditable);
        Assert.Equal(GeneralInspectorSectionProvider.AccessibilityGroup, field.Group);
    }
}
