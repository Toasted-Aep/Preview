namespace PreviewClone.Core.Commands;

/// <summary>What a toolbar action applies to.</summary>
public enum BatchScope
{
    /// <summary>The active document (its selected pages, or its current page).</summary>
    ActiveItem,

    /// <summary>Every document multi-selected in the sidebar: one command per document, on its own stack.</summary>
    SelectedItems,

    /// <summary>The pages multi-selected inside the active PDF: one (composite) command on that document.</summary>
    SelectedPages,
}
