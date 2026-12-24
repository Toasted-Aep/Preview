using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Overlay;
using PreviewClone.App.Services;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay;
using Windows.Graphics.Imaging;

namespace PreviewClone.App.Signatures;

/// <summary>
/// The Sign menu of the Markup row (M3-DESIGN §7): vault thumbnails, Create Signature…, Manage Signatures…, the ink colour, and
/// placing a signature on the page. The full window and Quick Look both have one. These are visual signatures, not certificates.
/// </summary>
internal sealed class SignatureMenu
{
    private static readonly string[] SignatureImageExtensions = [".png", ".jpg", ".jpeg", ".heic", ".heif", ".bmp", ".tif", ".tiff", ".pdf"];
    private readonly IServiceProvider _services;
    private readonly ShellViewModel _shell;
    private readonly IShellHost _host;
    private readonly Func<CanvasHost?> _canvas;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="SignatureMenu"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="shell">The documents of the window.</param>
    /// <param name="host">The window.</param>
    /// <param name="canvas">Returns the canvas of the window.</param>
    public SignatureMenu(IServiceProvider services, ShellViewModel shell, IShellHost host, Func<CanvasHost?> canvas)
    {
        _services = services;
        _shell = shell;
        _host = host;
        _canvas = canvas;
        _logger = services.GetRequiredService<ILogger<SignatureMenu>>();
        Vault = services.GetService<ISignatureVault>();
        Capture = services.GetService<ISignatureCapture>();
        Button = CreateButton();
        IsEnabled = IsAvailable;
    }

    /// <summary>Gets the vault with the user's signatures.</summary>
    public ISignatureVault? Vault { get; }

    /// <summary>Gets what turns strokes and pictures into signatures.</summary>
    public ISignatureCapture? Capture { get; }

    /// <summary>Gets a value indicating whether this build can sign.</summary>
    public bool IsAvailable => Vault is not null && Capture is not null;

    /// <summary>Gets the button for the Markup row.</summary>
    public Button Button { get; }

    /// <summary>Gets or sets the colour of new signatures.</summary>
    public ColorRgba Ink { get; set; } = SignatureItem.BlackInk;

    /// <summary>Sets a value indicating whether the button works.</summary>
    public bool IsEnabled
    {
        set
        {
            Button.IsEnabled = value;
            ToolTipService.SetToolTip(Button, value ? "Sign" : "Sign — the Signature Vault is not installed in this build");
        }
    }

    /// <summary>Creates the Markup row's Sign button.</summary>
    private Button CreateButton()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        content.Children.Add(new FontIcon { Glyph = "", FontSize = 16 });
        content.Children.Add(new FontIcon { Glyph = "", FontSize = 8 });
        var button = new Button { Style = (Style)Application.Current.Resources["CapsuleButtonStyle"], Content = content, Width = double.NaN, Padding = new Thickness(8, 0, 6, 0) };
        ToolTipService.SetToolTip(button, "Sign");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Sign");
        button.Click += (_, _) => Show(button);
        return button;
    }

    /// <summary>Shows the Sign menu at <paramref name="anchor"/>; a chosen signature is placed into <paramref name="target"/> when given.</summary>
    /// <param name="anchor">The element to show the menu at.</param>
    /// <param name="pageIndex">The page of <paramref name="target"/>, or <see langword="null"/>.</param>
    /// <param name="target">The signature place in document space, or <see langword="null"/> for the centre of the visible page.</param>
    public void Show(FrameworkElement anchor, int? pageIndex = null, RectD? target = null) => RunGuarded(async () =>
    {
        if (Vault is null || Capture is null || _shell.ActiveDocument is not { } document)
        {
            return;
        }

        IReadOnlyList<VectorSignature> signatures;
        try
        {
            signatures = await Vault.ListAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The Signature Vault could not be read.");
            signatures = [];
        }

        if (!ReferenceEquals(document, _shell.ActiveDocument))
        {
            return;
        }

        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom, ShouldConstrainToRootBounds = true };
        var panel = new StackPanel { Spacing = 4, Width = 290 };
        if (signatures.Count == 0)
        {
            panel.Children.Add(new TextBlock { Text = "No signatures yet.", Opacity = 0.7, Margin = new Thickness(8, 4, 8, 4) });
        }

        var ink = new SolidColorBrush(Ink.ToColor());
        foreach (var signature in signatures.OrderByDescending(s => s.ModifiedAt))
        {
            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(SignatureVisuals.CreateThumbnail(signature, 250, 52, ink));
            row.Children.Add(new TextBlock { Text = signature.Name, FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
            var choose = MenuLikeButton(row);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choose, $"Place signature {signature.Name}");
            var chosen = signature;
            choose.Click += (_, _) =>
            {
                flyout.Hide();
                RunGuarded(() => PlaceAsync(document, chosen, pageIndex, target), "Placing the signature");
            };
            panel.Children.Add(choose);
        }

        panel.Children.Add(new MenuFlyoutSeparator());
        var create = MenuLikeButton(new TextBlock { Text = "Create Signature…" });
        create.Click += (_, _) =>
        {
            flyout.Hide();
            RunGuarded(() => CreateAsync(document, pageIndex, target), "Creating a signature");
        };
        panel.Children.Add(create);
        var manage = MenuLikeButton(new TextBlock { Text = "Manage Signatures…" });
        manage.IsEnabled = signatures.Count > 0;
        manage.Click += (_, _) =>
        {
            flyout.Hide();
            RunGuarded(ManageAsync, "Managing signatures");
        };
        panel.Children.Add(manage);
        panel.Children.Add(new MenuFlyoutSeparator());
        panel.Children.Add(BuildInkRow(flyout));
        panel.Children.Add(new TextBlock { Text = SignatureVisuals.VisualSignatureNote, FontSize = 11, Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4, 8, 2) });
        flyout.Content = panel;
        flyout.ShowAt(anchor);
    }, "Sign menu");

    private static Button MenuLikeButton(UIElement content) => new()
    {
        Content = content,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Left,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        BorderThickness = new Thickness(0),
        Padding = new Thickness(8, 6, 8, 6),
    };

    private FrameworkElement BuildInkRow(Flyout owner)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 2, 8, 2) };
        row.Children.Add(new TextBlock { Text = "Ink", VerticalAlignment = VerticalAlignment.Center, Width = 40 });
        foreach (var (name, color) in new[] { ("Black", SignatureItem.BlackInk), ("Blue", SignatureItem.BlueInk) })
        {
            var swatch = InkSwatch(name, color, color == Ink);
            swatch.Click += (_, _) =>
            {
                owner.Hide();
                ApplySignatureInk(color);
            };
            row.Children.Add(swatch);
        }

        var custom = InkSwatch("Custom colour…", Ink, Ink != SignatureItem.BlackInk && Ink != SignatureItem.BlueInk);
        custom.Content = new FontIcon { Glyph = "", FontSize = 12 };
        custom.Background = ThemeResources.Brush(row, "ControlFillColorDefaultBrush") ?? new SolidColorBrush(Microsoft.UI.Colors.White);
        var picker = new ColorPicker { Color = Ink.ToColor(), IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false, IsHexInputVisible = true };
        var apply = new Button { Content = "Use Colour", HorizontalAlignment = HorizontalAlignment.Right, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var customPanel = new StackPanel { Spacing = 8 };
        customPanel.Children.Add(picker);
        customPanel.Children.Add(apply);
        var customFlyout = new Flyout { Content = customPanel };
        apply.Click += (_, _) =>
        {
            customFlyout.Hide();
            owner.Hide();
            ApplySignatureInk(picker.Color.ToColorRgba() with { A = 255 });
        };
        custom.Flyout = customFlyout;
        row.Children.Add(custom);
        return row;
    }

    private static Button InkSwatch(string name, ColorRgba color, bool selected)
    {
        var button = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(color.ToColor()),
            BorderThickness = new Thickness(selected ? 2.5 : 1),
            BorderBrush = new SolidColorBrush(selected ? Windows.UI.Color.FromArgb(255, 0, 120, 212) : Windows.UI.Color.FromArgb(0x60, 0x80, 0x80, 0x80)),
        };
        ToolTipService.SetToolTip(button, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"{name} ink");
        return button;
    }

    /// <summary>Sets the ink colour of new signatures and recolours the selected signatures / form values (one undo step).</summary>
    /// <param name="color">The colour.</param>
    private void ApplySignatureInk(ColorRgba color)
    {
        Ink = color;
        if (_shell.ActiveDocument is { Overlay: OverlaySceneGraph graph } document)
        {
            var ids = graph.GetSelectedItems().Where(i => i is SignatureItem or FormTextItem).Select(i => i.Id).ToList();
            if (ids.Count > 0 && OverlayCommands.SetInkColor(graph, ids, color) is { } command)
            {
                RunGuarded(() => document.UndoStack.ExecuteAsync(ImageFrameMarkup.ScopeToFrame(document, command)), "Changing the ink colour");
            }
        }
    }

    /// <summary>Recolours selected signatures when the Markup row's stroke colour changes (the generic colour picker).</summary>
    /// <param name="color">The picked colour.</param>
    public void OnStrokeColorPicked(ColorRgba color)
    {
        _shell.Markup.SetStrokeColor(color);
        if (_shell.ActiveDocument is { Overlay: OverlaySceneGraph graph } && graph.GetSelectedItems().Any(i => i is SignatureItem or FormTextItem))
        {
            ApplySignatureInk(color);
        }
    }

    /// <summary>Creates a signature and places it on the document it was asked for; when that is not shown any more, it is only stored.</summary>
    public async Task CreateAsync(PreviewDocument? document, int? pageIndex, RectD? target, Func<SignatureCaptureSheet, Task>? drive = null, ISignatureCamera? camera = null)
    {
        if (Vault is null || Capture is null || _host.XamlRoot is not { } root)
        {
            return;
        }

        var existing = await Vault.ListAsync();
        var name = existing.Count == 0 ? "Signature" : $"Signature {existing.Count + 1}";
        var sheet = new SignatureCaptureSheet(
            Capture,
            camera ?? new MediaCaptureSignatureCamera(_logger),
            LoadImageAsync,
            async _ => (await _host.PickFilesToOpenAsync(SignatureImageExtensions)).FirstOrDefault(),
            name,
            _logger);
        var showing = sheet.ShowAsync(root);
        if (drive is not null)
        {
            await Task.Delay(500);
            await drive(sheet);
        }

        if (await showing is not { } signature)
        {
            return;
        }

        await Vault.AddAsync(signature);
        _logger.LogInformation("A new signature was saved to the Signature Vault.");
        if (document is not null)
        {
            await PlaceAsync(document, signature, pageIndex, target);
        }
    }

    /// <summary>Places a signature on the document; the place is on the page shown, so the document has to be on screen.</summary>
    public async Task PlaceAsync(PreviewDocument? document, VectorSignature signature, int? pageIndex, RectD? target)
    {
        if (document is not { Overlay: OverlaySceneGraph graph } || !ReferenceEquals(document, _shell.ActiveDocument) || _canvas() is not { } canvas)
        {
            return;
        }

        int page;
        RectD pageBounds;
        Guid? pageId = null;
        switch (document.Payload)
        {
            case PdfDocState pdf when pdf.PageCount > 0:
                page = Math.Clamp(pageIndex ?? canvas.CurrentPageIndex, 0, pdf.PageCount - 1);
                pageBounds = pdf.GetEffectiveGeometry(pdf.PageOrder[page]).EffectiveBox;
                pageId = pdf.PageOrder[page].Id;
                break;
            case ImageDocState image when image.PixelWidth > 0:
                // Multi-frame images: the signature goes on the frame shown (per-frame markup).
                page = ImageFrameMarkup.ActiveFrame(document);
                pageBounds = new RectD(0, 0, image.Frames[page].Width, image.Frames[page].Height);
                break;
            default:
                return;
        }

        var rect = target is { } place
            ? SignatureItem.FitRect(signature, place)
            : SignaturePlacement.GetDefaultRect(signature, pageBounds, canvas.GetVisibleDocumentRect(page) is { } visible ? visible.Intersect(pageBounds) : null);
        var command = OverlayCommands.PlaceSignature(graph, signature, page, pageId, rect, Ink, DateTimeOffset.Now);
        await document.UndoStack.ExecuteAsync(ImageFrameMarkup.ScopeToFrame(document, command));

        // The new signature is selected: make sure a selection tool is active so it can be moved and resized right away.
        if (_shell.IsMarkupToolbarOpen && _shell.Markup.ToolState.Tool == MarkupTool.None)
        {
            _shell.Markup.SelectTool(MarkupTool.TextSelection);
        }
    }

    /// <summary>Reads a picture of a signature from an image or the first page of a PDF.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The picture.</returns>
    public async Task<ImageFrameBuffer> LoadImageAsync(string path, CancellationToken ct)
    {
        if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var engines = _services.GetRequiredService<EngineServices>();
            var engine = engines.GetEngine(DocumentKind.Pdf) ?? throw new InvalidDataException("The PDF engine is not installed in this build.");
            var document = await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(null, PersistenceMode.ReadOnly), ct);
            try
            {
                var handle = engines.GetPdfHandle(document) ?? throw new InvalidDataException("The PDF could not be read.");
                return await handle.RenderAsync(new PdfRenderRequest(0, 200 / 72.0, null, PdfRenderFlags.None, PdfRenderPurpose.Export), ct);
            }
            finally
            {
                await document.DisposeAsync();
            }
        }

        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(ct);
        using var stream = await file.OpenReadAsync().AsTask(ct);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(ct);
        var width = (int)decoder.OrientedPixelWidth;
        var height = (int)decoder.OrientedPixelHeight;
        return new ImageFrameBuffer(width, height, width * 4, PixelFormatKind.Bgra8Premultiplied, data.DetachPixelData(), decoder.DpiX > 0 ? decoder.DpiX : ImageFrameBuffer.DefaultDpi, decoder.DpiY > 0 ? decoder.DpiY : ImageFrameBuffer.DefaultDpi);
    }

    private async Task ManageAsync()
    {
        if (Vault is null || _host.XamlRoot is not { } root)
        {
            return;
        }

        var list = new StackPanel { Spacing = 8 };
        var dialog = new ContentDialog
        {
            Title = "Manage Signatures",
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = list, MaxHeight = 380 },
        };

        async Task FillAsync()
        {
            list.Children.Clear();
            var signatures = await Vault.ListAsync();
            if (signatures.Count == 0)
            {
                list.Children.Add(new TextBlock { Text = "Your Signature Vault is empty.", Opacity = 0.7 });
            }

            foreach (var signature in signatures.OrderByDescending(s => s.ModifiedAt))
            {
                var row = new Grid { ColumnSpacing = 10, Width = 440 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6),
                    Child = SignatureVisuals.CreateThumbnail(signature, 138, 40, new SolidColorBrush(Microsoft.UI.Colors.Black)),
                });
                var name = new TextBox { Text = signature.Name, VerticalAlignment = VerticalAlignment.Center };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(name, "Signature description");
                var id = signature.Id;
                async void Rename()
                {
                    var text = name.Text.Trim();
                    if (text.Length > 0 && !string.Equals(text, signature.Name, StringComparison.Ordinal))
                    {
                        try
                        {
                            await Vault.RenameAsync(id, text);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            _logger.LogWarning(ex, "Renaming a signature failed.");
                        }
                    }
                }

                name.LostFocus += (_, _) => Rename();
                name.KeyDown += (_, e) =>
                {
                    if (e.Key == Windows.System.VirtualKey.Enter)
                    {
                        e.Handled = true;
                        Rename();
                    }
                };
                Grid.SetColumn(name, 1);
                row.Children.Add(name);
                var delete = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(delete, "Delete");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(delete, $"Delete {signature.Name}");
                var confirm = new Button { Content = "Delete", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Right };
                var confirmPanel = new StackPanel { Spacing = 10, MaxWidth = 280 };
                confirmPanel.Children.Add(new TextBlock { Text = $"Delete “{signature.Name}”? It is removed from this PC and, if sync is on, from the sync folder at the next sync.", TextWrapping = TextWrapping.Wrap });
                confirmPanel.Children.Add(confirm);
                var confirmFlyout = new Flyout { Content = confirmPanel };
                delete.Flyout = confirmFlyout;
                confirm.Click += async (_, _) =>
                {
                    confirmFlyout.Hide();
                    try
                    {
                        await Vault.DeleteAsync(id);
                        await FillAsync();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _logger.LogWarning(ex, "Deleting a signature failed.");
                    }
                };
                Grid.SetColumn(delete, 2);
                row.Children.Add(delete);
                list.Children.Add(row);
            }

            list.Children.Add(new TextBlock { Text = SignatureVisuals.VisualSignatureNote, FontSize = 11, Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        }

        await FillAsync();
        await dialog.ShowSheetAsync(root);
    }

    private async void RunGuarded(Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "{What} failed.", what);
        }
    }
}
