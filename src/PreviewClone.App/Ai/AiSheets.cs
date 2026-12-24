using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Vision;

namespace PreviewClone.App.Ai;

/// <summary>
/// The sheets of the on-device AI features (VISUAL-SPEC §8: top-centre sheets): the one-time model consent sheet, the
/// cancellable progress sheet, the summary sheet and plain messages.
/// </summary>
internal static class AiSheets
{
    /// <summary>
    /// Shows the one-time consent sheet for model downloads: every model's name, size, licence and source host, where it is
    /// stored and that images never leave the device. Buttons: Download / Not now.
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="models">The models that would be downloaded.</param>
    /// <returns><see langword="true"/> when the user chose Download.</returns>
    public static async Task<bool> ShowConsentAsync(XamlRoot root, IReadOnlyList<ModelDescriptor> models)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(models);
        var dialog = new ContentDialog
        {
            Title = "Download an on-device AI model?",
            Content = BuildConsentContent(models),
            PrimaryButtonText = "Download",
            CloseButtonText = "Not now",
            DefaultButton = ContentDialogButton.Close, // Enter never grants a download (consent is asked once)
        };
        return await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary;
    }

    /// <summary>Builds the body of the consent sheet (also used by the screenshot switch).</summary>
    /// <param name="models">The models.</param>
    /// <returns>The content.</returns>
    public static FrameworkElement BuildConsentContent(IReadOnlyList<ModelDescriptor> models)
    {
        var panel = new StackPanel { Spacing = 12, MaxWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = "A model gives cleaner edges for Remove Background and Copy Subject. It runs entirely on this PC: your images "
                + "never leave the device. The download happens once and is stored in your local app data; you can delete it "
                + "in Settings › General › On-device AI.",
            TextWrapping = TextWrapping.Wrap,
        });

        var list = new StackPanel { Spacing = 8 };
        foreach (var model in models)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new FontIcon { Glyph = "", FontSize = 20, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new Run { Text = model.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            text.Inlines.Add(new LineBreak());
            text.Inlines.Add(new Run { Text = $"{Views.Sheets.FormatBytes(model.SizeBytes)} · Licence {model.Licence} · from {model.Uri.Host}" });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            list.Children.Add(row);
        }

        panel.Children.Add(new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(8),
            Background = ThemeResources.Brush(panel, "CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeResources.Brush(panel, "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = list,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Not now keeps the built-in method (works offline, lower quality). You won’t be asked again.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeResources.Brush(panel, "SecondaryTextBrush"),
        });
        return panel;
    }

    /// <summary>
    /// Runs <paramref name="work"/> behind a progress sheet whose Cancel button cancels it; the sheet closes itself when the work
    /// ends. Exceptions other than cancellation propagate.
    /// </summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="title">The sheet title.</param>
    /// <param name="message">The explanation under the title.</param>
    /// <param name="work">The work; reports a 0–1 fraction (an unreported sheet shows an indeterminate bar).</param>
    /// <param name="ct">An outer cancellation token.</param>
    /// <returns><see langword="true"/> when the work completed, <see langword="false"/> when it was cancelled.</returns>
    public static async Task<bool> RunWithProgressAsync(XamlRoot root, string title, string message, Func<IProgress<double>, CancellationToken, Task> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(work);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bar = new ProgressBar { IsIndeterminate = true, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 12, 0, 0) };
        var percent = new TextBlock { FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
        var panel = new StackPanel { MaxWidth = 420 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(bar);
        panel.Children.Add(percent);
        var dialog = new ContentDialog { Title = title, Content = panel, CloseButtonText = "Cancel" };
        var finished = false;
        var progress = new Progress<double>(p =>
        {
            bar.IsIndeterminate = false;
            bar.Value = Math.Clamp(p, 0, 1);
            percent.Text = $"{Math.Clamp(p, 0, 1):P0}";
        });
        dialog.Opened += (_, _) =>
        {
            if (finished)
            {
                dialog.Hide();
            }
        };
        var task = Task.Run(() => work(progress, cts.Token), CancellationToken.None);
        _ = task.ContinueWith(_ => UiThread.Post(() =>
        {
            finished = true;
            dialog.Hide();
        }), TaskScheduler.Default);
        await dialog.ShowSheetAsync(root).ConfigureAwait(true);
        if (!task.IsCompleted)
        {
            await cts.CancelAsync().ConfigureAwait(true);
        }

        try
        {
            await task.ConfigureAwait(true);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Shows a message sheet with an OK button.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="title">The title.</param>
    /// <param name="message">The message.</param>
    /// <returns>A task.</returns>
    public static async Task ShowMessageAsync(XamlRoot root, string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 400, IsTextSelectionEnabled = true },
            CloseButtonText = "OK",
        };
        await dialog.ShowSheetAsync(root).ConfigureAwait(true);
    }

    /// <summary>Shows a generated summary with Copy / Done.</summary>
    /// <param name="root">The XAML root.</param>
    /// <param name="summary">The summary text.</param>
    /// <param name="copy">Copies the text to the clipboard.</param>
    /// <returns>A task.</returns>
    public static async Task ShowSummaryAsync(XamlRoot root, string summary, Action<string> copy)
    {
        var dialog = new ContentDialog
        {
            Title = "Summary",
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, MaxWidth = 440, IsTextSelectionEnabled = true },
            },
            PrimaryButtonText = "Copy",
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowSheetAsync(root).ConfigureAwait(true) == ContentDialogResult.Primary)
        {
            copy(summary);
        }
    }
}
