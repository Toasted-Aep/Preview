using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Coordinates;

/// <summary>
/// Explicit bidirectional transform between a 2D document coordinate space and screen pixels (SPEC §10).
/// Overlay hit-testing, selection, crop and annotation placement always go through a mapper; no layer converts
/// coordinates ad hoc.
/// </summary>
public interface IDocumentCoordinateMapper
{
    /// <summary>Gets the document coordinate space.</summary>
    CoordinateSpaceKind Space { get; }

    /// <summary>Gets the document-to-screen transform (screen = physical pixels relative to the canvas).</summary>
    Matrix2D DocumentToScreen { get; }

    /// <summary>Gets the screen-to-document transform.</summary>
    Matrix2D ScreenToDocument { get; }

    /// <summary>Maps a document point to screen pixels.</summary>
    /// <param name="doc">The point in document units.</param>
    /// <returns>The point in screen pixels.</returns>
    PointD ToScreen(PointD doc);

    /// <summary>Maps a screen pixel to document units.</summary>
    /// <param name="screen">The point in screen pixels.</param>
    /// <returns>The point in document units.</returns>
    PointD ToDocument(PointD screen);

    /// <summary>Maps a document rectangle to the bounding box of its screen projection.</summary>
    /// <param name="doc">The rectangle in document units.</param>
    /// <returns>The screen-space bounds.</returns>
    RectD ToScreen(RectD doc);

    /// <summary>Maps a screen rectangle to the bounding box of its document projection.</summary>
    /// <param name="screen">The rectangle in screen pixels.</param>
    /// <returns>The document-space bounds.</returns>
    RectD ToDocument(RectD screen);
}
