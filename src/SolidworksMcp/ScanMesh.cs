namespace SolidworksMcp;

internal readonly record struct ScanPoint(double X, double Y, double Z)
{
    public static ScanPoint operator +(ScanPoint a, ScanPoint b) => new(a.X+b.X, a.Y+b.Y, a.Z+b.Z);
    public static ScanPoint operator -(ScanPoint a, ScanPoint b) => new(a.X-b.X, a.Y-b.Y, a.Z-b.Z);
    public static ScanPoint operator *(ScanPoint a, double k) => new(a.X*k, a.Y*k, a.Z*k);
    public static ScanPoint operator /(ScanPoint a, double k) => a*(1/k);
    public double Dot(ScanPoint b) => X*b.X + Y*b.Y + Z*b.Z;
    public ScanPoint Cross(ScanPoint b) => new(Y*b.Z-Z*b.Y, Z*b.X-X*b.Z, X*b.Y-Y*b.X);
    public double Norm() => Math.Sqrt(Dot(this));
    public ScanPoint Unit()
    {
        var n = Norm();
        if (n < 1e-14 || !double.IsFinite(n)) throw new ArgumentException("方向不确定或输入几何退化。");
        return this/n;
    }
    public ScanPoint Perpendicular() =>
        (Math.Abs(X) < .8 ? new ScanPoint(1,0,0) : new ScanPoint(0,1,0)).Cross(this).Unit();
    public double[] Values() => [X,Y,Z];
    public static ScanPoint At(double[] a, int i = 0) => new(a[i], a[i+1], a[i+2]);
    public bool IsValid() => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
}

internal sealed record ScanSummary(int Vertices, int Facets, int Edges, int BoundaryEdges, int NonManifoldEdges,
    int InconsistentEdges, int UnusedVertices, int DegenerateFacets, bool ClosedOriented, double AreaMm2,
    double? EnclosedVolumeMm3, double[] BoxMm);

internal sealed record ScanMesh(ScanPoint[] Points, int[] Indices)
{
    // Limits apply equally to native arrays and files. Additional allocations include
    // the topology map, all three components of each vertex and one copy in the SW process.
    public const int VertexLimit = 1_500_000, FacetLimit = 1_000_000;
    public int FacetCount => Indices.Length/3;
    public static void Size(int vertices, int facets)
    {
        if (vertices is < 3 or > VertexLimit || facets is < 1 or > FacetLimit)
            throw new ArgumentException($"网格须有 3..{VertexLimit} 个顶点和 1..{FacetLimit} 个三角面。");
    }

    public ScanSummary Inspect()
    {
        Size(Points.Length, FacetCount);
        if (Indices.Length % 3 != 0 || Points.Any(p => !p.IsValid()) ||
            Indices.Any(i => i < 0 || i >= Points.Length)) throw new InvalidDataException("三角网格的坐标或索引无效。");
        var edges = new Dictionary<(int, int), (int Uses, int Orientation)>();
        var used = new bool[Points.Length];
        void Edge(int a, int b)
        {
            used[a] = true;
            var key = a < b ? (a,b) : (b,a);
            edges.TryGetValue(key, out var data);
            edges[key] = (data.Uses+1, data.Orientation+(a<b ? 1 : -1));
        }
        int degenerate = 0;
        double area = 0, volume = 0;
        var origin = Points[0];
        for (int i = 0; i < Indices.Length; i += 3)
        {
            int u = Indices[i], v = Indices[i+1], w = Indices[i+2];
            var a = Points[u];
            var normal = (Points[v]-a).Cross(Points[w]-a);
            double value = normal.Norm()/2;
            if (value <= 1e-14) degenerate++;
            Edge(u,v); Edge(v,w); Edge(w,u);
            area += value;
            volume += (a-origin).Dot(normal)/6;
        }
        if (!double.IsFinite(area) || !double.IsFinite(volume)) throw new InvalidDataException("网格范围过大。");
        int boundary = 0, nonManifold = 0, inconsistent = 0;
        foreach (var e in edges.Values)
        {
            if (e.Uses == 1) ++boundary;
            else if (e.Uses > 2) ++nonManifold;
            else if (e.Orientation != 0) ++inconsistent;
        }
        bool closed = boundary+nonManifold+inconsistent+degenerate == 0;
        return new(Points.Length, FacetCount, edges.Count, boundary, nonManifold, inconsistent,
            used.Count(x => !x), degenerate, closed, area, closed ? Math.Abs(volume) : null,
            [Points.Min(p => p.X), Points.Min(p => p.Y), Points.Min(p => p.Z),
             Points.Max(p => p.X), Points.Max(p => p.Y), Points.Max(p => p.Z)]);
    }

    // A single IReveng.OpenFile call can keep only one of several disconnected shells.
    // Number regions deterministically by their first triangle. Never weld distinct indices.
    public int[][] Regions()
    {
        var parents = Enumerable.Repeat(-1, Points.Length).ToArray();
        int Find(int i)
        {
            if (parents[i] < 0) parents[i] = i;
            while (parents[i] != i)
            {
                parents[i] = parents[parents[i]];
                i = parents[i];
            }
            return i;
        }
        for (int i = 0; i < Indices.Length; i += 3)
        {
            int first = Find(Indices[i]);
            parents[Find(Indices[i+1])] = first;
            parents[Find(Indices[i+2])] = first;
        }
        var groups = new Dictionary<int,List<int>>();
        for (int i = 0; i < FacetCount; i++)
        {
            int root = Find(Indices[i*3]);
            if (!groups.TryGetValue(root, out var ids))
            {
                if (groups.Count >= 4096) throw new InvalidDataException("网格连通区域超过 4096。");
                groups.Add(root, ids = []);
            }
            ids.Add(i);
        }
        return groups.Values.Select(g => g.ToArray()).ToArray();
    }

    public ScanMesh Region(int[] facets)
    {
        var map = new Dictionary<int,int>();
        var verts = new List<ScanPoint>();
        int[] indices = new int[3*facets.Length];
        for (int i = 0; i < facets.Length; i++) for (int j = 0; j < 3; j++)
        {
            var id = Indices[facets[i]*3+j];
            if (map.TryAdd(id,verts.Count)) verts.Add(Points[id]);
            indices[i*3+j] = map[id];
        }
        return new(verts.ToArray(),indices);
    }

    public ScanMesh Subset(int[]? facetIndices)
    {
        if (facetIndices == null) return this;
        if (facetIndices.Length is 0 or > 100000 || facetIndices.Distinct().Count() != facetIndices.Length ||
            facetIndices.Any(i => i < 0 || i >= FacetCount))
            throw new ArgumentException("facetIndices 需要 1..100000 个不重复的三角面索引，从 0 开始。");
        return Region(facetIndices);
    }
}
