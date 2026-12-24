using PreviewClone.Core.Abstractions.Scene3D;

namespace PreviewClone.Scene3D.Export;

/// <summary>Settings of <see cref="Scene3DExportService"/> supplied by the composition root.</summary>
public sealed record Scene3DExportServiceOptions
{
    /// <summary>Gets the default options.</summary>
    public static Scene3DExportServiceOptions Default { get; } = new();

    /// <summary>
    /// Gets a hook called on every renderer the service creates, before the scene is set. The App uses it to attach the
    /// OpenUSD Storm frame provider (<c>D3D12Scene3DRenderer.SetExternalFrameProvider</c> over
    /// <see cref="Scene3DSession.RenderStormFrameAsync"/>); without it a Storm export renders with D3D12 PBR.
    /// </summary>
    public Action<IScene3DRenderer, IScene3DSession>? ConfigureRenderer { get; init; }

    /// <summary>Gets the folder for intermediate files (HEVC elementary encodes), or <see langword="null"/> for the system temp folder.</summary>
    public string? TempDirectory { get; init; }
}
