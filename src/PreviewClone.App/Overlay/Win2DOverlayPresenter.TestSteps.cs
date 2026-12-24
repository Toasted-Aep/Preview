using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;

namespace PreviewClone.App.Overlay;

/// <content>Entry points of the scripted markup checks (<c>--toolbar-markup-steps</c>): the pointer handlers without a pointer.</content>
public sealed partial class Win2DOverlayPresenter
{
    /// <summary>Runs one gesture step on the tool controller and handles its result exactly like the pointer handlers do.</summary>
    /// <param name="step">The step.</param>
    internal void RunGestureStep(Func<ToolController, ToolResult> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (_controller is { } controller)
        {
            Process(step(controller));
        }
    }

    /// <summary>Selects a part of the page with the selection tool that is active, as the pointer handlers do.</summary>
    /// <param name="start">Where the pointer is pressed (canvas pixels).</param>
    /// <param name="end">Where it is released.</param>
    /// <returns><see langword="false"/> when no selection tool is active.</returns>
    internal bool SelectRegion(PointD start, PointD end)
    {
        if (!IsRegionTool || !BeginRegion(start) || _region is not { } region)
        {
            return false;
        }

        UpdateRegion(region, end);
        EndRegion(region);
        return true;
    }

    /// <summary>Measures how long redrawing the strip under the toolbar takes.</summary>
    /// <param name="widthPixels">The canvas width in pixels.</param>
    /// <param name="count">The number of redraws.</param>
    /// <returns>The mean time in milliseconds and whether the strip holds anything.</returns>
    internal (double Milliseconds, bool HasContent) MeasureCanvasStrip(int widthPixels, int count)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var hasContent = false;
        for (var i = 0; i < count; i++)
        {
            _stripDirty = true;
            hasContent = RenderCanvasStrip(widthPixels) is not null;
        }

        return (watch.Elapsed.TotalMilliseconds / count, hasContent);
    }

    /// <summary>Returns the markup item a press at <paramref name="screen"/> (canvas pixels) would hit.</summary>
    /// <param name="screen">The point.</param>
    /// <returns>The item identifier, or <see langword="null"/>.</returns>
    internal Guid? HitTestMarkup(PointD screen)
        => _controller is { } controller && _resolver is { } resolver ? controller.HitTester.HitTestItem(controller.Graph, resolver, screen)?.Id : null;

    /// <summary>Returns the selection handle a press at <paramref name="screen"/> (canvas pixels) would grab.</summary>
    /// <param name="screen">The point.</param>
    /// <returns>The handle role, or <see langword="null"/>.</returns>
    internal HandleRole? HitTestMarkupHandle(PointD screen)
        => _controller is { } controller && _resolver is { } resolver ? controller.HitTester.HitTestHandle(controller.Graph, resolver, screen)?.Role : null;
}
