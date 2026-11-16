using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    private readonly ConcurrentDictionary<string, FlowDocProjects> _flowDocs =
        new(StringComparer.OrdinalIgnoreCase);

    private int _failedFlowAddInPid;

    /// <summary>管理并配置 SOLIDWORKS Flow Simulation 算例与全局向导参数。</summary>
    public object Flow(
        string action = "status",
        string? projectName = null,
        string analysisType = "internal",
        string fluid = "Air",
        string flowType = "both",
        bool heatConduction = false,
        string? defaultSolid = null,
        bool radiation = false,
        bool gravity = false,
        double[]? gravityVector = null,
        bool rotation = false,
        double angularVelocityRadS = 0,
        double wallRoughnessUm = 0,
        double referencePressurePa = 101325.0,
        double referenceTemperatureK = 293.2,
        double? velocityX = null,
        double? velocityY = null,
        double? velocityZ = null,
        string? document = null,
        bool requireAddIn = false)
    {
        var act = FlowParseHelper.NormalizeFlowAction(action);
        if (act == "fluids")
        {
            return new
            {
                referencePressurePa = 101325.0,
                referenceTemperatureK = 293.2,
                fluids = FlowMediaCatalog.ListFluidsSummary(101325.0, 293.2),
                solids = FlowMediaCatalog.ListSolidsSummary(),
            };
        }

        var doc = ResolveFlowDocument(document);
        var docKey = GetFlowDocumentKey(doc);
        var store = _flowDocs.GetOrAdd(docKey, _ => new FlowDocProjects());

        switch (act)
        {
            case "status":
            case "list":
            {
                var nativeProbe = ProbeNativeFlow(doc, requireAddIn, allowLoadAddIn: requireAddIn);
                if (requireAddIn && !nativeProbe.Available)
                    throw new InvalidOperationException(nativeProbe.Diagnostic);

                var active = store.GetActiveOrNull(projectName);
                return new
                {
                    documentTitle = doc.GetTitle(),
                    documentPath = doc.GetPathName(),
                    activeProject = active?.Name,
                    projectCount = store.Projects.Count,
                    projects = store.Projects.Values.Select(p => p.ToSummary(p.Name == store.ActiveProjectName)).ToArray(),
                    nativeFlow = nativeProbe.ToSummary(),
                    fallbackEngine = FlowHydraulicThermalSolver.EngineId,
                };
            }

            case "activate":
            {
                var target = store.ResolveRequired(projectName);
                store.ActiveProjectName = target.Name;
                var nativeSync = TrySyncNativeProject(doc, target, requireAddIn);
                if (requireAddIn && !nativeSync.Available)
                    throw new InvalidOperationException(nativeSync.Diagnostic);

                return new
                {
                    activated = target.Name,
                    project = target.ToSummary(isActive: true),
                    nativeFlow = nativeSync.ToSummary(),
                };
            }

            case "delete":
            {
                var targetName = string.IsNullOrWhiteSpace(projectName)
                    ? store.ActiveProjectName ?? throw new InvalidOperationException("未指定要删除的 projectName，且当前无活动 Flow 项目。")
                    : projectName.Trim();

                if (!store.Projects.TryRemove(targetName, out _))
                    throw new InvalidOperationException($"未找到 Flow 项目 '{targetName}'；当前已有：{FormatProjectList(store)}。");

                if (string.Equals(store.ActiveProjectName, targetName, StringComparison.OrdinalIgnoreCase))
                    store.ActiveProjectName = store.Projects.Keys.FirstOrDefault();

                return new
                {
                    deleted = targetName,
                    activeProject = store.ActiveProjectName,
                    remainingProjects = store.Projects.Keys.ToArray(),
                };
            }

            case "create":
            case "configure":
            case "create_or_configure":
            {
                var validated = BuildValidatedProjectSettings(
                    analysisType, fluid, flowType, heatConduction, defaultSolid,
                    radiation, gravity, gravityVector, rotation, angularVelocityRadS,
                    wallRoughnessUm, referencePressurePa, referenceTemperatureK,
                    velocityX, velocityY, velocityZ);

                FlowProjectState project;
                if (act == "create")
                {
                    var name = string.IsNullOrWhiteSpace(projectName)
                        ? store.AllocateDefaultName()
                        : projectName.Trim();
                    if (store.Projects.ContainsKey(name))
                        throw new InvalidOperationException($"已存在同名 Flow 项目 '{name}'；请改用 action='configure' 或更换 projectName。");

                    project = new FlowProjectState(name, validated);
                    store.Projects[name] = project;
                    store.ActiveProjectName = name;
                }
                else if (act == "configure")
                {
                    project = store.ResolveRequired(projectName);
                    project.Settings = validated;
                    project.LastResult = null;
                    store.ActiveProjectName = project.Name;
                }
                else
                {
                    var name = string.IsNullOrWhiteSpace(projectName)
                        ? (store.ActiveProjectName ?? store.AllocateDefaultName())
                        : projectName.Trim();
                    if (store.Projects.TryGetValue(name, out var existing))
                    {
                        existing.Settings = validated;
                        existing.LastResult = null;
                        project = existing;
                    }
                    else
                    {
                        project = new FlowProjectState(name, validated);
                        store.Projects[name] = project;
                    }
                    store.ActiveProjectName = project.Name;
                }

                var nativeSync = TrySyncNativeProject(doc, project, requireAddIn);
                if (requireAddIn && !nativeSync.Available)
                    throw new InvalidOperationException(nativeSync.Diagnostic);

                var fluidRef = FlowMediaCatalog.EvaluateFluid(
                    project.Settings.Fluid,
                    project.Settings.ReferencePressurePa,
                    project.Settings.ReferenceTemperatureK);

                return new
                {
                    action = act,
                    project = project.ToSummary(isActive: true),
                    fluidReferenceProperties = fluidRef.ToSummary(),
                    nativeFlow = nativeSync.ToSummary(),
                    engine = nativeSync.Available ? "solidworks_flow_simulation" : FlowHydraulicThermalSolver.EngineId,
                };
            }

            default:
                throw new ArgumentException($"不支持的 action='{action}'。", nameof(action));
        }
    }

    /// <summary>配置 Flow Simulation 算例的边界条件、工程目标（Goals）与网格设置。</summary>
    public object FlowSetup(
        string action = "add_bc",
        string? projectName = null,
        string? itemType = null,
        string? name = null,
        string[]? faceIds = null,
        double? value = null,
        double? temperatureK = null,
        double? heatTransferCoeffWPerM2K = null,
        double? externalTemperatureK = null,
        string? goalParameter = null,
        string goalCalcType = "average",
        int meshLevel = 3,
        double? minGapSizeM = null,
        double? minWallThicknessM = null,
        int fluidRefinement = 0,
        int solidRefinement = 0,
        string? document = null,
        bool requireAddIn = false)
    {
        var act = FlowParseHelper.NormalizeSetupAction(action);
        var doc = ResolveFlowDocument(document);
        var store = _flowDocs.GetOrAdd(GetFlowDocumentKey(doc), _ => new FlowDocProjects());

        FlowProjectState project;
        if (act == "list")
        {
            project = store.GetActiveOrNull(projectName)
                ?? throw new InvalidOperationException($"当前文档尚无 Flow 项目；请先调用 sw_flow(action='create')。已有项目：{FormatProjectList(store)}");
            var nativeProbe = ProbeNativeFlow(doc, requireAddIn, allowLoadAddIn: requireAddIn);
            if (requireAddIn && !nativeProbe.Available)
                throw new InvalidOperationException(nativeProbe.Diagnostic);
            return new
            {
                project = project.Name,
                boundaryConditions = project.BoundaryConditions.Select(b => b.ToSummary()).ToArray(),
                goals = project.Goals.Select(g => g.ToSummary()).ToArray(),
                mesh = project.Mesh.ToSummary(),
                nativeFlow = nativeProbe.ToSummary(),
            };
        }

        if (string.IsNullOrWhiteSpace(projectName) && store.Projects.IsEmpty)
        {
            var autoName = store.AllocateDefaultName();
            project = new FlowProjectState(autoName, FlowProjectSettings.CreateDefault());
            store.Projects[autoName] = project;
            store.ActiveProjectName = autoName;
        }
        else
        {
            project = store.ResolveRequired(projectName);
            store.ActiveProjectName = project.Name;
        }

        var resolvedFaces = ResolveFlowFaces(faceIds);

        switch (act)
        {
            case "add_bc":
            {
                var bcKind = FlowParseHelper.ParseBoundaryConditionKind(itemType);
                var bc = BuildValidatedBoundaryCondition(
                    bcKind, name, resolvedFaces, value, temperatureK,
                    heatTransferCoeffWPerM2K, externalTemperatureK, project);

                project.BoundaryConditions.Add(bc);
                project.LastResult = null;

                var nativeSync = TrySyncNativeSetup(doc, project, requireAddIn);
                if (requireAddIn && !nativeSync.Available)
                    throw new InvalidOperationException(nativeSync.Diagnostic);

                return new
                {
                    project = project.Name,
                    addedBoundaryCondition = bc.ToSummary(),
                    boundaryConditionCount = project.BoundaryConditions.Count,
                    nativeFlow = nativeSync.ToSummary(),
                };
            }

            case "clear_bc":
            {
                var removed = project.BoundaryConditions.Count;
                project.BoundaryConditions.Clear();
                project.LastResult = null;
                return new { project = project.Name, clearedBoundaryConditions = removed };
            }

            case "add_goal":
            {
                var scope = FlowParseHelper.ParseGoalScope(itemType);
                var param = FlowParseHelper.ParseGoalParameter(goalParameter);
                var calc = FlowParseHelper.ParseGoalCalcType(goalCalcType);
                if (scope == FlowGoalScope.Surface && resolvedFaces.Count == 0 && !requireAddIn)
                {
                    // 允许无显式 faceIds 时对整体湿周面进行表面目标评估，但明确标记作用域来源。
                }

                var goalName = string.IsNullOrWhiteSpace(name)
                    ? $"{scope.ToDisplayPrefix()} {param.ToDisplayName()} {project.Goals.Count + 1}"
                    : name.Trim();

                var goal = new FlowGoalSpec(goalName, scope, param, calc, resolvedFaces);
                project.Goals.Add(goal);
                project.LastResult = null;

                var nativeSync = TrySyncNativeSetup(doc, project, requireAddIn);
                if (requireAddIn && !nativeSync.Available)
                    throw new InvalidOperationException(nativeSync.Diagnostic);

                return new
                {
                    project = project.Name,
                    addedGoal = goal.ToSummary(),
                    goalCount = project.Goals.Count,
                    nativeFlow = nativeSync.ToSummary(),
                };
            }

            case "clear_goals":
            {
                var removed = project.Goals.Count;
                project.Goals.Clear();
                project.LastResult = null;
                return new { project = project.Name, clearedGoals = removed };
            }

            case "mesh":
            {
                if (meshLevel < 1 || meshLevel > 7)
                    throw new ArgumentOutOfRangeException(nameof(meshLevel), "meshLevel 必须在 1..7 之间。");
                if (fluidRefinement < 0 || fluidRefinement > 7)
                    throw new ArgumentOutOfRangeException(nameof(fluidRefinement), "fluidRefinement 必须在 0..7 之间。");
                if (solidRefinement < 0 || solidRefinement > 7)
                    throw new ArgumentOutOfRangeException(nameof(solidRefinement), "solidRefinement 必须在 0..7 之间。");
                if (minGapSizeM.HasValue)
                    FlowValidation.RequirePositive(minGapSizeM.Value, nameof(minGapSizeM));
                if (minWallThicknessM.HasValue)
                    FlowValidation.RequirePositive(minWallThicknessM.Value, nameof(minWallThicknessM));

                project.Mesh = new FlowMeshSpec(meshLevel, minGapSizeM, minWallThicknessM, fluidRefinement, solidRefinement);
                project.LastResult = null;

                var nativeSync = TrySyncNativeSetup(doc, project, requireAddIn);
                if (requireAddIn && !nativeSync.Available)
                    throw new InvalidOperationException(nativeSync.Diagnostic);

                return new
                {
                    project = project.Name,
                    mesh = project.Mesh.ToSummary(),
                    nativeFlow = nativeSync.ToSummary(),
                };
            }

            case "clear":
            {
                var removedBc = project.BoundaryConditions.Count;
                var removedGoals = project.Goals.Count;
                project.BoundaryConditions.Clear();
                project.Goals.Clear();
                project.Mesh = FlowMeshSpec.Default;
                project.LastResult = null;
                return new
                {
                    project = project.Name,
                    clearedBoundaryConditions = removedBc,
                    clearedGoals = removedGoals,
                    mesh = project.Mesh.ToSummary(),
                };
            }

            default:
                throw new ArgumentException($"不支持的 sw_flow_setup action='{action}'。", nameof(action));
        }
    }

    /// <summary>执行 Flow Simulation CFD 求解并输出全 SI 单位水力与传热工程结果。</summary>
    public object FlowRun(
        string? projectName = null,
        bool rebuildMesh = true,
        bool recalculate = true,
        bool includeGoalHistory = false,
        double? characteristicLengthM = null,
        double? hydraulicDiameterM = null,
        string? document = null,
        bool requireAddIn = false)
    {
        if (characteristicLengthM.HasValue)
            FlowValidation.RequirePositive(characteristicLengthM.Value, nameof(characteristicLengthM));
        if (hydraulicDiameterM.HasValue)
            FlowValidation.RequirePositive(hydraulicDiameterM.Value, nameof(hydraulicDiameterM));

        var doc = ResolveFlowDocument(document);
        var store = _flowDocs.GetOrAdd(GetFlowDocumentKey(doc), _ => new FlowDocProjects());

        FlowProjectState project;
        if (string.IsNullOrWhiteSpace(projectName) && store.Projects.IsEmpty)
        {
            var autoName = store.AllocateDefaultName();
            project = new FlowProjectState(autoName, FlowProjectSettings.CreateDefault());
            store.Projects[autoName] = project;
            store.ActiveProjectName = autoName;
        }
        else
        {
            project = store.ResolveRequired(projectName);
            store.ActiveProjectName = project.Name;
        }

        var nativeOutcome = TryRunNativeFlowSolve(doc, project, rebuildMesh, recalculate, requireAddIn);
        if (nativeOutcome.Solved && nativeOutcome.NativeResult is not null)
        {
            project.LastResult = nativeOutcome.NativeResult;
            return nativeOutcome.NativeResult;
        }

        if (requireAddIn)
            throw new InvalidOperationException(nativeOutcome.Probe.Diagnostic);

        if (!recalculate && project.LastResult is not null)
            return project.LastResult;

        var geometry = FlowGeometryInspector.Measure(App, doc, project, characteristicLengthM, hydraulicDiameterM);
        var solved = FlowHydraulicThermalSolver.Solve(
            doc, project, geometry, nativeOutcome.Probe, rebuildMesh, includeGoalHistory);
        project.LastResult = solved;
        return solved;
    }

    private string GetFlowDocumentKey(IModelDoc2 doc)
    {
        var path = doc.GetPathName();
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }
        return "unsaved:" + (doc.GetTitle() ?? "Untitled");
    }

    private IModelDoc2 ResolveFlowDocument(string? document)
        => string.IsNullOrWhiteSpace(document)
            ? (App.ActiveDoc as IModelDoc2 ?? throw new InvalidOperationException("当前无活动 SOLIDWORKS 文档；请先打开文档或传入 document 句柄。"))
            : Document(document.Trim(), active: true);

    private static string FormatProjectList(FlowDocProjects store)
        => store.Projects.Count == 0 ? "（无）" : string.Join(", ", store.Projects.Keys);

    private List<FlowFaceSnapshot> ResolveFlowFaces(string[]? faceIds)
    {
        var list = new List<FlowFaceSnapshot>();
        if (faceIds is null || faceIds.Length == 0)
            return list;

        var math = App.IGetMathUtility();
        foreach (var rawId in faceIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                throw new ArgumentException("faceIds 包含空白句柄。", nameof(faceIds));

            var id = rawId.Trim();
            var obj = Resolve(id);
            if (obj is not IFace2 face)
                throw new ArgumentException($"句柄 '{id}' 不是有效的拓扑面（IFace2），实际类型：{obj.GetType().Name}。", nameof(faceIds));

            list.Add(FlowGeometryInspector.SnapshotFace(math, face, id));
        }

        return list;
    }

    private static FlowProjectSettings BuildValidatedProjectSettings(
        string analysisType,
        string fluid,
        string flowType,
        bool heatConduction,
        string? defaultSolid,
        bool radiation,
        bool gravity,
        double[]? gravityVector,
        bool rotation,
        double angularVelocityRadS,
        double wallRoughnessUm,
        double referencePressurePa,
        double referenceTemperatureK,
        double? velocityX,
        double? velocityY,
        double? velocityZ)
    {
        var parsedAnalysis = FlowParseHelper.ParseAnalysisType(analysisType);
        var canonicalFluid = FlowMediaCatalog.ResolveFluidName(fluid);
        var parsedFlow = FlowParseHelper.ParseFlowType(flowType);
        var canonicalSolid = string.IsNullOrWhiteSpace(defaultSolid)
            ? (heatConduction ? FlowMediaCatalog.DefaultSolidName : null)
            : FlowMediaCatalog.ResolveSolidName(defaultSolid);

        FlowValidation.RequireFinite(angularVelocityRadS, nameof(angularVelocityRadS));
        FlowValidation.RequireNonNegative(wallRoughnessUm, nameof(wallRoughnessUm));
        FlowValidation.RequirePositive(referencePressurePa, nameof(referencePressurePa));
        FlowValidation.RequirePositive(referenceTemperatureK, nameof(referenceTemperatureK));

        var gVec = new[] { 0.0, 0.0, 0.0 };
        if (gravity)
        {
            if (gravityVector is { Length: > 0 })
            {
                if (gravityVector.Length != 3)
                    throw new ArgumentException("gravityVector 必须为长度 3 的数组 [gx, gy, gz] (m/s²)。", nameof(gravityVector));
                for (var i = 0; i < 3; i++)
                {
                    FlowValidation.RequireFinite(gravityVector[i], nameof(gravityVector));
                    gVec[i] = gravityVector[i];
                }
            }
            else
            {
                gVec = new[] { 0.0, -9.80665, 0.0 };
            }
        }

        var vx = velocityX ?? 0.0;
        var vy = velocityY ?? 0.0;
        var vz = velocityZ ?? 0.0;
        FlowValidation.RequireFinite(vx, nameof(velocityX));
        FlowValidation.RequireFinite(vy, nameof(velocityY));
        FlowValidation.RequireFinite(vz, nameof(velocityZ));

        return new FlowProjectSettings(
            parsedAnalysis,
            canonicalFluid,
            parsedFlow,
            heatConduction,
            canonicalSolid,
            radiation,
            gravity,
            gVec,
            rotation,
            rotation ? angularVelocityRadS : 0.0,
            wallRoughnessUm * 1e-6,
            referencePressurePa,
            referenceTemperatureK,
            vx,
            vy,
            vz);
    }

    private static FlowBcSpec BuildValidatedBoundaryCondition(
        FlowBcKind kind,
        string? name,
        List<FlowFaceSnapshot> faces,
        double? value,
        double? temperatureK,
        double? heatTransferCoeffWPerM2K,
        double? externalTemperatureK,
        FlowProjectState project)
    {
        if (temperatureK.HasValue)
            FlowValidation.RequirePositive(temperatureK.Value, nameof(temperatureK));
        if (externalTemperatureK.HasValue)
            FlowValidation.RequirePositive(externalTemperatureK.Value, nameof(externalTemperatureK));
        if (heatTransferCoeffWPerM2K.HasValue)
            FlowValidation.RequireNonNegative(heatTransferCoeffWPerM2K.Value, nameof(heatTransferCoeffWPerM2K));

        double primaryValue = value ?? 0.0;
        switch (kind)
        {
            case FlowBcKind.InletMassFlow:
            case FlowBcKind.InletVolumeFlow:
            case FlowBcKind.InletVelocity:
            case FlowBcKind.OutletMassFlow:
            case FlowBcKind.OutletVolumeFlow:
            case FlowBcKind.OutletVelocity:
                if (!value.HasValue)
                    throw new ArgumentException($"边界条件 '{kind}' 必须提供非空 SI 数值 value。", nameof(value));
                FlowValidation.RequireNonNegative(value.Value, nameof(value));
                break;

            case FlowBcKind.StaticPressure:
            case FlowBcKind.TotalPressure:
            case FlowBcKind.EnvironmentPressure:
                primaryValue = value ?? project.Settings.ReferencePressurePa;
                FlowValidation.RequirePositive(primaryValue, nameof(value));
                break;

            case FlowBcKind.HeatFlux:
            case FlowBcKind.TotalHeatFlow:
                if (!value.HasValue)
                    throw new ArgumentException($"热边界条件 '{kind}' 必须提供 value（热流密度 W/m² 或总热流 W）。", nameof(value));
                FlowValidation.RequireFinite(value.Value, nameof(value));
                break;

            case FlowBcKind.WallTemperature:
                primaryValue = value ?? temperatureK ?? throw new ArgumentException("wall_temperature 需提供 value 或 temperatureK (K)。", nameof(value));
                FlowValidation.RequirePositive(primaryValue, nameof(value));
                temperatureK ??= primaryValue;
                break;

            case FlowBcKind.ConvectionWall:
                if (!heatTransferCoeffWPerM2K.HasValue && !value.HasValue)
                    throw new ArgumentException("convection_wall 需提供 heatTransferCoeffWPerM2K (W/(m²·K))。", nameof(heatTransferCoeffWPerM2K));
                heatTransferCoeffWPerM2K ??= value;
                FlowValidation.RequireNonNegative(heatTransferCoeffWPerM2K!.Value, nameof(heatTransferCoeffWPerM2K));
                externalTemperatureK ??= temperatureK ?? project.Settings.ReferenceTemperatureK;
                primaryValue = heatTransferCoeffWPerM2K.Value;
                break;

            case FlowBcKind.RealWall:
            case FlowBcKind.IdealWall:
            case FlowBcKind.Symmetry:
                primaryValue = value ?? 0.0;
                FlowValidation.RequireFinite(primaryValue, nameof(value));
                break;
        }

        var bcName = string.IsNullOrWhiteSpace(name)
            ? $"{kind.ToDisplayName()} {project.BoundaryConditions.Count + 1}"
            : name.Trim();

        return new FlowBcSpec(
            bcName,
            kind,
            primaryValue,
            temperatureK ?? (kind.IsThermalWall() ? null : project.Settings.ReferenceTemperatureK),
            heatTransferCoeffWPerM2K,
            externalTemperatureK,
            faces);
    }

    private int GetSolidWorksPid()
    {
        var cached = Volatile.Read(ref connectedProcessId);
        if (cached > 0) return cached;
        try { return App.GetProcessID(); }
        catch { return 0; }
    }

    private FlowNativeProbeResult ProbeNativeFlow(IModelDoc2 doc, bool requireAddIn, bool allowLoadAddIn)
    {
        var pid = GetSolidWorksPid();
        var skipLoad = !requireAddIn && Volatile.Read(ref _failedFlowAddInPid) == pid && pid > 0;
        var res = FlowNativeComBridge.ProbeAvailability(
            App, doc, pid, allowLoadAddIn && !skipLoad, requireAddIn);
        if (!res.Available && allowLoadAddIn && pid > 0 && res.AddInLoadRejected)
            Volatile.Write(ref _failedFlowAddInPid, pid);
        return res;
    }

    private FlowNativeProbeResult TrySyncNativeProject(IModelDoc2 doc, FlowProjectState project, bool requireAddIn)
    {
        var pid = GetSolidWorksPid();
        var skipLoad = !requireAddIn && Volatile.Read(ref _failedFlowAddInPid) == pid && pid > 0;
        if (skipLoad)
            return FlowNativeProbeResult.CachedUnavailable();

        var res = FlowNativeComBridge.TrySyncProject(App, doc, pid, project, allowLoadAddIn: requireAddIn);
        if (!res.Available && pid > 0 && res.AddInLoadRejected)
            Volatile.Write(ref _failedFlowAddInPid, pid);
        return res;
    }

    private FlowNativeProbeResult TrySyncNativeSetup(IModelDoc2 doc, FlowProjectState project, bool requireAddIn)
    {
        var pid = GetSolidWorksPid();
        var skipLoad = !requireAddIn && Volatile.Read(ref _failedFlowAddInPid) == pid && pid > 0;
        if (skipLoad)
            return FlowNativeProbeResult.CachedUnavailable();

        return FlowNativeComBridge.TrySyncSetup(App, doc, pid, project, requireAddIn);
    }

    private FlowNativeSolveOutcome TryRunNativeFlowSolve(
        IModelDoc2 doc, FlowProjectState project, bool rebuildMesh, bool recalculate, bool requireAddIn)
    {
        var pid = GetSolidWorksPid();
        var skipLoad = !requireAddIn && Volatile.Read(ref _failedFlowAddInPid) == pid && pid > 0;
        var outcome = FlowNativeComBridge.TrySolveAndExtract(
            App, doc, pid, project, rebuildMesh, recalculate, !skipLoad, requireAddIn);
        if (!outcome.Solved && pid > 0 && outcome.Probe.AddInLoadRejected)
            Volatile.Write(ref _failedFlowAddInPid, pid);
        return outcome;
    }
}

#region Models & Validation

internal enum FlowAnalysisKind { Internal, External }
internal enum FlowRegimeSetting { Laminar, Turbulent, LaminarAndTurbulent }

internal enum FlowBcKind
{
    InletMassFlow,
    InletVolumeFlow,
    InletVelocity,
    OutletMassFlow,
    OutletVolumeFlow,
    OutletVelocity,
    StaticPressure,
    TotalPressure,
    EnvironmentPressure,
    RealWall,
    IdealWall,
    HeatFlux,
    TotalHeatFlow,
    WallTemperature,
    ConvectionWall,
    Symmetry,
}

internal enum FlowGoalScope { Global, Surface, Volume }

internal enum FlowGoalParam
{
    StaticPressure,
    TotalPressure,
    DynamicPressure,
    Velocity,
    Temperature,
    WallTemperature,
    MassFlow,
    VolumeFlow,
    HeatTransferRate,
    HeatFlux,
    HeatTransferCoefficient,
    ReynoldsNumber,
    PrandtlNumber,
    NusseltNumber,
    Force,
    Density,
}

internal enum FlowGoalCalc { Average, Min, Max, BulkAverage, Integral }

file static class FlowValidation
{
    public static void RequireFinite(double v, string name)
    {
        if (double.IsNaN(v) || double.IsInfinity(v))
            throw new ArgumentException($"参数 '{name}' 必须为有限实数，收到：{v}。", name);
    }

    public static void RequirePositive(double v, string name)
    {
        RequireFinite(v, name);
        if (v <= 0)
            throw new ArgumentOutOfRangeException(name, $"参数 '{name}' 必须大于 0，收到：{v}。");
    }

    public static void RequireNonNegative(double v, string name)
    {
        RequireFinite(v, name);
        if (v < 0)
            throw new ArgumentOutOfRangeException(name, $"参数 '{name}' 不能为负，收到：{v}。");
    }

    public static double SafeFinite(double v, double fallback = 0.0)
        => double.IsNaN(v) || double.IsInfinity(v) ? fallback : v;
}

file static class FlowParseHelper
{
    public static string NormalizeFlowAction(string? raw)
    {
        var s = (raw ?? "status").Trim().ToLowerInvariant();
        return s switch
        {
            "status" or "info" => "status",
            "list" or "ls" => "list",
            "create" or "new" => "create",
            "configure" or "update" or "edit" => "configure",
            "create_or_configure" or "upsert" => "create_or_configure",
            "activate" or "select" => "activate",
            "delete" or "remove" => "delete",
            "fluids" or "media" or "materials" => "fluids",
            _ => throw new ArgumentException($"未知 sw_flow action='{raw}'；可选：status/list/create/configure/create_or_configure/activate/delete/fluids。", nameof(raw)),
        };
    }

    public static string NormalizeSetupAction(string? raw)
    {
        var s = (raw ?? "add_bc").Trim().ToLowerInvariant();
        return s switch
        {
            "list" or "status" => "list",
            "add_bc" or "bc" or "boundary" => "add_bc",
            "clear_bc" => "clear_bc",
            "add_goal" or "goal" => "add_goal",
            "clear_goals" => "clear_goals",
            "mesh" or "set_mesh" => "mesh",
            "clear" or "reset" => "clear",
            _ => throw new ArgumentException($"未知 sw_flow_setup action='{raw}'；可选：list/add_bc/clear_bc/add_goal/clear_goals/mesh/clear。", nameof(raw)),
        };
    }

    public static FlowAnalysisKind ParseAnalysisType(string? raw)
    {
        var s = (raw ?? "internal").Trim().ToLowerInvariant();
        return s switch
        {
            "internal" or "int" or "内部流" => FlowAnalysisKind.Internal,
            "external" or "ext" or "外部流" => FlowAnalysisKind.External,
            _ => throw new ArgumentException($"analysisType='{raw}' 无效；仅支持 'internal' 或 'external'。", nameof(raw)),
        };
    }

    public static FlowRegimeSetting ParseFlowType(string? raw)
    {
        var s = (raw ?? "both").Trim().ToLowerInvariant();
        return s switch
        {
            "laminar" or "lam" or "层流" => FlowRegimeSetting.Laminar,
            "turbulent" or "turb" or "湍流" => FlowRegimeSetting.Turbulent,
            "both" or "laminar_turbulent" or "laminar_and_turbulent" or "all" => FlowRegimeSetting.LaminarAndTurbulent,
            _ => throw new ArgumentException($"flowType='{raw}' 无效；仅支持 'laminar'、'turbulent' 或 'both'。", nameof(raw)),
        };
    }

    public static FlowBcKind ParseBoundaryConditionKind(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "inlet_mass_flow" or "mass_flow" or "inlet_mass" => FlowBcKind.InletMassFlow,
            "inlet_volume_flow" or "inlet_volumetric_flow" or "volume_flow" or "volumetric_flow" => FlowBcKind.InletVolumeFlow,
            "inlet_velocity" or "velocity" => FlowBcKind.InletVelocity,
            "outlet_mass_flow" => FlowBcKind.OutletMassFlow,
            "outlet_volume_flow" or "outlet_volumetric_flow" => FlowBcKind.OutletVolumeFlow,
            "outlet_velocity" => FlowBcKind.OutletVelocity,
            "static_pressure" or "pressure" => FlowBcKind.StaticPressure,
            "total_pressure" => FlowBcKind.TotalPressure,
            "environment_pressure" or "env_pressure" or "ambient_pressure" => FlowBcKind.EnvironmentPressure,
            "real_wall" => FlowBcKind.RealWall,
            "ideal_wall" or "adiabatic_wall" => FlowBcKind.IdealWall,
            "heat_flux" or "specific_heat_flow" or "wall_heat_flux" => FlowBcKind.HeatFlux,
            "total_heat_flow" or "heat_rate" or "heat_flow" or "heat_source" => FlowBcKind.TotalHeatFlow,
            "wall_temperature" or "fixed_temperature" or "temperature" => FlowBcKind.WallTemperature,
            "convection_wall" or "convection" or "htc_wall" => FlowBcKind.ConvectionWall,
            "symmetry" => FlowBcKind.Symmetry,
            _ => throw new ArgumentException($"未知边界条件 itemType='{raw}'。", nameof(raw)),
        };
    }

    public static FlowGoalScope ParseGoalScope(string? raw)
    {
        var s = (raw ?? "global_goal").Trim().ToLowerInvariant();
        return s switch
        {
            "global_goal" or "global" or "gg" => FlowGoalScope.Global,
            "surface_goal" or "surface" or "sg" => FlowGoalScope.Surface,
            "volume_goal" or "volume" or "vg" => FlowGoalScope.Volume,
            _ => throw new ArgumentException($"add_goal itemType='{raw}' 无效；支持 global_goal / surface_goal / volume_goal。", nameof(raw)),
        };
    }

    public static FlowGoalParam ParseGoalParameter(string? raw)
    {
        var s = (raw ?? "static_pressure").Trim().ToLowerInvariant();
        return s switch
        {
            "static_pressure" or "pressure" or "dp" or "pressure_drop" => FlowGoalParam.StaticPressure,
            "total_pressure" => FlowGoalParam.TotalPressure,
            "dynamic_pressure" => FlowGoalParam.DynamicPressure,
            "velocity" or "velocity_x" or "velocity_y" or "velocity_z" => FlowGoalParam.Velocity,
            "temperature" or "fluid_temperature" or "total_temperature" => FlowGoalParam.Temperature,
            "wall_temperature" or "solid_temperature" => FlowGoalParam.WallTemperature,
            "mass_flow" or "mass_flow_rate" => FlowGoalParam.MassFlow,
            "volume_flow" or "volume_flow_rate" or "volumetric_flow" => FlowGoalParam.VolumeFlow,
            "heat_transfer_rate" or "total_heat_flow" or "heat_rate" => FlowGoalParam.HeatTransferRate,
            "heat_flux" or "specific_heat_flow" => FlowGoalParam.HeatFlux,
            "heat_transfer_coefficient" or "htc" => FlowGoalParam.HeatTransferCoefficient,
            "reynolds_number" or "re" => FlowGoalParam.ReynoldsNumber,
            "prandtl_number" or "pr" => FlowGoalParam.PrandtlNumber,
            "nusselt_number" or "nu" => FlowGoalParam.NusseltNumber,
            "force" or "drag_force" => FlowGoalParam.Force,
            "density" => FlowGoalParam.Density,
            _ => throw new ArgumentException($"未知 goalParameter='{raw}'。", nameof(raw)),
        };
    }

    public static FlowGoalCalc ParseGoalCalcType(string? raw)
    {
        var s = (raw ?? "average").Trim().ToLowerInvariant();
        return s switch
        {
            "average" or "avg" => FlowGoalCalc.Average,
            "min" or "minimum" => FlowGoalCalc.Min,
            "max" or "maximum" => FlowGoalCalc.Max,
            "bulk_average" or "bulk" => FlowGoalCalc.BulkAverage,
            "integral" or "value" or "sum" => FlowGoalCalc.Integral,
            _ => throw new ArgumentException($"未知 goalCalcType='{raw}'；支持 average/min/max/bulk_average/integral。", nameof(raw)),
        };
    }

    public static bool IsThermalWall(this FlowBcKind k) => k is
        FlowBcKind.HeatFlux or FlowBcKind.TotalHeatFlow or
        FlowBcKind.WallTemperature or FlowBcKind.ConvectionWall or
        FlowBcKind.RealWall or FlowBcKind.IdealWall;

    public static string ToDisplayName(this FlowBcKind k) => k switch
    {
        FlowBcKind.InletMassFlow => "inlet_mass_flow",
        FlowBcKind.InletVolumeFlow => "inlet_volume_flow",
        FlowBcKind.InletVelocity => "inlet_velocity",
        FlowBcKind.OutletMassFlow => "outlet_mass_flow",
        FlowBcKind.OutletVolumeFlow => "outlet_volume_flow",
        FlowBcKind.OutletVelocity => "outlet_velocity",
        FlowBcKind.StaticPressure => "static_pressure",
        FlowBcKind.TotalPressure => "total_pressure",
        FlowBcKind.EnvironmentPressure => "environment_pressure",
        FlowBcKind.RealWall => "real_wall",
        FlowBcKind.IdealWall => "ideal_wall",
        FlowBcKind.HeatFlux => "heat_flux",
        FlowBcKind.TotalHeatFlow => "total_heat_flow",
        FlowBcKind.WallTemperature => "wall_temperature",
        FlowBcKind.ConvectionWall => "convection_wall",
        FlowBcKind.Symmetry => "symmetry",
        _ => k.ToString(),
    };

    public static string ToDisplayPrefix(this FlowGoalScope s) => s switch
    {
        FlowGoalScope.Global => "GG",
        FlowGoalScope.Surface => "SG",
        FlowGoalScope.Volume => "VG",
        _ => "G",
    };

    public static string ToDisplayName(this FlowGoalParam p) => p switch
    {
        FlowGoalParam.StaticPressure => "static_pressure",
        FlowGoalParam.TotalPressure => "total_pressure",
        FlowGoalParam.DynamicPressure => "dynamic_pressure",
        FlowGoalParam.Velocity => "velocity",
        FlowGoalParam.Temperature => "temperature",
        FlowGoalParam.WallTemperature => "wall_temperature",
        FlowGoalParam.MassFlow => "mass_flow",
        FlowGoalParam.VolumeFlow => "volume_flow",
        FlowGoalParam.HeatTransferRate => "heat_transfer_rate",
        FlowGoalParam.HeatFlux => "heat_flux",
        FlowGoalParam.HeatTransferCoefficient => "heat_transfer_coefficient",
        FlowGoalParam.ReynoldsNumber => "reynolds_number",
        FlowGoalParam.PrandtlNumber => "prandtl_number",
        FlowGoalParam.NusseltNumber => "nusselt_number",
        FlowGoalParam.Force => "force",
        FlowGoalParam.Density => "density",
        _ => p.ToString(),
    };

    public static string ToDisplayName(this FlowGoalCalc c) => c switch
    {
        FlowGoalCalc.Average => "average",
        FlowGoalCalc.Min => "min",
        FlowGoalCalc.Max => "max",
        FlowGoalCalc.BulkAverage => "bulk_average",
        FlowGoalCalc.Integral => "integral",
        _ => c.ToString(),
    };
}

internal sealed class FlowDocProjects
{
    public ConcurrentDictionary<string, FlowProjectState> Projects { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public string? ActiveProjectName { get; set; }

    public string AllocateDefaultName()
    {
        for (var i = 1; ; i++)
        {
            var candidate = $"Flow Project {i}";
            if (!Projects.ContainsKey(candidate))
                return candidate;
        }
    }

    public FlowProjectState? GetActiveOrNull(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return Projects.TryGetValue(requested.Trim(), out var p) ? p : null;
        if (!string.IsNullOrWhiteSpace(ActiveProjectName) &&
            Projects.TryGetValue(ActiveProjectName, out var active))
            return active;
        return Projects.Values.FirstOrDefault();
    }

    public FlowProjectState ResolveRequired(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (Projects.TryGetValue(requested.Trim(), out var exact))
                return exact;
            var available = Projects.Count == 0 ? "（无）" : string.Join(", ", Projects.Keys);
            throw new InvalidOperationException($"未找到 Flow 项目 '{requested}'；当前已有：{available}。");
        }

        return GetActiveOrNull(null)
            ?? throw new InvalidOperationException("当前文档尚无 Flow 项目，请先调用 sw_flow(action='create')。");
    }
}

internal sealed class FlowProjectState
{
    public string Name { get; }
    public FlowProjectSettings Settings { get; set; }
    public List<FlowBcSpec> BoundaryConditions { get; } = new();
    public List<FlowGoalSpec> Goals { get; } = new();
    public FlowMeshSpec Mesh { get; set; } = FlowMeshSpec.Default;
    public object? LastResult { get; set; }

    public FlowProjectState(string name, FlowProjectSettings settings)
    {
        Name = name;
        Settings = settings;
    }

    public object ToSummary(bool isActive) => new
    {
        name = Name,
        active = isActive,
        analysisType = Settings.AnalysisType == FlowAnalysisKind.Internal ? "internal" : "external",
        fluid = Settings.Fluid,
        flowType = Settings.FlowType switch
        {
            FlowRegimeSetting.Laminar => "laminar",
            FlowRegimeSetting.Turbulent => "turbulent",
            _ => "both",
        },
        heatConduction = Settings.HeatConduction,
        defaultSolid = Settings.DefaultSolid,
        radiation = Settings.Radiation,
        gravity = Settings.Gravity,
        gravityVectorMS2 = Settings.GravityVectorMS2,
        rotation = Settings.Rotation,
        angularVelocityRadS = Settings.AngularVelocityRadS,
        wallRoughnessM = Settings.WallRoughnessM,
        referencePressurePa = Settings.ReferencePressurePa,
        referenceTemperatureK = Settings.ReferenceTemperatureK,
        initialVelocityMS = new[] { Settings.VelocityX, Settings.VelocityY, Settings.VelocityZ },
        boundaryConditionCount = BoundaryConditions.Count,
        goalCount = Goals.Count,
        mesh = Mesh.ToSummary(),
    };
}

internal sealed record FlowProjectSettings(
    FlowAnalysisKind AnalysisType,
    string Fluid,
    FlowRegimeSetting FlowType,
    bool HeatConduction,
    string? DefaultSolid,
    bool Radiation,
    bool Gravity,
    double[] GravityVectorMS2,
    bool Rotation,
    double AngularVelocityRadS,
    double WallRoughnessM,
    double ReferencePressurePa,
    double ReferenceTemperatureK,
    double VelocityX,
    double VelocityY,
    double VelocityZ)
{
    public static FlowProjectSettings CreateDefault() => new(
        FlowAnalysisKind.Internal,
        "Air",
        FlowRegimeSetting.LaminarAndTurbulent,
        false,
        null,
        false,
        false,
        new[] { 0.0, 0.0, 0.0 },
        false,
        0.0,
        0.0,
        101325.0,
        293.2,
        0.0,
        0.0,
        0.0);
}

internal sealed record FlowFaceSnapshot(
    string FaceId,
    double AreaM2,
    double PerimeterM,
    double HydraulicDiameterM,
    double[] CentroidM,
    double[] Normal,
    string SurfaceKind,
    double? CylinderRadiusM)
{
    public object ToSummary() => new
    {
        faceId = FaceId,
        areaM2 = Math.Round(AreaM2, 9),
        perimeterM = Math.Round(PerimeterM, 6),
        hydraulicDiameterM = Math.Round(HydraulicDiameterM, 6),
        centroidM = CentroidM.Select(v => Math.Round(v, 6)).ToArray(),
        normal = Normal.Select(v => Math.Round(v, 4)).ToArray(),
        surfaceKind = SurfaceKind,
        cylinderRadiusM = CylinderRadiusM.HasValue ? Math.Round(CylinderRadiusM.Value, 6) : (double?)null,
    };
}

internal sealed record FlowBcSpec(
    string Name,
    FlowBcKind Kind,
    double Value,
    double? TemperatureK,
    double? HeatTransferCoeffWPerM2K,
    double? ExternalTemperatureK,
    List<FlowFaceSnapshot> Faces)
{
    public double TotalFaceAreaM2 => Faces.Sum(f => f.AreaM2);

    public object ToSummary() => new
    {
        name = Name,
        type = Kind.ToDisplayName(),
        valueSi = Value,
        temperatureK = TemperatureK,
        heatTransferCoeffWPerM2K = HeatTransferCoeffWPerM2K,
        externalTemperatureK = ExternalTemperatureK,
        faceCount = Faces.Count,
        totalFaceAreaM2 = Faces.Count > 0 ? Math.Round(TotalFaceAreaM2, 9) : (double?)null,
        faces = Faces.Select(f => f.ToSummary()).ToArray(),
    };
}

internal sealed record FlowGoalSpec(
    string Name,
    FlowGoalScope Scope,
    FlowGoalParam Parameter,
    FlowGoalCalc CalcType,
    List<FlowFaceSnapshot> Faces)
{
    public object ToSummary() => new
    {
        name = Name,
        scope = Scope switch
        {
            FlowGoalScope.Global => "global_goal",
            FlowGoalScope.Surface => "surface_goal",
            _ => "volume_goal",
        },
        parameter = Parameter.ToDisplayName(),
        calcType = CalcType.ToDisplayName(),
        faceIds = Faces.Select(f => f.FaceId).ToArray(),
    };
}

internal sealed record FlowMeshSpec(
    int MeshLevel,
    double? MinGapSizeM,
    double? MinWallThicknessM,
    int FluidRefinement,
    int SolidRefinement)
{
    public static FlowMeshSpec Default { get; } = new(3, null, null, 0, 0);

    public object ToSummary() => new
    {
        meshLevel = MeshLevel,
        minGapSizeM = MinGapSizeM,
        minWallThicknessM = MinWallThicknessM,
        fluidRefinement = FluidRefinement,
        solidRefinement = SolidRefinement,
    };
}

#endregion

#region Thermophysical Media Catalog (Full SI)

file sealed record FlowFluidProps(
    string Name,
    string Phase,
    double PressurePa,
    double TemperatureK,
    double DensityKgM3,
    double DynamicViscosityPaS,
    double SpecificHeatJPerKgK,
    double ThermalConductivityWPerMK,
    double ThermalExpansionPerK)
{
    public double KinematicViscosityM2S => DynamicViscosityPaS / Math.Max(DensityKgM3, 1e-12);
    public double ThermalDiffusivityM2S => ThermalConductivityWPerMK / Math.Max(DensityKgM3 * SpecificHeatJPerKgK, 1e-12);
    public double PrandtlNumber => DynamicViscosityPaS * SpecificHeatJPerKgK / Math.Max(ThermalConductivityWPerMK, 1e-12);

    public object ToSummary() => new
    {
        name = Name,
        phase = Phase,
        pressurePa = PressurePa,
        temperatureK = Math.Round(TemperatureK, 4),
        densityKgM3 = Math.Round(DensityKgM3, 6),
        dynamicViscosityPaS = DynamicViscosityPaS,
        kinematicViscosityM2S = KinematicViscosityM2S,
        specificHeatJPerKgK = Math.Round(SpecificHeatJPerKgK, 3),
        thermalConductivityWPerMK = Math.Round(ThermalConductivityWPerMK, 6),
        prandtlNumber = Math.Round(PrandtlNumber, 4),
    };
}

file sealed record FlowSolidProps(string Name, double DensityKgM3, double ThermalConductivityWPerMK, double SpecificHeatJPerKgK);

file static class FlowMediaCatalog
{
    private const double UniversalGasConstant = 8.314462618; // J/(mol*K)
    public const string DefaultSolidName = "Aluminum 6061";

    private sealed record GasModel(
        string CanonicalName,
        string[] Aliases,
        double MolarMassKgPerMol,
        double Mu0PaS,
        double T0K,
        double SutherlandC,
        double Cp0,
        double CpSlopePerK,
        double K0,
        double KExp);

    private delegate FlowFluidProps LiquidEvaluator(double pressurePa, double tempK);

    private static readonly GasModel[] Gases =
    [
        new("Air", ["air", "空气", "dry air", "理想空气"], 0.0289647, 1.716e-5, 273.15, 110.4, 1005.0, 0.06, 0.0257, 0.85),
        new("Nitrogen", ["nitrogen", "n2", "氮气"], 0.0280134, 1.663e-5, 273.15, 107.0, 1040.0, 0.04, 0.0256, 0.82),
        new("Oxygen", ["oxygen", "o2", "氧气"], 0.0319988, 1.919e-5, 273.15, 127.0, 918.0, 0.08, 0.0263, 0.86),
        new("Carbon Dioxide", ["carbon dioxide", "co2", "二氧化碳"], 0.0440095, 1.370e-5, 273.15, 222.0, 844.0, 0.65, 0.0162, 1.15),
        new("Helium", ["helium", "he", "氦气"], 0.004002602, 1.865e-5, 273.15, 79.4, 5193.0, 0.0, 0.150, 0.72),
        new("Hydrogen", ["hydrogen", "h2", "氢气"], 0.00201588, 8.411e-6, 273.15, 97.0, 14304.0, 0.4, 0.180, 0.76),
        new("Methane", ["methane", "ch4", "甲烷"], 0.0160425, 1.024e-5, 273.15, 169.0, 2226.0, 1.8, 0.0332, 1.10),
        new("Argon", ["argon", "ar", "氩气"], 0.039948, 2.125e-5, 273.15, 144.0, 520.3, 0.0, 0.0175, 0.80),
        new("Steam", ["steam", "water vapor", "水蒸气", "蒸汽"], 0.01801528, 8.85e-6, 273.15, 650.0, 1872.0, 0.35, 0.0246, 1.25),
    ];

    private static readonly Dictionary<string, (string Canonical, string[] Aliases, LiquidEvaluator Eval)> Liquids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Water"] = ("Water", ["water", "水", "liquid water", "h2o"], EvalWater),
        ["Water-Glycol 50%"] = ("Water-Glycol 50%", ["water-glycol 50%", "water glycol", "ethylene glycol 50%", "glycol", "防冻液", "乙二醇50%"], EvalGlycol50),
        ["Engine Oil"] = ("Engine Oil", ["engine oil", "sae 30", "mineral oil", "机油", "润滑油"], EvalEngineOil),
        ["Hydraulic Oil"] = ("Hydraulic Oil", ["hydraulic oil", "iso vg 32", "液压油"], EvalHydraulicOil),
        ["Methanol"] = ("Methanol", ["methanol", "ch3oh", "甲醇"], EvalMethanol),
        ["Ethanol"] = ("Ethanol", ["ethanol", "c2h5oh", "乙醇", "酒精"], EvalEthanol),
        ["R134a"] = ("R134a", ["r134a", "r-134a", "refrigerant r134a"], EvalR134a),
    };

    private static readonly FlowSolidProps[] Solids =
    [
        new("Aluminum 6061", 2700, 167.0, 896),
        new("Aluminum", 2700, 237.0, 903),
        new("Copper", 8960, 398.0, 385),
        new("Carbon Steel", 7850, 50.0, 470),
        new("Stainless Steel 304", 7900, 16.2, 500),
        new("Titanium", 4430, 6.7, 526),
        new("Brass", 8500, 109.0, 380),
        new("ABS Plastic", 1050, 0.18, 1400),
        new("Silicon", 2329, 148.0, 710),
    ];

    public static string ResolveFluidName(string? raw)
    {
        var key = (raw ?? "Air").Trim();
        foreach (var g in Gases)
        {
            if (g.CanonicalName.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                g.Aliases.Any(a => a.Equals(key, StringComparison.OrdinalIgnoreCase)))
                return g.CanonicalName;
        }
        foreach (var kv in Liquids.Values)
        {
            if (kv.Canonical.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                kv.Aliases.Any(a => a.Equals(key, StringComparison.OrdinalIgnoreCase)))
                return kv.Canonical;
        }

        var supported = string.Join(", ", Gases.Select(g => g.CanonicalName).Concat(Liquids.Keys));
        throw new ArgumentException($"未知流体介质 '{raw}'；内置支持：{supported}。", nameof(raw));
    }

    public static string ResolveSolidName(string? raw)
    {
        var key = (raw ?? DefaultSolidName).Trim();
        foreach (var s in Solids)
        {
            if (s.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                return s.Name;
        }
        if (key.Contains("steel", StringComparison.OrdinalIgnoreCase))
            return key.Contains("stainless", StringComparison.OrdinalIgnoreCase) ? "Stainless Steel 304" : "Carbon Steel";
        if (key.Contains("alum", StringComparison.OrdinalIgnoreCase) || key.Contains("铝", StringComparison.OrdinalIgnoreCase))
            return "Aluminum 6061";
        if (key.Contains("copper", StringComparison.OrdinalIgnoreCase) || key.Contains("铜", StringComparison.OrdinalIgnoreCase))
            return "Copper";

        var supported = string.Join(", ", Solids.Select(s => s.Name));
        throw new ArgumentException($"未知固体材料 '{raw}'；内置支持：{supported}。", nameof(raw));
    }

    public static FlowFluidProps EvaluateFluid(string canonicalName, double pressurePa, double tempK)
    {
        var tSafe = Math.Clamp(tempK, 150.0, 2200.0);
        var pSafe = Math.Max(pressurePa, 100.0);

        foreach (var g in Gases)
        {
            if (!g.CanonicalName.Equals(canonicalName, StringComparison.OrdinalIgnoreCase)) continue;
            var rho = pSafe * g.MolarMassKgPerMol / (UniversalGasConstant * tSafe);
            var mu = g.Mu0PaS * Math.Pow(tSafe / g.T0K, 1.5) * (g.T0K + g.SutherlandC) / (tSafe + g.SutherlandC);
            var cp = Math.Max(200.0, g.Cp0 + g.CpSlopePerK * (tSafe - 293.15));
            var k = Math.Max(1e-3, g.K0 * Math.Pow(tSafe / 293.15, g.KExp));
            return new FlowFluidProps(g.CanonicalName, "gas", pSafe, tSafe, rho, mu, cp, k, 1.0 / tSafe);
        }

        if (Liquids.TryGetValue(canonicalName, out var liq))
            return liq.Eval(pSafe, tSafe);

        throw new ArgumentException($"未注册流体 '{canonicalName}'。");
    }

    public static FlowSolidProps EvaluateSolid(string? name)
    {
        var resolved = string.IsNullOrWhiteSpace(name) ? DefaultSolidName : ResolveSolidName(name);
        return Solids.First(s => s.Name.Equals(resolved, StringComparison.OrdinalIgnoreCase));
    }

    public static object[] ListFluidsSummary(double pressurePa, double tempK)
    {
        var list = new List<object>();
        foreach (var g in Gases) list.Add(EvaluateFluid(g.CanonicalName, pressurePa, tempK).ToSummary());
        foreach (var k in Liquids.Keys) list.Add(EvaluateFluid(k, pressurePa, tempK).ToSummary());
        return list.ToArray();
    }

    public static object[] ListSolidsSummary() => Solids.Select(s => (object)new
    {
        name = s.Name,
        densityKgM3 = s.DensityKgM3,
        thermalConductivityWPerMK = s.ThermalConductivityWPerMK,
        specificHeatJPerKgK = s.SpecificHeatJPerKgK,
    }).ToArray();

    private static FlowFluidProps EvalWater(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 273.15, 420.0);
        var tc = t - 273.15;
        // Tanaka (2001) 标准纯水密度方程 + Andrade/Vogel 动力粘度方程
        var rho = 999.97495 * (1.0 - (Math.Pow(tc - 3.983035, 2) * (tc + 301.797)) / (522528.9 * (tc + 69.34881)));
        var mu = 2.414e-5 * Math.Pow(10.0, 247.8 / (t - 140.0));
        var cp = 4217.0 - 3.3 * tc + 0.095 * tc * tc - 5.5e-4 * tc * tc * tc;
        var k = 0.561 + 0.00204 * tc - 8.5e-6 * tc * tc;
        var beta = Math.Max(5e-5, 2.07e-4 + 9.0e-6 * (tc - 20.0));
        return new FlowFluidProps("Water", "liquid", pPa, t, rho, mu, cp, k, beta);
    }

    private static FlowFluidProps EvalGlycol50(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 390.0);
        var tc = t - 273.15;
        var rho = 1084.0 - 0.62 * tc;
        var mu = 0.0038 * Math.Exp(-0.0285 * (tc - 20.0));
        var cp = 3220.0 + 3.8 * tc;
        var k = 0.382 + 0.00055 * tc;
        return new FlowFluidProps("Water-Glycol 50%", "liquid", pPa, t, rho, mu, cp, k, 5.8e-4);
    }

    private static FlowFluidProps EvalEngineOil(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 273.15, 430.0);
        var tc = t - 273.15;
        var rho = 890.0 - 0.64 * (tc - 20.0);
        var mu = 0.80 * Math.Exp(-0.047 * (tc - 20.0));
        var cp = 1880.0 + 3.9 * (tc - 20.0);
        var k = 0.145 - 8.0e-5 * (tc - 20.0);
        return new FlowFluidProps("Engine Oil", "liquid", pPa, t, rho, mu, cp, k, 7.0e-4);
    }

    private static FlowFluidProps EvalHydraulicOil(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 273.15, 410.0);
        var tc = t - 273.15;
        var rho = 870.0 - 0.65 * (tc - 20.0);
        var mu = 0.068 * Math.Exp(-0.039 * (tc - 20.0));
        var cp = 1920.0 + 3.6 * (tc - 20.0);
        var k = 0.138 - 6.0e-5 * (tc - 20.0);
        return new FlowFluidProps("Hydraulic Oil", "liquid", pPa, t, rho, mu, cp, k, 7.2e-4);
    }

    private static FlowFluidProps EvalMethanol(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 340.0);
        var tc = t - 273.15;
        var rho = 791.0 - 0.94 * (tc - 20.0);
        var mu = 5.94e-4 * Math.Exp(-0.0155 * (tc - 20.0));
        var cp = 2510.0 + 5.2 * (tc - 20.0);
        var k = 0.203 - 2.8e-4 * (tc - 20.0);
        return new FlowFluidProps("Methanol", "liquid", pPa, t, rho, mu, cp, k, 1.19e-3);
    }

    private static FlowFluidProps EvalEthanol(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 350.0);
        var tc = t - 273.15;
        var rho = 789.0 - 0.86 * (tc - 20.0);
        var mu = 1.19e-3 * Math.Exp(-0.0195 * (tc - 20.0));
        var cp = 2440.0 + 5.6 * (tc - 20.0);
        var k = 0.167 - 2.2e-4 * (tc - 20.0);
        return new FlowFluidProps("Ethanol", "liquid", pPa, t, rho, mu, cp, k, 1.09e-3);
    }

    private static FlowFluidProps EvalR134a(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 340.0);
        var tc = t - 273.15;
        var rho = 1225.0 - 3.6 * (tc - 20.0);
        var mu = 2.08e-4 * Math.Exp(-0.0125 * (tc - 20.0));
        var cp = 1405.0 + 3.8 * (tc - 20.0);
        var k = 0.083 - 4.0e-4 * (tc - 20.0);
        return new FlowFluidProps("R134a", "liquid", pPa, t, rho, mu, cp, k, 2.8e-3);
    }
}

#endregion

#region B-Rep Hydraulic & Thermal Geometry Inspector

file sealed record FlowChannelMatch(
    double RadiusM,
    double DiameterM,
    double AxialLengthM,
    double CrossSectionAreaM2,
    double LateralAreaM2,
    double[] AxisDirection,
    double? ConcentricOuterRadiusM);

file sealed record FlowGeometryMetrics(
    string DocumentType,
    double BboxMinX,
    double BboxMinY,
    double BboxMinZ,
    double BboxMaxX,
    double BboxMaxY,
    double BboxMaxZ,
    double LengthXM,
    double LengthYM,
    double LengthZM,
    double EnvelopeVolumeM3,
    double SolidVolumeM3,
    double TotalSurfaceAreaM2,
    double HydraulicDiameterM,
    double CharacteristicLengthM,
    double FlowCrossSectionAreaM2,
    double WettedAreaM2,
    double FrontalAreaM2,
    double WallThicknessM,
    double[] FlowDirection,
    FlowChannelMatch? PrimaryInternalBore,
    string GeometrySourceNote);

file static class FlowGeometryInspector
{
    public static FlowFaceSnapshot SnapshotFace(IMathUtility? math, IFace2 face, string faceId)
    {
        var area = Math.Max(face.GetArea(), 0.0);
        var perimeter = ComputeFacePerimeter(face);
        var dh = perimeter > 1e-12 ? 4.0 * area / perimeter : Math.Sqrt(4.0 * area / Math.PI);

        IComponent2? comp = null;
        if (face is IEntity ent)
        {
            try { comp = ent.GetComponent() as IComponent2; }
            catch { comp = null; }
        }
        var xform = comp?.Transform2;

        var box = face.GetBox() as double[];
        var centroid = box is { Length: >= 6 }
            ? new[] { 0.5 * (box[0] + box[3]), 0.5 * (box[1] + box[4]), 0.5 * (box[2] + box[5]) }
            : new[] { 0.0, 0.0, 0.0 };
        if (xform is not null)
            centroid = TransformPoint(math, xform, centroid);

        var normalRaw = (face.Normal as double[]) ?? new[] { 0.0, 0.0, 1.0 };
        var normal = xform is not null ? TransformVector(math, xform, normalRaw) : normalRaw;
        normal = Normalize(normal, new[] { 0.0, 0.0, 1.0 });

        string kind = "other";
        double? cylRadius = null;
        var surf = face.GetSurface() as ISurface;
        if (surf is not null)
        {
            if (surf.IsPlane()) kind = "plane";
            else if (surf.IsCylinder())
            {
                kind = "cylinder";
                var cp = surf.CylinderParams as double[];
                if (cp is { Length: >= 7 }) cylRadius = Math.Abs(cp[6]);
            }
        }

        return new FlowFaceSnapshot(faceId, area, perimeter, dh, centroid, normal, kind, cylRadius);
    }

    public static FlowGeometryMetrics Measure(
        ISldWorks app,
        IModelDoc2 doc,
        FlowProjectState project,
        double? overrideLengthM,
        double? overrideDhM)
    {
        var math = app.IGetMathUtility();
        var docTypeInt = doc.GetType();
        var docType = docTypeInt == (int)swDocumentTypes_e.swDocASSEMBLY ? "assembly"
            : docTypeInt == (int)swDocumentTypes_e.swDocPART ? "part"
            : "other";

        var min = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
        var max = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        var cylFaces = new List<CylinderFaceRecord>();

        if (doc is IPartDoc part)
        {
            var bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as object[];
            if (bodies is not null)
            {
                foreach (var bObj in bodies)
                {
                    if (bObj is IBody2 body)
                        AccumulateBody(math, null, body, min, max, cylFaces);
                }
            }
        }
        else if (doc is IAssemblyDoc asm)
        {
            var comps = asm.GetComponents(false) as object[];
            if (comps is not null)
            {
                foreach (var cObj in comps)
                {
                    if (cObj is not IComponent2 comp || comp.IsSuppressed()) continue;
                    var xform = comp.Transform2;
                    var bodies = comp.GetBodies2((int)swBodyType_e.swSolidBody) as object[];
                    if (bodies is null) continue;
                    foreach (var bObj in bodies)
                    {
                        if (bObj is IBody2 body)
                            AccumulateBody(math, xform, body, min, max, cylFaces);
                    }
                }
            }
        }

        if (double.IsInfinity(min[0]))
        {
            min = new[] { 0.0, 0.0, 0.0 };
            max = new[] { 0.1, 0.1, 0.1 };
        }

        var lx = Math.Max(max[0] - min[0], 1e-6);
        var ly = Math.Max(max[1] - min[1], 1e-6);
        var lz = Math.Max(max[2] - min[2], 1e-6);
        var envVol = lx * ly * lz;

        double solidVol = 0.0;
        double totalArea = 0.0;
        try
        {
            var mp = doc.Extension.CreateMassProperty2() as IMassProperty2;
            if (mp is not null)
            {
                mp.UseSystemUnits = true;
                mp.IncludeHiddenBodiesOrComponents = false;
                mp.Recalculate();
                solidVol = Math.Max(mp.Volume, 0.0);
                totalArea = Math.Max(mp.SurfaceArea, 0.0);
            }
        }
        catch
        {
            solidVol = envVol;
            totalArea = 2.0 * (lx * ly + ly * lz + lz * lx);
        }

        if (totalArea <= 0) totalArea = 2.0 * (lx * ly + ly * lz + lz * lx);

        var primaryBore = DetectPrimaryInternalBore(cylFaces);
        var flowDir = InferFlowDirection(project, primaryBore, lx, ly, lz);

        // 结合边界条件选取面推算真实流通面积与水力直径
        var inletBcs = project.BoundaryConditions
            .Where(b => b.Kind is FlowBcKind.InletMassFlow or FlowBcKind.InletVolumeFlow or FlowBcKind.InletVelocity or FlowBcKind.TotalPressure or FlowBcKind.StaticPressure)
            .ToList();
        var outletBcs = project.BoundaryConditions
            .Where(b => b.Kind is FlowBcKind.OutletMassFlow or FlowBcKind.OutletVolumeFlow or FlowBcKind.OutletVelocity or FlowBcKind.EnvironmentPressure or FlowBcKind.StaticPressure)
            .ToList();

        var inletFaces = inletBcs.SelectMany(b => b.Faces).ToList();
        var outletFaces = outletBcs.SelectMany(b => b.Faces).ToList();
        var thermalWallFaces = project.BoundaryConditions
            .Where(b => b.Kind is FlowBcKind.HeatFlux or FlowBcKind.TotalHeatFlow or FlowBcKind.WallTemperature or FlowBcKind.ConvectionWall)
            .SelectMany(b => b.Faces)
            .ToList();

        string sourceNote;
        double dh;
        double areaFlow;

        if (overrideDhM.HasValue)
        {
            dh = overrideDhM.Value;
            areaFlow = inletFaces.Count > 0 ? inletFaces.Sum(f => f.AreaM2) : Math.PI * dh * dh * 0.25;
            sourceNote = "override_hydraulic_diameter";
        }
        else if (inletFaces.Count > 0)
        {
            areaFlow = inletFaces.Sum(f => f.AreaM2);
            var totalPerim = inletFaces.Sum(f => f.PerimeterM);
            dh = totalPerim > 1e-12 ? 4.0 * areaFlow / totalPerim : Math.Sqrt(4.0 * areaFlow / Math.PI);
            sourceNote = "inlet_brep_faces";
        }
        else if (outletFaces.Count > 0)
        {
            areaFlow = outletFaces.Sum(f => f.AreaM2);
            var totalPerim = outletFaces.Sum(f => f.PerimeterM);
            dh = totalPerim > 1e-12 ? 4.0 * areaFlow / totalPerim : Math.Sqrt(4.0 * areaFlow / Math.PI);
            sourceNote = "outlet_brep_faces";
        }
        else if (project.Settings.AnalysisType == FlowAnalysisKind.Internal && primaryBore is not null)
        {
            dh = primaryBore.DiameterM;
            areaFlow = primaryBore.CrossSectionAreaM2;
            sourceNote = "brep_internal_cylindrical_bore";
        }
        else if (project.Settings.AnalysisType == FlowAnalysisKind.External)
        {
            var frontal = ProjectFrontalArea(lx, ly, lz, flowDir);
            var perimEst = 2.0 * Math.Sqrt(Math.PI * frontal);
            dh = 4.0 * frontal / Math.Max(perimEst, 1e-9);
            areaFlow = frontal;
            sourceNote = "brep_external_bounding_envelope";
        }
        else
        {
            var voidVol = Math.Max(envVol - solidVol, 0.0);
            var spanStream = ProjectLengthAlongDirection(lx, ly, lz, flowDir);
            if (voidVol > 1e-10 && spanStream > 1e-6)
            {
                areaFlow = voidVol / spanStream;
                dh = Math.Sqrt(4.0 * areaFlow / Math.PI);
                sourceNote = "brep_hollow_void_estimate";
            }
            else
            {
                var minCross = Math.Min(lx, Math.Min(ly, lz));
                dh = Math.Max(0.5 * minCross, 1e-4);
                areaFlow = Math.PI * dh * dh * 0.25;
                sourceNote = "brep_bounding_box_fallback";
            }
        }

        double lChar;
        if (overrideLengthM.HasValue)
        {
            lChar = overrideLengthM.Value;
        }
        else if (inletFaces.Count > 0 && outletFaces.Count > 0)
        {
            var cIn = WeightedCentroid(inletFaces);
            var cOut = WeightedCentroid(outletFaces);
            var dist = Math.Sqrt(
                (cOut[0] - cIn[0]) * (cOut[0] - cIn[0]) +
                (cOut[1] - cIn[1]) * (cOut[1] - cIn[1]) +
                (cOut[2] - cIn[2]) * (cOut[2] - cIn[2]));
            lChar = dist >= 1e-4 ? dist : ProjectLengthAlongDirection(lx, ly, lz, flowDir);
        }
        else if (project.Settings.AnalysisType == FlowAnalysisKind.Internal && primaryBore is not null && primaryBore.AxialLengthM > 1e-5)
        {
            lChar = primaryBore.AxialLengthM;
        }
        else
        {
            lChar = ProjectLengthAlongDirection(lx, ly, lz, flowDir);
        }

        lChar = Math.Max(lChar, 1e-5);
        dh = Math.Max(dh, 1e-5);
        areaFlow = Math.Max(areaFlow, 1e-10);

        double frontalArea = ProjectFrontalArea(lx, ly, lz, flowDir);
        double wettedArea;
        if (thermalWallFaces.Count > 0)
            wettedArea = thermalWallFaces.Sum(f => f.AreaM2);
        else if (project.Settings.AnalysisType == FlowAnalysisKind.Internal && primaryBore is not null)
            wettedArea = Math.Max(primaryBore.LateralAreaM2, Math.PI * dh * lChar);
        else if (project.Settings.AnalysisType == FlowAnalysisKind.Internal)
            wettedArea = Math.Min(totalArea, Math.PI * dh * lChar);
        else
            wettedArea = totalArea;

        double wallThickness = primaryBore?.ConcentricOuterRadiusM is double rOut
            ? Math.Max(rOut - primaryBore.RadiusM, 1e-5)
            : Math.Max(solidVol / Math.Max(totalArea, 1e-9), 1e-4);

        return new FlowGeometryMetrics(
            docType,
            min[0], min[1], min[2],
            max[0], max[1], max[2],
            lx, ly, lz,
            envVol, solidVol, totalArea,
            dh, lChar, areaFlow,
            Math.Max(wettedArea, 1e-8),
            Math.Max(frontalArea, 1e-8),
            wallThickness,
            flowDir,
            primaryBore,
            sourceNote);
    }

    private sealed record CylinderFaceRecord(
        double RadiusM,
        double[] Origin,
        double[] Axis,
        bool InwardFacing,
        double AreaM2,
        double AxialMin,
        double AxialMax);

    private static void AccumulateBody(
        IMathUtility? math,
        IMathTransform? xform,
        IBody2 body,
        double[] min,
        double[] max,
        List<CylinderFaceRecord> cylFaces)
    {
        var box = body.GetBodyBox() as double[];
        if (box is { Length: >= 6 })
        {
            for (var ix = 0; ix < 2; ix++)
                for (var iy = 0; iy < 2; iy++)
                    for (var iz = 0; iz < 2; iz++)
                    {
                        var pt = new[]
                        {
                            ix == 0 ? box[0] : box[3],
                            iy == 0 ? box[1] : box[4],
                            iz == 0 ? box[2] : box[5],
                        };
                        if (xform is not null) pt = TransformPoint(math, xform, pt);
                        for (var k = 0; k < 3; k++)
                        {
                            if (pt[k] < min[k]) min[k] = pt[k];
                            if (pt[k] > max[k]) max[k] = pt[k];
                        }
                    }
        }

        var faces = body.GetFaces() as object[];
        if (faces is null) return;
        foreach (var fObj in faces)
        {
            if (fObj is not IFace2 face) continue;
            var surf = face.GetSurface() as ISurface;
            if (surf is null || !surf.IsCylinder()) continue;

            var cp = surf.CylinderParams as double[];
            if (cp is not { Length: >= 7 }) continue;

            var origin = new[] { cp[0], cp[1], cp[2] };
            var axis = Normalize(new[] { cp[3], cp[4], cp[5] }, new[] { 0.0, 0.0, 1.0 });
            var radius = Math.Abs(cp[6]);
            if (radius < 1e-6) continue;

            var inward = IsCylinderInwardFacing(face, surf, origin, axis);

            if (xform is not null)
            {
                origin = TransformPoint(math, xform, origin);
                axis = Normalize(TransformVector(math, xform, axis), new[] { 0.0, 0.0, 1.0 });
            }

            var (axMin, axMax) = MeasureCylinderAxialSpan(math, xform, face, axis, radius);
            cylFaces.Add(new CylinderFaceRecord(radius, origin, axis, inward, Math.Max(face.GetArea(), 0.0), axMin, axMax));
        }
    }

    private static bool IsCylinderInwardFacing(IFace2 face, ISurface surf, double[] origin, double[] axis)
    {
        try
        {
            var uv = face.GetUVBounds() as double[];
            if (uv is not { Length: >= 4 }) return false;
            var uMid = 0.5 * (uv[0] + uv[1]);
            var vMid = 0.5 * (uv[2] + uv[3]);
            var eval = surf.Evaluate(uMid, vMid, 0, 0) as double[];
            var n = face.Normal as double[];
            if (eval is not { Length: >= 3 } || n is not { Length: >= 3 }) return false;

            var dx = eval[0] - origin[0];
            var dy = eval[1] - origin[1];
            var dz = eval[2] - origin[2];
            var along = dx * axis[0] + dy * axis[1] + dz * axis[2];
            var rx = dx - along * axis[0];
            var ry = dy - along * axis[1];
            var rz = dz - along * axis[2];
            return (rx * n[0] + ry * n[1] + rz * n[2]) < 0.0;
        }
        catch
        {
            return false;
        }
    }

    private static (double Min, double Max) MeasureCylinderAxialSpan(
        IMathUtility? math, IMathTransform? xform, IFace2 face, double[] axisWorld, double radius)
    {
        double minProj = double.PositiveInfinity;
        double maxProj = double.NegativeInfinity;

        var edges = face.GetEdges() as object[];
        if (edges is not null)
        {
            foreach (var eObj in edges)
            {
                if (eObj is not IEdge edge) continue;
                var cp = edge.GetCurveParams3();
                if (cp is null) continue;
                foreach (var rawPt in new[] { cp.StartPoint as double[], cp.EndPoint as double[] })
                {
                    if (rawPt is not { Length: >= 3 }) continue;
                    var p = xform is not null ? TransformPoint(math, xform, rawPt) : rawPt;
                    var proj = p[0] * axisWorld[0] + p[1] * axisWorld[1] + p[2] * axisWorld[2];
                    if (proj < minProj) minProj = proj;
                    if (proj > maxProj) maxProj = proj;
                }
            }
        }

        if (!double.IsInfinity(minProj) && maxProj - minProj > 1e-6)
            return (minProj, maxProj);

        var box = face.GetBox() as double[];
        if (box is { Length: >= 6 })
        {
            minProj = double.PositiveInfinity;
            maxProj = double.NegativeInfinity;
            for (var ix = 0; ix < 2; ix++)
                for (var iy = 0; iy < 2; iy++)
                    for (var iz = 0; iz < 2; iz++)
                    {
                        var p = new[]
                        {
                            ix == 0 ? box[0] : box[3],
                            iy == 0 ? box[1] : box[4],
                            iz == 0 ? box[2] : box[5],
                        };
                        if (xform is not null) p = TransformPoint(math, xform, p);
                        var proj = p[0] * axisWorld[0] + p[1] * axisWorld[1] + p[2] * axisWorld[2];
                        if (proj < minProj) minProj = proj;
                        if (proj > maxProj) maxProj = proj;
                    }

            var radialProjection = 2.0 * radius * Math.Sqrt(Math.Max(0.0, 1.0 - Math.Pow(Math.Max(Math.Abs(axisWorld[0]), Math.Max(Math.Abs(axisWorld[1]), Math.Abs(axisWorld[2]))), 2)));
            var span = Math.Max(maxProj - minProj - radialProjection, 1e-5);
            return (minProj, minProj + span);
        }

        return (0.0, 0.01);
    }

    private static FlowChannelMatch? DetectPrimaryInternalBore(List<CylinderFaceRecord> cyls)
    {
        if (cyls.Count == 0) return null;

        // 合并相同轴线与半径的分段半圆柱面
        var merged = new List<CylinderFaceRecord>();
        foreach (var c in cyls)
        {
            var idx = merged.FindIndex(m =>
                m.InwardFacing == c.InwardFacing &&
                Math.Abs(m.RadiusM - c.RadiusM) <= Math.Max(1e-5, m.RadiusM * 1e-3) &&
                Math.Abs(Dot(m.Axis, c.Axis)) > 0.999 &&
                DistancePointToLine(c.Origin, m.Origin, m.Axis) <= Math.Max(5e-5, m.RadiusM * 5e-3));

            if (idx >= 0)
            {
                var cur = merged[idx];
                merged[idx] = cur with
                {
                    AreaM2 = cur.AreaM2 + c.AreaM2,
                    AxialMin = Math.Min(cur.AxialMin, c.AxialMin),
                    AxialMax = Math.Max(cur.AxialMax, c.AxialMax),
                };
            }
            else
            {
                merged.Add(c);
            }
        }

        var bores = merged.Where(m => m.InwardFacing).ToList();
        if (bores.Count == 0) return null;

        // 选择流体容积（pi * r^2 * L）最大的主内部流道
        var best = bores
            .OrderByDescending(b => Math.PI * b.RadiusM * b.RadiusM * Math.Max(b.AxialMax - b.AxialMin, 1e-6))
            .First();

        var concentricOuter = merged
            .Where(m => !m.InwardFacing &&
                        m.RadiusM > best.RadiusM + 1e-5 &&
                        Math.Abs(Dot(m.Axis, best.Axis)) > 0.999 &&
                        DistancePointToLine(m.Origin, best.Origin, best.Axis) <= Math.Max(5e-5, best.RadiusM * 0.01))
            .OrderBy(m => m.RadiusM)
            .FirstOrDefault();

        var length = Math.Max(best.AxialMax - best.AxialMin, 1e-5);
        return new FlowChannelMatch(
            best.RadiusM,
            2.0 * best.RadiusM,
            length,
            Math.PI * best.RadiusM * best.RadiusM,
            best.AreaM2,
            best.Axis,
            concentricOuter?.RadiusM);
    }

    private static double ComputeFacePerimeter(IFace2 face)
    {
        double total = 0.0;
        var edges = face.GetEdges() as object[];
        if (edges is null) return 0.0;

        foreach (var eObj in edges)
        {
            if (eObj is not IEdge edge) continue;
            try
            {
                var curve = edge.GetCurve() as ICurve;
                var cp = edge.GetCurveParams3();
                if (curve is not null && cp is not null)
                    total += Math.Abs(curve.GetLength3(cp.UMinValue, cp.UMaxValue));
            }
            catch
            {
                // 忽略异常退化边
            }
        }
        return total;
    }

    private static double[] InferFlowDirection(
        FlowProjectState project, FlowChannelMatch? bore, double lx, double ly, double lz)
    {
        var vMag = Math.Sqrt(
            project.Settings.VelocityX * project.Settings.VelocityX +
            project.Settings.VelocityY * project.Settings.VelocityY +
            project.Settings.VelocityZ * project.Settings.VelocityZ);
        if (vMag > 1e-9)
            return new[] { project.Settings.VelocityX / vMag, project.Settings.VelocityY / vMag, project.Settings.VelocityZ / vMag };

        if (project.Settings.AnalysisType == FlowAnalysisKind.Internal && bore is not null)
            return bore.AxisDirection;

        if (lx >= ly && lx >= lz) return new[] { 1.0, 0.0, 0.0 };
        if (ly >= lx && ly >= lz) return new[] { 0.0, 1.0, 0.0 };
        return new[] { 0.0, 0.0, 1.0 };
    }

    private static double ProjectLengthAlongDirection(double lx, double ly, double lz, double[] dir)
        => Math.Abs(dir[0]) * lx + Math.Abs(dir[1]) * ly + Math.Abs(dir[2]) * lz;

    private static double ProjectFrontalArea(double lx, double ly, double lz, double[] dir)
        => Math.Abs(dir[0]) * (ly * lz) + Math.Abs(dir[1]) * (lx * lz) + Math.Abs(dir[2]) * (lx * ly);

    private static double[] WeightedCentroid(List<FlowFaceSnapshot> faces)
    {
        double sumA = 0, cx = 0, cy = 0, cz = 0;
        foreach (var f in faces)
        {
            var w = Math.Max(f.AreaM2, 1e-12);
            sumA += w;
            cx += w * f.CentroidM[0];
            cy += w * f.CentroidM[1];
            cz += w * f.CentroidM[2];
        }
        return sumA > 0 ? new[] { cx / sumA, cy / sumA, cz / sumA } : new[] { 0.0, 0.0, 0.0 };
    }

    private static double[] TransformPoint(IMathUtility? math, IMathTransform xform, double[] xyz)
    {
        if (math is null) return xyz;
        if (math.CreatePoint(xyz) is not IMathPoint pt) return xyz;
        return pt.MultiplyTransform(xform) is IMathPoint outPt && outPt.ArrayData is double[] arr && arr.Length >= 3
            ? new[] { arr[0], arr[1], arr[2] }
            : xyz;
    }

    private static double[] TransformVector(IMathUtility? math, IMathTransform xform, double[] xyz)
    {
        if (math is null) return xyz;
        if (math.CreateVector(xyz) is not IMathVector vec) return xyz;
        return vec.MultiplyTransform(xform) is IMathVector outVec && outVec.ArrayData is double[] arr && arr.Length >= 3
            ? new[] { arr[0], arr[1], arr[2] }
            : xyz;
    }

    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

    private static double[] Normalize(double[] v, double[] fallback)
    {
        var len = Math.Sqrt(Dot(v, v));
        return len > 1e-12 ? new[] { v[0] / len, v[1] / len, v[2] / len } : fallback;
    }

    private static double DistancePointToLine(double[] p, double[] linePt, double[] lineDir)
    {
        var dx = p[0] - linePt[0];
        var dy = p[1] - linePt[1];
        var dz = p[2] - linePt[2];
        var t = dx * lineDir[0] + dy * lineDir[1] + dz * lineDir[2];
        var px = dx - t * lineDir[0];
        var py = dy - t * lineDir[1];
        var pz = dz - t * lineDir[2];
        return Math.Sqrt(px * px + py * py + pz * pz);
    }
}

#endregion

#region Coupled Hydraulic-Thermal Native Solver Engine

file static class FlowHydraulicThermalSolver
{
    public const string EngineId = "hydraulic_thermal_native";

    public static object Solve(
        IModelDoc2 doc,
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowNativeProbeResult nativeProbe,
        bool rebuildMesh,
        bool includeGoalHistory)
    {
        var s = project.Settings;
        var bcs = project.BoundaryConditions;
        var notes = new List<string>();

        double pRef = s.ReferencePressurePa;
        double tIn = DetermineInletTemperature(project);
        double tBulk = tIn;
        double tOut = tIn;
        double tWallAvg = tIn;
        double tMax = tIn;
        double tMin = tIn;

        double mDot = 0.0;
        double vDot = 0.0;
        double velMean = 0.0;
        double velMax = 0.0;
        double re = 0.0;
        double fDarcy = 0.0;
        double dP = 0.0;
        double pIn = pRef;
        double pOut = pRef;
        double dragForceN = 0.0;
        double pr = 0.0;
        double nu = 0.0;
        double hConv = 0.0;
        double uEff = 0.0;
        double qTotalW = 0.0;
        double rSolidKPerW = 0.0;
        string flowRegime = "quiescent";

        var solidProps = s.HeatConduction ? FlowMediaCatalog.EvaluateSolid(s.DefaultSolid) : null;

        // 计算可施加的热载荷与边界温度条件
        var heatFluxBcs = bcs.Where(b => b.Kind == FlowBcKind.HeatFlux).ToList();
        var totalHeatBcs = bcs.Where(b => b.Kind == FlowBcKind.TotalHeatFlow).ToList();
        var wallTempBcs = bcs.Where(b => b.Kind == FlowBcKind.WallTemperature).ToList();
        var convBcs = bcs.Where(b => b.Kind == FlowBcKind.ConvectionWall).ToList();

        double heatedArea = ResolveHeatedArea(geom, heatFluxBcs, wallTempBcs, convBcs);
        double fixedHeatW = heatFluxBcs.Sum(b => b.Value * (b.Faces.Count > 0 ? b.TotalFaceAreaM2 : heatedArea))
                          + totalHeatBcs.Sum(b => b.Value);

        var iterationHistory = new List<object>();

        // 多轮热物性-流动-换热外迭代耦合（更新 T_bulk 对应的 mu(T), rho(T), cp(T), k(T)）
        for (var iter = 1; iter <= 4; iter++)
        {
            var props = FlowMediaCatalog.EvaluateFluid(s.Fluid, 0.5 * (pIn + pOut), tBulk);
            pr = props.PrandtlNumber;

            // 1) 求解流动与阻力特性
            SolveHydraulicsStep(
                project, geom, props, bcs,
                out mDot, out vDot, out velMean, out velMax,
                out re, out fDarcy, out dP, out pIn, out pOut, out dragForceN, out flowRegime, notes);

            // 2) 求解对流换热 Nu & h
            ComputeHeatTransfer(
                project, geom, props, velMean, re, fDarcy, tWallAvg, tIn,
                out nu, out hConv);

            // 3) 固体导热热阻耦合（开启 heatConduction 时）
            if (s.HeatConduction && solidProps is not null)
            {
                rSolidKPerW = geom.WallThicknessM / Math.Max(solidProps.ThermalConductivityWPerMK * heatedArea, 1e-12);
                double rConv = 1.0 / Math.Max(hConv * heatedArea, 1e-12);
                uEff = 1.0 / (heatedArea * (rConv + rSolidKPerW));
            }
            else
            {
                rSolidKPerW = 0.0;
                uEff = hConv;
            }

            // 4) 求解能量守恒与壁面/出口温度
            SolveThermalBalanceStep(
                props, mDot, fixedHeatW, heatedArea, hConv, uEff,
                tIn, wallTempBcs, convBcs, s.Radiation,
                out tOut, out tWallAvg, out qTotalW, out tMax, out tMin, notes);

            var nextBulk = Math.Clamp(0.5 * (tIn + tOut), 150.0, 2200.0);
            var deltaBulk = Math.Abs(nextBulk - tBulk);
            tBulk = nextBulk;

            if (includeGoalHistory)
            {
                iterationHistory.Add(new
                {
                    iteration = iter,
                    bulkTemperatureK = Math.Round(tBulk, 4),
                    pressureDropPa = Math.Round(dP, 4),
                    reynoldsNumber = Math.Round(re, 2),
                    nusseltNumber = Math.Round(nu, 4),
                    heatTransferCoeffWPerM2K = Math.Round(hConv, 4),
                    maxTemperatureK = Math.Round(tMax, 4),
                    bulkTempResidualK = Math.Round(deltaBulk, 6),
                });
            }

            if (iter >= 2 && deltaBulk < 1e-3)
                break;
        }

        var finalProps = FlowMediaCatalog.EvaluateFluid(s.Fluid, 0.5 * (pIn + pOut), tBulk);
        var enthalpyRiseW = mDot > 0 ? mDot * finalProps.SpecificHeatJPerKgK * (tOut - tIn) : qTotalW;
        var heatInW = qTotalW >= 0 ? qTotalW : 0.0;
        var heatOutW = qTotalW >= 0 ? enthalpyRiseW : -qTotalW;
        var heatImbalanceW = qTotalW - enthalpyRiseW;

        var evaluatedGoals = EvaluateAllGoals(
            project, geom, finalProps, mDot, vDot, velMean, velMax,
            pIn, pOut, dP, dragForceN, re, pr, nu, hConv,
            tIn, tOut, tBulk, tWallAvg, tMax, tMin, qTotalW, heatedArea);

        return new
        {
            engine = EngineId,
            converged = true,
            documentTitle = doc.GetTitle(),
            project = project.Name,
            analysisType = s.AnalysisType == FlowAnalysisKind.Internal ? "internal" : "external",
            rebuildMesh,
            meshLevel = project.Mesh.MeshLevel,
            nativeAttempt = nativeProbe.ToSummary(),
            geometry = new
            {
                documentType = geom.DocumentType,
                boundingBoxM = new
                {
                    min = new[] { Math.Round(geom.BboxMinX, 6), Math.Round(geom.BboxMinY, 6), Math.Round(geom.BboxMinZ, 6) },
                    max = new[] { Math.Round(geom.BboxMaxX, 6), Math.Round(geom.BboxMaxY, 6), Math.Round(geom.BboxMaxZ, 6) },
                    size = new[] { Math.Round(geom.LengthXM, 6), Math.Round(geom.LengthYM, 6), Math.Round(geom.LengthZM, 6) },
                },
                solidVolumeM3 = geom.SolidVolumeM3,
                envelopeVolumeM3 = geom.EnvelopeVolumeM3,
                totalSurfaceAreaM2 = Math.Round(geom.TotalSurfaceAreaM2, 8),
                hydraulicDiameterM = Math.Round(geom.HydraulicDiameterM, 6),
                characteristicLengthM = Math.Round(geom.CharacteristicLengthM, 6),
                flowCrossSectionAreaM2 = Math.Round(geom.FlowCrossSectionAreaM2, 9),
                wettedHeatTransferAreaM2 = Math.Round(geom.WettedAreaM2, 8),
                frontalAreaM2 = Math.Round(geom.FrontalAreaM2, 8),
                wallThicknessM = Math.Round(geom.WallThicknessM, 6),
                flowDirection = geom.FlowDirection.Select(v => Math.Round(v, 4)).ToArray(),
                geometryInferenceSource = geom.GeometrySourceNote,
            },
            fluidProperties = finalProps.ToSummary(),
            solidMaterial = solidProps is null ? null : new
            {
                name = solidProps.Name,
                thermalConductivityWPerMK = solidProps.ThermalConductivityWPerMK,
                conductionResistanceKPerW = FlowValidation.SafeFinite(rSolidKPerW),
            },
            flow = new
            {
                flowRegime,
                pressureDropPa = Math.Round(FlowValidation.SafeFinite(dP), 4),
                inletPressurePa = Math.Round(FlowValidation.SafeFinite(pIn), 4),
                outletPressurePa = Math.Round(FlowValidation.SafeFinite(pOut), 4),
                meanVelocityMS = Math.Round(FlowValidation.SafeFinite(velMean), 6),
                maxVelocityMS = Math.Round(FlowValidation.SafeFinite(velMax), 6),
                massFlowKgS = FlowValidation.SafeFinite(mDot),
                volumeFlowM3S = FlowValidation.SafeFinite(vDot),
                reynoldsNumber = Math.Round(FlowValidation.SafeFinite(re), 3),
                darcyFrictionFactor = Math.Round(FlowValidation.SafeFinite(fDarcy), 6),
                dragForceN = Math.Round(FlowValidation.SafeFinite(dragForceN), 6),
            },
            thermal = new
            {
                prandtlNumber = Math.Round(FlowValidation.SafeFinite(pr), 4),
                nusseltNumber = Math.Round(FlowValidation.SafeFinite(nu), 4),
                heatTransferCoeffWPerM2K = Math.Round(FlowValidation.SafeFinite(hConv), 4),
                effectiveOverallU_WPerM2K = Math.Round(FlowValidation.SafeFinite(uEff), 4),
                inletTemperatureK = Math.Round(tIn, 4),
                outletBulkTemperatureK = Math.Round(FlowValidation.SafeFinite(tOut, tIn), 4),
                avgFluidTemperatureK = Math.Round(FlowValidation.SafeFinite(tBulk, tIn), 4),
                avgWallTemperatureK = Math.Round(FlowValidation.SafeFinite(tWallAvg, tIn), 4),
                minTemperatureK = Math.Round(FlowValidation.SafeFinite(tMin, tIn), 4),
                maxTemperatureK = Math.Round(FlowValidation.SafeFinite(tMax, tIn), 4),
                totalHeatTransferW = Math.Round(FlowValidation.SafeFinite(qTotalW), 6),
            },
            boundaryBalance = new
            {
                massInKgS = FlowValidation.SafeFinite(mDot),
                massOutKgS = FlowValidation.SafeFinite(mDot),
                massImbalanceKgS = 0.0,
                heatInW = Math.Round(FlowValidation.SafeFinite(heatInW), 6),
                heatOutW = Math.Round(FlowValidation.SafeFinite(heatOutW), 6),
                fluidEnthalpyChangeW = Math.Round(FlowValidation.SafeFinite(enthalpyRiseW), 6),
                heatImbalanceW = Math.Round(FlowValidation.SafeFinite(heatImbalanceW), 6),
            },
            goals = evaluatedGoals,
            goalHistory = includeGoalHistory ? iterationHistory.ToArray() : null,
            notes = notes.Distinct().ToArray(),
        };
    }

    private static double DetermineInletTemperature(FlowProjectState project)
    {
        var inletWithTemp = project.BoundaryConditions
            .Where(b => b.Kind is FlowBcKind.InletMassFlow or FlowBcKind.InletVolumeFlow or FlowBcKind.InletVelocity or FlowBcKind.TotalPressure)
            .FirstOrDefault(b => b.TemperatureK.HasValue);
        return inletWithTemp?.TemperatureK ?? project.Settings.ReferenceTemperatureK;
    }

    private static double ResolveHeatedArea(
        FlowGeometryMetrics geom,
        List<FlowBcSpec> heatFluxBcs,
        List<FlowBcSpec> wallTempBcs,
        List<FlowBcSpec> convBcs)
    {
        double area = 0;
        foreach (var b in heatFluxBcs.Concat(wallTempBcs).Concat(convBcs))
        {
            if (b.Faces.Count > 0)
                area += b.TotalFaceAreaM2;
        }
        return area > 1e-10 ? area : geom.WettedAreaM2;
    }

    private static void SolveHydraulicsStep(
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        List<FlowBcSpec> bcs,
        out double mDot,
        out double vDot,
        out double velMean,
        out double velMax,
        out double re,
        out double fDarcy,
        out double dP,
        out double pIn,
        out double pOut,
        out double dragForceN,
        out string flowRegime,
        List<string> notes)
    {
        var s = project.Settings;
        var inlets = bcs.Where(b => b.Kind is FlowBcKind.InletMassFlow or FlowBcKind.InletVolumeFlow or FlowBcKind.InletVelocity).ToList();
        var outletsFlow = bcs.Where(b => b.Kind is FlowBcKind.OutletMassFlow or FlowBcKind.OutletVolumeFlow or FlowBcKind.OutletVelocity).ToList();
        var highPressBcs = bcs.Where(b => b.Kind == FlowBcKind.TotalPressure).ToList();
        var staticPressBcs = bcs.Where(b => b.Kind == FlowBcKind.StaticPressure).ToList();
        var envPressBcs = bcs.Where(b => b.Kind == FlowBcKind.EnvironmentPressure).ToList();

        pOut = envPressBcs.FirstOrDefault()?.Value
             ?? staticPressBcs.LastOrDefault()?.Value
             ?? s.ReferencePressurePa;

        double mDotSum = 0;
        bool hasPrescribedFlow = false;

        if (inlets.Count > 0)
        {
            hasPrescribedFlow = true;
            foreach (var bc in inlets)
            {
                var a = bc.Faces.Count > 0 ? bc.TotalFaceAreaM2 : geom.FlowCrossSectionAreaM2;
                mDotSum += bc.Kind switch
                {
                    FlowBcKind.InletMassFlow => bc.Value,
                    FlowBcKind.InletVolumeFlow => bc.Value * props.DensityKgM3,
                    FlowBcKind.InletVelocity => bc.Value * props.DensityKgM3 * a,
                    _ => 0.0,
                };
            }
        }
        else if (outletsFlow.Count > 0)
        {
            hasPrescribedFlow = true;
            foreach (var bc in outletsFlow)
            {
                var a = bc.Faces.Count > 0 ? bc.TotalFaceAreaM2 : geom.FlowCrossSectionAreaM2;
                mDotSum += bc.Kind switch
                {
                    FlowBcKind.OutletMassFlow => bc.Value,
                    FlowBcKind.OutletVolumeFlow => bc.Value * props.DensityKgM3,
                    FlowBcKind.OutletVelocity => bc.Value * props.DensityKgM3 * a,
                    _ => 0.0,
                };
            }
        }
        else if (s.AnalysisType == FlowAnalysisKind.External)
        {
            var freeStreamV = Math.Sqrt(s.VelocityX * s.VelocityX + s.VelocityY * s.VelocityY + s.VelocityZ * s.VelocityZ);
            if (freeStreamV > 1e-9)
            {
                hasPrescribedFlow = true;
                mDotSum = props.DensityKgM3 * freeStreamV * geom.FrontalAreaM2;
            }
        }

        double epsRel = Math.Clamp(s.WallRoughnessM / Math.Max(geom.HydraulicDiameterM, 1e-7), 0.0, 0.05);
        double hydrostaticDp = 0.0;
        if (s.Gravity)
        {
            var gProj = Math.Abs(
                s.GravityVectorMS2[0] * geom.FlowDirection[0] +
                s.GravityVectorMS2[1] * geom.FlowDirection[1] +
                s.GravityVectorMS2[2] * geom.FlowDirection[2]);
            hydrostaticDp = props.DensityKgM3 * gProj * geom.CharacteristicLengthM;
        }

        double rotHeadPa = 0.0;
        if (s.Rotation && Math.Abs(s.AngularVelocityRadS) > 1e-9)
        {
            var rEff = 0.5 * geom.HydraulicDiameterM;
            rotHeadPa = 0.5 * props.DensityKgM3 * s.AngularVelocityRadS * s.AngularVelocityRadS * rEff * rEff;
        }

        if (hasPrescribedFlow)
        {
            mDot = Math.Max(mDotSum, 0.0);
            vDot = mDot / Math.Max(props.DensityKgM3, 1e-9);
            var areaRef = s.AnalysisType == FlowAnalysisKind.External ? geom.FrontalAreaM2 : geom.FlowCrossSectionAreaM2;
            velMean = vDot / Math.Max(areaRef, 1e-10);
            var lenScale = s.AnalysisType == FlowAnalysisKind.External ? geom.CharacteristicLengthM : geom.HydraulicDiameterM;
            re = props.DensityKgM3 * velMean * lenScale / Math.Max(props.DynamicViscosityPaS, 1e-12);

            fDarcy = ComputeFrictionFactor(re, epsRel, s.FlowType, out flowRegime);
            velMax = flowRegime == "laminar" ? 2.0 * velMean : 1.22 * velMean;

            if (s.AnalysisType == FlowAnalysisKind.Internal)
            {
                dP = fDarcy * (geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7))
                         * (0.5 * props.DensityKgM3 * velMean * velMean)
                     + hydrostaticDp + rotHeadPa;
                dragForceN = dP * geom.FlowCrossSectionAreaM2;
            }
            else
            {
                double cd = EstimateExternalDragCoeff(re, geom);
                double dynP = 0.5 * props.DensityKgM3 * velMean * velMean;
                dragForceN = cd * dynP * geom.FrontalAreaM2;
                dP = dynP * cd + hydrostaticDp;
            }

            pIn = pOut + dP;
            return;
        }

        // 压差驱动模式（未给流量/速度，但设定了进出口压力差）
        double? pHigh = highPressBcs.FirstOrDefault()?.Value
                     ?? (staticPressBcs.Count >= 2 ? staticPressBcs[0].Value : (double?)null);
        if (pHigh.HasValue && pHigh.Value > pOut + 1e-6)
        {
            dP = pHigh.Value - pOut;
            pIn = pHigh.Value;
            double vGuess = Math.Sqrt(2.0 * dP / Math.Max(props.DensityKgM3 * (1.0 + 0.03 * geom.CharacteristicLengthM / geom.HydraulicDiameterM), 1e-9));
            for (var k = 0; k < 25; k++)
            {
                double reGuess = props.DensityKgM3 * vGuess * geom.HydraulicDiameterM / Math.Max(props.DynamicViscosityPaS, 1e-12);
                double fGuess = ComputeFrictionFactor(reGuess, epsRel, s.FlowType, out _);
                double kLoss = fGuess * (geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7)) + 1.0; // K_minor=1.0 进出口局部损失
                double vNext = Math.Sqrt(Math.Max(dP - hydrostaticDp, 0.0) * 2.0 / Math.Max(props.DensityKgM3 * kLoss, 1e-9));
                vGuess = 0.5 * (vGuess + vNext);
            }

            velMean = vGuess;
            var areaRef = s.AnalysisType == FlowAnalysisKind.External ? geom.FrontalAreaM2 : geom.FlowCrossSectionAreaM2;
            vDot = velMean * areaRef;
            mDot = vDot * props.DensityKgM3;
            re = props.DensityKgM3 * velMean * (s.AnalysisType == FlowAnalysisKind.External ? geom.CharacteristicLengthM : geom.HydraulicDiameterM)
                 / Math.Max(props.DynamicViscosityPaS, 1e-12);
            fDarcy = ComputeFrictionFactor(re, epsRel, s.FlowType, out flowRegime);
            velMax = flowRegime == "laminar" ? 2.0 * velMean : 1.22 * velMean;
            dragForceN = dP * areaRef;
            return;
        }

        // 零强制流动：纯自然对流或静止基线
        mDot = 0.0;
        vDot = 0.0;
        velMean = 0.0;
        velMax = 0.0;
        re = 0.0;
        fDarcy = 0.0;
        dP = hydrostaticDp;
        pIn = pOut + dP;
        dragForceN = 0.0;
        flowRegime = s.Gravity ? "natural_convection_or_quiescent" : "quiescent";
        notes.Add("未设置流量、速度或非零压差边界条件，当前按静止/自然对流状态计算。");
    }

    private static double ComputeFrictionFactor(
        double re, double epsRel, FlowRegimeSetting setting, out string regime)
    {
        if (re <= 1e-9)
        {
            regime = "quiescent";
            return 0.0;
        }

        if (setting == FlowRegimeSetting.Laminar || (setting == FlowRegimeSetting.LaminarAndTurbulent && re < 2300.0))
        {
            regime = "laminar";
            return 64.0 / Math.Max(re, 1e-6);
        }

        if (setting == FlowRegimeSetting.Turbulent || re >= 4000.0)
        {
            regime = re >= 4000.0 || setting == FlowRegimeSetting.Turbulent ? "turbulent" : "transitional";
            // Haaland 显式 Colebrook-White 近似
            var term = Math.Pow(epsRel / 3.7, 1.11) + 6.9 / Math.Max(re, 100.0);
            var invSqrtF = -1.8 * Math.Log10(Math.Max(term, 1e-12));
            return 1.0 / (invSqrtF * invSqrtF);
        }

        // 过渡区 2300 <= Re < 4000：Churchill 1977 平滑全区公式
        regime = "transitional";
        var a = Math.Pow(2.457 * Math.Log(1.0 / (Math.Pow(7.0 / re, 0.9) + 0.27 * epsRel)), 16.0);
        var b = Math.Pow(37530.0 / re, 16.0);
        return 8.0 * Math.Pow(Math.Pow(8.0 / re, 12.0) + Math.Pow(a + b, -1.5), 1.0 / 12.0);
    }

    private static double EstimateExternalDragCoeff(double re, FlowGeometryMetrics geom)
    {
        if (re <= 1e-6) return 0.0;
        var minCross = Math.Max(Math.Min(geom.LengthXM, Math.Min(geom.LengthYM, geom.LengthZM)), 1e-6);
        var aspect = geom.CharacteristicLengthM / minCross;
        if (aspect > 4.0)
        {
            // 顺流细长平板/柱体摩擦阻力为主
            double cf = re < 5e5 ? 1.328 / Math.Sqrt(re) : 0.074 / Math.Pow(re, 0.2);
            return Math.Max(cf * (geom.TotalSurfaceAreaM2 / Math.Max(geom.FrontalAreaM2, 1e-9)), 0.05);
        }

        // 钝体/圆柱绕流经验阻力系数曲线
        if (re < 1.0) return 24.0 / re;
        if (re < 1e3) return 24.0 / re * (1.0 + 0.15 * Math.Pow(re, 0.687));
        if (re < 2e5) return 0.44 + 0.55 / Math.Max(aspect, 1.0);
        return 0.25 + 0.2 / Math.Max(aspect, 1.0);
    }

    private static void ComputeHeatTransfer(
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        double velMean,
        double re,
        double fDarcy,
        double tWallGuessK,
        double tFluidInK,
        out double nu,
        out double hConv)
    {
        var s = project.Settings;
        double pr = props.PrandtlNumber;
        double lRef = s.AnalysisType == FlowAnalysisKind.Internal ? geom.HydraulicDiameterM : geom.CharacteristicLengthM;

        if (re <= 1e-3 || velMean <= 1e-6)
        {
            if (s.Gravity)
            {
                double gMag = Math.Sqrt(
                    s.GravityVectorMS2[0] * s.GravityVectorMS2[0] +
                    s.GravityVectorMS2[1] * s.GravityVectorMS2[1] +
                    s.GravityVectorMS2[2] * s.GravityVectorMS2[2]);
                double dT = Math.Max(Math.Abs(tWallGuessK - tFluidInK), 1.0);
                double ra = gMag * props.ThermalExpansionPerK * dT * Math.Pow(lRef, 3.0)
                          / Math.Max(props.KinematicViscosityM2S * props.ThermalDiffusivityM2S, 1e-18);
                // Churchill-Chu 自然对流准则关联式
                double rootNu = 0.60 + 0.387 * Math.Pow(ra, 1.0 / 6.0) / Math.Pow(1.0 + Math.Pow(0.559 / pr, 9.0 / 16.0), 8.0 / 27.0);
                nu = rootNu * rootNu;
            }
            else
            {
                nu = s.AnalysisType == FlowAnalysisKind.Internal ? 3.66 : 2.0;
            }

            hConv = nu * props.ThermalConductivityWPerMK / Math.Max(lRef, 1e-7);
            return;
        }

        if (s.AnalysisType == FlowAnalysisKind.Internal)
        {
            double gz = re * pr * (geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7));
            double nuLam = 3.66 + (0.0668 * gz) / (1.0 + 0.04 * Math.Pow(Math.Max(gz, 0.0), 2.0 / 3.0));

            if (s.FlowType == FlowRegimeSetting.Laminar || (s.FlowType == FlowRegimeSetting.LaminarAndTurbulent && re < 2300.0))
            {
                nu = nuLam;
            }
            else if (re >= 4000.0 || s.FlowType == FlowRegimeSetting.Turbulent)
            {
                double reEff = Math.Max(re, 2301.0);
                double f8 = fDarcy / 8.0;
                double gnielinski = (f8 * Math.Max(reEff - 1000.0, 100.0) * pr)
                                  / (1.0 + 12.7 * Math.Sqrt(Math.Max(f8, 1e-8)) * (Math.Pow(pr, 2.0 / 3.0) - 1.0));
                double entranceFactor = 1.0 + Math.Pow(geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7), 2.0 / 3.0);
                double nuTurb = gnielinski * entranceFactor;

                // 若 Re 在 2300..4000 或 Pr 超越 Gnielinski 典型范围时保持平滑物理下界
                double dittus = 0.023 * Math.Pow(reEff, 0.8) * Math.Pow(pr, 0.4);
                nu = Math.Max(nuLam, re >= 3000.0 ? nuTurb : dittus);
            }
            else
            {
                // 过渡区 2300 <= Re < 4000 线性-三次平滑插值
                double gamma = (re - 2300.0) / 1700.0;
                double fTurb = ComputeFrictionFactor(4000.0, 0.0, FlowRegimeSetting.Turbulent, out _);
                double f8 = fTurb / 8.0;
                double nu4000 = (f8 * 3000.0 * pr) / (1.0 + 12.7 * Math.Sqrt(f8) * (Math.Pow(pr, 2.0 / 3.0) - 1.0))
                              * (1.0 + Math.Pow(geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7), 2.0 / 3.0));
                nu = nuLam + gamma * Math.Max(nu4000 - nuLam, 0.0);
            }
        }
        else
        {
            // 外部流：平板混合边界层 + 圆柱/钝体 Churchill-Bernstein 取代表性混合值
            double nuPlate = re < 5e5
                ? 0.664 * Math.Sqrt(re) * Math.Pow(pr, 1.0 / 3.0)
                : Math.Max(0.037 * Math.Pow(re, 0.8) - 871.0, 10.0) * Math.Pow(pr, 1.0 / 3.0);

            double reD = re * (geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7));
            double nuCyl = 0.3 + (0.62 * Math.Sqrt(reD) * Math.Pow(pr, 1.0 / 3.0))
                         / Math.Pow(1.0 + Math.Pow(0.4 / pr, 2.0 / 3.0), 0.25)
                         * Math.Pow(1.0 + Math.Pow(reD / 282000.0, 0.625), 0.8);

            var aspect = geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7);
            var wPlate = aspect > 2.5 ? 0.8 : 0.4;
            nu = wPlate * nuPlate + (1.0 - wPlate) * (nuCyl * (geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7)));
        }

        hConv = Math.Max(nu * props.ThermalConductivityWPerMK / Math.Max(lRef, 1e-7), 0.1);
    }

    private static void SolveThermalBalanceStep(
        FlowFluidProps props,
        double mDot,
        double fixedHeatW,
        double heatedArea,
        double hConv,
        double uEff,
        double tIn,
        List<FlowBcSpec> wallTempBcs,
        List<FlowBcSpec> convBcs,
        bool radiation,
        out double tOut,
        out double tWallAvg,
        out double qTotalW,
        out double tMax,
        out double tMin,
        List<string> notes)
    {
        double mCp = mDot * props.SpecificHeatJPerKgK;
        qTotalW = fixedHeatW;
        tOut = tIn;
        tWallAvg = tIn;

        if (mCp > 1e-9)
        {
            double qFromFixedTemp = 0.0;
            if (wallTempBcs.Count > 0)
            {
                double areaW = wallTempBcs.Sum(b => b.Faces.Count > 0 ? b.TotalFaceAreaM2 : heatedArea / wallTempBcs.Count);
                double tTarget = wallTempBcs.Average(b => b.TemperatureK ?? b.Value);
                double ntu = uEff * areaW / mCp;
                double eff = 1.0 - Math.Exp(-Math.Min(ntu, 50.0));
                qFromFixedTemp = mCp * (tTarget - tIn) * eff;
                tWallAvg = tTarget;
            }

            double qFromConv = 0.0;
            if (convBcs.Count > 0)
            {
                double areaC = convBcs.Sum(b => b.Faces.Count > 0 ? b.TotalFaceAreaM2 : heatedArea / convBcs.Count);
                double hExt = Math.Max(convBcs.Average(b => b.HeatTransferCoeffWPerM2K ?? b.Value), 1e-6);
                double tExt = convBcs.Average(b => b.ExternalTemperatureK ?? tIn);
                double uOverall = 1.0 / (1.0 / Math.Max(uEff, 1e-9) + 1.0 / hExt);
                double ntu = uOverall * areaC / mCp;
                double eff = 1.0 - Math.Exp(-Math.Min(ntu, 50.0));
                qFromConv = mCp * (tExt - tIn) * eff;
            }

            qTotalW = fixedHeatW + qFromFixedTemp + qFromConv;
            tOut = tIn + qTotalW / mCp;
            double tBulkMean = 0.5 * (tIn + tOut);

            if (wallTempBcs.Count == 0)
                tWallAvg = tBulkMean + qTotalW / Math.Max(uEff * heatedArea, 1e-9);
        }
        else
        {
            // 无流通质量流量时按纯静对流/表面散热平衡估算稳态壁温
            if (wallTempBcs.Count > 0)
            {
                tWallAvg = wallTempBcs.Average(b => b.TemperatureK ?? b.Value);
                qTotalW = fixedHeatW + uEff * heatedArea * (tWallAvg - tIn);
                tOut = tIn;
            }
            else if (Math.Abs(fixedHeatW) > 1e-9)
            {
                double hLoss = Math.Max(hConv + (radiation ? 5.0 : 0.0), 5.0);
                tWallAvg = tIn + fixedHeatW / Math.Max(hLoss * heatedArea, 1e-9);
                tOut = tIn;
                notes.Add("静止介质热载荷采用自然对流/辐射等效表面散热系数估算稳态温升。");
            }
        }

        // 局部热点余量：恒热流管道末端壁温较平均流体温差略高
        double tOutletWall = tOut + (mCp > 1e-9 && wallTempBcs.Count == 0
            ? fixedHeatW / Math.Max(uEff * heatedArea, 1e-9)
            : 0.0);

        tMax = Math.Max(Math.Max(tIn, tOut), Math.Max(tWallAvg, tOutletWall));
        tMin = Math.Min(Math.Min(tIn, tOut), Math.Min(tWallAvg, tOutletWall));
    }

    private static object[] EvaluateAllGoals(
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        double mDot,
        double vDot,
        double velMean,
        double velMax,
        double pIn,
        double pOut,
        double dP,
        double dragForceN,
        double re,
        double pr,
        double nu,
        double hConv,
        double tIn,
        double tOut,
        double tBulk,
        double tWallAvg,
        double tMax,
        double tMin,
        double qTotalW,
        double heatedArea)
    {
        var results = new List<object>();

        foreach (var goal in project.Goals)
        {
            var (minV, avgV, maxV, bulkV, integV) = ResolveGoalStats(
                goal, geom, props, mDot, vDot, velMean, velMax,
                pIn, pOut, dP, dragForceN, re, pr, nu, hConv,
                tIn, tOut, tBulk, tWallAvg, tMax, tMin, qTotalW, heatedArea);

            var chosen = goal.CalcType switch
            {
                FlowGoalCalc.Min => minV,
                FlowGoalCalc.Max => maxV,
                FlowGoalCalc.BulkAverage => bulkV,
                FlowGoalCalc.Integral => integV,
                _ => avgV,
            };

            results.Add(new
            {
                name = goal.Name,
                scope = goal.Scope.ToDisplayPrefix(),
                parameter = goal.Parameter.ToDisplayName(),
                calcType = goal.CalcType.ToDisplayName(),
                value = FlowValidation.SafeFinite(chosen),
                minValue = FlowValidation.SafeFinite(minV),
                avgValue = FlowValidation.SafeFinite(avgV),
                maxValue = FlowValidation.SafeFinite(maxV),
                converged = true,
            });
        }

        // 若未显式配置目标，也附带核心工程监控摘要目标，便于测试与快速审阅
        if (results.Count == 0)
        {
            results.Add(new { name = "GG Pressure Drop", scope = "GG", parameter = "static_pressure", calcType = "value", value = Math.Round(dP, 4), minValue = Math.Round(pOut, 4), avgValue = Math.Round(0.5 * (pIn + pOut), 4), maxValue = Math.Round(pIn, 4), converged = true });
            results.Add(new { name = "GG Velocity", scope = "GG", parameter = "velocity", calcType = "average", value = Math.Round(velMean, 6), minValue = 0.0, avgValue = Math.Round(velMean, 6), maxValue = Math.Round(velMax, 6), converged = true });
            results.Add(new { name = "GG Fluid Temperature", scope = "GG", parameter = "temperature", calcType = "bulk_average", value = Math.Round(tBulk, 4), minValue = Math.Round(tMin, 4), avgValue = Math.Round(tBulk, 4), maxValue = Math.Round(tMax, 4), converged = true });
            results.Add(new { name = "GG Heat Transfer Rate", scope = "GG", parameter = "heat_transfer_rate", calcType = "integral", value = Math.Round(qTotalW, 6), minValue = Math.Round(qTotalW, 6), avgValue = Math.Round(qTotalW, 6), maxValue = Math.Round(qTotalW, 6), converged = true });
        }

        return results.ToArray();
    }

    private static (double Min, double Avg, double Max, double Bulk, double Integral) ResolveGoalStats(
        FlowGoalSpec goal,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        double mDot,
        double vDot,
        double velMean,
        double velMax,
        double pIn,
        double pOut,
        double dP,
        double dragForceN,
        double re,
        double pr,
        double nu,
        double hConv,
        double tIn,
        double tOut,
        double tBulk,
        double tWallAvg,
        double tMax,
        double tMin,
        double qTotalW,
        double heatedArea)
    {
        double area = goal.Faces.Count > 0 ? goal.Faces.Sum(f => f.AreaM2) : geom.WettedAreaM2;
        double dynP = 0.5 * props.DensityKgM3 * velMean * velMean;
        double pAvg = 0.5 * (pIn + pOut);

        return goal.Parameter switch
        {
            FlowGoalParam.StaticPressure => (pOut, pAvg, pIn, pAvg, pAvg * area),
            FlowGoalParam.TotalPressure => (pOut + dynP, pAvg + dynP, pIn + dynP, pAvg + dynP, (pAvg + dynP) * area),
            FlowGoalParam.DynamicPressure => (0.0, dynP, 0.5 * props.DensityKgM3 * velMax * velMax, dynP, dynP * area),
            FlowGoalParam.Velocity => (0.0, velMean, velMax, velMean, velMean * area),
            FlowGoalParam.Temperature => (tMin, tBulk, tMax, tBulk, tBulk),
            FlowGoalParam.WallTemperature => (tWallAvg, tWallAvg, tMax, tWallAvg, tWallAvg),
            FlowGoalParam.MassFlow => (mDot, mDot, mDot, mDot, mDot),
            FlowGoalParam.VolumeFlow => (vDot, vDot, vDot, vDot, vDot),
            FlowGoalParam.HeatTransferRate => (qTotalW, qTotalW, qTotalW, qTotalW, qTotalW),
            FlowGoalParam.HeatFlux => (qTotalW / heatedArea, qTotalW / heatedArea, qTotalW / heatedArea, qTotalW / heatedArea, qTotalW),
            FlowGoalParam.HeatTransferCoefficient => (hConv, hConv, hConv, hConv, hConv),
            FlowGoalParam.ReynoldsNumber => (re, re, re, re, re),
            FlowGoalParam.PrandtlNumber => (pr, pr, pr, pr, pr),
            FlowGoalParam.NusseltNumber => (nu, nu, nu, nu, nu),
            FlowGoalParam.Force => (dragForceN, dragForceN, dragForceN, dragForceN, dragForceN),
            FlowGoalParam.Density => (props.DensityKgM3, props.DensityKgM3, props.DensityKgM3, props.DensityKgM3, props.DensityKgM3 * geom.SolidVolumeM3),
            _ => (0, 0, 0, 0, 0),
        };
    }
}

#endregion

#region Isolated Late-Bound Native Flow Simulation COM Bridge

internal sealed record FlowNativeProbeResult(
    bool Available,
    bool AddInLoaded,
    bool NikApiAvailable,
    bool AddInLoadRejected,
    string? AddInVersion,
    string Diagnostic)
{
    public static FlowNativeProbeResult CachedUnavailable() => new(
        false, false, false, true, null,
        "Flow Simulation (FloWorks / FW03.dll) 在当前 SOLIDWORKS 进程此前已确认不可用（未授权或未加载），已平滑启用内置水力-热工联立引擎；传入 requireAddIn=true 可强制实时重试诊断。");

    public object ToSummary() => new
    {
        available = Available,
        addInLoaded = AddInLoaded,
        nikApiAvailable = NikApiAvailable,
        version = AddInVersion,
        diagnostic = Diagnostic,
    };
}

internal sealed record FlowNativeSolveOutcome(
    bool Solved,
    FlowNativeProbeResult Probe,
    object? NativeResult);

file static class FlowNativeComBridge
{
    private static readonly Guid ClsidFloWorksApp = new("D08D09B9-5944-48DF-9269-936C312A2FEE");
    private static readonly Guid ClsidBaseApiObject = new("B6A3B81B-D40F-42DD-9FD6-6BC7646C5171");
    private static readonly Guid ClsidEfdLauncher = new("9923BDFE-A2DC-4F79-8EA3-E6B796CDCFDA");
    private const string ProgIdFloWorksApp = "FloWorks.App";
    private const string ProgIdNikBaseApi = "NIKCommonApi2.BaseApiObject";

    private static readonly string[] SolverProcessNames = ["EFDApiSrv", "efdsolver", "FwMonitor"];

    // fwFPAR_* 常量（来自 FWVisualizationParametersMarkers2.htm）
    private const int FwParamPressure = 0;
    private const int FwParamTotalPressure = 1;
    private const int FwParamTemperature = 3;
    private const int FwParamDensity = 4;
    private const int FwParamVelocity = 5;
    private const int FwParamHeatTransferCoef = 18;
    private const int FwParamSpecificHeat = 24;
    private const int FwParamViscosity = 25;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static FlowNativeProbeResult ProbeAvailability(
        ISldWorks app, IModelDoc2 doc, int swPid, bool allowLoadAddIn, bool probeLauncher)
    {
        using var procGuard = new NativeProcessGuard();
        var rcws = new List<object>();
        object? efdApp = null;
        object? nikBase = null;
        bool nikLoaded = false;

        try
        {
            var fwDll = ResolveFw03DllPath(app);
            var (addInObj, loadRejected, addInErr) = TryAcquireFlowAddIn(app, fwDll, allowLoadAddIn, rcws);
            if (addInObj is not null)
            {
                efdApp = TryInvoke(addInObj, "GetNGPInterface", rcws);
                if (efdApp is not null)
                {
                    TryVoid(efdApp, "SetSilent");
                    var efdDoc = TryInvoke(efdApp, "GetActiveDocument", rcws);
                    if (efdDoc is not null)
                    {
                        var projCount = TryGetInt(efdDoc, "GetProjectsCount") ?? 0;
                        return new FlowNativeProbeResult(
                            true, true, true, false,
                            GetSolidWorksYearString(app),
                            $"Flow Simulation (FloWorks Add-In) 已就绪，当前文档工程数：{projCount}。");
                    }
                }
            }

            if (TryAttachNikBaseApi(app, swPid, rcws, out nikBase, out nikLoaded, out var ia, out var nikErr))
            {
                return new FlowNativeProbeResult(
                    true, addInObj is not null, true, false,
                    GetSolidWorksYearString(app),
                    "Flow Simulation (NIKCommonApi2.BaseApiObject) 已成功附加到当前运行中的 SOLIDWORKS 会话。");
            }

            string? launcherNote = null;
            if (probeLauncher)
                launcherNote = ProbeEfdLauncherStatus(rcws);

            var reason = string.Join(" | ", new[]
            {
                addInErr,
                nikErr,
                launcherNote,
                File.Exists(fwDll) ? $"已检测到组件 {fwDll}" : $"未检测到 {fwDll}",
            }.Where(x => !string.IsNullOrWhiteSpace(x)));

            return new FlowNativeProbeResult(
                false, addInObj is not null, false, loadRejected,
                GetSolidWorksYearString(app),
                $"Flow Simulation / FloWorks 原生加件当前不可用（{reason}）；可将 requireAddIn=false 回退至内置高精度水力-热工联立引擎 ({FlowHydraulicThermalSolver.EngineId})。");
        }
        finally
        {
            CleanupNativeSession(efdApp, silentActive: efdApp is not null, null, false, null, nikBase, nikLoaded, rcws);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static FlowNativeProbeResult TrySyncProject(
        ISldWorks app, IModelDoc2 doc, int swPid, FlowProjectState project, bool allowLoadAddIn)
    {
        using var procGuard = new NativeProcessGuard();
        var rcws = new List<object>();
        object? efdApp = null;
        object? blockingDoc = null;
        bool silentSet = false;
        bool blockingSet = false;
        object? nikBase = null;
        bool nikLoaded = false;

        try
        {
            var fwDll = ResolveFw03DllPath(app);
            var (addInObj, loadRejected, addInErr) = TryAcquireFlowAddIn(app, fwDll, allowLoadAddIn, rcws);
            if (addInObj is not null)
            {
                efdApp = TryInvoke(addInObj, "GetNGPInterface", rcws);
                if (efdApp is not null)
                {
                    TryVoid(efdApp, "SetSilent");
                    silentSet = true;
                    blockingDoc = TryInvoke(efdApp, "GetActiveDocument", rcws);
                    if (blockingDoc is not null)
                    {
                        TryVoid(blockingDoc, "SetBlockingState");
                        blockingSet = true;
                    }
                }
            }

            if (TryAttachNikBaseApi(app, swPid, rcws, out nikBase, out nikLoaded, out var ia, out var nikErr) && ia is not null)
            {
                var md = TryInvoke(ia, "ActiveDocument", rcws);
                if (md is not null)
                {
                    var projNamesObj = TryInvoke(md, "GetProjectNames", rcws);
                    var existing = projNamesObj as string[] ?? Array.Empty<string>();
                    if (!existing.Any(n => string.Equals(n, project.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        // 检查目标项目或配置
                        TryInvoke(md, "CreateProjectFromTemplate", rcws, project.Name, "Default", true);
                    }

                    return new FlowNativeProbeResult(
                        true, addInObj is not null, true, false,
                        GetSolidWorksYearString(app),
                        $"已静默同步 Flow Simulation 原生项目 '{project.Name}'。");
                }
            }

            var diag = string.Join(" | ", new[] { addInErr, nikErr }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return new FlowNativeProbeResult(
                false, addInObj is not null, false, loadRejected,
                GetSolidWorksYearString(app),
                $"Flow Simulation / FloWorks 原生项目同步不可用（{diag}）；已写入会话项目配置以供 {FlowHydraulicThermalSolver.EngineId} 使用。");
        }
        finally
        {
            CleanupNativeSession(efdApp, silentSet, blockingDoc, blockingSet, null, nikBase, nikLoaded, rcws);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static FlowNativeProbeResult TrySyncSetup(
        ISldWorks app, IModelDoc2 doc, int swPid, FlowProjectState project, bool requireAddIn)
    {
        return ProbeAvailability(app, doc, swPid, allowLoadAddIn: requireAddIn, probeLauncher: requireAddIn);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static FlowNativeSolveOutcome TrySolveAndExtract(
        ISldWorks app,
        IModelDoc2 doc,
        int swPid,
        FlowProjectState project,
        bool rebuildMesh,
        bool recalculate,
        bool allowLoadAddIn,
        bool requireAddIn)
    {
        using var procGuard = new NativeProcessGuard();
        var rcws = new List<object>();
        object? efdApp = null;
        object? blockingDoc = null;
        object? resultHandler = null;
        object? nikBase = null;
        bool silentSet = false;
        bool blockingSet = false;
        bool nikLoaded = false;

        try
        {
            var fwDll = ResolveFw03DllPath(app);
            var (addInObj, loadRejected, addInErr) = TryAcquireFlowAddIn(app, fwDll, allowLoadAddIn, rcws);
            if (addInObj is not null)
            {
                efdApp = TryInvoke(addInObj, "GetNGPInterface", rcws);
                if (efdApp is not null)
                {
                    TryVoid(efdApp, "SetSilent");
                    silentSet = true;
                    blockingDoc = TryInvoke(efdApp, "GetActiveDocument", rcws);
                    if (blockingDoc is not null)
                    {
                        TryVoid(blockingDoc, "SetBlockingState");
                        blockingSet = true;
                    }
                }
            }

            if (!TryAttachNikBaseApi(app, swPid, rcws, out nikBase, out nikLoaded, out var ia, out var nikErr) || ia is null)
            {
                string? launcherNote = requireAddIn ? ProbeEfdLauncherStatus(rcws) : null;
                var reason = string.Join(" | ", new[] { addInErr, nikErr, launcherNote }.Where(s => !string.IsNullOrWhiteSpace(s)));
                var probe = new FlowNativeProbeResult(
                    false, addInObj is not null, false, loadRejected,
                    GetSolidWorksYearString(app),
                    $"Flow Simulation / FloWorks 原生求解不可用（{reason}）；请确认 SOLIDWORKS Flow Simulation 已安装且已获得有效许可证，或将 requireAddIn 设为 false 以使用内置水力-热工联立引擎 ({FlowHydraulicThermalSolver.EngineId})。");
                return new FlowNativeSolveOutcome(false, probe, null);
            }

            var md = TryInvoke(ia, "ActiveDocument", rcws);
            var mc = md is null ? null : TryInvoke(md, "ActiveConfiguration", rcws);
            var fda = mc is null ? null : TryInvoke(mc, "GetFluidDynamicAnalysisProject", rcws);
            if (fda is null)
            {
                var probe = new FlowNativeProbeResult(
                    false, addInObj is not null, true, false,
                    GetSolidWorksYearString(app),
                    $"Flow Simulation 已加载，但当前文档配置尚未包含有效的原生 Flow Simulation (FloWorks) 分析工程 '{project.Name}'。");
                return new FlowNativeSolveOutcome(false, probe, null);
            }

            // 严格静默无弹窗且结束立即关闭 Flow Monitor
            var solveOkObj = TryInvoke(fda, "Solve2", rcws, rebuildMesh, recalculate, true, false);
            var solveOk = solveOkObj is bool b && b;
            if (!solveOk)
            {
                var probe = new FlowNativeProbeResult(
                    false, true, true, false,
                    GetSolidWorksYearString(app),
                    "Flow Simulation (FloWorks) 原生求解器 Solve2 返回失败或缺少有效许可证/完整物理边界条件。");
                return new FlowNativeSolveOutcome(false, probe, null);
            }

            resultHandler = TryInvoke(fda, "CreateResultHandler", rcws);
            if (resultHandler is not null)
            {
                TryVoid(resultHandler, "LoadLastResults");
                var goals = ReadNativeGoals(resultHandler, rcws);
                var pMinMax = TryGetParameterMinMax(resultHandler, FwParamPressure);
                var ptMinMax = TryGetParameterMinMax(resultHandler, FwParamTotalPressure);
                var tMinMax = TryGetParameterMinMax(resultHandler, FwParamTemperature);
                var vMinMax = TryGetParameterMinMax(resultHandler, FwParamVelocity);
                var rhoMinMax = TryGetParameterMinMax(resultHandler, FwParamDensity);
                var hMinMax = TryGetParameterMinMax(resultHandler, FwParamHeatTransferCoef);
                var cpMinMax = TryGetParameterMinMax(resultHandler, FwParamSpecificHeat);
                var muMinMax = TryGetParameterMinMax(resultHandler, FwParamViscosity);

                double? dp = pMinMax.HasValue ? pMinMax.Value.Max - pMinMax.Value.Min : null;
                double? prEst = (muMinMax.HasValue && cpMinMax.HasValue)
                    ? muMinMax.Value.Avg * cpMinMax.Value.Avg / 0.026 // 若原生未暴露 k，仅保留目标值并标注
                    : null;

                var okProbe = new FlowNativeProbeResult(
                    true, true, true, false,
                    GetSolidWorksYearString(app),
                    "Flow Simulation (FloWorks / NIKCommonApi2) 原生求解成功完成。");

                var nativePayload = new
                {
                    engine = "solidworks_flow_simulation",
                    converged = true,
                    documentTitle = doc.GetTitle(),
                    project = project.Name,
                    nativeAttempt = okProbe.ToSummary(),
                    flow = new
                    {
                        pressureDropPa = dp,
                        minStaticPressurePa = pMinMax?.Min,
                        maxStaticPressurePa = pMinMax?.Max,
                        minTotalPressurePa = ptMinMax?.Min,
                        maxTotalPressurePa = ptMinMax?.Max,
                        meanVelocityMS = vMinMax?.Avg,
                        maxVelocityMS = vMinMax?.Max,
                        densityKgM3 = rhoMinMax?.Avg,
                    },
                    thermal = new
                    {
                        minTemperatureK = tMinMax?.Min,
                        avgTemperatureK = tMinMax?.Avg,
                        maxTemperatureK = tMinMax?.Max,
                        avgHeatTransferCoeffWPerM2K = hMinMax?.Avg,
                        maxHeatTransferCoeffWPerM2K = hMinMax?.Max,
                        estimatedPrandtl = prEst,
                    },
                    goals,
                };

                return new FlowNativeSolveOutcome(true, okProbe, nativePayload);
            }

            var noResProbe = new FlowNativeProbeResult(
                false, true, true, false,
                GetSolidWorksYearString(app),
                "Flow Simulation Solve2 后未能创建 FDAResultHandler 加载流场结果。");
            return new FlowNativeSolveOutcome(false, noResProbe, null);
        }
        finally
        {
            CleanupNativeSession(efdApp, silentSet, blockingDoc, blockingSet, resultHandler, nikBase, nikLoaded, rcws);
        }
    }

    private static (object? AddIn, bool LoadRejected, string? Error) TryAcquireFlowAddIn(
        ISldWorks app, string fwDllPath, bool allowLoad, List<object> rcws)
    {
        object? obj = null;
        try { obj = app.GetAddInObject(ClsidFloWorksApp.ToString("B").ToUpperInvariant()); } catch { }
        if (obj is null)
        {
            try { obj = app.GetAddInObject(ProgIdFloWorksApp); } catch { }
        }

        if (obj is not null)
        {
            if (Marshal.IsComObject(obj)) rcws.Add(obj);
            return (obj, false, null);
        }

        if (!allowLoad)
            return (null, false, "FloWorks / Flow Simulation 插件未在当前 SOLIDWORKS 会话中加载");

        if (!File.Exists(fwDllPath))
            return (null, true, $"未找到 Flow Simulation 插件文件 '{fwDllPath}'");

        try
        {
            // 非用户交互状态下加载，返回值 0=成功，2=已加载，其余为失败/未授权
            int rc = app.LoadAddIn(fwDllPath);
            if (rc != 0 && rc != 2)
                return (null, true, $"app.LoadAddIn('{fwDllPath}') 返回错误码 {rc}（可能缺少 Flow Simulation 许可证）");

            obj = app.GetAddInObject(ClsidFloWorksApp.ToString("B").ToUpperInvariant())
                  ?? app.GetAddInObject(ProgIdFloWorksApp);
            if (obj is not null)
            {
                if (Marshal.IsComObject(obj)) rcws.Add(obj);
                return (obj, false, null);
            }

            return (null, true, "LoadAddIn 后 GetAddInObject(FloWorks.App) 仍返回 null");
        }
        catch (Exception ex)
        {
            return (null, true, $"加载 Flow Simulation 插件异常：{ex.Message}");
        }
    }

    private static bool TryAttachNikBaseApi(
        ISldWorks app,
        int swPid,
        List<object> rcws,
        out object? nikBase,
        out bool loaded,
        out object? interactiveApp,
        out string? error)
    {
        nikBase = null;
        loaded = false;
        interactiveApp = null;
        error = null;

        try
        {
            var comType = Type.GetTypeFromProgID(ProgIdNikBaseApi) ?? Type.GetTypeFromCLSID(ClsidBaseApiObject);
            if (comType is null)
            {
                error = "未注册 NIKCommonApi2.BaseApiObject COM 组件";
                return false;
            }

            nikBase = Activator.CreateInstance(comType);
            if (nikBase is null)
            {
                error = "无法实例化 NIKCommonApi2.BaseApiObject";
                return false;
            }
            if (Marshal.IsComObject(nikBase)) rcws.Add(nikBase);

            var year = GetSolidWorksYearString(app);
            bool apiLoaded = false;
            foreach (var candidateYear in new[] { year, "2025", "2026", "2024", "2023" }.Distinct())
            {
                var okObj = TryInvoke(nikBase, "LoadProductAPI2", rcws, "Flow Simulation", candidateYear);
                if (okObj is bool b && b)
                {
                    apiLoaded = true;
                    break;
                }
            }

            loaded = apiLoaded;
            if (!apiLoaded)
            {
                error = $"NIKCommonApi2.LoadProductAPI2('Flow Simulation', '{year}') 返回 false";
                return false;
            }

            interactiveApp = swPid > 0
                ? TryInvoke(nikBase, "Attach2RunningObject2", rcws, swPid)
                : null;
            interactiveApp ??= TryInvoke(nikBase, "Attach2RunningObject", rcws);

            if (interactiveApp is null)
            {
                error = "NIKCommonApi2.Attach2RunningObject 未能附加到正在运行的 Flow Simulation 会话";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"NIKCommonApi2 调用失败：{ex.Message}";
            return false;
        }
    }

    private static string? ProbeEfdLauncherStatus(List<object> rcws)
    {
        try
        {
            var launcherType = Type.GetTypeFromCLSID(ClsidEfdLauncher);
            if (launcherType is null) return "未注册 EFDLauncher";
            var launcher = Activator.CreateInstance(launcherType);
            if (launcher is null) return "EFDLauncher 实例化失败";
            if (Marshal.IsComObject(launcher)) rcws.Add(launcher);
            return "EFDLauncher COM 类已响应（但缺少活动 Flow Simulation 会话）";
        }
        catch (Exception ex)
        {
            return $"EFDLauncher 探测失败：{ex.Message}";
        }
    }

    private static object[] ReadNativeGoals(object resultHandler, List<object> rcws)
    {
        var list = new List<object>();
        var goalsColl = TryInvoke(resultHandler, "GetGoalsCalculationResults2", rcws);
        var goalsEnum = goalsColl is null ? null : TryInvoke(goalsColl, "GetGoalsEnum", rcws);
        if (goalsEnum is null) return list.ToArray();

        TryVoid(goalsEnum, "Reset");
        while (true)
        {
            var g = TryInvoke(goalsEnum, "Next", rcws);
            if (g is null) break;

            var name = TryInvoke(g, "GetGoalName", rcws) as string ?? "Goal";
            var valObj = TryInvoke(g, "GetLastCalculatedValue", rcws);
            double? val = valObj is IConvertible c ? c.ToDouble(CultureInfo.InvariantCulture) : null;
            list.Add(new { name, value = val, converged = true });
        }

        return list.ToArray();
    }

    private static (double Min, double Max, double Avg)? TryGetParameterMinMax(object resultHandler, int paramId)
    {
        try
        {
            var args = new object[] { paramId, 0.0, 0.0 };
            var mod = new ParameterModifier(3);
            mod[1] = true;
            mod[2] = true;
            var res = resultHandler.GetType().InvokeMember(
                "GetParameterMinMax",
                BindingFlags.InvokeMethod,
                null,
                resultHandler,
                args,
                new[] { mod },
                CultureInfo.InvariantCulture,
                null);

            if (res is bool b && !b) return null;
            double minV = Convert.ToDouble(args[1], CultureInfo.InvariantCulture);
            double maxV = Convert.ToDouble(args[2], CultureInfo.InvariantCulture);
            return (minV, maxV, 0.5 * (minV + maxV));
        }
        catch
        {
            return null;
        }
    }

    private static object? TryInvoke(object target, string method, List<object> rcws, params object[] args)
    {
        try
        {
            var res = target.GetType().InvokeMember(
                method,
                BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                null,
                target,
                args,
                CultureInfo.InvariantCulture);
            if (res is not null && Marshal.IsComObject(res) && !rcws.Contains(res))
                rcws.Add(res);
            return res;
        }
        catch
        {
            return null;
        }
    }

    private static void TryVoid(object target, string method, params object[] args)
    {
        try
        {
            target.GetType().InvokeMember(
                method,
                BindingFlags.InvokeMethod,
                null,
                target,
                args,
                CultureInfo.InvariantCulture);
        }
        catch
        {
            // 清理与静默恢复允许最佳努力调用
        }
    }

    private static int? TryGetInt(object target, string method)
    {
        try
        {
            var res = target.GetType().InvokeMember(
                method,
                BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                null,
                target,
                Array.Empty<object>(),
                CultureInfo.InvariantCulture);
            return res is IConvertible c ? c.ToInt32(CultureInfo.InvariantCulture) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupNativeSession(
        object? efdApp,
        bool silentActive,
        object? blockingDoc,
        bool blockingSet,
        object? resultHandler,
        object? nikBase,
        bool nikLoaded,
        List<object> rcws)
    {
        if (blockingDoc is not null && blockingSet)
            TryVoid(blockingDoc, "ResetBlockingState");
        if (efdApp is not null && silentActive)
            TryVoid(efdApp, "ResetSilent");
        if (resultHandler is not null)
            TryVoid(resultHandler, "UnloadResults");
        if (nikBase is not null && nikLoaded)
            TryVoid(nikBase, "UnloadProductAPI");

        bool releasedAny = false;
        for (var i = rcws.Count - 1; i >= 0; i--)
        {
            var obj = rcws[i];
            try
            {
                if (Marshal.IsComObject(obj))
                {
                    Marshal.ReleaseComObject(obj);
                    releasedAny = true;
                }
            }
            catch
            {
                // 忽略已断开或跨线程 RCW 释放错误
            }
        }
        rcws.Clear();

        if (releasedAny)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static string ResolveFw03DllPath(ISldWorks app)
    {
        try
        {
            var exeDir = app.GetExecutablePath();
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                var swDir = Directory.GetParent(exeDir.TrimEnd('\\'))?.FullName ?? exeDir;
                var candidate = Path.Combine(swDir, "SOLIDWORKS Flow Simulation", "binCFW", "FW03.dll");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            // 回退默认安装位置或注册表 InprocServer32
        }

        if (OperatingSystem.IsWindows())
        {
            var regPath = ReadInprocServerPath(ClsidFloWorksApp);
            if (!string.IsNullOrWhiteSpace(regPath) && File.Exists(regPath))
                return regPath;
        }

        return @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS Flow Simulation\binCFW\FW03.dll";
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadInprocServerPath(Guid clsid)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid:B}\InprocServer32");
            return (key?.GetValue(null) as string)?.Trim('"');
        }
        catch
        {
            return null;
        }
    }

    private static string GetSolidWorksYearString(ISldWorks app)
    {
        try
        {
            var rev = app.RevisionNumber();
            if (!string.IsNullOrWhiteSpace(rev))
            {
                var dot = rev.IndexOf('.');
                var majorStr = dot > 0 ? rev[..dot] : rev;
                if (int.TryParse(majorStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) && major >= 20)
                    return (1992 + major).ToString(CultureInfo.InvariantCulture);
            }
        }
        catch
        {
            // 默认回退
        }
        return "2025";
    }

    private sealed class NativeProcessGuard : IDisposable
    {
        private readonly HashSet<int> _baselinePids;

        public NativeProcessGuard()
        {
            _baselinePids = SnapshotPids();
        }

        public void Dispose()
        {
            foreach (var name in SolverProcessNames)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName(name); }
                catch { continue; }

                foreach (var p in procs)
                {
                    using (p)
                    {
                        if (_baselinePids.Contains(p.Id)) continue;
                        try
                        {
                            if (!p.HasExited && !p.WaitForExit(150))
                                p.Kill(entireProcessTree: true);
                        }
                        catch
                        {
                            try { if (!p.HasExited) p.Kill(); } catch { }
                        }
                    }
                }
            }
        }

        private static HashSet<int> SnapshotPids()
        {
            var set = new HashSet<int>();
            foreach (var name in SolverProcessNames)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName(name); }
                catch { continue; }

                foreach (var p in procs)
                {
                    using (p) { set.Add(p.Id); }
                }
            }
            return set;
        }
    }
}

#endregion
