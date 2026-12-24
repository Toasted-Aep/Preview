using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PreviewClone.App.Helpers;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;
using PreviewClone.Export;
using Windows.System;
using Windows.UI.Core;

namespace PreviewClone.App.Views;

/// <summary>
/// The macOS-style sheets of VISUAL-SPEC §8 (top-centre <see cref="ContentDialog"/>s): Go to Page, password, save-changes,
/// alpha guardrail, message, Adjust Size and Export.
/// </summary>
internal static class Sheets
{
    /// <summary>Shows the Go to Page sheet.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="current">The current 1-based page.</param>
    /// <param name="count">The page count.</param>
    /// <returns>The chosen 1-based page, or <see langword="null"/>.</returns>
    public static async Task<int?> ShowGoToPageAsync(XamlRoot root, int current, int count)
    {
        var box = new NumberBox
        {
            Header = $"Page (1–{count})",
            Minimum = 1,
            Maximum = count,
            Value = current,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 260,
        };
        var dialog = new ContentDialog
        {
            Title = "Go to Page",
            Content = box,
            PrimaryButtonText = "Go",
            CloseButtonText = "Cancel",
        };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        var result = await dialog.ShowSheetAsync(root).ConfigureAwait(true);
        return result == ContentDialogResult.Primary && double.IsFinite(box.Value) ? (int)Math.Clamp(Math.Round(box.Value), 1, count) : null;
    }

    /// <summary>Prompts for a document password.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="fileName">The file name.</param>
    /// <param name="wasIncorrect">Whether the previous password was wrong.</param>
    /// <returns>The password, or <see langword="null"/> when cancelled.</returns>
    public static async Task<string?> PromptPasswordAsync(XamlRoot root, string fileName, bool wasIncorrect)
    {
        var box = new PasswordBox { Width = 300, PlaceholderText = "Password" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = $"“{fileName}” is password protected. Enter the password to open it.", TextWrapping = TextWrapping.Wrap, MaxWidth = 340 });
        if (wasIncorrect)
        {
            panel.Children.Add(new TextBlock { Text = "The password is incorrect. Try again.", Foreground = ThemeResources.Brush(panel, "SystemFillColorCriticalBrush") });
        }

        panel.Children.Add(box);
        var dialog = new ContentDialog { Title = "Password Required", Content = panel, PrimaryButtonText = "Open", CloseButtonText = "Cancel" };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        var result = await dialog.ShowSheetAsync(root).ConfigureAwait(true);
        return result == ContentDialogResult.Primary ? box.Password : null;
    }

    /// <summary>
    /// Asks whether to save changes before closing. The question waits for the sheets before it; what it is about is looked up
    /// when its turn comes.
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="describe">
    /// Called when the sheet is about to be shown: returns the document's name and the number of its staged redactions, or
    /// <see langword="null"/> when the question is not needed any more.
    /// </param>
    /// <returns>The answer.</returns>
    public static async Task<DocumentCloseAnswer> ConfirmCloseAsync(XamlRoot root, Func<(string DisplayName, int Redactions)?> describe)
    {
        ArgumentNullException.ThrowIfNull(describe);
        var result = await SheetPresenter.ShowSheetAsync(root, () => describe() is { } about ? CreateConfirmCloseDialog(about.DisplayName, about.Redactions) : null).ConfigureAwait(true);
        return result switch
        {
            null => DocumentCloseAnswer.NotNeeded,
            ContentDialogResult.Primary => DocumentCloseAnswer.Save,
            ContentDialogResult.Secondary => DocumentCloseAnswer.Discard,
            _ => DocumentCloseAnswer.Cancel,
        };
    }

    private static ContentDialog CreateConfirmCloseDialog(string displayName, int redactions) => new()
    {
        Title = redactions == 0 ? $"Do you want to keep the changes made to “{displayName}”?" : $"Do you want to keep the changes you made to “{displayName}”?",
        Content = new TextBlock
        {
            Text = redactions == 0
                ? "Your changes will be lost if you don’t save them."
                : (redactions == 1 ? "1 redaction has" : $"{redactions} redactions have") + " not been applied. Saving removes the "
                    + "content under the boxes permanently; closing without saving discards the redactions and your other changes.",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 400,
        },
        PrimaryButtonText = "Save",
        SecondaryButtonText = "Don’t Save",
        CloseButtonText = "Cancel",
        DefaultButton = ContentDialogButton.Primary,
    };

    /// <summary>Asks how to save a document whose file another program changed since it was opened.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="displayName">The document name.</param>
    /// <returns><see langword="false"/> = save under another name, <see langword="true"/> = overwrite, <see langword="null"/> = cancel.</returns>
    public static async Task<bool?> ResolveSaveConflictAsync(XamlRoot root, string displayName)
    {
        var dialog = new ContentDialog
        {
            Title = $"“{displayName}” was changed by another program.",
            Content = new TextBlock
            {
                Text = "The file is no longer the one you opened. Save your version under another name to keep both, or overwrite the file and lose the other changes.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
                HorizontalAlignment = HorizontalAlignment.Left,
            },
            PrimaryButtonText = "Save As…",
            SecondaryButtonText = "Overwrite",
            CloseButtonText = "Cancel",
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) switch
        {
            ContentDialogResult.Primary => false,
            ContentDialogResult.Secondary => true,
            _ => null,
        };
    }

    /// <summary>
    /// Asks before sharing a 3D scene with changes that are not in its file: the share sheet can only send the file on disk.
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="displayName">The document name.</param>
    /// <returns><see langword="true"/> = export the scene as shown, <see langword="false"/> = share the file as it is, <see langword="null"/> = cancel.</returns>
    public static async Task<bool?> ConfirmShareUnsavedSceneAsync(XamlRoot root, string displayName)
    {
        var dialog = new ContentDialog
        {
            Title = "Your changes aren’t in the file yet.",
            Content = new TextBlock
            {
                Text = $"Sharing sends “{displayName}” as it is on disk. Export the scene to share it with your changes.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
                HorizontalAlignment = HorizontalAlignment.Left,
            },
            PrimaryButtonText = "Export…",
            SecondaryButtonText = "Share the File",
            CloseButtonText = "Cancel",
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) switch
        {
            ContentDialogResult.Primary => true,
            ContentDialogResult.Secondary => false,
            _ => null,
        };
    }

    /// <summary>Shows the alpha guardrail prompt.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="reason">The explanation.</param>
    /// <returns><see langword="true"/> to convert to PNG.</returns>
    public static async Task<bool> ConfirmAlphaConversionAsync(XamlRoot root, string reason)
    {
        var dialog = new ContentDialog
        {
            Title = "This image has transparency",
            Content = new TextBlock { Text = reason + " Convert it to PNG to keep the transparent areas?", TextWrapping = TextWrapping.Wrap, MaxWidth = 380 },
            PrimaryButtonText = "Convert to PNG",
            CloseButtonText = "Cancel",
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Confirms applying staged redactions on Save (M2-DESIGN §4): the text, vector graphics and image pixels under the
    /// boxes are removed from the file permanently, the document reloads from disk and Undo history is cleared.
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="count">The number of staged redactions.</param>
    /// <returns><see langword="true"/> to apply the redactions and save.</returns>
    public static async Task<bool> ConfirmStagedRedactionsAsync(XamlRoot root, int count)
    {
        var dialog = new ContentDialog
        {
            Title = count == 1 ? "Apply 1 redaction permanently?" : $"Apply {count} redactions permanently?",
            Content = new TextBlock
            {
                Text = "Redaction is PERMANENT. Saving removes the text, graphics and image pixels under the black boxes from "
                    + "the file; they cannot be recovered and this cannot be undone. Earlier versions of the file are "
                    + "deleted from Version History too. The document reloads from disk afterwards and its Undo "
                    + "history is cleared.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
            },
            PrimaryButtonText = "Redact and Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Confirms an Export of PDFs with staged redactions (M2-DESIGN §4 "Export scrubs too"): the exported file (or the
    /// exported page images) is redacted permanently, while the open document keeps its staged boxes and Undo history.
    /// Uses the Save sheet's wording.
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="count">The number of staged redactions across the exported documents.</param>
    /// <param name="documentCount">The number of exported documents that have staged redactions.</param>
    /// <returns><see langword="true"/> to apply the redactions to the export.</returns>
    public static async Task<bool> ConfirmRedactedExportAsync(XamlRoot root, int count, int documentCount = 1)
    {
        var dialog = new ContentDialog
        {
            Title = count == 1 ? "Apply 1 redaction permanently?" : $"Apply {count} redactions permanently?",
            Content = new TextBlock
            {
                Text = "Redaction is PERMANENT. Exporting removes the text, graphics and image pixels under the black boxes from "
                    + (documentCount > 1 ? $"the {documentCount} exported files" : "the exported file")
                    + "; they cannot be recovered from it and this cannot be undone. The open document keeps its staged boxes "
                    + "and its Undo history.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
            },
            PrimaryButtonText = "Redact and Export",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>Formats a redaction report's warnings for a message sheet (same wording as after a redaction save).</summary>
    /// <param name="report">The report.</param>
    /// <returns>The message body, or <see langword="null"/> when there is nothing to tell the user.</returns>
    public static string? DescribeRedactionWarnings(PreviewClone.Core.Abstractions.Pdf.RedactionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.HasWarnings && report.Verified)
        {
            return null;
        }

        var details = string.Join("\n", report.Warnings.Take(6).Select(w => "• " + w));
        return (report.AreasVerified ? string.Empty : "Some content could not be removed and was covered with black boxes instead.\n") + details;
    }

    /// <summary>Shows a message sheet with an OK button.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="title">The title.</param>
    /// <param name="message">The message.</param>
    /// <returns>A task completing when dismissed.</returns>
    public static Task ShowMessageAsync(XamlRoot root, string title, string message) => ConfirmAsync(root, title, message, string.Empty, "OK");

    /// <summary>Asks a question with two answers.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="title">The title.</param>
    /// <param name="message">What it is about.</param>
    /// <param name="agree">The button that agrees; an empty text leaves it out.</param>
    /// <param name="close">The other button.</param>
    /// <returns>Whether the user agreed.</returns>
    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string message, string agree, string close)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 400, IsTextSelectionEnabled = true },
            PrimaryButtonText = agree,
            CloseButtonText = close,
            DefaultButton = agree.Length > 0 ? ContentDialogButton.Primary : ContentDialogButton.Close,
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>Shows the About sheet: the logo, the name, the version and what the App is.</summary>
    /// <param name="root">The XAML root.</param>
    /// <returns>A task completing when dismissed.</returns>
    public static async Task ShowAboutAsync(XamlRoot root)
    {
        var version = typeof(Sheets).Assembly.GetName().Version?.ToString(3);
        var logo = AppIcon.CreateLogo(128);
        logo.Margin = new Thickness(0, 0, 0, 8);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(logo, "Preview Clone logo");
        var panel = new StackPanel { Spacing = 4, MinWidth = 320 };
        panel.Children.Add(logo);
        panel.Children.Add(new TextBlock { Text = "Preview Clone", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        if (version is not null)
        {
            panel.Children.Add(new TextBlock { Text = $"Version {version}", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center }.WithBrush("SecondaryTextBrush"));
        }

        panel.Children.Add(new TextBlock { Text = "A viewer and editor for PDFs, images and 3D scenes on Windows 11.", TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 0) });
        var dialog = new ContentDialog { Content = panel, CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, "About Preview Clone");
        await dialog.ShowSheetAsync(root).ConfigureAwait(true);
    }

    /// <summary>Shows the Adjust Size sheet (Core <see cref="AdjustSizeCalculator"/> live).</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="image">The image payload.</param>
    /// <returns>The result and Resample flag, or <see langword="null"/> when cancelled / unchanged.</returns>
    public static async Task<(AdjustSizeResult Result, bool Resample)?> ShowAdjustSizeAsync(XamlRoot root, ImageDocState image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var frame = image.Frames[0];
        var calculator = new AdjustSizeCalculator();
        var dpiX = AdjustSizeCalculator.SanitizeDpi(image.DpiX > 0 ? image.DpiX : frame.DpiX);
        var dpiY = AdjustSizeCalculator.SanitizeDpi(image.DpiY > 0 ? image.DpiY : frame.DpiY);
        var units = new (string Label, LengthUnit Unit)[]
        {
            ("pixels", LengthUnit.Pixels), ("percent", LengthUnit.Percent), ("centimeters", LengthUnit.Centimeters),
            ("millimeters", LengthUnit.Millimeters), ("inches", LengthUnit.Inches), ("points", LengthUnit.Points),
        };

        var fit = new ComboBox { Width = 220 };
        fit.Items.Add("Custom");
        foreach (var preset in AdjustSizeFitPreset.Standard)
        {
            fit.Items.Add(preset.Name);
        }

        fit.SelectedIndex = 0;
        var width = new NumberBox { Width = 120, Minimum = 0.0001, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var height = new NumberBox { Width = 120, Minimum = 0.0001, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var unit = new ComboBox { Width = 130 };
        foreach (var (label, _) in units)
        {
            unit.Items.Add(label);
        }

        unit.SelectedIndex = 0;
        var resolution = new NumberBox { Width = 120, Minimum = 1, Maximum = 10000, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, Value = Math.Round(dpiX, 2) };
        var proportional = new CheckBox { Content = "Scale proportionally", IsChecked = true };
        var resample = new CheckBox { Content = "Resample image", IsChecked = true };
        var lockIcon = new FontIcon { Glyph = "", FontSize = 14, FontFamily = (Microsoft.UI.Xaml.Media.FontFamily)Application.Current.Resources["ShellIconFontFamily"] };
        var resultText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
        var originalText = new TextBlock { FontSize = 12, Foreground = ThemeResources.Brush(resultText, "SecondaryTextBrush") };

        var grid = new Grid { RowSpacing = 10, ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var i = 0; i < 7; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        void Place(FrameworkElement element, int row, int column, int span = 1)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
            grid.Children.Add(element);
        }

        TextBlock Label(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["SheetLabelStyle"] };
        Place(Label("Fit into:"), 0, 0);
        Place(fit, 0, 1, 2);
        Place(Label("Width:"), 1, 0);
        Place(width, 1, 1);
        Place(unit, 1, 2);
        Place(Label("Height:"), 2, 0);
        Place(height, 2, 1);
        Place(lockIcon, 2, 2);
        lockIcon.HorizontalAlignment = HorizontalAlignment.Left;
        Place(Label("Resolution:"), 3, 0);
        Place(resolution, 3, 1);
        Place(new TextBlock { Text = "pixels/inch", VerticalAlignment = VerticalAlignment.Center }, 3, 2);
        var checks = new StackPanel { Spacing = 2 };
        checks.Children.Add(proportional);
        checks.Children.Add(resample);
        Place(checks, 4, 1, 2);
        Place(Label("Resulting Size:"), 5, 0);
        Place(resultText, 5, 1, 2);
        Place(originalText, 6, 1, 2);
        originalText.Text = $"Was {frame.Width} × {frame.Height} pixels — {FormatBytes((long)frame.Width * frame.Height * Math.Max(1, frame.BytesPerPixel))}";

        AdjustSizeResult? last = null;
        var updating = false;
        LengthUnit CurrentUnit() => units[Math.Max(0, unit.SelectedIndex)].Unit;

        void Recalculate(AdjustSizeDriver driver)
        {
            if (updating)
            {
                return;
            }

            updating = true;
            try
            {
                AdjustSizeFitPreset? preset = fit.SelectedIndex > 0 ? AdjustSizeFitPreset.Standard[fit.SelectedIndex - 1] : null;
                var request = new AdjustSizeRequest(
                    frame.Width,
                    frame.Height,
                    dpiX,
                    dpiY,
                    double.IsFinite(width.Value) ? width.Value : 0,
                    double.IsFinite(height.Value) ? height.Value : 0,
                    CurrentUnit(),
                    double.IsFinite(resolution.Value) ? resolution.Value : dpiX)
                {
                    ScaleProportionally = proportional.IsChecked == true,
                    Resample = resample.IsChecked == true,
                    Driver = driver,
                    FitPreset = preset,
                    BytesPerPixel = Math.Max(1, frame.BytesPerPixel),
                    FrameCount = Math.Max(1, image.Frames.Count),
                };
                last = calculator.Calculate(request);
                width.Value = Math.Round(last.Width, CurrentUnit() == LengthUnit.Pixels ? 0 : 2);
                height.Value = Math.Round(last.Height, CurrentUnit() == LengthUnit.Pixels ? 0 : 2);
                resolution.Value = Math.Round(last.DpiX, 2);
                resultText.Text = $"{last.PixelWidth} × {last.PixelHeight} pixels — {FormatBytes(last.EstimatedBytes)}";
                lockIcon.Opacity = proportional.IsChecked == true ? 1 : 0.3;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                resultText.Text = ex.Message;
                last = null;
            }
            finally
            {
                updating = false;
            }
        }

        void ResetToUnit()
        {
            var u = CurrentUnit();
            var basisW = frame.Width;
            var basisH = frame.Height;
            var pxW = last?.PixelWidth ?? frame.Width;
            var pxH = last?.PixelHeight ?? frame.Height;
            var dpi = double.IsFinite(resolution.Value) ? resolution.Value : dpiX;
            updating = true;
            width.Value = Math.Round(UnitConverter.FromPixels(pxW, u, dpi, basisW), u == LengthUnit.Pixels ? 0 : 2);
            height.Value = Math.Round(UnitConverter.FromPixels(pxH, u, dpi, basisH), u == LengthUnit.Pixels ? 0 : 2);
            updating = false;
            Recalculate(AdjustSizeDriver.Width);
        }

        width.ValueChanged += (_, _) => { fit.SelectedIndex = updating ? fit.SelectedIndex : 0; Recalculate(AdjustSizeDriver.Width); };
        height.ValueChanged += (_, _) => { fit.SelectedIndex = updating ? fit.SelectedIndex : 0; Recalculate(AdjustSizeDriver.Height); };
        resolution.ValueChanged += (_, _) => Recalculate(AdjustSizeDriver.Resolution);
        unit.SelectionChanged += (_, _) => ResetToUnit();
        fit.SelectionChanged += (_, _) =>
        {
            if (!updating && fit.SelectedIndex > 0)
            {
                Recalculate(AdjustSizeDriver.Width);
            }
        };
        proportional.Click += (_, _) => Recalculate(AdjustSizeDriver.Width);
        resample.Click += (_, _) => Recalculate(AdjustSizeDriver.Width);

        updating = true;
        width.Value = frame.Width;
        height.Value = frame.Height;
        updating = false;
        Recalculate(AdjustSizeDriver.Width);

        var dialog = new ContentDialog { Title = "Adjust Size", Content = grid, PrimaryButtonText = "OK", CloseButtonText = "Cancel" };
        var answer = await dialog.ShowSheetAsync(root).ConfigureAwait(true);
        return answer == ContentDialogResult.Primary && last is { IsNoOp: false } result ? (result, resample.IsChecked == true) : null;
    }

    /// <summary>Shows the Export sheet; switches to batch-to-folder when several documents are selected.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="host">The shell host (pickers, guardrail prompt).</param>
    /// <param name="export">The export service.</param>
    /// <param name="document">The active document.</param>
    /// <param name="batch">The documents to export (one = single export).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="afterProtectedExport">Called with the output path after a single export that wrote redacted or password-protected content.</param>
    /// <returns>A task completing when the sheet closes and the export finished.</returns>
    public static async Task ShowExportAsync(XamlRoot root, IShellHost host, IExportService export, PreviewDocument document, IReadOnlyList<PreviewDocument> batch, ILogger logger, Func<string, Task>? afterProtectedExport = null)
    {
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(document);
        var isBatch = batch.Count > 1;
        var extended = false;
        IReadOnlyList<ExportFormatInfo> formats = export.GetFormats(document.Kind, includeExtended: false);
        if (formats.Count == 0)
        {
            await ShowMessageAsync(root, "There are no export formats for this document.", "The export engine reported no formats.").ConfigureAwait(true);
            return;
        }

        var name = new TextBox { Text = Path.GetFileNameWithoutExtension(document.DisplayName), Width = 280, IsEnabled = !isBatch };
        var format = new ComboBox { Width = 280 };
        var quality = new Slider { Minimum = 0, Maximum = 100, Value = 85, Width = 280, StepFrequency = 1 };
        var alpha = new CheckBox { Content = "Alpha", IsChecked = true };
        var depth = new ComboBox { Width = 120 };
        var sourceBits = ExportDepth.SourceBits(isBatch ? batch : [document]);
        var depthNote = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 280, Foreground = ThemeResources.Brush(name, "SecondaryTextBrush") };
        var dpi = new NumberBox { Width = 120, Minimum = 1, Maximum = 10000, Value = 144, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var openPassword = new PasswordBox { Width = 280, PlaceholderText = "Password (optional)" };
        var verifyPassword = new PasswordBox { Width = 280, PlaceholderText = "Verify" };
        // Without QPDF (native/qpdf/<rid>/ removed) the password boxes are disabled and say why, instead of failing on Save.
        if (export is ExportService { CanEncryptPdf: false } noQpdf)
        {
            openPassword.IsEnabled = verifyPassword.IsEnabled = false;
            openPassword.PlaceholderText = "Encryption unavailable";
            ToolTipService.SetToolTip(openPassword, noQpdf.PdfEncryptionUnavailableReason);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(openPassword, noQpdf.PdfEncryptionUnavailableReason ?? string.Empty);
        }

        // M3-DESIGN §3: PDF → PDF exports can embed the recognised (OCR) text of scanned pages as invisible, searchable text.
        var embedText = new CheckBox { Content = "Embed recognised text", IsChecked = false };
        ToolTipService.SetToolTip(embedText, "Adds the text recognised on scanned pages as invisible text, so the exported PDF can be searched and copied.");
        var estimate = new TextBlock { FontSize = 12, Foreground = ThemeResources.Brush(name, "SecondaryTextBrush") };
        var hdr = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 280, Foreground = ThemeResources.Brush(name, "SecondaryTextBrush") };
        var hint = new TextBlock { FontSize = 11, Text = "Hold Alt while opening the Format menu to show more formats.", Foreground = ThemeResources.Brush(name, "SecondaryTextBrush") };

        void FillFormats()
        {
            // The first fill starts in the document's own format (a PDF exports as PDF, a PNG as PNG), as in macOS Preview.
            var selectedId = (format.SelectedItem as ComboBoxItem)?.Tag as string
                ?? ExportFormatDefaults.ForDocument(formats, document.Kind, document.FilePath ?? document.DisplayName)?.Id;
            format.Items.Clear();
            foreach (var f in formats)
            {
                format.Items.Add(new ComboBoxItem { Content = f.DisplayName, Tag = f.Id });
            }

            var index = formats.ToList().FindIndex(f => f.Id == selectedId);
            format.SelectedIndex = index >= 0 ? index : 0;
        }

        FillFormats();
        ExportFormatInfo Current() => formats[Math.Clamp(format.SelectedIndex, 0, formats.Count - 1)];

        var qualityRow = Row("Quality:", quality);
        var alphaRow = Row(string.Empty, alpha);
        var depthRow = Row("Bit depth:", depth);
        var depthNoteRow = Row(string.Empty, depthNote);
        var dpiRow = Row("Resolution:", dpi);
        var encryptRow = Row("Encrypt:", openPassword);
        var verifyRow = Row(string.Empty, verifyPassword);
        var embedRow = Row(string.Empty, embedText);
        var panel = new StackPanel { Spacing = 10, MinWidth = 400 };
        if (!isBatch)
        {
            panel.Children.Add(Row("Export As:", name));
        }
        else
        {
            panel.Children.Add(new TextBlock { Text = $"{batch.Count} documents will be exported to a folder you choose.", TextWrapping = TextWrapping.Wrap });
        }

        panel.Children.Add(Row("Format:", format));
        panel.Children.Add(hint);
        panel.Children.Add(qualityRow);
        panel.Children.Add(alphaRow);
        panel.Children.Add(depthRow);
        panel.Children.Add(depthNoteRow);
        panel.Children.Add(dpiRow);
        panel.Children.Add(encryptRow);
        panel.Children.Add(verifyRow);
        panel.Children.Add(embedRow);
        var hdrRow = Row("HDR:", hdr);
        hdrRow.Visibility = Visibility.Collapsed;
        panel.Children.Add(hdrRow);
        panel.Children.Add(Row("File Size:", estimate));

        CancellationTokenSource? estimateCts = null;
        async void UpdateEstimate()
        {
            estimateCts?.Cancel();
            estimateCts = new CancellationTokenSource();
            var ct = estimateCts.Token;
            try
            {
                await Task.Delay(250, ct).ConfigureAwait(true);
                estimate.Text = "Estimating…";
                var size = await export.EstimateSizeAsync(BuildSpec(document, Path.Combine(Path.GetTempPath(), "estimate" + Current().Extension)), ct).ConfigureAwait(true);
                estimate.Text = size > 0 ? FormatBytes(size) + (isBatch ? " (first document)" : string.Empty) : "—";
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogDebug(ex, "Export size estimate failed.");
                estimate.Text = "—";
            }
        }

        void UpdateOptions()
        {
            var f = Current();
            qualityRow.Visibility = f.SupportsQuality ? Visibility.Visible : Visibility.Collapsed;
            alphaRow.Visibility = f.SupportsAlpha ? Visibility.Visible : Visibility.Collapsed;
            depthRow.Visibility = f.BitDepths.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            dpiRow.Visibility = f.SupportsDpi ? Visibility.Visible : Visibility.Collapsed;
            encryptRow.Visibility = verifyRow.Visibility = f.IsPdf ? Visibility.Visible : Visibility.Collapsed;
            embedRow.Visibility = f.IsPdf && document.Kind == DocumentKind.Pdf ? Visibility.Visible : Visibility.Collapsed;
            depth.Items.Clear();
            foreach (var bits in f.BitDepths.Length > 0 ? f.BitDepths : [8])
            {
                depth.Items.Add(bits.ToString(CultureInfo.CurrentCulture) + "-bit");
            }

            depth.SelectedIndex = ExportDepth.PreferredIndex(f.BitDepths, sourceBits);
            UpdateDepthNote();
            UpdateHdr();
            UpdateEstimate();
        }

        // A 16-bit image that the selected format or depth rounds to 8 bits says so.
        void UpdateDepthNote()
        {
            var f = Current();
            depthNote.Text = ExportDepth.Note(sourceBits, f.BitDepths.Length > 0 ? f.BitDepths[Math.Clamp(depth.SelectedIndex, 0, f.BitDepths.Length - 1)] : 8) ?? string.Empty;
            depthNoteRow.Visibility = depthNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // M2: how the selected format keeps the image's HDR content (gain map, float pixels or SDR only).
        void UpdateHdr()
        {
            var f = Current();
            var bits = f.BitDepths.Length > 0 ? f.BitDepths[Math.Clamp(depth.SelectedIndex, 0, f.BitDepths.Length - 1)] : (int?)null;
            ExportHdrSupport support;
            try
            {
                support = export.GetHdrSupport(document, f.Id, bits);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogDebug(ex, "Export HDR support query failed.");
                support = ExportHdrSupport.NotApplicable;
            }

            hdr.Text = support switch
            {
                ExportHdrSupport.GainMap => "Kept: the gain map is written with the image (Ultra HDR).",
                ExportHdrSupport.FloatPixels => "Kept: the HDR image is written as floating-point pixels.",
                ExportHdrSupport.SdrOnly => "This format can’t store HDR. Highlights brighter than SDR white will be lost.",
                _ => string.Empty,
            };
            hdrRow.Visibility = support == ExportHdrSupport.NotApplicable ? Visibility.Collapsed : Visibility.Visible;
        }

        ExportJobSpec BuildSpec(PreviewDocument doc, string path)
        {
            var f = Current();
            var bits = f.BitDepths.Length > 0 ? f.BitDepths[Math.Clamp(depth.SelectedIndex, 0, f.BitDepths.Length - 1)] : 8;
            var encryption = f.IsPdf && openPassword.Password.Length > 0
                ? new PdfEncryptionOptions(openPassword.Password, null, PdfPermissions.All)
                : null;
            return new ExportJobSpec(
                doc,
                f.Id,
                path,
                Quality: quality.Value / 100.0,
                IncludeAlpha: f.SupportsAlpha && alpha.IsChecked == true,
                BitDepth: bits,
                Dpi: f.SupportsDpi && double.IsFinite(dpi.Value) ? dpi.Value : null,
                Encryption: encryption)
            {
                EmbedRecognizedText = f.IsPdf && doc.Kind == DocumentKind.Pdf && embedText.IsChecked == true,
            };
        }

        format.DropDownOpened += (_, _) =>
        {
            var altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
            if (altDown && !extended)
            {
                extended = true;
                formats = export.GetFormats(document.Kind, includeExtended: true);
                FillFormats();
            }
        };
        format.SelectionChanged += (_, _) => UpdateOptions();
        quality.ValueChanged += (_, _) => UpdateEstimate();
        alpha.Click += (_, _) => UpdateEstimate();
        depth.SelectionChanged += (_, _) =>
        {
            UpdateDepthNote();
            UpdateHdr();
            UpdateEstimate();
        };
        UpdateOptions();

        var dialog = new ContentDialog
        {
            Title = isBatch ? $"Export {batch.Count} Documents" : "Export",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = isBatch ? "Choose Folder…" : "Save…",
            CloseButtonText = "Cancel",
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (Current().IsPdf && openPassword.Password != verifyPassword.Password)
            {
                args.Cancel = true;
                estimate.Text = "The passwords don’t match.";
            }
        };

        var answer = await dialog.ShowSheetAsync(root).ConfigureAwait(true);
        estimateCts?.Cancel();
        if (answer != ContentDialogResult.Primary)
        {
            return;
        }

        var chosen = Current();
        if (!chosen.SupportsAlpha && batch.Any(d => d.Payload is ImageDocState { Frames.Count: > 0 } img && img.Frames[0].Format.HasAlphaChannel() && img.SourceHasAlpha))
        {
            if (!await host.ConfirmAlphaConversionAsync($"{chosen.DisplayName} can’t store transparency.").ConfigureAwait(true))
            {
                return;
            }

            if (formats.FirstOrDefault(f => string.Equals(f.Extension, ".png", StringComparison.OrdinalIgnoreCase)) is { } png)
            {
                format.SelectedIndex = formats.ToList().IndexOf(png);
                chosen = png;
            }
        }

        try
        {
            if (isBatch)
            {
                var folder = await host.PickFolderAsync().ConfigureAwait(true);
                if (folder is null)
                {
                    return;
                }

                var template = BuildSpec(document, Path.Combine(folder, "template" + chosen.Extension));
                var batchSpec = new BatchExportSpec(batch, chosen.Id, folder, template, FileNameConflictPolicy.AppendNumber);

                // PDFs with staged redactions are exported redacted; each item carries the scrubber's report.
                var result = await export.ExportBatchAsync(batchSpec, null, CancellationToken.None).ConfigureAwait(true);
                if (result.FailedCount > 0)
                {
                    var first = result.Items.First(i => i.Status is ExportStatus.Failed or ExportStatus.NotSupported);
                    await host.ShowMessageAsync($"{result.FailedCount} of {result.Items.Count} documents couldn’t be exported.", first.Message ?? first.Error?.Message ?? string.Empty).ConfigureAwait(true);
                }

                await ShowRedactionWarningsAsync(host, result.Items).ConfigureAwait(true);
                return;
            }

            var path = await host.PickSavePathAsync(string.IsNullOrWhiteSpace(name.Text) ? "Untitled" : name.Text.Trim(), chosen.Extension, chosen.DisplayName).ConfigureAwait(true);
            if (path is null)
            {
                return;
            }

            var spec = BuildSpec(document, path);
            var single = await export.ExportAsync(spec, null, CancellationToken.None).ConfigureAwait(true);
            if (!single.Succeeded)
            {
                await host.ShowMessageAsync($"“{Path.GetFileName(path)}” couldn’t be exported.", single.Message ?? single.Error?.Message ?? single.Status.ToString()).ConfigureAwait(true);
            }
            else
            {
                if (afterProtectedExport is not null && (spec.Encryption is not null || single.RedactionReport is not null))
                {
                    // Redacted or password-protected content written over a file: its plain history must not outlive it.
                    await afterProtectedExport(single.OutputPath ?? path).ConfigureAwait(true);
                }

                await ShowRedactionWarningsAsync(host, [single]).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "Export failed.");
            await host.ShowMessageAsync("The export failed.", ex.Message).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Tells the user when the redaction applied to an exported copy reported warnings or could not be verified (same
    /// wording as after a redaction save); the open document is unchanged either way.
    /// </summary>
    /// <param name="host">The shell host.</param>
    /// <param name="results">The export results (<see cref="ExportResult.RedactionReport"/>).</param>
    /// <returns>A task completing when the message sheet closes (immediately when there is nothing to report).</returns>
    private static async Task ShowRedactionWarningsAsync(IShellHost host, IReadOnlyList<ExportResult> results)
    {
        var flagged = results.Where(r => r.Succeeded && r.HasRedactionWarnings).ToArray();
        if (flagged.Length == 0 || DescribeRedactionWarnings(flagged[0].RedactionReport!) is not { } details)
        {
            return;
        }

        var file = flagged[0].OutputPath is { } output ? Path.GetFileName(output) : null;
        var body = (file is null || results.Count == 1 ? string.Empty : $"“{file}”:\n") + details
            + (flagged.Length > 1 ? $"\n…and {flagged.Length - 1} more exported file(s) reported redaction warnings." : string.Empty);
        await host.ShowMessageAsync("Redactions were applied with warnings.", body).ConfigureAwait(true);
    }

    /// <summary>Formats a byte count ("1.2 MB").</summary>
    /// <param name="bytes">The byte count.</param>
    /// <returns>The text.</returns>
    public static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        return unit == 0 ? $"{bytes:N0} bytes" : $"{value:0.#} {units[unit]}";
    }

    private static Grid Row(string label, FrameworkElement content)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["SheetLabelStyle"] });
        Grid.SetColumn(content, 1);
        content.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(content);
        return grid;
    }
}
