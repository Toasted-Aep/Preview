namespace PreviewClone.Core.Abstractions.Vision;

/// <summary>The user's one-time answer to the on-device AI model download consent sheet (stored in preferences).</summary>
public enum AiDownloadConsent
{
    /// <summary>Not asked yet: the consent sheet is shown the first time a download would help.</summary>
    Unknown,

    /// <summary>The user allowed model downloads.</summary>
    Granted,

    /// <summary>The user declined ("Not now"); capabilities report the reason instead of asking again.</summary>
    Declined,
}

/// <summary>The install state of a catalog model.</summary>
public enum ModelInstallState
{
    /// <summary>Not on disk.</summary>
    NotInstalled,

    /// <summary>A download is in progress.</summary>
    Downloading,

    /// <summary>On disk and verified (SHA-256).</summary>
    Installed,

    /// <summary>On disk but failed verification (re-download or delete).</summary>
    Corrupt,
}

/// <summary>The memory layout of a model's image input tensor.</summary>
public enum TensorLayout
{
    /// <summary>Batch, channels, height, width.</summary>
    Nchw,

    /// <summary>Batch, height, width, channels.</summary>
    Nhwc,
}

/// <summary>The channel order of a model's image input.</summary>
public enum ChannelOrder
{
    /// <summary>Red, green, blue.</summary>
    Rgb,

    /// <summary>Blue, green, red.</summary>
    Bgr,
}

/// <summary>
/// How an image is turned into a model input tensor: <c>value = (pixel / 255 − Mean[c]) / Std[c]</c> after resizing to
/// <see cref="Width"/> × <see cref="Height"/> (letterboxed when <see cref="Letterbox"/>).
/// </summary>
/// <param name="Width">The input width in pixels (&gt; 0).</param>
/// <param name="Height">The input height in pixels (&gt; 0).</param>
/// <param name="Mean">Per-channel means (three values, in <paramref name="Order"/>).</param>
/// <param name="Std">Per-channel standard deviations (three positive values).</param>
/// <param name="Layout">The tensor layout.</param>
/// <param name="Order">The channel order.</param>
/// <param name="Letterbox">Whether to keep the aspect ratio and pad (otherwise stretch).</param>
public sealed record ModelInputSpec(int Width, int Height, IReadOnlyList<float> Mean, IReadOnlyList<float> Std, TensorLayout Layout = TensorLayout.Nchw, ChannelOrder Order = ChannelOrder.Rgb, bool Letterbox = false)
{
    /// <summary>Gets the width (validated positive).</summary>
    public int Width { get; init; } = Width > 0 ? Width : throw new ArgumentOutOfRangeException(nameof(Width), Width, "The input width must be positive.");

    /// <summary>Gets the height (validated positive).</summary>
    public int Height { get; init; } = Height > 0 ? Height : throw new ArgumentOutOfRangeException(nameof(Height), Height, "The input height must be positive.");

    /// <summary>Gets the means (validated: three finite values).</summary>
    public IReadOnlyList<float> Mean { get; init; } = Mean is { Count: 3 } && Mean.All(float.IsFinite)
        ? Mean
        : throw new ArgumentException("Three finite channel means are required.", nameof(Mean));

    /// <summary>Gets the standard deviations (validated: three positive finite values).</summary>
    public IReadOnlyList<float> Std { get; init; } = Std is { Count: 3 } && Std.All(s => s > 0 && float.IsFinite(s))
        ? Std
        : throw new ArgumentException("Three positive channel standard deviations are required.", nameof(Std));

    /// <summary>Creates the ImageNet-normalised spec (mean 0.485/0.456/0.406, std 0.229/0.224/0.225, RGB, NCHW).</summary>
    /// <param name="width">The input width.</param>
    /// <param name="height">The input height.</param>
    /// <returns>The spec.</returns>
    public static ModelInputSpec ImageNet(int width, int height) => new(width, height, [0.485f, 0.456f, 0.406f], [0.229f, 0.224f, 0.225f]);
}

/// <summary>
/// A downloadable model in the catalog (<c>Assets/models.catalog.json</c>). URLs are configuration, never hard-coded in
/// engines; only permissively licensed models may be listed (<see cref="IsPermissiveLicence"/>).
/// </summary>
/// <param name="Id">The stable model id (folder name under <c>%LocalAppData%\PreviewClone\Models\</c>; letters, digits, '.', '-', '_').</param>
/// <param name="Name">The display name shown in the consent sheet.</param>
/// <param name="Capability">The capability the model serves.</param>
/// <param name="Licence">The SPDX licence identifier.</param>
/// <param name="Uri">The absolute HTTPS download address.</param>
/// <param name="SizeBytes">The file size in bytes (&gt; 0).</param>
/// <param name="Sha256">The expected SHA-256 of the file (64 hex digits, stored lower-case).</param>
/// <param name="InputSpec">How images are fed to the model.</param>
public sealed record ModelDescriptor(string Id, string Name, VisionCapability Capability, string Licence, Uri Uri, long SizeBytes, string Sha256, ModelInputSpec InputSpec)
{
    private static readonly string[] PermissiveLicences = ["MIT", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "0BSD", "ISC", "Zlib", "CC0-1.0"];

    /// <summary>Gets the id (validated: 1–64 of letters, digits, '.', '-', '_', not starting with '.').</summary>
    public string Id { get; init; } = IsValidId(Id) ? Id : throw new ArgumentException("A model id must be 1–64 characters of letters, digits, '.', '-' or '_' and must not start with '.'.", nameof(Id));

    /// <summary>Gets the display name (validated non-blank).</summary>
    public string Name { get; init; } = !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : throw new ArgumentException("A model needs a name.", nameof(Name));

    /// <summary>Gets the licence (validated permissive: MIT, Apache-2.0, BSD, ISC, Zlib, CC0).</summary>
    public string Licence { get; init; } = IsPermissiveLicence(Licence) ? Licence.Trim() : throw new ArgumentException($"Licence '{Licence}' is not a permissive licence allowed in the catalog.", nameof(Licence));

    /// <summary>Gets the download address (validated absolute HTTPS, or a loopback HTTP address for tests).</summary>
    public Uri Uri { get; init; } = Uri is { IsAbsoluteUri: true } && (Uri.Scheme == System.Uri.UriSchemeHttps || (Uri.Scheme == System.Uri.UriSchemeHttp && Uri.IsLoopback))
        ? Uri
        : throw new ArgumentException("The model address must be an absolute HTTPS URI (HTTP only on loopback).", nameof(Uri));

    /// <summary>Gets the size (validated positive).</summary>
    public long SizeBytes { get; init; } = SizeBytes > 0 ? SizeBytes : throw new ArgumentOutOfRangeException(nameof(SizeBytes), SizeBytes, "The model size must be positive.");

    /// <summary>Gets the SHA-256 (validated 64 hex digits, normalised to lower case).</summary>
    public string Sha256 { get; init; } = Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigit)
        ? Sha256.ToLowerInvariant()
        : throw new ArgumentException("The SHA-256 must be 64 hexadecimal digits.", nameof(Sha256));

    /// <summary>Gets the input spec (validated non-null).</summary>
    public ModelInputSpec InputSpec { get; init; } = InputSpec ?? throw new ArgumentNullException(nameof(InputSpec));

    /// <summary>Returns whether an SPDX identifier names a licence allowed in the catalog (case-insensitive).</summary>
    /// <param name="spdx">The licence identifier.</param>
    /// <returns><see langword="true"/> for MIT, Apache-2.0, BSD-2/3-Clause, 0BSD, ISC, Zlib and CC0-1.0.</returns>
    public static bool IsPermissiveLicence(string? spdx)
        => !string.IsNullOrWhiteSpace(spdx) && PermissiveLicences.Contains(spdx.Trim(), StringComparer.OrdinalIgnoreCase);

    private static bool IsValidId(string? id)
        => id is { Length: > 0 and <= 64 } && id[0] != '.' && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}

/// <summary>Event data for <see cref="IModelManager.StateChanged"/>.</summary>
/// <param name="modelId">The model.</param>
/// <param name="state">The new state.</param>
public sealed class ModelStateChangedEventArgs(string modelId, ModelInstallState state) : EventArgs
{
    /// <summary>Gets the model id.</summary>
    public string ModelId { get; } = modelId;

    /// <summary>Gets the new state.</summary>
    public ModelInstallState State { get; } = state;
}

/// <summary>
/// Downloads, verifies and deletes catalog models (M3-DESIGN §2). Downloads run only after the user granted
/// <see cref="AiDownloadConsent.Granted"/>; they resume with HTTP range requests into a temp file, verify SHA-256 and move
/// atomically to <see cref="ModelPath"/>. Network errors never crash: they surface as exceptions from
/// <see cref="DownloadAsync"/> and as readiness reasons.
/// </summary>
public interface IModelManager
{
    /// <summary>Raised when a model's install state changes.</summary>
    event EventHandler<ModelStateChangedEventArgs>? StateChanged;

    /// <summary>Returns the catalog.</summary>
    /// <returns>The models.</returns>
    IReadOnlyList<ModelDescriptor> GetModels();

    /// <summary>Returns the install state of a model.</summary>
    /// <param name="modelId">The model id.</param>
    /// <returns>The state.</returns>
    /// <exception cref="KeyNotFoundException">The id is not in the catalog.</exception>
    ModelInstallState GetState(string modelId);

    /// <summary>Downloads (or resumes) and verifies a model.</summary>
    /// <param name="modelId">The model id.</param>
    /// <param name="progress">Receives progress in [0, 1].</param>
    /// <param name="ct">Cancellation token (a cancelled download keeps its partial file for resume).</param>
    /// <returns>A task that completes when the model is installed.</returns>
    /// <exception cref="InvalidOperationException">Consent was not granted.</exception>
    /// <exception cref="InvalidDataException">The downloaded file failed SHA-256 verification.</exception>
    Task DownloadAsync(string modelId, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>Deletes an installed (or corrupt / partial) model.</summary>
    /// <param name="modelId">The model id.</param>
    void Delete(string modelId);

    /// <summary>Returns the path of the model file (whether or not it exists).</summary>
    /// <param name="modelId">The model id.</param>
    /// <returns>The full path.</returns>
    string ModelPath(string modelId);
}
