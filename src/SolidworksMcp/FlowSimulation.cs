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
    private readonly Dictionary<(string Document, string Configuration), FlowDocProjects> _flowDocs = new();

    private void ForgetFlowDocument(string document)
    {
        foreach (var key in _flowDocs.Keys.Where(k => k.Document == document).ToArray())
            _flowDocs.Remove(key);
    }

    private FlowDocProjects FlowStore(IModelDoc2 doc)
    {
        var key = (Ref(doc), doc.ConfigurationManager.ActiveConfiguration.Name);
        if (!_flowDocs.TryGetValue(key, out var store))
            _flowDocs[key] = store = new FlowDocProjects();
        return store;
    }

    private static void RequireLocalFlow(bool requireAddIn)
    {
        if (requireAddIn)
            throw new NotSupportedException("Flow Simulation 未支持会话边界/物性/网格的原生写入与读回。请用内置估算，或显式选择已配置的原生工程。");
    }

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
        bool requireAddIn = false,
        System.Text.Json.JsonElement? nativeParameters = null)
    {
        var operation = action?.Trim().ToLowerInvariant();
        if (operation is "native_read" or "native_sync")
        {
            Need(requireAddIn && !string.IsNullOrWhiteSpace(document) && document != "session",
                "原生参数操作需要 requireAddIn=true 和明确的文档句柄。");
            Need((operation == "native_sync") == nativeParameters.HasValue, "仅 native_sync 必须提供 nativeParameters。");
            var nativeDoc = Document(document!);
            Need(nativeDoc.GetType() is (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY,
                "Flow Simulation 仅支持零件（part）和装配体（assembly）文档，不支持工程图（drawing）。");
            return FlowNativeComBridge.Parameters(App, nativeDoc, projectName, nativeParameters, LoadOptionalAddIn);
        }
        Need(!nativeParameters.HasValue, "nativeParameters 只能用于 native_sync。");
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
        if (act is not ("status" or "list")) RequireLocalFlow(requireAddIn);
        var store = FlowStore(doc);

        switch (act)
        {
            case "status":
            case "list":
            {
                var nativeProbe = requireAddIn
                    ? FlowNativeComBridge.ProbeAvailability(App, doc, App.GetProcessID(), allowLoadAddIn: true, probeLauncher: true, loadAddIn: LoadOptionalAddIn)
                    : FlowNativeProbeResult.Local;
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

                return new
                {
                    activated = target.Name,
                    project = target.ToSummary(isActive: true),
                    nativeFlow = FlowNativeProbeResult.Local.ToSummary(),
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
                        project = existing;
                    }
                    else
                    {
                        project = new FlowProjectState(name, validated);
                        store.Projects[name] = project;
                    }
                    store.ActiveProjectName = project.Name;
                }

                var fluidRef = FlowMediaCatalog.EvaluateFluid(
                    project.Settings.Fluid,
                    project.Settings.ReferencePressurePa,
                    project.Settings.ReferenceTemperatureK);

                return new
                {
                    action = act,
                    project = project.ToSummary(isActive: true),
                    fluidReferenceProperties = fluidRef.ToSummary(),
                    nativeFlow = FlowNativeProbeResult.Local.ToSummary(),
                    engine = FlowHydraulicThermalSolver.EngineId,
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
        RequireLocalFlow(requireAddIn);
        var store = FlowStore(doc);

        FlowProjectState project;
        if (act == "list")
        {
            project = store.GetActiveOrNull(projectName)
                ?? throw new InvalidOperationException($"当前文档尚无 Flow 项目；请先调用 sw_flow(action='create')。已有项目：{FormatProjectList(store)}");
            var nativeProbe = FlowNativeProbeResult.Local;
            return new
            {
                project = project.Name,
                boundaryConditions = project.BoundaryConditions.Select(b => b.ToSummary()).ToArray(),
                goals = project.Goals.Select(g => g.ToSummary()).ToArray(),
                mesh = project.Mesh.ToSummary(),
                nativeFlow = nativeProbe.ToSummary(),
            };
        }

        var isNew = string.IsNullOrWhiteSpace(projectName) && store.Projects.IsEmpty;
        if (isNew)
        {
            var autoName = store.AllocateDefaultName();
            project = new FlowProjectState(autoName, FlowProjectSettings.CreateDefault());
        }
        else
        {
            project = store.ResolveRequired(projectName);
        }

        void Commit()
        {
            if (isNew) store.Projects[project.Name] = project;
            store.ActiveProjectName = project.Name;
        }
        var resolvedFaces = ResolveFlowFaces(faceIds, Ref(doc));

        switch (act)
        {
            case "add_bc":
            {
                var bcKind = FlowParseHelper.ParseBoundaryConditionKind(itemType);
                var bc = BuildValidatedBoundaryCondition(
                    bcKind, name, resolvedFaces, value, temperatureK,
                    heatTransferCoeffWPerM2K, externalTemperatureK, project);

                project.BoundaryConditions.Add(bc);

                Commit();
                return new
                {
                    project = project.Name,
                    addedBoundaryCondition = bc.ToSummary(),
                    boundaryConditionCount = project.BoundaryConditions.Count,
                    nativeFlow = FlowNativeProbeResult.Local.ToSummary(),
                };
            }

            case "clear_bc":
            {
                var removed = project.BoundaryConditions.Count;
                project.BoundaryConditions.Clear();
                Commit();
                return new { project = project.Name, clearedBoundaryConditions = removed };
            }

            case "add_goal":
            {
                var scope = FlowParseHelper.ParseGoalScope(itemType);
                var param = FlowParseHelper.ParseGoalParameter(goalParameter);
                var calc = FlowParseHelper.ParseGoalCalcType(goalCalcType);
                var goalName = string.IsNullOrWhiteSpace(name)
                    ? $"{scope.ToDisplayPrefix()} {param.ToDisplayName()} {project.Goals.Count + 1}"
                    : name.Trim();

                if (scope == FlowGoalScope.Surface && resolvedFaces.Count == 0)
                    throw new ArgumentException("表面目标须指定面。");
                if (param == FlowGoalParam.PressureDrop && (scope != FlowGoalScope.Global || calc == FlowGoalCalc.Integral))
                    throw new ArgumentException("压差仅支持全局非积分目标。");
                var goal = new FlowGoalSpec(goalName, scope, param, calc, resolvedFaces);
                project.Goals.Add(goal);

                Commit();
                return new
                {
                    project = project.Name,
                    addedGoal = goal.ToSummary(),
                    goalCount = project.Goals.Count,
                    nativeFlow = FlowNativeProbeResult.Local.ToSummary(),
                };
            }

            case "clear_goals":
            {
                var removed = project.Goals.Count;
                project.Goals.Clear();
                Commit();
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

                Commit();
                return new
                {
                    project = project.Name,
                    mesh = project.Mesh.ToSummary(),
                    nativeFlow = FlowNativeProbeResult.Local.ToSummary(),
                };
            }

            case "clear":
            {
                var removedBc = project.BoundaryConditions.Count;
                var removedGoals = project.Goals.Count;
                project.BoundaryConditions.Clear();
                project.Goals.Clear();
                project.Mesh = FlowMeshSpec.Default;
                Commit();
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
        bool requireAddIn = false,
        bool nativeExistingProject = false)
    {
        if (characteristicLengthM.HasValue)
            FlowValidation.RequirePositive(characteristicLengthM.Value, nameof(characteristicLengthM));
        if (hydraulicDiameterM.HasValue)
            FlowValidation.RequirePositive(hydraulicDiameterM.Value, nameof(hydraulicDiameterM));

        var doc = ResolveFlowDocument(document);
        if (nativeExistingProject)
        {
            if (!requireAddIn || string.IsNullOrWhiteSpace(projectName) || characteristicLengthM.HasValue ||
                hydraulicDiameterM.HasValue || includeGoalHistory)
                throw new ArgumentException("原生已有工程要求 requireAddIn=true、明确的 projectName，不支持估算尺寸覆盖或迭代历史。");
            if (FlowStore(doc).Projects.ContainsKey(projectName.Trim()))
                throw new InvalidOperationException("同名会话估算工程存在，拒绝混用其输入与原生工程。");
            return FlowNativeComBridge.RunExisting(App, doc, projectName.Trim(), rebuildMesh, recalculate, LoadOptionalAddIn);
        }
        RequireLocalFlow(requireAddIn);
        var store = FlowStore(doc);

        FlowProjectState project;
        var isNew = string.IsNullOrWhiteSpace(projectName) && store.Projects.IsEmpty;
        if (isNew)
        {
            var autoName = store.AllocateDefaultName();
            project = new FlowProjectState(autoName, FlowProjectSettings.CreateDefault());
        }
        else
        {
            project = store.ResolveRequired(projectName);
        }

        // A rebuild can invalidate face snapshots even when the document path is unchanged.
        // Refresh geometry every time instead of returning results from a stale document revision.
        foreach (var face in project.BoundaryConditions.SelectMany(b => b.Faces)
            .Concat(project.Goals.SelectMany(g => g.Faces)))
        {
            var current = ResolveFlowFaces([face.FaceId], Ref(doc)).Single();
            if (current.AreaM2 != face.AreaM2 || !current.CentroidM.SequenceEqual(face.CentroidM)
                || !current.Normal.SequenceEqual(face.Normal) || current.SurfaceKind != face.SurfaceKind)
                throw new InvalidOperationException("Flow 边界面已变化，请重新选择并配置边界和目标。");
        }
        var geometry = FlowGeometryInspector.Measure(App, doc, project, characteristicLengthM, hydraulicDiameterM);
        var result = FlowHydraulicThermalSolver.Solve(
            doc.GetTitle(), project, geometry, FlowNativeProbeResult.Local, rebuildMesh, includeGoalHistory);
        if (isNew) store.Projects[project.Name] = project;
        store.ActiveProjectName = project.Name;
        return result;
    }

    private IModelDoc2 ResolveFlowDocument(string? document)
    {
        var doc = string.IsNullOrWhiteSpace(document)
            ? (App.ActiveDoc as IModelDoc2 ?? throw new InvalidOperationException("当前无活动 SOLIDWORKS 文档；请先打开文档或传入 document 句柄。"))
            : Document(document.Trim(), active: true);
        Need(doc.GetType() is (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY,
            "Flow Simulation 仅支持零件（part）和装配体（assembly）文档，不支持工程图（drawing）。");
        return doc;
    }

    private static string FormatProjectList(FlowDocProjects store)
        => store.Projects.Count == 0 ? "（无）" : string.Join(", ", store.Projects.Keys);

    private List<FlowFaceSnapshot> ResolveFlowFaces(string[]? faceIds, string document)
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
            if (owners[id] != document) throw new ArgumentException("边界面不属于当前文档。");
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

}

#region B-Rep Hydraulic & Thermal Geometry Inspector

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
        if (docTypeInt == (int)swDocumentTypes_e.swDocDRAWING)
            throw new ArgumentException("Flow Simulation 仅支持零件和装配体文档，不支持工程图（swDocDRAWING）。");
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
        var ends = FlowEnds.Resolve(project);
        var inletBcs = ends.Inlet;
        var outletBcs = ends.Outlet;

        var inletFaces = inletBcs.SelectMany(b => b.Faces).ToList();
        var outletFaces = outletBcs.SelectMany(b => b.Faces).ToList();
        string directionSource = Math.Abs(project.Settings.VelocityX) + Math.Abs(project.Settings.VelocityY) +
            Math.Abs(project.Settings.VelocityZ) > 1e-9 ? "specified_velocity" : "unsigned_geometry";
        double[]? displacement = null;
        if (inletFaces.Count > 0 && outletFaces.Count > 0)
        {
            var start = WeightedCentroid(inletFaces);
            var end = WeightedCentroid(outletFaces);
            double[] delta = [end[0]-start[0], end[1]-start[1], end[2]-start[2]];
            double norm = Math.Sqrt(delta.Sum(x => x*x));
            if (norm > 1e-9)
            {
                flowDir = delta.Select(x => x/norm).ToArray();
                directionSource = "boundary_centroids";
                displacement = delta;
            }
        }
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
            sourceNote, directionSource, displacement);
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

#region Isolated Late-Bound Native Flow Simulation COM Bridge

internal static partial class FlowNativeComBridge
{
    private static readonly Guid FallbackFloWorks2026Clsid = new("85914DF7-BA25-4A2A-808A-769E28ADDA94");
    private static readonly Guid ClsidBaseApiObject = new("B6A3B81B-D40F-42DD-9FD6-6BC7646C5171");
    private static readonly Guid ClsidEfdLauncher = new("9923BDFE-A2DC-4F79-8EA3-E6B796CDCFDA");
    private const string ProgIdFloWorksApp = "FloWorks.App";
    private const string ProgIdNikBaseApi = "NIKCommonApi2.BaseApiObject";

    private static Guid ResolveFloWorksClsid()
    {
        if (OperatingSystem.IsWindows())
        {
            var registered = SwCompatibility.RegisteredClass(ProgIdFloWorksApp);
            if (!string.IsNullOrWhiteSpace(registered) && Guid.TryParse(registered, out var parsed))
                return parsed;
        }
        return FallbackFloWorks2026Clsid;
    }

    // fwFPAR_* 常量（来自 FWVisualizationParametersMarkers2.htm）
    private const int FwParamPressure = 0;
    private const int FwParamTemperature = 3;
    private const int FwParamVelocity = 5;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static FlowNativeProbeResult ProbeAvailability(
        ISldWorks app, IModelDoc2 doc, int swPid, bool allowLoadAddIn, bool probeLauncher,
        Func<string, string, int>? loadAddIn = null)
    {
        var rcws = new List<object>();
        object? efdApp = null;
        object? nikBase = null;
        bool nikLoaded = false;

        try
        {
            var fwDll = ResolveFw03DllPath(app);
            var addIn = TryAcquireFlowAddIn(app, swPid, fwDll, allowLoadAddIn, loadAddIn);
            if (addIn.AddIn is not null)
            {
                efdApp = TryInvoke(addIn.AddIn, "GetNGPInterface", rcws);
                if (efdApp is not null)
                {
                    TryVoid(efdApp, "SetSilent");
                    var efdDoc = TryInvoke(efdApp, "GetActiveDocument", rcws);
                    if (efdDoc is not null)
                    {
                        var projCount = TryGetInt(efdDoc, "GetProjectsCount") ?? 0;
                        return new FlowNativeProbeResult(
                            true, true, true, false,
                            SwCompatibility.Profile.Year.ToString(CultureInfo.InvariantCulture),
                            $"Flow Simulation (FloWorks Add-In) 已就绪，当前文档工程数：{projCount}。");
                    }
                }
            }

            string? nikErr = null;
            bool skipAttach = addIn.AddIn is null && addIn.LoadRejected && !addIn.LoadSucceeded;
            if (!skipAttach)
            {
                int attachAttempts = addIn.FreshlyLoaded
                    ? FreshlyLoadedAttachAttempts
                    : (addIn.AddIn is not null || addIn.LoadSucceeded ? ExistingAddInAttachAttempts : 1);
                if (TryAttachNikBaseApi(swPid, rcws, attachAttempts, AttachRetryDelayMs, out nikBase, out nikLoaded, out _, out nikErr))
                {
                    return new FlowNativeProbeResult(
                        true, addIn.AddIn is not null, true, false,
                        SwCompatibility.Profile.Year.ToString(CultureInfo.InvariantCulture),
                        "Flow Simulation (NIKCommonApi2.BaseApiObject) 已成功附加到当前运行中的 SOLIDWORKS 会话。");
                }
            }

            string? automationNote = !skipAttach && IsComAutomationCommandLine(TryGetProcessCommandLine(swPid))
                ? BuildAutomationModeDiagnostic(swPid)
                : null;
            string? launcherNote = null;
            if (probeLauncher && !skipAttach)
                launcherNote = ProbeEfdLauncherStatus(rcws);

            var reason = CombineDiagnostics(
                addIn.Error,
                automationNote,
                nikErr,
                launcherNote,
                File.Exists(fwDll) ? $"已检测到组件 {fwDll}" : $"未检测到 {fwDll}");

            return new FlowNativeProbeResult(
                false, addIn.AddIn is not null, false, addIn.LoadRejected,
                SwCompatibility.Profile.Year.ToString(CultureInfo.InvariantCulture),
                $"Flow Simulation / FloWorks 原生加件当前不可用（{reason}）；可将 requireAddIn=false 回退至内置高精度水力-热工联立引擎 ({FlowHydraulicThermalSolver.EngineId})。");
        }
        finally
        {
            CleanupNativeSession(efdApp, silentActive: efdApp is not null, null, false, nikBase, nikLoaded, rcws);
        }
    }

    // Only an explicitly requested, already configured study is eligible for native execution.
    public static object RunExisting(ISldWorks app, IModelDoc2 doc, string name, bool mesh, bool recalculate,
        Func<string, string, int>? loadAddIn = null)
    {
        var path = doc.GetPathName();
        if (string.IsNullOrWhiteSpace(path) || doc.GetSaveFlag())
            throw new InvalidOperationException("原生 Flow 工程需要已保存且没有待保存修改的文档。");
        int pid = app.GetProcessID();
        var rcws = new List<object>();
        object? nik = null, handler = null;
        bool loaded = false;
        try
        {
            if (!TryEnsureAndAttachNikBaseApi(app, pid, rcws, out nik, out loaded, out var ia, out var error, loadAddIn) || ia == null)
                throw new InvalidOperationException($"Flow Simulation 附加失败：{error}");
            var md = TryInvoke(ia, "ActiveDocument", rcws);
            var configuration = md == null ? null : TryInvoke(md, "ActiveConfiguration", rcws);
            var project = md == null ? null : TryInvoke(md, "GetActiveProject", rcws);
            if (!Equals(TryInvoke(ia, "ProcessID", rcws), pid) ||
                md == null || project == null || configuration == null ||
                TryInvoke(md, "GetPathName", rcws) is not string activePath ||
                !string.Equals(Path.GetFullPath(activePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                !Equals(TryInvoke(configuration, "Name", rcws), doc.ConfigurationManager.ActiveConfiguration.Name) ||
                !Equals(TryInvoke(project, "Name", rcws), name) ||
                !SwWorker.Same(app.ActiveDoc, doc))
                throw new InvalidOperationException("Flow 活动文档、配置或项目名称不匹配，未启动求解。");
            var uuid = TryInvoke(project, "UUID", rcws) as string;
            object? solveResult;
            try
            {
                solveResult = InvokeCom(project, "Solve2", rcws, mesh, recalculate, true, false);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Flow Solve2 调用失败：{ex.Message}", ex);
            }
            if (solveResult is not true)
            {
                var reason = TryInvoke(project, "GetLastRebuildError", rcws) as string;
                throw new InvalidOperationException("Flow Solve2 未确认成功，未读取历史结果或回退。" + reason);
            }

            object? reader;
            try
            {
                reader = InvokeCom(project, "CreateResultHandler", rcws);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Flow CreateResultHandler 调用失败：{ex.Message}", ex);
            }

            handler = LoadResultHandler(
                reader,
                target => target.GetType().InvokeMember(
                    "LoadLastResults",
                    BindingFlags.InvokeMethod,
                    null,
                    target,
                    Array.Empty<object>(),
                    CultureInfo.InvariantCulture),
                Marshal.IsComObject,
                obj => TrackRcw(rcws, obj));

            var goals = ReadNativeGoals(handler, rcws);
            var pressure = TryGetParameterMinMax(handler, FwParamPressure);
            var temperature = TryGetParameterMinMax(handler, FwParamTemperature);
            var velocity = TryGetParameterMinMax(handler, FwParamVelocity);
            if (goals.Length == 0 && pressure == null && temperature == null && velocity == null)
                throw new InvalidOperationException("Flow 未提供可核验的结果字段。");
            return new
            {
                engine = "solidworks_flow_simulation", resultKind = "existing_native_project",
                project = name, uuid, documentPath = path, converged = (bool?)null, goals,
                flow = new
                {
                    pressureDropPa = (double?)null, meanVelocityMS = (double?)null,
                    minStaticPressurePa = pressure?.Min, maxStaticPressurePa = pressure?.Max,
                    minVelocityMS = velocity?.Min, maxVelocityMS = velocity?.Max
                },
                thermal = new { minTemperatureK = temperature?.Min, maxTemperatureK = temperature?.Max, avgTemperatureK = (double?)null },
                note = "仅使用已有原生工程设置。全场极值无法确定截面压降、均值或收敛性。"
            };
        }
        finally { CleanupNativeSession(null, false, null, false, nik, loaded, rcws); }
    }

    private static FlowAddInAcquireResult TryAcquireFlowAddIn(
        ISldWorks app, int swPid, string fwDllPath, bool allowLoad,
        Func<string, string, int>? loadAddIn = null)
    {
        Guid floWorksClsid = ResolveFloWorksClsid();
        string clsidUpper = floWorksClsid.ToString("B").ToUpperInvariant();
        object? obj = null;
        try { obj = app.GetAddInObject(clsidUpper); } catch { }
        if (obj is null)
        {
            try { obj = app.GetAddInObject(ProgIdFloWorksApp); } catch { }
        }

        // 共享插件对象由 SOLIDWORKS 宿主管理，绝不加入私有 rcws 释放。
        if (obj is not null)
        {
            return new FlowAddInAcquireResult(obj, FreshlyLoaded: false, LoadRejected: false, LoadSucceeded: true, Error: null);
        }

        if (!allowLoad)
            return new FlowAddInAcquireResult(null, FreshlyLoaded: false, LoadRejected: false, LoadSucceeded: false,
                Error: "FloWorks / Flow Simulation 插件未在当前 SOLIDWORKS 会话中加载");

        int targetPid = swPid;
        if (targetPid <= 0)
        {
            try { targetPid = app.GetProcessID(); } catch { targetPid = 0; }
        }
        if (EvaluateAutomationLoadGuard(targetPid, TryGetProcessCommandLine(targetPid)) is { } blocked)
            return blocked;

        if (!File.Exists(fwDllPath))
            return new FlowAddInAcquireResult(null, FreshlyLoaded: false, LoadRejected: true, LoadSucceeded: false,
                Error: $"未找到 Flow Simulation 插件文件 '{fwDllPath}'");

        try
        {
            // 非用户交互状态下加载，返回值 0=成功，2=已加载，其余为失败/未授权
            int rc = loadAddIn != null
                ? loadAddIn(clsidUpper, fwDllPath)
                : SwWorker.LoadForSession(app, clsidUpper, fwDllPath);
            if (rc != 0 && rc != 2)
                return new FlowAddInAcquireResult(null, FreshlyLoaded: false, LoadRejected: true, LoadSucceeded: false,
                    Error: $"app.LoadAddIn('{fwDllPath}') 返回错误码 {rc}（可能缺少 Flow Simulation 许可证）");

            bool freshlyLoaded = rc == 0;
            try { obj = app.GetAddInObject(clsidUpper); } catch { }
            if (obj is null)
            {
                try { obj = app.GetAddInObject(ProgIdFloWorksApp); } catch { }
            }
            if (obj is not null)
            {
                return new FlowAddInAcquireResult(obj, FreshlyLoaded: freshlyLoaded, LoadRejected: false, LoadSucceeded: true, Error: null);
            }

            return new FlowAddInAcquireResult(null, FreshlyLoaded: freshlyLoaded, LoadRejected: true, LoadSucceeded: true,
                Error: "LoadAddIn 后 GetAddInObject(FloWorks.App) 仍返回 null");
        }
        catch (Exception ex)
        {
            return new FlowAddInAcquireResult(null, FreshlyLoaded: false, LoadRejected: true, LoadSucceeded: false,
                Error: $"加载 Flow Simulation 插件异常：{ex.Message}");
        }
    }

    private static bool TryEnsureAndAttachNikBaseApi(
        ISldWorks app,
        int swPid,
        List<object> rcws,
        out object? nikBase,
        out bool loaded,
        out object? interactiveApp,
        out string? error,
        Func<string, string, int>? loadAddIn = null)
    {
        object? localNik = null;
        bool localLoaded = false;
        var fwDll = ResolveFw03DllPath(app);
        var result = AcquireAndAttachWithRetry(
            () => TryAcquireFlowAddIn(app, swPid, fwDll, allowLoad: true, loadAddIn),
            () => TryInitNikBaseApi(rcws, out localNik, out localLoaded),
            () => TryAttachRunningObjectOnce(localNik!, swPid, rcws));

        nikBase = localNik;
        loaded = localLoaded;
        interactiveApp = result.InteractiveApp;
        error = result.Error;
        if (!result.Success && result.AttachAttempts > 0 && IsComAutomationCommandLine(TryGetProcessCommandLine(swPid)))
            error = CombineDiagnostics(BuildAutomationModeDiagnostic(swPid), error);
        return result.Success;
    }

    private static bool TryAttachNikBaseApi(
        int swPid,
        List<object> rcws,
        int maxAttachAttempts,
        int retryDelayMs,
        out object? nikBase,
        out bool loaded,
        out object? interactiveApp,
        out string? error)
    {
        object? localNik = null;
        bool localLoaded = false;
        var result = AcquireAndAttachWithRetry(
            () => new FlowAddInAcquireResult(null, FreshlyLoaded: false, LoadRejected: false, LoadSucceeded: true, Error: null),
            () => TryInitNikBaseApi(rcws, out localNik, out localLoaded),
            () => TryAttachRunningObjectOnce(localNik!, swPid, rcws),
            freshlyLoadedMaxAttempts: maxAttachAttempts,
            existingAddInMaxAttempts: maxAttachAttempts,
            retryDelayMs: retryDelayMs);

        nikBase = localNik;
        loaded = localLoaded;
        interactiveApp = result.InteractiveApp;
        error = result.Error;
        return result.Success;
    }

    private static (bool Ready, string? Error) TryInitNikBaseApi(
        List<object> rcws,
        out object? nikBase,
        out bool loaded)
    {
        nikBase = null;
        loaded = false;
        try
        {
            var comType = Type.GetTypeFromProgID(ProgIdNikBaseApi) ?? Type.GetTypeFromCLSID(ClsidBaseApiObject);
            if (comType is null)
                return (false, "未注册 NIKCommonApi2.BaseApiObject COM 组件");

            nikBase = Activator.CreateInstance(comType);
            if (nikBase is null)
                return (false, "无法实例化 NIKCommonApi2.BaseApiObject");

            TrackRcw(rcws, nikBase);

            var year = SwCompatibility.Profile.Year.ToString(CultureInfo.InvariantCulture);
            var apiLoadedObj = InvokeCom(nikBase, "LoadProductAPI2", rcws, "Flow Simulation", year);
            loaded = apiLoadedObj is true;
            if (!loaded)
                return (false, $"NIKCommonApi2.LoadProductAPI2('Flow Simulation', '{year}') 返回 {apiLoadedObj ?? "false"}");

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"NIKCommonApi2 调用失败：{ex.Message}");
        }
    }

    private static FlowAttachAttemptResult TryAttachRunningObjectOnce(object nikBase, int swPid, List<object> rcws)
    {
        if (swPid <= 0)
            return new FlowAttachAttemptResult(false, Fatal: true, null, $"无效的 SOLIDWORKS 进程号 {swPid}");

        try
        {
            var interactiveApp = InvokeCom(nikBase, "Attach2RunningObject2", rcws, swPid);
            if (interactiveApp is not null)
                return new FlowAttachAttemptResult(true, Fatal: false, interactiveApp, null);

            return new FlowAttachAttemptResult(false, Fatal: false, null,
                "NIKCommonApi2.Attach2RunningObject 未能附加到正在运行的 Flow Simulation 会话");
        }
        catch (Exception ex)
        {
            return new FlowAttachAttemptResult(false, Fatal: false, null,
                $"NIKCommonApi2.Attach2RunningObject2({swPid}) 异常：{ex.Message}");
        }
    }

    private static string? ProbeEfdLauncherStatus(List<object> rcws)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var clsidKey = Registry.ClassesRoot.OpenSubKey($@"CLSID\{ClsidEfdLauncher:B}");
                if (clsidKey is null) return null;
            }
            var launcherType = Type.GetTypeFromCLSID(ClsidEfdLauncher);
            if (launcherType is null) return null;
            var launcher = Activator.CreateInstance(launcherType);
            if (launcher is null) return "EFDLauncher 实例化失败";
            TrackRcw(rcws, launcher);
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
        goalsEnum ??= TryInvoke(resultHandler, "GetGoalsCalculationResults", rcws);
        if (goalsEnum is null) return list.ToArray();

        TryVoid(goalsEnum, "Reset");
        for (int i = 0; i < 4096; i++)
        {
            var g = TryInvoke(goalsEnum, "Next", rcws);
            if (g is null) break;

            var name = TryInvoke(g, "GetGoalName", rcws) as string ?? "Goal";
            var valObj = TryInvoke(g, "GetLastCalculatedValue", rcws);
            double? val = TryToFiniteDouble(valObj);
            list.Add(new { name, value = val, converged = (bool?)null });
        }

        return list.ToArray();
    }

    private static (double Min, double Max)? TryGetParameterMinMax(object resultHandler, int paramId)
    {
        if (TryInvokeOutMinMax(resultHandler, "GetParameterMinMax", paramId, double.NaN) is { } direct)
            return direct;
        if (TryInvokeOutMinMax(resultHandler, "GetParameterMinMax3", paramId, null) is { } variant)
            return variant;

        var minVal = TryToFiniteDouble(TryInvokeScalar(resultHandler, "GetParameterMin", paramId));
        var maxVal = TryToFiniteDouble(TryInvokeScalar(resultHandler, "GetParameterMax", paramId));
        return minVal.HasValue && maxVal.HasValue && minVal.Value <= maxVal.Value
            ? (minVal.Value, maxVal.Value)
            : null;
    }

    private static (double Min, double Max)? TryInvokeOutMinMax(
        object resultHandler, string method, int paramId, object? initialValue)
    {
        try
        {
            var args = new object?[] { paramId, initialValue, initialValue };
            var mod = new ParameterModifier(3);
            mod[1] = true;
            mod[2] = true;
            var res = resultHandler.GetType().InvokeMember(
                method,
                BindingFlags.InvokeMethod,
                null,
                resultHandler,
                args,
                new[] { mod },
                CultureInfo.InvariantCulture,
                null);

            if (res is bool b && !b) return null;
            var minV = TryToFiniteDouble(args[1]);
            var maxV = TryToFiniteDouble(args[2]);
            return minV.HasValue && maxV.HasValue && minV.Value <= maxV.Value ? (minV.Value, maxV.Value) : null;
        }
        catch
        {
            return null;
        }
    }

    private static object? TryInvokeScalar(object target, string method, params object[] args)
    {
        try
        {
            return target.GetType().InvokeMember(
                method,
                BindingFlags.InvokeMethod | BindingFlags.GetProperty,
                null,
                target,
                args,
                CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    // 保留每次私有 COM 对象获取记录（不去重），确保逆序释放能将 RCW 引用计数归零。
    private static void TrackRcw(List<object> rcws, object? obj)
    {
        if (obj is null || !Marshal.IsComObject(obj))
            return;
        rcws.Add(obj);
    }

    private static object? InvokeComRaw(object target, string method, params object[] args) =>
        target.GetType().InvokeMember(
            method,
            BindingFlags.InvokeMethod | BindingFlags.GetProperty,
            null,
            target,
            args,
            CultureInfo.InvariantCulture);

    private static object? InvokeCom(object target, string method, List<object> rcws, params object[] args)
    {
        try
        {
            var res = InvokeComRaw(target, method, args);
            TrackRcw(rcws, res);
            return res;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    private static object? TryInvoke(object target, string method, List<object> rcws, params object[] args)
    {
        try
        {
            var res = InvokeComRaw(target, method, args);
            TrackRcw(rcws, res);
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
        object? nikBase,
        bool nikLoaded,
        List<object> rcws)
    {
        if (blockingDoc is not null && blockingSet)
            TryVoid(blockingDoc, "ResetBlockingState");
        if (efdApp is not null && silentActive)
            TryVoid(efdApp, "ResetSilent");

        bool releasedAny = false;
        int nikTrackCount = 0;
        for (var i = rcws.Count - 1; i >= 0; i--)
        {
            var obj = rcws[i];
            if (nikBase is not null && ReferenceEquals(obj, nikBase))
            {
                nikTrackCount++;
                continue;
            }
            try
            {
                if (Marshal.IsComObject(obj))
                {
                    Marshal.ReleaseComObject(obj);
                    releasedAny = true;
                }
            }
            catch (InvalidComObjectException)
            {
                // 已被前序 ReleaseComObject 归零，安全跳过
            }
            catch
            {
                // 忽略已断开或跨线程 RCW 释放错误
            }
        }

        if (nikBase is not null && nikLoaded)
            TryVoid(nikBase, "UnloadProductAPI");

        if (nikBase is not null)
        {
            int releases = Math.Max(1, nikTrackCount);
            for (int i = 0; i < releases; i++)
            {
                try
                {
                    if (Marshal.IsComObject(nikBase))
                    {
                        Marshal.ReleaseComObject(nikBase);
                        releasedAny = true;
                    }
                }
                catch (InvalidComObjectException)
                {
                    break;
                }
                catch
                {
                    break;
                }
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
                var candidate = Path.GetFullPath(Path.Combine(swDir, "SOLIDWORKS Flow Simulation", "binCFW", "FW03.dll"));
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            // 回退默认安装位置或注册表 InprocServer32
        }

        if (OperatingSystem.IsWindows())
        {
            var regPath = ReadInprocServerPath(ResolveFloWorksClsid());
            if (!string.IsNullOrWhiteSpace(regPath) && File.Exists(regPath))
                return Path.GetFullPath(regPath);
        }

        return Path.GetFullPath(Path.Combine(SwCompatibility.InstallDir, "..", "SOLIDWORKS Flow Simulation", "binCFW", "FW03.dll"));
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadInprocServerPath(Guid clsid)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid:B}\InprocServer32");
            var raw = (key?.GetValue(null) as string)?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Path.GetFullPath(System.Environment.ExpandEnvironmentVariables(raw));
        }
        catch
        {
            return null;
        }
    }

}

#endregion
