using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PreviewClone.Core.Abstractions.Preferences;

/// <summary>Reads settings that an earlier version of the App may have written.</summary>
public static class StoredJson
{
    /// <summary>
    /// Reads an object; what is missing in the file has the value it has in <paramref name="defaults"/>. The source-generated
    /// serializer alone sets a missing <c>init</c> property to zero, so every setting added in an update would start as off.
    /// </summary>
    /// <typeparam name="T">The type.</typeparam>
    /// <param name="stream">The file.</param>
    /// <param name="typeInfo">The metadata of the type; its reading options also apply to the file.</param>
    /// <param name="defaults">The default values.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The object.</returns>
    /// <exception cref="JsonException">The file does not contain an object, or a value does not fit.</exception>
    public static async Task<T> ReadAsync<T>(Stream stream, JsonTypeInfo<T> typeInfo, T defaults, CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(defaults);
        var options = new JsonDocumentOptions
        {
            CommentHandling = typeInfo.Options.ReadCommentHandling,
            AllowTrailingCommas = typeInfo.Options.AllowTrailingCommas,
            MaxDepth = typeInfo.Options.MaxDepth,
        };
        using var file = await JsonDocument.ParseAsync(stream, options, ct).ConfigureAwait(false);
        if (file.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException($"The file contains {file.RootElement.ValueKind} instead of an object.");
        }

        var merged = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(merged))
        {
            writer.WriteStartObject();
            foreach (var property in JsonSerializer.SerializeToElement(defaults, typeInfo).EnumerateObject())
            {
                if (!file.RootElement.TryGetProperty(property.Name, out _))
                {
                    property.WriteTo(writer);
                }
            }

            foreach (var property in file.RootElement.EnumerateObject())
            {
                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize(merged.WrittenSpan, typeInfo)!;
    }
}
