using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SolidworksMcp;

static class Batch5BTests
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Batch5BTests FAILED: " + name);
        Console.WriteLine($"PASS {name}");
    }

    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "SolidworksMcp", "SwTools.cs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("无法从测试输出目录向上定位仓库根目录。");
    }

    public static void Run()
    {
        TestSustainabilityRealXlsxAndSafeXml();
        TestScanFitConeOrthogonalResidualAndPointedApex();
        TestMotionAngleUnwrapping();
        TestCostingCustomCostOverrideAndBucklingPairing();
        TestNativeSettingsIntComparison();
        TestFlowOrderIndependenceAndDrawingRejection();
        TestSwToolsContractAndQuietEvents();
    }

    // 1. Sustainability real OOXML .xlsx + SafeXml DTD/XXE prohibition
    static void TestSustainabilityRealXlsxAndSafeXml()
    {
        var tempDir = Directory.CreateTempSubdirectory("sw-batch5b-xlsx-");
        try
        {
            string xlsxPath = Path.Combine(tempDir.FullName, "lca-report.xlsx");
            var rows = new SustainabilityXlsxStage[]
            {
                new("Material", 1.25, 18.5, 0.0042, 0.00051),
                new("Manufacturing", 0.48, 7.2, 0.0019, 0.00022),
                new("Transportation", 0.12, 1.8, 0.0006, 0.00009),
                new("Use", 0.0, 0.0, 0.0, 0.0),
                new("EndOfLife", 0.05, 0.6, 0.0002, 0.00003),
                new("Total", 1.90, 28.1, 0.0069, 0.00085),
            };
            SustainabilityXlsx.WriteMinimalXlsx(
                xlsxPath,
                "Bracket.SLDPRT",
                "part",
                "1060 Alloy",
                0.1296,
                "asia",
                "asia",
                "milled",
                rows);

            byte[] raw = File.ReadAllBytes(xlsxPath);
            // Must be ZIP PK signature, never plain-text CSV with renamed extension
            Check(raw.Length > 200 && raw[0] == (byte)'P' && raw[1] == (byte)'K',
                "Sustainability .xlsx starts with real ZIP PK header (not fake CSV)");

            string[] requiredParts =
            [
                "[Content_Types].xml",
                "_rels/.rels",
                "xl/workbook.xml",
                "xl/_rels/workbook.xml.rels",
                "xl/worksheets/sheet1.xml"
            ];

            using (var zip = ZipFile.OpenRead(xlsxPath))
            {
                var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
                Check(requiredParts.All(entryNames.Contains),
                    "Sustainability .xlsx contains all 5 required OOXML parts");

                foreach (var part in requiredParts)
                {
                    using var stream = zip.GetEntry(part)!.Open();
                    var doc = SafeXml.LoadStream(stream);
                    Check(doc.Root != null, $"Sustainability .xlsx part {part} parses cleanly via SafeXml");
                }

                using var sheetStream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var sheetDoc = SafeXml.LoadStream(sheetStream);
                XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                var textValues = sheetDoc.Descendants(ns + "t").Select(e => e.Value).ToList();
                var numericValues = sheetDoc.Descendants(ns + "v").Select(e => e.Value).ToList();
                Check(textValues.Contains("Stage")
                    && textValues.Contains("Material")
                    && textValues.Contains("Total")
                    && textValues.Contains("Bracket.SLDPRT")
                    && textValues.Contains("1060 Alloy")
                    && numericValues.Any(v => v == "1.9")
                    && numericValues.Any(v => v == "28.1"),
                    "Sustainability .xlsx worksheet preserves headers, stage rows, Total, and metadata");
            }

            // SafeXml MUST block DTD / XXE payload both from string and from file
            const string xxeXml = """
                <?xml version="1.0" encoding="utf-8"?>
                <!DOCTYPE root [
                  <!ENTITY secret SYSTEM "file:///C:/Windows/win.ini">
                ]>
                <root>&secret;</root>
                """;
            string xxePath = Path.Combine(tempDir.FullName, "xxe.xml");
            File.WriteAllText(xxePath, xxeXml, Encoding.UTF8);

            bool blockedParse = false;
            try { SafeXml.Parse(xxeXml); }
            catch (XmlException) { blockedParse = true; }
            Check(blockedParse, "SafeXml.Parse prohibits DTD / XXE DOCTYPE declarations");

            bool blockedFile = false;
            try { SafeXml.LoadFile(xxePath); }
            catch (XmlException) { blockedFile = true; }
            Check(blockedFile, "SafeXml.LoadFile prohibits DTD / XXE DOCTYPE declarations");
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { }
        }
    }

    // 2. ScanFit cone orthogonal distance (divided by sqrt(1 + slope^2)) + pointed apex allowed
    static void TestScanFitConeOrthogonalResidualAndPointedApex()
    {
        // 45-degree cone (slope = 1.0 => sqrt(1 + slope^2) = sqrt(2))
        // Add symmetric +/-delta radial perturbation on opposite rings so fitted slope stays ~1.0
        // and orthogonal distance to surface is delta / sqrt(2).
        const double delta = 0.2;
        var pts = new List<ScanPoint>();
        var indices = new List<int>();
        double[] zs = [10, 20, 30, 40];
        const int segs = 24;
        for (int zi = 0; zi < zs.Length; zi++)
        {
            double z = zs[zi];
            for (int k = 0; k < segs; k++)
            {
                double a = 2 * Math.PI * k / segs;
                double perturb = (k % 2 == 0 ? 1.0 : -1.0) * delta;
                double r = z + perturb; // true cone r(z) = z => slope = 1.0
                pts.Add(new ScanPoint(r * Math.Cos(a), r * Math.Sin(a), z));
            }
        }
        for (int zi = 0; zi < zs.Length - 1; zi++)
        {
            int b0 = zi * segs;
            int b1 = (zi + 1) * segs;
            for (int k = 0; k < segs; k++)
            {
                int kn = (k + 1) % segs;
                indices.AddRange([b0 + k, b0 + kn, b1 + k, b0 + kn, b1 + kn, b1 + k]);
            }
        }
        var coneMesh = new ScanMesh(pts.ToArray(), indices.ToArray());
        var fit45 = ScanFit.Fit(coneMesh, "cone", [0, 0, 1]);
        double expectedOrtho = delta / Math.Sqrt(2.0);
        Check(Math.Abs(fit45.RmsMm - expectedOrtho) < 1e-4
            && Math.Abs(fit45.MaxErrorMm - expectedOrtho) < 1e-4,
            $"ScanFit 45-deg cone orthogonal residual equals delta/sqrt(2) ({fit45.RmsMm:F6} vs {expectedOrtho:F6})");

        // Pointed cone with true sharp apex at z=0 (r=0) and base at z=20 (r=10, slope=0.5)
        var apexPts = new List<ScanPoint> { new(0, 0, 0) };
        var apexIdx = new List<int>();
        double[] apexZs = [5, 10, 15, 20];
        for (int zi = 0; zi < apexZs.Length; zi++)
        {
            double z = apexZs[zi];
            double r = 0.5 * z;
            for (int k = 0; k < segs; k++)
            {
                double a = 2 * Math.PI * k / segs;
                apexPts.Add(new ScanPoint(r * Math.Cos(a), r * Math.Sin(a), z));
            }
        }
        for (int k = 0; k < segs; k++)
        {
            int kn = (k + 1) % segs;
            apexIdx.AddRange([0, 1 + k, 1 + kn]);
        }
        for (int zi = 0; zi < apexZs.Length - 1; zi++)
        {
            int b0 = 1 + zi * segs;
            int b1 = 1 + (zi + 1) * segs;
            for (int k = 0; k < segs; k++)
            {
                int kn = (k + 1) % segs;
                apexIdx.AddRange([b0 + k, b0 + kn, b1 + k, b0 + kn, b1 + kn, b1 + k]);
            }
        }
        var pointedCone = ScanFit.Fit(new ScanMesh(apexPts.ToArray(), apexIdx.ToArray()), "cone", [0, 0, 1]);
        Check(pointedCone.Shape == "cone"
            && pointedCone.RadiusMm!.Value <= 1e-6
            && Math.Abs(pointedCone.EndRadiusMm!.Value - 10.0) < 1e-6
            && pointedCone.MaxErrorMm < 1e-8,
            "ScanFit allows pointed sharp-apex cone (rLo ~ 0, rHi = 10 mm)");

        // Truly degenerate double-nappe hourglass crossing r < 0 meaningfully must still be rejected
        var degPts = new List<ScanPoint>();
        var degIdx = new List<int>();
        double[] degZs = [-10, -5, 5, 10];
        for (int zi = 0; zi < degZs.Length; zi++)
        {
            double z = degZs[zi];
            double r = z < 0 ? 1.0 : 12.0; // forces linear fit r(z) to go strongly negative at z=-10
            for (int k = 0; k < segs; k++)
            {
                double a = 2 * Math.PI * k / segs;
                degPts.Add(new ScanPoint(r * Math.Cos(a), r * Math.Sin(a), z));
            }
        }
        for (int zi = 0; zi < degZs.Length - 1; zi++)
        {
            int b0 = zi * segs;
            int b1 = (zi + 1) * segs;
            for (int k = 0; k < segs; k++)
            {
                int kn = (k + 1) % segs;
                degIdx.AddRange([b0 + k, b0 + kn, b1 + k, b0 + kn, b1 + kn, b1 + k]);
            }
        }
        bool rejectedDeg = false;
        try { ScanFit.Fit(new ScanMesh(degPts.ToArray(), degIdx.ToArray()), "cone", [0, 0, 1]); }
        catch (ArgumentException) { rejectedDeg = true; }
        Check(rejectedDeg, "ScanFit still rejects genuinely degenerate cone with strongly negative end radius");
    }

    // 3. Motion angle unwrapping across +/-180 deg discontinuity
    static void TestMotionAngleUnwrapping()
    {
        double[] wrapped = [160, 175, -170, -155, -140];
        var unwrapped = EngineeringMath.UnwrapAnglesDeg(wrapped);
        double[] expected = [160, 175, 190, 205, 220];
        Check(unwrapped.Length == expected.Length
            && unwrapped.Zip(expected).All(p => Math.Abs(p.First - p.Second) < 1e-12),
            "Motion UnwrapAnglesDeg removes +180 -> -180 wraparound jump continuously");

        double[] reverseWrapped = [-165, -178, 170, 155];
        var reverseUnwrapped = EngineeringMath.UnwrapAnglesDeg(reverseWrapped);
        double[] expectedRev = [-165, -178, -190, -205];
        Check(reverseUnwrapped.Zip(expectedRev).All(p => Math.Abs(p.First - p.Second) < 1e-12),
            "Motion UnwrapAnglesDeg removes -180 -> +180 wraparound jump continuously");

        double[] times = [0.0, 0.1, 0.2, 0.3, 0.4];
        var omega = EngineeringMath.DifferentiateAnglesDeg(times, wrapped);
        Check(omega.All(w => Math.Abs(w - 150.0) < 1e-9),
            "Motion DifferentiateAnglesDeg yields steady 150 deg/s across +/-180 crossing without spike");

        var vecUnwrapped = EngineeringMath.UnwrapAngleVectorsDeg([
            [170, -170, 10],
            [-175, 175, 25],
            [-160, 160, 40]
        ]);
        Check(Math.Abs(vecUnwrapped[2][0] - 200.0) < 1e-9
            && Math.Abs(vecUnwrapped[2][1] - (-200.0)) < 1e-9
            && Math.Abs(vecUnwrapped[2][2] - 40.0) < 1e-9,
            "Motion UnwrapAngleVectorsDeg unwraps all 3 Euler axes independently");
    }

    // 4. Costing customCostOverride boundary + Simulation buckling pairing disambiguation
    static void TestCostingCustomCostOverrideAndBucklingPairing()
    {
        double mfg = EngineeringMath.ResolveCustomCostOverrideManufacturing(100.0, 35.0, 10.0, 5.0);
        Check(Math.Abs(mfg - 50.0) < 1e-9,
            "Costing customCostOverride above floor computes exact positive manufacturing cost");

        double exactFloorMfg = EngineeringMath.ResolveCustomCostOverrideManufacturing(50.0, 35.0, 10.0, 5.0);
        Check(Math.Abs(exactFloorMfg) < 1e-9,
            "Costing customCostOverride equal to floor yields 0 manufacturing cost");

        bool rejectedBelowFloor = false;
        try { EngineeringMath.ResolveCustomCostOverrideManufacturing(40.0, 35.0, 10.0, 5.0); }
        catch (ArgumentException ex) { rejectedBelowFloor = ex.Message.Contains("固定成本下限"); }
        Check(rejectedBelowFloor,
            "Costing customCostOverride below material+setup+tooling rejects instead of negative mfg or sum mismatch");

        bool rejectedNegative = false;
        try { EngineeringMath.ResolveCustomCostOverrideManufacturing(-1.0, 0.0, 0.0, 0.0); }
        catch (ArgumentOutOfRangeException) { rejectedNegative = true; }
        Check(rejectedNegative, "Costing customCostOverride rejects negative values");

        // Simulation buckling: real factor 1.0 in [1.0, 2.5] MUST NOT be treated as [modeIdx=1, factor=2.5]
        Check(!EngineeringMath.IsBucklingFactorArrayPaired([1.0, 2.5], expectedModeCount: 2),
            "Simulation buckling [1.0, 2.5] with modeCount=2 is NOT misclassified as paired");
        Check(!EngineeringMath.IsBucklingFactorArrayPaired([1.0, 2.5], expectedModeCount: null),
            "Simulation buckling [1.0, 2.5] with unknown modeCount is NOT misclassified as paired");
        Check(EngineeringMath.IsBucklingFactorArrayPaired([1.0, 1.0, 2.0, 2.5], expectedModeCount: 2),
            "Simulation buckling [1, 1.0, 2, 2.5] with modeCount=2 IS recognized as paired");
        Check(EngineeringMath.IsBucklingFactorArrayPaired([1.0, 1.8, 2.0, 3.4, 3.0, 5.2], expectedModeCount: null),
            "Simulation buckling multi-pair [1,f1,2,f2,3,f3] IS recognized as paired");
    }

    // 5. NativeSettings int value unchanged does not falsely report modified
    static void TestNativeSettingsIntComparison()
    {
        int meshLevel = 4;
        int writeCount = 0;
        var settings = new Dictionary<string, NativeSettings.Setting>
        {
            ["meshLevel"] = new(() => meshLevel, v => { writeCount++; meshLevel = (int)v; })
        };

        using (var sameDoc = JsonDocument.Parse("""{"meshLevel":{"expected":4,"value":4}}"""))
        {
            var res = NativeSettings.Apply(settings, sameDoc.RootElement, () => { });
            Check(Equals(res["meshLevel"], 4) && writeCount == 0,
                "NativeSettings.Apply accepts unchanged int setting without false-positive changed error or redundant write");
        }

        using (var updateDoc = JsonDocument.Parse("""{"meshLevel":{"expected":4,"value":6}}"""))
        {
            var res = NativeSettings.Apply(settings, updateDoc.RootElement, () => { });
            Check(Equals(res["meshLevel"], 6) && meshLevel == 6 && writeCount == 1,
                "NativeSettings.Apply updates int setting cleanly and verifies readback");
        }

        bool rejectedFloat = false;
        using (var floatDoc = JsonDocument.Parse("""{"meshLevel":{"expected":6,"value":6.5}}"""))
        {
            try { NativeSettings.Apply(settings, floatDoc.RootElement, () => { }); }
            catch (ArgumentOutOfRangeException) { rejectedFloat = true; }
        }
        Check(rejectedFloat && meshLevel == 6,
            "NativeSettings.Apply rejects fractional double for int setting");
    }

    // 6. FlowEngine static pressure order independence + drawing document rejection
    static void TestFlowOrderIndependenceAndDrawingRejection()
    {
        var geometry = new FlowGeometryMetrics("part", 0, 0, 0, .04, .04, .2, .04, .04, .2,
            .00032, .00025, .035, .02, .2, Math.PI * .0001, .01257, .0016, .01, [0, 0, 1], null, "fixture");

        var pA = new FlowProjectState("orderA", FlowProjectSettings.CreateDefault() with { Fluid = "Water" });
        pA.BoundaryConditions.Add(new("p_low", FlowBcKind.StaticPressure, 101325.0, null, null, null, []));
        pA.BoundaryConditions.Add(new("p_high", FlowBcKind.StaticPressure, 105325.0, null, null, null, []));

        var pB = new FlowProjectState("orderB", FlowProjectSettings.CreateDefault() with { Fluid = "Water" });
        pB.BoundaryConditions.Add(new("p_high", FlowBcKind.StaticPressure, 105325.0, null, null, null, []));
        pB.BoundaryConditions.Add(new("p_low", FlowBcKind.StaticPressure, 101325.0, null, null, null, []));

        var rA = JsonSerializer.SerializeToElement(
            FlowHydraulicThermalSolver.Solve("fixture", pA, geometry, FlowNativeProbeResult.Local, true, false));
        var rB = JsonSerializer.SerializeToElement(
            FlowHydraulicThermalSolver.Solve("fixture", pB, geometry, FlowNativeProbeResult.Local, true, false));

        var fA = rA.GetProperty("flow");
        var fB = rB.GetProperty("flow");
        Check(Math.Abs(fA.GetProperty("massFlowKgS").GetDouble() - fB.GetProperty("massFlowKgS").GetDouble()) < 1e-12
            && Math.Abs(fA.GetProperty("pressureDropPa").GetDouble() - fB.GetProperty("pressureDropPa").GetDouble()) < 1e-9
            && Math.Abs(fA.GetProperty("inletPressurePa").GetDouble() - fB.GetProperty("inletPressurePa").GetDouble()) < 1e-9
            && Math.Abs(fA.GetProperty("outletPressurePa").GetDouble() - fB.GetProperty("outletPressurePa").GetDouble()) < 1e-9
            && fA.GetProperty("pressureDropPa").GetDouble() > 0,
            "FlowEngine StaticPressure boundary order independence produces identical mass flow and positive dP");

        var drawingGeo = geometry with { DocumentType = "drawing" };
        bool rejectedDrawing = false;
        try
        {
            FlowHydraulicThermalSolver.Solve("fixture", pA, drawingGeo, FlowNativeProbeResult.Local, true, false);
        }
        catch (ArgumentException ex)
        {
            rejectedDrawing = ex.Message.Contains("工程图");
        }
        Check(rejectedDrawing, "FlowEngine explicitly rejects drawing documents (swDocDRAWING)");
    }

    // 7. SwTools / SwTools.Workflows / SwTools.Plastics contract assertions (4B + no SP5.2 hardcoding + quietEvents)
    static void TestSwToolsContractAndQuietEvents()
    {
        string root = FindRepoRoot();
        string swTools = File.ReadAllText(Path.Combine(root, "src", "SolidworksMcp", "SwTools.cs"), Encoding.UTF8);
        string swWorkflows = File.ReadAllText(Path.Combine(root, "src", "SolidworksMcp", "SwTools.Workflows.cs"), Encoding.UTF8);
        string swPlastics = File.ReadAllText(Path.Combine(root, "src", "SolidworksMcp", "SwTools.Plastics.cs"), Encoding.UTF8);

        Check(!swTools.Contains("SP5.2", StringComparison.OrdinalIgnoreCase)
            && !swWorkflows.Contains("SP5.2", StringComparison.OrdinalIgnoreCase)
            && !swPlastics.Contains("SP5.2", StringComparison.OrdinalIgnoreCase),
            "SwTools*.cs contains zero hardcoded SP5.2 / SW 2026 SP5.2 strings");

        // Decision 4B: sw_drawing_annotation MUST NOT carry Destructive = true
        var annotAttrMatch = Regex.Match(swWorkflows, @"\[McpServerTool\([^\]]*Name\s*=\s*""sw_drawing_annotation""[^\]]*\)\]");
        Check(annotAttrMatch.Success && !annotAttrMatch.Value.Contains("Destructive", StringComparison.OrdinalIgnoreCase),
            "Decision 4B: sw_drawing_annotation is NOT marked Destructive = true");

        // Also confirm tool-schema.json reflects no SP5.2 hardcoding and sw_drawing_annotation is not destructive
        string schemaText = File.ReadAllText(Path.Combine(root, "docs", "tool-schema.json"), Encoding.UTF8);
        Check(!schemaText.Contains("SP5.2", StringComparison.OrdinalIgnoreCase),
            "docs/tool-schema.json contains zero hardcoded SP5.2 strings");
        using var schemaDoc = JsonDocument.Parse(schemaText);
        var tools = schemaDoc.RootElement.GetProperty("tools").EnumerateArray().ToList();
        var annotTool = tools.First(t => t.GetProperty("name").GetString() == "sw_drawing_annotation");
        bool annotDestructive = annotTool.TryGetProperty("annotations", out var ann)
            && ann.TryGetProperty("destructiveHint", out var dh)
            && dh.ValueKind == JsonValueKind.True;
        Check(!annotDestructive, "docs/tool-schema.json confirms sw_drawing_annotation has no destructiveHint=true");

        // Verify precise quietEvents configuration on all 7 tools
        Check(swTools.Contains("""is not ("read" or "status" or "list")""", StringComparison.Ordinal),
            "SwTools.cs configures quietEvents on sw_simulation_setup");
        Check(swWorkflows.Contains("""is not ("machines" or "read" or "library" or "tools" or "stock" or "operations" or "verify")""", StringComparison.Ordinal),
            "SwTools.Workflows.cs configures quietEvents on sw_cam");
        Check(swWorkflows.Contains("""is not ("status" or "results")""", StringComparison.Ordinal),
            "SwTools.Workflows.cs configures quietEvents on sw_dfmxpress");
        int readQuietCount = Regex.Matches(swWorkflows, @"quietEvents:\s*!string\.Equals\(action\?\.Trim\(\),\s*""read""").Count;
        Check(readQuietCount == 4,
            $"SwTools.Workflows.cs configures action != read quietEvents on all 4 tools (drawing, drawing_annotation, inspection_project, flow_project; found {readQuietCount})");
    }
}
