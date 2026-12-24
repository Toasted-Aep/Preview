using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PreviewClone.App.Scene3D;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Canvas;

/// <summary>
/// Milestone 4 part of the canvas host (M4-DESIGN §6): a 3D document opens in the same SwapChainPanel. Its
/// <see cref="Scene3DViewport"/> renderer is attached to the D3D12 canvas renderer as canvas content (recorded after the
/// backdrop clear and before the tile layers, so the Liquid Glass and present passes are unchanged), the scroll viewer is
/// hidden and the viewport's input layer takes orbit / pan / zoom.
/// </summary>
internal sealed partial class CanvasHost
{
    private Scene3DViewport? _viewport3D;
    private bool _is3DActive;

    /// <summary>Gets the 3D viewport of this canvas.</summary>
    public Scene3DViewport Viewport3D => _viewport3D ?? throw new ObjectDisposedException(nameof(CanvasHost));

    /// <summary>Gets a value indicating whether a 3D document is shown.</summary>
    public bool Is3DActive => _is3DActive;

    private void Initialize3D()
    {
        _viewport3D = new Scene3DViewport(_engines, _preferences, _logger, () => RenderScale, QueueRender);
        _viewport3D.Failed += (_, message) => RendererFailed?.Invoke(this, message);

        // Above the swap chain and the (hidden) scroll viewer, below the Markup overlay layer.
        Children.Insert(Children.IndexOf(_overlayLayer), _viewport3D.InputLayer);
    }

    /// <summary>Shows <paramref name="document"/> in the 3D viewport when it is a 3D document, otherwise detaches 3D.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Whether a 3D document is shown.</returns>
    private bool Show3D(PreviewDocument? document)
    {
        if (_viewport3D is null)
        {
            return false;
        }

        var active = document?.Kind == DocumentKind.Scene3D && _viewport3D.Show(document);
        if (!active)
        {
            _viewport3D.Show(null);
        }

        var hadFocus = XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused
            && (ReferenceEquals(focused, _scroller) || focused is not Control);
        _is3DActive = active;
        _scroller.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        Apply3DContent();
        if (active && hadFocus)
        {
            // The collapsed scroller held focus: hand it to the 3D view instead of the next tab stop (the scrubber).
            _viewport3D.Focus();
        }

        return active;
    }

    private void Apply3DContent()
    {
        if (_renderer is not { SupportsContent: true } renderer)
        {
            return;
        }

        try
        {
            renderer.SetContent(_is3DActive ? _viewport3D?.Content : null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Attaching the 3D viewport to the canvas failed.");
        }

        QueueRender();
    }

    private void Detach3DContent()
    {
        if (_renderer is { SupportsContent: true } renderer)
        {
            try
            {
                renderer.SetContent(null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Detaching the 3D viewport failed.");
            }
        }
    }

    private void Dispose3D()
    {
        _viewport3D?.Dispose();
        _viewport3D = null;
        _is3DActive = false;
    }
}
