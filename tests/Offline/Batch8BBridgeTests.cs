using System.Text.Json;
using System.Text.Json.Nodes;
using SolidworksMcp;
using SolidworksMcp.Cli;

static class Batch8BBridgeTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception($"Batch8BBridgeTests FAIL: {message}");
        Console.WriteLine($"PASS Batch8B {message}");
    }

    sealed class FakeBatchTools
    {
        public static void NewDocStub(string kind = "part") { }
        public static void ExtrudeStub(string document, double depthMm = 10.0) { }
    }

    static ToolDescriptor MakeTool(string group, string action, string legacy, string methodName, bool readOnly = false)
    {
        var method = typeof(FakeBatchTools).GetMethod(methodName)!;
        var parameters = ToolRegistry.BuildMethodParameters(method, legacy);
        return new ToolDescriptor(
            Group: group,
            Action: action,
            LegacyName: legacy,
            ShortSummary: methodName,
            Description: methodName,
            ReadOnly: readOnly,
            Destructive: false,
            Method: method,
            Parameters: parameters);
    }

    internal static async Task Run()
    {
        TestShadowCopyAndCleanup();
        TestProtocolVersionValidation();
        TestAutoDrawingSpecValidation();
        TestBridgeParameterValidation();
        await TestBatchAtomicUndoAsync();
        TestCliDoctorThreeBridgesAndRegistry91();
    }

    static void TestShadowCopyAndCleanup()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"batch8b-shadow-{Guid.NewGuid():N}");
        string sourceDir = Path.Combine(tempRoot, "server");
        string shadowRoot = Path.Combine(tempRoot, "bridge-shadow");
        Directory.CreateDirectory(sourceDir);
        try
        {
            string sourceDll = Path.Combine(sourceDir, BridgeAddinHost.BridgeDllName);
            File.WriteAllBytes(sourceDll, "fake-bridge-v1-bytes"u8.ToArray());

            // Invalid hash rejected
            bool badHashRejected = false;
            try { _ = BridgeAddinHost.BuildShadowDllPath(shadowRoot, "xyz"); }
            catch (ArgumentException) { badHashRejected = true; }
            Check(badHashRejected, "BuildShadowDllPath rejects non-8-hex hash");

            // First Shadow-Copy creates <shadowRoot>\<sha8>\SolidworksMcp.BridgeAddin.<sha8>.dll
            var first = BridgeAddinHost.EnsureShadowCopy(sourceDll, shadowRoot);
            Check(first.Copied
                && first.Sha8.Length == 8
                && File.Exists(first.ShadowPath)
                && first.ShadowPath.EndsWith(
                    Path.Combine(first.Sha8, $"SolidworksMcp.BridgeAddin.{first.Sha8}.dll"),
                    StringComparison.OrdinalIgnoreCase),
                "EnsureShadowCopy creates hashed shadow DLL path on first run");

            // Second call with identical file is idempotent (Copied=false)
            var second = BridgeAddinHost.EnsureShadowCopy(sourceDll, shadowRoot);
            Check(!second.Copied && second.ShadowPath == first.ShadowPath && second.Sha256 == first.Sha256,
                "EnsureShadowCopy skips redundant copy when shadow size and SHA-256 match");

            // Updated DLL gets a distinct hash folder without overwriting old copy
            File.WriteAllBytes(sourceDll, "fake-bridge-v2-bytes-updated"u8.ToArray());
            var third = BridgeAddinHost.EnsureShadowCopy(sourceDll, shadowRoot);
            Check(third.Copied && third.Sha8 != first.Sha8 && File.Exists(third.ShadowPath) && File.Exists(first.ShadowPath),
                "EnsureShadowCopy isolates upgraded DLL under new SHA-8 folder");

            // Create a locked stale directory to verify safe skipping on IOException
            string lockedStaleDir = Path.Combine(shadowRoot, "deadbeef");
            Directory.CreateDirectory(lockedStaleDir);
            string lockedFile = Path.Combine(lockedStaleDir, "SolidworksMcp.BridgeAddin.deadbeef.dll");
            File.WriteAllBytes(lockedFile, [0x01, 0x02, 0x03]);

            using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var cleanup = BridgeAddinHost.CleanupStaleShadowCopies(shadowRoot, third.Sha256);
                Check(cleanup.RemovedDirectories == 1
                    && !Directory.Exists(Path.GetDirectoryName(first.ShadowPath)!)
                    && Directory.Exists(Path.GetDirectoryName(third.ShadowPath)!)
                    && cleanup.SkippedLockedDirectories == 1
                    && Directory.Exists(lockedStaleDir),
                    "CleanupStaleShadowCopies removes unlocked stale dirs, keeps active hash, and skips locked dirs safely");
            }

            // Once unlocked, stale directory cleans up cleanly
            var cleanupAfter = BridgeAddinHost.CleanupStaleShadowCopies(shadowRoot, third.Sha8);
            Check(cleanupAfter.RemovedDirectories == 1 && !Directory.Exists(lockedStaleDir),
                "CleanupStaleShadowCopies deletes previously locked dir once released");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    static void TestProtocolVersionValidation()
    {
        string validJson = """
            {
              "ok": true,
              "protocolMajor": 1,
              "protocolMinor": 0,
              "version": "1.0.0.0",
              "processId": 4242,
              "trackingCookie": 77,
              "capabilities": ["inspection","scan_mesh","legacy_motion","brep_summary","assembly_transforms","undo_marker","tracking","auto_drawing"]
            }
            """;
        var parsed = BridgeAddinHost.ParseAndValidateProtocolInfo(validJson, expectedProcessId: 4242);
        Check(parsed.ProtocolMajor == 1
            && parsed.ProtocolMinor == 0
            && parsed.ProcessId == 4242
            && parsed.TrackingCookie == 77
            && parsed.Capabilities.Length == 8
            && parsed.Capabilities.Contains("auto_drawing"),
            "ParseAndValidateProtocolInfo accepts protocolMajor=1 and extracts trackingCookie & capabilities");

        // RegisterTrackingDefinition returns 0-based valid cookies; missing cookie defaults to -1
        var parsedZeroCookie = BridgeAddinHost.ParseAndValidateProtocolInfo(
            """{"ok":true,"protocolMajor":1,"protocolMinor":0,"processId":4242,"trackingCookie":0}""",
            expectedProcessId: 4242);
        Check(parsedZeroCookie.TrackingCookie == 0,
            "ParseAndValidateProtocolInfo preserves valid 0-based trackingCookie");
        var parsedMissingCookie = BridgeAddinHost.ParseAndValidateProtocolInfo(
            """{"ok":true,"protocolMajor":1,"protocolMinor":0,"processId":4242}""",
            expectedProcessId: 4242);
        Check(parsedMissingCookie.TrackingCookie == -1,
            "ParseAndValidateProtocolInfo defaults missing trackingCookie to -1 sentinel");

        // Reject incompatible protocolMajor != 1
        foreach (int badMajor in new[] { 0, 2, 99 })
        {
            bool rejected = false;
            try
            {
                _ = BridgeAddinHost.ParseAndValidateProtocolInfo(
                    $$"""{"ok":true,"protocolMajor":{{badMajor}},"protocolMinor":0,"processId":4242}""",
                    expectedProcessId: 4242);
            }
            catch (InvalidOperationException ex)
            {
                rejected = ex.Message.Contains("protocolMajor", StringComparison.Ordinal);
            }
            Check(rejected, $"ParseAndValidateProtocolInfo rejects protocolMajor={badMajor}");
        }

        // Reject mismatched PID
        bool pidRejected = false;
        try { _ = BridgeAddinHost.ParseAndValidateProtocolInfo(validJson, expectedProcessId: 9999); }
        catch (InvalidOperationException) { pidRejected = true; }
        Check(pidRejected, "ParseAndValidateProtocolInfo rejects mismatched processId");

        // Reject ok=false error envelope
        bool errRejected = false;
        try { _ = BridgeAddinHost.ParseAndValidateProtocolInfo("""{"ok":false,"error":"bridge disconnected"}"""); }
        catch (InvalidOperationException ex) { errRejected = ex.Message.Contains("bridge disconnected", StringComparison.Ordinal); }
        Check(errRejected, "ParseAndValidateProtocolInfo propagates ok=false error");
    }

    static void TestAutoDrawingSpecValidation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"batch8b-autodrw-{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            string partPath = Path.Combine(tempDir, "Bracket.SLDPRT");
            File.WriteAllBytes(partPath, [0x01, 0x02]);
            string tplPath = Path.Combine(tempDir, "a3.drwdot");
            File.WriteAllBytes(tplPath, [0x03, 0x04]);

            // Reject confirm=false
            bool noConfirm = false;
            try { _ = BridgeAddinHost.BuildAutoDrawingSpec(partPath, "Default", outDir, null, null, confirm: false); }
            catch (ArgumentException) { noConfirm = true; }
            Check(noConfirm, "auto_generate rejects confirm=false");

            // Reject missing saveFolder
            bool badFolder = false;
            try { _ = BridgeAddinHost.BuildAutoDrawingSpec(partPath, "Default", Path.Combine(tempDir, "missing"), null, null, confirm: true); }
            catch (ArgumentException) { badFolder = true; }
            Check(badFolder, "auto_generate rejects nonexistent saveFolder");

            // Reject invalid drawing standard
            bool badStd = false;
            try { _ = BridgeAddinHost.BuildAutoDrawingSpec(partPath, "Default", outDir, "MARS_STD", null, confirm: true); }
            catch (ArgumentException) { badStd = true; }
            Check(badStd, "auto_generate rejects unsupported drawingStandard");

            // Valid default spec assembly
            var defSpec = BridgeAddinHost.BuildAutoDrawingSpec(partPath, "Default", outDir, null, null, confirm: true);
            using (var doc = JsonDocument.Parse(defSpec.SpecJson))
            {
                var root = doc.RootElement;
                var comp = root.GetProperty("components")[0];
                Check(defSpec.ExpectedOutputPath == Path.Combine(outDir, "Bracket.slddrw")
                    && comp.GetProperty("name").GetString() == "Bracket"
                    && comp.GetProperty("drwFileName").GetString() == "Bracket"
                    && comp.GetProperty("compRep").GetString() == "Default"
                    && comp.GetProperty("filePath").GetString() == partPath
                    && root.GetProperty("saveFolder").GetString() == outDir
                    && root.GetProperty("settings").GetProperty("use_settings").GetString() == "Default",
                    "auto_generate builds valid default AutoGenDrawingMergedSpec JSON with stem-only drwFileName");
            }

            // Custom settings (standard BSI -> BS + template)
            var customSpec = BridgeAddinHost.BuildAutoDrawingSpec(partPath, "Machined", outDir, "bsi", tplPath, confirm: true);
            using (var doc = JsonDocument.Parse(customSpec.SpecJson))
            {
                var settings = doc.RootElement.GetProperty("settings");
                Check(customSpec.NormalizedStandard == "BS"
                    && settings.GetProperty("use_settings").GetString() == "Custom"
                    && settings.GetProperty("drawing_standard").GetString() == "BS"
                    && settings.GetProperty("template_file").GetString() == tplPath,
                    "auto_generate builds Custom settings with normalized drawing_standard and template_file");
            }

            // Reject when target .slddrw already exists
            File.WriteAllBytes(defSpec.ExpectedOutputPath, [0x09]);
            bool existingRejected = false;
            try { _ = BridgeAddinHost.BuildAutoDrawingSpec(partPath, "Default", outDir, null, null, confirm: true); }
            catch (ArgumentException ex) { existingRejected = ex.Message.Contains("已存在", StringComparison.Ordinal); }
            Check(existingRejected, "auto_generate refuses to overwrite existing .slddrw");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static void TestBridgeParameterValidation()
    {
        // undo_step range 1..20
        Check(BridgeAddinHost.ValidateUndoSteps(1) == 1 && BridgeAddinHost.ValidateUndoSteps(20) == 20,
            "ValidateUndoSteps accepts boundary values 1 and 20");
        foreach (int bad in new[] { -1, 0, 21, 100 })
        {
            bool rejected = false;
            try { _ = BridgeAddinHost.ValidateUndoSteps(bad); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, $"ValidateUndoSteps rejects out-of-range steps={bad}");
        }

        // topoType enum mapping
        Check(BridgeAddinHost.ResolveTrackingTopoTypes("vertex").SequenceEqual([1])
            && BridgeAddinHost.ResolveTrackingTopoTypes("edge").SequenceEqual([2])
            && BridgeAddinHost.ResolveTrackingTopoTypes("face").SequenceEqual([4])
            && BridgeAddinHost.ResolveTrackingTopoTypes("body").SequenceEqual([6])
            && BridgeAddinHost.ResolveTrackingTopoTypes("all").SequenceEqual([6, 4, 2, 1])
            && BridgeAddinHost.ResolveTrackingTopoTypes(null).SequenceEqual([6, 4, 2, 1]),
            "ResolveTrackingTopoTypes maps body/face/edge/vertex/all to exact swTopoEntity_e values");

        bool badTopo = false;
        try { _ = BridgeAddinHost.ResolveTrackingTopoTypes("sketch"); }
        catch (ArgumentException) { badTopo = true; }
        Check(badTopo, "ResolveTrackingTopoTypes rejects unsupported topoType");

        // Write operations require confirm=true
        foreach (var writeOp in new[] { "undo_begin", "undo_finish", "undo_step", "undo_marker" })
        {
            bool rejected = false;
            try
            {
                _ = BridgeAddinHost.ValidateBridgeParameters(writeOp, "sw:1", confirm: false, steps: 1,
                    entity: null, trackingId: null, topoType: "all", limit: 100);
            }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, $"sw_bridge action={writeOp} rejects confirm=false");

            string accepted = BridgeAddinHost.ValidateBridgeParameters(writeOp, "sw:1", confirm: true, steps: 2,
                entity: null, trackingId: null, topoType: "all", limit: 100);
            Check(accepted == writeOp, $"sw_bridge action={writeOp} accepts confirm=true with document");
        }

        // Read-only actions work without confirm
        Check(BridgeAddinHost.ValidateBridgeParameters("status", null, false, 1, null, null, "all", 100) == "status"
            && BridgeAddinHost.ValidateBridgeParameters("undo_events", null, false, 1, null, null, "all", 50) == "undo_events",
            "sw_bridge status and undo_events work without confirm or document");

        // Tracking validations
        bool trackMissingId = false;
        try { _ = BridgeAddinHost.ValidateBridgeParameters("track_set", "sw:1", false, 1, "sw:2", trackingId: 0, "all", 100); }
        catch (ArgumentException) { trackMissingId = true; }
        Check(trackMissingId, "sw_bridge track_set rejects non-positive trackingId");

        Check(BridgeAddinHost.ValidateBridgeParameters("track_find", "sw:1", false, 1, null, trackingId: 101, "face", 100) == "track_find",
            "sw_bridge track_find accepts document + trackingId + face topoType");
    }

    static async Task TestBatchAtomicUndoAsync()
    {
        var newDocTool = MakeTool("doc", "new", "sw_document_new", nameof(FakeBatchTools.NewDocStub));
        var extrudeTool = MakeTool("feature", "extrude", "sw_extrude", nameof(FakeBatchTools.ExtrudeStub));
        ToolRegistry.RegisterOfflineTools([newDocTool, extrudeTool]);

        // 1. Default atomicUndo omitted -> hooks never invoked, payload has no atomicUndo key
        int beginCalls = 0, finishCalls = 0;
        var hooks = new BatchEngine.BatchUndoHooks(
            BeginUndoAsync: (doc, _) => { beginCalls++; return Task.FromResult(true); },
            FinishUndoAsync: (doc, name, _) => { finishCalls++; return Task.FromResult(true); });

        var defaultBatch = JsonNode.Parse("""
            {
              "steps": [
                { "id": "d", "cmd": "doc new", "args": { "kind": "part" } },
                { "id": "e", "cmd": "feature extrude", "args": { "document": "$d.document", "depthMm": 15 } }
              ]
            }
            """)!;
        var (okDefault, payloadDefault) = await BatchEngine.ExecuteAsync(defaultBatch, null, (tool, _, _, _) =>
            Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>(
                (true, new JsonObject { ["document"] = "sw:sess:1" }, null, null)),
            CancellationToken.None, hooks);
        Check(okDefault && beginCalls == 0 && finishCalls == 0 && !payloadDefault.ContainsKey("atomicUndo"),
            "BatchEngine keeps atomicUndo=false by default with zero undo hook calls");

        // 2. atomicUndo=true starts once on first modeling step and finishes cleanly in finally
        string? beganDoc = null, finishedDoc = null, finishedName = null;
        var trackHooks = new BatchEngine.BatchUndoHooks(
            BeginUndoAsync: (doc, _) => { beginCalls++; beganDoc = doc; return Task.FromResult(true); },
            FinishUndoAsync: (doc, name, _) => { finishCalls++; finishedDoc = doc; finishedName = name; return Task.FromResult(true); });

        var atomicBatch = JsonNode.Parse("""
            {
              "atomicUndo": true,
              "steps": [
                { "id": "d", "cmd": "doc new", "args": { "kind": "part" } },
                { "id": "e1", "cmd": "feature extrude", "args": { "document": "$d.document", "depthMm": 10 } },
                { "id": "e2", "cmd": "feature extrude", "args": { "document": "$d.document", "depthMm": 20 } }
              ]
            }
            """)!;
        var (okAtomic, payloadAtomic) = await BatchEngine.ExecuteAsync(atomicBatch, null, (tool, _, _, _) =>
            Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>(
                (true, new JsonObject { ["document"] = "sw:sess:42" }, null, null)),
            CancellationToken.None, trackHooks);
        Check(okAtomic
            && beginCalls == 1 && finishCalls == 1
            && beganDoc == "sw:sess:42" && finishedDoc == "sw:sess:42"
            && finishedName == "SolidworksMcp.Batch"
            && payloadAtomic["atomicUndo"]?.GetValue<bool>() == true
            && payloadAtomic["atomicUndoRecorded"]?.GetValue<bool>() == true
            && payloadAtomic["atomicUndoFinished"]?.GetValue<bool>() == true,
            "BatchEngine atomicUndo=true begins once on first modeling step and finishes cleanly");

        // 3. atomicUndo=true still finishes cleanly when a step fails, without masking failure
        beginCalls = 0; finishCalls = 0;
        var (okFail, payloadFail) = await BatchEngine.ExecuteAsync(atomicBatch, null, (tool, args, _, _) =>
        {
            if (tool.FullCommand == "doc new")
                return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, new JsonObject { ["document"] = "sw:sess:99" }, null, null));
            if (args["depthMm"]!.GetValue<double>() > 15)
                return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((false, null, "simulated extrude failure", null));
            return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, new JsonObject { ["ok"] = true }, null, null));
        }, CancellationToken.None, trackHooks);
        Check(!okFail
            && payloadFail["failedStep"]?.GetValue<string>() == "e2"
            && beginCalls == 1 && finishCalls == 1
            && payloadFail["atomicUndoFinished"]?.GetValue<bool>() == true,
            "BatchEngine atomicUndo=true closes undo object on step failure without masking error");

        // 4. Reject non-boolean atomicUndo and duplicate atomicUndo / atomic_undo at preflight
        foreach (var badJson in new[]
        {
            """{"atomicUndo":"yes","steps":[{"id":"d","cmd":"doc new"}]}""",
            """{"atomicUndo":true,"atomic_undo":false,"steps":[{"id":"d","cmd":"doc new"}]}"""
        })
        {
            bool rejected = false;
            try
            {
                await BatchEngine.ExecuteAsync(JsonNode.Parse(badJson)!, null,
                    (_, _, _, _) => throw new Exception("should not run"), CancellationToken.None);
            }
            catch (CliArgumentException) { rejected = true; }
            Check(rejected, "BatchEngine preflight rejects invalid or duplicate atomicUndo option");
        }
    }

    static void TestCliDoctorThreeBridgesAndRegistry91()
    {
        // CliDoctor enforces all 3 bridge DLLs
        Check(CliDoctor.BridgeDlls.Length == 3
            && CliDoctor.BridgeDlls.Contains("SolidworksMcp.InspectionBridge.dll")
            && CliDoctor.BridgeDlls.Contains("SolidworksMcp.NativeBridge.dll")
            && CliDoctor.BridgeDlls.Contains("SolidworksMcp.BridgeAddin.dll"),
            "CliDoctor.BridgeDlls enforces all 3 required bridge assemblies");

        var interops = CliDoctor.CoreInterops
            .Select(n => new CliDoctor.InteropProbe(n, true, $@"C:\SW\api\redist\{n}", true, "34.5.2.604", true))
            .Concat(CliDoctor.OptionalInterops
                .Select(n => new CliDoctor.InteropProbe(n, false, $@"C:\SW\api\redist\{n}", true, "34.5.2.604", true)))
            .ToArray();

        CliDoctor.BridgeProbe[] MakeBridges(string? missing) =>
            CliDoctor.BridgeDlls
                .Select(b => new CliDoctor.BridgeProbe(b, $@"C:\App\server\{b}", b != missing))
                .ToArray();

        CliDoctor.DoctorProbeInput MakeInput(string? missingBridge) => new(
            IsWinX64: true,
            TargetYear: 2026,
            TargetMajor: 34,
            ResolvedSwDir: @"C:\SW",
            SwExePath: @"C:\SW\SLDWORKS.exe",
            SwExeExists: true,
            SwFileVersion: "34.5.2.604",
            SwFileMajor: 34,
            ClsidTarget: "{666aaee2-7a21-40fc-b768-2078840a88c3}",
            ClsidDefault: "{666aaee2-7a21-40fc-b768-2078840a88c3}",
            Clsid2025: null,
            Clsid2026: "{666aaee2-7a21-40fc-b768-2078840a88c3}",
            ComLocalServerRaw: @"C:\SW\SLDWORKS.exe",
            ComLocalServerPath: @"C:\SW\SLDWORKS.exe",
            ComLocalServerExists: true,
            ComLocalServerMatchesInstallDir: true,
            ComInprocServerPath: null,
            ComInprocServerMismatch: false,
            Interops: interops,
            Bridges: MakeBridges(missingBridge));

        Check(CliDoctor.Evaluate(MakeInput(null)).Passed,
            "CliDoctor passes when all 3 bridge DLLs exist");

        foreach (var bridge in CliDoctor.BridgeDlls)
        {
            var eval = CliDoctor.Evaluate(MakeInput(bridge));
            Check(!eval.Passed && !eval.BridgesPassed && eval.Errors.Any(e => e.Contains(bridge, StringComparison.Ordinal)),
                $"CliDoctor blocks missing bridge DLL: {bridge}");
        }

        // ToolRegistry has 91 tools including sw_bridge -> doc bridge
        Check(ToolRegistry.LegacyMap.Count == 91,
            $"ToolRegistry.LegacyMap registers exactly 91 tools (actual={ToolRegistry.LegacyMap.Count})");
        Check(ToolRegistry.LegacyMap.TryGetValue("sw_bridge", out var mapped)
            && mapped.Group == "doc"
            && mapped.Action == "bridge",
            "ToolRegistry maps sw_bridge -> doc bridge");
        Check(ToolRegistry.LegacyMap.Values.Select(v => $"{v.Group} {v.Action}").Distinct(StringComparer.OrdinalIgnoreCase).Count() == 91,
            "All 91 ToolRegistry CLI commands are unique");
        Check(ToolRegistry.LegacyMap.Values.Count(v => v.Group == "doc") == 16,
            "doc command group contains exactly 16 tools after adding doc bridge");
    }
}
