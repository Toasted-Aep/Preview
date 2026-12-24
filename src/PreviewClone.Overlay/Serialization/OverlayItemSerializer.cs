using System.Text.Json;
using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Serialization;

/// <summary>The decoded content of an overlay clipboard payload.</summary>
/// <param name="Space">The coordinate space the items were copied from.</param>
/// <param name="Items">The items in z-order.</param>
public sealed record OverlayClipboardPayload(CoordinateSpaceKind Space, IReadOnlyList<OverlayItem> Items);

/// <summary>
/// JSON serialisation of overlay items for copy/paste (and any other private persistence). The format is versioned
/// (<see cref="FormatId"/>) and contains the full, lossless item model, unlike <see cref="AnnotationRecordConverter"/>.
/// </summary>
public static class OverlayItemSerializer
{
    /// <summary>The clipboard format name the App registers for overlay items.</summary>
    public const string ClipboardFormat = "PreviewClone.OverlayItems";

    /// <summary>The format identifier written into every payload.</summary>
    public const string FormatId = "previewclone.overlay/1";

    /// <summary>The default paste offset in screen pixels (each successive paste is offset again).</summary>
    public const double DefaultPasteOffsetPixels = 12;

    /// <summary>Gets the serializer options (camelCase, string enums, compact geometry arrays).</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>Serialises items into a clipboard payload.</summary>
    /// <param name="items">The items (z-order is kept).</param>
    /// <param name="space">The coordinate space of the items.</param>
    /// <returns>The JSON text.</returns>
    public static string Serialize(IEnumerable<OverlayItem> items, CoordinateSpaceKind space)
    {
        ArgumentNullException.ThrowIfNull(items);
        var envelope = new Envelope { Format = FormatId, Space = space, Items = items.ToList() };
        return JsonSerializer.Serialize(envelope, Options);
    }

    /// <summary>Parses a clipboard payload.</summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="payload">The decoded payload.</param>
    /// <returns><see langword="true"/> when the text is a valid payload of this format.</returns>
    public static bool TryDeserialize(string? json, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OverlayClipboardPayload? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(json, Options);
            if (envelope is null || envelope.Format != FormatId || envelope.Items is null || envelope.Items.Any(i => i is null))
            {
                return false;
            }

            payload = new OverlayClipboardPayload(envelope.Space, envelope.Items);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            // An item property rejected its value (negative page index, NaN geometry, ...).
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Prepares copied items for pasting: new identities, moved by <paramref name="offset"/> (document units) and, when
    /// given, re-targeted to another page.
    /// </summary>
    /// <param name="items">The copied items.</param>
    /// <param name="offset">The offset in document units.</param>
    /// <param name="targetPageIndex">The page to paste onto, or <see langword="null"/> to keep each item's page.</param>
    /// <param name="targetPageId">The identifier of that page, or <see langword="null"/>.</param>
    /// <param name="modified">The modification stamp for the pasted items, or <see langword="null"/>.</param>
    /// <returns>The items to insert.</returns>
    public static IReadOnlyList<OverlayItem> PrepareForPaste(
        IEnumerable<OverlayItem> items,
        PointD offset,
        int? targetPageIndex = null,
        Guid? targetPageId = null,
        DateTimeOffset? modified = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = new List<OverlayItem>();
        foreach (var item in items)
        {
            var copy = item.WithNewIdentity();
            if (item.IsMovable && (offset.X != 0 || offset.Y != 0))
            {
                copy = copy.Translate(offset.X, offset.Y);
            }

            if (targetPageIndex is { } page)
            {
                copy = copy with { PageIndex = page, PageId = targetPageId };
            }

            if (modified is not null)
            {
                copy = copy with { Modified = modified };
            }

            result.Add(copy);
        }

        return result;
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.Strict,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new PointDJsonConverter());
        options.Converters.Add(new RectDJsonConverter());
        options.Converters.Add(new SizeDJsonConverter());
        options.Converters.Add(new BezierContourJsonConverter());
        options.Converters.Add(new ColorRgbaJsonConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class Envelope
    {
        public string? Format { get; set; }

        public CoordinateSpaceKind Space { get; set; }

        public List<OverlayItem>? Items { get; set; }
    }
}
