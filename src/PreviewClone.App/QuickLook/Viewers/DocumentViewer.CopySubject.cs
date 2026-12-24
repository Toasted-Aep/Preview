using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Ai;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Copy Subject in the menu of a right click.</summary>
internal sealed partial class DocumentViewer
{
    private CancellationTokenSource? _copying;

    /// <summary>Gets or sets what shows a short sentence to the user.</summary>
    public Action<string>? Notify { get; set; }

    /// <summary>Copies the subject at a point, or everything in the foreground, with a transparent background.</summary>
    /// <param name="page">The page.</param>
    /// <param name="point">The point, or <see langword="null"/>.</param>
    /// <returns>A task completing when it is on the clipboard.</returns>
    public async Task CopySubjectAsync(int page, PointD? point)
    {
        if (_ai is null || _shell.ActiveDocument is not { } document || _root.XamlRoot is not { } root)
        {
            return;
        }

        var readiness = await _ai.PrepareAsync(VisionCapability.ObjectExtraction, root);
        if (!readiness.IsReady || !ReferenceEquals(document, _shell.ActiveDocument))
        {
            return;
        }

        _copying?.Cancel();
        using var copying = _copying = new CancellationTokenSource();
        try
        {
            Notify?.Invoke("Copying the subject…");
            if (await SubjectCopier.CutAsync(_ai.Vision, _engines, document, page, document.ViewState.ActiveIndex, point, copying.Token) is { } result)
            {
                await ClipboardWriter.SetImageAsync(result.Picture);
                Notify?.Invoke("The subject is copied");
                _logger.LogInformation("Copied a {Width}×{Height} subject (tier {Tier}).", result.Picture.Width, result.Picture.Height, result.Tier);
            }
        }
        catch (OperationCanceledException)
        {
            // The user went on to another file.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Copy Subject failed.");
            Notify?.Invoke("The subject could not be copied");
        }
        finally
        {
            if (ReferenceEquals(_copying, copying))
            {
                _copying = null;
            }
        }
    }

    private void AddCopySubject(MenuFlyout menu, int page, PointD point)
    {
        if (_ai is null || _shell.ActiveDocument is not { Kind: DocumentKind.Image or DocumentKind.Pdf })
        {
            return;
        }

        var readiness = _ai.GetCached(VisionCapability.ObjectExtraction);
        var item = new MenuFlyoutItem { Text = "Copy Subject", Icon = QuickLookPeekWindow.Glyph("\uE8C8", 14), IsEnabled = readiness is not { IsReady: false } };
        ToolTipService.SetToolTip(item, readiness is { IsReady: false } ? AiShell.Describe(readiness) : "Copies the subject under the pointer with a transparent background");
        item.Click += (_, _) => UiThread.Run(() => CopySubjectAsync(page, point));
        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        menu.Items.Add(item);
    }
}
