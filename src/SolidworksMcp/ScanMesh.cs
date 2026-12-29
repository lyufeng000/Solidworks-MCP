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
    double? EnclosedVolumeMm3, double[] BoxMm, string? VolumeDiagnostic = null);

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
        var edges = new Dictionary<(int, int), (int Uses, int Orientation, int Face)>();
        int[] parents = Enumerable.Range(0, FacetCount).ToArray();
        int Root(int index)
        {
            while (index != parents[index])
            {
                parents[index] = parents[parents[index]];
                index = parents[index];
            }
            return index;
        }
        var used = new bool[Points.Length];
        void Edge(int a, int b, int face)
        {
            used[a] = true;
            var key = a < b ? (a,b) : (b,a);
            edges.TryGetValue(key, out var data);
            if (data.Uses == 1) parents[Root(face)] = Root(data.Face);
            edges[key] = (data.Uses+1, data.Orientation+(a<b ? 1 : -1), face);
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
            Edge(u,v,i/3); Edge(v,w,i/3); Edge(w,u,i/3);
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
        double? enclosed = null;
        string? diagnostic = closed ? null : "open_or_invalid_mesh";
        if (closed)
        {
            var shells = Enumerable.Range(0, FacetCount).GroupBy(Root).Take(4097).Select(g => g.ToArray()).ToArray();
            enclosed = shells.Length == 1 ? Math.Abs(volume) : ShellVolume(shells);
            if (enclosed is null or <= 0 || !double.IsFinite(enclosed.Value))
            {
                enclosed = null;
                diagnostic = "intersecting_touching_or_indeterminate_shells";
            }
        }
        return new(Points.Length, FacetCount, edges.Count, boundary, nonManifold, inconsistent,
            used.Count(x => !x), degenerate, closed, area, enclosed,
            [Points.Min(p => p.X), Points.Min(p => p.Y), Points.Min(p => p.Z),
             Points.Max(p => p.X), Points.Max(p => p.Y), Points.Max(p => p.Z)], diagnostic);
    }

    // Edge-connected shells can have opposite windings. Test contact before applying cavity parity.
    double? ShellVolume(int[][] shells)
    {
        if (shells.Length > 4096) return null;
        ScanPoint P(int face, int i) => Points[Indices[face * 3 + i]];
        const double eps = 1e-9;
        var boxes = new (ScanPoint Min, ScanPoint Max)[shells.Length];
        var volumes = new double[shells.Length];
        var depth = new int[shells.Length];
        for (int k = 0; k < shells.Length; k++)
        {
            var origin = P(shells[k][0], 0);
            var lo = origin;
            var hi = origin;
            foreach (int f in shells[k])
            {
                var a = P(f,0);
                volumes[k] += (a-origin).Dot((P(f,1)-a).Cross(P(f,2)-a))/6;
                for (int i = 0; i < 3; i++)
                {
                    var p = P(f,i);
                    lo = new(Math.Min(lo.X,p.X),Math.Min(lo.Y,p.Y),Math.Min(lo.Z,p.Z));
                    hi = new(Math.Max(hi.X,p.X),Math.Max(hi.Y,p.Y),Math.Max(hi.Z,p.Z));
                }
            }
            boxes[k] = (lo,hi);
            if (volumes[k] == 0 || !double.IsFinite(volumes[k])) return null;
        }

        bool Separate(int f, int g)
        {
            var origin = P(f,0);
            var a = P(f,1)-origin; var b = P(f,2)-origin;
            var c = P(g,0)-origin; var d = P(g,1)-origin; var e = P(g,2)-origin;
            bool Gap(ScanPoint axis)
            {
                double len = axis.Norm();
                if (len < 1e-18 || !double.IsFinite(len)) return false;
                double u = axis.Dot(a), v = axis.Dot(b);
                double x = axis.Dot(c), y = axis.Dot(d), z = axis.Dot(e);
                return Math.Max(0, Math.Max(u,v)) + eps*len < Math.Min(x,Math.Min(y,z)) ||
                    Math.Max(x,Math.Max(y,z)) + eps*len < Math.Min(0,Math.Min(u,v));
            }
            var n = a.Cross(b); var m = (d-c).Cross(e-c);
            if (Gap(n) || Gap(m)) return true;
            // The in-plane normals also distinguish disjoint coplanar triangles.
            ScanPoint[] first = [a, b, b-a], second = [d-c,e-c,e-d];
            foreach (var edge in first)
            {
                if (Gap(edge.Cross(n))) return true;
                foreach (var other in second) if (Gap(edge.Cross(other))) return true;
            }
            foreach (var edge in second) if (Gap(edge.Cross(m))) return true;
            return false;
        }
        // Solid angle is insensitive to ray/edge ties. Reject non-integral winding numbers.
        int Inside(ScanPoint p, int[] shell)
        {
            double sum = 0;
            foreach (int f in shell)
            {
                var a = P(f,0)-p; var b = P(f,1)-p; var c = P(f,2)-p;
                double x = a.Norm(), y = b.Norm(), z = c.Norm();
                if (Math.Min(x,Math.Min(y,z)) <= eps) return -1;
                sum += 2 * Math.Atan2(a.Dot(b.Cross(c)), x*y*z + a.Dot(b)*z + b.Dot(c)*x + c.Dot(a)*y);
            }
            double w = Math.Abs(sum)/(4*Math.PI);
            return w < 1e-6 ? 0 : Math.Abs(w-1) < 1e-6 ? 1 : -1;
        }
        long budget = 2_000_000;
        for (int i = 0; i < shells.Length; i++)
        for (int j = 0; j < i; j++)
        {
            var (a,b) = boxes[i]; var (c,d) = boxes[j];
            if (b.X+eps < c.X || d.X+eps < a.X || b.Y+eps < c.Y || d.Y+eps < a.Y || b.Z+eps < c.Z || d.Z+eps < a.Z) continue;
            budget -= (long)shells[i].Length * shells[j].Length;
            if (budget < 0) return null;
            foreach (var f in shells[i])
            foreach (var g in shells[j])
                if (!Separate(f,g)) return null;
            int x = Inside(P(shells[i][0],0),shells[j]), y = Inside(P(shells[j][0],0),shells[i]);
            if (x < 0 || y < 0 || x + y > 1) return null;
            depth[i] += x;
            depth[j] += y;
        }
        return volumes.Select((v,i) => (depth[i]%2 == 0 ? 1 : -1)*Math.Abs(v)).Sum();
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
