using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Overlay;

/// <summary>A document's vector markup layer (implemented by the Overlay library).</summary>
public interface IOverlaySceneGraph
{
    /// <summary>Gets the number of top-level markup objects.</summary>
    int Count { get; }

    /// <summary>Gets a value indicating whether there is no markup.</summary>
    bool IsEmpty { get; }

    /// <summary>Raised after the markup changed.</summary>
    event EventHandler? Changed;

    /// <summary>Converts the markup to exchange records (for saving into the PDF / rasterizing into the image).</summary>
    /// <returns>The records.</returns>
    IReadOnlyList<AnnotationRecord> ToAnnotationRecords();

    /// <summary>Replaces the markup with objects built from exchange records (after opening a document).</summary>
    /// <param name="records">The records.</param>
    void LoadFrom(IEnumerable<AnnotationRecord> records);

    /// <summary>Removes all markup.</summary>
    void Clear();
}

/// <summary>Creates the overlay scene graph for a new document.</summary>
public interface IOverlaySceneGraphFactory
{
    /// <summary>Creates an empty scene graph for a document kind.</summary>
    /// <param name="kind">The document kind.</param>
    /// <returns>The scene graph.</returns>
    IOverlaySceneGraph Create(DocumentKind kind);
}
