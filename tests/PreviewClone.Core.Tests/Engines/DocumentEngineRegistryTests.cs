using System.Text;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Documents;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Engines;

public sealed class DocumentEngineRegistryTests
{
    private static readonly byte[] PdfHeader = Encoding.ASCII.GetBytes("%PDF-1.7\n");
    private static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly FakeEngine PdfEngine = new(DocumentKind.Pdf, ["pdf"], PdfHeader);
    private static readonly FakeEngine ImageEngine = new(DocumentKind.Image, [".png", ".JPG", "jpeg"], PngHeader);

    private static DocumentEngineRegistry Registry(params IDocumentEngine[] engines) => new(engines);

    [Theory]
    [InlineData(@"C:\docs\report.pdf", DocumentKind.Pdf)]
    [InlineData(@"C:\docs\REPORT.PDF", DocumentKind.Pdf)]
    [InlineData(@"C:\pictures\photo.jpg", DocumentKind.Image)]
    [InlineData(@"C:\pictures\photo.JPEG", DocumentKind.Image)]
    public void Resolve_ByClaimedExtension(string path, DocumentKind expected)
    {
        var header = expected == DocumentKind.Pdf ? PdfHeader : PngHeader;
        var engine = Registry(PdfEngine, ImageEngine).Resolve(path, header);

        Assert.NotNull(engine);
        Assert.Equal(expected, engine.Kind);
    }

    [Fact]
    public void Resolve_UnknownExtension_FallsBackToHeaderSniffing()
    {
        var registry = Registry(PdfEngine, ImageEngine);

        Assert.Same(ImageEngine, registry.Resolve(@"C:\downloads\attachment.dat", PngHeader));
        Assert.Same(PdfEngine, registry.Resolve(@"C:\downloads\no-extension", PdfHeader));
    }

    [Fact]
    public void Resolve_MislabelledFile_IsRoutedByContent()
    {
        // A PDF saved with a .png extension: the image engine claims the extension but rejects the header.
        var engine = Registry(PdfEngine, ImageEngine).Resolve(@"C:\docs\scan.png", PdfHeader);

        Assert.Same(PdfEngine, engine);
    }

    [Fact]
    public void Resolve_ClaimingEngineWinsOverSniffingEngine()
    {
        var greedy = new FakeEngine(DocumentKind.Image, [".heic"], [], acceptsAnything: true);
        var specific = new FakeEngine(DocumentKind.Pdf, [".pdf"], PdfHeader);

        Assert.Same(specific, Registry(greedy, specific).Resolve("file.pdf", PdfHeader));
        Assert.Same(greedy, Registry(greedy, specific).Resolve("file.unknown", PdfHeader));
    }

    [Fact]
    public void Resolve_RegistrationOrderBreaksTies()
    {
        var first = new FakeEngine(DocumentKind.Image, [".tif"], [], acceptsAnything: true);
        var second = new FakeEngine(DocumentKind.Image, [".tif"], [], acceptsAnything: true);

        Assert.Same(first, Registry(first, second).Resolve("a.tif", []));
        Assert.Same(second, Registry(second, first).Resolve("a.tif", []));
    }

    [Fact]
    public void Resolve_NothingMatches_ReturnsNull()
    {
        var registry = Registry(PdfEngine, ImageEngine);

        Assert.Null(registry.Resolve(@"C:\a\notes.txt", Encoding.ASCII.GetBytes("hello")));
        Assert.Null(Registry().Resolve("a.pdf", PdfHeader));
        Assert.Throws<ArgumentNullException>(() => registry.Resolve(null!, []));
    }

    [Fact]
    public void Resolve_PassesNormalizedExtensionToEngine()
    {
        var engine = new FakeEngine(DocumentKind.Image, ["png"], PngHeader);

        Registry(engine).Resolve(@"C:\X\Photo.PNG", PngHeader);

        Assert.Equal(".png", engine.LastExtension);
    }

    [Theory]
    [InlineData("PNG", ".png")]
    [InlineData(".Jpg", ".jpg")]
    [InlineData("  tif ", ".tif")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeExtension_LowercasesAndAddsDot(string? input, string expected)
    {
        Assert.Equal(expected, DocumentEngineRegistry.NormalizeExtension(input));
    }

    [Fact]
    public void ExtensionQueries_UseNormalizedClaims()
    {
        var registry = Registry(PdfEngine, ImageEngine);

        Assert.True(registry.IsSupportedExtension("JPG"));
        Assert.True(registry.IsSupportedExtension(".pdf"));
        Assert.False(registry.IsSupportedExtension(".txt"));
        Assert.False(registry.IsSupportedExtension(""));
        Assert.Equal([".jpeg", ".jpg", ".pdf", ".png"], registry.AllExtensions);
    }

    [Fact]
    public void GetEngine_ByKind()
    {
        var registry = Registry(PdfEngine, ImageEngine);

        Assert.Same(ImageEngine, registry.GetEngine(DocumentKind.Image));
        Assert.Null(registry.GetEngine(DocumentKind.Scene3D));
        Assert.Equal([PdfEngine, ImageEngine], registry.Engines);
    }

    [Fact]
    public async Task ResolveFileAsync_SniffsTheFileHeader()
    {
        var directory = Path.Combine(Path.GetTempPath(), "PreviewClone.Core.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "renamed.bin");
            await File.WriteAllBytesAsync(path, [.. PdfHeader, .. new byte[200]], Ct);
            var tiny = Path.Combine(directory, "tiny.bin");
            await File.WriteAllBytesAsync(tiny, PngHeader, Ct);

            var registry = Registry(PdfEngine, ImageEngine);

            Assert.Same(PdfEngine, await registry.ResolveFileAsync(path, Ct));
            Assert.Same(ImageEngine, await registry.ResolveFileAsync(tiny, Ct));
            await Assert.ThrowsAsync<FileNotFoundException>(() => registry.ResolveFileAsync(Path.Combine(directory, "missing.pdf"), Ct));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Constructor_RejectsNullEngines()
    {
        Assert.Throws<ArgumentNullException>(() => new DocumentEngineRegistry(null!));
        Assert.Throws<ArgumentException>(() => new DocumentEngineRegistry([PdfEngine, null!]));
    }

    private sealed class FakeEngine(DocumentKind kind, string[] extensions, byte[] magic, bool acceptsAnything = false) : IDocumentEngine
    {
        public DocumentKind Kind => kind;

        public IReadOnlyCollection<string> SupportedExtensions => extensions;

        public string? LastExtension { get; private set; }

        public bool CanOpen(string extension, ReadOnlySpan<byte> header)
        {
            LastExtension = extension;
            return acceptsAnything || (magic.Length > 0 && header.StartsWith(magic));
        }

        public Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
