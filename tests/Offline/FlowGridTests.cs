using System.Globalization;
using System.Xml.Linq;
using SolidworksMcp;

static class FlowGridTests
{
    internal static void Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"flow-grid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            string csv = Path.Combine(folder, "line.csv"), vti = Path.Combine(folder, "plane.vti");
            void Reject<T>(string name, Action probe) where T:Exception
            {
                try { probe(); }
                catch (T) { Console.WriteLine("PASS Flow grid rejected " + name); return; }
                throw new Exception("Unexpected Flow grid acceptance " + name);
            }
            void Check(bool condition, string message)
            {
                if (!condition) throw new Exception(message);
                Console.WriteLine("PASS Flow grid " + message);
            }
            double[] bounds = [-2,-1,0,2,1,0];
            var grid = new FlowFieldGrid(csv, bounds, [3,2,1], 2);
            Check(grid.At(0).SequenceEqual([-2d,-1,0]) && grid.At(1).SequenceEqual([0d,-1,0]) &&
                grid.At(3).SequenceEqual([-2d,1,0]) && grid.At(5).SequenceEqual([2d,1,0]), "x fastest, z last");
            Reject<ArgumentException>("nonflat singleton", () => new FlowFieldGrid(csv, bounds, [1,2,1], 2));
            Reject<ArgumentException>("degenerate span", () => new FlowFieldGrid(csv, bounds, [2,2,2], 2));
            Reject<ArgumentException>("point overflow", () => new FlowFieldGrid(csv, bounds, [262144,262144,262144], 2));
            Reject<ArgumentException>("missing marker", () => grid.Export([1],_ => [1],default));
            Reject<OperationCanceledException>("cancel before write", () => grid.Export([1,2],_ => [3,4],new(true)));
            Reject<InvalidOperationException>("outside", () => grid.Export([1,2],_ => [null,double.NaN],default));
            Check(!File.Exists(csv), "failed sampling creates no output");
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var summary = grid.Export([0,3],p => [p[0] < 0 ? null : 1.2, p[0] > 0 ? 2 : null],default);
                var lines = File.ReadAllLines(csv);
                Check(summary.AllFields == 2 && summary.Partial == 2 && summary.Empty == 2 &&
                    summary.FiniteSamples.SequenceEqual([4,2]) && lines.Length == 7 &&
                    lines[1] == "-2,-1,0,0,," && lines[2] == "0,-1,0,1,1.2," && lines[6] == "2,1,0,2,1.2,2",
                    "invariant CSV, missing and partial fields");
                Reject<IOException>("destination created during evaluation", () => grid.Export([0,3], _ => [1,2],default));
                Check(lines.SequenceEqual(File.ReadAllLines(csv)), "never overwrites");
                var vtk = new FlowFieldGrid(vti, bounds, [3,2,1], 4);
                vtk.Export([8,6,7,0], p => [p[2],p[0],p[1],null],default);
                var doc = XDocument.Load(vti);
                var image = doc.Root!.Element("ImageData")!;
                var pointData = image.Element("Piece")!.Element("PointData")!;
                var vec = pointData.Elements("DataArray").Single(d => (string?)d.Attribute("Name") == "velocity_m_s");
                Check((string?)image.Attribute("WholeExtent") == "0 2 0 1 0 0" &&
                    (string?)image.Attribute("Spacing") == "2 2 1" &&
                    (string?)pointData.Attribute("Vectors") == "velocity_m_s" &&
                    vec.Value.Trim() == "-2 -1 0 0 -1 0 2 -1 0 -2 1 0 0 1 0 2 1 0",
                    "VTK ImageData with reordered velocity markers");
            }
            finally { CultureInfo.CurrentCulture = previous; }
        }
        finally
        {
            File.Delete(Path.Combine(folder, "line.csv"));
            File.Delete(Path.Combine(folder, "plane.vti"));
            Directory.Delete(folder);
        }
    }
}
