namespace PreviewClone.Core.Session;

/// <summary>Ephemeral per-window compositor state (focus gate, glass policy, display headroom, scroll edge).</summary>
public sealed class CompositorState : ObservableModel
{
    private bool _isForegroundActive;
    private LiquidGlassPolicy _glassPolicy = LiquidGlassPolicy.Default;
    private double _displayMaxHeadroom = 1.0;
    private double _canvasScrollOffsetY;

    /// <summary>Gets or sets a value indicating whether the window is foreground and key (WM_ACTIVATE / WM_ACTIVATEAPP).</summary>
    public bool IsForegroundActive
    {
        get => _isForegroundActive;
        set
        {
            if (SetProperty(ref _isForegroundActive, value))
            {
                OnPropertyChanged(nameof(AllowedHeadroom));
            }
        }
    }

    /// <summary>Gets or sets the effective Liquid Glass policy.</summary>
    public LiquidGlassPolicy GlassPolicy
    {
        get => _glassPolicy;
        set => SetProperty(ref _glassPolicy, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the HDR headroom of the display the window is on (1 = SDR display).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or not finite.</exception>
    public double DisplayMaxHeadroom
    {
        get => _displayMaxHeadroom;
        set
        {
            var headroom = value >= 1.0 && double.IsFinite(value)
                ? value
                : throw new ArgumentOutOfRangeException(nameof(value), value, "Headroom must be finite and at least 1.");
            if (SetProperty(ref _displayMaxHeadroom, headroom))
            {
                OnPropertyChanged(nameof(AllowedHeadroom));
            }
        }
    }

    /// <summary>Gets or sets the canvas vertical scroll offset (drives the toolbar scroll-edge separation).</summary>
    public double CanvasScrollOffsetY
    {
        get => _canvasScrollOffsetY;
        set
        {
            if (SetProperty(ref _canvasScrollOffsetY, value))
            {
                OnPropertyChanged(nameof(IsScrolledFromTop));
            }
        }
    }

    /// <summary>Gets a value indicating whether the content is scrolled below the top edge.</summary>
    public bool IsScrolledFromTop => _canvasScrollOffsetY > 0;

    /// <summary>
    /// Gets the HDR headroom the window may currently use: the display maximum while foreground, otherwise 1
    /// (foreground-gated HDR; the ramp itself is Milestone 2).
    /// </summary>
    public double AllowedHeadroom => _isForegroundActive ? _displayMaxHeadroom : 1.0;
}
