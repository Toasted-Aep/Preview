namespace PreviewClone.Core.Session;

/// <summary>How several images opened together are arranged (Settings → Images).</summary>
public enum OpenGroupingPolicy
{
    /// <summary>All files open in one window, grouped in the sidebar.</summary>
    GroupInOneWindow,

    /// <summary>Each file opens in its own window.</summary>
    SeparateWindows,
}
