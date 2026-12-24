using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.App;

/// <summary>
/// What the user is told when a PDF does not respond (all PDFs share one engine thread, so the others wait for it), and when
/// the form of a PDF was left alone because reading it would never end.
/// </summary>
public sealed partial class MainWindow
{
    private readonly ConditionalWeakTable<PreviewDocument, object> _dismissedFormNotices = [];
    private IPdfWorkMonitor? _pdfMonitor;
    private InfoBar? _pdfWorkBar;
    private InfoBar? _pdfFormBar;

    private void InitializePdfNotices()
    {
        _pdfMonitor = _services.GetRequiredService<EngineServices>().PdfWorkMonitor;
        if (_pdfMonitor is not null)
        {
            _pdfMonitor.StatusChanged += OnPdfWorkStatusChanged;
        }
    }

    private void ReleasePdfNotices()
    {
        if (_pdfMonitor is not null)
        {
            _pdfMonitor.StatusChanged -= OnPdfWorkStatusChanged;
        }
    }

    // Raised on a thread-pool thread.
    private void OnPdfWorkStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closing)
        {
            StopSlowPdfForClosing();
        }

        UpdatePdfWorkNotice();
    });

    /// <summary>
    /// While the window closes, it does not wait for a PDF that is slow when nothing in it can be lost
    /// (<see cref="SlowPdfPolicy"/>): the changes of the others can be saved only after it. Otherwise the notice stays, with Stop.
    /// </summary>
    private void StopSlowPdfForClosing()
    {
        if (_pdfMonitor?.Status is not { State: PdfWorkState.Slow } status)
        {
            return;
        }

        var slow = _services.GetRequiredService<WindowManager>().Sessions.SelectMany(s => s.AllDocuments)
            .FirstOrDefault(d => d.EngineHandle is PdfiumDocumentHandle { KeepsOthersWaiting: true });
        if (SlowPdfPolicy.MayGiveUp(slow, ViewModel.Session, ViewModel.HasWorkToKeep))
        {
            _logger.LogWarning("Closing the window: {File} does not respond and is given up.", status.FileName);
            _pdfMonitor.StopWaiting();
        }
        else
        {
            _logger.LogInformation("Closing the window: {File} is slow and is waited for.", status.FileName);
        }
    }

    private void UpdatePdfWorkNotice()
    {
        var status = _pdfMonitor?.Status;
        if (status is null or { State: PdfWorkState.Responding })
        {
            if (_pdfWorkBar is not null)
            {
                _pdfWorkBar.IsOpen = false;
            }

            return;
        }

        if (_pdfWorkBar is null)
        {
            _pdfWorkBar = AddStatusBar();
            _pdfWorkBar.Margin = new Thickness(16, 0, 16, 136); // above the bars that belong to the document
            AutomationProperties.SetAutomationId(_pdfWorkBar, "PdfWorkNotice");
            AutomationProperties.SetLiveSetting(_pdfWorkBar, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        }

        var file = status.FileName is { } name ? $"“{name}”" : "A PDF";
        (_pdfWorkBar.Severity, _pdfWorkBar.Message) = status.State switch
        {
            PdfWorkState.Slow => (InfoBarSeverity.Warning, $"{file} does not respond. All other PDFs wait for it. If you stop it, its unsaved changes are lost."),
            PdfWorkState.Stopped => (InfoBarSeverity.Warning, $"{file} did not respond and was stopped. The other PDFs go on. Its memory is free again when you close Preview Clone."),
            _ => (InfoBarSeverity.Error, $"{file} does not respond. PDFs cannot be shown or saved until you start Preview Clone again."),
        };
        _pdfWorkBar.IsClosable = status.State != PdfWorkState.Slow;
        _pdfWorkBar.ActionButton = status.State == PdfWorkState.Slow ? CreateStopButton() : null;
        _pdfWorkBar.IsOpen = true;
    }

    private Button CreateStopButton()
    {
        var stop = new Button { Content = "Stop" };
        AutomationProperties.SetAutomationId(stop, "PdfWorkStop");
        stop.Click += (_, _) => _pdfMonitor?.StopWaiting();
        return stop;
    }

    private void UpdatePdfFormNotice()
    {
        if (ViewModel.ActiveDocument is not { EngineHandle: PdfiumDocumentHandle { IsWithoutForms: true } } doc || _dismissedFormNotices.TryGetValue(doc, out _))
        {
            if (_pdfFormBar is not null)
            {
                _pdfFormBar.IsOpen = false;
            }

            return;
        }

        if (_pdfFormBar is null)
        {
            _pdfFormBar = AddStatusBar();
            _pdfFormBar.IsClosable = true;
            _pdfFormBar.CloseButtonClick += (_, _) =>
            {
                if (ViewModel.ActiveDocument is { } active)
                {
                    _dismissedFormNotices.AddOrUpdate(active, active);
                }
            };
            AutomationProperties.SetAutomationId(_pdfFormBar, "PdfFormNotice");
        }

        _pdfFormBar.Message = "The form fields of this PDF are not shown. They are connected in a way that would keep the app busy for ever. They stay in the file.";
        _pdfFormBar.IsOpen = true;
    }
}
