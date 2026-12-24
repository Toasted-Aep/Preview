using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;
using Vortice.DXGI;

namespace PreviewClone.Rendering;

/// <summary>
/// Finds the display a window is on by enumerating every adapter's <c>IDXGIOutput6</c> and picking the output whose desktop
/// rectangle has the largest intersection area with the window rectangle (SPEC §5: never <c>GetContainingOutput</c> or
/// <c>DisplayInformation</c>). The HDR focus gate that consumes the result is Milestone 2.
/// </summary>
public sealed class DxgiOutputLocator
{
    private readonly ILogger _logger;

    /// <summary>Initializes the locator.</summary>
    /// <param name="logger">The logger.</param>
    public DxgiOutputLocator(ILogger<DxgiOutputLocator>? logger = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Enumerates the desktop-attached outputs of every adapter. A fresh DXGI factory is created per call because a factory
    /// caches the output list and goes stale after display changes (<c>WM_DISPLAYCHANGE</c>).
    /// </summary>
    /// <returns>The outputs (empty on a machine without displays, e.g. a service session).</returns>
    public IReadOnlyList<DxgiOutputInfo> EnumerateOutputs()
    {
        var outputs = new List<DxgiOutputInfo>();
        var result = DXGI.CreateDXGIFactory2(false, out IDXGIFactory2? factory);
        if (result.Failure || factory is null)
        {
            _logger.LogWarning("CreateDXGIFactory2 failed while enumerating outputs: {Result}.", DxgiErrors.Describe(result));
            return outputs;
        }

        using (factory)
        {
            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                if (factory.EnumAdapters1(adapterIndex, out var adapter).Failure || adapter is null)
                {
                    break;
                }

                using (adapter)
                {
                    AddOutputs(adapter, outputs);
                }
            }
        }

        return outputs;
    }

    private void AddOutputs(IDXGIAdapter1 adapter, List<DxgiOutputInfo> outputs)
    {
        var adapterDescription = adapter.Description1.Description ?? string.Empty;
        for (uint outputIndex = 0; ; outputIndex++)
        {
            if (adapter.EnumOutputs(outputIndex, out var output).Failure || output is null)
            {
                return;
            }

            using (output)
            {
                using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                if (output6 is null)
                {
                    _logger.LogDebug("Output {Index} of '{Adapter}' does not implement IDXGIOutput6; skipped.", outputIndex, adapterDescription);
                    continue;
                }

                var description = output6.Description1;
                if (!description.AttachedToDesktop)
                {
                    continue;
                }

                var rect = description.DesktopCoordinates;
                var raw = (int)description.ColorSpace;
                outputs.Add(new DxgiOutputInfo(
                    description.DeviceName ?? string.Empty,
                    adapterDescription,
                    new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top),
                    description.Monitor,
                    ClassifyColorSpace(raw),
                    raw,
                    (int)description.BitsPerColor,
                    description.MinLuminance,
                    description.MaxLuminance,
                    description.MaxFullFrameLuminance));
            }
        }
    }

    /// <summary>Returns the output with the largest intersection with <paramref name="windowRect"/> (see <see cref="SelectBestOutputIndex"/>).</summary>
    /// <param name="windowRect">The window rectangle in virtual-desktop pixels (<c>GetWindowRect</c>).</param>
    /// <returns>The output, or <see langword="null"/> when no output exists.</returns>
    public DxgiOutputInfo? FindOutputForWindow(PixelRect windowRect)
    {
        var outputs = EnumerateOutputs();
        var index = SelectBestOutputIndex(outputs.Select(static o => o.DesktopBounds).ToArray(), windowRect);
        return index < 0 ? null : outputs[index];
    }

    /// <summary>
    /// Picks the output for a window: the largest intersection area wins; ties go to the output containing the window
    /// centre, then to the lower index. When the window overlaps no output, the output nearest to the window centre wins
    /// (like <c>MONITOR_DEFAULTTONEAREST</c>). Pure function.
    /// </summary>
    /// <param name="outputBounds">The outputs' desktop rectangles.</param>
    /// <param name="windowRect">The window rectangle.</param>
    /// <returns>The index into <paramref name="outputBounds"/>, or -1 when it is empty.</returns>
    public static int SelectBestOutputIndex(IReadOnlyList<PixelRect> outputBounds, PixelRect windowRect)
    {
        ArgumentNullException.ThrowIfNull(outputBounds);
        if (outputBounds.Count == 0)
        {
            return -1;
        }

        var centerX = windowRect.X + (windowRect.Width / 2.0);
        var centerY = windowRect.Y + (windowRect.Height / 2.0);
        var best = -1;
        long bestArea = 0;
        var bestContainsCenter = false;
        for (var i = 0; i < outputBounds.Count; i++)
        {
            var area = IntersectionArea(outputBounds[i], windowRect);
            if (area <= 0)
            {
                continue;
            }

            var containsCenter = ContainsPoint(outputBounds[i], centerX, centerY);
            if (area > bestArea || (area == bestArea && containsCenter && !bestContainsCenter))
            {
                best = i;
                bestArea = area;
                bestContainsCenter = containsCenter;
            }
        }

        if (best >= 0)
        {
            return best;
        }

        var bestDistance = double.PositiveInfinity;
        for (var i = 0; i < outputBounds.Count; i++)
        {
            var distance = DistanceSquared(outputBounds[i], centerX, centerY);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    /// <summary>Returns the area of the intersection of two rectangles (0 when they do not overlap), without overflow.</summary>
    /// <param name="a">The first rectangle.</param>
    /// <param name="b">The second rectangle.</param>
    /// <returns>The intersection area in square pixels.</returns>
    public static long IntersectionArea(PixelRect a, PixelRect b)
    {
        if (a.Width <= 0 || a.Height <= 0 || b.Width <= 0 || b.Height <= 0)
        {
            return 0;
        }

        var left = Math.Max((long)a.X, b.X);
        var top = Math.Max((long)a.Y, b.Y);
        var right = Math.Min((long)a.X + a.Width, (long)b.X + b.Width);
        var bottom = Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height);
        return right > left && bottom > top ? (right - left) * (bottom - top) : 0;
    }

    private static bool ContainsPoint(PixelRect rect, double x, double y)
        => x >= rect.X && x < (long)rect.X + rect.Width && y >= rect.Y && y < (long)rect.Y + rect.Height;

    private static double DistanceSquared(PixelRect rect, double x, double y)
    {
        var dx = x < rect.X ? rect.X - x : x > (long)rect.X + rect.Width ? x - ((long)rect.X + rect.Width) : 0;
        var dy = y < rect.Y ? rect.Y - y : y > (long)rect.Y + rect.Height ? y - ((long)rect.Y + rect.Height) : 0;
        return (dx * dx) + (dy * dy);
    }

    private static DisplayColorSpace ClassifyColorSpace(int raw)
        => raw switch
        {
            (int)ColorSpaceType.RgbFullG22NoneP709 => DisplayColorSpace.SrgbG22P709,
            (int)ColorSpaceType.RgbFullG10NoneP709 => DisplayColorSpace.ScRgbG10P709,
            (int)ColorSpaceType.RgbFullG2084NoneP2020 => DisplayColorSpace.Hdr10G2084P2020,
            _ => DisplayColorSpace.Other,
        };
}
