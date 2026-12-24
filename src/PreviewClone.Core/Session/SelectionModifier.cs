namespace PreviewClone.Core.Session;

/// <summary>How a click changes a sidebar selection.</summary>
public enum SelectionModifier
{
    /// <summary>Plain click: select only the clicked item.</summary>
    Replace,

    /// <summary>Ctrl+click: add or remove the clicked item.</summary>
    Toggle,

    /// <summary>Shift+click: select the range from the anchor to the clicked item.</summary>
    ExtendRange,
}
