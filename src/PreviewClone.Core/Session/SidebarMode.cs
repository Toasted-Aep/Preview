namespace PreviewClone.Core.Session;

/// <summary>The contextual mode of the flush left sidebar.</summary>
public enum SidebarMode
{
    /// <summary>The sidebar is hidden.</summary>
    Hidden,

    /// <summary>Page / image / frame thumbnails.</summary>
    Thumbnails,

    /// <summary>PDF outline.</summary>
    TableOfContents,

    /// <summary>Highlights and notes (excerpt, author, colour badge).</summary>
    HighlightsAndNotes,

    /// <summary>User bookmarks.</summary>
    Bookmarks,

    /// <summary>Responsive grid for sorting and bulk operations.</summary>
    ContactSheet,

    /// <summary>3D scene graph (Milestone 4).</summary>
    ObjectHierarchy,

    /// <summary>3D cameras (Milestone 4).</summary>
    Cameras,
}
