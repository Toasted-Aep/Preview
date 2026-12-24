using System.Text.Json;
using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Core.Abstractions.Preferences;

/// <summary>Serializes <see cref="ColorRgba"/> as a <c>"#RRGGBBAA"</c> string (also reads <c>#RGB</c> and <c>#RRGGBB</c>).</summary>
public sealed class ColorRgbaJsonConverter : JsonConverter<ColorRgba>
{
    /// <inheritdoc />
    public override ColorRgba Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("A colour must be a \"#RRGGBBAA\" string.");
        }

        var text = reader.GetString();
        return ColorRgba.TryParse(text, out var color)
            ? color
            : throw new JsonException($"'{text}' is not a #RGB, #RRGGBB or #RRGGBBAA colour.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ColorRgba value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToHex());
    }
}
