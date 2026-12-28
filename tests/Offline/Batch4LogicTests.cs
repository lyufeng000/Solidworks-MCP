using System.Text;
using System.Text.Json;
using SolidworksMcp;

static class Batch4LogicTests
{
    internal static void Run()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        TestMaterialClassification();
        TestPlasticsStudyFilesAndMal();
        TestPlasticsProcessFile();
        TestUtilitiesDimensionFormatting();
        TestDrawingLogic();
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception($"Batch4 FAILED: {name}");
        Console.WriteLine($"PASS Batch4 {name}");
    }

    private static void TestMaterialClassification()
    {
        // Sustainability LCA family classification
        Check(MaterialClassification.ClassifySustainabilityFamily("Copper Alloy") == "copper",
            "Sustainability classifies Copper Alloy as copper (not aluminum)");
        Check(MaterialClassification.ClassifySustainabilityFamily("Zinc Alloy") == "zinc",
            "Sustainability classifies Zinc Alloy as zinc (not aluminum)");
        Check(MaterialClassification.ClassifySustainabilityFamily("6061 Alloy") == "aluminum",
            "Sustainability classifies 6061 Alloy as aluminum");
        Check(MaterialClassification.ClassifySustainabilityFamily("PEEK") == "eng_plastic",
            "Sustainability classifies PEEK as eng_plastic (not polyolefin PE)");
        Check(MaterialClassification.ClassifySustainabilityFamily("PET") == "eng_plastic",
            "Sustainability classifies PET as eng_plastic (not polyolefin PE)");
        Check(MaterialClassification.ClassifySustainabilityFamily("PETG") == "eng_plastic",
            "Sustainability classifies PETG as eng_plastic (not polyolefin PE)");
        Check(MaterialClassification.ClassifySustainabilityFamily("Polyester") == "eng_plastic",
            "Sustainability classifies Polyester as eng_plastic (not polyolefin PE)");
        Check(MaterialClassification.ClassifySustainabilityFamily("Platinum") == "steel_carbon",
            "Sustainability classifies Platinum as metal baseline (not plastic)");
        Check(MaterialClassification.ClassifySustainabilityFamily("Chrome Plated") == "steel_carbon",
            "Sustainability classifies Chrome Plated as metal baseline (not plastic)");
        Check(MaterialClassification.ClassifySustainabilityFamily("ABS") == "abs",
            "Sustainability classifies ABS as abs");
        Check(MaterialClassification.ClassifySustainabilityFamily("PLA") == "eng_plastic",
            "Sustainability classifies PLA as eng_plastic");
        Check(MaterialClassification.ClassifySustainabilityFamily("PE") == "polyolefin",
            "Sustainability classifies PE as polyolefin");
        Check(MaterialClassification.ClassifySustainabilityFamily("PP") == "polyolefin",
            "Sustainability classifies PP as polyolefin");
        Check(MaterialClassification.ClassifySustainabilityFamily("PC High Viscosity") == "eng_plastic",
            "Sustainability classifies PC as eng_plastic");
        Check(MaterialClassification.ClassifySustainabilityFamily("PA6") == "nylon",
            "Sustainability classifies PA6 as nylon");

        // Costing material profile classification
        var copper = MaterialClassification.ClassifyCostingProfile("Copper Alloy");
        Check(copper.ClassName == "Copper Alloys" && copper.Category == "metal",
            "Costing classifies Copper Alloy as Copper Alloys (not aluminum)");

        var zinc = MaterialClassification.ClassifyCostingProfile("Zinc Alloy");
        Check(zinc.ClassName == "Zinc Alloys" && zinc.Category == "metal",
            "Costing classifies Zinc Alloy as Zinc Alloys (not aluminum)");

        var al6061 = MaterialClassification.ClassifyCostingProfile("6061 Alloy");
        Check(al6061.ClassName == "Aluminium Alloys" && al6061.DefaultName == "6061 Alloy",
            "Costing classifies 6061 Alloy as Aluminium Alloys");

        var peek = MaterialClassification.ClassifyCostingProfile("PEEK");
        Check(peek.DefaultName == "PEEK" && peek.Category == "plastic",
            "Costing classifies PEEK as PEEK (not HDPE/PE)");

        var pet = MaterialClassification.ClassifyCostingProfile("PET");
        Check(pet.DefaultName == "PET" && pet.Category == "plastic",
            "Costing classifies PET as PET (not HDPE/PE)");

        var petg = MaterialClassification.ClassifyCostingProfile("PETG");
        Check(petg.DefaultName == "PETG" && petg.Category == "plastic",
            "Costing classifies PETG as PETG (not HDPE/PE)");

        var polyester = MaterialClassification.ClassifyCostingProfile("Polyester");
        Check(polyester.DefaultName == "Polyester" && polyester.Category == "plastic",
            "Costing classifies Polyester as Polyester (not HDPE/PE)");

        var platinum = MaterialClassification.ClassifyCostingProfile("Platinum", "plastic");
        Check(platinum.Category == "metal" && platinum.DefaultName == "Platinum",
            "Costing classifies Platinum as metal (never PLA)");

        var chromePlated = MaterialClassification.ClassifyCostingProfile("Chrome Plated", "plastic");
        Check(chromePlated.Category == "metal" && chromePlated.DefaultName != "PLA",
            "Costing classifies Chrome Plated as metal (never PLA)");

        var chromeAbs = MaterialClassification.ClassifyCostingProfile("Chrome Plated ABS");
        Check(chromeAbs.DefaultName == "ABS" && chromeAbs.Category == "plastic",
            "Costing classifies Chrome Plated ABS as ABS (never PLA)");

        var abs = MaterialClassification.ClassifyCostingProfile("ABS");
        Check(abs.DefaultName == "ABS" && abs.Category == "plastic", "Costing classifies ABS");

        var pla = MaterialClassification.ClassifyCostingProfile("PLA");
        Check(pla.DefaultName == "PLA" && pla.Category == "plastic", "Costing classifies PLA");

        var pe = MaterialClassification.ClassifyCostingProfile("PE");
        Check(pe.DefaultName == "HDPE" && pe.Category == "plastic", "Costing classifies PE as HDPE");
    }

    private static void TestPlasticsStudyFilesAndMal()
    {
        // 1. BOM / UTF-8 / GBK text decoding
        const string sampleZh = "产品名称 = 通用材料 / 通用ABS\n材料 = 模具钢";
        Encoding gbk = Encoding.GetEncoding(936);
        byte[] gbkBytes = gbk.GetBytes(sampleZh);
        byte[] utf8NoBom = new UTF8Encoding(false).GetBytes(sampleZh);
        byte[] utf16LeBom = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(sampleZh)];
        byte[] utf16BeBom = [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(sampleZh)];

        Check(PlasticsStudyFiles.DecodeText(gbkBytes) == sampleZh,
            "PlasticsStudyFiles decodes no-BOM GBK/ANSI Chinese text without corruption");
        Check(PlasticsStudyFiles.DecodeText(utf8NoBom) == sampleZh,
            "PlasticsStudyFiles decodes no-BOM UTF-8 text accurately");
        Check(PlasticsStudyFiles.DecodeText(utf16LeBom) == sampleZh,
            "PlasticsStudyFiles decodes UTF-16 LE BOM text accurately");
        Check(PlasticsStudyFiles.DecodeText(utf16BeBom) == sampleZh,
            "PlasticsStudyFiles decodes UTF-16 BE BOM text accurately");

        // 2. 50 ms clock granularity tolerance & decimal version regex V2026.5
        var temp = Directory.CreateTempSubdirectory("batch4-plastics-files-");
        try
        {
            string model = Path.Combine(temp.FullName, "housing.sldprt");
            File.WriteAllText(model, "dummy");
            var files = new PlasticsStudyFiles(model, "默认");
            Directory.CreateDirectory(files.Folder);

            var syncHeader = new byte[48];
            BitConverter.GetBytes(6).CopyTo(syncHeader, 40);
            BitConverter.GetBytes(Encoding.Unicode.GetByteCount(model)).CopyTo(syncHeader, 44);
            File.WriteAllBytes(files.BaseName + ".sync", [.. syncHeader, .. Encoding.Unicode.GetBytes(model)]);
            File.WriteAllBytes(files.BaseName + ".MAL", gbk.GetBytes("   Product_Name = 通用材料 / 通用ABS | (note)\n   Material_Name = 模具钢\n"));
            File.WriteAllText(files.BaseName + ".BC3", "[Node_Elem_Info]\n10\n5\n[EOF]\n[Gate_Info]\n1 2\n[EOF]\n");
            File.WriteAllText(files.BaseName + ".KD3",
                "Filling stage results summary\nFilling stage has completed\nPost-filling stage has completed\n### Solid FILL-PACK V2026.5 Analysis has Completed ###\n");
            File.WriteAllText(files.BaseName + ".FR3", "fill");
            File.WriteAllText(files.BaseName + ".PR3", "pack");

            Check(files.Inputs().Polymer.Contains("通用ABS") && files.Inputs().Materials.Contains("模具钢"),
                "PlasticsStudyFiles reads GBK-encoded .MAL file cleanly");

            var submitted = DateTime.UtcNow;
            // Within 50ms tolerance (e.g. 25ms earlier due to filesystem timestamp granularity) -> Fresh
            var slightlyBefore = submitted.AddMilliseconds(-25);
            foreach (string ext in new[] { "KD3", "FR3", "PR3" })
                File.SetLastWriteTimeUtc(files.BaseName + "." + ext, slightlyBefore);

            var freshRes = files.Results("fp", submitted);
            Check(freshRes.Completed && freshRes.VerifiedThisRun,
                "PlasticsStudyFiles accepts V2026.5 footer and 50ms timestamp granularity tolerance");

            // Older than 50ms tolerance (e.g. 200ms earlier) -> NOT fresh
            File.SetLastWriteTimeUtc(files.BaseName + ".KD3", submitted.AddMilliseconds(-200));
            var staleRes = files.Results("fp", submitted);
            Check(staleRes.Completed && !staleRes.VerifiedThisRun,
                "PlasticsStudyFiles rejects report older than 50ms tolerance");
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        // 3. Multi-point .MAL Specific_Heat / Conductivity interpolation
        double? scalar = PlasticsStudyFiles.EvaluateMalThermalProperty([1, 2.4e7], 140.0);
        Check(scalar.HasValue && Math.Abs(scalar.Value - 2.4e7) < 1e-3,
            "EvaluateMalThermalProperty handles scalar (1 val)");

        double? interpC = PlasticsStudyFiles.EvaluateMalThermalProperty([3, 50, 1.6e7, 150, 2.0e7, 250, 2.4e7], 140.0);
        Check(interpC.HasValue && Math.Abs(interpC.Value - 1.96e7) < 1e-2,
            "EvaluateMalThermalProperty interpolates multi-point °C table at reference temperature");

        double? interpK = PlasticsStudyFiles.EvaluateMalThermalProperty([2, 3, 323.15, 1.6e7, 423.15, 2.0e7, 523.15, 2.4e7], 140.0);
        Check(interpK.HasValue && Math.Abs(interpK.Value - 1.96e7) < 1e-2,
            "EvaluateMalThermalProperty interpolates mode=2+N Kelvin table at reference temperature");
    }

    private static void TestPlasticsProcessFile()
    {
        var temp = Directory.CreateTempSubdirectory("batch4-prc-");
        try
        {
            const string prcContent =
                "[Flpk_ProcessData]\n" +
                "   Strc= 31001 Matd= 0 Valu= 1.500000 Sr1= 50001 Sr2= 2 | edit\n" +
                "   Strc= 31002 Matd= 0 Valu= 230.000000 Sr1= 0 Sr2= 0 | edit\n" +
                "   Strc= 31003 Matd= 0 Valu= 50.000000 Sr1= 0 Sr2= 0 | edit\n" +
                "   Strc= 31004 Matd= 0 Valu= 100.000000 Sr1= 0 Sr2= 0 | edit\n" +
                "[EOF]\n";

            // 1. UTF-16 LE BOM round-trip read + sync
            string srcUtf16 = Path.Combine(temp.FullName, "utf16.prc");
            string dstUtf16 = Path.Combine(temp.FullName, "utf16_out.prc");
            byte[] utf16Bytes = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(prcContent)];
            File.WriteAllBytes(srcUtf16, utf16Bytes);

            using var readReq = JsonDocument.Parse(JsonSerializer.Serialize(new { source = srcUtf16 }));
            var readElem = JsonSerializer.SerializeToElement(
                PlasticsProcessFile.Execute("prc_read", readReq.RootElement, requireAddIn: false));
            string sha = readElem.GetProperty("sha256").GetString()!;
            Check(readElem.GetProperty("sections")[0].GetProperty("31002").GetDecimal() == 230m,
                "PlasticsProcessFile reads UTF-16 LE BOM .PRC file");

            using var syncReq = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                source = srcUtf16,
                output = dstUtf16,
                sha256 = sha,
                section = 0,
                changes = new Dictionary<string, object>
                {
                    ["31002"] = new { expected = 230.0m, value = 245.5m }
                }
            }));
            var syncElem = JsonSerializer.SerializeToElement(
                PlasticsProcessFile.Execute("prc_sync", syncReq.RootElement, requireAddIn: false));
            byte[] outBytes = File.ReadAllBytes(dstUtf16);
            Check(outBytes.Length >= 2 && outBytes[0] == 0xFF && outBytes[1] == 0xFE
                && syncElem.GetProperty("sections")[0].GetProperty("31002").GetDecimal() == 245.5m,
                "PlasticsProcessFile preserves UTF-16 LE BOM and writes updated value on prc_sync");

            // Re-read the synced UTF-16 LE BOM file
            using var rereadReq = JsonDocument.Parse(JsonSerializer.Serialize(new { source = dstUtf16 }));
            var rereadElem = JsonSerializer.SerializeToElement(
                PlasticsProcessFile.Execute("prc_read", rereadReq.RootElement, requireAddIn: false));
            Check(rereadElem.GetProperty("sections")[0].GetProperty("31002").GetDecimal() == 245.5m,
                "PlasticsProcessFile re-reads synced UTF-16 LE BOM .PRC accurately");

            // 2. Write verification failure automatically closes stream and deletes corrupt output file
            string badOut = Path.Combine(temp.FullName, "corrupt_out.prc");
            bool threw = false;
            try
            {
                PlasticsProcessFile.WriteAndVerifyOutput(badOut, utf16Bytes, _ => false);
            }
            catch (IOException)
            {
                threw = true;
            }
            Check(threw && !File.Exists(badOut),
                "PlasticsProcessFile deletes corrupt output file when write readback verification fails");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void TestUtilitiesDimensionFormatting()
    {
        var dims1 = new Dictionary<string, (double SystemValue, int DimType)>(StringComparer.OrdinalIgnoreCase)
        {
            ["D1@Boss1"] = (0.025, 0),            // linear: 25 mm
            ["D2@Sketch1"] = (Math.PI / 4.0, 1),  // angular: 45 deg
            ["D1@LPattern1"] = (6.0, 2)           // integer count: 6 count (NOT 6000 mm)
        };
        var formatted = JsonSerializer.SerializeToElement(UtilitiesDimensionFormatter.FormatDimensions(dims1));
        var countDim = formatted.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "D1@LPattern1");
        var linearDim = formatted.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "D1@Boss1");
        var angleDim = formatted.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "D2@Sketch1");

        Check(countDim.GetProperty("value").GetDouble() == 6.0 && countDim.GetProperty("unit").GetString() == "count",
            "Utilities FormatDimensions preserves integer DimType==2 value with unit count");
        Check(linearDim.GetProperty("value").GetDouble() == 25.0 && linearDim.GetProperty("unit").GetString() == "mm",
            "Utilities FormatDimensions formats linear DimType==0 as mm");
        Check(Math.Abs(angleDim.GetProperty("value").GetDouble() - 45.0) < 1e-6 && angleDim.GetProperty("unit").GetString() == "deg",
            "Utilities FormatDimensions formats angular DimType==1 as deg");

        var dims2 = new Dictionary<string, (double SystemValue, int DimType)>(StringComparer.OrdinalIgnoreCase)
        {
            ["D1@Boss1"] = (0.030, 0),
            ["D2@Sketch1"] = (Math.PI / 4.0, 1),
            ["D1@LPattern1"] = (8.0, 2),
            ["D2@CirPattern1"] = (4.0, 2)
        };
        var diffs = JsonSerializer.SerializeToElement(UtilitiesDimensionFormatter.DiffDimensions(dims1, dims2));
        var countChanged = diffs.EnumerateArray().Single(x => x.GetProperty("dimension").GetString() == "D1@LPattern1");
        var countAdded = diffs.EnumerateArray().Single(x => x.GetProperty("dimension").GetString() == "D2@CirPattern1");
        Check(countChanged.GetProperty("before").GetDouble() == 6.0
            && countChanged.GetProperty("after").GetDouble() == 8.0
            && countChanged.GetProperty("delta").GetDouble() == 2.0
            && countChanged.GetProperty("unit").GetString() == "count",
            "Utilities DiffDimensions reports integer count delta without multiplying by 1000");
        Check(countAdded.GetProperty("after").GetDouble() == 4.0
            && countAdded.GetProperty("unit").GetString() == "count",
            "Utilities DiffDimensions reports added integer count dimension with unit count");
    }

    private static void TestDrawingLogic()
    {
        // 1. Standard view name mapping resilient to custom views and arbitrary array ordering
        string[] customFirstChinese = ["MyCustomA", "MyCustomB", "*上视", "*等轴测", "*前视", "*右视"];
        Check(DrawingLogic.ResolveModelViewName("*Front", customFirstChinese) == "*前视",
            "DrawingLogic maps *Front to *前视 regardless of GetModelViewNames index");
        Check(DrawingLogic.ResolveModelViewName("*Isometric", customFirstChinese) == "*等轴测",
            "DrawingLogic maps *Isometric to *等轴测 regardless of index");
        Check(DrawingLogic.ResolveModelViewName("MyCustomB", customFirstChinese) == "MyCustomB",
            "DrawingLogic preserves exact custom view name");
        Check(DrawingLogic.ResolveModelViewName("Top", customFirstChinese) == "*上视",
            "DrawingLogic maps unstarred Top to localized *上视");

        // 2. Case-insensitive label duplicate check
        Check(DrawingLogic.HasDuplicateViewLabel(["A", "B1"], "a"),
            "DrawingViews label check treats 'a' and 'A' as duplicates");
        Check(DrawingLogic.HasDuplicateViewLabel(["A", "b1"], "B1"),
            "DrawingViews label check treats 'B1' and 'b1' as duplicates");
        Check(!DrawingLogic.HasDuplicateViewLabel(["A", "B1"], "C"),
            "DrawingViews label check allows distinct label 'C'");

        // 3. View rotation coordinate transform (90 deg CCW)
        var (vx0, vy0) = DrawingLogic.SheetToViewPoint(0.15, 0.12, 0.10, 0.10, 0.5, 0.0);
        Check(Math.Abs(vx0 - 0.10) < 1e-12 && Math.Abs(vy0 - 0.04) < 1e-12,
            "DrawingViews SheetToViewPoint matches identity at angle=0");

        // Rotated +90° CCW: sheet offset (+0, +0.05) at scale 0.5 -> view (+0.10, 0)
        var (vx90, vy90) = DrawingLogic.SheetToViewPoint(0.10, 0.15, 0.10, 0.10, 0.5, Math.PI / 2.0);
        Check(Math.Abs(vx90 - 0.10) < 1e-12 && Math.Abs(vy90) < 1e-12,
            "DrawingViews SheetToViewPoint accounts for +90° view rotation");

        // 4. BOM template follows current SOLIDWORKS language
        var temp = Directory.CreateTempSubdirectory("batch4-bom-lang-");
        try
        {
            string zhDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "chinese-simplified")).FullName;
            string enDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "english")).FullName;
            string zhTpl = Path.Combine(zhDir, "bom-standard.sldbomtbt");
            string enTpl = Path.Combine(enDir, "bom-standard.sldbomtbt");
            File.WriteAllText(zhTpl, "zh");
            File.WriteAllText(enTpl, "en");

            Check(string.Equals(DrawingLogic.ResolveBomTemplate(null, "english", temp.FullName), enTpl, StringComparison.OrdinalIgnoreCase),
                "DrawingAnnotation BOM template prefers english when SW language is english");
            Check(string.Equals(DrawingLogic.ResolveBomTemplate(null, "chinese-simplified", temp.FullName), zhTpl, StringComparison.OrdinalIgnoreCase),
                "DrawingAnnotation BOM template prefers chinese-simplified when SW language is chinese-simplified");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
