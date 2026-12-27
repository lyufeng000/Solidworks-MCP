namespace SolidworksMcp;

internal static class EngineeringMath
{
    // Each independent link has one sign for ALL axes. A convex norm attains a maximum at a box vertex.
    internal static double? MaxOffset(IReadOnlyList<double[]> offsets)
    {
        var varying = offsets.Where(v => v.Any(x => x != 0)).ToArray();
        if (varying.Length > 16) return null;
        double maxSquared = 0;
        void Visit(int i, double x, double y, double z)
        {
            if (i == varying.Length)
            {
                maxSquared = Math.Max(maxSquared, x*x + y*y + z*z);
                return;
            }
            var v = varying[i];
            Visit(i + 1, x + v[0], y + v[1], z + v[2]);
            Visit(i + 1, x - v[0], y - v[1], z - v[2]);
        }
        Visit(0, 0, 0, 0);
        return Math.Sqrt(maxSquared);
    }

    // A single symmetric bounded variate projected onto the analysis axis.
    internal static double BoundedCdf(string distribution, double x)
    {
        if (x <= -1) return 0;
        if (x >= 1) return 1;
        return distribution switch
        {
            "uniform" => (x + 1) / 2,
            "triangular" => x <= 0 ? (1+x)*(1+x)/2 : 1 - (1-x)*(1-x)/2,
            _ => throw new ArgumentException("需要均匀或三角分布。")
        };
    }

    internal static double PointSegmentDistance(double[] p, double[] a, double[] b)
    {
        double dot = 0, lengthSquared = 0;
        for (int i = 0; i < 3; i++)
        {
            double v = b[i] - a[i];
            dot += (p[i] - a[i]) * v;
            lengthSquared += v * v;
        }
        double t = lengthSquared == 0 ? 0 : Math.Clamp(dot / lengthSquared, 0, 1);
        double sum = 0;
        for (int i = 0; i < 3; i++)
        {
            double delta = p[i] - (a[i] + t * (b[i] - a[i]));
            sum += delta * delta;
        }
        return Math.Sqrt(sum);
    }

    internal static string Status(IEnumerable<string> statuses)
    {
        var items = statuses.ToHashSet();
        return items.Contains("fail") ? "fail" : items.Contains("unknown") ? "unknown" :
            items.Contains("warning") ? "warning" : items.Contains("pass") ? "pass" : "notApplicable";
    }
}
