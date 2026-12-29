namespace SolidworksMcp;

// One bicubic Bezier patch is a clamped, single-span tensor product B-spline.
// Fit height only. The two in-plane coordinates stay affine, so a successful
// fit cannot fold back on itself or grow an arbitrary skirt around the scan.
internal sealed partial record ScanPatch(ScanPoint[] ControlsMm, double[] Normal, double WidthMm, double HeightMm,
    double RmsVertexErrorMm, double MaxVertexErrorMm, double MeshErrorBoundMm)
{
    public double[] UBreaks { get; init; } = [0,1];
    public double[] VBreaks { get; init; } = [0,1];
    public int PatchCount => (UBreaks.Length-1)*(VBreaks.Length-1);
    public int UCount => 3*(UBreaks.Length-1)+1;
    public int VCount => 3*(VBreaks.Length-1)+1;
    internal static double[] Knots(double[] breaks) =>
        [0,..breaks.SelectMany(b => Enumerable.Repeat(b,3)),1];
    internal const int MaxFacets = 100_000;
    const int Count = 16;

    static void Basis(double u, double v, Span<double> row)
    {
        static void Cubic(double t, Span<double> b)
        {
            double s = 1 - t;
            b[0] = s*s*s;
            b[1] = 3*t*s*s;
            b[2] = 3*t*t*s;
            b[3] = t*t*t;
        }
        Span<double> a = stackalloc double[4], b = stackalloc double[4];
        Cubic(u, a);
        Cubic(v, b);
        for (int j = 0; j < 4; j++)
            for (int i = 0; i < 4; i++) row[j*4+i] = a[i]*b[j];
    }

    internal static ScanPatch Fit(ScanMesh mesh, ScanSummary summary, double[]? axis, double? toleranceMm = null)
    {
        var p = mesh.Points;
        var t = mesh.Indices;
        if (mesh.FacetCount > MaxFacets || p.Length < Count || summary.BoundaryEdges < 4 ||
            summary.DegenerateFacets != 0 || summary.UnusedVertices != 0 || summary.NonManifoldEdges != 0 ||
            summary.InconsistentEdges != 0 || p.Length - summary.Edges + mesh.FacetCount != 1 ||
            mesh.Regions().Length != 1)
            throw new ArgumentException("surface 需要单个无孔、定向一致的开口网格，至少 16 个顶点，最多 100000 个三角面。");

        // Interior edges cancel. A single closed boundary with one incoming
        // and one outgoing edge per vertex excludes pinched or disjoint rims.
        var rim = new HashSet<(int A, int B)>();
        void Edge(int a, int b)
        {
            if (!rim.Remove((b, a))) rim.Add((a, b));
        }
        ScanPoint area = default;
        for (int i = 0; i < t.Length; i += 3)
        {
            int a = t[i], b = t[i+1], c = t[i+2];
            area += (p[b]-p[a]).Cross(p[c]-p[a]);
            Edge(a,b); Edge(b,c); Edge(c,a);
        }
        var next = new Dictionary<int,int>();
        foreach (var (a,b) in rim)
            if (!next.TryAdd(a,b)) throw new ArgumentException("网格边界存在分叉。");
        int start = rim.First().A, current = start;
        do
        {
            if (!next.Remove(current, out current)) throw new ArgumentException("网格边界不连续。");
        } while (current != start);
        if (next.Count != 0) throw new ArgumentException("网格有多个边界。");

        if (axis != null && (axis.Length != 3 || !axis.All(double.IsFinite)))
            throw new ArgumentException("axis 必须是三维投影法向量。");
        var n = axis == null ? area.Unit() : ScanPoint.At(axis).Unit();
        if (n.Dot(area) < 0) n *= -1;
        ScanPoint Project(ScanPoint v) => v - n*v.Dot(n);
        var u = rim.Select(e => Project(p[e.B]-p[e.A])).MaxBy(d => d.Dot(d)).Unit();
        var v = n.Cross(u).Unit();
        var corner = p[0];
        var uv = p.Select(q => (X:(q-corner).Dot(u), Y:(q-corner).Dot(v))).ToArray();
        double x0 = uv.Min(q => q.X), y0 = uv.Min(q => q.Y);
        double width = uv.Max(q => q.X)-x0, height = uv.Max(q => q.Y)-y0;
        if (!double.IsFinite(width+height) || Math.Min(width,height) < 1e-5)
            throw new ArgumentException("投影退化，请指定有效的 axis。");
        var origin = corner + u*x0 + v*y0;
        for (int i = 0; i < p.Length; i++)
            uv[i] = ((uv[i].X-x0)/width, (uv[i].Y-y0)/height);

        // Projected perimeter must trace each side exactly once. Only snap
        // roundoff at the rim. Include any snap displacement in the residual.
        const double eps = 1e-5;
        static double Snap(double x) => x < eps ? 0 : x > 1-eps ? 1 : x;
        foreach (var (a,_) in rim) uv[a] = (Snap(uv[a].X), Snap(uv[a].Y));
        double perimeter = 0;
        foreach (var (a,b) in rim)
        {
            var (x,y) = uv[a];
            var (xx,yy) = uv[b];
            if (!(x == xx && x is 0 or 1 || y == yy && y is 0 or 1))
                throw new ArgumentException("投影边界必须为矩形，请调整 axis 或用 facetIndices 选取矩形曲面片。");
            perimeter += Math.Abs(xx-x) + Math.Abs(yy-y);
        }
        if (Math.Abs(perimeter-4) > 1e-8) throw new ArgumentException("投影边界有重叠或缺口。");
        for (int i = 0; i < t.Length; i += 3)
        {
            var a = uv[t[i]]; var b = uv[t[i+1]]; var c = uv[t[i+2]];
            double signedArea = (b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
            if (!(signedArea > 1e-14) || (p[t[i+1]]-p[t[i]]).Cross(p[t[i+2]]-p[t[i]]).Dot(n) <= 0)
                throw new ArgumentException("投影中存在折叠或退化三角面。");
        }

        var system = new ScanFit.Equations(Count);
        Span<double> row = stackalloc double[Count];
        for (int k = 0; k < p.Length; k++)
        {
            Basis(uv[k].X, uv[k].Y, row);
            system.Add(row, (p[k]-origin).Dot(n));
        }
        var z = system.Solve();
        var controls = new ScanPoint[Count];
        double uu = 0, vv = 0, uvMax = 0;
        for (int k = 0; k < Count; k++)
        {
            int i = k % 4, j = k / 4;
            controls[k] = origin + u*(width*i/3) + v*(height*j/3) + n*z[k];
            // The derivative surfaces are also Bernstein polynomials. The
            // extrema of their control values bound the partial derivatives.
            if (i < 2) uu = Math.Max(uu, 6*Math.Abs(z[k+2]-2*z[k+1]+z[k]));
            if (j < 2) vv = Math.Max(vv, 6*Math.Abs(z[k+8]-2*z[k+4]+z[k]));
            if (i < 3 && j < 3) uvMax = Math.Max(uvMax, 9*Math.Abs(z[k+5]-z[k+1]-z[k+4]+z[k]));
        }
        double sum = 0, max = 0;
        for (int k = 0; k < p.Length; k++)
        {
            Basis(uv[k].X, uv[k].Y, row);
            ScanPoint point = default;
            for (int j = 0; j < Count; j++) point += controls[j]*row[j];
            double e = (point-p[k]).Norm();
            sum += e*e;
            max = Math.Max(max,e);
        }

        // Taylor expansion about any point inside each triangle cancels
        // the linear term under barycentric averaging. Each coordinate's
        // variance is <= range²/4, and |covariance| <= rangeU*rangeV/4.
        static double Range(double a,double b,double c) => Math.Max(a,Math.Max(b,c))-Math.Min(a,Math.Min(b,c));
        double extra = 0;
        for (int i = 0; i < t.Length; i += 3)
        {
            var a = uv[t[i]]; var b = uv[t[i+1]]; var c = uv[t[i+2]];
            double du = Range(a.X,b.X,c.X), dv = Range(a.Y,b.Y,c.Y);
            extra = Math.Max(extra, (uu*du*du + 2*uvMax*du*dv + vv*dv*dv)/8);
        }
        if (!double.IsFinite(sum+extra) || controls.Any(q => !q.IsValid()))
            throw new ArgumentException("曲面拟合数值溢出。");
        var single = new ScanPatch(controls,n.Values(),width,height,Math.Sqrt(sum/p.Length),max,max+extra);
        return toleranceMm is > 0 && single.MeshErrorBoundMm > toleranceMm
            ? single.Refine(mesh,uv,n,origin,u,v,toleranceMm.Value) : single;
    }
}
