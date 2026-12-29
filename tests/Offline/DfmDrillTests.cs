using SolidworksMcp;

static class DfmDrillTests
{
    public static void Run()
    {
        string folder = Directory.CreateTempSubdirectory("dfm-drills-").FullName;
        string inch = Path.Combine(folder,"inch.txt"), metric = Path.Combine(folder,"metric.txt");
        try
        {
            DfmDrillCatalog Load(string units = "DocumentUnit", string? doc = "metric",
                string? toleranceUnit = "mm", double? tolerance = 0) =>
                DfmDrillCatalog.Load(folder, units, doc, toleranceUnit, tolerance);
            File.WriteAllText(metric,"8.100000-1\r\n8.000000-1\r\n8.050000-0\r\n");
            File.WriteAllText(inch,"0.25-1\n0.5-0\n");
            var original = Load();
            if (original.Compare(8.05) is not { WithinTolerance: false, SmallerMm: 8, LargerMm: 8.1 } ||
                original.Compare(8+1e-12) is not { WithinTolerance: true } ||
                original.Compare(7) is not { SmallerMm: null, LargerMm: 8 } ||
                original.Compare(9) is not { SmallerMm: 8.1, LargerMm: null } ||
                !original.SameAs(Load("Metric Unit","inch")) || original.SameAs(Load("BothUnits")) ||
                !original.SameAs(Load("文档单位")) || !original.SameAs(Load("公制单位","inch")) ||
                !Load("英寸单位").SameAs(Load(doc:"inch")) || !Load("双单位").SameAs(Load("BothUnits")))
                throw new Exception("DFM enabled drill sizes, ordering or bounds.");
            if (Load("BothUnits").Compare(6.35) is not { WithinTolerance: true } ||
                Load(doc:"inch").Compare(8) is not { WithinTolerance: false } ||
                Load("Inch Unit",null,"in",.001).Compare(6.3754) is not { WithinTolerance: true } ||
                Load("Inch Unit",null,"in",.001).Compare(6.3755) is not { WithinTolerance: false })
                throw new Exception("DFM units or inclusive validation tolerance.");
            Console.WriteLine("PASS DFM per-document, metric, inch, dual drill tables and validation tolerance");
            if (Load(doc:null).Compare(8) != null || Load("invalid").Compare(8) != null ||
                Load(toleranceUnit:null).Compare(8) != null || Load(tolerance:double.NaN).Compare(8) != null ||
                Load(tolerance:-.01).Compare(8) != null)
                throw new Exception("DFM invalid settings produced a verdict.");
            foreach (var bad in new[]{"", "1-1\n1-0", "0.5-1\n2-2", "1.5-0", "NaN-1", "-2-1", "0-1",
                "0,5-1", "1e2-1", "1.1", "0.5-1\n\n", new string('0',524289)})
            {
                File.WriteAllText(metric,bad);
                if (Load().Compare(8) != null) throw new Exception("DFM invalid or empty file produced a verdict.");
            }
            File.Delete(metric);
            if (Load("BothUnits").Compare(6.35) != null || Load("Inch Unit").Compare(6.35) is not { WithinTolerance:true })
                throw new Exception("DFM used an incomplete mixed catalog or required an unused file.");
            Console.WriteLine("PASS DFM unknown settings, invalid flags, duplicate sizes, disabled and missing catalogs");
        }
        finally
        {
            File.Delete(metric);
            File.Delete(inch);
            Directory.Delete(folder);
        }
    }
}
