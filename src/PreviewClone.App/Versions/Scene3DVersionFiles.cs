using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Versions;

/// <summary>Opens temporary copies of 3D versions read-only (previews, and the check before a restore).</summary>
internal static class Scene3DVersionFiles
{
    /// <summary>
    /// Opens a version's temporary copy as a read-only 3D document. The engine checks a USD file in its helper process first,
    /// so a damaged version cannot bring the App down. Dispose the document when done.
    /// </summary>
    /// <param name="engine">The 3D engine.</param>
    /// <param name="path">The temporary copy (named like the original, so its extension says the format).</param>
    /// <param name="assetFolder">
    /// The folder of the original document, where the textures and layers with relative paths are read from (never written to),
    /// or <see langword="null"/> to open the copy by itself.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The read-only document.</returns>
    /// <exception cref="InvalidDataException">The version cannot be opened.</exception>
    public static async Task<PreviewDocument> OpenReadOnlyAsync(IScene3DEngine engine, string path, string? assetFolder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            return await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(null, PersistenceMode.ReadOnly) { RelativeAssetFolder = assetFolder }, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or InvalidDataException))
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Writes <paramref name="version"/> to a new temporary folder under <paramref name="tempRoot"/>, opens it read-only and closes
    /// it again; the folder is deleted afterwards. Throws when the version cannot be opened, so nothing is replaced with it.
    /// </summary>
    /// <param name="versioning">The versioning service (extracts the version).</param>
    /// <param name="engine">The 3D engine.</param>
    /// <param name="version">The version.</param>
    /// <param name="fileName">The original file name (keeps the format's extension).</param>
    /// <param name="tempRoot">The folder for temporary copies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidDataException">The version cannot be opened.</exception>
    public static async Task ValidateAsync(VersioningShell versioning, IScene3DEngine engine, Core.Abstractions.Persistence.VersionInfo version, string fileName, string tempRoot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(versioning);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(version);
        var folder = Path.Combine(tempRoot, Guid.NewGuid().ToString("N")[..12]);
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, fileName);
            await versioning.ExtractAsync(version, path, ct).ConfigureAwait(true);
            var document = await OpenReadOnlyAsync(engine, path, assetFolder: null, ct).ConfigureAwait(true);
            await document.DisposeAsync().ConfigureAwait(true);
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Swept at the next start.
            }
        }
    }
}
