using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidworksMcp;
using Skill = SolidworksMcp.Cli.CliSkillManager;

static void Check(bool condition, string test)
{
    if (!condition) throw new Exception(test);
    Console.WriteLine($"PASS {test}");
}

PipeTests.Run().GetAwaiter().GetResult();
UtilitiesTests.Run();

Check(EngineeringMath.PointSegmentDistance([25,4,0], [0,0,0], [100,0,0]) == 4 &&
      EngineeringMath.PointSegmentDistance([103,4,0], [0,0,0], [100,0,0]) == 5, "trimmed edge interior and endpoint");
Check(EngineeringMath.BoundedCdf("uniform", 0.5) == .75 &&
      EngineeringMath.BoundedCdf("triangular", -0.5) == .125 &&
      EngineeringMath.BoundedCdf("triangular", 1.1) == 1, "bounded CDF and support");
Check(EngineeringMath.MaxOffset([[1,1,0], [1,-1,0]]) == 2 &&
      EngineeringMath.MaxOffset(Enumerable.Repeat(new double[] { 1,0,0 }, 17).ToArray()) == null,
      "consistent link signs and bounded complexity");
Check(EngineeringMath.Status(["pass","unknown","warning"]) == "unknown" &&
      EngineeringMath.Status([]) == "notApplicable" && EngineeringMath.Status(["unknown","fail"]) == "fail",
      "no success from missing evidence");

foreach (int major in new[] {33, 34})
{
    var profile = SwProfile.For(major);
    Check(profile.Year == 1992 + major && profile.PlasticsProgId.EndsWith($".{major}")
        && profile.WrapperProgId.EndsWith($".{major}") && profile.DataFolder == $"SOLIDWORKS {profile.Year}",
        $"SW {profile.Year} profile");
}
try { SwProfile.For(35); throw new Exception("Unknown version accepted"); }
catch (NotSupportedException) { Check(true, "Unknown version rejected"); }

static JsonElement Run(double inlet, double outlet, double power, bool history = true)
{
    var geometry = new FlowGeometryMetrics("part", 0,0,0, .04,.04,.2, .04,.04,.2,
        .00032,.00025,.035,.02,.2,Math.PI*.0001,.01257,.0016,.01,[0,0,1],null,"fixture");
    var project = new FlowProjectState("test", FlowProjectSettings.CreateDefault()
        with { Fluid = power == 0 ? "Water" : "Air" });
    project.BoundaryConditions.Add(new("in", FlowBcKind.InletMassFlow, inlet, null,null,null,[]));
    project.BoundaryConditions.Add(new("out", FlowBcKind.OutletMassFlow, outlet, null,null,null,[]));
    if (power > 0)
        project.BoundaryConditions.Add(new("power", FlowBcKind.TotalHeatFlow, power, null,null,null,[]));
    return JsonSerializer.SerializeToElement(FlowHydraulicThermalSolver.Solve(
        "fixture", project, geometry, FlowNativeProbeResult.Local, true, history));
}

Check(Run(.1,.1,0).GetProperty("converged").GetBoolean(), "Balanced control");
try { Run(.1,.2,0); throw new Exception("Conflicting flows accepted"); }
catch (ArgumentException ex) { Check(ex.Message.Contains("质量流量冲突"), "Reject conflicting 0.1 / 0.2 kg/s"); }
var balance = Run(.1,.100000001,0).GetProperty("boundaryBalance");
Check(balance.GetProperty("massImbalanceKgS").GetDouble() < 0, "Report signed imbalance below tolerance");
foreach (double power in new[] {800d, 1400d})
{
    var result = Run(.001,.001,power,power == 800);
    double residual = result.GetProperty("bulkTempResidualK").GetDouble();
    Check(!result.GetProperty("converged").GetBoolean() && residual > .001 &&
        result.GetProperty("stopReason").GetString() == "iteration_limit" &&
        result.GetProperty("goals").EnumerateArray().All(g => !g.GetProperty("converged").GetBoolean()),
        $"{power} W residual {residual:G6} K");
}

// =========================================================================
// Issue #2 Defect 1: Flow native_read / native_sync unreadable parameters
// =========================================================================
{
    var okParam = new FakeFlowParameter(0, 101325.0);
    var rOk = FlowNativeComBridge.TryReadConstant(okParam);
    Check(rOk.Success && rOk.Status == 0 && rOk.Value == 101325.0, "TryReadConstant reads valid constant");

    var status4Param = new FakeFlowParameter(4, double.NaN);
    var r4 = FlowNativeComBridge.TryReadConstant(status4Param);
    Check(!r4.Success && r4.Status == 4 && r4.StatusName == "nikParameterManageValueErrors_InvalidValue",
        "TryReadConstant captures status 4 (InvalidValue)");

    var nanParam = new FakeFlowParameter(0, double.NaN);
    var rNan = FlowNativeComBridge.TryReadConstant(nanParam);
    Check(!rNan.Success && rNan.Status == 0, "TryReadConstant rejects non-finite double");

    var nonFatalCom = new FakeFlowParameter(0, 0, new COMException("Parameter disabled", unchecked((int)0x80004005)));
    var rCom = FlowNativeComBridge.TryReadConstant(nonFatalCom);
    Check(!rCom.Success && rCom.Status is null && rCom.Reason!.Contains("0x80004005"),
        "TryReadConstant captures non-fatal COMException");

    var fatalRpc = new FakeFlowParameter(0, 0, new COMException("RPC disconnected", unchecked((int)0x800706BA)));
    try { FlowNativeComBridge.TryReadConstant(fatalRpc); throw new Exception("Fatal RPC swallowed"); }
    catch (COMException ex) { Check(ex.HResult == unchecked((int)0x800706BA), "TryReadConstant rethrows fatal RPC disconnect"); }

    // Realistic GlobalInitialConditions: readable 9/10/11/12/13 + status-4 solidTemperatureK (94)
    bool heatConduction = false, radiation = false, gravity = false;
    double pressure = 101325.0, temp = 293.2, vx = 0.0, vy = 0.0, vz = 0.0;
    int gravityWriteCount = 0;

    var settings = new Dictionary<string, NativeSettings.Setting>
    {
        ["heatConduction"] = new(() => heatConduction, v => heatConduction = (bool)v),
        ["radiation"] = new(() => radiation, v => radiation = (bool)v),
        ["gravity"] = new(() => gravity, v => { gravityWriteCount++; gravity = (bool)v; }),
    };
    var unavailable = new Dictionary<string, FlowUnavailableParameter>(StringComparer.Ordinal);
    var enumerated = new[]
    {
        new FlowInitialParameterHandle(9, () => 9, () => 1,
            () => FlowNativeComBridge.EvaluateConstantRead(0, pressure), v => pressure = v),
        new FlowInitialParameterHandle(10, () => 10, () => 1,
            () => FlowNativeComBridge.EvaluateConstantRead(0, temp), v => temp = v),
        new FlowInitialParameterHandle(11, () => 11, () => 1,
            () => FlowNativeComBridge.EvaluateConstantRead(0, vx), v => vx = v),
        new FlowInitialParameterHandle(12, () => 12, () => 1,
            () => FlowNativeComBridge.EvaluateConstantRead(0, vy), v => vy = v),
        new FlowInitialParameterHandle(13, () => 13, () => 1,
            () => FlowNativeComBridge.EvaluateConstantRead(0, vz), v => vz = v),
        new FlowInitialParameterHandle(94, () => 94, () => 1,
            () => FlowNativeComBridge.EvaluateConstantRead(4, double.NaN),
            _ => throw new InvalidOperationException("Should never write unavailable solidTemperatureK")),
    };

    FlowNativeComBridge.CollectInitialParameters(enumerated, settings, unavailable);
    Check(!settings.ContainsKey("solidTemperatureK")
        && unavailable.TryGetValue("solidTemperatureK", out var solidInfo)
        && solidInfo.Type == 94 && solidInfo.Status == 4 && solidInfo.DependencyType == 1,
        "CollectInitialParameters isolates status-4 solidTemperatureK into unavailableParameters");

    var readValues = FlowNativeComBridge.ApplyOrReadNativeParameters(
        settings, unavailable, "uuid-1", "Default", null, () => { });
    Check(readValues.Count == 8
        && Equals(readValues["gravity"], false)
        && Equals(readValues["referencePressurePa"], 101325.0)
        && !readValues.ContainsKey("solidTemperatureK"),
        "native_read succeeds with readable fields while skipping unavailable solidTemperatureK");

    // native_sync modifies gravity + referencePressurePa, verifies readback, then restores
    using (var patchDoc = JsonDocument.Parse("""
        {"uuid":"uuid-1","configuration":"Default","changes":{
            "gravity":{"expected":false,"value":true},
            "referencePressurePa":{"expected":101325.0,"value":105000.0}
        }}
        """))
    {
        var updated = FlowNativeComBridge.ApplyOrReadNativeParameters(
            settings, unavailable, "uuid-1", "Default", patchDoc.RootElement, () => { });
        Check(Equals(updated["gravity"], true) && Equals(updated["referencePressurePa"], 105000.0)
            && gravity && pressure == 105000.0,
            "native_sync writes and verifies readable fields");
    }

    using (var restoreDoc = JsonDocument.Parse("""
        {"uuid":"uuid-1","configuration":"Default","changes":{
            "gravity":{"expected":true,"value":false},
            "referencePressurePa":{"expected":105000.0,"value":101325.0}
        }}
        """))
    {
        var restored = FlowNativeComBridge.ApplyOrReadNativeParameters(
            settings, unavailable, "uuid-1", "Default", restoreDoc.RootElement, () => { });
        Check(Equals(restored["gravity"], false) && Equals(restored["referencePressurePa"], 101325.0)
            && !gravity && pressure == 101325.0,
            "native_sync restores original values cleanly");
    }

    // Security red line: explicit write to unavailable solidTemperatureK MUST fail with zero writes
    int writesBeforeReject = gravityWriteCount;
    using (var rejectDoc = JsonDocument.Parse("""
        {"uuid":"uuid-1","configuration":"Default","changes":{
            "gravity":{"expected":false,"value":true},
            "solidTemperatureK":{"expected":293.2,"value":310.0}
        }}
        """))
    {
        try
        {
            FlowNativeComBridge.ApplyOrReadNativeParameters(
                settings, unavailable, "uuid-1", "Default", rejectDoc.RootElement, () => { });
            throw new Exception("Unavailable solidTemperatureK write was silently accepted");
        }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("solidTemperatureK")
                && ex.Message.Contains("94")
                && ex.Message.Contains("4")
                && gravityWriteCount == writesBeforeReject
                && !gravity,
                "native_sync rejects unavailable solidTemperatureK atomically with field/type/status");
        }
    }

    // Duplicate parameter type & non-constant dependency are also excluded and rejected on write
    var edgeSettings = new Dictionary<string, NativeSettings.Setting>();
    var edgeUnavailable = new Dictionary<string, FlowUnavailableParameter>(StringComparer.Ordinal);
    FlowNativeComBridge.CollectInitialParameters([
        new FlowInitialParameterHandle(11, () => 11, () => 1, () => FlowNativeComBridge.EvaluateConstantRead(0, 1.0), _ => { }),
        new FlowInitialParameterHandle(11, () => 11, () => 1, () => FlowNativeComBridge.EvaluateConstantRead(0, 2.0), _ => { }),
        new FlowInitialParameterHandle(12, () => 12, () => 3, () => FlowNativeComBridge.EvaluateConstantRead(0, 0.0), _ => { }),
    ], edgeSettings, edgeUnavailable);
    Check(!edgeSettings.ContainsKey("velocityX") && !edgeSettings.ContainsKey("velocityY")
        && edgeUnavailable.ContainsKey("velocityX") && edgeUnavailable["velocityY"].DependencyType == 3,
        "CollectInitialParameters excludes duplicate type and non-constant DependencyType");

    using (var rejectDup = JsonDocument.Parse("""
        {"uuid":"u","configuration":"c","changes":{"velocityX":{"expected":1.0,"value":2.0}}}
        """))
    {
        try
        {
            FlowNativeComBridge.ApplyOrReadNativeParameters(edgeSettings, edgeUnavailable, "u", "c", rejectDup.RootElement, () => { });
            throw new Exception("Duplicate type write accepted");
        }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("velocityX") && ex.Message.Contains("11"),
                "native_sync rejects duplicate-type field explicitly");
        }
    }

    // Rollback check: if second setter fails, first setter is restored
    bool rbFlag = false;
    var rbSettings = new Dictionary<string, NativeSettings.Setting>
    {
        ["gravity"] = new(() => rbFlag, v => rbFlag = (bool)v),
        ["referencePressurePa"] = new(() => 101325.0, _ => throw new InvalidOperationException("SetValue failed status 2")),
    };
    using (var rbPatch = JsonDocument.Parse("""
        {"uuid":"u","configuration":"c","changes":{
            "gravity":{"expected":false,"value":true},
            "referencePressurePa":{"expected":101325.0,"value":105000.0}
        }}
        """))
    {
        try
        {
            FlowNativeComBridge.ApplyOrReadNativeParameters(
                rbSettings, new Dictionary<string, FlowUnavailableParameter>(), "u", "c", rbPatch.RootElement, () => { });
            throw new Exception("Failing setter did not throw");
        }
        catch (InvalidOperationException ex)
        {
            Check(!rbFlag && ex.Message.Contains("恢复原值"), "native_sync rolls back attempted writes on failure");
        }
    }
}

// =========================================================================
// Issue #2 Defect 2: LoadLastResults VT_VOID handling & exception surfacing
// =========================================================================
{
    var reader = new object();
    var tracked = new List<object>();

    // VT_VOID (returns null): uses reader itself without double-tracking
    var hVoid = FlowNativeComBridge.LoadResultHandler(
        reader,
        _ => null,
        _ => true,
        tracked.Add);
    Check(ReferenceEquals(hVoid, reader) && tracked.Count == 0,
        "LoadResultHandler falls back to reader on VT_VOID (null) without duplicate tracking");

    // Returns distinct COM object: uses returned object and tracks it once
    var distinct = new object();
    var hDistinct = FlowNativeComBridge.LoadResultHandler(
        reader,
        _ => distinct,
        _ => true,
        tracked.Add);
    Check(ReferenceEquals(hDistinct, distinct) && tracked.Count == 1 && ReferenceEquals(tracked[0], distinct),
        "LoadResultHandler uses distinct returned handler and tracks it once");

    // Returns same reader reference: does not track twice
    tracked.Clear();
    var hSame = FlowNativeComBridge.LoadResultHandler(
        reader,
        r => r,
        _ => true,
        tracked.Add);
    Check(ReferenceEquals(hSame, reader) && tracked.Count == 0,
        "LoadResultHandler avoids duplicate tracking when returning same reader");

    // COM exception wrapped in TargetInvocationException MUST propagate with real inner cause
    var comEx = new COMException("Result file 1.fld corrupted", unchecked((int)0x80004005));
    try
    {
        FlowNativeComBridge.LoadResultHandler(
            reader,
            _ => throw new TargetInvocationException(comEx),
            _ => true);
        throw new Exception("LoadLastResults COMException was swallowed");
    }
    catch (InvalidOperationException ex)
    {
        Check(ex.Message.Contains("Flow LoadLastResults 失败")
            && ex.Message.Contains("1.fld corrupted")
            && ReferenceEquals(ex.InnerException, comEx),
            "LoadResultHandler preserves real COM exception instead of swallowing");
    }

    // Invalid non-COM returned object rejected
    try
    {
        FlowNativeComBridge.LoadResultHandler(reader, _ => "not-a-com-object", obj => ReferenceEquals(obj, reader));
        throw new Exception("Invalid handler return accepted");
    }
    catch (InvalidOperationException ex)
    {
        Check(ex.Message.Contains("无效的结果对象"), "LoadResultHandler rejects invalid non-COM return");
    }

    Check(FlowNativeComBridge.TryToFiniteDouble(42.5) == 42.5
        && FlowNativeComBridge.TryToFiniteDouble(double.NaN) is null
        && FlowNativeComBridge.TryToFiniteDouble(double.PositiveInfinity) is null
        && FlowNativeComBridge.TryToFiniteDouble(null) is null,
        "TryToFiniteDouble filters non-finite goal/field numbers");
}

// =========================================================================
// Issue #2 Defect 3: Flow add-in auto-load + bounded ROT attach retry
// =========================================================================
{
    var fakeApp = new object();
    int attachCalls = 0;
    var sleeps = new List<int>();

    // Cold start: add-in freshly loaded, first 2 attach attempts miss ROT, 3rd succeeds
    var coldRes = FlowNativeComBridge.AcquireAndAttachWithRetry(
        () => new FlowAddInAcquireResult(new object(), FreshlyLoaded: true, LoadRejected: false, LoadSucceeded: true, Error: null),
        () => (true, null),
        () =>
        {
            attachCalls++;
            return attachCalls < 3
                ? new FlowAttachAttemptResult(false, Fatal: false, null, "ROT not ready")
                : new FlowAttachAttemptResult(true, Fatal: false, fakeApp, null);
        },
        freshlyLoadedMaxAttempts: 5,
        existingAddInMaxAttempts: 2,
        retryDelayMs: 100,
        sleep: sleeps.Add);
    Check(coldRes.Success && ReferenceEquals(coldRes.InteractiveApp, fakeApp)
        && coldRes.AttachAttempts == 3 && sleeps.SequenceEqual([100, 100]),
        "AcquireAndAttachWithRetry retries ROT attach after freshly loading add-in");

    // Exhausted retries preserve diagnostic and attempt count
    sleeps.Clear();
    var exhausted = FlowNativeComBridge.AcquireAndAttachWithRetry(
        () => new FlowAddInAcquireResult(new object(), FreshlyLoaded: true, LoadRejected: false, LoadSucceeded: true, Error: null),
        () => (true, null),
        () => new FlowAttachAttemptResult(false, Fatal: false, null, "Attach2RunningObject returned null"),
        freshlyLoadedMaxAttempts: 4,
        existingAddInMaxAttempts: 2,
        retryDelayMs: 50,
        sleep: sleeps.Add);
    Check(!exhausted.Success && exhausted.AttachAttempts == 4 && sleeps.Count == 3
        && exhausted.Error!.Contains("共尝试附加 4 次") && exhausted.Error.Contains("Attach2RunningObject"),
        "AcquireAndAttachWithRetry stops at bounded retry limit with clear diagnostic");

    // LoadRejected (e.g. missing FW03.dll or license denied) fails fast without retrying attach
    bool initCalled = false;
    sleeps.Clear();
    var rejected = FlowNativeComBridge.AcquireAndAttachWithRetry(
        () => new FlowAddInAcquireResult(null, FreshlyLoaded: false, LoadRejected: true, LoadSucceeded: false,
            Error: "未找到 Flow Simulation 插件文件 'FW03.dll'"),
        () => { initCalled = true; return (true, null); },
        () => new FlowAttachAttemptResult(false, Fatal: false, null, "should not run"),
        sleep: sleeps.Add);
    Check(!rejected.Success && rejected.LoadRejected && rejected.AttachAttempts == 0
        && !initCalled && sleeps.Count == 0 && rejected.Error!.Contains("FW03.dll"),
        "AcquireAndAttachWithRetry fails fast on missing FW03.dll / LoadRejected");

    // Existing add-in uses shorter retry count and attaches on first attempt without sleeping
    sleeps.Clear();
    var warm = FlowNativeComBridge.AcquireAndAttachWithRetry(
        () => new FlowAddInAcquireResult(new object(), FreshlyLoaded: false, LoadRejected: false, LoadSucceeded: true, Error: null),
        () => (true, null),
        () => new FlowAttachAttemptResult(true, Fatal: false, fakeApp, null),
        freshlyLoadedMaxAttempts: 12,
        existingAddInMaxAttempts: 3,
        retryDelayMs: 250,
        sleep: sleeps.Add);
    Check(warm.Success && warm.AttachAttempts == 1 && sleeps.Count == 0,
        "AcquireAndAttachWithRetry attaches immediately when add-in already loaded");

    // COM -Embedding / /Automation crash-prevention guard
    Check(FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" -Embedding"),
        "Detect real COM -Embedding switch");
    Check(FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\"  Embedding")
        && FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\"  Automation")
        && FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" \0Embedding"),
        "Detect PEB-mutated standalone Embedding/Automation token after document open");
    Check(FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" /Automation"),
        "Detect /Automation switch");
    Check(FlowNativeComBridge.IsComAutomationCommandLine("sldworks.exe /automation /r \"a.sldprt\""),
        "Detect /Automation case-insensitively");
    Check(FlowNativeComBridge.IsComAutomationCommandLine("sldworks.exe -Automation")
        && FlowNativeComBridge.IsComAutomationCommandLine("sldworks.exe /Embedding")
        && FlowNativeComBridge.IsComAutomationCommandLine("sldworks.exe -embedding")
        && FlowNativeComBridge.IsComAutomationCommandLine("C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe -Embedding"),
        "Detect -Automation, /Embedding, -embedding and unquoted path + -Embedding");
    Check(!FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" ")
        && !FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" \"D:\\Automation\\valve.sldprt\"")
        && !FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" D:\\Automation\\valve.sldprt")
        && !FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" \"C:\\foo/Automation\\valve.sldprt\"")
        && !FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" \"D:\\Embedding\\valve.sldprt\"")
        && !FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" D:\\Embedding\\valve.sldprt")
        && !FlowNativeComBridge.IsComAutomationCommandLine("\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" \"D:\\-Embedding\\valve.sldprt\"")
        && !FlowNativeComBridge.IsComAutomationCommandLine(null)
        && !FlowNativeComBridge.IsComAutomationCommandLine(""),
        "No false positive on normal launch, quoted/unquoted paths containing Automation/Embedding, or null/empty cmdline");

    bool automationInitCalled = false;
    sleeps.Clear();
    var blockedAuto = FlowNativeComBridge.EvaluateAutomationLoadGuard(
        4242, "\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\" -Embedding");
    Check(blockedAuto.HasValue && blockedAuto.Value.LoadRejected && !blockedAuto.Value.LoadSucceeded
        && blockedAuto.Value.Error!.Contains("4242") && blockedAuto.Value.Error!.Contains("-Embedding")
        && blockedAuto.Value.Error!.Contains("FW03.dll"),
        "EvaluateAutomationLoadGuard blocks -Embedding with actionable diagnostic");
    Check(FlowNativeComBridge.EvaluateAutomationLoadGuard(4242, "\"C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\sldworks.exe\"") is null
        && FlowNativeComBridge.EvaluateAutomationLoadGuard(4242, null) is null,
        "EvaluateAutomationLoadGuard allows normal SW and degrades gracefully on null cmdline");

    var autoConnect = FlowNativeComBridge.AcquireAndAttachWithRetry(
        () => blockedAuto!.Value,
        () => { automationInitCalled = true; return (true, null); },
        () => new FlowAttachAttemptResult(false, Fatal: false, null, "should not run"),
        sleep: sleeps.Add);
    Check(!autoConnect.Success && autoConnect.LoadRejected && autoConnect.AttachAttempts == 0
        && !automationInitCalled && sleeps.Count == 0 && autoConnect.Error!.Contains("/Automation"),
        "AcquireAndAttachWithRetry short-circuits safely on /Automation guard");

    if (OperatingSystem.IsWindows())
    {
        var selfCmd = FlowNativeComBridge.TryGetProcessCommandLine(Environment.ProcessId);
        Check(!string.IsNullOrWhiteSpace(selfCmd) && !FlowNativeComBridge.IsComAutomationCommandLine(selfCmd),
            "TryGetProcessCommandLine reads current Windows process command line via NtQueryInformationProcess");
        Check(FlowNativeComBridge.TryGetProcessCommandLine(-1) is null,
            "TryGetProcessCommandLine returns null safely for invalid PID");
    }
}

RunCliSkillManagerTests();

void RunCliSkillManagerTests()
{
    var tempRoot = Path.Combine(Path.GetTempPath(), "sw-offline-skill-" + Guid.NewGuid().ToString("N")[..10]);
    try
    {
        var srcDir = Path.Combine(tempRoot, "src-skill");
        var fakeHome = Path.Combine(tempRoot, "home");
        Directory.CreateDirectory(Path.Combine(srcDir, "references"));
        Directory.CreateDirectory(Path.Combine(srcDir, "agents"));
        File.WriteAllText(Path.Combine(srcDir, "SKILL.md"), "---\nname: solidworks\n---\n# Test Skill\n");
        File.WriteAllText(Path.Combine(srcDir, "agents", "openai.yaml"), "display_name: SOLIDWORKS\n");
        File.WriteAllText(Path.Combine(srcDir, "references", "a.md"), "ref a\n");

        // Fresh home without any host directories defaults to agents
        Directory.CreateDirectory(fakeHome);
        var freshTargets = SolidworksMcp.Cli.CliSkillManager.ResolveTargetDirectories(fakeHome, "auto", forUninstall: false);
        Check(freshTargets.Count == 1 && freshTargets.Any(t => t.Host == "agents"),
            "ResolveTargetDirectories auto defaults to agents on clean home");

        // Home with .claude and .codex detects them automatically
        Directory.CreateDirectory(Path.Combine(fakeHome, ".claude", "skills"));
        Directory.CreateDirectory(Path.Combine(fakeHome, ".codex"));
        var detectedTargets = SolidworksMcp.Cli.CliSkillManager.ResolveTargetDirectories(fakeHome, "auto", forUninstall: false);
        Check(detectedTargets.Any(t => t.Host == "claude") && detectedTargets.Any(t => t.Host == "agents") && !detectedTargets.Any(t => t.Host == "codex")
            && !detectedTargets.Any(t => t.Host == "cursor"),
            "ResolveTargetDirectories auto detects existing host directories accurately");

        var allTargets = SolidworksMcp.Cli.CliSkillManager.ResolveTargetDirectories(fakeHome, "all", forUninstall: false);
        Check(allTargets.Count == SolidworksMcp.Cli.CliSkillManager.KnownHosts.Length,
            "ResolveTargetDirectories all covers every known Agent host");

        var customSkillsDir = Path.Combine(tempRoot, "custom-host", "skills");
        var customTargets = SolidworksMcp.Cli.CliSkillManager.ResolveTargetDirectories(fakeHome, customSkillsDir, forUninstall: false);
        Check(customTargets.Count == 1 && customTargets[0].Host == "custom"
            && customTargets[0].Path.EndsWith(Path.Combine("skills", "solidworks"), StringComparison.OrdinalIgnoreCase),
            "ResolveTargetDirectories appends solidworks when custom target ends with skills");

        // Mirror copy + stale file removal + deterministic digest
        var claudeDst = Path.Combine(fakeHome, ".claude", "skills", "solidworks");
        Directory.CreateDirectory(Path.Combine(claudeDst, "old-sub"));
        File.WriteAllText(Path.Combine(claudeDst, "old-sub", "stale.md"), "stale");
        int copied = SolidworksMcp.Cli.CliSkillManager.MirrorSkillDirectory(srcDir, claudeDst);
        Check(copied == 3 && !File.Exists(Path.Combine(claudeDst, "old-sub", "stale.md"))
            && !Directory.Exists(Path.Combine(claudeDst, "old-sub")),
            "MirrorSkillDirectory mirrors files and cleans stale files and empty directories");

        var srcDigest = SolidworksMcp.Cli.CliSkillManager.ComputeDirectoryDigest(srcDir);
        var dstDigest = SolidworksMcp.Cli.CliSkillManager.ComputeDirectoryDigest(claudeDst);
        Check(!string.IsNullOrEmpty(srcDigest) && srcDigest == dstDigest,
            "ComputeDirectoryDigest matches identically after mirror");

        var statusOk = SolidworksMcp.Cli.CliSkillManager.BuildStatusJson(fakeHome, srcDir);
        Check(statusOk["installedHostCount"]!.GetValue<int>() == 1 && statusOk["outOfSyncHostCount"]!.GetValue<int>() == 0,
            "BuildStatusJson reports 1 installed host and 0 out-of-sync hosts");

        File.AppendAllText(Path.Combine(claudeDst, "SKILL.md"), "\n# local drift\n");
        var statusDrift = SolidworksMcp.Cli.CliSkillManager.BuildStatusJson(fakeHome, srcDir);
        Check(statusDrift["outOfSyncHostCount"]!.GetValue<int>() == 1,
            "BuildStatusJson detects drift when installed skill differs from bundled source");

        Check(Skill.SyncDirectory(srcDir, claudeDst) == "external" &&
              Skill.SyncDirectory(srcDir, claudeDst, true) == "adopt_mismatch" &&
              Skill.RemoveManaged(claudeDst) == "external", "protect modified external install");
        string managed = Path.Combine(fakeHome, ".codex", "skills", "solidworks");
        string primary = Path.Combine(fakeHome, ".agents", "skills", "solidworks");
        Check(Skill.SyncDirectory(srcDir, managed) == "installed" &&
              Skill.SyncDirectory(srcDir, managed) == "unchanged", "repeat install does not write");
        Check(!Skill.ResolveTargetDirectories(fakeHome, "auto", false).Any(t => t.Host == "agents"),
            "legacy Codex installation suppresses duplicate");
        Skill.MirrorSkillDirectory(srcDir, primary);
        Check(Skill.DeduplicateCodex(fakeHome) == "protected", "dedupe preserves identical external installs");
        Check(Skill.SyncDirectory(srcDir, primary) == "external" &&
              Skill.RemoveManaged(primary) == "external" &&
              Skill.SyncDirectory(srcDir, primary, true) == "adopted", "only explicit adoption takes ownership");
        Check(Skill.BuildStatusJson(fakeHome, srcDir)["codexDuplicate"]!.GetValue<bool>() &&
              !Skill.ResolveTargetDirectories(fakeHome, "auto", false).Any(t => t.Host == "codex"),
            "dual installation reported without creating another target");
        Check(Skill.DeduplicateCodex(fakeHome) == "removed" && !Directory.Exists(managed) &&
              Directory.Exists(primary) && Skill.DeduplicateCodex(fakeHome) == "no_duplicate", "safe idempotent deduplication");
        File.WriteAllText(Path.Combine(srcDir, "SKILL.md"), "---\nname: solidworks\nmetadata:\n  version: \"2.0.0\"\n---\n");
        File.Delete(Path.Combine(srcDir, "references", "a.md"));
        Check(Skill.SyncDirectory(srcDir, primary) == "updated" && !File.Exists(Path.Combine(primary,"references","a.md")),
            "upgrade cleans obsolete managed files");
        File.WriteAllText(Path.Combine(srcDir,"SKILL.md"), "---\nname: solidworks\nmetadata:\n  version: \"1.0.0\"\n---\n");
        Check(Skill.SyncDirectory(srcDir, primary) == "newer", "refuse automatic downgrade");
        File.WriteAllText(Path.Combine(primary, "notes.md"), "local");
        Check(Skill.SyncDirectory(srcDir, primary) == "modified" && Skill.RemoveManaged(primary) == "modified" &&
              File.ReadAllText(Path.Combine(primary, "notes.md")) == "local", "sync and uninstall preserve edits");
        Check(Skill.SyncDirectory(srcDir, Path.Combine(srcDir, "nested")) == "overlap", "reject nested targets");

        // Antigravity: clean ~/.gemini/config uses ~/.agents without duplicating into ~/.gemini/config/skills
        var agyHome = Path.Combine(tempRoot, "agy-home");
        Directory.CreateDirectory(Path.Combine(agyHome, ".gemini", "config"));
        var agyCleanTargets = Skill.ResolveTargetDirectories(agyHome, "auto", false);
        Check(agyCleanTargets.Count == 1 && agyCleanTargets[0].Host == "agents",
            "ResolveTargetDirectories auto avoids duplicating into ~/.gemini/config/skills on clean Antigravity home");

        // Antigravity plugin install is detected and suppresses duplicate loose skill installs
        var agyPluginSkill = Path.Combine(agyHome, ".gemini", "config", "plugins", "solidworks", "skills", "solidworks");
        Skill.MirrorSkillDirectory(srcDir, agyPluginSkill);
        var agyPluginStatus = Skill.BuildStatusJson(agyHome, srcDir);
        Check(agyPluginStatus["installedHostCount"]!.GetValue<int>() == 1
            && agyPluginStatus["outOfSyncHostCount"]!.GetValue<int>() == 0
            && !agyPluginStatus["antigravityDuplicate"]!.GetValue<bool>()
            && Skill.ResolveTargetDirectories(agyHome, "auto", false).Count == 0,
            "Antigravity plugin skill is recognized and suppresses loose auto install");

        // Separate loose copy alongside plugin triggers antigravityDuplicate
        var agyLoose = Path.Combine(agyHome, ".gemini", "config", "skills", "solidworks");
        Skill.MirrorSkillDirectory(srcDir, agyLoose);
        Check(Skill.BuildStatusJson(agyHome, srcDir)["antigravityDuplicate"]!.GetValue<bool>(),
            "BuildStatusJson flags antigravityDuplicate when plugin and loose skill coexist");
        Directory.Delete(Path.Combine(agyHome, ".gemini", "config", "plugins"), recursive: true);
        var agyLegacyTargets = Skill.ResolveTargetDirectories(agyHome, "auto", false);
        Check(agyLegacyTargets.Count == 1 && agyLegacyTargets[0].Host == "antigravity",
            "Existing ~/.gemini/config/skills install is reused without creating ~/.agents duplicate");

        // Invalid source without SKILL.md is rejected
        var invalidSrc = Path.Combine(tempRoot, "not-a-skill");
        Directory.CreateDirectory(invalidSrc);
        bool rejectedInvalid = false;
        try { SolidworksMcp.Cli.CliSkillManager.MirrorSkillDirectory(invalidSrc, claudeDst); }
        catch (InvalidOperationException) { rejectedInvalid = true; }
        Check(rejectedInvalid, "MirrorSkillDirectory rejects source missing SKILL.md");
    }
    finally
    {
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }
}

sealed class FakeFlowParameter(int status, double value, Exception? error = null)
{
    public int GetValue(out double val)
    {
        if (error is not null) throw error;
        val = value;
        return status;
    }
}
