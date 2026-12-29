namespace SolidworksMcp;

// Each point is [absolute axial position, distance from axis] in mm.
// The sequence is implicitly closed; the first point is not repeated.
internal static class MeridianGeometry
{
    internal const double JoinMm = 1e-7;
    internal const double MinLengthMm = .001;

    // March round the entire boundary, independent of face order and edge
    // direction. Reject branching, missing segments and additional loops.
    internal static double[][]? Close(IReadOnlyList<(double[] A,double[] B)> edges)
    {
        if (edges.Count is < 3 or > 257) return null; // 256 faces and the optional axis segment
        var points = edges.SelectMany(s => new[] {s.A,s.B}).ToArray();
        if (points.Any(p => p.Length != 2 || p[1] < 0 || !p.All(double.IsFinite))) return null;
        static bool Near(double[] a, double[] b) =>
            Math.Abs(a[0]-b[0]) < JoinMm && Math.Abs(a[1]-b[1]) < JoinMm;
        double low = points.Min(p => p[0]);
        var start = points.Where(p => p[0]-low < JoinMm).OrderBy(p => p[1]).ThenBy(p => p[0]).First();
        var result = new List<double[]> { start };
        var segments = edges.ToList();
        while (segments.Count != 0)
        {
            var end = result[^1];
            var links = segments.Where(s => Near(end,s.A) || Near(end,s.B))
                .Select(s => (Segment:s,Next:Near(end,s.A) ? s.B : s.A))
                .OrderByDescending(s => s.Next[1]).ThenBy(s => s.Next[0]).ToArray();
            if (links.Length != (result.Count == 1 ? 2 : 1)) return null;
            var next = links[0].Next;
            if (double.Hypot(next[0]-end[0],next[1]-end[1]) < MinLengthMm) return null;
            segments.Remove(links[0].Segment);
            if (segments.Count == 0)
                return Near(next,start) && Simple(result) ? result.ToArray() : null;
            if (result.Any(a => Near(a,next))) return null;
            result.Add(next);
        }
        return null;
    }

    static bool Simple(List<double[]> profile)
    {
        // Two non-adjacent edges must be separable along X, Y or one
        // of their normals. Reject ambiguous contacts within the join tolerance.
        static bool Separate(double[] a,double[] b,double[] c,double[] d)
        {
            double x = b[0]-a[0], y = b[1]-a[1];
            double sideC = x*(c[1]-a[1])-y*(c[0]-a[0]);
            double sideD = x*(d[1]-a[1])-y*(d[0]-a[0]);
            double epsilon = JoinMm*double.Hypot(x,y);
            return Math.Min(sideC,sideD)>epsilon || Math.Max(sideC,sideD)<-epsilon;
        }
        static bool Apart(double x,double y,double u,double v) =>
            Math.Max(x,y)+JoinMm < Math.Min(u,v) || Math.Max(u,v)+JoinMm < Math.Min(x,y);
        int n = profile.Count;
        for (int i=0; i<n; i++)
        for (int j=i+2; j<n; j++)
        {
            if (i==0 && j==n-1) continue;
            var a = profile[i]; var b = profile[i+1];
            var c = profile[j]; var d = profile[(j+1)%n];
            if (!Apart(a[0],b[0],c[0],d[0]) && !Apart(a[1],b[1],c[1],d[1]) &&
                !Separate(a,b,c,d) && !Separate(c,d,a,b)) return false;
        }
        return VolumeMm3(profile.ToArray()) is > 0 and < double.PositiveInfinity;
    }

    // Integrate π r(z)^2 over linear segments. Inner walls run in the
    // opposite direction and subtract from the swept volume.
    internal static double VolumeMm3(double[][] profile)
    {
        double volume = 0;
        for (int i=0; i<profile.Length; i++)
        {
            var a = profile[i]; var b = profile[(i+1)%profile.Length];
            volume += (b[0]-a[0])*(a[1]*a[1]+b[1]*b[1]+a[1]*b[1]);
        }
        return Math.PI*Math.Abs(volume)/3;
    }
}
