using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Glass;
using PreviewClone.App.Hdr;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Services;
using PreviewClone.App.Views;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.App;

/// <summary>
/// Milestone 2 window wiring: the D3D12 Liquid Glass host, the foreground HDR gate, the Adjust Color panel and the
/// M2 screenshot switches.
/// </summary>
public sealed partial class MainWindow
{
    private readonly List<ElementGlassSurface> _glassAdapters = [];
    private HdrWindowGate? _hdrGate;
    private AdjustColorPanel? _adjustPanel;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scrollSwitchTimer;

    /// <inheritdoc />
    void IShellHost.ToggleAdjustColor()
    {
        if (_adjustPanel is { Visibility: Visibility.Visible })
        {
            HideAdjustColor();
            return;
        }

        if (_adjustPanel is null)
        {
            _adjustPanel = new AdjustColorPanel(_services.GetRequiredService<EngineServices>(), () => _canvas, _services.GetRequiredService<ILogger<AdjustColorPanel>>())
            {
                Margin = new Thickness(0, TitleRowHeight + 56, 16, 16),
            };
            _adjustPanel.CloseRequested += (_, _) => HideAdjustColor();
            CanvasArea.Children.Add(_adjustPanel);
        }

        _adjustPanel.Visibility = Visibility.Visible;
        _adjustPanel.SetDocument(ViewModel.ActiveDocument);
    }

    /// <summary>Constructor-time M2 chrome: glass kinds of the Markup row pills and adapters for non-capsule glass buttons.</summary>
    private void InitializeM2Chrome()
    {
        MarkupToolsCapsule.Kind = GlassCapsuleKind.MarkupPill;
        foreach (var pill in FormFillingRow.Children.OfType<Glass.GlassCapsule>())
        {
            pill.Kind = GlassCapsuleKind.MarkupPill;
        }

        _glassAdapters.Add(new ElementGlassSurface(MoreButton));
        _glassAdapters.Add(new ElementGlassSurface(SearchCircle));
        _glassAdapters.Add(new ElementGlassSurface(HiddenSidebarPill));
        ViewModel.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(ViewModels.ShellViewModel.IsMarkupToolbarOpen):
                    MarkupCapsuleCircle.IsAccentFilled = ViewModel.IsMarkupToolbarOpen;
                    break;
                case nameof(ViewModels.ShellViewModel.IsHdrDisplayAllowed):
                    _hdrGate?.SetAllowed(ViewModel.IsHdrDisplayAllowed);
                    break;
            }
        };
        _services.GetRequiredService<ShellStateStore>().Changed += OnShellStateChanged;
        ViewModel.ActiveDocumentChanged += (_, _) =>
        {
            _hdrGate?.SetDocument(ViewModel.ActiveDocument);
            if (_adjustPanel is { Visibility: Visibility.Visible })
            {
                _adjustPanel.SetDocument(ViewModel.ActiveDocument);
            }
        };
    }

    /// <summary>Creates the window's glass host and HDR gate once the XAML root exists.</summary>
    /// <param name="root">The XAML root.</param>
    private void StartM2Services(XamlRoot root)
    {
        var glass = new D3D12GlassSurfaceHost(_glassMonitor, DispatcherQueue, RootGrid, _services.GetRequiredService<ILogger<D3D12GlassSurfaceHost>>());
        _glassHost = glass;
        GlassHosts.Register(root, glass);
        if (_canvas is not null)
        {
            glass.AttachCanvas(_canvas);
        }

        // Capsules that loaded before the host existed register now.
        foreach (var capsule in Descendants(RootGrid).OfType<Glass.GlassCapsule>())
        {
            capsule.AttachToHost();
        }

        foreach (var adapter in _glassAdapters)
        {
            adapter.Attach();
        }

        UpdateGlassBand();

        try
        {
            var engines = _services.GetRequiredService<EngineServices>();
            _hdrGate = new HdrWindowGate(Hwnd, engines.HdrDisplayService, _services.GetRequiredService<HdrStatusBoard>(), _services.GetRequiredService<ILogger<HdrWindowGate>>(), state => _canvas?.SetHdrState(state));
            _hdrGate.SetAllowed(ViewModel.IsHdrDisplayAllowed);
            _hdrGate.SetDocument(ViewModel.ActiveDocument);
            _hdrGate.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The HDR gate could not start; content is shown in SDR.");
        }
    }

    /// <summary>Tells the glass host how tall the toolbar band (title row plus tab strip) is.</summary>
    private void UpdateGlassBand()
        => (_glassHost as D3D12GlassSurfaceHost)?.SetToolbarBandHeight(TitleRowHeight + (ViewModel.IsTabBarVisible ? Math.Max(TabStrip.ActualHeight, 32) : 0));

    private void HideAdjustColor()
    {
        if (_adjustPanel is not null)
        {
            _adjustPanel.Detach();
            _adjustPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void OnShellStateChanged(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => UiThread.Guard(() => _hdrGate?.SetAllowed(ViewModel.IsHdrDisplayAllowed)));

    /// <summary>Applies the M2 screenshot switches (<c>--dark</c>, <c>--scroll</c>, <c>--adjust</c>, <c>--adjustments</c>).</summary>
    /// <param name="switches">The switches.</param>
    private void ApplyM2Switches(IReadOnlyDictionary<string, string> switches)
    {
        if (switches.ContainsKey("dark") && ViewModel.IsPdf && !ViewModel.IsDarkAppearance)
        {
            ViewModel.ToggleDarkAppearance();
        }

        if (switches.TryGetValue("adjustments", out var list) && ViewModel.ActiveDocument is { Payload: ImageDocState image } doc)
        {
            var stack = ParseAdjustments(list, image.Adjustments);
            _ = doc.UndoStack.ExecuteAsync(new PropertyChangeCommand<GpuAdjustmentStack>("Adjust Color", CommandCategory.Color, s => image.Adjustments = s, image.Adjustments, stack));
        }

        if (switches.ContainsKey("adjust"))
        {
            ((IShellHost)this).ToggleAdjustColor();
        }

        if (switches.TryGetValue("scroll", out var scroll) && double.TryParse(scroll, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset))
        {
            // After the first layouts so the content extent exists; re-applied because the initial zoom-to-fit and the
            // first-page sync of a freshly opened document both scroll back to the top once.
            // Held in a field: a DispatcherQueueTimer referenced only by a local can be collected before it ticks.
            var timer = _scrollSwitchTimer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(1000);
            timer.IsRepeating = true;
            var ticks = 0;
            timer.Tick += (_, _) => UiThread.Guard(() =>
            {
                _canvas?.ScrollToVerticalOffset(offset);
                if (++ticks >= 3)
                {
                    timer.Stop();
                }
            });
            timer.Start();
        }
    }

    private static GpuAdjustmentStack ParseAdjustments(string list, GpuAdjustmentStack stack)
    {
        foreach (var part in list.Split(';', ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split(['=', ':'], 2);
            if (pair.Length != 2 || !float.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                continue;
            }

            stack = pair[0].ToLowerInvariant() switch
            {
                "exposure" => stack with { Exposure = v },
                "contrast" => stack with { Contrast = v },
                "highlights" => stack with { Highlights = v },
                "shadows" => stack with { Shadows = v },
                "saturation" => stack with { Saturation = v },
                "temperature" => stack with { Temperature = v },
                "tint" => stack with { Tint = v },
                "sepia" => stack with { Sepia = v },
                "sharpness" => stack with { Sharpness = v },
                "black" => stack with { LevelsBlack = v },
                "gamma" => stack with { LevelsGamma = v },
                "white" => stack with { LevelsWhite = v },
                _ => stack,
            };
        }

        return stack;
    }

    private void StopM2Services()
    {
        _services.GetRequiredService<ShellStateStore>().Changed -= OnShellStateChanged;
        _hdrGate?.Dispose();
        _hdrGate = null;
        _adjustPanel?.Detach();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }
}
