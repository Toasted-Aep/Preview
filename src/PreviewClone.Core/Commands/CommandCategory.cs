namespace PreviewClone.Core.Commands;

/// <summary>The kind of edit a command performs. All categories share one per-document timeline.</summary>
public enum CommandCategory
{
    /// <summary>Page-tree / frame-order edits (reorder, delete, insert, rotate, CropBox).</summary>
    Structural,

    /// <summary>Destructive pixel edits (crop, resize, rotate pixels, delete to transparency).</summary>
    Raster,

    /// <summary>Colour edits (Adjust Color, profile assignment).</summary>
    Color,

    /// <summary>Vector markup edits.</summary>
    Vector,

    /// <summary>USD prim edits (Milestone 4).</summary>
    Scene3D,

    /// <summary>Metadata edits (keywords, alt text, location removal).</summary>
    Metadata,

    /// <summary>Selection changes that participate in undo.</summary>
    Selection,
}
