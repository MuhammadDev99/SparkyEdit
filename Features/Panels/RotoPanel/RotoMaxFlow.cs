namespace SparkyEdit.RotoPanel;

using System;
using System.Collections.Generic;

/// <summary>
/// Boykov-Kolmogorov max-flow / min-cut for grid style graphs (flat arrays, no pointers).
/// Terminal capacities are stored as one signed residual per node: &gt; 0 = linked to the source, &lt; 0 = linked to the sink.
/// After <see cref="Solve"/>, <see cref="InSource"/> tells which side of the minimum cut a node ended on.
/// </summary>
internal sealed class RotoMaxFlow
{
    private const int Terminal = -1, Orphan = -2, Free = -3;
    private const float Eps = 1e-6f;

    private int _n;
    private int[] _first = [], _parent = [], _ts = [], _dist = [];
    private byte[] _tree = [], _inQ = [];     // tree: 0 = source side, 1 = sink side
    private float[] _tr = [];
    private int[] _aHead = [], _aNext = [];   // arcs: the sister of arc a is a ^ 1
    private float[] _aCap = [];
    private int _aCount;
    private int[] _queue = [];
    private int _qHead, _qTail, _qCount;
    private readonly List<int> _orphans = [];
    private int _time;

    public void Init(int nodes, int arcsReserve)
    {
        _n = nodes;
        _first = new int[nodes];
        Array.Fill(_first, -1);
        _parent = new int[nodes];
        Array.Fill(_parent, Free);
        _ts = new int[nodes];
        _dist = new int[nodes];
        _tree = new byte[nodes];
        _inQ = new byte[nodes];
        _tr = new float[nodes];
        arcsReserve = Math.Max(arcsReserve, 2);
        _aHead = new int[arcsReserve];
        _aNext = new int[arcsReserve];
        _aCap = new float[arcsReserve];
        _aCount = 0;
    }

    public void AddTerminal(int i, float srcCap, float sinkCap) => _tr[i] += srcCap - sinkCap;

    public void AddEdge(int i, int j, float cap, float rcap)
    {
        if (_aCount + 2 > _aHead.Length)
        {
            int len = _aHead.Length * 2;
            Array.Resize(ref _aHead, len);
            Array.Resize(ref _aNext, len);
            Array.Resize(ref _aCap, len);
        }
        int a = _aCount;
        _aHead[a] = j; _aNext[a] = _first[i]; _aCap[a] = cap; _first[i] = a;
        _aHead[a + 1] = i; _aNext[a + 1] = _first[j]; _aCap[a + 1] = rcap; _first[j] = a + 1;
        _aCount += 2;
    }

    public bool InSource(int i) => _parent[i] != Free && _tree[i] == 0;

    private void Push(int p)
    {
        if (_inQ[p] != 0) return;
        _inQ[p] = 1;
        _queue[_qTail] = p;
        _qTail++;
        if (_qTail == _n) _qTail = 0;
        _qCount++;
    }

    private void Pop()
    {
        int p = _queue[_qHead];
        _qHead++;
        if (_qHead == _n) _qHead = 0;
        _qCount--;
        _inQ[p] = 0;
    }

    /// <summary>Grows both search trees; returns the arc joining a source-tree node to a sink-tree node, or -1.</summary>
    private int Grow()
    {
        while (_qCount > 0)
        {
            int p = _queue[_qHead];
            if (_parent[p] == Free) { Pop(); continue; }
            if (_tree[p] == 0)
            {
                for (int a = _first[p]; a != -1; a = _aNext[a])
                {
                    if (_aCap[a] <= Eps) continue;
                    int q = _aHead[a];
                    if (_parent[q] == Free) { _tree[q] = 0; _parent[q] = a ^ 1; _ts[q] = _ts[p]; _dist[q] = _dist[p] + 1; Push(q); }
                    else if (_tree[q] == 1) return a;
                    else if (_ts[q] <= _ts[p] && _dist[q] > _dist[p]) { _parent[q] = a ^ 1; _ts[q] = _ts[p]; _dist[q] = _dist[p] + 1; }
                }
            }
            else
            {
                for (int a = _first[p]; a != -1; a = _aNext[a])
                {
                    if (_aCap[a ^ 1] <= Eps) continue;
                    int q = _aHead[a];
                    if (_parent[q] == Free) { _tree[q] = 1; _parent[q] = a ^ 1; _ts[q] = _ts[p]; _dist[q] = _dist[p] + 1; Push(q); }
                    else if (_tree[q] == 0) return a ^ 1;
                    else if (_ts[q] <= _ts[p] && _dist[q] > _dist[p]) { _parent[q] = a ^ 1; _ts[q] = _ts[p]; _dist[q] = _dist[p] + 1; }
                }
            }
            Pop();
        }
        return -1;
    }

    private double Augment(int a)
    {
        int s0 = _aHead[a ^ 1], t0 = _aHead[a];
        float b = _aCap[a];
        for (int x = s0; ;)
        {
            int pa = _parent[x];
            if (pa == Terminal) { b = Math.Min(b, _tr[x]); break; }
            b = Math.Min(b, _aCap[pa ^ 1]);
            x = _aHead[pa];
        }
        for (int x = t0; ;)
        {
            int pa = _parent[x];
            if (pa == Terminal) { b = Math.Min(b, -_tr[x]); break; }
            b = Math.Min(b, _aCap[pa]);
            x = _aHead[pa];
        }
        _aCap[a] -= b;
        _aCap[a ^ 1] += b;
        for (int x = s0; ;)
        {
            int pa = _parent[x];
            if (pa == Terminal)
            {
                _tr[x] -= b;
                if (_tr[x] <= Eps) { _parent[x] = Orphan; _orphans.Add(x); }
                break;
            }
            _aCap[pa ^ 1] -= b;
            _aCap[pa] += b;
            if (_aCap[pa ^ 1] <= Eps) { _parent[x] = Orphan; _orphans.Add(x); }
            x = _aHead[pa];
        }
        for (int x = t0; ;)
        {
            int pa = _parent[x];
            if (pa == Terminal)
            {
                _tr[x] += b;
                if (_tr[x] >= -Eps) { _parent[x] = Orphan; _orphans.Add(x); }
                break;
            }
            _aCap[pa] -= b;
            _aCap[pa ^ 1] += b;
            if (_aCap[pa] <= Eps) { _parent[x] = Orphan; _orphans.Add(x); }
            x = _aHead[pa];
        }
        return b;
    }

    private void Adopt()
    {
        int oi = 0;
        while (oi < _orphans.Count)
        {
            int p = _orphans[oi++];
            int bestArc = -1, bestD = 0x3fffffff;
            for (int a = _first[p]; a != -1; a = _aNext[a])
            {
                int q = _aHead[a];
                if (_parent[q] == Free || _parent[q] == Orphan || _tree[q] != _tree[p]) continue;
                bool res = _tree[p] == 0 ? _aCap[a ^ 1] > Eps : _aCap[a] > Eps;
                if (!res) continue;

                // is q rooted in a terminal? (walk up, using the time stamps as a cache)
                int d = 0, j = q;
                bool ok = true;
                for (; ; )
                {
                    if (_ts[j] == _time) { d += _dist[j]; break; }
                    int pa = _parent[j];
                    d++;
                    if (pa == Terminal) { _ts[j] = _time; _dist[j] = 1; break; }
                    if (pa == Orphan || pa == Free) { ok = false; break; }
                    j = _aHead[pa];
                }
                if (!ok) continue;
                if (d < bestD) { bestD = d; bestArc = a; }
                for (j = q; _ts[j] != _time; j = _aHead[_parent[j]])
                {
                    _ts[j] = _time;
                    _dist[j] = d--;
                }
            }

            if (bestArc != -1)
            {
                _parent[p] = bestArc;
                _ts[p] = _time;
                _dist[p] = bestD + 1;
            }
            else
            {
                for (int a = _first[p]; a != -1; a = _aNext[a])
                {
                    int q = _aHead[a];
                    if (_parent[q] == Free || _tree[q] != _tree[p]) continue;
                    bool res = _tree[p] == 0 ? _aCap[a ^ 1] > Eps : _aCap[a] > Eps;
                    if (res) Push(q);
                    int pq = _parent[q];
                    if (pq >= 0 && _aHead[pq] == p) { _parent[q] = Orphan; _orphans.Add(q); }
                }
                _parent[p] = Free;
            }
        }
        _orphans.Clear();
    }

    /// <summary>Runs the algorithm to completion and returns the max-flow value.</summary>
    public double Solve()
    {
        _queue = new int[Math.Max(_n, 1)];
        _qHead = _qTail = _qCount = 0;
        _time = 0;
        _orphans.Clear();
        for (int i = 0; i < _n; i++)
        {
            _ts[i] = 0;
            _dist[i] = 1;
            _inQ[i] = 0;
            if (_tr[i] > Eps) { _parent[i] = Terminal; _tree[i] = 0; Push(i); }
            else if (_tr[i] < -Eps) { _parent[i] = Terminal; _tree[i] = 1; Push(i); }
            else _parent[i] = Free;
        }

        double flow = 0;
        for (; ; )
        {
            int a = Grow();
            if (a < 0) break;
            _time++;
            flow += Augment(a);
            Adopt();
        }
        return flow;
    }
}
