using SolidworksMcp;
using Microsoft.Win32;

static class ReviewRegressionTests
{
    internal static void Run()
    {
        CheckInteractiveSession();
        foreach (var (tool, scope) in ActionSupport.Actions)
        {
            foreach (var name in scope.NotImplemented)
            {
                var rejection = ActionSupport.Rejection(tool, " " + name.ToUpperInvariant() + " ");
                if (rejection?["errorCode"]?.GetValue<string>() != "FEATURE_NOT_IMPLEMENTED" ||
                    rejection["sideEffects"]?.GetValue<bool>() != false || !rejection["error"]!.ToString().Contains("未实现"))
                    throw new Exception($"{tool}.{name} must reject before any side effects");
            }
            foreach (var name in scope.Implemented)
                if (ActionSupport.Rejection(tool, name) != null) throw new Exception($"{tool}.{name} must remain available");
        }
        if (OperatingSystem.IsWindows())
        {
            CheckArrayThreads();
            CheckIsolatedRegistration();
        }
        if (EngineeringMath.VolumeStatus(10,10,.1,false) != "unknown" ||
            EngineeringMath.VolumeStatus(10,10,.1,true) != "pass" ||
            EngineeringMath.Status(["unknown","pass"]) != "unknown" ||
            EngineeringMath.Status(["unknown","fail"]) != "fail") throw new Exception("volume validation");
        foreach (double g in new[] { -9.81, 0, 9.81 })
        {
            var metrics = new FlowGeometryMetrics("part", 0,0,0,.04,.04,.2,.04,.04,.2,.00032,.00025,.035,.02,
                .2,Math.PI*.0001,.01257,.0016,.01,[0,0,1],null,"fixture");
            var project = new FlowProjectState("water", FlowProjectSettings.CreateDefault()
                with { Fluid = "Water", Gravity = g != 0, GravityVectorMS2 = [0,0,g], ReferenceTemperatureK = 293.15 });
            project.BoundaryConditions.Add(new("in", FlowBcKind.InletMassFlow,.1,null,null,null,[]));
            project.BoundaryConditions.Add(new("out", FlowBcKind.StaticPressure,101325,null,null,null,[]));
            foreach (string key in new[] { "pressure_drop","velocity_x","velocity_z" })
                project.Goals.Add(new(key,FlowGoalScope.Global,FlowParseHelper.ParseGoalParameter(key),FlowGoalCalc.Average,[]));
            var solved = System.Text.Json.JsonSerializer.SerializeToElement(FlowHydraulicThermalSolver.Solve(
                "test", project, metrics, FlowNativeProbeResult.Local,true,false,30));
            var goals = solved.GetProperty("goals");
            double dp = goals[0].GetProperty("value").GetDouble();
            if (Math.Abs(dp - (17.8204 - g * 998.2 * .2)) > .1 || goals[1].GetProperty("value").GetDouble() != 0 ||
                Math.Abs(goals[2].GetProperty("value").GetDouble() - .318885) > 1e-5)
                throw new Exception("flow direction, signed gravity or pressure drop");
        }
        ScanPoint[] tetra = [new(0,0,0), new(3,0,0), new(0,3,0), new(0,0,3)];
        int[] faces = [0,2,1, 0,1,3, 0,3,2, 1,2,3];
        var separated = new ScanMesh([.. tetra, .. tetra.Select(p => p + new ScanPoint(5,0,0))],
            [.. faces, .. faces.Reverse().Select(x => x+4)]);
        if (separated.Inspect().EnclosedVolumeMm3 != 9.0)
            throw new Exception("opposite winding of disconnected solids");
        var nested = separated with { Points = [.. tetra, .. tetra.Select(p => p*.25 + new ScanPoint(.25,.25,.25))] };
        if (nested.Inspect().EnclosedVolumeMm3 != 4.5 * (1 - 1.0/64))
            throw new Exception("nested cavity");
        foreach (double shift in new[] { 0d, 1d, 3d })
        {
            var contact = separated with { Points = [.. tetra, .. tetra.Select(p => p + new ScanPoint(shift,0,0))] };
            var summary = contact.Inspect();
            if (summary.EnclosedVolumeMm3.HasValue || summary.VolumeDiagnostic == null)
                throw new Exception("intersecting or touching shells must be indeterminate");
        }
        var root = Directory.CreateTempSubdirectory("sw-reports-").FullName;
        try
        {
            foreach (string path in new[] { "model.SLDPRT", "bad.tmp", "missing/a.json" })
            {
                try { ReportOutput.Validate(Path.Combine(root, path)); throw new Exception("accepted " + path); }
                catch (ArgumentException) { }
            }
            string report = Path.Combine(root, "a.json");
            try
            {
                ReportOutput.Publish(report, temp => {
                    File.WriteAllText(temp, "ours");
                    File.WriteAllText(report, "theirs");
                });
                throw new Exception("concurrent report replaced");
            }
            catch (IOException) { }
            if (File.ReadAllText(report) != "theirs" || Directory.GetFileSystemEntries(root).Length != 1)
                throw new Exception("report conflict left data behind");
            try { ReportOutput.Validate(report); throw new Exception("existing report accepted"); }
            catch (ArgumentException) { }
            foreach (var member in new[] { "LoadAddIn", "UnloadAddIn", "CopyDocument", "MoveDocument", "ReplaceReferencedDocument",
                "CloseAndReopen", "CloseAndReopen2", "SendMsgToUser", "SendMsgToUser2", "CallBack", "RecordLine",
                "RecordLineCSharp", "RecordLineVBnet", "SaveAs3", "RunCommand", "ExitApp" })
                if (!ApiInvocationPolicy.Blocked("ISldWorks",member)) throw new Exception("allowed " + member);
            foreach (var (api, member) in new[] {
                ("ISldWorks","RunJournalCmd"), ("ISldWorks","RunAttachedMacro"), ("ISldWorks","JournalManager"),
                ("ISldWorks","Command"), ("IModelDoc2","ToolsMacro"), ("IModelView","GetMouse"),
                ("IMouse","Move"), ("IJournalManager","RunXMLCommand"), ("ITaskpaneView","SetButtonState"),
                ("IPropertyManagerPage2","Show2"), ("IPropertyManagerPageButton","Caption") })
            {
                if (!ApiInvocationPolicy.Blocked(api,member)) throw new Exception($"allowed {api}.{member}");
                var args = new System.Text.Json.Nodes.JsonObject { ["interfaceName"] = api, ["member"] = member };
                if (ActionSupport.CheckArguments("sw_api_invoke", args)?["errorCode"]?.ToString() != "API_MEMBER_BLOCKED")
                    throw new Exception($"missing CLI guard {api}.{member}");
            }
            if (ApiInvocationPolicy.Blocked("ISldWorks","GetAddInObject") ||
                ApiInvocationPolicy.Blocked("IModelView","Orientation3") || ApiInvocationPolicy.Blocked("IMathVector","ArrayData"))
                throw new Exception("bad COM policy");
            string partial = Path.Combine(root,"failed.csv");
            try
            {
                ReportOutput.Publish(partial, temp => { File.WriteAllText(temp,"partial"); throw new IOException("interrupted"); });
                throw new Exception("failed report accepted");
            }
            catch (IOException) { }
            if (File.Exists(partial) || Directory.GetFileSystemEntries(root).Length != 1)
                throw new Exception("interrupted report residue");
        }
        finally { Directory.Delete(root, true); }
        CheckBridgeRegistrationPolicy();
    }

    static void CheckInteractiveSession()
    {
        if (!InteractiveSessionPolicy.DefaultDesktop("WinSta0", "Default", "Default") ||
            InteractiveSessionPolicy.DefaultDesktop("service", "Default", "Default") ||
            InteractiveSessionPolicy.DefaultDesktop("WinSta0", "worker", "Default") ||
            InteractiveSessionPolicy.DefaultDesktop("WinSta0", "Default", "Winlogon") ||
            InteractiveSessionPolicy.DefaultDesktop("WinSta0", "Default", null))
            throw new Exception("desktop eligibility");
        foreach (bool visible in new[] { false, true })
        foreach (bool cloaked in new[] { false, true })
        foreach (bool opaque in new[] { false, true })
        foreach (bool minimized in new[] { false, true })
        foreach (bool onScreen in new[] { false, true })
        {
            bool allowed = InteractiveSessionPolicy.UsableWindow(visible, cloaked, opaque, minimized, onScreen);
            if (allowed == (!visible || cloaked || !opaque || (!minimized && !onScreen)))
                throw new Exception("visibility check must accept normal minimization only");
        }
        foreach (string id in new[] { "existing", "new", "opened", "unexpected" })
            if (InteractiveSessionPolicy.IsUnexpected(id, ["existing"], ["new"], ["opened"]) != (id == "unexpected"))
                throw new Exception("document ownership " + id);
        // Document-scoped collaboration policy matrix (Scheme 1)
        foreach (bool hasUnexpected in new[] { false, true })
        foreach (bool everObserved in new[] { false, true })
        foreach (bool activeUnexpected in new[] { false, true })
        foreach (bool targetAuthorized in new[] { false, true })
        {
            if (InteractiveSessionPolicy.EvaluateAccess(SessionAccessLevel.Diagnostic, hasUnexpected, everObserved, activeUnexpected, targetAuthorized)
                != SessionDecisionKind.Allow)
                throw new Exception("diagnostic must always be allowed on a valid interactive frame");

            var ro = InteractiveSessionPolicy.EvaluateAccess(SessionAccessLevel.ReadOnlyTarget, hasUnexpected, everObserved, activeUnexpected, targetAuthorized);
            if (ro != (targetAuthorized ? SessionDecisionKind.Allow : SessionDecisionKind.DenyUnauthorizedDocument))
                throw new Exception($"readonly policy mismatch: targetAuthorized={targetAuthorized}, got={ro}");

            var interactive = InteractiveSessionPolicy.EvaluateAccess(SessionAccessLevel.Interactive, hasUnexpected, everObserved, activeUnexpected, targetAuthorized);
            var expectedInteractive = !targetAuthorized
                ? SessionDecisionKind.DenyUnauthorizedDocument
                : activeUnexpected
                    ? SessionDecisionKind.PauseExternalActive
                    : SessionDecisionKind.Allow;
            if (interactive != expectedInteractive)
                throw new Exception($"interactive policy mismatch: expected={expectedInteractive}, got={interactive}");

            var release = InteractiveSessionPolicy.EvaluateAccess(SessionAccessLevel.ProcessRelease, hasUnexpected, everObserved, activeUnexpected, targetAuthorized);
            var expectedRelease = hasUnexpected || everObserved
                ? SessionDecisionKind.DenyProcessRelease
                : SessionDecisionKind.Allow;
            if (release != expectedRelease)
                throw new Exception($"process release policy mismatch: expected={expectedRelease}, got={release}");
        }
        // Safe read-only COM invocation allowlist vs blocked / mutating calls
        if (!ApiInvocationPolicy.IsSafeReadOnlyCall("IModelDocExtension", "CreateMassProperty2", "call") ||
            !ApiInvocationPolicy.IsSafeReadOnlyCall("IModelDocExtension", "GetMassProperties2", "call") ||
            !ApiInvocationPolicy.IsSafeReadOnlyCall("IMassProperty2", "CenterOfMass", "get") ||
            !ApiInvocationPolicy.IsSafeReadOnlyCall("IMassProperty2", "Mass", "get") ||
            !ApiInvocationPolicy.IsSafeReadOnlyCall("IComponent2", "GetModelDoc2", "call") ||
            !ApiInvocationPolicy.IsSafeReadOnlyCall("ICustomPropertyManager", "Get6", "call") ||
            ApiInvocationPolicy.IsSafeReadOnlyCall("IModelDoc2", "ForceRebuild3", "call") ||
            ApiInvocationPolicy.IsSafeReadOnlyCall("IModelDoc2", "ClearSelection2", "call") ||
            ApiInvocationPolicy.IsSafeReadOnlyCall("ISldWorks", "ActivateDoc3", "call") ||
            ApiInvocationPolicy.IsSafeReadOnlyCall("ISldWorks", "Visible", "set") ||
            ApiInvocationPolicy.IsSafeReadOnlyCall("IMassProperty2", "UseSystemUnits", "set") ||
            ApiInvocationPolicy.IsSafeReadOnlyCall("IModelDoc2", "Save3", "call"))
            throw new Exception("safe read-only COM allowlist policy");
        var hidden = ActionSupport.CheckArguments("sw_connect", new() { ["visible"] = false, ["launch"] = true });
        if (hidden?["errorCode"]?.ToString() != "SW_INTERACTIVE_SESSION_REQUIRED" ||
            hidden["sideEffects"]?.GetValue<bool>() != false ||
            ActionSupport.CheckArguments("sw_connect", new() { ["visible"] = true }) != null ||
            ActionSupport.CheckArguments("sw_connect", new()) != null)
            throw new Exception("hidden startup preflight");
        foreach (var (api, member) in new[] {
            ("ISldWorks","Visible"), ("ISldWorks","UserControl"), ("ISldWorks","UserControlBackground"),
            ("ISldWorks","FrameLeft"), ("IFrame","KeepInvisible"), ("IModelDoc","Visible"),
            ("IModelDoc2","Visible"), ("IModelView","FrameTop") })
            if (!ApiInvocationPolicy.Blocked(api,member,"set") || ApiInvocationPolicy.Blocked(api,member,"get"))
                throw new Exception("window write policy " + api + "." + member);
        foreach (var member in new[] { "DocumentVisible", "OpenDocSilent", "OpenDoc7", "NewDocument", "INewPart",
            "LoadFile4", "ActivateDoc3", "NewAssembly", "NewDrawing2" })
            if (!ApiInvocationPolicy.Blocked("ISldWorks", member, "call"))
                throw new Exception("unguarded document operation " + member);
        if (ApiInvocationPolicy.Blocked("IComponent2","Visible","set") ||
            ApiInvocationPolicy.Blocked("ISldWorks","GetDocumentVisible","call"))
            throw new Exception("unrelated component display or read-only query blocked");
    }

    static void CheckBridgeRegistrationPolicy()
    {
        const string cls = "SolidworksMcp.Bridge.BridgeAddin";
        const string clsid = "{9F4E2C81-6A73-4D15-B8E4-3C9A1F7D5E26}";
        string shadowRoot = @"C:\Users\tester\AppData\Local\SolidworksMcp\bridge-shadow";
        string oldCodeBase = "file:///C:/Users/tester/AppData/Local/SolidworksMcp/bridge-shadow/74ef4248/SolidworksMcp.BridgeAddin.74ef4248.dll";
        string newCodeBase = "file:///C:/Users/tester/AppData/Local/SolidworksMcp/bridge-shadow/5e215bee/SolidworksMcp.BridgeAddin.5e215bee.dll";
        string upperCodeBase = "file:///c:/Users/tester/AppData/Local/SolidworksMcp/bridge-shadow/5E215BEE/SolidworksMcp.BridgeAddin.5e215bee.dll";

        if (BridgeRegistrationPolicy.DecideUnifiedRegistration(false, false, null, null, null, newCodeBase, shadowRoot, false)
            != BridgeRegistrationAction.CreateNew)
            throw new Exception("clean registry should create new");
        if (BridgeRegistrationPolicy.DecideUnifiedRegistration(true, true, cls, clsid, upperCodeBase, newCodeBase, shadowRoot, true)
            != BridgeRegistrationAction.ReuseExisting)
            throw new Exception("same shadow codebase (case-insensitive) should reuse");
        if (BridgeRegistrationPolicy.DecideUnifiedRegistration(true, true, cls, clsid, oldCodeBase, newCodeBase, shadowRoot, false)
            != BridgeRegistrationAction.MigrateOwnedShadow)
            throw new Exception("stale owned shadow without other SW should migrate");
        if (BridgeRegistrationPolicy.DecideUnifiedRegistration(true, true, cls, clsid, oldCodeBase, newCodeBase, shadowRoot, true)
            != BridgeRegistrationAction.Reject)
            throw new Exception("stale owned shadow with another SW running must reject");
        foreach (var bad in new[]
        {
            (true, false, cls, clsid, oldCodeBase),
            (false, true, cls, clsid, oldCodeBase),
            (true, true, "Foreign.AddIn", clsid, oldCodeBase),
            (true, true, cls, "{00000000-0000-0000-0000-000000000000}", oldCodeBase),
            (true, true, cls, clsid, "file:///C:/Temp/SolidworksMcp.BridgeAddin.74ef4248.dll"),
            (true, true, cls, clsid, "file:///C:/Users/tester/AppData/Local/SolidworksMcp/bridge-shadow/74ef4248/SolidworksMcp.BridgeAddin.deadbeef.dll"),
            (true, true, cls, clsid, "file:///C:/Users/tester/AppData/Local/SolidworksMcp/bridge-shadow/nothex88/SolidworksMcp.BridgeAddin.nothex88.dll"),
            (true, true, cls, clsid, "not a uri"),
        })
        {
            if (BridgeRegistrationPolicy.DecideUnifiedRegistration(bad.Item1, bad.Item2, bad.Item3, bad.Item4, bad.Item5, newCodeBase, shadowRoot, false)
                != BridgeRegistrationAction.Reject)
                throw new Exception("foreign or malformed bridge registration must reject: " + bad.Item5);
        }
        if (!BridgeRegistrationPolicy.IsOwnedCompanionCodeBase("file:///F:/app/SolidworksMcp.NativeBridge.dll", @"f:\app\SolidworksMcp.NativeBridge.dll") ||
            BridgeRegistrationPolicy.IsOwnedCompanionCodeBase("file:///C:/other/SolidworksMcp.NativeBridge.dll", @"F:\app\SolidworksMcp.NativeBridge.dll"))
            throw new Exception("companion codebase match");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void CheckIsolatedRegistration()
    {
        string testKey = @"Software\SolidworksMcp-Test-" + Guid.NewGuid().ToString("N");
        string root = Directory.CreateTempSubdirectory("sw-bridge-reg-").FullName;
        try
        {
            // Use a test assembly and private HKCU test keys, never registered COM identifiers.
            string source = typeof(ReviewRegressionTests).Assembly.Location;
            string assembly = typeof(ReviewRegressionTests).Assembly.FullName!;
            string shadows = Path.Combine(root, "shadows");
            var old = BridgeAddinHost.EnsureShadowCopy(source, shadows);
            string updated = Path.Combine(root, "new.dll");
            File.WriteAllBytes(updated, [.. File.ReadAllBytes(source), 0]);
            var next = BridgeAddinHost.EnsureShadowCopy(updated, shadows);
            string oldCode = new Uri(old.ShadowPath).AbsoluteUri;
            string newCode = new Uri(next.ShadowPath).AbsoluteUri;
            string owner = Guid.NewGuid().ToString("N");
            using var test = Registry.CurrentUser.CreateSubKey(testKey);
            using var cls = test.CreateSubKey("Class");
            using var prog = test.CreateSubKey("Prog");
            cls.SetValue("", BridgeAddinHost.BridgeProgId);
            prog.SetValue("", BridgeAddinHost.BridgeProgId);
            using (var key = cls.CreateSubKey("ProgId")) key.SetValue("", BridgeAddinHost.BridgeProgId);
            using (var key = prog.CreateSubKey("CLSID")) key.SetValue("", BridgeAddinHost.BridgeClsid);
            cls.CreateSubKey(@"Implemented Categories\{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}").Dispose();
            using var server = cls.CreateSubKey("InprocServer32");
            using var version = server.CreateSubKey("1.0.0.0");
            server.SetValue("", "mscoree.dll");
            server.SetValue("ThreadingModel", "Apartment");
            foreach (var key in new[] { server, version })
            {
                key.SetValue("Class", BridgeAddinHost.BridgeClassName);
                key.SetValue("Assembly", assembly);
                key.SetValue("RuntimeVersion", "v4.0.30319");
                key.SetValue("CodeBase", oldCode);
            }
            void Migrate() => BridgeRegistrationPolicy.Migrate(cls, prog, oldCode, newCode, assembly, shadows, owner, source);
            void ExpectRefusal()
            {
                try { Migrate(); throw new Exception("unexpected registry migration"); }
                catch (InvalidOperationException) { }
                if (!Equals(server.GetValue("CodeBase"), oldCode) || !Equals(version.GetValue("CodeBase"), oldCode) ||
                    cls.GetValue("SolidworksMcpOwner") != null || prog.GetValue("SolidworksMcpOwner") != null)
                    throw new Exception("rejected migration changed registry");
            }
            cls.SetValue("Foreign", "preserve");
            ExpectRefusal();
            cls.DeleteValue("Foreign");
            version.SetValue("Assembly", "Foreign");
            ExpectRefusal();
            version.SetValue("Assembly", assembly);
            File.AppendAllText(next.ShadowPath, "corrupt");
            ExpectRefusal();
            try { BridgeAddinHost.EnsureShadowCopy(updated, shadows); throw new Exception("replaced conflicting shadow"); }
            catch (IOException) { }
            File.Delete(next.ShadowPath);
            BridgeAddinHost.EnsureShadowCopy(updated, shadows);
            Migrate();
            if (!Equals(server.GetValue("CodeBase"), newCode) || !Equals(version.GetValue("CodeBase"), newCode) ||
                !Equals(cls.GetValue("SolidworksMcpSource"), source) || !Equals(prog.GetValue("SolidworksMcpSource"), source) ||
                !Equals(cls.GetValue("SolidworksMcpOwner"), owner) || !Equals(prog.GetValue("SolidworksMcpOwner"), owner))
                throw new Exception("incomplete registry migration");
            Console.WriteLine("PASS isolated registry migration, foreign values and corrupt shadow protection");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testKey, false);
            Directory.Delete(root, true);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void CheckArrayThreads()
    {
        foreach (int count in new[] { 199, 200, 201, 257 })
        {
            var accesses = new List<ApartmentState>();
            object? value = null;
            var sta = new Thread(() => {
                value = ComArrayPacking.Pack(Enumerable.Range(0, count).ToArray(), item => {
                    accesses.Add(Thread.CurrentThread.GetApartmentState());
                    return item;
                }, () => "page");
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
            var data = default(System.Text.Json.JsonElement);
            var mta = new Thread(() => data = System.Text.Json.JsonSerializer.SerializeToElement(value));
            mta.SetApartmentState(ApartmentState.MTA);
            mta.Start();
            mta.Join();
            if (accesses.Count != Math.Min(count, 200) || accesses.Any(x => x != ApartmentState.STA))
                throw new Exception("COM array evaluated off the STA");
            if (count <= 200 ? data.GetArrayLength() != count :
                data.GetProperty("count").GetInt32() != count || data.GetProperty("items").GetArrayLength() != 200 ||
                data.GetProperty("array").GetString() != "page") throw new Exception("array pagination");
        }
    }
}
