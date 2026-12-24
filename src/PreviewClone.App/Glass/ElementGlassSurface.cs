using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.App.Glass;

/// <summary>
/// Adapts a styled control that is not a <see cref="GlassCapsule"/> (the circular More and Search buttons, the
/// sidebar pill shown over the canvas) to <see cref="IGlassSurface"/>: it registers with the window's host, clears the
/// control's background and border while refraction runs and restores the style's brushes otherwise.
/// </summary>
public sealed class ElementGlassSurface : IGlassSurface
{
    private static readonly SolidColorBrush Clear = new(Microsoft.UI.Colors.Transparent);
    private readonly Control _control;
    private readonly Panel _layer = new Grid();
    private IGlassSurfaceHost? _host;

    /// <summary>Initializes the adapter; it registers when the control loads.</summary>
    /// <param name="control">The control.</param>
    public ElementGlassSurface(Control control)
    {
        _control = control ?? throw new ArgumentNullException(nameof(control));
        _control.Loaded += (_, _) => Attach();
        _control.Unloaded += (_, _) => Detach();
        _control.SizeChanged += (_, _) => _host?.InvalidateSurface(this);
        _control.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => _host?.InvalidateSurface(this));
        if (_control.IsLoaded)
        {
            Attach();
        }
    }

    /// <inheritdoc />
    public FrameworkElement Element => _control;

    /// <inheritdoc />
    public CornerRadius CornerRadius => _control.CornerRadius;

    /// <inheritdoc />
    public Panel RefractionLayer => _layer;

    /// <inheritdoc />
    public GlassCapsuleKind Kind => GlassCapsuleKind.Toolbar;

    /// <inheritdoc />
    public bool IsAccentFilled => false;

    /// <inheritdoc />
    public void ApplyContentTheme(ElementTheme theme)
    {
        if (_control.RequestedTheme != theme)
        {
            _control.RequestedTheme = theme;
        }
    }

    /// <summary>Registers with the window host (also called by the window once its host exists).</summary>
    internal void Attach()
    {
        if (_host is not null)
        {
            return;
        }

        _host = GlassHosts.Find(_control.XamlRoot);
        if (_host is not null)
        {
            _host.Register(this);
            _host.AppearanceChanged += OnAppearanceChanged;
            Apply();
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

    private void OnAppearanceChanged(object? sender, EventArgs e) => Apply();

    private void Apply()
    {
        if (_host is { IsRefractionActive: true })
        {
            _control.Background = Clear;
            _control.BorderBrush = Clear;
            return;
        }

        // Back to the style's (theme-aware) brushes.
        ApplyContentTheme(ElementTheme.Default);
        _control.ClearValue(Control.BackgroundProperty);
        _control.ClearValue(Control.BorderBrushProperty);
    }
}
