namespace PreviewClone.Vault.Capture;

/// <summary>A closed boundary on the pixel-corner lattice, walked with ink on the right (y-down).</summary>
/// <param name="Points">The lattice vertices in walking order (closed implicitly).</param>
/// <param name="IsHole">Whether the contour bounds a hole (counter-clockwise on screen, negative shoelace area).</param>
internal sealed record TracedContour(IReadOnlyList<(int X, int Y)> Points, bool IsHole);

/// <summary>
/// Moore-neighbourhood boundary following with holes. The walk runs along pixel edges (the lattice of pixel corners, as in
/// Potrace's path decomposition), so contours carry the exact area of the ink: at every corner the two pixels ahead in the
/// corner's 2 × 2 Moore neighbourhood decide the turn (left when the ahead-left pixel is ink, which keeps diagonally touching
/// pixels connected — 8-connected ink, 4-connected background — straight when only the ahead-right pixel is ink, otherwise
/// right). Outer boundaries come out clockwise on screen (positive shoelace area in y-down coordinates) and hole boundaries
/// counter-clockwise, which is what non-zero filling needs. Every boundary is traced once, starting at the first unvisited
/// top edge of an ink pixel in raster order.
/// </summary>
internal static class ContourTracer
{
    /// <summary>Traces every outer and hole boundary of the ink mask.</summary>
    /// <param name="mask">The ink mask (row-major).</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <returns>The contours.</returns>
    public static List<TracedContour> Trace(bool[] mask, int width, int height)
    {
        var contours = new List<TracedContour>();
        var visitedTop = new bool[mask.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!mask[(y * width) + x] || (y > 0 && mask[((y - 1) * width) + x]) || visitedTop[(y * width) + x])
                {
                    continue;
                }

                var points = Follow(mask, width, height, x, y, visitedTop);
                contours.Add(new TracedContour(points, SignedArea(points) < 0));
            }
        }

        return contours;
    }

    /// <summary>Returns the shoelace signed area of a lattice polygon (positive = clockwise on screen in y-down coordinates).</summary>
    /// <param name="points">The polygon.</param>
    /// <returns>The signed area.</returns>
    public static double SignedArea(IReadOnlyList<(int X, int Y)> points)
    {
        long sum = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            sum += ((long)a.X * b.Y) - ((long)b.X * a.Y);
        }

        return sum / 2.0;
    }

    private static List<(int X, int Y)> Follow(bool[] mask, int width, int height, int startX, int startY, bool[] visitedTop)
    {
        var points = new List<(int X, int Y)>();
        int vx = startX, vy = startY, dx = 1, dy = 0;
        do
        {
            points.Add((vx, vy));
            if (dx == 1)
            {
                visitedTop[(vy * width) + vx] = true;
            }

            vx += dx;
            vy += dy;
            bool left, right;
            switch ((dx, dy))
            {
                case (1, 0):
                    left = Ink(vx, vy - 1);
                    right = Ink(vx, vy);
                    break;
                case (0, 1):
                    left = Ink(vx, vy);
                    right = Ink(vx - 1, vy);
                    break;
                case (-1, 0):
                    left = Ink(vx - 1, vy);
                    right = Ink(vx - 1, vy - 1);
                    break;
                default:
                    left = Ink(vx - 1, vy - 1);
                    right = Ink(vx, vy - 1);
                    break;
            }

            if (left)
            {
                (dx, dy) = (dy, -dx);
            }
            else if (!right)
            {
                (dx, dy) = (-dy, dx);
            }
        }
        while (vx != startX || vy != startY || dx != 1 || dy != 0);

        return points;

        bool Ink(int x, int y) => x >= 0 && y >= 0 && x < width && y < height && mask[(y * width) + x];
    }
}
