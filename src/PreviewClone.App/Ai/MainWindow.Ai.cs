using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PreviewClone.App.Ai;
using PreviewClone.App.Hosting;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;
using Windows.System;

namespace PreviewClone.App;

/// <summary>
/// Milestone 3 on-device AI in the main window (M3-DESIGN §2–§5, §9): Live Text, Remove Background (toolbar capsule and
/// Tools menu; images and a selected PDF image object), Copy Subject (Edit menu with a click-point prompt, context menu),
/// Summarize with AI (Tier 1 only), readiness tooltips, the busy shimmer and Esc cancellation.
/// </summary>
public sealed partial class MainWindow
{
    private AiShell? _ai;
    private LiveTextController? _liveText;
    private CancellationTokenSource? _aiOperation;
    private string? _aiOperationName;
    private PdfImageObjectInfo? _inspectedImage;

    /// <summary>Gets the Live Text controller of this window, or <see langword="null"/> when no text-layer provider is registered.</summary>
    internal LiveTextController? LiveText => _liveText;

    /// <summary>Gets a value indicating whether an AI operation (Remove Background, Copy Subject, Summarize) is running.</summary>
    internal bool IsAiBusy => _aiOperation is not null;

    private void InitializeAi()
    {
        _ai = _services.GetService<AiShell>();
        if (_canvas is not null && _services.GetService<ITextLayerProvider>() is { } provider)
        {
            var engines = _services.GetRequiredService<EngineServices>();
            _liveText = new LiveTextController(
                _canvas,
                provider,
                _services.GetRequiredService<IPreferencesStore>(),
                _services.GetService<IPdfImageObjectEditor>(),
                engines.GetPdfHandle,
                _services.GetRequiredService<ILogger<LiveTextController>>())
            {
                IsInputAllowed = () => !IsVersionHistoryOpen && ViewModel.Markup.ToolState.Tool is MarkupTool.None or MarkupTool.TextSelection,
                ExtendContextMenu = AddCopySubjectItems,
            };
            _liveText.SelectionChanged += (_, _) =>
            {
                UpdateAiChrome();
                if (!Equals(_inspectedImage, _liveText.SelectedImageObject))
                {
                    // Only the selected PDF image matters to the Inspector (not every text-selection step).
                    _inspectedImage = _liveText.SelectedImageObject;
                    _inspector?.RefreshAi();
                }
            };
            _liveText.LayersChanged += (_, _) => _inspector?.RefreshAi();
            _liveText.SetDocument(ViewModel.ActiveDocument);
        }

        ViewModel.ActiveDocumentChanged += (_, _) =>
        {
            CancelAiOperation();
            _liveText?.SetDocument(ViewModel.ActiveDocument);
            UpdateAiChrome();
        };
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModels.ShellViewModel.CanEdit) or nameof(ViewModels.ShellViewModel.IsReadOnly) or nameof(ViewModels.ShellViewModel.HasDocument) or nameof(ViewModels.ShellViewModel.IsImage))
            {
                UpdateAiChrome();
            }
        };
        if (_ai is not null)
        {
            _ai.Changed += (_, _) => Helpers.UiThread.Post(() =>
            {
                UpdateAiChrome();
                _inspector?.RefreshAi();
            });
        }

        AccelIf(VirtualKey.C, VirtualKeyModifiers.Control, () => !IsTextInputFocused() && _liveText?.CopySelection() == true);
        AccelIf(VirtualKey.A, VirtualKeyModifiers.Control, () =>
        {
            if (IsTextInputFocused() || IsVersionHistoryOpen)
            {
                return false;
            }

            if (_liveText?.SelectAllOnImage() != true)
            {
                Run(ViewModel.SelectAllCommand);
            }

            return true;
        });
        AccelIf(VirtualKey.Escape, VirtualKeyModifiers.None, () =>
        {
            if (_aiOperation is not null)
            {
                CancelAiOperation();
                return true;
            }

            if (_canvas?.IsPickArmed == true && _copySubjectArmed)
            {
                DisarmCopySubject();
                return true;
            }

            return !IsTextInputFocused() && _liveText?.ClearSelection() == true;
        });
        UpdateAiChrome();
    }

    /// <summary>Adds a keyboard accelerator whose handler decides whether it consumed the key.</summary>
    private void AccelIf(VirtualKey key, VirtualKeyModifiers modifiers, Func<bool> action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            try
            {
                args.Handled = action();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "The {Key} shortcut failed.", key);
            }
        };
        RootGrid.KeyboardAccelerators.Add(accelerator);
    }

    private bool IsTextInputFocused()
        => RootGrid.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox or PasswordBox or NumberBox or RichEditBox or AutoSuggestBox;

    // ---------------------------------------------------------------- chrome

    /// <summary>Updates the Remove Background capsule (enabled per readiness, reason tooltip, shimmer while busy).</summary>
    private void UpdateAiChrome()
    {
        var busy = _aiOperation is not null;
        var (enabled, reason) = RemoveBackgroundState();
        RemoveBackgroundButton.IsEnabled = busy || enabled;
        RemoveBackgroundShimmer.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RemoveBackgroundShimmer.IsIndeterminate = busy;
        var tip = busy ? $"{_aiOperationName} Press Esc to cancel." : enabled ? $"Remove Background — {reason}" : $"Remove Background — {reason}";
        ToolTipService.SetToolTip(RemoveBackgroundHost, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RemoveBackgroundButton, busy ? "Cancel Remove Background" : "Remove Background");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(RemoveBackgroundButton, tip);
    }

    /// <summary>Whether Remove Background can run now, with the readiness / selection reason for the tooltip.</summary>
    private (bool Enabled, string Reason) RemoveBackgroundState()
    {
        var doc = ViewModel.ActiveDocument;
        var readiness = _ai?.GetCached(VisionCapability.ForegroundExtraction);
        if (_ai is null)
        {
            return (false, "on-device AI is not available.");
        }

        if (readiness is { IsReady: false })
        {
            return (false, AiShell.Describe(readiness));
        }

        if (doc is null)
        {
            return (false, "open an image or select an image in a PDF.");
        }

        if (doc.IsReadOnly)
        {
            return (false, "the document is locked.");
        }

        var tier = readiness is null ? "checking on-device AI…" : AiShell.Describe(readiness);
        return doc.Kind switch
        {
            DocumentKind.Image when _services.GetRequiredService<EngineServices>().ImageEdits is not null => (true, tier),
            DocumentKind.Pdf when _liveText?.SelectedImageObject is not null && _services.GetService<IPdfImageObjectEditor>() is not null => (true, tier),
            DocumentKind.Pdf => (false, "click an image on the page to select it first."),
            _ => (false, "not available for this document."),
        };
    }

    /// <summary>Builds the Tools-menu Remove Background item (enabled per readiness, reason tooltip).</summary>
    private MenuFlyoutItem RemoveBackgroundMenuItem()
    {
        var (enabled, reason) = RemoveBackgroundState();
        var item = Item(_aiOperation is not null ? "Cancel Remove Background" : "Remove Background", () => RunGuarded(RemoveBackgroundAsync, "Remove Background"), enabled: enabled || _aiOperation is not null);
        ToolTipService.SetToolTip(item, reason);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(item, reason);
        return item;
    }

    /// <summary>Builds the Edit-menu Copy Subject item.</summary>
    private MenuFlyoutItem CopySubjectMenuItem()
    {
        var doc = ViewModel.ActiveDocument;
        var readiness = _ai?.GetCached(VisionCapability.ObjectExtraction);
        var enabled = _ai is not null && doc?.Kind is DocumentKind.Image or DocumentKind.Pdf && readiness is not { IsReady: false };
        var reason = doc is null ? "Open an image or a PDF." : readiness is { IsReady: false } ? AiShell.Describe(readiness) : "Click the subject to copy it with a transparent background.";
        var item = Item("Copy Subject", ArmCopySubject, enabled: enabled);
        ToolTipService.SetToolTip(item, reason);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(item, reason);
        return item;
    }

    /// <summary>Builds the Tools-menu Summarize item: enabled only when Tier 1 text summarization is ready.</summary>
    private MenuFlyoutItem SummarizeMenuItem()
    {
        var readiness = _ai?.GetCached(VisionCapability.TextSummarization);
        var enabled = readiness is { IsReady: true } && ViewModel.HasDocument;
        var reason = readiness is { IsReady: true }
            ? (ViewModel.HasDocument ? "Summarize the selected text or the document with on-device AI." : "Open a document to summarize.")
            : AiShell.Describe(readiness ?? new VisionReadiness(VisionCapability.TextSummarization, VisionTier.Unavailable, false, "Checking on-device AI…"));
        var item = Item("Summarize with AI…", () => RunGuarded(SummarizeAsync, "Summarize"), enabled: enabled);
        ToolTipService.SetToolTip(item, reason);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(item, reason);
        return item;
    }

    private void OnRemoveBackgroundClick(object sender, RoutedEventArgs e) => RunGuarded(RemoveBackgroundAsync, "Remove Background");

    // ---------------------------------------------------------------- operations

    private CancellationToken BeginAiOperation(string name)
    {
        CancelAiOperation();
        _aiOperation = new CancellationTokenSource();
        _aiOperationName = name;
        UpdateAiChrome();
        return _aiOperation.Token;
    }

    private void EndAiOperation(CancellationToken token)
    {
        if (_aiOperation is { } cts && cts.Token == token)
        {
            _aiOperation = null;
            _aiOperationName = null;
            cts.Dispose();
            UpdateAiChrome();
        }
    }

    private void CancelAiOperation()
    {
        if (_aiOperation is { } cts)
        {
            _aiOperation = null;
            _aiOperationName = null;
            cts.Cancel();
            UpdateAiChrome();
        }
    }

    /// <summary>
    /// Remove Background (M3-DESIGN §4): the consent sheet (once) → the alpha guardrail (JPEG/BMP… → Convert to PNG / Cancel)
    /// → extraction off the UI thread with the capsule shimmer (Esc cancels) → one undoable command. On a PDF the selected
    /// image object is replaced with the cut-out and an /SMask.
    /// </summary>
    private async Task RemoveBackgroundAsync() => await RemoveBackgroundAsync(askConsent: true);

    private async Task RemoveBackgroundAsync(bool askConsent)
    {
        if (_aiOperation is not null)
        {
            CancelAiOperation();
            return;
        }

        if (_ai is null || ViewModel.ActiveDocument is not { } doc || RootGrid.XamlRoot is not { } root || !RemoveBackgroundState().Enabled)
        {
            return;
        }

        var readiness = askConsent
            ? await _ai.PrepareAsync(VisionCapability.ForegroundExtraction, root)
            : await _ai.GetReadinessAsync(VisionCapability.ForegroundExtraction);
        if (!readiness.IsReady || !ReferenceEquals(doc, ViewModel.ActiveDocument))
        {
            return;
        }

        var engines = _services.GetRequiredService<EngineServices>();
        if (doc.Kind == DocumentKind.Image)
        {
            if (engines.ImageEdits is not { } edits)
            {
                return;
            }

            var convert = false;
            var decision = engines.AlphaGuardrail.Evaluate(doc, CommandCategory.Raster, introducesTransparency: true);
            if (decision.IsConversionRequired)
            {
                if (!await Views.Sheets.ConfirmAlphaConversionAsync(root, decision.Reason ?? "This image format can’t store transparency.")
                    || !ReferenceEquals(doc, ViewModel.ActiveDocument))
                {
                    return;
                }

                convert = true;
            }

            var token = BeginAiOperation("Removing the background…");
            try
            {
                var frame = _liveText?.FrameIndex(doc) ?? 0;
                var pixels = FrameOf(doc, frame);
                var result = await edits.CreateRemoveBackgroundAsync(doc, _ai.Vision, frame, convert, ForegroundOptions.Default, token);
                if (result.Command is { } command && !token.IsCancellationRequested)
                {
                    await doc.UndoStack.WhenIdleAsync(token);
                    if (!ReferenceEquals(pixels, FrameOf(doc, frame)))
                    {
                        throw new InvalidOperationException(ChangedMeanwhile); // The cut-out would not fit the turned or cropped picture.
                    }

                    // Multi-frame images: undo and redo show the frame whose background was removed.
                    await doc.UndoStack.ExecuteAsync(PreviewClone.App.Overlay.ImageFrameMarkup.ScopeToFrame(doc, command, frame));
                    _logger.LogInformation("Removed the background of \"{Name}\" (tier {Tier}).", doc.DisplayName, readiness.Tier);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Remove Background was cancelled.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Remove Background failed.");
                await AiSheets.ShowMessageAsync(root, "The background couldn’t be removed", ex.Message);
            }
            finally
            {
                EndAiOperation(token);
            }

            return;
        }

        if (doc.Kind == DocumentKind.Pdf && _liveText?.SelectedImageObject is { } image && engines.GetPdfHandle(doc) is { } handle
            && _services.GetService<IPdfImageObjectEditor>() is { } editor)
        {
            var token = BeginAiOperation("Removing the background of the selected image…");
            var before = doc.UndoStack.GetCurrentSavePoint();
            try
            {
                var pixels = await editor.ReadImageAsync(handle, image.Ref, token);
                var mask = await Task.Run(() => _ai.Vision.ExtractForegroundAsync(pixels, ForegroundOptions.Default, token), token);
                var cut = await Task.Run(() => SubjectCutout.Apply(pixels, mask), token);
                token.ThrowIfCancellationRequested();
                await doc.UndoStack.WhenIdleAsync(token);
                if (doc.UndoStack.GetCurrentSavePoint() != before)
                {
                    throw new InvalidOperationException(ChangedMeanwhile); // The image can be on another page or gone.
                }

                var provider = _services.GetService<ITextLayerProvider>();
                var command = new PdfImageReplaceCommand(editor, handle, image.Ref, cut, () => Helpers.UiThread.Post(() =>
                {
                    provider?.Invalidate(doc, image.Ref.PageIndex);
                    _canvas?.Invalidate();
                }));
                await doc.UndoStack.ExecuteAsync(command);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Remove Background was cancelled.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Remove Background on a PDF image failed.");
                await AiSheets.ShowMessageAsync(root, "The background couldn’t be removed", ex.Message);
            }
            finally
            {
                EndAiOperation(token);
            }
        }
    }

    private const string ChangedMeanwhile = "The document was edited while the background was being removed. Try again.";

    private static ImageFrameBuffer? FrameOf(PreviewDocument doc, int frame)
        => doc.Payload is ImageDocState image && frame >= 0 && frame < image.Frames.Count ? image.Frames[frame] : null;

    private bool _copySubjectArmed;

    /// <summary>Edit › Copy Subject: arms a click-point prompt ("click the subject"); Esc disarms.</summary>
    private void ArmCopySubject()
    {
        if (_canvas is null || ViewModel.ActiveDocument is null)
        {
            return;
        }

        _copySubjectArmed = true;
        AiHintBar.Title = "Copy Subject";
        AiHintBar.Message = "Click the subject you want to copy. Press Esc to cancel.";
        AiHintBar.IsOpen = true;
        _canvas.SetPagePickHandler((page, point) =>
        {
            DisarmCopySubject();
            RunGuarded(() => CopySubjectAsync(page, point), "Copy Subject");
            return true;
        });
    }

    private void DisarmCopySubject()
    {
        _copySubjectArmed = false;
        _canvas?.SetPagePickHandler(null);
        AiHintBar.IsOpen = false;
    }

    private void AddCopySubjectItems(MenuFlyout flyout, int page, PointD point)
    {
        if (_ai is null || ViewModel.ActiveDocument is not { Kind: DocumentKind.Image or DocumentKind.Pdf })
        {
            return;
        }

        var readiness = _ai.GetCached(VisionCapability.ObjectExtraction);
        flyout.Items.Add(new MenuFlyoutSeparator());
        var copySubject = new MenuFlyoutItem { Text = "Copy Subject", Icon = new FontIcon { Glyph = "" }, IsEnabled = readiness is not { IsReady: false } };
        ToolTipService.SetToolTip(copySubject, readiness is { IsReady: false } ? AiShell.Describe(readiness) : "Copies the subject under the pointer with a transparent background");
        copySubject.Click += (_, _) => RunGuarded(() => CopySubjectAsync(page, point), "Copy Subject");
        flyout.Items.Add(copySubject);
        var (canRemove, _) = RemoveBackgroundState();
        if (canRemove)
        {
            var remove = new MenuFlyoutItem { Text = "Remove Background" };
            remove.Click += (_, _) => RunGuarded(RemoveBackgroundAsync, "Remove Background");
            flyout.Items.Add(remove);
        }
    }

    /// <summary>
    /// Copy Subject (M3-DESIGN §4): object extraction with the click point as prompt (images: the frame; PDFs: the rendered
    /// page at 2× so any region works) → clipboard PNG with alpha + bitmap.
    /// </summary>
    /// <param name="page">The page (0 / frame for images).</param>
    /// <param name="point">The prompt point in document space, or <see langword="null"/> for the whole foreground.</param>
    /// <returns>A task.</returns>
    internal async Task CopySubjectAsync(int page, PointD? point)
    {
        if (_ai is null || ViewModel.ActiveDocument is not { } doc || RootGrid.XamlRoot is not { } root)
        {
            return;
        }

        var readiness = await _ai.PrepareAsync(VisionCapability.ObjectExtraction, root);
        if (!readiness.IsReady || !ReferenceEquals(doc, ViewModel.ActiveDocument))
        {
            return;
        }

        var token = BeginAiOperation("Copying the subject…");
        try
        {
            if (await SubjectCopier.CutAsync(_ai.Vision, _services.GetRequiredService<EngineServices>(), doc, page, _liveText?.FrameIndex(doc) ?? 0, point, token) is not { } result)
            {
                return;
            }

            var cut = result.Picture;
            await ClipboardWriter.SetImageAsync(cut);
            _logger.LogInformation("Copied a {Width}×{Height} subject (tier {Tier}).", cut.Width, cut.Height, result.Tier);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Copy Subject was cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Copy Subject failed.");
            await AiSheets.ShowMessageAsync(root, "The subject couldn’t be copied", ex.Message);
        }
        finally
        {
            EndAiOperation(token);
        }
    }

    /// <summary>Summarize with AI (Tier 1 only): the Live Text selection, or the document's text (native + recognised).</summary>
    private async Task SummarizeAsync()
    {
        if (_ai is null || ViewModel.ActiveDocument is not { } doc || RootGrid.XamlRoot is not { } root || !_ai.IsReady(VisionCapability.TextSummarization))
        {
            return;
        }

        var text = _liveText?.SelectedText ?? string.Empty;
        if (text.Length == 0)
        {
            text = await CollectDocumentTextAsync(doc, 12000);
            if (!ReferenceEquals(doc, ViewModel.ActiveDocument))
            {
                return; // The text layers read last would be those of another document.
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            await AiSheets.ShowMessageAsync(root, "Nothing to summarize", "This document has no text that could be read or recognised.");
            return;
        }

        string? summary = null;
        var token = BeginAiOperation("Summarizing…");
        try
        {
            await AiSheets.RunWithProgressAsync(root, "Summarizing", "The summary is generated on this PC.", async (_, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
                summary = await _ai.Vision.SummarizeAsync(text, linked.Token).ConfigureAwait(false);
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Summarize failed.");
            await AiSheets.ShowMessageAsync(root, "The summary couldn’t be created", ex.Message);
        }
        finally
        {
            EndAiOperation(token);
        }

        if (!string.IsNullOrWhiteSpace(summary))
        {
            await AiSheets.ShowSummaryAsync(root, summary, ClipboardWriter.SetText);
        }
    }

    private async Task<string> CollectDocumentTextAsync(PreviewDocument doc, int maxCharacters)
    {
        var builder = new System.Text.StringBuilder();
        var count = doc.Payload is PdfDocState pdf ? pdf.PageCount : 1;
        for (var page = 0; page < count && builder.Length < maxCharacters && ReferenceEquals(doc, ViewModel.ActiveDocument); page++)
        {
            var layer = _liveText is null ? null : await _liveText.WaitForLayerAsync(doc.Kind == DocumentKind.Image ? _liveText.FrameIndex(doc) : page);
            if (layer is { IsEmpty: false })
            {
                builder.AppendLine(layer.Text);
            }
            else if (RedactionTextFilter.BoxesForPage(doc, page).Count == 0 && _services.GetRequiredService<EngineServices>().GetPdfHandle(doc) is { } handle)
            {
                builder.AppendLine(await handle.GetPageTextAsync(page));
            }
        }

        return builder.Length > maxCharacters ? builder.ToString(0, maxCharacters) : builder.ToString();
    }

    // ---------------------------------------------------------------- screenshot / test switches

    /// <summary>
    /// Applies <c>--ai &lt;mode&gt;</c>: <c>select-all</c> (Live Text selects every word of the shown page once recognised),
    /// <c>select-lines:N</c> (the first N lines), <c>removebg</c> (Remove Background without the consent sheet, e.g. the CPU
    /// fallback), <c>consent</c> (shows the consent sheet as a preview; nothing is recorded), <c>settings</c> (opens Settings at
    /// the On-device AI card), <c>search:TEXT</c> (searches once the text layer is ready, OCR hits included) and
    /// <c>inspector</c> (selects the first line, then opens the Inspector with the Live Text and Alt Text rows), <c>removebg-ask</c>
    /// (the toolbar path with the consent sheet), <c>copy</c> (select all + Copy) and <c>copy-subject</c> (Copy Subject of the
    /// whole foreground); combine the copy modes with <c>--clipboard-capture</c>.
    /// </summary>
    /// <param name="switches">The switches.</param>
    private void ApplyAiSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("ai", out var mode) || string.IsNullOrWhiteSpace(mode))
        {
            return;
        }

        RunGuarded(async () =>
        {
            await WaitForStartupDocumentAsync();
            await Task.Delay(800);
            var doc = ViewModel.ActiveDocument;
            var page = doc is null || _liveText is null ? 0 : _liveText.FrameIndex(doc);
            if (mode.StartsWith("search:", StringComparison.OrdinalIgnoreCase))
            {
                if (_liveText is not null)
                {
                    await _liveText.WaitForLayerAsync(page);
                }

                ViewModel.SearchText = mode["search:".Length..];
                await ViewModel.SearchAsync();
                return;
            }

            switch (mode.ToLowerInvariant())
            {
                case "select-all":
                case var m when m.StartsWith("select-lines:", StringComparison.Ordinal):
                    if (_liveText is not null && await _liveText.WaitForLayerAsync(page) is { IsEmpty: false } layer)
                    {
                        if (mode.Contains(':', StringComparison.Ordinal) && int.TryParse(mode[(mode.IndexOf(':') + 1)..], out var lines) && lines > 0)
                        {
                            _liveText.SelectAllOnPage(page);
                            var last = Math.Min(lines, layer.Lines.Count) - 1;
                            SelectLines(layer, page, last);
                        }
                        else
                        {
                            _liveText.SelectAllOnPage(page);
                        }
                    }

                    break;
                case "removebg":
                    await RemoveBackgroundAsync(askConsent: false);
                    break;
                case "removebg-ask":
                    // The toolbar path: asks for download consent first when a model would help (consent is recorded).
                    await RemoveBackgroundAsync(askConsent: true);
                    break;
                case "copy":
                    // Select all recognised text, then Copy (Ctrl+C); use with --clipboard-capture to keep the clipboard untouched.
                    if (_liveText is not null && await _liveText.WaitForLayerAsync(page) is { IsEmpty: false })
                    {
                        _liveText.SelectAllOnPage(page);
                        var copied = _liveText.CopySelection();
                        _logger.LogInformation("Live Text copy: {Copied} ({Characters} characters).", copied, _liveText.SelectedText.Length);
                    }

                    break;
                case "copy-subject":
                    await CopySubjectAsync(page, null);
                    break;
                case "consent":
                    if (_ai is not null && RootGrid.XamlRoot is { } root)
                    {
                        var models = _ai.ModelsFor(VisionCapability.ForegroundExtraction);
                        if (models.Count > 0)
                        {
                            await AiSheets.ShowConsentAsync(root, models); // Preview only: the choice is not recorded.
                        }
                    }

                    break;
                case "settings":
                    ((Services.IShellHost)this).ShowSettings();
                    Settings?.ShowOnDeviceAi();
                    break;
                case "settings-versions":
                    ((Services.IShellHost)this).ShowSettings();
                    Settings?.ShowVersionHistory();
                    break;
                case "inspector":
                    if (_liveText is not null && await _liveText.WaitForLayerAsync(page) is { IsEmpty: false } first)
                    {
                        SelectLines(first, page, 0);
                    }

                    if (_inspector is null)
                    {
                        ((Services.IShellHost)this).ToggleInspector();
                    }

                    await Task.Delay(1500);
                    _inspector?.ScrollToAiSections();

                    break;
            }
        }, "AI screenshot switch");
    }

    private void SelectLines(TextLayer layer, int page, int lastLine)
    {
        // Test helper: select from the first word to the end of line lastLine (reading order).
        _liveText?.SelectRange(layer, page, new TextRange(new TextPosition(0, 0), new TextPosition(lastLine, layer.Lines[lastLine].Words.Count - 1)));
    }
}
