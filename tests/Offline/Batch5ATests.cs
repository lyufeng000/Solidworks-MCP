using System.Text.Json.Nodes;
using SolidworksMcp;
using SolidworksMcp.Cli;

static class Batch5ATests
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Batch5ATests FAILED: " + name);
        Console.WriteLine($"PASS {name}");
    }

    sealed class FakeBatch5ATools
    {
        public static void EdgesStub(string document, string[] edges, string? text = null, string? query = null, bool flagBool = false) { }
    }

    static ToolDescriptor MakeEdgesTool()
    {
        var method = typeof(FakeBatch5ATools).GetMethod(nameof(FakeBatch5ATools.EdgesStub))!;
        var parameters = ToolRegistry.BuildMethodParameters(method, "sw_edges_stub")
            .Select(p => p.Name == "document" ? p with { Aliases = ["--doc"] } : p)
            .ToArray();
        return new ToolDescriptor(
            Group: "feature",
            Action: "edges-stub",
            LegacyName: "sw_edges_stub",
            ShortSummary: "edges stub",
            Description: "edges stub",
            ReadOnly: false,
            Destructive: false,
            Method: method,
            Parameters: parameters);
    }

    public static async Task Run()
    {
        var edgesTool = MakeEdgesTool();
        ToolRegistry.RegisterOfflineTools([edgesTool]);

        TestCliArgParserNoCommaSplitAndAliasConflicts(edgesTool);
        TestHasHelpFlag(edgesTool);
        await TestBatchEngineCancellationAndCaseConsistency(edgesTool);
        TestCliDoctorCoreVsOptional();
        TestNativeApiCatalogLazyAndWhitelist();
        TestSkillManagerAutoCodexAndAtomicUpdate();
    }

    static void TestCliArgParserNoCommaSplitAndAliasConflicts(ToolDescriptor tool)
    {
        // 1. Single string[] value containing commas MUST remain 1 element (2A)
        const string commaPath = @"C:\dir,1\sub,2\a.sldprt";
        var parsedSingle = CliArgParser.ParseForTool(tool, ["--document", "sw:1", "--edges", commaPath]);
        var boundSingle = CliArgParser.BindToMethodArguments(tool, parsedSingle.Args, CancellationToken.None);
        var arrSingle = boundSingle[1] as string[];
        Check(arrSingle != null && arrSingle.Length == 1 && arrSingle[0] == commaPath,
            "CliArgParser preserves comma-containing single string[] CLI value as 1 element");

        // Single string in --json for string[] also preserves commas
        var parsedJsonSingle = CliArgParser.ParseForTool(tool, [
            "--json", """{"document":"sw:1","edges":"C:\\dir,1\\a.sldprt"}"""
        ]);
        var boundJsonSingle = CliArgParser.BindToMethodArguments(tool, parsedJsonSingle.Args, CancellationToken.None);
        var arrJsonSingle = boundJsonSingle[1] as string[];
        Check(arrJsonSingle != null && arrJsonSingle.Length == 1 && arrJsonSingle[0] == @"C:\dir,1\a.sldprt",
            "CliArgParser preserves comma-containing single string[] JSON value as 1 element");

        // 2. JSON array syntax supports multiple elements (even with commas inside items)
        var parsedJsonArr = CliArgParser.ParseForTool(tool, [
            "--document", "sw:1", "--edges", """["e,1","e,2","e3"]"""
        ]);
        var boundJsonArr = CliArgParser.BindToMethodArguments(tool, parsedJsonArr.Args, CancellationToken.None);
        var arrJson = boundJsonArr[1] as string[];
        Check(arrJson != null && arrJson.SequenceEqual(["e,1", "e,2", "e3"]),
            "CliArgParser parses JSON array for string[] without mangling inner commas");

        // 3. Repeated flags build multi-element string[]
        var parsedRep = CliArgParser.ParseForTool(tool, [
            "--document", "sw:1", "--edges", "e,1", "--edges", "e,2"
        ]);
        var boundRep = CliArgParser.BindToMethodArguments(tool, parsedRep.Args, CancellationToken.None);
        var arrRep = boundRep[1] as string[];
        Check(arrRep != null && arrRep.SequenceEqual(["e,1", "e,2"]),
            "CliArgParser parses repeated flags for string[] accurately");

        // 4. Same JSON object alias conflict {"doc":"a","document":"b"} and {"flagBool":true,"flag_bool":false} are rejected
        bool aliasConflictRejected = false;
        try
        {
            CliArgParser.ParseForTool(tool, [
                "--json", """{"doc":"sw:1","document":"sw:2","edges":["e1"]}"""
            ]);
        }
        catch (CliArgumentException ex)
        {
            aliasConflictRejected = ex.Message.Contains("别名冲突");
        }
        Check(aliasConflictRejected, "CliArgParser rejects explicit alias conflict within same JSON object");

        bool snakeCamelConflictRejected = false;
        try
        {
            CliArgParser.ParseForTool(tool, [
                "--json", """{"document":"sw:1","edges":["e1"],"flagBool":true,"flag_bool":false}"""
            ]);
        }
        catch (CliArgumentException ex)
        {
            snakeCamelConflictRejected = ex.Message.Contains("别名冲突");
        }
        Check(snakeCamelConflictRejected, "CliArgParser rejects camel/snake alias conflict within same JSON object");

        // 5. Same JSON object duplicate key {"document":"a","document":"b"} throws CliArgumentException
        bool dupKeyRejected = false;
        try
        {
            CliArgParser.ParseForTool(tool, [
                "--json", """{"document":"sw:1","document":"sw:2","edges":["e1"]}"""
            ]);
        }
        catch (CliArgumentException)
        {
            dupKeyRejected = true;
        }
        Check(dupKeyRejected, "CliArgParser rejects exact duplicate JSON key with CliArgumentException");

        // 6. CLI flag overriding --json remains supported
        var parsedOverride = CliArgParser.ParseForTool(tool, [
            "--json", """{"document":"sw:1","edges":["e1"]}""", "--doc", "sw:2"
        ]);
        Check(parsedOverride.Args["document"]!.GetValue<string>() == "sw:2",
            "CliArgParser allows explicit CLI flag to override --json base value");

        // 7. Scalar CLI alias conflict (--doc a --document b) is rejected
        bool cliAliasRejected = false;
        try
        {
            CliArgParser.ParseForTool(tool, ["--doc", "sw:1", "--document", "sw:2", "--edges", "e1"]);
        }
        catch (CliArgumentException)
        {
            cliAliasRejected = true;
        }
        Check(cliAliasRejected, "CliArgParser rejects conflicting scalar CLI aliases");
    }

    static void TestHasHelpFlag(ToolDescriptor tool)
    {
        Check(!CliArgParser.HasHelpFlag(tool, ["--document", "sw:1", "--text", "-h"]),
            "HasHelpFlag does not hijack --text \"-h\"");
        Check(!CliArgParser.HasHelpFlag(tool, ["--document", "sw:1", "--query", "--help"]),
            "HasHelpFlag does not hijack --query \"--help\"");
        Check(!CliArgParser.HasHelpFlag(tool, ["--flag-bool", "true", "--text", "--help"]),
            "HasHelpFlag respects bool literal then value flag containing --help");
        Check(CliArgParser.HasHelpFlag(tool, ["--document", "sw:1", "--text", "-h", "--help"]),
            "HasHelpFlag detects real --help after value flag");
        Check(CliArgParser.HasHelpFlag(tool, ["--flag-bool", "-h"]),
            "HasHelpFlag detects -h following bare boolean switch");
        Check(CliArgParser.HasHelpFlag(tool, ["-h"]),
            "HasHelpFlag detects top-level -h");
        Check(CliArgParser.HasHelpFlag(tool, ["--help"]),
            "HasHelpFlag detects top-level --help");
    }

    static async Task TestBatchEngineCancellationAndCaseConsistency(ToolDescriptor tool)
    {
        // 1. OperationCanceledException must propagate instead of being swallowed into failed step JSON
        var batchForCancel = JsonNode.Parse("""
            [
              { "id": "s1", "cmd": "feature edges-stub", "args": { "document": "sw:1", "edges": ["e1"] } }
            ]
            """)!;
        using var cts = new CancellationTokenSource();
        bool canceledPropagated = false;
        try
        {
            await BatchEngine.ExecuteAsync(
                batchForCancel,
                cwd: null,
                invoker: (_, _, _, token) =>
                {
                    cts.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, new JsonObject(), null, null));
                },
                ct: cts.Token);
        }
        catch (OperationCanceledException)
        {
            canceledPropagated = true;
        }
        Check(canceledPropagated, "BatchEngine propagates OperationCanceledException without swallowing");

        // 2. Unified case-insensitive matching across require and $ref (both step IDs and field names)
        var batchCase = JsonNode.Parse("""
            {
              "steps": [
                {
                  "id": "DocStep",
                  "cmd": "feature edges-stub",
                  "args": { "document": "sw:1", "edges": ["e1"] },
                  "require": {
                    "constrainedstatus": 3,
                    "Metrics.VolumeMm3": { "value": 100.0, "absTol": 0.05 }
                  }
                },
                {
                  "id": "UseStep",
                  "cmd": "feature edges-stub",
                  "args": {
                    "document": "$docstep.DocumentHandle",
                    "edges": ["$DOCSTEP.firstedge"]
                  },
                  "require": { "DONE": true }
                }
              ]
            }
            """)!;

        string? receivedDoc = null;
        string? receivedEdge = null;
        var (ok, payload) = await BatchEngine.ExecuteAsync(
            batchCase,
            cwd: null,
            invoker: (_, args, _, _) =>
            {
                if (args["document"]!.GetValue<string>() == "sw:1")
                {
                    var d1 = new JsonObject
                    {
                        ["documentHandle"] = "sw:99",
                        ["firstEdge"] = "edge:42",
                        ["constrainedStatus"] = 3,
                        ["metrics"] = new JsonObject { ["volumeMm3"] = 100.02 }
                    };
                    return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, d1, null, new JsonObject { ["ok"] = true, ["data"] = d1.DeepClone() }));
                }
                receivedDoc = args["document"]!.GetValue<string>();
                receivedEdge = args["edges"]![0]!.GetValue<string>();
                var d2 = new JsonObject { ["done"] = true };
                return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, d2, null, new JsonObject { ["ok"] = true, ["data"] = d2.DeepClone() }));
            },
            ct: CancellationToken.None);

        Check(ok && payload["completed"]!.GetValue<int>() == 2
            && receivedDoc == "sw:99" && receivedEdge == "edge:42",
            "BatchEngine consistently ignores case for both require paths and $ref step/field names");
    }

    static void TestCliDoctorCoreVsOptional()
    {
        static CliDoctor.InteropProbe[] MakeInterops(
            string? missingCore = null,
            string? wrongCore = null,
            string? missingOptional = null,
            string? wrongOptional = null)
        {
            var list = new List<CliDoctor.InteropProbe>();
            foreach (var name in CliDoctor.CoreInterops)
            {
                bool exists = name != missingCore;
                bool match = exists && name != wrongCore;
                list.Add(new(name, true, $@"C:\SW\api\redist\{name}", exists, match ? "34.5.2.604" : (exists ? "33.5.0.0" : null), match));
            }
            foreach (var name in CliDoctor.OptionalInterops)
            {
                bool exists = name != missingOptional;
                bool match = exists && name != wrongOptional;
                list.Add(new(name, false, $@"C:\SW\api\redist\{name}", exists, match ? "34.5.2.604" : (exists ? "33.5.0.0" : null), match));
            }
            return list.ToArray();
        }

        static CliDoctor.BridgeProbe[] MakeBridges(string? missingBridge = null) =>
            CliDoctor.BridgeDlls.Select(b => new CliDoctor.BridgeProbe(b, $@"C:\App\server\{b}", b != missingBridge)).ToArray();

        static CliDoctor.DoctorProbeInput MakeBase(
            CliDoctor.InteropProbe[]? interops = null,
            CliDoctor.BridgeProbe[]? bridges = null,
            bool swExeExists = true,
            int? swFileMajor = 34,
            string? clsidTarget = "{666aaee2-7a21-40fc-b768-2078840a88c3}",
            bool comMatches = true) =>
            new(
                IsWinX64: true,
                TargetYear: 2026,
                TargetMajor: 34,
                ResolvedSwDir: @"C:\SW",
                SwExePath: @"C:\SW\SLDWORKS.exe",
                SwExeExists: swExeExists,
                SwFileVersion: swFileMajor.HasValue ? $"{swFileMajor}.5.2.0604" : null,
                SwFileMajor: swFileMajor,
                ClsidTarget: clsidTarget,
                ClsidDefault: clsidTarget,
                Clsid2025: null,
                Clsid2026: clsidTarget,
                ComLocalServerRaw: @"C:\SW\SLDWORKS.exe",
                ComLocalServerPath: comMatches ? @"C:\SW\SLDWORKS.exe" : @"C:\SW2025\SLDWORKS.exe",
                ComLocalServerExists: true,
                ComLocalServerMatchesInstallDir: comMatches,
                ComInprocServerPath: null,
                ComInprocServerMismatch: false,
                Interops: interops ?? MakeInterops(),
                Bridges: bridges ?? MakeBridges());

        var allOk = CliDoctor.Evaluate(MakeBase());
        Check(allOk.Passed && allOk.CoreInteropsPassed && allOk.BridgesPassed && allOk.FileMajorMatches
            && allOk.Errors.Count == 0 && allOk.Warnings.Count == 0,
            "CliDoctor passes cleanly when all core, optional, bridges, version, and COM match");

        // Optional Interop missing -> passed=true with warning
        var optMissing = CliDoctor.Evaluate(MakeBase(interops: MakeInterops(missingOptional: "SolidWorks.Interop.fworks.dll")));
        Check(optMissing.Passed && optMissing.OptionalMissingCount == 1 && optMissing.Errors.Count == 0 && optMissing.Warnings.Count == 1,
            "CliDoctor reports warning without failing passed when optional Interop is missing");

        // Cross-version mixed optional Interop -> passed=false
        var optMismatch = CliDoctor.Evaluate(MakeBase(interops: MakeInterops(wrongOptional: "SolidWorks.Interop.fworks.dll")));
        Check(!optMismatch.Passed && optMismatch.OptionalMismatchCount == 1 && optMismatch.Errors.Any(e => e.Contains("跨版本混装")),
            "CliDoctor fails passed when optional Interop has mismatched major version");

        // Core 9 Interop missing -> passed=false
        var coreMissing = CliDoctor.Evaluate(MakeBase(interops: MakeInterops(missingCore: "SolidWorks.Interop.cosworks.dll")));
        Check(!coreMissing.Passed && !coreMissing.CoreInteropsPassed,
            "CliDoctor fails passed when any of the 9 core Interops is missing");

        // Bridge DLL missing -> passed=false
        var bridgeMissing = CliDoctor.Evaluate(MakeBase(bridges: MakeBridges(missingBridge: "SolidworksMcp.NativeBridge.dll")));
        Check(!bridgeMissing.Passed && !bridgeMissing.BridgesPassed,
            "CliDoctor fails passed when a required bridge DLL is missing");

        // SLDWORKS.exe file major mismatch -> passed=false
        var badExeMajor = CliDoctor.Evaluate(MakeBase(swFileMajor: 33));
        Check(!badExeMajor.Passed && !badExeMajor.FileMajorMatches,
            "CliDoctor fails passed when SLDWORKS.exe file major does not match target 34");

        // COM LocalServer32 pointing to different directory -> passed=false
        var badComDir = CliDoctor.Evaluate(MakeBase(comMatches: false));
        Check(!badComDir.Passed && badComDir.Errors.Any(e => e.Contains("LocalServer32")),
            "CliDoctor fails passed when COM LocalServer32 points outside ResolvedSwDir");

        // Missing target COM registration -> passed=false
        var missingCom = CliDoctor.Evaluate(MakeBase(clsidTarget: null));
        Check(!missingCom.Passed && missingCom.Errors.Any(e => e.Contains("SldWorks.Application.34")),
            "CliDoctor fails passed when target SW 2026 COM ProgID is missing");

        Check(CliDoctor.ExtractExecutablePathFromRegistryValue("\"C:\\Program Files\\SW\\SLDWORKS.exe\" /Automation")!
            .EndsWith("SLDWORKS.exe", StringComparison.OrdinalIgnoreCase),
            "CliDoctor parses quoted LocalServer32 command cleanly");
    }

    static void TestNativeApiCatalogLazyAndWhitelist()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "sw-catalog-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var corpRoot = Path.Combine(tempRoot, "SOLIDWORKS Corp");
            var swDir = Path.Combine(corpRoot, "SOLIDWORKS");
            var camDir = Path.Combine(corpRoot, "SOLIDWORKS CAM");
            var flowDir = Path.Combine(corpRoot, "SOLIDWORKS Flow Simulation", "binCFW");
            var plasticsDir = Path.Combine(corpRoot, "SOLIDWORKS Plastics");
            var vizBrokenDir = Path.Combine(corpRoot, "SOLIDWORKS Visualize", "Plugins", "sp.x", "code", "bin");
            var sharedDir = Path.Combine(tempRoot, "Common Files", "SOLIDWORKS Shared");
            var sysDir = Path.Combine(tempRoot, "System32");

            foreach (var d in new[] { swDir, camDir, flowDir, plasticsDir, vizBrokenDir, sharedDir, sysDir })
                Directory.CreateDirectory(d);

            File.WriteAllBytes(Path.Combine(swDir, "sldworks.tlb"), [1]);
            File.WriteAllBytes(Path.Combine(swDir, "sldfuncfeat.dll"), [1]);
            File.WriteAllBytes(Path.Combine(camDir, "camworks.tlb"), [1]);
            File.WriteAllBytes(Path.Combine(camDir, "cwaddinu.dll"), [1]);
            File.WriteAllBytes(Path.Combine(flowDir, "floworks.tlb"), [1]);
            File.WriteAllBytes(Path.Combine(plasticsDir, "SimpoeWorks.dll"), [1]);
            File.WriteAllBytes(Path.Combine(vizBrokenDir, "CATCloudEditorIDLItfTypeLib.tlb"), [1]);
            File.WriteAllBytes(Path.Combine(sharedDir, "dimxpert.tlb"), [1]);
            File.WriteAllBytes(Path.Combine(sharedDir, "swdocumentmgr.dll"), [1]);
            File.WriteAllBytes(Path.Combine(sysDir, "nikcommonapi2.dll"), [1]);

            int loadCount = 0;
            var store = new NativeApiCatalog.CatalogStore(
                installDir: swDir,
                sharedDir: sharedDir,
                systemDir: sysDir,
                metadataLoader: cand =>
                {
                    loadCount++;
                    return new NativeApiCatalog.Entry(cand.Name, cand.Source, Guid.NewGuid(), "34.0", 0, 10, null);
                });

            // 1. Lazy before access
            Check(!store.IsIndexLoaded && loadCount == 0,
                "NativeApiCatalog.CatalogStore performs zero work before first query");

            // 2. Reading index discovers files without loading any COM typelib metadata
            var candidates = store.Candidates;
            Check(store.IsIndexLoaded && loadCount == 0 && store.LoadedMetadataCount == 0,
                "NativeApiCatalog index discovery does not eagerly invoke LoadTypeLibEx");

            // 3. Excludes broken CATCloudEditorIDLItfTypeLib.tlb
            Check(!candidates.Values.Any(c => c.Source.Contains("CATCloudEditorIDLItfTypeLib.tlb", StringComparison.OrdinalIgnoreCase)),
                "NativeApiCatalog excludes broken CATCloudEditorIDLItfTypeLib.tlb");

            // 4. Discovers core PE whitelist and Common Files SOLIDWORKS Shared
            Check(candidates.ContainsKey("camworks")
                && candidates.ContainsKey("pe:SOLIDWORKS Plastics/SimpoeWorks.dll")
                && candidates.ContainsKey("pe:SOLIDWORKS CAM/cwaddinu.dll")
                && candidates.ContainsKey("pe:SOLIDWORKS/sldfuncfeat.dll")
                && candidates.ContainsKey("tlb:SOLIDWORKS Shared/dimxpert.tlb")
                && candidates.ContainsKey("pe:SOLIDWORKS Shared/swdocumentmgr.dll")
                && candidates.ContainsKey("nikcommonapi2"),
                "NativeApiCatalog discovers core PE whitelist, SOLIDWORKS Shared, and nikcommonapi2");

            // 5. All Sources are clean unified relative paths with forward slashes (no drive letters)
            Check(candidates.Values.All(c => !c.Source.Contains(':') && !c.Source.Contains('\\') && !Path.IsPathFullyQualified(c.Source))
                && candidates["nikcommonapi2"].Source == "Flow/nikcommonapi2.dll"
                && candidates["tlb:SOLIDWORKS Shared/dimxpert.tlb"].Source == "SOLIDWORKS Shared/dimxpert.tlb"
                && candidates["pe:SOLIDWORKS Shared/swdocumentmgr.dll"].Source == "SOLIDWORKS Shared/swdocumentmgr.dll",
                "NativeApiCatalog normalizes all Source paths to relative paths without drive letters");

            // 6. Querying single entry only loads that 1 entry (true per-entry lazy loading)
            var single = store.GetEntry("camworks");
            Check(single != null && loadCount == 1 && store.LoadedMetadataCount == 1,
                "NativeApiCatalog lazily loads metadata for a single queried library only");

            // Repeated lookup hits cache
            var singleAgain = store.GetEntry("camworks");
            Check(singleAgain == single && loadCount == 1,
                "NativeApiCatalog caches loaded entry metadata");

            // AvailableEntries loads remaining entries
            var all = store.AvailableEntries();
            Check(all.Length == candidates.Count && loadCount == candidates.Count,
                "NativeApiCatalog.AvailableEntries loads all remaining entries on demand");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    static void TestSkillManagerAutoCodexAndAtomicUpdate()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "sw-skill-5a-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var srcDir = Path.Combine(tempRoot, "src");
            var fakeHome = Path.Combine(tempRoot, "home");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "SKILL.md"), "---\nname: solidworks\nmetadata:\n  version: \"1.1.1\"\n---\n# v1\n");

            // 1. Both Antigravity plugin AND Codex host present -> auto MUST still include codex (not skip Codex)
            var agyPlugin = Path.Combine(fakeHome, ".gemini", "config", "plugins", "solidworks", "skills", "solidworks");
            CliSkillManager.MirrorSkillDirectory(srcDir, agyPlugin);
            Directory.CreateDirectory(Path.Combine(fakeHome, ".codex"));

            var targets = CliSkillManager.ResolveTargetDirectories(fakeHome, "auto", forUninstall: false);
            Check(targets.Count == 1 && targets[0].Host == "codex",
                "CliSkillManager auto installs Codex when both Antigravity plugin and .codex host exist");

            // 2. Atomic update keeps .sw-managed.sha256 intact and managed ownership preserved
            var codexTarget = targets[0].Path;
            Check(CliSkillManager.SyncDirectory(srcDir, codexTarget) == "installed",
                "CliSkillManager installs managed Codex copy cleanly");
            File.WriteAllText(Path.Combine(srcDir, "SKILL.md"), "---\nname: solidworks\nmetadata:\n  version: \"1.2.0\"\n---\n# v2\n");
            Check(CliSkillManager.SyncDirectory(srcDir, codexTarget) == "updated"
                && File.Exists(Path.Combine(codexTarget, ".sw-managed.sha256"))
                && CliSkillManager.ReadVersion(codexTarget) == "1.2.0",
                "CliSkillManager updates managed skill atomically while preserving receipt");

            // 3. IsReparseLink distinguishes real files from real NTFS junctions
            var realFile = new FileInfo(Path.Combine(codexTarget, "SKILL.md"));
            Check(!CliSkillManager.IsReparseLink(realFile),
                "CliSkillManager.IsReparseLink returns false for regular files");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
