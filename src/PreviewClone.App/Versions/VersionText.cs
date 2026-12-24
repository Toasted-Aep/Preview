using System.Globalization;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.App.Versions;

/// <summary>User-facing wording of versions: reasons, marks, dates and sizes (Version History timeline, Revert To).</summary>
internal static class VersionText
{
    /// <summary>Returns the label of a snapshot reason (<see cref="VersionReasons"/>).</summary>
    /// <param name="reason">The stored reason.</param>
    /// <returns>The label.</returns>
    public static string Reason(string? reason) => reason switch
    {
        VersionReasons.Opened => "Opened",
        VersionReasons.BeforeSave => "Before saving",
        VersionReasons.Saved => "Saved",
        VersionReasons.BeforeRestore => "Before restoring",
        VersionReasons.AutoSave => "Before Auto-Save",
        VersionReasons.Manual => "Saved version",
        null or "" => "Version",
        _ => char.ToUpperInvariant(reason[0]) + reason[1..].Replace('-', ' '),
    };

    /// <summary>Returns how meaningful a reason is when several snapshots hold the same content (higher wins).</summary>
    /// <param name="reason">The stored reason.</param>
    /// <returns>The rank.</returns>
    public static int ReasonRank(string? reason) => reason switch
    {
        VersionReasons.Manual => 6,
        VersionReasons.Saved => 5,
        VersionReasons.Opened => 4,
        VersionReasons.BeforeRestore => 3,
        VersionReasons.AutoSave => 2,
        VersionReasons.BeforeSave => 1,
        _ => 0,
    };

    /// <summary>Returns the badge text of a mark ("Last Opened", "Last Saved"), or <see langword="null"/>.</summary>
    /// <param name="mark">The mark.</param>
    /// <returns>The badge.</returns>
    public static string? Mark(VersionMark mark) => mark switch
    {
        VersionMark.LastOpened => "Last Opened",
        VersionMark.LastSaved => "Last Saved",
        _ => null,
    };

    /// <summary>Formats a version time relative to <paramref name="now"/>: "Today, 14:32:05", "Yesterday, 09:10:41" or the long date.</summary>
    /// <param name="createdAt">The version time.</param>
    /// <param name="now">The current local time.</param>
    /// <param name="culture">The display culture.</param>
    /// <returns>The text.</returns>
    public static string When(DateTimeOffset createdAt, DateTimeOffset now, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        var local = createdAt.ToOffset(now.Offset);
        var days = (now.Date - local.Date).Days;
        var time = local.ToString(days is 0 or 1 ? "T" : "t", culture); // seconds for recent versions: Auto-Save makes several a minute
        return days switch
        {
            0 => $"Today, {time}",
            1 => $"Yesterday, {time}",
            > 1 and < 7 => $"{local.ToString("dddd", culture)}, {time}",
            _ => $"{local.ToString("d MMM yyyy", culture)}, {time}",
        };
    }

    /// <summary>Formats a byte count ("812 KB", "4.2 MB").</summary>
    /// <param name="bytes">The size.</param>
    /// <returns>The text.</returns>
    public static string Size(long bytes) => Views.Sheets.FormatBytes(Math.Max(0, bytes));
}
