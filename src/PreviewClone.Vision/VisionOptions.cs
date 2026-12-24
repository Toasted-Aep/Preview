namespace PreviewClone.Vision;

/// <summary>Configuration of the Vision layer (registered as a singleton by <c>AddPreviewCloneVision</c>).</summary>
public sealed class VisionOptions
{
    /// <summary>Gets the default model directory: <c>%LocalAppData%\PreviewClone\Models</c> (M3-DESIGN §1).</summary>
    public static string DefaultModelsDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PreviewClone", "Models");

    /// <summary>Gets the directory models are installed into (one sub-folder per model id).</summary>
    public string ModelsDirectory { get; init; } = DefaultModelsDirectory;

    /// <summary>
    /// Gets an explicit catalog file. When <see langword="null"/>, <c>Assets\models.catalog.json</c> next to the executable is
    /// used if present, else the catalog embedded in this library.
    /// </summary>
    public string? CatalogPath { get; init; }

    /// <summary>Gets a factory for the HTTP handler used for model downloads (tests, proxies); <see langword="null"/> uses a
    /// default <see cref="SocketsHttpHandler"/>.</summary>
    public Func<HttpMessageHandler>? HttpMessageHandlerFactory { get; init; }

    /// <summary>Gets whether the Tier 1 Windows AI (Copilot+ NPU) APIs may be used.</summary>
    public bool EnableWindowsAi { get; init; } = true;

    /// <summary>Gets whether ONNX sessions may use the DirectML execution provider (otherwise CPU only).</summary>
    public bool EnableDirectML { get; init; } = true;

    /// <summary>
    /// Gets the LUID of the D3D12 adapter the app renders with; DirectML sessions run on the DXGI adapter with this LUID.
    /// When <see langword="null"/> the adapter is matched by the shared GPU device's description, else the default adapter.
    /// </summary>
    public long? AdapterLuid { get; init; }

    /// <summary>Gets the longest side of the CPU fallback segmentation grid (M3-DESIGN §2: ≤ 512).</summary>
    public int SegmentationGridSize { get; init; } = 512;
}
