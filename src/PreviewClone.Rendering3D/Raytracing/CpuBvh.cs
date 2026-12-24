using System.Numerics;
using System.Runtime.CompilerServices;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>
/// A binned-SAH bounding volume hierarchy over world-space triangles for the managed path tracer. Nodes are flattened
/// depth-first (the left child follows its parent); leaves hold up to <see cref="MaxLeafSize"/> triangles.
/// </summary>
internal sealed class CpuBvh
{
    /// <summary>The largest leaf.</summary>
    public const int MaxLeafSize = 4;

    private const int Bins = 16;
    private readonly Node[] _nodes;
    private readonly int[] _order;
    private readonly int _nodeCount;

    /// <summary>Builds the hierarchy over triangles given by their three vertices.</summary>
    public CpuBvh(Vector3[] p0, Vector3[] p1, Vector3[] p2)
    {
        var count = p0.Length;
        _order = new int[count];
        _nodes = new Node[Math.Max(1, (2 * count) - 1)];
        var centroids = new Vector3[count];
        var mins = new Vector3[count];
        var maxs = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            _order[i] = i;
            mins[i] = Vector3.Min(p0[i], Vector3.Min(p1[i], p2[i]));
            maxs[i] = Vector3.Max(p0[i], Vector3.Max(p1[i], p2[i]));
            centroids[i] = (mins[i] + maxs[i]) * 0.5f;
        }

        if (count == 0)
        {
            _nodes[0] = new Node { Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue), First = 0, Count = 0 };
            _nodeCount = 1;
            return;
        }

        var next = 0;
        Build(0, count, ref next, centroids, mins, maxs);
        _nodeCount = next;
    }

    /// <summary>Gets the triangle indices in leaf order.</summary>
    public ReadOnlySpan<int> Order => _order;

    /// <summary>Gets the number of nodes.</summary>
    public int NodeCount => _nodeCount;

    /// <summary>Visits every leaf whose box the ray enters before <paramref name="tMax"/> (front to back, approximately).</summary>
    /// <param name="origin">The ray origin.</param>
    /// <param name="direction">The ray direction.</param>
    /// <param name="tMax">The current far limit (updated by the visitor through its return value).</param>
    /// <param name="visitor">Called with the triangle index; returns the new far limit, or a negative value to stop.</param>
    public void Traverse<TVisitor>(Vector3 origin, Vector3 direction, float tMax, ref TVisitor visitor)
        where TVisitor : struct, ITriangleVisitor
    {
        if (_order.Length == 0)
        {
            return;
        }

        var inv = new Vector3(1f / NonZero(direction.X), 1f / NonZero(direction.Y), 1f / NonZero(direction.Z));
        Span<int> stack = stackalloc int[128];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            var index = stack[--top];
            ref readonly var node = ref _nodes[index];
            if (!Slab(node.Min, node.Max, origin, inv, tMax))
            {
                continue;
            }

            if (node.Count > 0)
            {
                for (var i = 0; i < node.Count; i++)
                {
                    var t = visitor.Visit(_order[node.First + i], tMax);
                    if (t < 0f)
                    {
                        return;
                    }

                    tMax = t;
                }

                continue;
            }

            // Children: left = index + 1, right = node.First; visit the nearer first (pushed last).
            var left = index + 1;
            var right = node.First;
            var axis = node.Axis;
            if (direction[axis] < 0f)
            {
                (left, right) = (right, left);
            }

            if (top + 2 > stack.Length)
            {
                continue;
            }

            stack[top++] = right;
            stack[top++] = left;
        }
    }

    private static float NonZero(float v) => MathF.Abs(v) < 1e-30f ? (v < 0f ? -1e-30f : 1e-30f) : v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Slab(Vector3 min, Vector3 max, Vector3 origin, Vector3 inv, float tMax)
    {
        var t0 = (min - origin) * inv;
        var t1 = (max - origin) * inv;
        var near = Vector3.Min(t0, t1);
        var far = Vector3.Max(t0, t1);
        var enter = MathF.Max(MathF.Max(near.X, near.Y), MathF.Max(near.Z, 0f));
        var exit = MathF.Min(MathF.Min(far.X, far.Y), MathF.Min(far.Z, tMax));
        return enter <= exit && !float.IsNaN(enter) && !float.IsNaN(exit);
    }

    private int Build(int start, int end, ref int next, Vector3[] centroids, Vector3[] mins, Vector3[] maxs)
    {
        var index = next++;
        var boundsMin = new Vector3(float.MaxValue);
        var boundsMax = new Vector3(float.MinValue);
        var centroidMin = new Vector3(float.MaxValue);
        var centroidMax = new Vector3(float.MinValue);
        for (var i = start; i < end; i++)
        {
            var t = _order[i];
            boundsMin = Vector3.Min(boundsMin, mins[t]);
            boundsMax = Vector3.Max(boundsMax, maxs[t]);
            centroidMin = Vector3.Min(centroidMin, centroids[t]);
            centroidMax = Vector3.Max(centroidMax, centroids[t]);
        }

        var count = end - start;
        var extent = centroidMax - centroidMin;
        var axis = extent.X > extent.Y ? (extent.X > extent.Z ? 0 : 2) : (extent.Y > extent.Z ? 1 : 2);
        if (count <= MaxLeafSize || extent[axis] <= 1e-12f)
        {
            _nodes[index] = new Node { Min = boundsMin, Max = boundsMax, First = start, Count = count };
            return index;
        }

        // Binned SAH along the widest centroid axis.
        Span<int> binCount = stackalloc int[Bins];
        Span<Vector3> binMin = stackalloc Vector3[Bins];
        Span<Vector3> binMax = stackalloc Vector3[Bins];
        binMin.Fill(new Vector3(float.MaxValue));
        binMax.Fill(new Vector3(float.MinValue));
        var scale = Bins / extent[axis];
        for (var i = start; i < end; i++)
        {
            var t = _order[i];
            var b = Math.Min(Bins - 1, (int)((centroids[t][axis] - centroidMin[axis]) * scale));
            binCount[b]++;
            binMin[b] = Vector3.Min(binMin[b], mins[t]);
            binMax[b] = Vector3.Max(binMax[b], maxs[t]);
        }

        Span<float> leftCost = stackalloc float[Bins];
        var accMin = new Vector3(float.MaxValue);
        var accMax = new Vector3(float.MinValue);
        var accCount = 0;
        for (var b = 0; b < Bins - 1; b++)
        {
            accCount += binCount[b];
            if (binCount[b] > 0)
            {
                accMin = Vector3.Min(accMin, binMin[b]);
                accMax = Vector3.Max(accMax, binMax[b]);
            }

            leftCost[b] = accCount == 0 ? 0f : accCount * Area(accMin, accMax);
        }

        var bestCost = float.MaxValue;
        var bestSplit = -1;
        accMin = new Vector3(float.MaxValue);
        accMax = new Vector3(float.MinValue);
        accCount = 0;
        for (var b = Bins - 1; b > 0; b--)
        {
            accCount += binCount[b];
            if (binCount[b] > 0)
            {
                accMin = Vector3.Min(accMin, binMin[b]);
                accMax = Vector3.Max(accMax, binMax[b]);
            }

            var cost = leftCost[b - 1] + (accCount == 0 ? 0f : accCount * Area(accMin, accMax));
            if (cost < bestCost && accCount > 0 && accCount < count)
            {
                bestCost = cost;
                bestSplit = b;
            }
        }

        int mid;
        if (bestSplit < 0)
        {
            mid = (start + end) / 2;
            Array.Sort(_order, start, count, Comparer<int>.Create((a, b) => centroids[a][axis].CompareTo(centroids[b][axis])));
        }
        else
        {
            var i = start;
            var j = end - 1;
            while (i <= j)
            {
                var b = Math.Min(Bins - 1, (int)((centroids[_order[i]][axis] - centroidMin[axis]) * scale));
                if (b < bestSplit)
                {
                    i++;
                }
                else
                {
                    (_order[i], _order[j]) = (_order[j], _order[i]);
                    j--;
                }
            }

            mid = i;
            if (mid == start || mid == end)
            {
                mid = (start + end) / 2;
            }
        }

        Build(start, mid, ref next, centroids, mins, maxs);
        var right = Build(mid, end, ref next, centroids, mins, maxs);
        _nodes[index] = new Node { Min = boundsMin, Max = boundsMax, First = right, Count = 0, Axis = axis };
        return index;
    }

    private static float Area(Vector3 min, Vector3 max)
    {
        var d = Vector3.Max(max - min, Vector3.Zero);
        return (d.X * d.Y) + (d.Y * d.Z) + (d.Z * d.X);
    }

    private struct Node
    {
        public Vector3 Min;
        public int First;    // leaf: first triangle in Order; inner: right child
        public Vector3 Max;
        public int Count;    // > 0 for leaves
        public int Axis;
    }
}

/// <summary>Receives the triangles a ray may hit during <see cref="CpuBvh.Traverse"/>.</summary>
internal interface ITriangleVisitor
{
    /// <summary>Tests one triangle; returns the (possibly reduced) far limit, or a negative value to stop traversal.</summary>
    float Visit(int triangle, float tMax);
}
