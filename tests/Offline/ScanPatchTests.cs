using SolidworksMcp;

static class ScanPatchTests
{
    public static void Run()
    {
        static ScanMesh Grid(int nx, int ny, Func<double,double,double> z)
        {
            var points = new List<ScanPoint>();
            var indices = new List<int>();
            for (int j = 0; j <= ny; j++) for (int i = 0; i <= nx; i++)
            {
                // Rigidly rotate the patch and translate it well away from the origin.
                double x = 2*i-nx, y = 2*j-ny, h = z(x,y);
                points.Add(new(100+x*.8-h*.6, y-200, 350+x*.6+h*.8));
                if (i == nx || j == ny) continue;
                int a = j*(nx+1)+i;
                indices.AddRange([a,a+1,a+nx+1,a+1,a+nx+2,a+nx+1]);
            }
            return new(points.ToArray(),indices.ToArray());
        }
        static ScanPatch Solve(ScanMesh mesh, double[]? normal = null) => ScanPatch.Fit(mesh,mesh.Inspect(),normal);
        static void Reject(ScanMesh input, double[]? axis = null)
        {
            try { Solve(input,axis); }
            catch (ArgumentException) { return; }
            throw new Exception("Invalid automatic patch accepted");
        }
        var saddle = Grid(20,16,(x,y) => x*y/100);
        var fit = Solve(saddle);
        if (fit.MaxVertexErrorMm > 1e-8 || Math.Abs(fit.MeshErrorBoundMm-.01) > 1e-8 ||
            Math.Abs(fit.WidthMm*fit.HeightMm-1280) > 1e-6)
            throw new Exception("Saddle patch bounds or vertex residuals");
        // Maximum error is at a diagonal midpoint, despite zero error at vertices.
        var reverse = new ScanMesh(saddle.Points,saddle.Indices.Reverse().ToArray());
        if (Math.Abs(Solve(reverse,[-.6,0,.8]).MeshErrorBoundMm-.01) > 1e-8)
            throw new Exception("Reversing all triangles changed the error bound");
        var cubic = Solve(Grid(7,6,(x,y) => x*x*x/100+x*y*y/200),[-.6,0,.8]);
        if (cubic.MaxVertexErrorMm > 1e-8 || cubic.MeshErrorBoundMm < .01)
            throw new Exception("Cubic fit or conservative bound failed");
        Reject(saddle, [0,0,0]);
        Reject(saddle, [double.NaN,0,1]);
        Reject(saddle, [0,1,0]);
        Reject(Grid(2,12,(x,y) => 0)); // too few distinct u or v coordinates
        Reject(saddle.Subset(Enumerable.Range(0,saddle.FacetCount).Except([21*2,21*2+1]).ToArray()));
        Reject(saddle.Subset(Enumerable.Range(1,saddle.FacetCount-1).ToArray())); // clipped corner
        var folded = saddle.Points.ToArray();
        folded[22] = folded[20];
        Reject(new(folded,saddle.Indices),[-.6,0,.8]);
        var flipped = saddle.Indices.ToArray();
        (flipped[0],flipped[1]) = (flipped[1],flipped[0]);
        Reject(new(saddle.Points,flipped));
        Console.WriteLine("PASS bicubic scan surface bounds, projection, topology and rank checks");
    }
}
