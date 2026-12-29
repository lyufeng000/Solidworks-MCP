using SolidworksMcp;

static class MeridianTests
{
    public static void Run()
    {
        static List<(double[] A,double[] B)> Edges(double[][] p) =>
            p.Zip(p.Skip(1).Append(p[0]),(a,b) => (a,b)).ToList();
        var rng = new Random(1230);
        void Check(double[][] expected, double nominal)
        {
            var edges = Edges(expected);
            for (int pass=0; pass<1000; pass++)
            {
                var input = edges.OrderBy(_ => rng.Next()).Select(t => rng.Next(2)==0 ? t : (t.B,t.A)).ToList();
                var profile = MeridianGeometry.Close(input);
                if (profile == null || profile.Length != expected.Length ||
                    !profile.Zip(expected,(a,b) => a.SequenceEqual(b)).All(v => v) ||
                    Math.Abs(MeridianGeometry.VolumeMm3(profile)-nominal) > 1e-8)
                    throw new Exception($"Unstable revolution profile or incorrect volume at pass {pass}.");
            }
        }
        double[][] shaft = [[-6,0],[-6,14],[5,14],[5,10],[18,10],[31,6],[31,0]];
        double[][] sleeve = [[-10,3],[-10,15],[25,15],[25,8],[20,8],[20,6],[17,3]];
        Check(shaft,Math.PI*(196*11+100*13+13*(100+60+36)/3d));
        Check(sleeve,Math.PI*(35*225-5*64-3*(36+18+9)/3d-27*9));
        Check([[0,0],[0,5],[2,3],[18,3],[20,5],[20,0]],Math.PI*(9*16+4*(25+15+9)/3d));
        Check([[12,0],[12,3],[17,3],[17,6],[20,6],[20,0]],Math.PI*(3*36+5*9));
        Console.WriteLine("PASS 4000 shuffled meridians of a tapered shaft, sleeve, countersink and counterbore");

        static void Reject(string name,List<(double[] A,double[] B)> data)
        {
            if (MeridianGeometry.Close(data)!=null) throw new Exception("Accepted "+name);
        }
        Reject("empty",[]);
        Reject("collinear",Edges([[0,1],[20,2],[40,3]]));
        Reject("duplicate",[..Edges(shaft),Edges(shaft)[3]]);
        Reject("partial",Edges(shaft)[..^1]);
        Reject("disconnected",[..Edges(shaft),..Edges(sleeve)]);
        Reject("branch",[..Edges(shaft),(shaft[0],shaft[3])]);
        Reject("short",Edges([[0,0],[0,.0005],[40,12],[40,0]]));
        Reject("crossing",Edges([[0,0],[0,10],[40,0],[40,10]]));
        Reject("negative radius",Edges([[0,0],[0,-5],[40,12],[40,0]]));
        Reject("NaN",Edges([[0,0],[0,double.NaN],[40,12],[40,0]]));
        Console.WriteLine("PASS reject incomplete, self-intersecting, ambiguous or invalid revolution profiles");
    }
}
