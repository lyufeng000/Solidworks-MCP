namespace SolidworksMcp;

internal sealed partial record ScanPatch
{
    // A conforming grid lets each knot line follow existing triangle edges.
    // Every triangle then belongs to one span, so the interpolation error
    // bound remains valid even for triangles next to an internal knot.
    ScanPatch Refine(ScanMesh mesh,(double X,double Y)[] uv,ScanPoint n,ScanPoint origin,
        ScanPoint u,ScanPoint v,double tolerance)
    {
        static (double[] Values,int[] Indices) Cluster(double[] a)
        {
            int[] ids = new int[a.Length];
            var values = new List<double>();
            foreach (var k in Enumerable.Range(0,a.Length).OrderBy(i => a[i]))
            {
                if (values.Count == 0 || a[k]-values[^1] > 1e-6) values.Add(a[k]);
                ids[k] = values.Count-1;
            }
            values[^1] = 1;
            return (values.ToArray(),ids);
        }
        var (x,ix) = Cluster(uv.Select(p => p.X).ToArray());
        var (y,iy) = Cluster(uv.Select(p => p.Y).ToArray());
        int nx=x.Length, ny=y.Length;
        if ((long)nx*ny != uv.Length || mesh.FacetCount != 2*(nx-1)*(ny-1)) return this;
        int[] ids = new int[uv.Length];
        for (int k=0; k<uv.Length; k++)
        {
            int index=iy[k]*nx+ix[k];
            if (ids[index]!=0) return this;
            ids[index]=k+1;
        }
        for (int k=0; k<mesh.Indices.Length; k++)
        {
            int a=mesh.Indices[k], b=mesh.Indices[k%3 == 2 ? k-2 : k+1];
            if (Math.Abs(ix[a]-ix[b])>1 || Math.Abs(iy[a]-iy[b])>1) return this;
        }

        // Tensor-product cubic Hermite interpolation. At every internal knot
        // neighboring spans share position and first derivative in global UV.
        // End derivatives use one-sided secants, interior ones span both sides.
        static double[] Controls(int[] stops,double[] t,Func<int,double> f)
        {
            double[] values=stops.Select(f).ToArray();
            double[] result=new double[3*(stops.Length-1)+1];
            for(int i=0; i<stops.Length; i++)
            {
                int a=Math.Max(i-1,0), b=Math.Min(i+1,stops.Length-1);
                double slope=(values[b]-values[a])/(t[stops[b]]-t[stops[a]]);
                result[3*i]=values[i];
                if (a<i) result[3*i-1]=values[i]-slope*(t[stops[i]]-t[stops[a]])/3;
                if (b>i) result[3*i+1]=values[i]+slope*(t[stops[b]]-t[stops[i]])/3;
            }
            return result;
        }
        ScanPoint Point(int a,int b) => mesh.Points[ids[b*nx+a]-1];
        var us = new SortedSet<int> {0,(nx-1)/2,nx-1};
        var vs = new SortedSet<int> {0,(ny-1)/2,ny-1};
        var best=this;
        Span<double> row=stackalloc double[16];
        while ((us.Count-1)*(vs.Count-1) <= 256)
        {
            var sx=us.ToArray(); var sy=vs.ToArray();
            int cols=3*sx.Length-2, rows=3*sy.Length-2;
            var horizontal=sy.ToDictionary(b=>b,b=>Controls(sx,x,a=>(Point(a,b)-origin).Dot(n)));
            var h=new double[cols][];
            for (int i=0;i<cols;i++) h[i]=Controls(sy,y,b=>horizontal[b][i]);
            var cp=new ScanPoint[cols*rows];
            double sum=0, max=0, bound=0;
            bool split=false;
            for(int j=0; j<sy.Length-1; j++)
            for(int i=0; i<sx.Length-1; i++)
            {
                int x0=sx[i],x1=sx[i+1],y0=sy[j],y1=sy[j+1];
                double dx=x[x1]-x[x0],dy=y[y1]-y[y0];
                double uu=0,vv=0,mixed=0;
                for (int b=0;b<4;b++) for (int a=0;a<4;a++)
                {
                    int p=3*i+a,q=3*j+b;
                    double z=h[p][q];
                    cp[q*cols+p]=origin+u*(WidthMm*(x[x0]+dx*a/3))+v*(HeightMm*(y[y0]+dy*b/3))+n*z;
                    if (a<2) uu=Math.Max(uu,6*Math.Abs(h[p+2][q]-2*h[p+1][q]+z));
                    if (b<2) vv=Math.Max(vv,6*Math.Abs(h[p][q+2]-2*h[p][q+1]+z));
                    if (a<3 && b<3) mixed=Math.Max(mixed,9*Math.Abs(h[p+1][q+1]-h[p+1][q]-h[p][q+1]+z));
                }
                double du=0,dv=0,residual=0;
                for (int b=y0;b<=y1;b++) for (int a=x0;a<=x1;a++)
                {
                    if (a<x1) du=Math.Max(du,(x[a+1]-x[a])/dx);
                    if (b<y1) dv=Math.Max(dv,(y[b+1]-y[b])/dy);
                    Basis((x[a]-x[x0])/dx,(y[b]-y[y0])/dy,row);
                    ScanPoint r=default;
                    for (int c=0;c<16;c++) r+=cp[(3*j+c/4)*cols+3*i+c%4]*row[c];
                    double e=(r-Point(a,b)).Norm();
                    residual=Math.Max(residual,e);
                    if ((a>x0 || i==0) && (b>y0 || j==0)) sum+=e*e;
                }
                max=Math.Max(max,residual);
                double local=residual+(uu*du*du+2*mixed*du*dv+vv*dv*dv)/8;
                bound=Math.Max(bound,local);
                if (local<=tolerance) continue;
                if (x1>x0+1) split |= us.Add((x0+x1)/2);
                if (y1>y0+1) split |= vs.Add((y0+y1)/2);
            }
            if (!double.IsFinite(sum+bound) || cp.Any(q=>!q.IsValid())) return best;
            if (bound < best.MeshErrorBoundMm)
                best = new(cp,Normal,WidthMm,HeightMm,Math.Sqrt(sum/uv.Length),max,bound)
                {
                    UBreaks=sx.Select(i=>x[i]).ToArray(),
                    VBreaks=sy.Select(j=>y[j]).ToArray()
                };
            if (bound<=tolerance || !split) break;
        }
        return best;
    }
}
