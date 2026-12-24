using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Imaging;
using Windows.Graphics.Imaging;
using WinOcr = Windows.Media.Ocr;

namespace PreviewClone.Vision.Ocr;

/// <summary>A Tier 2 text recogniser.</summary>
internal interface IOcrBackend
{
    /// <summary>Gets the installed recogniser languages (BCP-47 tags).</summary>
    IReadOnlyList<string> AvailableLanguages { get; }

    /// <summary>Recognises text.</summary>
    /// <param name="image">The image.</param>
    /// <param name="languageTag">The language to use (already resolved), or <see langword="null"/> for automatic selection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result in source pixels.</returns>
    Task<OcrResult> RecognizeAsync(ImageFrameBuffer image, string? languageTag, CancellationToken ct);
}

/// <summary>
/// Tier 2 OCR over <c>Windows.Media.Ocr.OcrEngine</c> (installed Windows OCR language packs, CPU). The language is chosen from
/// the requested tag → <c>PreferredOcrLanguage</c> → the user profile languages → the first installed recogniser
/// (<see cref="ResolveLanguage"/>). Images are composited over white, scaled into the engine's supported size range and
/// converted to a <see cref="SoftwareBitmap"/>; word boxes are mapped back to source pixels.
/// </summary>
public sealed class WindowsMediaOcrEngine : IOcrBackend
{
    private const int UpscaleBelowSide = 1000;
    private readonly ILogger _logger;
    private readonly Func<IReadOnlyList<string>> _profileLanguages;
    private IReadOnlyList<string>? _languages;

    /// <summary>Creates the engine.</summary>
    /// <param name="logger">The logger.</param>
    public WindowsMediaOcrEngine(ILogger<WindowsMediaOcrEngine>? logger = null)
        : this(logger, ReadProfileLanguages)
    {
    }

    internal WindowsMediaOcrEngine(ILogger? logger, Func<IReadOnlyList<string>> profileLanguages)
    {
        _logger = logger ?? NullLogger.Instance;
        _profileLanguages = profileLanguages;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> AvailableLanguages => _languages ??= ReadAvailableLanguages(_logger);

    /// <summary>
    /// Picks the recogniser language: the first candidate (requested, preferred, then each user profile language) that matches an
    /// installed recogniser exactly or by primary language subtag; otherwise the first installed recogniser.
    /// </summary>
    /// <param name="available">The installed recogniser tags.</param>
    /// <param name="candidates">Candidate tags in priority order (null/empty entries are skipped).</param>
    /// <returns>The tag, or <see langword="null"/> when nothing is installed.</returns>
    public static string? ResolveLanguage(IReadOnlyList<string> available, IEnumerable<string?> candidates)
    {
        ArgumentNullException.ThrowIfNull(available);
        ArgumentNullException.ThrowIfNull(candidates);
        if (available.Count == 0)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var tag = candidate.Trim();
            var exact = available.FirstOrDefault(a => string.Equals(a, tag, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var primary = Primary(tag);
            var partial = available.FirstOrDefault(a => string.Equals(Primary(a), primary, StringComparison.OrdinalIgnoreCase));
            if (partial is not null)
            {
                return partial;
            }
        }

        return available[0];
    }

    /// <summary>Resolves the language for a request using the user profile languages.</summary>
    /// <param name="requested">The requested tag.</param>
    /// <param name="preferred">The preferred OCR language preference.</param>
    /// <returns>The tag, or <see langword="null"/>.</returns>
    public string? ResolveLanguageFor(string? requested, string? preferred)
        => ResolveLanguage(AvailableLanguages, new[] { requested, preferred }.Concat(SafeProfileLanguages()));

    /// <inheritdoc />
    public async Task<OcrResult> RecognizeAsync(ImageFrameBuffer image, string? languageTag, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        ct.ThrowIfCancellationRequested();
        var tag = languageTag ?? ResolveLanguageFor(null, null)
            ?? throw new InvalidOperationException("No Windows OCR language is installed.");
        var engine = WinOcr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language(tag))
            ?? throw new InvalidOperationException($"The Windows OCR language '{tag}' is not installed.");

        var (w, h, scale) = WorkingSize(image.Width, image.Height, (int)WinOcr.OcrEngine.MaxImageDimension);
        var bgra = await Task.Run(() => PrepareBgra(image, w, h), ct).ConfigureAwait(false);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);

        // Word rectangles are reported in the deskewed frame: the image rotated by -TextAngle (clockwise degrees) around its
        // centre. Rotating their corners back gives quads that follow tilted text (e.g. a photographed page).
        var angle = result.TextAngle ?? 0;
        var theta = angle * Math.PI / 180;
        var (cos, sin) = (Math.Cos(theta), Math.Sin(theta));
        var (cx, cy) = (w / 2.0, h / 2.0);
        PointD ToSource(double x, double y)
        {
            var dx = x - cx;
            var dy = y - cy;
            return new PointD((cx + (dx * cos) - (dy * sin)) / scale, (cy + (dx * sin) + (dy * cos)) / scale);
        }

        var lines = new List<OcrLine>(result.Lines.Count);
        foreach (var line in result.Lines)
        {
            var words = new List<OcrWord>(line.Words.Count);
            foreach (var word in line.Words)
            {
                var r = word.BoundingRect;
                if (string.IsNullOrEmpty(word.Text) || r.Width <= 0 || r.Height <= 0)
                {
                    continue;
                }

                var quad = new QuadD(ToSource(r.X, r.Y), ToSource(r.X + r.Width, r.Y), ToSource(r.X + r.Width, r.Y + r.Height), ToSource(r.X, r.Y + r.Height));
                words.Add(new OcrWord(word.Text, quad, 1));
            }

            if (words.Count > 0)
            {
                lines.Add(OcrLine.FromWords(words, angle) with { Text = line.Text });
            }
        }

        return new OcrResult(lines, engine.RecognizerLanguage.LanguageTag, VisionTier.CpuFallback);
    }

    /// <summary>Computes the working size: small images are upscaled ×2 (better accuracy on small text), large ones are
    /// downscaled to the engine maximum.</summary>
    /// <param name="width">The source width.</param>
    /// <param name="height">The source height.</param>
    /// <param name="maxDimension">The engine maximum side.</param>
    /// <returns>The working size and the source → working scale.</returns>
    internal static (int Width, int Height, double Scale) WorkingSize(int width, int height, int maxDimension)
    {
        var longest = Math.Max(width, height);
        var max = maxDimension > 0 ? maxDimension : 10_000;
        double scale = longest > max ? (double)max / longest : longest < UpscaleBelowSide && longest * 2 <= max ? 2 : 1;
        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));
        return (w, h, scale);
    }

    private static byte[] PrepareBgra(ImageFrameBuffer image, int w, int h)
    {
        var straight = PixelConverter.ToBgra32(image, premultiplied: false);
        var opaque = new byte[straight.Length];
        for (var i = 0; i < straight.Length; i += 4)
        {
            var a = straight[i + 3];
            var inv = 255 - a;
            opaque[i] = (byte)(((straight[i] * a) + (255 * inv) + 127) / 255);
            opaque[i + 1] = (byte)(((straight[i + 1] * a) + (255 * inv) + 127) / 255);
            opaque[i + 2] = (byte)(((straight[i + 2] * a) + (255 * inv) + 127) / 255);
            opaque[i + 3] = 255;
        }

        return w == image.Width && h == image.Height ? opaque : ImageResampler.ResizeArea(opaque, image.Width, image.Height, 4, w, h);
    }

    private static string Primary(string tag)
    {
        var dash = tag.IndexOf('-');
        return dash < 0 ? tag : tag[..dash];
    }

    private IEnumerable<string> SafeProfileLanguages()
    {
        try
        {
            return _profileLanguages();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "User profile languages are unavailable.");
            return [];
        }
    }

    private static IReadOnlyList<string> ReadProfileLanguages() => [.. Windows.System.UserProfile.GlobalizationPreferences.Languages];

    private static IReadOnlyList<string> ReadAvailableLanguages(ILogger logger)
    {
        try
        {
            return [.. WinOcr.OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag)];
        }
        catch (Exception ex) when (ex is COMException or TypeLoadException or InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            logger.LogWarning(ex, "Windows OCR is unavailable.");
            return [];
        }
    }
}
