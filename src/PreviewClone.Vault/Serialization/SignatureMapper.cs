using System.Security.Cryptography;
using System.Text.Json;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Vault.Serialization;

/// <summary>Maps <see cref="VectorSignature"/> to and from its storage DTO and computes content hashes for the sync merge.</summary>
internal static class SignatureMapper
{
    /// <summary>Converts a signature to its DTO.</summary>
    /// <param name="signature">The signature.</param>
    /// <returns>The DTO.</returns>
    public static SignatureDto ToDto(VectorSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var strokes = new List<double[]>(signature.Strokes.Count);
        foreach (var stroke in signature.Strokes)
        {
            var data = new double[stroke.Points.Count * 3];
            for (var i = 0; i < stroke.Points.Count; i++)
            {
                var p = stroke.Points[i];
                data[i * 3] = p.X;
                data[(i * 3) + 1] = p.Y;
                data[(i * 3) + 2] = p.Pressure;
            }

            strokes.Add(data);
        }

        var outlines = new List<double[]>(signature.Outlines.Count);
        foreach (var contour in signature.Outlines)
        {
            var segments = contour.Segments;
            var data = new double[2 + (segments.Count * 6)];
            data[0] = segments[0].P0.X;
            data[1] = segments[0].P0.Y;
            for (var i = 0; i < segments.Count; i++)
            {
                var s = segments[i];
                var o = 2 + (i * 6);
                data[o] = s.P1.X;
                data[o + 1] = s.P1.Y;
                data[o + 2] = s.P2.X;
                data[o + 3] = s.P2.Y;
                data[o + 4] = s.P3.X;
                data[o + 5] = s.P3.Y;
            }

            outlines.Add(data);
        }

        var b = signature.Bounds;
        return new SignatureDto
        {
            Id = signature.Id,
            Name = signature.Name,
            CreatedAt = signature.CreatedAt,
            ModifiedAt = signature.ModifiedAt,
            Source = signature.Source,
            StrokeWidth = signature.StrokeWidth,
            Baseline = signature.Baseline,
            Bounds = [b.X, b.Y, b.Width, b.Height],
            Strokes = strokes,
            Outlines = outlines,
        };
    }

    /// <summary>Converts a DTO back to a signature.</summary>
    /// <param name="dto">The DTO.</param>
    /// <returns>The signature.</returns>
    /// <exception cref="InvalidDataException">The DTO is malformed.</exception>
    public static VectorSignature FromDto(SignatureDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        try
        {
            if (dto.Bounds is not { Length: 4 })
            {
                throw new InvalidDataException("The signature bounds are malformed.");
            }

            var strokes = new List<SignatureStroke>();
            foreach (var data in dto.Strokes ?? [])
            {
                if (data is null || data.Length == 0 || data.Length % 3 != 0)
                {
                    throw new InvalidDataException("A signature stroke is malformed.");
                }

                var points = new StrokePoint[data.Length / 3];
                for (var i = 0; i < points.Length; i++)
                {
                    points[i] = new StrokePoint(data[i * 3], data[(i * 3) + 1], data[(i * 3) + 2]);
                }

                strokes.Add(new SignatureStroke(points));
            }

            var outlines = new List<BezierContour>();
            foreach (var data in dto.Outlines ?? [])
            {
                if (data is null || data.Length < 8 || (data.Length - 2) % 6 != 0)
                {
                    throw new InvalidDataException("A signature outline is malformed.");
                }

                var count = (data.Length - 2) / 6;
                var segments = new CubicBezier[count];
                var start = new PointD(data[0], data[1]);
                for (var i = 0; i < count; i++)
                {
                    var o = 2 + (i * 6);
                    var end = new PointD(data[o + 4], data[o + 5]);
                    segments[i] = new CubicBezier(start, new PointD(data[o], data[o + 1]), new PointD(data[o + 2], data[o + 3]), end);
                    start = end;
                }

                outlines.Add(new BezierContour(segments));
            }

            var signature = new VectorSignature(
                dto.Id,
                dto.Name,
                dto.CreatedAt,
                strokes,
                outlines,
                new RectD(dto.Bounds[0], dto.Bounds[1], dto.Bounds[2], dto.Bounds[3]),
                dto.Baseline,
                dto.Source)
            {
                ModifiedAt = dto.ModifiedAt,
            };
            return dto.StrokeWidth > 0 ? signature with { StrokeWidth = dto.StrokeWidth } : signature;
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"Signature {dto.Id} is malformed: {ex.Message}", ex);
        }
    }

    /// <summary>Returns the SHA-256 hash (hex) of the full entry (name and times included).</summary>
    /// <param name="dto">The DTO.</param>
    /// <returns>The hash.</returns>
    public static string ContentHash(SignatureDto dto)
        => "S:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(dto, VaultJsonContext.Default.SignatureDto)));

    /// <summary>Returns the SHA-256 hash (hex) of the ink only (name, id and times excluded).</summary>
    /// <param name="dto">The DTO.</param>
    /// <returns>The hash.</returns>
    public static string GeometryHash(SignatureDto dto)
        => ContentHash(dto with { Id = Guid.Empty, Name = "", CreatedAt = default, ModifiedAt = default });
}
