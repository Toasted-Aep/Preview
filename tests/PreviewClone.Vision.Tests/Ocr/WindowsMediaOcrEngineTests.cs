using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Vision.Ocr;
using PreviewClone.Vision.Tests.TestSupport;

namespace PreviewClone.Vision.Tests.Ocr;

public sealed class WindowsMediaOcrEngineTests
{
    [Fact]
    public void LanguageResolution_PrefersRequestedThenPreferredThenProfileThenFirstInstalled()
    {
        string[] installed = ["en-GB", "it-IT", "tr"];
        Assert.Equal("it-IT", WindowsMediaOcrEngine.ResolveLanguage(installed, ["it", "en-GB"]));
        Assert.Equal("en-GB", WindowsMediaOcrEngine.ResolveLanguage(installed, [null, "en-US", "tr"]));
        Assert.Equal("tr", WindowsMediaOcrEngine.ResolveLanguage(installed, ["", "TR-tr"]));
        Assert.Equal("en-GB", WindowsMediaOcrEngine.ResolveLanguage(installed, ["ja-JP"]));
        Assert.Null(WindowsMediaOcrEngine.ResolveLanguage([], ["en-US"]));
    }

    [Fact]
    public void WorkingSize_UpscalesSmallAndClampsLargeImages()
    {
        Assert.Equal((800, 400, 2.0), WindowsMediaOcrEngine.WorkingSize(400, 200, 10_000));
        Assert.Equal((10_000, 5_000, 0.5), WindowsMediaOcrEngine.WorkingSize(20_000, 10_000, 10_000));
        Assert.Equal((1600, 1200, 1.0), WindowsMediaOcrEngine.WorkingSize(1600, 1200, 10_000));
    }

    [Fact]
    public async Task Integration_RecognisesGeneratedTextImageWithInstalledLanguage()
    {
        var engine = new WindowsMediaOcrEngine();
        var language = engine.ResolveLanguageFor("en", null);
        if (language is null)
        {
            Assert.Skip("No Windows OCR language pack is installed on this machine.");
        }

        var image = TextRaster.Render(1400, 300, [(40, 40, "INVOICE NUMBER 48213"), (40, 160, "Total amount due")]);
        var result = await engine.RecognizeAsync(image, language, TestContext.Current.CancellationToken);

        Assert.Equal(VisionTier.CpuFallback, result.Tier);
        Assert.Equal(language, result.LanguageTag);
        Assert.Contains("48213", result.Text, StringComparison.Ordinal);
        Assert.Contains("amount", result.Text, StringComparison.OrdinalIgnoreCase);
        var number = result.Lines.SelectMany(l => l.Words).First(w => w.Text.Contains("48213", StringComparison.Ordinal));
        var b = number.Quad.Bounds;
        Assert.InRange(b.Y, 30, 60);          // source pixels, not the ×2 working scale
        Assert.InRange(b.Height, 25, 70);
        Assert.InRange(b.X, 300, 1000);
    }
}
