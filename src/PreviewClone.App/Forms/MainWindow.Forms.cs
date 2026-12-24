using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Forms;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;

namespace PreviewClone.App;

/// <summary>Form Filling wiring of the main window (M3-DESIGN §6): the controller, the row's status and AutoFill button.</summary>
public sealed partial class MainWindow
{
    private FormFillingController? _formFilling;

    /// <summary>Creates the Form Filling controller over the canvas (after <c>CreateCanvas</c> and <c>InitializeAi</c>).</summary>
    private void InitializeForms()
    {
        if (_canvas is null)
        {
            return;
        }

        try
        {
            _formFilling = new FormFillingController(
                _canvas,
                _services.GetRequiredService<EngineServices>(),
                _services.GetService<IFormFieldService>(),
                _services.GetRequiredService<IVisionService>(),
                _services.GetService<ITextLayerProvider>(),
                _services.GetService<IPersonalInfoStore>(),
                _services.GetRequiredService<ILogger<FormFillingController>>());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Form Filling could not start; the row shows guidance only.");
            return;
        }

        _formFilling.StatusChanged += (_, _) => FormFillingStatus.Text = _formFilling.StatusText;
        ViewModel.CommitPendingEditsAsync = () => _formFilling?.CommitPendingEditAsync() ?? Task.CompletedTask;
        _formFilling.PageContentChanged += (_, page) => _ = ViewModel.RefreshPageThumbnailAsync(page);
        _formFilling.SignatureFieldRequested += (_, request) => _signatures.Show(request.Anchor, request.PageIndex, request.Target);
        ViewModel.ActiveDocumentChanged += (_, _) => _formFilling?.SetDocument(ViewModel.ActiveDocument);
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.IsFormFillingOpen))
            {
                _formFilling?.SetActive(ViewModel.IsFormFillingOpen);
            }
        };

        // Live Text keeps its own input rules; while Form Filling is open, clicks belong to the fields.
        if (_liveText is { } liveText)
        {
            var allowed = liveText.IsInputAllowed;
            liveText.IsInputAllowed = () => (allowed?.Invoke() ?? true) && !ViewModel.IsFormFillingOpen;
        }

        _formFilling.SetDocument(ViewModel.ActiveDocument);
        _formFilling.SetActive(ViewModel.IsFormFillingOpen);
    }

    private void OnAutoFillClick(object sender, RoutedEventArgs e) => RunGuarded(RunAutoFillAsync, "AutoFill");

    private async Task RunAutoFillAsync()
    {
        if (_formFilling is null)
        {
            return;
        }

        var outcome = await _formFilling.AutoFillAsync();
        switch (outcome.Kind)
        {
            case AutoFillOutcomeKind.NoProfile when RootGrid.XamlRoot is { } root:
                var dialog = new ContentDialog
                {
                    Title = "Add your personal information",
                    Content = new TextBlock
                    {
                        Text = "AutoFill fills in your name, e-mail, phone and address from Settings › General › Personal information. "
                            + "That information stays on this PC, encrypted for your Windows account, and is never synced.",
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 420,
                    },
                    PrimaryButtonText = "Open Settings",
                    CloseButtonText = "Cancel",
                };
                if (await dialog.ShowSheetAsync(root) == ContentDialogResult.Primary)
                {
                    ((Services.IShellHost)this).ShowSettings();
                    Settings?.ShowPersonalInfo();
                }

                break;
            case AutoFillOutcomeKind.NothingMatched:
                _formFilling.ShowMessage("AutoFill found no empty field that matches your personal information.");
                break;
            case AutoFillOutcomeKind.NoFields:
                _formFilling.ShowMessage("There are no fields to fill yet. Double-click where you want to type.");
                break;
        }
    }

    // ---------------------------------------------------------------- screenshot / test switches

    /// <summary>
    /// Applies <c>--forms &lt;mode&gt;</c>: <c>open</c> (opens the Form Filling row), <c>acro</c> (fills the AcroForm fields of
    /// the shown PDF with sample values, toggles the first check box and radio button, and leaves an editor open),
    /// <c>flat</c> (shows the detected flat-form fields), <c>autofill</c> (saves a fictitious profile — only with
    /// <c>--vault-root</c>, never into the user's real profile — then runs AutoFill), <c>chip</c> (opens the editor of the first
    /// empty text field with its suggestion chip) and <c>settings</c> (Settings › General at the Personal information card).
    /// </summary>
    /// <param name="switches">The switches.</param>
    private void ApplyFormsSwitches(IReadOnlyDictionary<string, string> switches)
    {
        if (!switches.TryGetValue("forms", out var mode) || string.IsNullOrWhiteSpace(mode))
        {
            return;
        }

        var isolated = switches.ContainsKey("vault-root") || switches.ContainsKey("data-root");
        RunGuarded(async () =>
        {
            await WaitForStartupDocumentAsync();
            await Task.Delay(900);
            mode = mode.ToLowerInvariant();
            if (mode == "settings")
            {
                if (isolated)
                {
                    await SaveSampleProfileAsync();
                }

                ((Services.IShellHost)this).ShowSettings();
                Settings?.ShowPersonalInfo();
                return;
            }

            if (_formFilling is null || !ViewModel.IsPdf)
            {
                return;
            }

            if (mode is "autofill" or "chip" && isolated)
            {
                await SaveSampleProfileAsync();
            }

            ViewModel.IsFormFillingOpen = true;
            await Task.Delay(400);
            await _formFilling.WaitForFieldsAsync(TimeSpan.FromSeconds(20));
            var slots = _formFilling.Slots;
            switch (mode)
            {
                case "acro":
                    await FillSampleAcroFormAsync(slots);
                    break;
                case "autofill":
                    await _formFilling.AutoFillAsync();
                    break;
                case "chip" when slots.FirstOrDefault(s => s.IsTextLike) is { } first:
                    _formFilling.Activate(first);
                    break;
            }
        }, "Form Filling screenshot switch");
    }

    private async Task FillSampleAcroFormAsync(IReadOnlyList<FormSlot> slots)
    {
        if (_formFilling is null)
        {
            return;
        }

        string[] samples = ["Jordan Sample", "jordan.sample@example.com", "+1 555 0100", "42 Example Street"];
        var next = 0;
        var checkedBox = false;
        var checkedRadio = false;
        FormSlot? last = null;
        foreach (var slot in slots.Where(s => s.Acro is not null && s.IsEditable))
        {
            var acro = slot.Acro!;
            switch (acro.Kind)
            {
                case PdfFormFieldKind.TextField when slot.CombCells > 0:
                    await _formFilling.FillAsync(slot, "12345");
                    break;
                case PdfFormFieldKind.TextField when acro.Flags.HasFlag(PdfFormFieldFlags.Multiline):
                    last = slot;
                    break;
                case PdfFormFieldKind.TextField when next < samples.Length:
                    await _formFilling.FillAsync(slot, samples[next++]);
                    break;
                case PdfFormFieldKind.CheckBox when !checkedBox:
                    checkedBox = true;
                    _formFilling.Activate(slot);
                    break;
                case PdfFormFieldKind.RadioButton when !checkedRadio:
                    checkedRadio = true;
                    _formFilling.Activate(slot);
                    break;
                case PdfFormFieldKind.ComboBox when acro.Options is { Count: > 1 } options:
                    await _formFilling.FillAsync(slot, options[1]);
                    break;
            }

            await Task.Delay(150);
        }

        await Task.Delay(600);
        if (last is not null)
        {
            _formFilling.Activate(last);
            _formFilling.TypeIntoEditor("Typed in the Form Filling editor.\nTab moves to the next field.");
        }
    }

    private async Task SaveSampleProfileAsync()
    {
        // Fictitious data only (reserved 555-01xx number, example.com address); written to the isolated --vault-root store.
        if (_services.GetService<IPersonalInfoStore>() is { } store)
        {
            await store.SaveAsync(new PersonalInfoProfile
            {
                GivenName = "Jordan",
                FamilyName = "Sample",
                Email = "jordan.sample@example.com",
                Phone = "+1 555 0100",
                AddressLine1 = "42 Example Street",
                City = "Springfield",
                PostalCode = "01234",
                Country = "Exampleland",
            });
            PersonalInfoEvents.RaiseChanged();
        }
    }
}
