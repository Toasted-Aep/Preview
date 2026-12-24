using ImageMagick;

namespace PreviewClone.Metadata.Tests;

public sealed class WindowsSearchKeywordServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly WindowsSearchKeywordService _service = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task SetThenGetKeywords_RoundTripsThroughThePropertySystem()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = TestFixtures.CreateImage(_dir.File("tags.jpg"), MagickFormat.Jpeg, withGps: false);
        Assert.True(_service.IsSupported(path));

        try
        {
            await _service.SetKeywordsAsync(path, ["Holiday", "Family", "holiday"], ct);
            var keywords = await _service.GetKeywordsAsync(path, ct);
            Assert.Equal(["Holiday", "Family"], keywords);
        }
        catch (Exception ex) when (ex is NotSupportedException or TypeInitializationException or InvalidCastException or UnauthorizedAccessException)
        {
            Assert.Skip("The Windows property system is unavailable in this environment: " + ex.Message);
        }
    }

    [Fact]
    public async Task UnsupportedFile_IsReportedAndRejected()
    {
        var png = TestFixtures.CreateImage(_dir.File("tags.png"), MagickFormat.Png, withGps: false);

        Assert.False(_service.IsSupported(png));
        Assert.False(_service.IsSupported(_dir.File("missing.jpg")));
        await Assert.ThrowsAsync<NotSupportedException>(() => _service.GetKeywordsAsync(png, TestContext.Current.CancellationToken));
    }
}
