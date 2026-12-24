using System.Text.Json;
using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Serialization;

/// <summary>Serialises <see cref="PointD"/> as a compact <c>[x, y]</c> array.</summary>
public sealed class PointDJsonConverter : JsonConverter<PointD>
{
    /// <inheritdoc />
    public override PointD Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = GeometryJson.ReadArray(ref reader, 2, "point");
        return new PointD(values[0], values[1]);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, PointD value, JsonSerializerOptions options)
        => GeometryJson.WriteArray(writer, value.X, value.Y);
}

/// <summary>Serialises <see cref="RectD"/> as a compact <c>[x, y, width, height]</c> array.</summary>
public sealed class RectDJsonConverter : JsonConverter<RectD>
{
    /// <inheritdoc />
    public override RectD Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = GeometryJson.ReadArray(ref reader, 4, "rectangle");
        return new RectD(values[0], values[1], values[2], values[3]);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, RectD value, JsonSerializerOptions options)
        => GeometryJson.WriteArray(writer, value.X, value.Y, value.Width, value.Height);
}

/// <summary>Serialises <see cref="SizeD"/> as a compact <c>[width, height]</c> array.</summary>
public sealed class SizeDJsonConverter : JsonConverter<SizeD>
{
    /// <inheritdoc />
    public override SizeD Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var values = GeometryJson.ReadArray(ref reader, 2, "size");
        return new SizeD(values[0], values[1]);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, SizeD value, JsonSerializerOptions options)
        => GeometryJson.WriteArray(writer, value.Width, value.Height);
}

/// <summary>Shared helpers of the geometry converters.</summary>
internal static class GeometryJson
{
    public static double[] ReadArray(ref Utf8JsonReader reader, int count, string what)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected a {what} array.");
        }

        var values = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.Number)
            {
                throw new JsonException($"A {what} needs {count} numbers.");
            }

            values[i] = reader.GetDouble();
        }

        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
        {
            throw new JsonException($"A {what} has exactly {count} numbers.");
        }

        return values;
    }

    public static void WriteArray(Utf8JsonWriter writer, params ReadOnlySpan<double> values)
    {
        writer.WriteStartArray();
        foreach (var v in values)
        {
            writer.WriteNumberValue(double.IsFinite(v) ? v : 0);
        }

        writer.WriteEndArray();
    }
}

/// <summary>
/// Serialises a closed <see cref="BezierContour"/> as one flat number array: the start point followed by the three remaining
/// control points of every cubic segment (<c>[x0, y0, c1x, c1y, c2x, c2y, x1, y1, ...]</c>).
/// </summary>
public sealed class BezierContourJsonConverter : JsonConverter<BezierContour>
{
    /// <inheritdoc />
    public override BezierContour Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected a contour array.");
        }

        var values = new List<double>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number)
            {
                throw new JsonException("A contour array holds numbers only.");
            }

            values.Add(reader.GetDouble());
        }

        if (values.Count < 8 || (values.Count - 2) % 6 != 0)
        {
            throw new JsonException("A contour needs a start point and whole cubic segments.");
        }

        var segments = new CubicBezier[(values.Count - 2) / 6];
        var current = new PointD(values[0], values[1]);
        for (var i = 0; i < segments.Length; i++)
        {
            var o = 2 + (i * 6);
            var end = new PointD(values[o + 4], values[o + 5]);
            segments[i] = new CubicBezier(current, new PointD(values[o], values[o + 1]), new PointD(values[o + 2], values[o + 3]), end);
            current = end;
        }

        try
        {
            return new BezierContour(segments);
        }
        catch (ArgumentException ex)
        {
            throw new JsonException("The contour is not closed or not finite.", ex);
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, BezierContour value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartArray();
        writer.WriteNumberValue(value.Segments[0].P0.X);
        writer.WriteNumberValue(value.Segments[0].P0.Y);
        foreach (var s in value.Segments)
        {
            writer.WriteNumberValue(s.P1.X);
            writer.WriteNumberValue(s.P1.Y);
            writer.WriteNumberValue(s.P2.X);
            writer.WriteNumberValue(s.P2.Y);
            writer.WriteNumberValue(s.P3.X);
            writer.WriteNumberValue(s.P3.Y);
        }

        writer.WriteEndArray();
    }
}
