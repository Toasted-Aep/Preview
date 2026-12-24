namespace PreviewClone.Core.Documents;

/// <summary>The engine family that owns a document.</summary>
public enum DocumentKind
{
    /// <summary>A PDF document (PDFium engine).</summary>
    Pdf,

    /// <summary>A raster or HDR image, possibly multi-frame (image engine).</summary>
    Image,

    /// <summary>An OpenUSD / PLY / STL / VDB scene (Milestone 4).</summary>
    Scene3D,
}
