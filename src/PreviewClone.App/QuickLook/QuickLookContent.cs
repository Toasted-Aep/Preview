using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.App.QuickLook.Viewers;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Content;
using PreviewClone.QuickLook.Shell;

namespace PreviewClone.App.QuickLook;

/// <summary>Chooses and loads the viewer of a file.</summary>
/// <param name="services">The root service provider.</param>
/// <param name="window">The window.</param>
internal sealed class QuickLookContent(IServiceProvider services, QuickLookPeekWindow window)
{
    private readonly IPreferencesStore _preferences = services.GetRequiredService<IPreferencesStore>();
    private readonly AppPaths _paths = services.GetRequiredService<AppPaths>();
    private readonly ILogger _logger = services.GetRequiredService<ILogger<QuickLookContent>>();

    /// <summary>Loads a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="kind">Its kind.</param>
    /// <param name="ct">Cancels it: the user went on.</param>
    /// <returns>The viewer, ready to be shown.</returns>
    public async Task<QuickLookViewer> LoadAsync(string path, QuickLookKind kind, CancellationToken ct)
    {
        switch (kind)
        {
            case QuickLookKind.Pdf or QuickLookKind.Image or QuickLookKind.Scene3D:
                return await window.Documents.OpenAsync(path, ct) ? window.Documents : new InfoCardView(path, "This document is protected with a password.");
            case QuickLookKind.Video or QuickLookKind.Audio:
                return await MediaViewer.OpenAsync(services, path, window.Scale, ct);
            case QuickLookKind.Markdown:
                return await MarkdownQuickLookView.OpenAsync(path, ct);
            case QuickLookKind.Spreadsheet:
                return await SheetViewer.OpenAsync(path, ct);
            case QuickLookKind.Document or QuickLookKind.Slides:
                return await OfficeQuickLookView.OpenAsync(path, ct);
            case QuickLookKind.Font:
                return await FontSpecimenView.OpenAsync(path, _paths.TempFolder, ct);
            case QuickLookKind.Code:
                return await OpenTextAsync(path, ct);
            case QuickLookKind.Web:
                try
                {
                    return await WebQuickLookView.OpenAsync(path, Path.Combine(_paths.Root, "webview"), window.Attach, ct);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                {
                    _logger.LogWarning(ex, "The web view is not available; the source is shown.");
                    return await OpenTextAsync(path, ct);
                }

            case QuickLookKind.Archive when _preferences.Current.QuickLookInspectsArchives:
                return new ArchiveQuickLookView(path, await ArchiveReader.ReadAsync(path, ct));
            case QuickLookKind.Unknown when _preferences.Current.QuickLookUsesPreviewHandlers && PreviewHandler.Find(path) is { } handler:
                try
                {
                    return await PreviewHandlerView.OpenAsync(window, handler, path, ct);
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                {
                    _logger.LogWarning(ex, "The preview handler {Handler} could not show {Path}.", handler, path);
                    return new InfoCardView(path);
                }

            default:
                return new InfoCardView(path);
        }
    }

    private static async Task<QuickLookViewer> OpenTextAsync(string path, CancellationToken ct)
        => await TextFileReader.ReadAsync(path, ct) is { } text ? new CodeViewer(text, path) : new InfoCardView(path);

    /// <summary>Guesses the size of a file that takes longer to load, from what Windows knows about it.</summary>
    /// <param name="path">The path.</param>
    /// <param name="kind">Its kind.</param>
    /// <returns>The size in DIP, or an empty one.</returns>
    public async Task<SizeD> EstimateSizeAsync(string path, QuickLookKind kind)
    {
        if (kind == QuickLookKind.Pdf)
        {
            return new SizeD(595, 842);
        }

        if (kind != QuickLookKind.Image)
        {
            return default;
        }

        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var properties = await file.Properties.GetImagePropertiesAsync();
            var isTurned = properties.Orientation is Windows.Storage.FileProperties.PhotoOrientation.Rotate90 or Windows.Storage.FileProperties.PhotoOrientation.Rotate270
                or Windows.Storage.FileProperties.PhotoOrientation.Transpose or Windows.Storage.FileProperties.PhotoOrientation.Transverse;
            var scale = window.Content.XamlRoot?.RasterizationScale ?? 1;
            return isTurned ? new SizeD(properties.Height / scale, properties.Width / scale) : new SizeD(properties.Width / scale, properties.Height / scale);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return default;
        }
    }
}
