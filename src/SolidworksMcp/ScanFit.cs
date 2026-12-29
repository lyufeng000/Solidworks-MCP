namespace SolidworksMcp;

internal sealed record ScanFit(string Shape, ScanPoint OriginMm, ScanPoint Axis, ScanPoint Reference,
    double[] RangeMm, double? RadiusMm, double? EndRadiusMm, int Samples, double RmsMm, double MaxErrorMm)
{
    // The residual is the true orthogonal distance to the fitted infinite surface
    // (for cones, radial error divided by sqrt(1 + slope^2)), before end trimming.
    static ScanFit Checked(string type, ScanPoint origin, ScanPoint axis, ScanPoint reference, double[] range,
        double? radius, double? end, ScanPoint[] data, Func<ScanPoint,double> residual)
    {
        double sum = 0, maximum = 0;
        foreach (var p in data)
        {
            double e = residual(p);
            sum += e*e;
            maximum = Math.Max(maximum,Math.Abs(e));
        }
        bool invalidRadii = type == "cone"
            ? (!radius.HasValue || !end.HasValue || !double.IsFinite(radius.Value) || !double.IsFinite(end.Value)
               || radius.Value < 0 || end.Value < 0 || Math.Max(radius.Value, end.Value) <= 1e-8)
            : (radius is <= 1e-8 || end is <= 1e-8);
        if (!double.IsFinite(sum) || !origin.IsValid() || !axis.IsValid() || invalidRadii)
            throw new ArgumentException("拟合几何退化。");
        return new(type,origin,axis,reference,range,radius,end,data.Length,Math.Sqrt(sum/data.Length),maximum);
    }

    // A small symmetric 3x3 covariance eigensystem. Columns of V stay orthonormal.
    static ScanPoint[] PrincipalAxes(ScanPoint[] points, ScanPoint mean)
    {
        var a = new double[3,3];
        var v = new double[3,3];
        foreach (var p in points)
        {
            var d = p - mean;
            a[0,0] += d.X*d.X; a[0,1] += d.X*d.Y; a[0,2] += d.X*d.Z;
            a[1,1] += d.Y*d.Y; a[1,2] += d.Y*d.Z; a[2,2] += d.Z*d.Z;
        }
        a[1,0]=a[0,1]; a[2,0]=a[0,2]; a[2,1]=a[1,2];
        v[0,0]=v[1,1]=v[2,2]=1;
        double norm = a[0,0]+a[1,1]+a[2,2];
        for (int iter = 0; iter < 40; iter++)
        {
            int i = 0, j = 1;
            if (Math.Abs(a[0,2]) > Math.Abs(a[i,j])) j = 2;
            if (Math.Abs(a[1,2]) > Math.Abs(a[i,j])) { i = 1; j = 2; }
            if (Math.Abs(a[i,j]) <= norm*1e-14) break;
            double angle = Math.Atan2(2*a[i,j],a[j,j]-a[i,i])/2;
            double c = Math.Cos(angle), s = Math.Sin(angle);
            for (int k = 0; k < 3; k++)
            {
                (a[k,i],a[k,j]) = (c*a[k,i]-s*a[k,j], s*a[k,i]+c*a[k,j]);
                (v[k,i],v[k,j]) = (c*v[k,i]-s*v[k,j], s*v[k,i]+c*v[k,j]);
            }
            for (int k = 0; k < 3; k++)
                (a[i,k],a[j,k]) = (c*a[i,k]-s*a[j,k], s*a[i,k]+c*a[j,k]);
        }
        return Enumerable.Range(0,3).OrderBy(i => a[i,i]).Select(i => new ScanPoint(v[0,i],v[1,i],v[2,i]).Unit()).ToArray();
    }

    // Accumulate normal equations only after centering and scaling coordinates.
    // Reject near-singular point sets instead of inventing a missing dimension.
    internal sealed class Equations(int size)
    {
        readonly double[,] a = new double[size,size+1];
        internal void Add(ReadOnlySpan<double> row, double rhs)
        {
            for (int i = 0; i < size; i++)
            {
                for (int j = 0; j < size; j++) a[i,j] += row[i]*row[j];
                a[i,size] += row[i]*rhs;
            }
        }
        internal double[] Solve()
        {
            double scale = Enumerable.Range(0,size).Max(i => Math.Abs(a[i,i]));
            for (int i = 0; i < size; i++)
            {
                int pivot = i;
                for (int k=i+1; k<size; k++) if (Math.Abs(a[k,i]) > Math.Abs(a[pivot,i])) pivot = k;
                if (Math.Abs(a[pivot,i]) <= scale*1e-12) throw new ArgumentException("取样不足或拟合矩阵退化。");
                for (int j=i; j<=size; j++) (a[pivot,j],a[i,j]) = (a[i,j],a[pivot,j]);
                double denom = a[i,i];
                for (int j=i; j<=size; j++) a[i,j] /= denom;
                for (int k=0; k<size; k++)
                {
                    if (k == i) continue;
                    double f = a[k,i];
                    for (int j=i; j<=size; j++) a[k,j] -= f*a[i,j];
                }
            }
            return Enumerable.Range(0,size).Select(i => a[i,size]).ToArray();
        }
    }
    static ScanPoint Mean(ScanPoint[] points)
    {
        var center = new ScanPoint();
        for (int i = 0; i < points.Length; i++) center += (points[i]-center)/(i+1);
        return center;
    }

    public static ScanFit Fit(ScanMesh mesh, string shape, double[]? hint = null)
    {
        if (shape is not ("plane" or "sphere" or "cone" or "cylinder"))
            throw new ArgumentException("shape=plane/sphere/cylinder/cone。");
        var p = mesh.Points;
        int count = p.Length;
        if (count < (shape == "plane" ? 3 : shape=="sphere" ? 4 : 6))
            throw new ArgumentException("有效顶点不足。");
        var mean = Mean(p);
        double scale = p.Max(x => (x-mean).Norm());
        if (!(scale > 1e-8) || !double.IsFinite(scale)) throw new ArgumentException("拟合样本退化。");
        if (hint != null && (shape is "sphere" or "plane" || hint.Length != 3))
            throw new ArgumentException("axis 仅用于 cylinder 和 cone，要求三维向量。");
        if (shape == "plane")
        {
            var axes = PrincipalAxes(p,mean);
            var normal = axes[0]; var u = axes[2]; var v = normal.Cross(u);
            double[] range = [p.Min(x => (x-mean).Dot(u)),p.Max(x => (x-mean).Dot(u)),
                              p.Min(x => (x-mean).Dot(v)),p.Max(x => (x-mean).Dot(v))];
            if (range[3]-range[2] < scale*1e-9) throw new ArgumentException("共线顶点不能确定平面。");
            return Checked(shape,mean,normal,u,range,null,null,p,x => (x-mean).Dot(normal));
        }
        if (shape == "sphere")
        {
            var eq = new Equations(4);
            foreach (var point in p)
            {
                var d = (point-mean)/scale;
                eq.Add([2*d.X,2*d.Y,2*d.Z,1],d.Dot(d));
            }
            var sol = eq.Solve();
            var center = mean + ScanPoint.At(sol)*scale;
            double radius = p.Average(x => (x-center).Norm());
            return Checked(shape,center,new(0,0,1),new(1,0,0),[],radius,null,p,x => (x-center).Norm()-radius);
        }
        ScanFit Axial(ScanPoint axis)
        {
            var u = axis.Perpendicular(); var v = axis.Cross(u);
            double[] Circle(int order)
            {
                var eq = new Equations(3+order);
                foreach (var point in p)
                {
                    var d = (point-mean)/scale;
                    double x=d.Dot(u), y=d.Dot(v), z=d.Dot(axis);
                    eq.Add([2*x,2*y,1,z,z*z],x*x+y*y);
                }
                return eq.Solve();
            }

            // z and z² terms let the radius change without biasing a partial cone's
            // lateral centre. Two rings determine the linear term but not a quadratic.
            double[] sol;
            if (shape == "cylinder") sol = Circle(0);
            else
            {
                try { sol = Circle(2); }
                catch (ArgumentException) { sol = Circle(1); }
            }
            var center = mean + (u*sol[0]+v*sol[1])*scale;
            double lo = double.PositiveInfinity, hi = double.NegativeInfinity, sum = 0, zz = 0, zr = 0;
            foreach (var point in p)
            {
                var d = point-center;
                double z=d.Dot(axis), r=(d-axis*z).Norm();
                lo = Math.Min(lo,z); hi = Math.Max(hi,z);
                sum += r; zz += z*z; zr += z*r;
            }
            if (hi-lo < scale*1e-8) throw new ArgumentException("轴向样本跨度不足。");
            double slope = shape == "cone" ? zr/zz : 0;
            double radius = sum/count;
            if (shape == "cone" && Math.Abs(slope) < 1e-7) throw new ArgumentException("锥度过小，请使用圆柱。");
            double rLo = radius + slope * lo;
            double rHi = radius + slope * hi;
            if (shape == "cone")
            {
                // Allow pointed cones whose apex radius approaches 0 (clamping tiny negative numerical noise),
                // while rejecting cones that cross meaningfully below zero or collapse at both ends.
                double apexNoiseTol = Math.Max(1e-6, scale * 1e-6);
                if (rLo < -apexNoiseTol || rHi < -apexNoiseTol || Math.Max(rLo, rHi) <= 1e-8)
                    throw new ArgumentException("拟合几何退化。");
                rLo = Math.Max(0.0, rLo);
                rHi = Math.Max(0.0, rHi);
            }
            double orthoScale = Math.Sqrt(1.0 + slope * slope);
            return Checked(shape,center+axis*lo,axis,u,[0,hi-lo],rLo,rHi,p,x => {
                var d = x-center;
                double z = d.Dot(axis);
                return ((d-axis*z).Norm()-radius-slope*z) / orthoScale;
            });
        }

        if (hint != null) return Axial(ScanPoint.At(hint).Unit());
        // Unit normal covariance supplies the axis even for an incomplete cylindrical
        // patch. Test the vertex axes too for uneven tessellation or capped primitives.
        var normals = new ScanPoint[mesh.FacetCount];
        for (int i=0; i<normals.Length; i++)
        {
            var a = p[mesh.Indices[i*3]];
            normals[i] = (p[mesh.Indices[i*3+1]]-a).Cross(p[mesh.Indices[i*3+2]]-a).Unit();
        }
        ScanFit? best = null;
        foreach (var axis in PrincipalAxes(normals,Mean(normals)).Concat(PrincipalAxes(p,mean)))
        {
            if (best != null && Math.Abs(axis.Dot(best.Axis)) > 1-1e-14) continue;
            try
            {
                var candidate = Axial(axis);
                if (best == null || candidate.RmsMm < best.RmsMm) best = candidate;
            }
            catch (ArgumentException) { /* This direction did not span a usable section. */ }
        }
        return best ?? throw new ArgumentException("无法估计有效回转轴，请指定 axis 或调整三角面。");
    }
}
