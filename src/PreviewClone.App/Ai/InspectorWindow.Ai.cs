using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Ai;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using Windows.System;

namespace PreviewClone.App.Views;

/// <summary>
/// The on-device AI parts of the Inspector (M3-DESIGN §3, §5): the editable Alt Text field for images and for a selected PDF
/// image object (Generate when Tier 1 image description is ready, otherwise typed by hand) and the Live Text group with the
/// recognised language and tier of the page or frame on screen.
/// </summary>
internal sealed partial class InspectorWindow
{
    private const string AltTextLabel = "Alt Text";
    private IServiceProvider? _aiServices;
    private LiveTextController? _liveText;
    private TextBox? _altTextBox;
    private CancellationTokenSource? _aiLoad;
    private CancellationTokenSource? _generate;
    private bool _aiRefreshPending;
    private bool _altTextShown;

    /// <summary>Gets or sets the Live Text controller of the owning window (selected PDF image, text layers).</summary>
    internal LiveTextController? LiveText
    {
        get => _liveText;
        set
        {
            _liveText = value;
            RefreshAi();
        }
    }

    private AiShell? Ai => _aiServices?.GetService<AiShell>();

    /// <summary>Scrolls the Inspector to its last group (screenshot switch <c>--ai inspector</c>: the Live Text rows).</summary>
    internal void ScrollToAiSections()
    {
        if (_content.Parent is ScrollViewer scroller)
        {
            void Scroll(object? sender, object e)
            {
                scroller.LayoutUpdated -= Scroll;
                scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: true);
            }

            scroller.LayoutUpdated += Scroll;
            scroller.InvalidateArrange();
        }
    }

    /// <summary>
    /// Re-renders the General tab after a Live Text layer arrived, the selected PDF image changed or AI readiness changed.
    /// Deferred while the Alt Text field has focus or a description is being generated, so typing is never interrupted.
    /// </summary>
    public void RefreshAi() => UiThread.Post(() =>
    {
        if (_document is null || _selectedTab is not (null or InspectorTab.General))
        {
            return;
        }

        if (_generate is not null || _altTextBox is { FocusState: not FocusState.Unfocused })
        {
            _aiRefreshPending = true;
            return;
        }

        ShowTab();
    });

    /// <summary>Resets the per-render AI state (ShowTab start).</summary>
    private void BeginAiRender()
    {
        _aiLoad?.Cancel();
        _aiLoad?.Dispose();
        _aiLoad = new CancellationTokenSource();
        _altTextBox = null;
        _altTextShown = false;
        _aiRefreshPending = false;
    }

    /// <summary>Returns the editor row that replaces a provider's read-only Alt Text field of an image, or <see langword="null"/>.</summary>
    private FrameworkElement? BuildAiFieldRow(PreviewDocument doc, InspectorField field)
    {
        if (doc.Kind != DocumentKind.Image || !string.Equals(field.Label, AltTextLabel, StringComparison.Ordinal) || _altTextShown)
        {
            return null;
        }

        _altTextShown = true;
        return ImageAltTextRow(doc, field.IsEditable);
    }

    /// <summary>Appends the AI groups of the General tab: the selected PDF image's alt text and the Live Text status.</summary>
    private void AppendAiSections(PreviewDocument doc)
    {
        if (_selectedTab is not (null or InspectorTab.General))
        {
            return;
        }

        if (doc.Kind == DocumentKind.Image && !_altTextShown)
        {
            AddAiGroup("Accessibility");
            _content.Children.Add(ImageAltTextRow(doc, editable: !doc.IsReadOnly));
        }

        if (doc.Kind == DocumentKind.Pdf && _liveText?.SelectedImageObject is { } image)
        {
            AddAiGroup("Selected Image");
            AddAiRow("Pixels", string.Format(CultureInfo.CurrentCulture, "{0} × {1}", image.PixelWidth, image.PixelHeight));
            AddAiRow("Page", (image.Ref.PageIndex + 1).ToString(CultureInfo.CurrentCulture));
            AddAiRow("Transparency", image.HasSoftMask ? "Soft mask" : "None");
            _content.Children.Add(PdfAltTextRow(doc, image));
        }

        if (doc.Kind is DocumentKind.Image or DocumentKind.Pdf)
        {
            AddLiveTextGroup(doc);
        }
    }

    private void AddLiveTextGroup(PreviewDocument doc)
    {
        AddAiGroup("Live Text");
        var preferences = _aiServices?.GetService<IPreferencesStore>();
        if (preferences?.Current.LiveTextEnabled == false)
        {
            AddAiRow("Status", "Off (Settings › General)");
            return;
        }

        var layer = _liveText?.GetVisibleLayer();
        if (layer is null)
        {
            AddAiRow("Status", _liveText is null ? "Not available" : "Reading text…");
            return;
        }

        if (layer.IsEmpty)
        {
            var readiness = Ai?.GetCached(VisionCapability.TextRecognition);
            AddAiRow("Status", readiness is { IsReady: false } ? $"No text recognised. {AiShell.Describe(readiness)}" : "No text found");
            return;
        }

        var words = layer.Lines.Sum(l => l.Words.Count);
        var source = layer.Source switch
        {
            TextLayerSource.Native => "Document text",
            TextLayerSource.Mixed => "Document text and recognised text",
            _ => "Recognised text",
        };
        AddAiRow("Text", string.Format(CultureInfo.CurrentCulture, "{0} ({1:N0} words)", source, words));
        if (layer.Source != TextLayerSource.Native)
        {
            AddAiRow("Language", LanguageName(layer.LanguageTag));
            AddAiRow("Recognition", AiShell.TierName(layer.Tier));
        }
    }

    private static string LanguageName(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return "Unknown";
        }

        try
        {
            var culture = CultureInfo.GetCultureInfo(tag);
            return $"{culture.DisplayName} ({tag})";
        }
        catch (CultureNotFoundException)
        {
            return tag;
        }
    }

    // ---------------------------------------------------------------- Alt Text

    private FrameworkElement ImageAltTextRow(PreviewDocument doc, bool editable)
    {
        var canGenerate = Ai?.IsReady(VisionCapability.ImageDescription) == true && doc.Payload is ImageDocState { Frames.Count: > 0 };
        var note = doc.IsReadOnly
            ? "The document is locked."
            : editable ? "Saved with the image (XMP accessibility alt text)." : "This file format can’t store alt text.";
        return AltTextRow(
            doc.Metadata.AltText,
            editable && !doc.IsReadOnly,
            note,
            async value =>
            {
                if (!string.Equals(ImageAltTextCommand.Normalize(value), ImageAltTextCommand.Normalize(doc.Metadata.AltText), StringComparison.Ordinal))
                {
                    await doc.UndoStack.ExecuteAsync(new ImageAltTextCommand(doc, value)).ConfigureAwait(true);
                }

                return null;
            },
            canGenerate ? ct => DescribeFrameAsync(doc, ct) : null);
    }

    private async Task<string> DescribeFrameAsync(PreviewDocument doc, CancellationToken ct)
    {
        if (Ai is not { } ai || doc.Payload is not ImageDocState { Frames.Count: > 0 } image)
        {
            return string.Empty;
        }

        var frame = image.Frames[Math.Clamp(doc.ViewState.ActiveIndex, 0, image.Frames.Count - 1)];
        return await Task.Run(() => ai.Vision.DescribeImageAsync(frame, ct), ct).ConfigureAwait(true);
    }

    private FrameworkElement PdfAltTextRow(PreviewDocument doc, PdfImageObjectInfo image)
    {
        var service = _aiServices?.GetService<IPdfAltTextService>();
        var handle = _aiServices?.GetService<EngineServices>()?.GetPdfHandle(doc);
        if (service is null || handle is null)
        {
            return AltTextRow(null, false, "Alt text for PDF images is not available.", null, null);
        }

        var canGenerate = Ai?.IsReady(VisionCapability.ImageDescription) == true && _aiServices?.GetService<IPdfImageObjectEditor>() is not null;
        string? current = null;
        var row = AltTextRow(
            null,
            false,
            "Reading the document structure…",
            async value =>
            {
                var normalized = ImageAltTextCommand.Normalize(value);
                if (string.Equals(normalized, current, StringComparison.Ordinal))
                {
                    return null;
                }

                try
                {
                    await doc.UndoStack.ExecuteAsync(new PdfAltTextCommand(service, handle, image.Ref, current, normalized)).ConfigureAwait(true);
                    current = normalized;
                    return null;
                }
                catch (InvalidOperationException ex)
                {
                    return ex.Message;
                }
            },
            canGenerate ? async ct =>
            {
                var editor = _aiServices!.GetRequiredService<IPdfImageObjectEditor>();
                var pixels = await editor.ReadImageAsync(handle, image.Ref, ct).ConfigureAwait(true);
                return Ai is { } ai ? await Task.Run(() => ai.Vision.DescribeImageAsync(pixels, ct), ct).ConfigureAwait(true) : string.Empty;
            }
            : null);
        _ = LoadPdfAltTextAsync(service, handle, image, row, _aiLoad!.Token, value => current = value);
        return row;
    }

    private async Task LoadPdfAltTextAsync(IPdfAltTextService service, IPdfDocumentHandle handle, PdfImageObjectInfo image, FrameworkElement row, CancellationToken ct, Action<string?> loaded)
    {
        var parts = (AltTextParts)row.Tag;
        try
        {
            if (!await service.IsTaggedAsync(handle, ct).ConfigureAwait(true))
            {
                parts.Note.Text = "Alt text needs a tagged PDF. This document has no structure tree, so alt text can’t be attached to its images.";
                parts.Box.PlaceholderText = "Not available for untagged PDFs";
                parts.Generate.Visibility = Visibility.Collapsed;
                return;
            }

            var text = await service.GetFigureAltTextAsync(handle, image.Ref, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            loaded(ImageAltTextCommand.Normalize(text));
            parts.Box.Text = text ?? string.Empty;
            parts.Box.IsEnabled = _document is { IsReadOnly: false };
            parts.Generate.IsEnabled = parts.Box.IsEnabled;
            parts.Note.Text = image.Mcid is null
                ? "This image has no marked-content id; it may not belong to a figure."
                : "Saved in the document structure (/Alt of the figure).";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Reading the alt text of a PDF image failed.");
            parts.Note.Text = "The alt text couldn’t be read.";
        }
    }

    /// <summary>The controls of one Alt Text row (kept in the row's <see cref="FrameworkElement.Tag"/>).</summary>
    private sealed record AltTextParts(TextBox Box, Button Generate, TextBlock Note);

    /// <summary>
    /// Builds an Alt Text row: a wrapping text box committed on Enter or when focus leaves, an optional Generate button with a
    /// progress ring (Esc or a second click cancels), and a note under it.
    /// </summary>
    /// <param name="value">The current alt text.</param>
    /// <param name="editable">Whether the text can be edited now.</param>
    /// <param name="note">The note under the field.</param>
    /// <param name="commit">Commits a value; returns an error message to show, or <see langword="null"/>.</param>
    /// <param name="generate">Generates a description, or <see langword="null"/> when Tier 1 image description is not ready.</param>
    private FrameworkElement AltTextRow(string? value, bool editable, string note, Func<string, Task<string?>>? commit, Func<CancellationToken, Task<string>>? generate)
    {
        var row = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Secondary(AltTextLabel);
        label.HorizontalAlignment = HorizontalAlignment.Right;
        label.TextAlignment = TextAlignment.Right;
        label.Margin = new Thickness(0, 6, 0, 0);
        row.Children.Add(label);

        var box = new TextBox
        {
            Text = value ?? string.Empty,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            MinHeight = 56,
            MaxLength = 1000,
            FontSize = 12,
            IsEnabled = editable,
            PlaceholderText = generate is null ? "Describe the image for people using a screen reader" : "Describe the image, or use Generate",
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, AltTextLabel);
        var generateButton = new Button
        {
            Content = "Generate",
            FontSize = 12,
            Padding = new Thickness(10, 3, 10, 4),
            Visibility = generate is null ? Visibility.Collapsed : Visibility.Visible,
            IsEnabled = editable,
        };
        ToolTipService.SetToolTip(generateButton, "Describe the image with on-device AI (NPU)");
        var ring = new ProgressRing { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
        var noteText = Secondary(note);
        noteText.TextWrapping = TextWrapping.Wrap;
        noteText.FontSize = 11;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(generateButton);
        actions.Children.Add(ring);
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(box);
        if (generate is not null)
        {
            stack.Children.Add(actions);
        }

        stack.Children.Add(noteText);
        Grid.SetColumn(stack, 1);
        row.Children.Add(stack);
        row.Tag = new AltTextParts(box, generateButton, noteText);
        _altTextBox = box;

        var committing = false;
        async Task CommitAsync()
        {
            if (commit is null || committing || !box.IsEnabled)
            {
                return;
            }

            committing = true;
            try
            {
                if (await commit(box.Text).ConfigureAwait(true) is { } error)
                {
                    noteText.Text = error;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Saving the alt text failed.");
                noteText.Text = "The alt text couldn’t be saved: " + ex.Message;
            }
            finally
            {
                committing = false;
            }
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                _ = CommitAsync();
            }
        };
        box.LostFocus += async (_, _) =>
        {
            await CommitAsync().ConfigureAwait(true);
            if (_aiRefreshPending && _generate is null)
            {
                _aiRefreshPending = false;
                ShowTab();
            }
        };

        if (generate is not null)
        {
            generateButton.Click += async (_, _) =>
            {
                if (_generate is { } running)
                {
                    running.Cancel();
                    return;
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_aiLoad?.Token ?? CancellationToken.None);
                _generate = cts;
                generateButton.Content = "Cancel";
                ring.Visibility = Visibility.Visible;
                ring.IsActive = true;
                box.IsEnabled = false;
                try
                {
                    var text = (await generate(cts.Token).ConfigureAwait(true)).Trim();
                    if (text.Length > 0)
                    {
                        box.Text = text;
                        box.IsEnabled = true;
                        await CommitAsync().ConfigureAwait(true);
                    }
                    else
                    {
                        noteText.Text = "No description was generated.";
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning(ex, "Generating alt text failed.");
                    noteText.Text = "The description couldn’t be generated: " + ex.Message;
                }
                finally
                {
                    _generate = null;
                    generateButton.Content = "Generate";
                    ring.IsActive = false;
                    ring.Visibility = Visibility.Collapsed;
                    box.IsEnabled = editable || box.IsEnabled;
                    if (_aiRefreshPending && box.FocusState == FocusState.Unfocused)
                    {
                        _aiRefreshPending = false;
                        ShowTab();
                    }
                }
            };
        }

        return row;
    }

    private void AddAiGroup(string title)
        => _content.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 10, 0, 2) });

    private void AddAiRow(string label, string value)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var name = Secondary(label);
        name.HorizontalAlignment = HorizontalAlignment.Right;
        name.TextAlignment = TextAlignment.Right;
        row.Children.Add(name);
        var text = new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        _content.Children.Add(row);
    }
}
