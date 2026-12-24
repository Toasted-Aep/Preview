using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>What the 3D engine can do on this machine (M4-DESIGN §1, §4).</summary>
/// <param name="NativeUsdAvailable">Whether the native OpenUSD engine (<c>Preview3DEngine.dll</c>) loaded (x64 only).</param>
/// <param name="VolumesAvailable">Whether OpenVDB volumes can be opened.</param>
/// <param name="StormAvailable">Whether the OpenUSD Storm renderer can be used (probed lazily; <see langword="false"/> until probed).</param>
/// <param name="Reason">Why a capability is missing (e.g. "3D scenes need the x64 build of the 3D engine (ARM64 C++ tools not installed)"), or <see langword="null"/>.</param>
public sealed record Scene3DEngineCapabilities(bool NativeUsdAvailable, bool VolumesAvailable, bool StormAvailable, string? Reason)
{
    /// <summary>The reason reported by ARM64 builds, which ship no native engine.</summary>
    public const string Arm64Reason = "3D scenes need the x64 build of the 3D engine (ARM64 C++ tools not installed)";

    /// <summary>Returns capabilities with nothing native available.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The capabilities.</returns>
    public static Scene3DEngineCapabilities None(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new Scene3DEngineCapabilities(false, false, false, reason);
    }
}

/// <summary>
/// The 3D scene engine (Milestone 4): opens USD/USDA/USDC/USDZ through the native engine and PLY/STL/glTF/GLB through managed
/// importers (VDB through the native engine), and hands out one <see cref="IScene3DSession"/> per open document.
/// </summary>
public interface IScene3DEngine : IDocumentEngine
{
    /// <summary>
    /// Gets what the engine can do on this machine. The default (for engines predating Milestone 4) reports that nothing native
    /// is available.
    /// </summary>
    Scene3DEngineCapabilities Capabilities => Scene3DEngineCapabilities.None(NullScene3DEngine.NotAvailableMessage);

    /// <summary>Returns the session of a document this engine opened.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The session (owned by the document's <see cref="PreviewDocument.EngineHandle"/>).</returns>
    /// <exception cref="ArgumentException">The document was not opened by this engine.</exception>
    /// <exception cref="NotSupportedException">The engine has no sessions (the default).</exception>
    IScene3DSession GetSession(PreviewDocument document)
        => throw new NotSupportedException(NullScene3DEngine.NotAvailableMessage);
}

/// <summary>
/// A 3D engine placeholder that claims no extensions and opens nothing. It is deliberately <b>not</b> registered in DI, so no
/// 3D file is routed to it; it remains for tests and for hosts without the Scene3D layer.
/// </summary>
public sealed class NullScene3DEngine : IScene3DEngine
{
    /// <summary>The message of the exception thrown by <see cref="OpenAsync"/>.</summary>
    public const string NotAvailableMessage = "3D documents arrive in Milestone 4.";

    /// <inheritdoc />
    public DocumentKind Kind => DocumentKind.Scene3D;

    /// <inheritdoc />
    public IReadOnlyCollection<string> SupportedExtensions { get; } = [];

    /// <inheritdoc />
    public Scene3DEngineCapabilities Capabilities { get; } = Scene3DEngineCapabilities.None(NotAvailableMessage);

    /// <inheritdoc />
    public bool CanOpen(string extension, ReadOnlySpan<byte> header) => false;

    /// <inheritdoc />
    public Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
        => Task.FromException<PreviewDocument>(new NotSupportedException(NotAvailableMessage));

    /// <inheritdoc />
    public IScene3DSession GetSession(PreviewDocument document) => throw new NotSupportedException(NotAvailableMessage);
}
