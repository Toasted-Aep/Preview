using System.Text.Json;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Preferences;

public sealed class JsonPreferencesStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "PreviewClone.Core.Tests", Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "preferences.json");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the per-test temp folder.
        }
    }

    private static PreviewPreferences Custom() => PreviewPreferences.Default with
    {
        Appearance = AppAppearance.Dark,
        WindowBackdropColor = new ColorRgba(0x11, 0x22, 0x33, 0xFF),
        LiquidGlassIntensity = 0.8f,
        DefaultSaveBehavior = PersistenceMode.AutoSaveWithLocalSnapshots,
        ImageOpenPolicy = OpenGroupingPolicy.SeparateWindows,
        ImageScale100Mode = ScaleMode.PhysicalSize,
        PdfScale100Mode = ScaleMode.PhysicalSize,
        PdfRememberLastPage = false,
        PdfDefaultLayout = PdfLayoutMode.TwoPages,
        PdfUseLogicalPageNumbers = false,
        PdfSmoothTextAndLineArt = false,
        PdfAddAuthorName = true,
        AnnotationAuthorName = "Reviewer",
        Default3DRenderer = RendererBackend3D.Raytracer,
        QuickLookEnabled = false,
        QuickLookClosesOutside = true,
        QuickLookInspectsArchives = false,
        QuickLookUsesPreviewHandlers = false,
        QuickLookExcludedPrograms = ["photoshop.exe", "editor.exe"],
    };

    [Fact]
    public void ExcludedPrograms_AreCleaned_AndComparedByValue()
    {
        Assert.Empty(PreviewPreferences.Default.QuickLookExcludedPrograms);
        var preferences = PreviewPreferences.Default with { QuickLookExcludedPrograms = [" photoshop.exe ", "", "PHOTOSHOP.EXE", "editor.exe"] };
        Assert.Equal(["photoshop.exe", "editor.exe"], preferences.QuickLookExcludedPrograms);
        Assert.Equal(preferences, PreviewPreferences.Default with { QuickLookExcludedPrograms = ["photoshop.exe", "editor.exe"] });
        Assert.NotEqual(preferences, PreviewPreferences.Default);
        Assert.Empty((preferences with { QuickLookExcludedPrograms = null! }).QuickLookExcludedPrograms);
    }

    [Fact]
    public async Task Load_WithoutFile_UsesDefaults()
    {
        var store = new JsonPreferencesStore(FilePath);

        await store.LoadAsync(Ct);

        Assert.Equal(PreviewPreferences.Default, store.Current);
        Assert.Null(store.LastLoadError);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task SaveThenLoad_RoundTripsEveryField()
    {
        var expected = Custom();
        await new JsonPreferencesStore(FilePath).SaveAsync(expected, Ct);

        var store = new JsonPreferencesStore(FilePath);
        await store.LoadAsync(Ct);

        Assert.Equal(expected, store.Current);
        Assert.Null(store.LastLoadError);
    }

    [Fact]
    public async Task Save_WritesCamelCaseJsonWithStringEnumsAndHexColour()
    {
        await new JsonPreferencesStore(FilePath).SaveAsync(Custom(), Ct);

        var json = await File.ReadAllTextAsync(FilePath, Ct);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("#112233FF", root.GetProperty("windowBackdropColor").GetString());
        Assert.Equal("TwoPages", root.GetProperty("pdfDefaultLayout").GetString());
        Assert.Equal("Raytracer", root.GetProperty("default3DRenderer").GetString());
        Assert.Equal(PreviewPreferences.CurrentSchemaVersion, root.GetProperty("schemaVersion").GetInt32());
        Assert.False(root.TryGetProperty("effectiveAnnotationAuthor", out _));
    }

    [Fact]
    public async Task Save_CreatesMissingDirectoryAndLeavesNoTemporaryFiles()
    {
        var store = new JsonPreferencesStore(FilePath);

        await store.SaveAsync(Custom(), Ct);
        await store.SaveAsync(PreviewPreferences.Default with { LiquidGlassIntensity = 0.1f }, Ct);

        Assert.Equal(["preferences.json"], Directory.GetFiles(_directory).Select(f => Path.GetFileName(f)));
        var reloaded = new JsonPreferencesStore(FilePath);
        await reloaded.LoadAsync(Ct);
        Assert.Equal(0.1f, reloaded.Current.LiquidGlassIntensity);
    }

    [Fact]
    public async Task Save_OverwritesExistingFileCompletely()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, new string(' ', 10_000) + "{}", Ct);

        await new JsonPreferencesStore(FilePath).SaveAsync(PreviewPreferences.Default, Ct);

        var json = await File.ReadAllTextAsync(FilePath, Ct);
        Assert.StartsWith("{", json, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind);
    }

    [Fact]
    public async Task FailedReplace_KeepsPreviousFileAndCurrentValue()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Share-mode locks that block File.Move replacement are only enforced on Windows.");
        }

        var store = new JsonPreferencesStore(FilePath);
        await store.SaveAsync(Custom(), Ct);
        var before = await File.ReadAllBytesAsync(FilePath, Ct);

        Exception? error;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            error = await Record.ExceptionAsync(() => store.SaveAsync(PreviewPreferences.Default, Ct));
        }

        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected exception: {error}");
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath, Ct));
        Assert.Equal(Custom(), store.Current);
        Assert.Equal(["preferences.json"], Directory.GetFiles(_directory).Select(f => Path.GetFileName(f)));
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{\"windowBackdropColor\": \"chartreuse\"}")]
    public async Task CorruptFile_FallsBackToDefaultsAndLogs(string content)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, content, Ct);
        var logged = new List<(string Message, Exception? Error)>();
        var store = new JsonPreferencesStore(FilePath, (m, e) => logged.Add((m, e)));

        await store.LoadAsync(Ct);

        Assert.Equal(PreviewPreferences.Default, store.Current);
        Assert.IsAssignableFrom<JsonException>(store.LastLoadError);
        var entry = Assert.Single(logged);
        Assert.Contains(FilePath, entry.Message, StringComparison.Ordinal);
        Assert.Same(store.LastLoadError, entry.Error);
    }

    [Fact]
    public async Task CorruptFile_AfterValidLoad_ResetsToDefaults()
    {
        var store = new JsonPreferencesStore(FilePath, (_, _) => { });
        await store.SaveAsync(Custom(), Ct);
        await File.WriteAllTextAsync(FilePath, "garbage", Ct);

        await store.LoadAsync(Ct);

        Assert.Equal(PreviewPreferences.Default, store.Current);
    }

    [Fact]
    public async Task Load_ClampsAndSanitizesOutOfRangeValues()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(
            FilePath,
            """
            {
              // comments and trailing commas are tolerated
              "schemaVersion": 0,
              "liquidGlassIntensity": 7.5,
              "pdfDefaultLayout": 42,
              "default3DRenderer": "OpenUsdStorm",
              "someFutureSetting": { "nested": true },
            }
            """,
            Ct);
        var store = new JsonPreferencesStore(FilePath);

        await store.LoadAsync(Ct);

        Assert.Null(store.LastLoadError);
        Assert.Equal(1f, store.Current.LiquidGlassIntensity);
        Assert.Equal(PdfLayoutMode.ContinuousScroll, store.Current.PdfDefaultLayout);
        Assert.Equal(RendererBackend3D.OpenUsdStorm, store.Current.Default3DRenderer);
        Assert.Equal(PreviewPreferences.CurrentSchemaVersion, store.Current.SchemaVersion);
    }

    [Fact]
    public async Task SettingsMissingInTheFile_HaveTheirDefaults()
    {
        // A file written before a setting existed: everything else must not become zero or "off".
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, """{ "schemaVersion": 1, "pdfDefaultLayout": "TwoPages" }""", Ct);
        var store = new JsonPreferencesStore(FilePath);

        await store.LoadAsync(Ct);

        Assert.Null(store.LastLoadError);
        Assert.Equal(PreviewPreferences.Default with { PdfDefaultLayout = PdfLayoutMode.TwoPages }, store.Current);
    }

    [Theory]
    [InlineData("\"Light\"", AppAppearance.Light)]
    [InlineData("\"Dark\"", AppAppearance.Dark)]
    [InlineData("\"System\"", AppAppearance.System)]
    [InlineData("7", AppAppearance.System)]
    public async Task Appearance_IsReadAndSanitized(string stored, AppAppearance expected)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, $$"""{ "appearance": {{stored}} }""", Ct);
        var store = new JsonPreferencesStore(FilePath);

        await store.LoadAsync(Ct);

        Assert.Equal(expected, store.Current.Appearance);
    }

    [Fact]
    public async Task Changed_IsRaisedOnlyWhenValuesChange()
    {
        var store = new JsonPreferencesStore(FilePath);
        var raised = new List<PreviewPreferences>();
        store.Changed += (_, p) => raised.Add(p);

        await store.LoadAsync(Ct);
        await store.SaveAsync(Custom(), Ct);
        await store.SaveAsync(Custom(), Ct);

        Assert.Equal([Custom()], raised);
    }

    [Fact]
    public async Task Save_StoresSanitizedValue()
    {
        var store = new JsonPreferencesStore(FilePath);

        await store.SaveAsync(PreviewPreferences.Default with { SchemaVersion = 0, PdfDefaultLayout = (PdfLayoutMode)99 }, Ct);

        Assert.Equal(PreviewPreferences.CurrentSchemaVersion, store.Current.SchemaVersion);
        Assert.Equal(PdfLayoutMode.ContinuousScroll, store.Current.PdfDefaultLayout);
    }

    [Fact]
    public async Task ConcurrentSaves_LeaveAValidFile()
    {
        var store = new JsonPreferencesStore(FilePath);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => store.SaveAsync(PreviewPreferences.Default with { LiquidGlassIntensity = i / 10f }, Ct)));

        var reloaded = new JsonPreferencesStore(FilePath);
        await reloaded.LoadAsync(Ct);
        Assert.Null(reloaded.LastLoadError);
        Assert.Equal(["preferences.json"], Directory.GetFiles(_directory).Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public async Task InterfaceMembers_LoadAndSave()
    {
        IPreferencesStore store = new JsonPreferencesStore(FilePath);

#pragma warning disable xUnit1051 // The port's members intentionally have no CancellationToken.
        await store.SaveAsync(Custom());
        await store.LoadAsync();
#pragma warning restore xUnit1051

        Assert.Equal(Custom(), store.Current);
    }

    [Fact]
    public async Task InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => new JsonPreferencesStore(" "));
        await Assert.ThrowsAsync<ArgumentNullException>(() => new JsonPreferencesStore(FilePath).SaveAsync(null!, Ct));
    }

    [Fact]
    public void DefaultFilePath_IsUnderLocalAppData()
    {
        Assert.EndsWith(Path.Combine("PreviewClone", "preferences.json"), JsonPreferencesStore.DefaultFilePath, StringComparison.Ordinal);
    }
}

public sealed class PreviewPreferencesTests
{
    [Theory]
    [InlineData(-2f, 0f)]
    [InlineData(0.3f, 0.3f)]
    [InlineData(9f, 1f)]
    [InlineData(float.NaN, PreviewPreferences.DefaultLiquidGlassIntensity)]
    public void LiquidGlassIntensity_IsClamped(float requested, float expected)
    {
        Assert.Equal(expected, new PreviewPreferences { LiquidGlassIntensity = requested }.LiquidGlassIntensity);
    }

    [Fact]
    public void Defaults_MatchSpec()
    {
        var d = PreviewPreferences.Default;

        Assert.Equal(PersistenceMode.ExplicitSave, d.DefaultSaveBehavior);
        Assert.Equal(OpenGroupingPolicy.GroupInOneWindow, d.ImageOpenPolicy);
        Assert.Equal(PdfLayoutMode.ContinuousScroll, d.PdfDefaultLayout);
        Assert.Equal(RendererBackend3D.Direct3D12Pbr, d.Default3DRenderer);
        Assert.Equal(0.5f, d.LiquidGlassIntensity);
        Assert.False(d.PdfAddAuthorName);
        Assert.True(d.WindowBackdropColor.IsOpaque);
    }

    [Fact]
    public void EffectiveAnnotationAuthor_RequiresOptInAndName()
    {
        Assert.Null(PreviewPreferences.Default.EffectiveAnnotationAuthor);
        Assert.Null((PreviewPreferences.Default with { PdfAddAuthorName = true }).EffectiveAnnotationAuthor);
        Assert.Null((PreviewPreferences.Default with { AnnotationAuthorName = "Sam" }).EffectiveAnnotationAuthor);
        Assert.Equal("Sam", (PreviewPreferences.Default with { PdfAddAuthorName = true, AnnotationAuthorName = "  Sam " }).EffectiveAnnotationAuthor);
    }
}

public sealed class ColorRgbaTests
{
    [Theory]
    [InlineData("#FFF", 255, 255, 255, 255)]
    [InlineData("#102030", 0x10, 0x20, 0x30, 255)]
    [InlineData("10203040", 0x10, 0x20, 0x30, 0x40)]
    [InlineData(" #ff00aa80 ", 0xFF, 0x00, 0xAA, 0x80)]
    public void TryParse_AcceptsHexForms(string text, int r, int g, int b, int a)
    {
        Assert.True(ColorRgba.TryParse(text, out var color));
        Assert.Equal(new ColorRgba((byte)r, (byte)g, (byte)b, (byte)a), color);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#12")]
    [InlineData("#GGHHII")]
    [InlineData("#1234567")]
    public void TryParse_RejectsInvalidText(string? text)
    {
        Assert.False(ColorRgba.TryParse(text, out _));
        if (text is not null)
        {
            Assert.Throws<FormatException>(() => ColorRgba.Parse(text));
        }
    }

    [Fact]
    public void ToHex_RoundTrips()
    {
        var color = new ColorRgba(1, 2, 3, 4);

        Assert.Equal("#01020304", color.ToHex());
        Assert.Equal(color, ColorRgba.Parse(color.ToHex()));
        Assert.Equal(color with { A = 9 }, color.WithAlpha(9));
    }

    [Fact]
    public void HighlightPresets_AreTheFiveSpecColours()
    {
        Assert.Equal(
            [ColorRgba.HighlightYellow, ColorRgba.HighlightGreen, ColorRgba.HighlightBlue, ColorRgba.HighlightPink, ColorRgba.HighlightPurple],
            ColorRgba.HighlightPresets);
        Assert.Equal(5, ColorRgba.HighlightPresets.Distinct().Count());
    }
}
