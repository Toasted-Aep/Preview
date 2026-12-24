using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// Decides whether an annotation read from the file still matches the record the overlay wants written, so unchanged
/// annotations can be left untouched on save (see <see cref="NativeDocument.ReplaceMarkupAnnotations"/>).
/// </summary>
/// <remarks>
/// The comparison covers everything the exchange record carries except volatile UI state (<see cref="AnnotationRecord.IsOpen"/>)
/// and the modification date. Coordinates are compared with a small tolerance because PDF stores single-precision floats
/// and the overlay round-trips some kinds (curved arrows) through their parameters; colours tolerate the rounding of
/// opacity folding. The overlay shows a text box that does not say how it is set with defaults
/// (<see cref="AnnotationTextLayout.Unspecified"/>) and writes those into the record, which is no change of the box.
/// </remarks>
internal static class AnnotationRecordMatcher
{
    /// <summary>The coordinate tolerance in PDF points.</summary>
    public const double PointTolerance = 0.05;

    private const int ColorTolerance = 2;

    /// <summary>Returns whether <paramref name="existing"/> (read from the file) and <paramref name="wanted"/> describe the same annotation content.</summary>
    /// <param name="existing">The record read from the native annotation.</param>
    /// <param name="wanted">The record to be written.</param>
    /// <returns><see langword="true"/> when writing <paramref name="wanted"/> would not change the annotation.</returns>
    public static bool SameContent(AnnotationRecord existing, AnnotationRecord wanted)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(wanted);
        if (existing.Kind != wanted.Kind
            || !Close(existing.Stroke, wanted.Stroke)
            || !Close(existing.Fill, wanted.Fill)
            || Math.Abs(existing.StrokeWidth - wanted.StrokeWidth) > 0.01
            || !SameText(existing.Contents, wanted.Contents)
            || !SameText(existing.Author, wanted.Author)
            || !SameText(existing.PrivateMarker, wanted.PrivateMarker)
            || !Close(existing.BorderColor, wanted.BorderColor)
            || existing.HasBorder != wanted.HasBorder
            || existing.CombCells != wanted.CombCells
            || !Close(existing.FontSize, wanted.FontSize)
            || !SameLayout(existing.TextLayout, wanted.TextLayout)
            || !SameDash(existing.BorderDash, wanted.BorderDash)
            || !SameAppearance(existing.VectorAppearance, wanted.VectorAppearance))
        {
            return false;
        }

        return existing.Kind switch
        {
            AnnotationKind.Ink => SamePaths(existing.InkPaths, wanted.InkPaths),
            AnnotationKind.Line or AnnotationKind.Arrow or AnnotationKind.Polygon => SamePoints(existing.Vertices, wanted.Vertices),
            AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut => SameRects(existing.QuadRects, wanted.QuadRects),
            _ => Close(existing.Bounds.Normalize(), wanted.Bounds.Normalize()),
        };
    }

    private static bool Close(double? a, double? b) => a is null ? b is null : b is not null && Math.Abs(a.Value - b.Value) <= 0.01;

    private static bool SameLayout(AnnotationTextLayout? existing, AnnotationTextLayout? wanted)
    {
        if (wanted is null)
        {
            return existing is null;
        }

        existing ??= AnnotationTextLayout.Unspecified;
        return string.Equals(existing.FontFamily, wanted.FontFamily, StringComparison.OrdinalIgnoreCase)
            && Math.Abs(existing.FontSize - wanted.FontSize) <= 0.001
            && Math.Abs(existing.Padding - wanted.Padding) <= 0.001
            && existing.RotationDegrees == wanted.RotationDegrees
            && existing.Alignment == wanted.Alignment;
    }

    private static bool SameDash(IReadOnlyList<double>? a, IReadOnlyList<double>? b)
    {
        a ??= [];
        b ??= [];
        return a.Count == b.Count && a.Zip(b).All(p => Math.Abs(p.First - p.Second) <= 0.001);
    }

    private static bool SameAppearance(AnnotationVectorAppearance? a, AnnotationVectorAppearance? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (!Close(a.Fill, b.Fill) || a.Paths.Count != b.Paths.Count)
        {
            return false;
        }

        for (var p = 0; p < a.Paths.Count; p++)
        {
            var left = a.Paths[p].Segments;
            var right = b.Paths[p].Segments;
            if (left.Count != right.Count)
            {
                return false;
            }

            for (var i = 0; i < left.Count; i++)
            {
                if (!Close(left[i].P0, right[i].P0) || !Close(left[i].P1, right[i].P1) || !Close(left[i].P2, right[i].P2) || !Close(left[i].P3, right[i].P3))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool SameText(string? a, string? b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

    private static bool Close(ColorRgba a, ColorRgba b)
        => Math.Abs(a.R - b.R) <= ColorTolerance && Math.Abs(a.G - b.G) <= ColorTolerance
           && Math.Abs(a.B - b.B) <= ColorTolerance && Math.Abs(a.A - b.A) <= ColorTolerance;

    private static bool Close(ColorRgba? a, ColorRgba? b)
        => a is null ? b is null : b is not null && Close(a.Value, b.Value);

    private static bool Close(PointD a, PointD b) => Math.Abs(a.X - b.X) <= PointTolerance && Math.Abs(a.Y - b.Y) <= PointTolerance;

    private static bool Close(RectD a, RectD b)
        => Math.Abs(a.X - b.X) <= PointTolerance && Math.Abs(a.Y - b.Y) <= PointTolerance
           && Math.Abs(a.Width - b.Width) <= PointTolerance && Math.Abs(a.Height - b.Height) <= PointTolerance;

    private static bool SamePoints(IReadOnlyList<PointD>? a, IReadOnlyList<PointD>? b)
    {
        a ??= [];
        b ??= [];
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!Close(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SamePaths(IReadOnlyList<IReadOnlyList<PointD>>? a, IReadOnlyList<IReadOnlyList<PointD>>? b)
    {
        var left = (a ?? []).Where(p => p is { Count: > 0 }).ToArray();
        var right = (b ?? []).Where(p => p is { Count: > 0 }).ToArray();
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (!SamePoints(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameRects(IReadOnlyList<RectD>? a, IReadOnlyList<RectD>? b)
    {
        a ??= [];
        b ??= [];
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!Close(a[i].Normalize(), b[i].Normalize()))
            {
                return false;
            }
        }

        return true;
    }
}
