using System.Text.Json.Serialization;

namespace PreviewClone.App.Services;

/// <summary>Optional items of the customisable toolbar palette (SPEC §3).</summary>
public enum OptionalToolbarItem
{
    /// <summary>Actual Size button.</summary>
    ActualSize,

    /// <summary>Zoom to Fit button.</summary>
    ZoomToFit,

    /// <summary>Back / Forward hyperlink-history arrows.</summary>
    BackForward,

    /// <summary>Page number jump box.</summary>
    PageNumber,

    /// <summary>Slideshow button.</summary>
    Slideshow,

    /// <summary>Magnify (loupe cursor) toggle.</summary>
    Magnify,

    /// <summary>Selection mode dropdown.</summary>
    SelectionMode,

    /// <summary>Print button.</summary>
    Print,
}

/// <summary>
/// Shell-only state persisted next to the preferences (<c>shell.json</c>). It holds what <c>PreviewPreferences</c> has
/// no field for yet (see the App's Core change requests): toolbar customisation, sidebar width and last viewed pages.
/// </summary>
public sealed record ShellState
{
    /// <summary>The maximum number of remembered last-viewed pages.</summary>
    public const int MaxRememberedPages = 200;

    /// <summary>Gets the default state.</summary>
    public static ShellState Default { get; } = new();

    /// <summary>Gets the optional toolbar items the user added.</summary>
    public IReadOnlyList<OptionalToolbarItem> ToolbarItems { get; init; } = [];

    /// <summary>Gets the sidebar width in DIPs.</summary>
    public double SidebarWidth { get; init; } = 224;

    /// <summary>Gets the last viewed page per PDF path (case-insensitive keys).</summary>
    public IReadOnlyDictionary<string, int> LastViewedPages { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets the most recently used paths, newest first (keeps <see cref="LastViewedPages"/> bounded).</summary>
    public IReadOnlyList<string> RecentPaths { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether View › HDR Display was turned off (HDR content then stays SDR). Stored inverted so
    /// state files written before Milestone 2 (no such key) mean "allowed".
    /// </summary>
    public bool HdrDisabled { get; init; }
}

/// <summary>Source-generated JSON metadata for <see cref="ShellState"/> (trim/AOT friendly).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ShellState))]
internal sealed partial class ShellStateJsonContext : JsonSerializerContext;
