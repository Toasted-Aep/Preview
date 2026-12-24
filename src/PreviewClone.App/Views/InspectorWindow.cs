using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using Windows.Graphics;

namespace PreviewClone.App.Views;

/// <summary>
/// The floating, non-modal Inspector (Ctrl+I): its tabs come from the <see cref="IInspectorSectionProvider"/>s resolved from
/// DI; it follows the active document and its selection.
/// </summary>
internal sealed partial class InspectorWindow : Window
{
    private readonly IReadOnlyList<IInspectorSectionProvider> _providers;
    private readonly ILogger _logger;
    private readonly Hdr.HdrStatusBoard _hdr;
    private readonly SelectorBar _tabs = new();
    private readonly StackPanel _content = new() { Spacing = 4, Padding = new Thickness(16, 8, 16, 16) };
    private readonly Grid _root = new();
    private PreviewDocument? _document;
    private InspectorTab? _selectedTab;
    private bool _rebuilding;

    /// <summary>Initializes a new instance of the <see cref="InspectorWindow"/> class.</summary>
    /// <param name="services">The service provider.</param>
    /// <param name="session">The owning window session.</param>
    public InspectorWindow(IServiceProvider services, WindowSession session)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(session);
        _providers = services.GetServices<IInspectorSectionProvider>().ToArray();
        _logger = services.GetRequiredService<ILogger<InspectorWindow>>();
        _aiServices = services;
        Title = "Inspector";
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _tabs.Margin = new Thickness(8, 4, 8, 0);
        _tabs.SelectionChanged += (_, _) =>
        {
            if (!_rebuilding && _tabs.SelectedItem?.Tag is InspectorTab tab)
            {
                _selectedTab = tab;
                ShowTab();
            }
        };
        _root.Children.Add(_tabs);
        var scroller = new ScrollViewer { Content = _content };
        Grid.SetRow(scroller, 1);
        _root.Children.Add(scroller);
        Content = _root;
        try
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _root.FollowTheme(() => _root.Background = ThemeResources.Brush(_root, "SolidBackgroundFillColorBaseBrush"));
            _logger.LogDebug(ex, "Acrylic is unavailable for the Inspector.");
        }

        services.GetRequiredService<Services.AppearanceService>().Attach(this, _root);
        _root.ActualThemeChanged += (_, _) => ShowTab();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = NativeMethods.GetDpiForWindow(hwnd) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(360 * scale), (int)(560 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        if (session.Hwnd != 0)
        {
            // Place the Inspector at the right edge of its main window.
            var owner = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(session.Hwnd));
            if (owner is not null)
            {
                AppWindow.Move(new PointInt32(owner.Position.X + owner.Size.Width - AppWindow.Size.Width - (int)(24 * scale), owner.Position.Y + (int)(80 * scale)));
            }
        }

        _hdr = services.GetRequiredService<Hdr.HdrStatusBoard>();
        _hdr.Changed += OnHdrChanged;
        // A panel: focusing the Inspector keeps its document window's HDR presentation (see HdrWindowGate).
        Hdr.HdrWindowGate.RegisterPanel(hwnd);
        Activated += (_, e) =>
        {
            // Leaving the Inspector for another app gives the document window no event of its own.
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                Hdr.HdrWindowGate.ReconcileAll();
            }
        };
        Closed += (_, _) =>
        {
            Hdr.HdrWindowGate.UnregisterPanel(hwnd);
            Observe(_document, false);
            _hdr.Changed -= OnHdrChanged;
            _aiLoad?.Cancel();
            _generate?.Cancel();
        };
    }

    /// <summary>Follows <paramref name="document"/>.</summary>
    /// <param name="document">The active document.</param>
    public void SetDocument(PreviewDocument? document)
    {
        Observe(_document, false);
        _document = document;
        Observe(_document, true);
        Rebuild();
    }

    private static string TabTitle(InspectorTab tab) => tab switch
    {
        InspectorTab.General => "General",
        InspectorTab.MoreInfo => "More Info",
        InspectorTab.Keywords => "Keywords",
        InspectorTab.Annotations => "Annotations",
        InspectorTab.Crop => "Crop",
        InspectorTab.Object3D => "Object",
        InspectorTab.Material3D => "Material",
        InspectorTab.Camera3D => "Camera",
        _ => tab.ToString(),
    };

    private void Observe(PreviewDocument? document, bool subscribe)
    {
        if (document is null)
        {
            return;
        }

        if (subscribe)
        {
            document.PropertyChanged += OnDocumentChanged;
            document.ViewState.PropertyChanged += OnDocumentChanged;
            document.ViewState.SelectedPageIds.CollectionChanged += OnSelectionChanged;
        }
        else
        {
            document.PropertyChanged -= OnDocumentChanged;
            document.ViewState.PropertyChanged -= OnDocumentChanged;
            document.ViewState.SelectedPageIds.CollectionChanged -= OnSelectionChanged;
        }
    }

    private void OnDocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewDocument.Payload) or nameof(PreviewDocument.FilePath) or nameof(PreviewDocument.Metadata) or nameof(PreviewDocument.IsDirty) or nameof(DocumentViewState.ActiveIndex))
        {
            UiThread.Post(ShowTab);
        }
    }

    private void OnSelectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UiThread.Post(ShowTab);

    private void Rebuild()
    {
        _rebuilding = true;
        try
        {
            _tabs.Items.Clear();
            var tabs = _document is null ? [] : _providers.Where(Applies).Select(p => p.Tab).Distinct().Order().ToList();
            if (tabs.Count == 0 && _document is not null)
            {
                tabs.Add(InspectorTab.General);
            }

            if (_document is { Kind: DocumentKind.Scene3D })
            {
                // M4-DESIGN §8: the 3D editing tabs are built by the Inspector itself (InspectorWindow.Scene3DEdit.cs).
                tabs = [.. tabs.Concat([InspectorTab.Object3D, InspectorTab.Material3D, InspectorTab.Camera3D]).Distinct().Order()];
            }

            foreach (var tab in tabs)
            {
                var item = new SelectorBarItem { Text = TabTitle(tab), Tag = tab };
                _tabs.Items.Add(item);
            }

            if (_selectedTab is not { } selected || !tabs.Contains(selected))
            {
                _selectedTab = tabs.Count > 0 ? tabs[0] : null;
            }

            _tabs.SelectedItem = _tabs.Items.FirstOrDefault(i => i.Tag is InspectorTab t && t == _selectedTab);
        }
        finally
        {
            _rebuilding = false;
        }

        ShowTab();
    }

    private bool Applies(IInspectorSectionProvider provider)
    {
        try
        {
            return _document is not null && provider.AppliesTo(_document);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Inspector provider {Provider} failed in AppliesTo.", provider.GetType().Name);
            return false;
        }
    }

    private void ShowTab()
    {
        BeginAiRender();
        _content.Children.Clear();
        if (_document is not { } doc)
        {
            _content.Children.Add(Secondary("No document is open."));
            return;
        }

        var fields = new List<InspectorField>();
        foreach (var provider in _providers.Where(p => p.Tab == _selectedTab && Applies(p)))
        {
            try
            {
                fields.AddRange(provider.Build(doc, doc.ViewState));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Inspector provider {Provider} failed.", provider.GetType().Name);
                fields.Add(new InspectorField(provider.GetType().Name, ex.Message, false, "Errors"));
            }
        }

        if (fields.Count == 0 && _selectedTab is null or InspectorTab.General)
        {
            fields.AddRange(BuiltInGeneral(doc));
        }

        if (_selectedTab is null or InspectorTab.General)
        {
            fields.AddRange(HdrFields(doc, _hdr.Current));
        }

        string? group = null;
        foreach (var field in fields)
        {
            if (!string.Equals(field.Group, group, StringComparison.Ordinal))
            {
                group = field.Group;
                if (!string.IsNullOrEmpty(group))
                {
                    _content.Children.Add(new TextBlock { Text = group, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 10, 0, 2) });
                }
            }

            if (BuildAiFieldRow(doc, field) is { } aiRow)
            {
                _content.Children.Add(aiRow);
                continue;
            }

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var label = Secondary(field.Label);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            label.TextAlignment = TextAlignment.Right;
            row.Children.Add(label);
            var value = new TextBlock { Text = field.Value ?? "—", FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            _content.Children.Add(row);
        }

        AppendAiSections(doc);
        Append3DSections(doc);
        Append3DEditTab(doc);
        if (_providers.Count == 0)
        {
            _content.Children.Add(Secondary("Metadata sections appear here when the metadata engine is registered."));
        }
    }

    private void OnHdrChanged(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        if (_document is { Kind: DocumentKind.Image } && _selectedTab is null or InspectorTab.General)
        {
            ShowTab();
        }
    });

    /// <summary>The HDR group of the General tab: content headroom, gain map, display and the gate's current headroom.</summary>
    private static IEnumerable<InspectorField> HdrFields(PreviewDocument doc, Hdr.HdrStatus status)
    {
        if (doc.Payload is not ImageDocState image)
        {
            yield break;
        }

        const string group = "HDR";
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var gainMap = image.GainMap;
        var peak = Math.Max(image.IsHdrContent ? image.PeakHeadroom : 1, gainMap?.Metadata.PeakHeadroom ?? 1);
        yield return new InspectorField("Content", peak > 1.0001 ? string.Format(culture, "HDR, peak {0:0.0}× SDR white ({1:0.0} stops)", peak, Math.Log2(peak)) : "SDR", false, group);
        if (gainMap is not null)
        {
            var m = gainMap.Metadata;
            yield return new InspectorField(
                "Gain map",
                string.Format(culture, "{0} × {1}, {2}, capacity {3:0.0}–{4:0.0} stops{5}", gainMap.Map.Width, gainMap.Map.Height, m.IsSingleChannel ? "single channel" : "RGB", m.HdrCapacityMin, m.HdrCapacityMax, m.BaseRenditionIsHdr ? ", HDR base" : string.Empty),
                false,
                group);
        }

        var display = status.Display;
        yield return new InspectorField(
            "Display",
            display.IsHdrActive
                ? string.Format(culture, "{0}: HDR, SDR white {1:0} nits, peak {2:0} nits (headroom {3:0.0}×)", Name(display), display.SdrWhiteNits, display.MaxLuminanceNits, display.MaxHeadroom)
                : string.Format(culture, "{0}: SDR", Name(display)),
            false,
            group);
        yield return new InspectorField(
            "Showing",
            !status.IsAllowed ? "SDR (View › HDR Display is off)"
                : string.Format(culture, "{0:0.00}× headroom{1}", status.CurrentHeadroom, status.IsForeground && status.IsKeyWindow ? string.Empty : " (window inactive: SDR)"),
            false,
            group);

        static string Name(Core.Abstractions.Rendering.HdrDisplayInfo info) => string.IsNullOrEmpty(info.DeviceName) ? "This display" : info.DeviceName;
    }

    private static IEnumerable<InspectorField> BuiltInGeneral(PreviewDocument doc)
    {
        yield return new InspectorField("Name", doc.DisplayName, false, null);
        yield return new InspectorField("Kind", doc.Kind.ToString(), false, null);
        if (doc.FilePath is { } path)
        {
            yield return new InspectorField("Where", Path.GetDirectoryName(path), false, null);
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                yield return new InspectorField("Size", Sheets.FormatBytes(info.Length), false, null);
                yield return new InspectorField("Modified", info.LastWriteTime.ToString("g", System.Globalization.CultureInfo.CurrentCulture), false, null);
            }
        }

        switch (doc.Payload)
        {
            case PdfDocState pdf:
                yield return new InspectorField("Pages", pdf.PageCount.ToString(System.Globalization.CultureInfo.CurrentCulture), false, null);
                yield return new InspectorField("Encrypted", pdf.Security.IsEncrypted ? "Yes" : "No", false, null);
                break;
            case ImageDocState image:
                yield return new InspectorField("Dimensions", $"{image.PixelWidth} × {image.PixelHeight}", false, null);
                yield return new InspectorField("Resolution", $"{image.DpiX:0.#} × {image.DpiY:0.#} dpi", false, null);
                if (image.Frames.Count > 1)
                {
                    yield return new InspectorField("Frames", image.Frames.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), false, null);
                }

                break;
        }

        yield return new InspectorField("Edited", doc.IsDirty ? "Yes" : "No", false, null);
    }

    private TextBlock Secondary(string text)
        => new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeResources.Brush(_root, "SecondaryTextBrush") };
}
