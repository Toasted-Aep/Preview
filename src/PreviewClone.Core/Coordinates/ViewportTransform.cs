using System.ComponentModel;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// The per-document canvas viewport (ephemeral view state): zoom, pan, two-finger canvas rotation and the display
/// rasterization scale. It maps <em>view</em> space (layout DIPs at 100 % zoom, as produced by the page layout engine
/// or an image placement) to <em>screen</em> space (physical pixels relative to the canvas' top-left corner).
/// </summary>
/// <remarks>
/// <para><see cref="ViewToScreen"/> = rotate by <see cref="CanvasRotationDegrees"/> about <see cref="RotationCenter"/>
/// (view DIPs) → scale by <see cref="Zoom"/> → translate by <see cref="Pan"/> (DIPs) → scale by
/// <see cref="RasterizationScale"/> (DIPs to physical pixels).</para>
/// <para>Mappers read the current matrix on every call, so they always reflect the latest viewport.</para>
/// </remarks>
public sealed class ViewportTransform : ObservableModel
{
    /// <summary>The smallest supported zoom factor (1 %).</summary>
    public const double MinZoom = 0.01;

    /// <summary>The largest supported zoom factor (6400 %).</summary>
    public const double MaxZoom = 64.0;

    private double _zoom = 1.0;
    private PointD _pan;
    private double _canvasRotationDegrees;
    private PointD _rotationCenter;
    private double _rasterizationScale = 1.0;

    /// <summary>Raised once after any property of the viewport changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets or sets the zoom factor (1 = 100 %), clamped to [<see cref="MinZoom"/>, <see cref="MaxZoom"/>].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite number.</exception>
    public double Zoom
    {
        get => _zoom;
        set => SetProperty(ref _zoom, ClampZoom(value));
    }

    /// <summary>Gets or sets the pan offset in screen DIPs (applied after zoom and rotation).</summary>
    public PointD Pan
    {
        get => _pan;
        set => SetProperty(ref _pan, RequireFinite(value));
    }

    /// <summary>Gets or sets the canvas rotation in degrees (clockwise on screen), normalised to [0, 360).</summary>
    public double CanvasRotationDegrees
    {
        get => _canvasRotationDegrees;
        set
        {
            if (!double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Rotation must be finite.");
            }

            var normalized = value % 360.0;
            if (normalized < 0)
            {
                normalized += 360.0;
            }

            SetProperty(ref _canvasRotationDegrees, normalized);
        }
    }

    /// <summary>Gets or sets the pivot of <see cref="CanvasRotationDegrees"/>, in view DIPs.</summary>
    public PointD RotationCenter
    {
        get => _rotationCenter;
        set => SetProperty(ref _rotationCenter, RequireFinite(value));
    }

    /// <summary>Gets or sets the display rasterization scale (physical pixels per DIP, e.g. 1.5 at 144 DPI).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double RasterizationScale
    {
        get => _rasterizationScale;
        set
        {
            if (!(value > 0) || !double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Rasterization scale must be positive and finite.");
            }

            SetProperty(ref _rasterizationScale, value);
        }
    }

    /// <summary>Gets the number of physical screen pixels per view DIP along each axis (<c>Zoom × RasterizationScale</c>).</summary>
    public double ScreenPixelsPerViewDip => _zoom * _rasterizationScale;

    /// <summary>Gets the view-to-screen transform.</summary>
    public Matrix2D ViewToScreen
        => Matrix2D.CreateRotation(_canvasRotationDegrees, _rotationCenter)
           * Matrix2D.CreateScale(_zoom)
           * Matrix2D.CreateTranslation(_pan)
           * Matrix2D.CreateScale(_rasterizationScale);

    /// <summary>Gets the screen-to-view transform (inverse of <see cref="ViewToScreen"/>).</summary>
    public Matrix2D ScreenToView => ViewToScreen.Invert();

    /// <summary>
    /// Returns the zoom factor that fits <paramref name="content"/> (view DIPs) inside <paramref name="viewport"/>
    /// (screen DIPs) with <paramref name="margin"/> DIPs on every side, clamped to the supported range.
    /// </summary>
    /// <param name="content">The content size in view DIPs.</param>
    /// <param name="viewport">The available size in screen DIPs.</param>
    /// <param name="margin">The margin per side in screen DIPs.</param>
    /// <returns>The fit zoom factor (1 when either size is empty).</returns>
    public static double ComputeFitZoom(SizeD content, SizeD viewport, double margin = 0)
    {
        var availableW = viewport.Width - (2 * margin);
        var availableH = viewport.Height - (2 * margin);
        if (content.IsEmpty || !(availableW > 0) || !(availableH > 0))
        {
            return 1.0;
        }

        return ClampZoom(Math.Min(availableW / content.Width, availableH / content.Height));
    }

    /// <summary>Maps a view-space point to screen pixels.</summary>
    /// <param name="viewPoint">The point in view DIPs.</param>
    /// <returns>The point in screen pixels.</returns>
    public PointD ToScreen(PointD viewPoint) => ViewToScreen.Transform(viewPoint);

    /// <summary>Maps a screen pixel to view space.</summary>
    /// <param name="screenPoint">The point in screen pixels.</param>
    /// <returns>The point in view DIPs.</returns>
    public PointD ToView(PointD screenPoint) => ScreenToView.Transform(screenPoint);

    /// <summary>
    /// Changes the zoom while keeping the content under <paramref name="screenAnchor"/> (screen pixels) stationary,
    /// as for Ctrl+wheel or pinch zoom.
    /// </summary>
    /// <param name="newZoom">The requested zoom (clamped).</param>
    /// <param name="screenAnchor">The fixed point in screen pixels.</param>
    public void ZoomAbout(double newZoom, PointD screenAnchor)
    {
        var anchorInView = ToView(screenAnchor);
        var clamped = ClampZoom(newZoom);
        var rotated = Matrix2D.CreateRotation(_canvasRotationDegrees, _rotationCenter).Transform(anchorInView);
        var pan = new PointD(
            (screenAnchor.X / _rasterizationScale) - (rotated.X * clamped),
            (screenAnchor.Y / _rasterizationScale) - (rotated.Y * clamped));
        using (DeferChanged())
        {
            Zoom = clamped;
            Pan = pan;
        }
    }

    /// <summary>Moves the pan offset by (<paramref name="dx"/>, <paramref name="dy"/>) screen DIPs.</summary>
    /// <param name="dx">The horizontal delta.</param>
    /// <param name="dy">The vertical delta.</param>
    public void PanBy(double dx, double dy) => Pan = new PointD(_pan.X + dx, _pan.Y + dy);

    /// <summary>Resets zoom to 100 %, pan and rotation to zero (the rasterization scale is kept).</summary>
    public void Reset()
    {
        using (DeferChanged())
        {
            Zoom = 1.0;
            Pan = PointD.Zero;
            CanvasRotationDegrees = 0;
            RotationCenter = PointD.Zero;
        }
    }

    /// <summary>Copies every value from <paramref name="other"/>.</summary>
    /// <param name="other">The viewport to copy.</param>
    public void CopyFrom(ViewportTransform other)
    {
        ArgumentNullException.ThrowIfNull(other);
        using (DeferChanged())
        {
            Zoom = other.Zoom;
            Pan = other.Pan;
            CanvasRotationDegrees = other.CanvasRotationDegrees;
            RotationCenter = other.RotationCenter;
            RasterizationScale = other.RasterizationScale;
        }
    }

    /// <summary>Creates an independent copy.</summary>
    /// <returns>The copy.</returns>
    public ViewportTransform Clone()
    {
        var copy = new ViewportTransform();
        copy.CopyFrom(this);
        return copy;
    }

    private int _deferDepth;
    private bool _changedPending;

    /// <inheritdoc />
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_deferDepth > 0)
        {
            _changedPending = true;
            return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private DeferScope DeferChanged()
    {
        _deferDepth++;
        return new DeferScope(this);
    }

    private void EndDefer()
    {
        if (--_deferDepth == 0 && _changedPending)
        {
            _changedPending = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private static double ClampZoom(double value)
    {
        if (!double.IsFinite(value) || !(value > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Zoom must be a positive, finite number.");
        }

        return Math.Clamp(value, MinZoom, MaxZoom);
    }

    private static PointD RequireFinite(PointD value)
        => value.IsFinite ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Coordinates must be finite.");

    private readonly struct DeferScope(ViewportTransform owner) : IDisposable
    {
        public void Dispose() => owner.EndDefer();
    }
}
