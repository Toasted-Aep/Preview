using System.Globalization;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PreviewClone.App.Ai;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;

namespace PreviewClone.App.Views;

/// <summary>
/// Settings › General cards of the on-device AI (M3-DESIGN §2, §3): the Live Text switch and recognition language, and the
/// "On-device AI" card listing every catalog model (name, size, licence, source host, install state, Download / Delete), the
/// readiness of each capability and the one-time download consent.
/// </summary>
internal sealed partial class SettingsWindow
{
    private AiShell? _ai;
    private readonly Dictionary<string, TextBlock> _modelStates = new(StringComparer.Ordinal);
    private SettingsExpander? _aiExpander;

    /// <summary>Shows Settings › General scrolled to the On-device AI card (readiness tooltips link here; screenshot switch).</summary>
    internal void ShowOnDeviceAi()
    {
        if (_panes.Items.Count > 0 && !ReferenceEquals(_panes.SelectedItem, _panes.Items[0]))
        {
            _panes.SelectedItem = _panes.Items[0];
        }

        if (_aiExpander is not { } expander)
        {
            return;
        }

        void Bring(object? sender, object e)
        {
            expander.LayoutUpdated -= Bring;
            expander.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
        }

        expander.LayoutUpdated += Bring;
        expander.InvalidateArrange();
    }

    private void AttachAi(AiShell? ai)
    {
        _ai = ai;
        if (ai is null)
        {
            return;
        }

        ai.Changed += OnAiChanged;
        ai.DownloadProgressChanged += OnAiDownloadProgress;
        Closed += (_, _) =>
        {
            ai.Changed -= OnAiChanged;
            ai.DownloadProgressChanged -= OnAiDownloadProgress;
        };
    }

    private void OnAiChanged(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        var focused = _root.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        if (_panes.SelectedItem?.Tag as string is null or "General" && focused is not (TextBox or ComboBox or Slider))
        {
            ShowPane();
        }
    });

    private void OnAiDownloadProgress(object? sender, double? fraction) => UiThread.Post(() =>
    {
        if (_ai?.DownloadingModel is { } name && fraction is { } f)
        {
            foreach (var model in _ai.ModelsFor(VisionCapability.ForegroundExtraction).Concat(_ai.ModelsFor(VisionCapability.ObjectExtraction)))
            {
                if (string.Equals(model.Name, name, StringComparison.Ordinal) && _modelStates.TryGetValue(model.Id, out var text))
                {
                    text.Text = string.Format(CultureInfo.CurrentCulture, "Downloading {0:P0}", Math.Clamp(f, 0, 1));
                }
            }
        }
    });

    /// <summary>Adds the Live Text and On-device AI cards to the General pane.</summary>
    /// <param name="prefs">The current preferences.</param>
    private void AddAiCards(PreviewPreferences prefs)
    {
        _modelStates.Clear();
        _aiExpander = null;
        var liveText = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var language = new ComboBox { MinWidth = 200, IsEnabled = prefs.LiveTextEnabled };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(language, "Recognition language");
        language.Items.Add(new ComboBoxItem { Content = "Automatic", Tag = null });
        foreach (var (tag, name) in OcrLanguages())
        {
            language.Items.Add(new ComboBoxItem { Content = name, Tag = tag });
        }

        language.SelectedItem = language.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, prefs.PreferredOcrLanguage, StringComparison.OrdinalIgnoreCase))
            ?? language.Items[0];
        language.SelectionChanged += (_, _) => Update(p => p with { PreferredOcrLanguage = (language.SelectedItem as ComboBoxItem)?.Tag as string });
        var toggle = Toggle(prefs.LiveTextEnabled, on =>
        {
            language.IsEnabled = on;
            Update(p => p with { LiveTextEnabled = on });
        });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, "Live Text");
        liveText.Children.Add(language);
        liveText.Children.Add(toggle);
        _content.Children.Add(Card(
            "Live Text",
            "Recognise text in images and scanned PDF pages in the background so you can select, copy and search it. Uses the Windows OCR languages installed on this PC.",
            liveText));

        if (_ai is not { } ai)
        {
            return;
        }

        var expander = _aiExpander = new SettingsExpander
        {
            Header = "On-device AI",
            Description = "Live Text, Remove Background, Copy Subject and Alt Text run on this PC. Images and text never leave the device.",
            HeaderIcon = new FontIcon { Glyph = "" },
            IsExpanded = true,
            Content = new TextBlock { Text = ConsentText(ai.Consent), VerticalAlignment = VerticalAlignment.Center }.WithBrush("SecondaryTextBrush"),
        };

        foreach (var model in ai.Models?.GetModels() ?? [])
        {
            expander.Items.Add(ModelCard(ai, model));
        }

        var consent = Choice(["Ask before the first download", "Allowed", "Not allowed"], ai.Consent switch
        {
            AiDownloadConsent.Granted => 1,
            AiDownloadConsent.Declined => 2,
            _ => 0,
        }, i => _ = ai.SetConsentAsync(i switch { 1 => AiDownloadConsent.Granted, 2 => AiDownloadConsent.Declined, _ => AiDownloadConsent.Unknown }));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(consent, "Model downloads");
        expander.Items.Add(new SettingsCard
        {
            Header = "Model downloads",
            Description = "Models are downloaded only after you agree, once, and verified with SHA-256. Without them the built-in methods are used.",
            Content = consent,
        });

        var features = new StackPanel { Spacing = 2 };
        foreach (var capability in Enum.GetValues<VisionCapability>())
        {
            var readiness = ai.GetCached(capability);
            var line = new Grid { ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.Children.Add(new TextBlock { Text = CapabilityName(capability), FontSize = 12 });
            var status = new TextBlock
            {
                Text = AiShell.Describe(readiness),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            }.WithBrush("SecondaryTextBrush");
            Grid.SetColumn(status, 1);
            line.Children.Add(status);
            features.Children.Add(line);
        }

        expander.Items.Add(new SettingsCard
        {
            Header = "Features on this PC",
            Description = "On-device AI (NPU) needs a Copilot+ PC; the other tiers use the GPU or built-in methods.",
            Content = features,
            ContentAlignment = ContentAlignment.Vertical,
        });
        _content.Children.Add(expander);
    }

    private SettingsCard ModelCard(AiShell ai, ModelDescriptor model)
    {
        var state = ai.Models?.GetState(model.Id) ?? ModelInstallState.NotInstalled;
        var stateText = new TextBlock
        {
            Text = StateText(state, ai.GetLastError(model.Id)),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            MaxWidth = 220,
            TextWrapping = TextWrapping.Wrap,
        }.WithBrush("SecondaryTextBrush");
        _modelStates[model.Id] = stateText;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(stateText);
        if (state is ModelInstallState.NotInstalled or ModelInstallState.Corrupt)
        {
            var download = new Button { Content = "Download" };
            ToolTipService.SetToolTip(download, $"{Sheets.FormatBytes(model.SizeBytes)} from {model.Uri.Host}");
            download.Click += async (_, _) =>
            {
                if (_root.XamlRoot is { } root)
                {
                    download.IsEnabled = false;
                    try
                    {
                        await ai.DownloadModelAsync(model, root).ConfigureAwait(true);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _logger.LogWarning(ex, "Downloading {Model} failed.", model.Id);
                    }

                    ShowPane();
                }
            };
            actions.Children.Add(download);
        }

        if (state is ModelInstallState.Installed or ModelInstallState.Corrupt)
        {
            var delete = new Button { Content = "Delete" };
            ToolTipService.SetToolTip(delete, "Removes the model file; the built-in method is used until you download it again.");
            delete.Click += (_, _) =>
            {
                ai.DeleteModel(model.Id);
                ShowPane();
            };
            actions.Children.Add(delete);
        }

        return new SettingsCard
        {
            Header = model.Name,
            Description = $"{CapabilityName(model.Capability)} · {Sheets.FormatBytes(model.SizeBytes)} · Licence {model.Licence} · from {model.Uri.Host}",
            Content = actions,
        };
    }

    private static string StateText(ModelInstallState state, string? error) => state switch
    {
        ModelInstallState.Installed => "Installed",
        ModelInstallState.Downloading => "Downloading…",
        ModelInstallState.Corrupt => "Damaged — download it again",
        _ => error is null ? "Not downloaded" : "Not downloaded (last attempt failed)",
    };

    private static string ConsentText(AiDownloadConsent consent) => consent switch
    {
        AiDownloadConsent.Granted => "Model downloads allowed",
        AiDownloadConsent.Declined => "Built-in methods only",
        _ => "Asks before downloading",
    };

    /// <summary>Returns the user-facing name of a capability.</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>The name.</returns>
    internal static string CapabilityName(VisionCapability capability) => capability switch
    {
        VisionCapability.TextRecognition => "Live Text",
        VisionCapability.ForegroundExtraction => "Remove Background",
        VisionCapability.ObjectExtraction => "Copy Subject",
        VisionCapability.ImageDescription => "Alt Text generation",
        VisionCapability.FormLayoutDetection => "Form field detection",
        VisionCapability.TextSummarization => "Summarize with AI",
        _ => capability.ToString(),
    };

    private IEnumerable<(string Tag, string Name)> OcrLanguages()
    {
        IReadOnlyList<Windows.Globalization.Language> languages;
        try
        {
            languages = Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Listing the OCR languages failed.");
            yield break;
        }

        foreach (var language in languages.OrderBy(l => l.DisplayName, StringComparer.CurrentCulture))
        {
            yield return (language.LanguageTag, language.DisplayName);
        }
    }
}
