namespace PreviewClone.Vision.Segmentation;

/// <summary>
/// Boykov–Kolmogorov max-flow / min-cut ("An Experimental Comparison of Min-Cut/Max-Flow Algorithms for Energy
/// Minimization in Vision", PAMI 2004) with the timestamp/distance heuristics of Kolmogorov's reference implementation.
/// Integer capacities (exact, always terminates); arcs in compressed adjacency arrays built once per solve.
/// </summary>
internal sealed class BoykovKolmogorovMaxFlow
{
    private const int None = -1;      // free node (no tree)
    private const int Terminal = -2;  // parent is the source or sink terminal
    private const int Orphan = -3;    // lost its parent during augmentation
    private const int InfiniteDistance = int.MaxValue;

    private readonly int _nodeCount;
    private readonly long[] _terminal; // net terminal residual: > 0 to source, < 0 to sink
    private readonly List<(int From, int To, int Cap, int RevCap)> _edges = [];

    private int[] _first = [];
    private int[] _head = [];
    private int[] _sister = [];
    private int[] _cap = [];

    private int[] _parent = [];
    private bool[] _isSink = [];
    private int[] _timestamp = [];
    private int[] _distance = [];
    private bool[] _active = [];
    private long _flow;
    private bool _solved;

    /// <summary>Creates a graph with <paramref name="nodeCount"/> nodes and no arcs.</summary>
    /// <param name="nodeCount">The node count.</param>
    public BoykovKolmogorovMaxFlow(int nodeCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(nodeCount);
        _nodeCount = nodeCount;
        _terminal = new long[nodeCount];
    }

    /// <summary>Gets the number of nodes.</summary>
    public int NodeCount => _nodeCount;

    /// <summary>Adds terminal capacities (accumulating); only their difference matters for the cut.</summary>
    /// <param name="node">The node.</param>
    /// <param name="sourceCapacity">Capacity of the source → node arc.</param>
    /// <param name="sinkCapacity">Capacity of the node → sink arc.</param>
    public void AddTerminalWeights(int node, int sourceCapacity, int sinkCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceCapacity);
        ArgumentOutOfRangeException.ThrowIfNegative(sinkCapacity);
        var delta = _terminal[node];
        if (delta > 0)
        {
            sourceCapacity = checked(sourceCapacity + (int)delta);
        }
        else
        {
            sinkCapacity = checked(sinkCapacity - (int)delta);
        }

        _flow += Math.Min(sourceCapacity, sinkCapacity);
        _terminal[node] = (long)sourceCapacity - sinkCapacity;
        _solved = false;
    }

    /// <summary>Adds an arc pair between two nodes.</summary>
    /// <param name="from">The tail node.</param>
    /// <param name="to">The head node.</param>
    /// <param name="capacity">Capacity from → to.</param>
    /// <param name="reverseCapacity">Capacity to → from.</param>
    public void AddEdge(int from, int to, int capacity, int reverseCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentOutOfRangeException.ThrowIfNegative(reverseCapacity);
        if ((uint)from >= (uint)_nodeCount || (uint)to >= (uint)_nodeCount || from == to)
        {
            throw new ArgumentOutOfRangeException(nameof(to), "Both nodes must exist and differ.");
        }

        _edges.Add((from, to, capacity, reverseCapacity));
        _solved = false;
    }

    /// <summary>Computes the maximum flow (the minimum cut value).</summary>
    /// <param name="ct">Cancellation token (checked periodically).</param>
    /// <returns>The flow value.</returns>
    public long Solve(CancellationToken ct = default)
    {
        BuildArcs();
        InitializeTrees(out var activeQueue);
        var orphans = new LinkedList<int>();
        var time = 0;
        var current = None;
        var iterations = 0;
        var flow = _flow;

        while (true)
        {
            if ((++iterations & 0xFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var i = current;
            if (i != None && _parent[i] == None)
            {
                i = None;
            }

            if (i == None)
            {
                i = NextActive(activeQueue);
                if (i == None)
                {
                    break;
                }
            }

            // Growth stage.
            var meeting = None;
            if (!_isSink[i])
            {
                for (var a = _first[i]; a < _first[i + 1]; a++)
                {
                    if (_cap[a] == 0)
                    {
                        continue;
                    }

                    var j = _head[a];
                    if (_parent[j] == None)
                    {
                        _isSink[j] = false;
                        _parent[j] = _sister[a];
                        _timestamp[j] = _timestamp[i];
                        _distance[j] = _distance[i] + 1;
                        SetActive(activeQueue, j);
                    }
                    else if (_isSink[j])
                    {
                        meeting = a;
                        break;
                    }
                    else if (_timestamp[j] <= _timestamp[i] && _distance[j] > _distance[i])
                    {
                        _parent[j] = _sister[a];
                        _timestamp[j] = _timestamp[i];
                        _distance[j] = _distance[i] + 1;
                    }
                }
            }
            else
            {
                for (var a = _first[i]; a < _first[i + 1]; a++)
                {
                    if (_cap[_sister[a]] == 0)
                    {
                        continue;
                    }

                    var j = _head[a];
                    if (_parent[j] == None)
                    {
                        _isSink[j] = true;
                        _parent[j] = _sister[a];
                        _timestamp[j] = _timestamp[i];
                        _distance[j] = _distance[i] + 1;
                        SetActive(activeQueue, j);
                    }
                    else if (!_isSink[j])
                    {
                        meeting = _sister[a];
                        break;
                    }
                    else if (_timestamp[j] <= _timestamp[i] && _distance[j] > _distance[i])
                    {
                        _parent[j] = _sister[a];
                        _timestamp[j] = _timestamp[i];
                        _distance[j] = _distance[i] + 1;
                    }
                }
            }

            time++;
            if (meeting == None)
            {
                current = None;
                continue;
            }

            // Keep i as the current node: it may still have unexplored residual arcs.
            current = i;
            flow += Augment(meeting, orphans);

            // Adoption stage.
            while (orphans.First is { } node)
            {
                orphans.RemoveFirst();
                var o = node.Value;
                if (_isSink[o])
                {
                    ProcessSinkOrphan(o, time, orphans, activeQueue);
                }
                else
                {
                    ProcessSourceOrphan(o, time, orphans, activeQueue);
                }
            }
        }

        _solved = true;
        return flow;
    }

    /// <summary>Returns whether a node is on the source side of the minimum cut (free nodes count as sink side).</summary>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> for the source segment.</returns>
    public bool IsSourceSide(int node)
    {
        if (!_solved)
        {
            throw new InvalidOperationException("Call Solve first.");
        }

        return _parent[node] != None && !_isSink[node];
    }

    private void BuildArcs()
    {
        var degree = new int[_nodeCount + 1];
        foreach (var (from, to, _, _) in _edges)
        {
            degree[from]++;
            degree[to]++;
        }

        _first = new int[_nodeCount + 1];
        for (var n = 0; n < _nodeCount; n++)
        {
            _first[n + 1] = _first[n] + degree[n];
        }

        var arcCount = _first[_nodeCount];
        _head = new int[arcCount];
        _sister = new int[arcCount];
        _cap = new int[arcCount];
        var fill = (int[])_first.Clone();
        foreach (var (from, to, cap, rev) in _edges)
        {
            var a = fill[from]++;
            var b = fill[to]++;
            _head[a] = to;
            _cap[a] = cap;
            _sister[a] = b;
            _head[b] = from;
            _cap[b] = rev;
            _sister[b] = a;
        }
    }

    private void InitializeTrees(out Queue<int> activeQueue)
    {
        _parent = new int[_nodeCount];
        _isSink = new bool[_nodeCount];
        _timestamp = new int[_nodeCount];
        _distance = new int[_nodeCount];
        _active = new bool[_nodeCount];
        activeQueue = new Queue<int>();
        for (var n = 0; n < _nodeCount; n++)
        {
            if (_terminal[n] != 0)
            {
                _isSink[n] = _terminal[n] < 0;
                _parent[n] = Terminal;
                _distance[n] = 1;
                SetActive(activeQueue, n);
            }
            else
            {
                _parent[n] = None;
            }
        }
    }

    private void SetActive(Queue<int> queue, int node)
    {
        if (!_active[node])
        {
            _active[node] = true;
            queue.Enqueue(node);
        }
    }

    private int NextActive(Queue<int> queue)
    {
        while (queue.Count > 0)
        {
            var n = queue.Dequeue();
            _active[n] = false;
            if (_parent[n] != None)
            {
                return n;
            }
        }

        return None;
    }

    private long Augment(int middle, LinkedList<int> orphans)
    {
        // Bottleneck along source tree (towards source), the middle arc, and sink tree (towards sink).
        long bottleneck = _cap[middle];
        int i, a;
        for (i = _head[_sister[middle]]; ; i = _head[a])
        {
            a = _parent[i];
            if (a == Terminal)
            {
                break;
            }

            bottleneck = Math.Min(bottleneck, _cap[_sister[a]]);
        }

        bottleneck = Math.Min(bottleneck, _terminal[i]);
        for (i = _head[middle]; ; i = _head[a])
        {
            a = _parent[i];
            if (a == Terminal)
            {
                break;
            }

            bottleneck = Math.Min(bottleneck, _cap[a]);
        }

        bottleneck = Math.Min(bottleneck, -_terminal[i]);
        var b = (int)bottleneck;

        _cap[_sister[middle]] += b;
        _cap[middle] -= b;
        for (i = _head[_sister[middle]]; ; i = _head[a])
        {
            a = _parent[i];
            if (a == Terminal)
            {
                break;
            }

            _cap[a] += b;
            _cap[_sister[a]] -= b;
            if (_cap[_sister[a]] == 0)
            {
                _parent[i] = Orphan;
                orphans.AddFirst(i);
            }
        }

        _terminal[i] -= b;
        if (_terminal[i] == 0)
        {
            _parent[i] = Orphan;
            orphans.AddFirst(i);
        }

        for (i = _head[middle]; ; i = _head[a])
        {
            a = _parent[i];
            if (a == Terminal)
            {
                break;
            }

            _cap[_sister[a]] += b;
            _cap[a] -= b;
            if (_cap[a] == 0)
            {
                _parent[i] = Orphan;
                orphans.AddFirst(i);
            }
        }

        _terminal[i] += b;
        if (_terminal[i] == 0)
        {
            _parent[i] = Orphan;
            orphans.AddFirst(i);
        }

        return b;
    }

    private void ProcessSourceOrphan(int i, int time, LinkedList<int> orphans, Queue<int> activeQueue)
        => ProcessOrphan(i, time, orphans, activeQueue, sinkTree: false);

    private void ProcessSinkOrphan(int i, int time, LinkedList<int> orphans, Queue<int> activeQueue)
        => ProcessOrphan(i, time, orphans, activeQueue, sinkTree: true);

    private void ProcessOrphan(int i, int time, LinkedList<int> orphans, Queue<int> activeQueue, bool sinkTree)
    {
        var bestArc = None;
        var bestDistance = InfiniteDistance;
        for (var a0 = _first[i]; a0 < _first[i + 1]; a0++)
        {
            // Source tree: a valid parent j has residual j → i (the sister arc). Sink tree: residual i → j.
            var residual = sinkTree ? _cap[a0] : _cap[_sister[a0]];
            if (residual == 0)
            {
                continue;
            }

            var j = _head[a0];
            if (_isSink[j] != sinkTree || _parent[j] == None)
            {
                continue;
            }

            // Trace j to its root.
            var d = 0;
            var k = j;
            while (true)
            {
                if (_timestamp[k] == time)
                {
                    d += _distance[k];
                    break;
                }

                var pa = _parent[k];
                d++;
                if (pa == Terminal)
                {
                    _timestamp[k] = time;
                    _distance[k] = 1;
                    break;
                }

                if (pa == Orphan)
                {
                    d = InfiniteDistance;
                    break;
                }

                k = _head[pa];
            }

            if (d == InfiniteDistance)
            {
                continue;
            }

            if (d < bestDistance)
            {
                bestArc = a0;
                bestDistance = d;
            }

            for (k = j; _timestamp[k] != time; k = _head[_parent[k]])
            {
                _timestamp[k] = time;
                _distance[k] = d--;
            }
        }

        if (bestArc != None)
        {
            _parent[i] = bestArc;
            _timestamp[i] = time;
            _distance[i] = bestDistance + 1;
            return;
        }

        // No parent: i becomes free; its children become orphans and neighbours that could re-grow become active.
        _parent[i] = None;
        for (var a0 = _first[i]; a0 < _first[i + 1]; a0++)
        {
            var j = _head[a0];
            var pa = _parent[j];
            if (_isSink[j] != sinkTree || pa == None)
            {
                continue;
            }

            var residual = sinkTree ? _cap[a0] : _cap[_sister[a0]];
            if (residual != 0)
            {
                SetActive(activeQueue, j);
            }

            if (pa != Terminal && pa != Orphan && _head[pa] == i)
            {
                _parent[j] = Orphan;
                orphans.AddLast(j);
            }
        }
    }
}
