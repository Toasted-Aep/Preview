using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Metadata;
using Windows.Storage;

namespace PreviewClone.Metadata;

/// <summary>
/// Reads and writes the Windows Search <c>System.Keywords</c> property ("Tags" in File Explorer) through the Windows
/// property system (<see cref="StorageFile"/> document properties), so tags set in the Inspector are indexed and
/// searchable from Explorer.
/// </summary>
public sealed class WindowsSearchKeywordService : IWindowsSearchKeywordService
{
    /// <summary>Extensions whose in-box Windows property handlers can write <c>System.Keywords</c>.</summary>
    private static readonly HashSet<string> WritableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".tif", ".tiff", ".jxr", ".wdp", ".heic", ".heif",
    };

    private readonly ILogger<WindowsSearchKeywordService> _logger;

    /// <summary>Initializes a new instance of the <see cref="WindowsSearchKeywordService"/> class.</summary>
    /// <param name="logger">Optional logger.</param>
    public WindowsSearchKeywordService(ILogger<WindowsSearchKeywordService>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsSearchKeywordService>.Instance;
    }

    /// <inheritdoc/>
    public bool IsSupported(string path)
        => !string.IsNullOrWhiteSpace(path)
           && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
           && WritableExtensions.Contains(Path.GetExtension(path))
           && File.Exists(path);

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">The file type has no writable keyword property.</exception>
    public async Task<IReadOnlyList<string>> GetKeywordsAsync(string path, CancellationToken ct)
    {
        EnsureSupported(path);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(ct).ConfigureAwait(false);
            var properties = await file.Properties.GetDocumentPropertiesAsync().AsTask(ct).ConfigureAwait(false);
            return MetadataService.NormalizeKeywords(properties.Keywords);
        }
        catch (COMException ex)
        {
            _logger.LogDebug(ex, "Reading System.Keywords of {Path} failed.", path);
            throw new NotSupportedException("The Windows property system could not read the keywords of this file.", ex);
        }
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">The file type has no writable keyword property.</exception>
    public async Task SetKeywordsAsync(string path, IReadOnlyList<string> keywords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        EnsureSupported(path);
        var normalized = MetadataService.NormalizeKeywords(keywords);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(ct).ConfigureAwait(false);
            var properties = await file.Properties.GetDocumentPropertiesAsync().AsTask(ct).ConfigureAwait(false);
            properties.Keywords.Clear();
            foreach (var keyword in normalized)
            {
                properties.Keywords.Add(keyword);
            }

            await properties.SavePropertiesAsync().AsTask(ct).ConfigureAwait(false);
        }
        catch (COMException ex)
        {
            _logger.LogDebug(ex, "Writing System.Keywords of {Path} failed.", path);
            throw new NotSupportedException("The Windows property system could not write the keywords of this file.", ex);
        }
    }

    private void EnsureSupported(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The file does not exist.", path);
        }

        if (!IsSupported(path))
        {
            throw new NotSupportedException($"Windows Search keywords cannot be stored in {Path.GetExtension(path)} files.");
        }
    }
}
