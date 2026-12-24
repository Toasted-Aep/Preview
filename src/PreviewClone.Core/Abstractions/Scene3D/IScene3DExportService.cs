namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>
/// The engine side of the Export dialog's 3D page (M4-DESIGN §9): USD, still image, frame sequence, MP4/MOV movie, PDF and
/// spatial HEIC exports of an open 3D document. Rendered exports create their own offline renderer through
/// <see cref="IScene3DRendererFactory"/>, so the viewport keeps working; ranges move the session's time code per frame and
/// restore it afterwards. Every method may be called from any thread.
/// </summary>
/// <remarks>Implemented by <c>PreviewClone.Scene3D.Export.Scene3DExportService</c>.</remarks>
public interface IScene3DExportService
{
    /// <summary>Gets the still-image formats offered by the 3D page (png, jpeg, heic, tiff, openexr), in dialog order.</summary>
    IReadOnlyList<string> StillImageFormats { get; }

    /// <summary>Returns whether a target can be used, with the reason when it cannot.</summary>
    /// <param name="target">The target.</param>
    /// <param name="session">The document's session, or <see langword="null"/> to check only the machine (encoders, renderer).</param>
    /// <returns>The availability.</returns>
    Scene3DExportAvailability GetAvailability(Scene3DExportTarget target, IScene3DSession? session = null);

    /// <summary>Returns whether a still-image format can be written (codec present, encoder available).</summary>
    /// <param name="formatId">The format identifier.</param>
    /// <returns>The availability.</returns>
    Scene3DExportAvailability GetImageFormatAvailability(string formatId);

    /// <summary>
    /// Returns the warning the dialog shows before a USD export of this document (a PLY Gaussian-splat source has no standard
    /// USD representation), or <see langword="null"/>.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <returns>The warning, or <see langword="null"/>.</returns>
    string? GetUsdConversionWarning(IScene3DSession session);

    /// <summary>Exports the stage to USD / USDA / USDC / USDZ (optionally unpacked to a folder next to the file).</summary>
    /// <param name="session">The session.</param>
    /// <param name="path">The output file; its extension must match <see cref="UsdExportOptions.Format"/>.</param>
    /// <param name="options">The USD options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<Scene3DExportResult> ExportUsdAsync(IScene3DSession session, string path, UsdExportOptions options, CancellationToken ct = default);

    /// <summary>Renders and writes one still image.</summary>
    /// <param name="session">The session.</param>
    /// <param name="path">The output file.</param>
    /// <param name="options">The image options.</param>
    /// <param name="progress">Optional progress (raytraced renders report per frame).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<Scene3DExportResult> ExportImageAsync(IScene3DSession session, string path, Scene3DImageExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the files that already exist under the names a sequence export would write. The dialog asks "Replace N existing
    /// files?" for a non-empty list and then sets <see cref="Scene3DSequenceExportOptions.OverwriteExisting"/>.
    /// </summary>
    /// <param name="path">The name template.</param>
    /// <param name="options">The sequence options.</param>
    /// <returns>The existing files, in frame order.</returns>
    IReadOnlyList<string> GetExistingSequenceFiles(string path, Scene3DSequenceExportOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        return [.. options.GetFileNames(path).Where(File.Exists)];
    }

    /// <summary>
    /// Renders a numbered sequence. <paramref name="path"/> is the name template: <c>C:\out\shot.png</c> writes
    /// <c>shot_0001.png</c>, <c>shot_0002.png</c>… in <c>C:\out</c>. The files appear only when every frame is rendered:
    /// cancelling or failing writes nothing and leaves files that already existed untouched.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="path">The name template.</param>
    /// <param name="options">The sequence options.</param>
    /// <param name="progress">Optional per-frame progress.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    /// <exception cref="Scene3DExportConflictException">Files exist and <see cref="Scene3DSequenceExportOptions.OverwriteExisting"/> is off.</exception>
    Task<Scene3DExportResult> ExportImageSequenceAsync(IScene3DSession session, string path, Scene3DSequenceExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default);

    /// <summary>Renders an H.264 movie (MP4 or QuickTime-branded MOV). The file appears only when complete.</summary>
    /// <param name="session">The session.</param>
    /// <param name="path">The output file.</param>
    /// <param name="options">The movie options.</param>
    /// <param name="progress">Optional per-frame progress.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<Scene3DExportResult> ExportMovieAsync(IScene3DSession session, string path, Scene3DMovieExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default);

    /// <summary>Renders the view into a one-page PDF through the PDF engine.</summary>
    /// <param name="session">The session.</param>
    /// <param name="path">The output file.</param>
    /// <param name="options">The PDF options.</param>
    /// <param name="progress">Optional progress.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<Scene3DExportResult> ExportPdfAsync(IScene3DSession session, string path, Scene3DPdfExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Renders the left and right eyes of an Immersive camera and writes a stereo HEIF (HEVC Main items in a <c>ster</c>
    /// entity group, intrinsics and baseline in <c>previewClone:</c> XMP).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="path">The output file (<c>.heic</c>).</param>
    /// <param name="options">The spatial photo options.</param>
    /// <param name="progress">Optional progress (two frames).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    Task<Scene3DExportResult> ExportSpatialPhotoAsync(IScene3DSession session, string path, Scene3DSpatialPhotoExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default);
}
