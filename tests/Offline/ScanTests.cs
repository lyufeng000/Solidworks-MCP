using SolidworksMcp;
using System.Text;

static class ScanTests
{
    static void Check(bool value, string test)
    {
        if (!value) throw new Exception("ScanTo3D " + test);
        Console.WriteLine("PASS ScanTo3D " + test);
    }
    static void Reject(Action bad, string label)
    {
        try { bad(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or EndOfStreamException)
        { Check(true, label); return; }
        throw new Exception(label + " was accepted");
    }
    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("scan-test-");
        try
        {
            string obj = Path.Combine(temp.FullName,"part.obj"), stl = Path.Combine(temp.FullName,"part.stl");
            const string vertices = "v 10 20 30\nv 11 20 30\nv 10 21 30\nv 10 20 31\n";
            File.WriteAllText(obj,vertices+"f -4 -2 -3\nf 1 2 4\nf 2 3 4\nf 3 1 4\n");
            var tetra = ScanFiles.Read(obj,2);
            var a = tetra.Inspect();
            Check(a.ClosedOriented && Math.Abs(a.EnclosedVolumeMm3!.Value - 8d/6) < 1e-10, "signed volume, units and winding");
            ScanFiles.WriteStl(tetra,stl);
            var back = ScanFiles.Read(stl,1).Inspect();
            Check(back.ClosedOriented && back.Vertices == 4 && back.Facets == 4 && back.AreaMm2 == a.AreaMm2,
                "binary STL topology");
            var open = tetra.Subset([0,2]).Inspect();
            Check(open.BoundaryEdges == 4 && !open.ClosedOriented && open.EnclosedVolumeMm3 == null, "open patch has no volume");
            Reject(() => tetra.Subset([2,2]), "duplicate facet rejected");
            File.WriteAllText(obj,vertices+"f 1 2 5\n");
            Reject(() => ScanFiles.Read(obj,1), "bad index rejected");
            var ply = Path.Combine(temp.FullName, "p.ply");
            using (var writer = new BinaryWriter(File.Create(ply)))
            {
                writer.Write(Encoding.ASCII.GetBytes("ply\r\nformat binary_little_endian 1.0\r\nelement vertex 3\r\nproperty float x\r\nproperty float y\r\nproperty float z\r\nelement face 1\r\nproperty uchar red\r\nproperty list uchar int vertex_indices\r\nend_header\r\n"));
                foreach (var x in new float[] {0,0,1,1,0,1,0,2,1}) writer.Write(x);
                writer.Write((byte)255); writer.Write((byte)3); writer.Write(0); writer.Write(1); writer.Write(2);
            }
            var triangle = ScanFiles.Read(ply,1).Inspect();
            Check(triangle.Vertices == 3 && triangle.AreaMm2 == 1 && triangle.BoundaryEdges == 3, "PLY colors and binary indices");
            using (var truncated = File.OpenWrite(ply)) truncated.SetLength(truncated.Length-1);
            Reject(() => ScanFiles.Read(ply,1), "truncated PLY rejected");
            File.WriteAllText(obj,vertices+"f 1 1 1\nf 2 3 4\n");
            Check(ScanFiles.Read(obj,1).Inspect().DegenerateFacets == 1,"collapsed triangle detected");
            var p = new ScanPoint(10,20,30);
            var plane = new ScanMesh([p,p+new ScanPoint(1,0,1),p+new ScanPoint(0,2,1)], [0,1,2]);
            var patch = ScanFit.Fit(plane,"plane");
            Check(patch.MaxErrorMm < 1e-10 && Math.Abs(Math.Abs(patch.Axis.Dot(new ScanPoint(2,1,-2).Unit()))-1)<1e-10, "inclined plane");
            var sphere = ScanFit.Fit(tetra,"sphere");
            Check(Math.Abs(sphere.RadiusMm!.Value-Math.Sqrt(3)) < 1e-10 &&
                (sphere.OriginMm-new ScanPoint(21,41,61)).Norm()<1e-10, "translated sphere");
            Reject(() => ScanFit.Fit(plane,"sphere"), "underdetermined sphere rejected");
            var axis = new ScanPoint(1,2,3).Unit();
            var u = axis.Perpendicular(); var v = axis.Cross(u);
            foreach (var shape in new[]{"cylinder","cone"})
            {
                var points = new List<ScanPoint>();
                var faces = new List<int>();
                for (int i=0; i<3; i++)
                {
                    double radius = shape=="cone" ? 8-i : 8;
                    for (int k=0; k<41; k++)
                    {
                        double angle = 1.5*Math.PI*k/40;
                        points.Add(p+axis*i*8+(u*Math.Cos(angle)+v*Math.Sin(angle))*radius);
                        if (i<2 && k<40)
                        {
                            int j = i*41+k;
                            faces.AddRange([j,j+1,j+41,j+41,j+1,j+42]);
                        }
                    }
                }
                var fit = ScanFit.Fit(new(points.ToArray(),faces.ToArray()),shape);
                Check(fit.MaxErrorMm < 1e-8 && Math.Abs(fit.RangeMm[1]-16)<1e-8 &&
                    Math.Abs(Math.Max(fit.RadiusMm!.Value,fit.EndRadiusMm!.Value)-8)<1e-8, "partial oblique "+shape);
            }
            var pair = new ScanMesh(plane.Points.Concat(plane.Points).ToArray(),[0,1,2,3,4,5]);
            Check(pair.Regions().Length == 2 && pair.Region(pair.Regions()[1]).Points.Length == 3, "distinct coincident regions");
        }
        finally { temp.Delete(true); }
    }
}
