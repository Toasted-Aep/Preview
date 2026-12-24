using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.App.Glass;

/// <summary>
/// A rounded floating toolbar pill. Children declared in XAML sit on top of <see cref="RefractionLayer"/>. While the
/// host's Liquid Glass refraction pass runs (M2-DESIGN §2) the capsule background and border are transparent and the
/// renderer draws the glass into the canvas swap chain underneath; otherwise it paints the Milestone 1 Acrylic brush, or
/// the solid Fluent brush when transparency effects are off, High Contrast is on or Energy Saver is active.
/// </summary>
public sealed partial class GlassCapsule : Grid, IGlassSurface
{
    private static readonly SolidColorBrush Clear = new(Microsoft.UI.Colors.Transparent);
    private IGlassSurfaceHost? _host;
    private bool _isAccentFilled;
    private bool _isCanvasCovered;

    /// <summary>Initializes a capsule.</summary>
    public GlassCapsule()
    {
        RefractionLayer = new Grid
        {
            Name = "GlassRefractionLayer",
            IsHitTestVisible = false,
            Background = null,
        };
        Children.Add(RefractionLayer);
        Grid.SetColumnSpan(RefractionLayer, 64);
        Grid.SetRowSpan(RefractionLayer, 64);
        CornerRadius = new CornerRadius(16);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(0);
        Height = 32;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        ActualThemeChanged += OnActualThemeChanged;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => _host?.InvalidateSurface(this));
        ApplyBrushes();
    }

    /// <inheritdoc />
    public FrameworkElement Element => this;

    /// <inheritdoc />
    public Panel RefractionLayer { get; }

    /// <summary>Gets a value indicating whether the solid fallback brush is in use.</summary>
    public bool IsSolidFallback { get; private set; }

    /// <summary>Gets or sets the capsule kind (toolbar by default; the Markup row pill is <see cref="GlassCapsuleKind.MarkupPill"/>).</summary>
    public GlassCapsuleKind Kind { get; set; } = GlassCapsuleKind.Toolbar;

    /// <summary>Gets or sets a value indicating whether the capsule is drawn as solid accent with a glass rim.</summary>
    public bool IsAccentFilled
    {
        get => _isAccentFilled;
        set
        {
            if (_isAccentFilled != value)
            {
                _isAccentFilled = value;
                _host?.InvalidateSurface(this);
                ApplyBrushes();
            }
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether something covers the canvas behind the capsule, for example a video. The glass is
    /// drawn into the canvas and would be hidden, so the capsule paints itself until the canvas is visible again.
    /// </summary>
    public bool IsCanvasCovered
    {
        get => _isCanvasCovered;
        set
        {
            if (_isCanvasCovered == value)
            {
                return;
            }

            _isCanvasCovered = value;
            if (IsLoaded)
            {
                OnLoaded(this, new RoutedEventArgs());
            }
        }
    }

    /// <inheritdoc />
    CornerRadius IGlassSurface.CornerRadius => CornerRadius;

    /// <inheritdoc />
    public void ApplyContentTheme(ElementTheme theme)
    {
        if (RequestedTheme != theme)
        {
            RequestedTheme = theme;
        }
    }

    /// <summary>Registers with the window host if the capsule loaded before the host existed.</summary>
    internal void AttachToHost()
    {
        if (_host is null && IsLoaded && !_isCanvasCovered)
        {
            OnLoaded(this, new RoutedEventArgs());
        }
    }

    private static Brush? FindBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Detach();
        _host = _isCanvasCovered ? null : GlassHosts.Find(XamlRoot);
        if (_host is not null)
        {
            _host.Register(this);
            _host.AppearanceChanged += OnAppearanceChanged;
        }

        ApplyBrushes();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            Detach(); // moved within the window, it is loaded again before this event comes
        }
    }

    private void Detach()
    {
        if (_host is not null)
        {
            _host.AppearanceChanged -= OnAppearanceChanged;
            _host.Unregister(this);
            _host = null;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => _host?.InvalidateSurface(this);

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyBrushes();

    private void OnAppearanceChanged(object? sender, EventArgs e) => ApplyBrushes();

    private void ApplyBrushes()
    {
        var policy = _host?.Policy;
        IsSolidFallback = policy is not null && !policy.UseRefraction;
        if (_host is { IsRefractionActive: true })
        {
            // The renderer's glass pass paints body, rim and highlight beneath the transparent capsule.
            Background = Clear;
            BorderBrush = Clear;
            return;
        }

        ApplyContentTheme(ElementTheme.Default);
        Background = (IsSolidFallback ? FindBrush("CapsuleSolidBrush") : FindBrush("CapsuleGlassBrush"))
            ?? FindBrush("SolidBackgroundFillColorBaseBrush");
        if (_isAccentFilled)
        {
            Background = FindBrush("AccentFillColorDefaultBrush") ?? Background;
            ApplyContentTheme((Parent as FrameworkElement)?.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark); // the accent is light in the dark theme
        }

        BorderBrush = FindBrush(IsSolidFallback ? "CapsuleSolidStrokeBrush" : "CapsuleGlassStrokeBrush");
    }
}
