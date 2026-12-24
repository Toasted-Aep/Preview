using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Signatures;

/// <summary>The outcome of <see cref="ISignatureVault.SyncAsync"/>.</summary>
/// <param name="Added">Signatures added locally from the sync file.</param>
/// <param name="Updated">Signatures updated locally (newer <see cref="VectorSignature.ModifiedAt"/> in the sync file).</param>
/// <param name="Deleted">Signatures deleted locally by remote tombstones.</param>
/// <param name="Conflicts">Signatures modified on both sides (resolved last-writer-wins; the loser is kept as a copy, never lost).</param>
/// <param name="Error">A user-facing error when sync failed (wrong passphrase, folder unavailable), otherwise <see langword="null"/>.</param>
public sealed record SignatureSyncReport(int Added, int Updated, int Deleted, int Conflicts, string? Error = null)
{
    /// <summary>Gets a report for "sync is off".</summary>
    public static SignatureSyncReport NotConfigured { get; } = new(0, 0, 0, 0, "Signature sync is not set up.");

    /// <summary>Gets a value indicating whether sync succeeded.</summary>
    public bool Succeeded => Error is null;
}

/// <summary>
/// The encrypted Signature Vault (M3-DESIGN §7): <c>%AppData%\PreviewClone\SignatureVault\vault.bin</c> (DPAPI CurrentUser,
/// atomic writes) with optional sync to a user-chosen folder (<c>PreviewClone.signatures.vault</c>, AES-256-GCM, key from a
/// passphrase via PBKDF2-SHA256 600 000 iterations; per-signature last-writer-wins with tombstones).
/// </summary>
public interface ISignatureVault
{
    /// <summary>Raised (on any thread) after the vault content changed (local edit or sync).</summary>
    event EventHandler? Changed;

    /// <summary>Gets a value indicating whether a sync folder and passphrase are configured.</summary>
    bool IsSyncConfigured { get; }

    /// <summary>Lists the live (non-deleted) signatures, newest first.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The signatures.</returns>
    Task<IReadOnlyList<VectorSignature>> ListAsync(CancellationToken ct = default);

    /// <summary>Adds (or replaces, by id) a signature.</summary>
    /// <param name="signature">The signature.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when stored.</returns>
    Task AddAsync(VectorSignature signature, CancellationToken ct = default);

    /// <summary>Renames a signature.</summary>
    /// <param name="id">The signature id.</param>
    /// <param name="name">The new name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when stored.</returns>
    /// <exception cref="KeyNotFoundException">No live signature has that id.</exception>
    Task RenameAsync(Guid id, string name, CancellationToken ct = default);

    /// <summary>Deletes a signature (kept as a tombstone so the deletion syncs).</summary>
    /// <param name="id">The signature id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when stored.</returns>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Configures sync: a folder (e.g. inside OneDrive) and the vault passphrase. <see langword="null"/> for either turns sync
    /// off. The passphrase is never stored in plain text (only a DPAPI-protected derived key).
    /// </summary>
    /// <param name="syncFolder">The folder, or <see langword="null"/>.</param>
    /// <param name="passphrase">The passphrase, or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when configured.</returns>
    /// <exception cref="DirectoryNotFoundException">The sync folder does not exist.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The passphrase does not unlock an existing sync file in the folder.
    /// </exception>
    Task ConfigureSyncAsync(string? syncFolder, string? passphrase, CancellationToken ct = default);

    /// <summary>
    /// Gets the folder sync is configured with, or <see langword="null"/> when sync is off. The vault keeps its own sync state,
    /// so this (not the preference) is what Settings shows. The default implementation reports <see langword="null"/>.
    /// </summary>
    string? SyncFolder => null;

    /// <summary>Merges the local vault with the sync file (no-op report when not configured). Never throws for sync errors.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The report.</returns>
    Task<SignatureSyncReport> SyncAsync(CancellationToken ct = default);
}

/// <summary>Options for <see cref="ISignatureCapture.FromImageAsync"/>.</summary>
/// <param name="Name">The name of the new signature.</param>
/// <param name="Source"><see cref="SignatureSource.Camera"/> or <see cref="SignatureSource.Image"/>.</param>
/// <param name="PaperCorners">
/// User-adjusted paper corners in image pixels (TopLeft, TopRight, BottomRight, BottomLeft), or <see langword="null"/> to
/// detect them (falls back to the full frame).
/// </param>
/// <param name="FitTolerancePixels">The maximum Bézier fitting error in source pixels (default 0.5).</param>
/// <param name="MinComponentPixels">Connected components smaller than this are removed as specks.</param>
public sealed record SignatureCaptureOptions(string Name, SignatureSource Source = SignatureSource.Image, IReadOnlyList<PointD>? PaperCorners = null, double FitTolerancePixels = 0.5, int MinComponentPixels = 12)
{
    /// <summary>Gets the name (validated non-blank).</summary>
    public string Name { get; init; } = !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : throw new ArgumentException("A signature needs a name.", nameof(Name));

    /// <summary>Gets the source (validated Camera or Image).</summary>
    public SignatureSource Source { get; init; } = Source is SignatureSource.Camera or SignatureSource.Image
        ? Source
        : throw new ArgumentOutOfRangeException(nameof(Source), Source, "Image capture is either Camera or Image.");

    /// <summary>Gets the paper corners (validated: null or four finite points).</summary>
    public IReadOnlyList<PointD>? PaperCorners { get; init; } = PaperCorners is null || (PaperCorners.Count == 4 && PaperCorners.All(p => p.IsFinite))
        ? PaperCorners
        : throw new ArgumentException("Paper corners must be four finite points.", nameof(PaperCorners));

    /// <summary>Gets the fitting tolerance (validated positive).</summary>
    public double FitTolerancePixels { get; init; } = FitTolerancePixels > 0 && double.IsFinite(FitTolerancePixels)
        ? FitTolerancePixels
        : throw new ArgumentOutOfRangeException(nameof(FitTolerancePixels), FitTolerancePixels, "The tolerance must be positive.");

    /// <summary>Gets the speck size (validated non-negative).</summary>
    public int MinComponentPixels { get; init; } = MinComponentPixels >= 0
        ? MinComponentPixels
        : throw new ArgumentOutOfRangeException(nameof(MinComponentPixels), MinComponentPixels, "The speck size must not be negative.");
}

/// <summary>What the capture pipeline found (shown to the user and used by tests).</summary>
/// <param name="PaperQuad">The paper corners used (image pixels), or <see langword="null"/> for drawn signatures.</param>
/// <param name="PaperDetected">Whether the paper was detected (false = user corners or full-frame fallback).</param>
/// <param name="BaselineY">The detected baseline in source (deskewed) pixels, or <see langword="null"/>.</param>
/// <param name="SkewDegrees">The skew corrected, in degrees.</param>
/// <param name="ComponentCount">Ink components kept.</param>
/// <param name="RemovedSpecks">Components removed as specks.</param>
/// <param name="SegmentCount">Bézier segments in the result.</param>
/// <param name="Warnings">User-facing warnings (e.g. "very little ink found").</param>
public sealed record SignatureCaptureDiagnostics(
    IReadOnlyList<PointD>? PaperQuad,
    bool PaperDetected,
    double? BaselineY,
    double SkewDegrees,
    int ComponentCount,
    int RemovedSpecks,
    int SegmentCount,
    IReadOnlyList<string> Warnings);

/// <summary>A captured signature with its diagnostics.</summary>
/// <param name="Signature">The normalised signature.</param>
/// <param name="Diagnostics">The diagnostics.</param>
public sealed record SignatureCaptureResult(VectorSignature Signature, SignatureCaptureDiagnostics Diagnostics);

/// <summary>
/// Turns captured input into clean normalised <see cref="VectorSignature"/>s (M3-DESIGN §7): drawn strokes are smoothed
/// (Catmull–Rom → Schneider Bézier fitting) and keep pressure; camera/image input runs the pure C# pipeline (paper quad →
/// perspective correction → illumination flattening → Sauvola → speck removal → baseline/deskew → contour tracing →
/// Bézier outlines ≤ 0.5 px error).
/// </summary>
public interface ISignatureCapture
{
    /// <summary>Creates a signature from drawn strokes (pointer canvas coordinates, y-down).</summary>
    /// <param name="strokes">The raw strokes with pressure.</param>
    /// <param name="name">The name.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentException">No ink.</exception>
    SignatureCaptureResult FromStrokes(IReadOnlyList<IReadOnlyList<StrokePoint>> strokes, string name);

    /// <summary>Vectorises a signature photographed or scanned on light paper.</summary>
    /// <param name="image">The image (EXIF-normalised).</param>
    /// <param name="options">The options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result.</returns>
    /// <exception cref="InvalidDataException">No ink was found.</exception>
    Task<SignatureCaptureResult> FromImageAsync(ImageFrameBuffer image, SignatureCaptureOptions options, CancellationToken ct = default);
}
