using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal sealed record FatigueSnPoint(double Cycles, double AlternatingStressMpa);

    internal sealed record FatigueConfigRecord(
        string[] AssociatedStudies,
        string SnSource,
        double StressRatio,
        FatigueSnPoint[]? CustomPoints);

    internal sealed record PressureVesselComboItem(string StudyName, double Factor);

    internal sealed record PressureVesselConfigRecord(
        string CombinationType,
        int CombinationCode,
        PressureVesselComboItem[] Items,
        double[]? SclPoint1Mm,
        double[]? SclPoint2Mm,
        int SclIntermediatePoints);

    internal sealed record TopologyConfigRecord(
        string Goal,
        double? ReduceMassPercentage,
        double? TargetMassKg,
        double? MaxStressMpa,
        double? MaxDisplacementMm,
        double? MinFactorOfSafety,
        string[] PreservedControlNames,
        string? DemoldControlName,
        string? SymmetryControlName,
        string? ThicknessControlName);

    internal sealed record OptimizationVariableSpec(
        string Name,
        string FullName,
        string LocalName,
        string Unit,
        double InitialValue,
        double MinValue,
        double MaxValue,
        int Samples,
        double[]? DiscreteValues);

    internal sealed record OptimizationConstraintSpec(
        string Metric,
        string Comparator,
        double Limit,
        string? StressComponent,
        string? DisplacementComponent,
        string? FosCriterion);

    internal sealed record OptimizationIterationRecord(
        int Iteration,
        Dictionary<string, double> Variables,
        bool RebuildOk,
        bool SolveOk,
        string? Error,
        double? MassKg,
        double? VolumeMm3,
        double? MaxStressMpa,
        double? MaxDisplacementMm,
        double? MinFactorOfSafety,
        double? FirstFrequencyHz,
        double? MinBucklingFactor,
        double? MaxTemperatureCelsius,
        double? ObjectiveValue,
        bool Feasible,
        Dictionary<string, double> ConstraintValues);

    internal sealed class OptimizationStudyRecord
    {
        public required string StudyName { get; init; }
        public required string BaseStudyName { get; init; }
        public required string ObjectiveMetric { get; init; }
        public required string ObjectiveGoal { get; init; }
        public double? ObjectiveTarget { get; init; }
        public bool ApplyOptimal { get; set; } = true;
        public double? ElementSizeMm { get; set; }
        public double? ToleranceMm { get; set; }
        public string Quality { get; set; } = "high";
        public required List<OptimizationVariableSpec> Variables { get; init; }
        public required List<OptimizationConstraintSpec> Constraints { get; init; }
        public List<OptimizationIterationRecord> Iterations { get; set; } = new();
        public OptimizationIterationRecord? OptimalIteration { get; set; }
        public OptimizationIterationRecord? InitialIteration { get; set; }
        public bool Executed { get; set; }
        public bool FinalPlacementVerified { get; set; }
        public string? FinalPlacementError { get; set; }
    }

    readonly Dictionary<(string DocId, string StudyName), FatigueConfigRecord> fatigueConfigs = new();
    readonly Dictionary<(string DocId, string StudyName), PressureVesselConfigRecord> pressureVesselConfigs = new();
    readonly Dictionary<(string DocId, string StudyName), TopologyConfigRecord> topologyConfigs = new();
    readonly Dictionary<(string DocId, string StudyName), OptimizationStudyRecord> optimizationRecords = new();

    void ForgetSimulationStudy(string documentId, string studyName)
    {
        foreach (var key in fatigueConfigs.Keys
            .Where(k => k.DocId == documentId && string.Equals(k.StudyName, studyName, StringComparison.OrdinalIgnoreCase))
            .ToArray())
            fatigueConfigs.Remove(key);
        foreach (var key in pressureVesselConfigs.Keys
            .Where(k => k.DocId == documentId && string.Equals(k.StudyName, studyName, StringComparison.OrdinalIgnoreCase))
            .ToArray())
            pressureVesselConfigs.Remove(key);
        foreach (var key in topologyConfigs.Keys
            .Where(k => k.DocId == documentId && string.Equals(k.StudyName, studyName, StringComparison.OrdinalIgnoreCase))
            .ToArray())
            topologyConfigs.Remove(key);
        foreach (var key in optimizationRecords
            .Where(kv => kv.Key.DocId == documentId
                && (string.Equals(kv.Key.StudyName, studyName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Value.StudyName, studyName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Value.BaseStudyName, studyName, StringComparison.OrdinalIgnoreCase)))
            .Select(kv => kv.Key)
            .ToArray())
            optimizationRecords.Remove(key);
    }

    void ForgetSimulationDocument(string documentId)
    {
        foreach (var key in fatigueConfigs.Keys.Where(k => k.DocId == documentId).ToArray())
            fatigueConfigs.Remove(key);
        foreach (var key in pressureVesselConfigs.Keys.Where(k => k.DocId == documentId).ToArray())
            pressureVesselConfigs.Remove(key);
        foreach (var key in topologyConfigs.Keys.Where(k => k.DocId == documentId).ToArray())
            topologyConfigs.Remove(key);
        foreach (var key in optimizationRecords.Keys.Where(k => k.DocId == documentId).ToArray())
            optimizationRecords.Remove(key);
    }

    void ClearSimulationAdvancedState()
    {
        fatigueConfigs.Clear();
        pressureVesselConfigs.Clear();
        topologyConfigs.Clear();
        optimizationRecords.Clear();
    }

    public object SimulationAdvanced(
        string document,
        string mode,
        string studyName,
        string action,
        string meshType,
        JsonElement material,
        JsonElement restraints,
        JsonElement loads,
        JsonElement options,
        double? elementSizeMm,
        double? toleranceMm,
        string quality,
        bool remesh,
        bool solve,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        string? activatePlot)
    {
        EnsureSimulationInterop();
        return SimulationAdvancedCore(
            document,
            mode,
            studyName,
            action,
            meshType,
            material,
            restraints,
            loads,
            options,
            elementSizeMm,
            toleranceMm,
            quality,
            remesh,
            solve,
            step,
            stressComponent,
            displacementComponent,
            fosCriterion,
            activatePlot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object SimulationAdvancedCore(
        string document,
        string mode,
        string studyName,
        string action,
        string meshType,
        JsonElement material,
        JsonElement restraints,
        JsonElement loads,
        JsonElement options,
        double? elementSizeMm,
        double? toleranceMm,
        string quality,
        bool remesh,
        bool solve,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        string? activatePlot)
    {
        var doc = Document(document, active: true);
        Need(!string.IsNullOrWhiteSpace(studyName), "必须提供 studyName。");
        string normMode = NormalizeAdvancedMode(mode);
        string act = (action ?? "setup").Trim().ToLowerInvariant();
        Need(act is "setup" or "create" or "configure" or "run" or "results" or "setup_and_run",
            "action 必须为 setup/create/configure/run/results/setup_and_run。");

        var (_, _, sm) = EnsureCosmosWorks(doc, document);

        if (normMode == "optimization")
        {
            return HandleOptimizationWorkflow(
                doc,
                document,
                sm,
                studyName,
                act,
                meshType,
                material,
                restraints,
                loads,
                options,
                elementSizeMm,
                toleranceMm,
                quality,
                solve,
                step,
                stressComponent,
                displacementComponent,
                fosCriterion,
                activatePlot);
        }

        if (act is "setup" or "create" or "configure" or "setup_and_run")
        {
            var (studyIndex, study) = EnsureAdvancedStudyInstance(sm, studyName, normMode, act, meshType, options);
            sm.ActiveStudy = studyIndex;

            object? appliedMaterial = null;
            if (material.ValueKind == JsonValueKind.Object)
                appliedMaterial = ApplyStudyMaterial(doc, study, material);
            else if (material.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new ArgumentException("material 必须是 JSON 对象。");

            var addedRestraints = new List<object>();
            if (restraints.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in restraints.EnumerateArray())
                    addedRestraints.Add(AddStudyRestraint(document, study, item));
            }
            else if (restraints.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new ArgumentException("restraints 必须是 JSON 数组。");

            object? configured;
            var addedLoads = new List<object>();
            if (normMode is "dynamic" or "nonlinear")
            {
                // 动力学/非线性算例先配置频率/伪时间范围，再挂载载荷以便自动关联激励曲线
                configured = ConfigureAdvancedModeOptions(doc, document, sm, study, normMode, options);
                if (loads.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in loads.EnumerateArray())
                        addedLoads.Add(AddStudyLoad(document, study, item));
                }
                else if (loads.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    throw new ArgumentException("loads 必须是 JSON 数组。");
            }
            else
            {
                // 拓扑优化等算例必须先完成全部约束与外部载荷挂载，再提交目标/约束与保留载荷区域选项
                if (loads.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in loads.EnumerateArray())
                        addedLoads.Add(AddStudyLoad(document, study, item));
                }
                else if (loads.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    throw new ArgumentException("loads 必须是 JSON 数组。");
                configured = ConfigureAdvancedModeOptions(doc, document, sm, study, normMode, options);
            }

            if (act != "setup_and_run")
            {
                return new
                {
                    action = act,
                    mode = normMode,
                    studyName = study.Name,
                    appliedMaterial,
                    addedRestraints,
                    addedLoads,
                    configured,
                    study = DescribeStudy(doc, document, sm, studyIndex, study)
                };
            }

            var runResult = RunAdvancedStudyCore(doc, document, sm, studyIndex, study, normMode, elementSizeMm, toleranceMm, quality, remesh, solve: true, out var solvedRes);
            object? resultPayload = null;
            if (solvedRes != null)
            {
                resultPayload = BuildFullAdvancedResultsResponse(
                    doc, document, sm, studyIndex, study, solvedRes, step, stressComponent, displacementComponent, fosCriterion, activatePlot);
            }

            return new
            {
                action = act,
                mode = normMode,
                studyName = study.Name,
                appliedMaterial,
                addedRestraints,
                addedLoads,
                configured,
                run = runResult,
                results = resultPayload
            };
        }

        if (act == "run")
        {
            var (idx, study) = FindStudy(sm, studyName);
            sm.ActiveStudy = idx;
            if (options.ValueKind == JsonValueKind.Object)
                ConfigureAdvancedModeOptions(doc, document, sm, study, normMode, options);
            return RunAdvancedStudyCore(doc, document, sm, idx, study, normMode, elementSizeMm, toleranceMm, quality, remesh, solve, out _);
        }

        // act == "results"
        {
            var (idx, study) = FindStudy(sm, studyName);
            sm.ActiveStudy = idx;
            var res = study.Results as ICWResults
                ?? throw new InvalidOperationException($"算例 \"{study.Name}\" 尚无求解结果，请先调用 sw_simulation_advanced(action=\"run\") 或 sw_simulation_run。");
            return BuildFullAdvancedResultsResponse(doc, document, sm, idx, study, res, step, stressComponent, displacementComponent, fosCriterion, activatePlot);
        }
    }

    static string NormalizeAdvancedMode(string mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "droptest" or "drop_test" or "drop" => "droptest",
        "nonlinear" or "non_linear" => "nonlinear",
        "dynamic" or "linear_dynamic" => "dynamic",
        "fatigue" => "fatigue",
        "pressure_vessel" or "pressurevessel" => "pressure_vessel",
        "topology" or "topology_optimization" => "topology",
        "optimization" or "design_optimization" or "parametric_optimization" => "optimization",
        _ => throw new ArgumentException($"不支持的高级算例 mode \"{mode}\"；支持 droptest/nonlinear/dynamic/fatigue/pressure_vessel/topology/optimization。")
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    (int index, ICWStudy study) EnsureAdvancedStudyInstance(
        ICWStudyManager sm,
        string studyName,
        string normMode,
        string act,
        string meshType,
        JsonElement options)
    {
        int expectedType = ParseAnalysisType(normMode);
        bool exists = TryFindStudy(sm, studyName, out int existingIdx, out var existingStudy);

        if (act == "configure")
        {
            Need(exists && existingStudy != null, $"未找到算例 \"{studyName}\"；请先使用 action=\"setup\" 创建。");
            return (existingIdx, existingStudy!);
        }

        if (act == "create")
        {
            Need(!exists, $"算例 \"{studyName}\" 已存在；请改名或使用 action=\"setup\" / \"configure\"。");
        }
        else if (exists && existingStudy != null)
        {
            Need(existingStudy.AnalysisType == expectedType,
                $"已有算例 \"{studyName}\" 类型为 {StudyTypeName(existingStudy.AnalysisType)}，与请求的 mode=\"{normMode}\" 不一致。");
            return (existingIdx, existingStudy);
        }

        int subOption = ResolveStudySubOption(normMode, options);
        int meshCode = ParseMeshType(meshType);
        int sErr;
        ICWStudy? created;
        if (subOption != 0 || meshCode == (int)swsMeshType_e.swsMeshTypeSolid)
            created = sm.CreateNewStudy3(studyName, expectedType, subOption, out sErr);
        else
            created = sm.CreateNewStudy(studyName, expectedType, meshCode, out sErr);

        if (sErr != 0 || created == null)
            throw new InvalidOperationException($"创建高级算例 \"{studyName}\" (mode={normMode}, subOption={subOption}) 失败：{EnumLabel<swsStudyError_e>(sErr)}。");

        return FindStudy(sm, created.Name);
    }

    static int ResolveStudySubOption(string normMode, JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Object) return 0;
        switch (normMode)
        {
            case "nonlinear":
            {
                string sub = OptString(options, "subType") ?? OptString(options, "analysisSubType") ?? "static";
                return sub.Trim().ToLowerInvariant() switch
                {
                    "static" => (int)swsNonlinearAnalysisSubType_e.swsNonlinearAnalysisSubTypeStatic,
                    "dynamic" or "transient" => (int)swsNonlinearAnalysisSubType_e.swsNonlinearAnalysisSubTypeDynamic,
                    _ => throw new ArgumentException($"非线性 subType 不支持 \"{sub}\"；支持 static/dynamic。")
                };
            }
            case "dynamic":
            {
                string sub = OptString(options, "subType") ?? OptString(options, "dynamicType") ?? "modal_time_history";
                return ParseDynamicSubType(sub);
            }
            case "fatigue":
            {
                string sub = OptString(options, "subType") ?? OptString(options, "fatigueType") ?? "constant_amplitude";
                return sub.Trim().ToLowerInvariant() switch
                {
                    "constant_amplitude" or "constant" => (int)swsFatigueStudySubOption_e.swsFatigueConstantAmplitude,
                    "variable_amplitude" or "variable" => (int)swsFatigueStudySubOption_e.swsFatigueVariableAmplitude,
                    "harmonic" => (int)swsFatigueStudySubOption_e.swsFatigueHarmonic,
                    "random_vibration" or "random" => (int)swsFatigueStudySubOption_e.swsFatigueRandomVibration,
                    _ => throw new ArgumentException($"疲劳 subType 不支持 \"{sub}\"；支持 constant_amplitude/variable_amplitude/harmonic/random_vibration。")
                };
            }
            default:
                return 0;
        }
    }

    static int ParseDynamicSubType(string sub) => sub.Trim().ToLowerInvariant() switch
    {
        "modal_time_history" or "time_history" or "transient" => (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeTransient,
        "harmonic" => (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeHarmonic,
        "random_vibration" or "random" => (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom,
        "response_spectrum" or "response" => (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeResponse,
        _ => throw new ArgumentException($"线性动力学 subType 不支持 \"{sub}\"；支持 modal_time_history/harmonic/random_vibration/response_spectrum。")
    };

    static string DynamicSubTypeName(int code) => code switch
    {
        0 => "modal_time_history",
        1 => "harmonic",
        2 => "random_vibration",
        3 => "response_spectrum",
        _ => EnumLabel<swsDynamicAnalysisSubType_e>(code)
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? ConfigureAdvancedModeOptions(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        ICWStudy study,
        string normMode,
        JsonElement options)
    {
        return normMode switch
        {
            "droptest" => ConfigureDropTestStudy(doc, documentId, study, options),
            "nonlinear" => ConfigureNonlinearStudy(documentId, study, options),
            "dynamic" => ConfigureDynamicStudy(doc, documentId, study, options),
            "fatigue" => ConfigureFatigueStudy(doc, documentId, sm, study, options),
            "pressure_vessel" => ConfigurePressureVesselStudy(doc, documentId, sm, study, options),
            "topology" => ConfigureTopologyStudy(documentId, study, options),
            _ => null
        };
    }

    // =========================================================================
    // 1. 跌落测试 (Drop Test)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureDropTestStudy(IModelDoc2 doc, string documentId, ICWStudy study, JsonElement options)
    {
        object gravEntity = ResolveGravityOrReferenceEntity(
            doc,
            documentId,
            options.ValueKind == JsonValueKind.Object
                ? OptString(options, "gravityReference") ?? OptString(options, "gravityDirection")
                : null,
            preferredPlaneIndex: 1);

        ICWDropTestSetup? setup = null;
        try { setup = study.DropTestSetup; } catch { }
        if (setup == null)
        {
            setup = study.AddDropTestSetup(gravEntity, out int addErr);
            if (addErr == (int)swsDropTestSetUpError_e.swsDropTestSetUpError_SetUpAlreadyAdded)
                setup = study.DropTestSetup;
            else if (addErr != 0 || setup == null)
                throw new InvalidOperationException($"初始化跌落测试设置失败：{EnumLabel<swsDropTestSetUpError_e>(addErr)}。");
        }

        double? reqHeightMm = options.ValueKind == JsonValueKind.Object
            ? OptionalDouble(options, "dropHeightMm") ?? OptionalDouble(options, "heightMm")
            : null;
        double? reqVelMS = options.ValueKind == JsonValueKind.Object
            ? OptionalDouble(options, "impactVelocityMS") ?? OptionalDouble(options, "velocityMS")
            : null;
        string dropTypeStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "dropType") ?? (reqVelMS.HasValue && !reqHeightMm.HasValue ? "velocity" : "height"))
            : "height";

        int dropTypeCode = dropTypeStr.Trim().ToLowerInvariant() switch
        {
            "height" or "drop_height" => (int)swsDropType_e.swsDropType_DropHeight,
            "velocity" or "impact_velocity" or "velocity_at_impact" => (int)swsDropType_e.swsDropType_VelocityAtImpact,
            _ => throw new ArgumentException($"不支持的 dropType \"{dropTypeStr}\"；支持 height/velocity。")
        };

        string heightFromStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "dropHeightFrom") ?? "lowest_point")
            : "lowest_point";
        int heightFromCode = heightFromStr.Trim().ToLowerInvariant() switch
        {
            "centroid" or "from_centroid" => (int)swsDropHeightType_e.swsDropHeightType_FromCentroid,
            "lowest_point" or "from_lowest_point" => (int)swsDropHeightType_e.swsDropHeightType_FromLowestPoint,
            _ => throw new ArgumentException($"不支持的 dropHeightFrom \"{heightFromStr}\"；支持 lowest_point/centroid。")
        };

        double gravityMS2 = options.ValueKind == JsonValueKind.Object
            ? (OptionalDouble(options, "gravityMS2") ?? 9.81)
            : 9.81;
        Need(gravityMS2 > 0, "gravityMS2 必须大于 0。");

        bool flipGravity = options.ValueKind == JsonValueKind.Object && OptBool(options, "flipGravity", false);
        bool flipVelocity = options.ValueKind == JsonValueKind.Object && OptBool(options, "flipVelocity", false);

        double friction = options.ValueKind == JsonValueKind.Object
            ? (OptionalDouble(options, "frictionCoefficient") ?? 0.0)
            : 0.0;
        Need(friction is >= 0.0 and <= 1.0, "frictionCoefficient 必须在 [0, 1] 范围内。");

        string targetOriStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "targetOrientation") ?? "normal_to_gravity")
            : "normal_to_gravity";
        string? inlineTargetPlane = null;
        int targetOriCode;
        if (targetOriStr.Trim().StartsWith("sw:", StringComparison.OrdinalIgnoreCase))
        {
            inlineTargetPlane = targetOriStr.Trim();
            targetOriCode = (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_ParallelToRefPlane;
        }
        else
        {
            targetOriCode = targetOriStr.Trim().ToLowerInvariant() switch
            {
                "normal_to_gravity" or "parallel_to_gravity" or "normal" => (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_NormalToGravity,
                "parallel_to_plane" or "parallel_to_ref_plane" or "parallel" => (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_ParallelToRefPlane,
                _ => throw new ArgumentException($"不支持的 targetOrientation \"{targetOriStr}\"；支持 normal_to_gravity（或 parallel_to_gravity）/parallel_to_plane。")
            };
        }

        string targetStiffStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "targetStiffness") ?? OptString(options, "targetType") ?? "rigid")
            : "rigid";
        int targetStiffCode = targetStiffStr.Trim().ToLowerInvariant() switch
        {
            "rigid" or "rigid_target" => (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_RigidTarget,
            "flexible" or "flexible_target" => (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_FlexibleTarget,
            _ => throw new ArgumentException($"不支持的 targetStiffness \"{targetStiffStr}\"；支持 rigid/flexible。")
        };

        setup!.DropTestSetupBeginEdit();
        setup.SetEntityForGravityDirection2(gravEntity);
        setup.GravityUnit = (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec;
        setup.Gravity = gravityMS2;
        setup.FlipGravityDirection2 = flipGravity;
        setup.DropType = dropTypeCode;

        double appliedHeightMm = reqHeightMm ?? 1000.0;
        double appliedVelocityMS = reqVelMS ?? Math.Sqrt(2.0 * gravityMS2 * (appliedHeightMm / 1000.0));

        if (dropTypeCode == (int)swsDropType_e.swsDropType_DropHeight)
        {
            Need(appliedHeightMm > 0, "dropHeightMm 必须大于 0。");
            setup.DropHeightType = heightFromCode;
            setup.DropHeightUnit = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
            setup.DropHeight = appliedHeightMm;
        }
        else
        {
            Need(appliedVelocityMS > 0, "impactVelocityMS 必须大于 0。");
            string? velRef = options.ValueKind == JsonValueKind.Object ? OptString(options, "velocityDirection") : null;
            object velEntity = !string.IsNullOrWhiteSpace(velRef)
                ? ResolveLocalRawEntity(documentId, velRef!, "碰撞速度方向参考几何")
                : gravEntity;
            setup.SetEntityForVelocityDirection2(velEntity);
            setup.VelocityUnit = (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec;
            setup.Velocity = appliedVelocityMS;
            setup.FlipVelocityDirection2 = flipVelocity;
        }

        setup.TargetOrientationType = targetOriCode;
        if (targetOriCode == (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_ParallelToRefPlane)
        {
            string? planeHandle = inlineTargetPlane ?? (options.ValueKind == JsonValueKind.Object
                ? OptString(options, "targetPlane") ?? OptString(options, "targetReference")
                : null);
            Need(!string.IsNullOrWhiteSpace(planeHandle), "targetOrientation=\"parallel_to_plane\" 时必须提供 targetPlane。");
            var planeObj = ResolveLocalRawEntity(documentId, planeHandle!, "跌落目标参考平面");
            setup.SetEntityForTargetOrientation2(planeObj);
        }

        setup.TargetStiffnessType = targetStiffCode;
        if (targetStiffCode == (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_FlexibleTarget && options.ValueKind == JsonValueKind.Object)
        {
            setup.StiffnessUnit = (int)swsUnit_e.swsUnitSI;
            if (OptionalDouble(options, "normalStiffnessNM3") is double ns && ns > 0) setup.NormalStiffness = ns;
            if (OptionalDouble(options, "tangentialStiffnessNM3") is double ts && ts >= 0) setup.TangentialStiffness = ts;
            if (OptionalDouble(options, "targetDensityKgM3") is double td && td > 0) setup.MassDensity = td;
            if (OptionalDouble(options, "targetThicknessMm") is double tt && tt > 0)
            {
                setup.ThicknessUnit = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
                setup.TargetThickness = tt;
            }
        }

        setup.FrictionCoefficient = friction;
        if (options.ValueKind == JsonValueKind.Object && (OptionalDouble(options, "dampingRatio") ?? OptionalDouble(options, "criticalDampingRatio")) is double dr && dr >= 0)
            setup.CriticalDampingRatio = dr;

        int endErr = setup.DropTestSetupEndEdit();
        if (endErr != 0)
            throw new InvalidOperationException($"保存跌落测试设置失败：{EnumLabel<swsDropTestSetUpError_e>(endErr)}。");

        var dtStudyOpts = study.DropTestStudyOptions;
        if (dtStudyOpts != null && options.ValueKind == JsonValueKind.Object && options.TryGetProperty("largeDisplacement", out var ldProp) && ldProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            dtStudyOpts.LargeDisplacement2 = ldProp.GetBoolean();

        var dtResOpts = study.DropTestResultOptions;
        if (dtResOpts != null && options.ValueKind == JsonValueKind.Object)
        {
            if (OptionalDouble(options, "solutionTimeAfterImpactMicrosec") is double us && us > 0)
                dtResOpts.SolutionTimeAfterImpact = us;
            if ((OptionalInt(options, "noOfPlots") ?? OptionalInt(options, "saveStepsCount")) is int np && np >= 1)
                dtResOpts.NoOfPlots = np;
            if (OptionalInt(options, "noOfGraphSteps") is int ng && ng >= 1)
                dtResOpts.NoOfGraphSteps = ng;
            if (OptionalDouble(options, "saveResultsStartingTimeMicrosec") is double st && st >= 0)
                dtResOpts.SaveResultsStartingTime = st;
        }

        return DescribeDropTestOptions(study);
    }

    // =========================================================================
    // 2. 非线性分析 (Nonlinear)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureNonlinearStudy(string documentId, ICWStudy study, JsonElement options)
    {
        var nl = study.NonLinearStudyOptions
            ?? throw new InvalidOperationException("当前算例不支持 NonLinearStudyOptions。");

        if (options.ValueKind == JsonValueKind.Object)
        {
            double? endTime = OptionalDouble(options, "endTime") ?? OptionalDouble(options, "pseudoEndTime");
            if (endTime.HasValue)
            {
                Need(endTime.Value > 0, "非线性伪时间 endTime 必须大于 0。");
                nl.EndTime = endTime.Value;
            }

            string? stepMode = OptString(options, "steppingMode") ?? OptString(options, "timeStepping");
            double? fixedStep = OptionalDouble(options, "fixedStep") ?? OptionalDouble(options, "fixedTimeIncrement");
            if (string.Equals(stepMode, "fixed", StringComparison.OrdinalIgnoreCase) || (fixedStep.HasValue && stepMode == null))
            {
                nl.TimeIncrement = 1; // Fixed stepping
                if (fixedStep.HasValue)
                {
                    Need(fixedStep.Value > 0, "fixedTimeIncrement 必须大于 0。");
                    nl.FixedTimeIncrement = fixedStep.Value;
                }
            }
            else if (stepMode != null || options.TryGetProperty("initialStep", out _) || options.TryGetProperty("minStep", out _) || options.TryGetProperty("maxStep", out _))
            {
                nl.TimeIncrement = 0; // Automatic stepping
                nl.GetAutomaticTimeIncrement(out double curInit, out double curMin, out double curMax, out int curAdj);
                double et = nl.EndTime > 0 ? nl.EndTime : 1.0;
                double initVal = OptionalDouble(options, "initialStep") ?? (curInit > 0 ? curInit : et * 0.01);
                double minVal = OptionalDouble(options, "minStep") ?? (curMin > 0 ? curMin : 1e-8);
                double maxVal = OptionalDouble(options, "maxStep") ?? (curMax > 0 ? curMax : et * 0.1);
                int maxAdj = OptionalInt(options, "maxStepAdjustments") ?? (curAdj > 0 ? curAdj : 5);
                Need(minVal > 0 && maxVal >= minVal && initVal >= minVal && initVal <= maxVal,
                    "非线性自动步长必须满足 0 < minStep <= initialStep <= maxStep。");
                nl.SetAutomaticTimeIncrement(initVal, minVal, maxVal, maxAdj);
            }

            if (options.TryGetProperty("largeDisplacement", out var ld) && ld.ValueKind is JsonValueKind.True or JsonValueKind.False)
                nl.UseLargeDisplacement2 = ld.GetBoolean();
            if (options.TryGetProperty("largeStrain", out var ls) && ls.ValueKind is JsonValueKind.True or JsonValueKind.False)
                nl.UseLargeStrain2 = ls.GetBoolean();
            if (options.TryGetProperty("updateLoadDirection", out var uld) && uld.ValueKind is JsonValueKind.True or JsonValueKind.False)
                nl.UseUpdateLoadDirection2 = uld.GetBoolean();

            if (OptString(options, "controlMethod") is string cm)
            {
                nl.ControlMethodType = cm.Trim().ToLowerInvariant() switch
                {
                    "force" => (int)swsNonLinearOptionControlMethodType_e.swsNonLinearControl_Force,
                    "displacement" => (int)swsNonLinearOptionControlMethodType_e.swsNonLinearControl_Displacement,
                    "arc_length" or "arclength" => (int)swsNonLinearOptionControlMethodType_e.swsNonLinearControl_ArcLength,
                    _ => throw new ArgumentException($"不支持的非线性 controlMethod \"{cm}\"；支持 force/displacement/arc_length。")
                };
            }

            if (OptString(options, "iterativeMethod") is string im)
            {
                nl.IterativeMethodType = im.Trim().ToLowerInvariant() switch
                {
                    "modified_newton_raphson" or "mnr" => (int)swsNonLinearOptionIterativeMethodType_e.swsNonLinearIterative_ModifiedNewtonRaphson,
                    "newton_raphson" or "nr" => (int)swsNonLinearOptionIterativeMethodType_e.swsNonLinearIterative_NewtonRaphson,
                    _ => throw new ArgumentException($"不支持的非线性 iterativeMethod \"{im}\"；支持 modified_newton_raphson/newton_raphson。")
                };
            }

            if (OptString(options, "integrationMethod") is string intm)
            {
                nl.IntegrationMethodType = intm.Trim().ToLowerInvariant() switch
                {
                    "newmark" => (int)swsNonLinearOptionIntegrationMethodType_e.swsNonLinearIntegration_Newmark,
                    "wilson_theta" or "wilson" => (int)swsNonLinearOptionIntegrationMethodType_e.swsNonLinearIntegration_WilsonTheta,
                    "central_difference" => (int)swsNonLinearOptionIntegrationMethodType_e.swsNonLinearIntegration_CentralDifference,
                    _ => throw new ArgumentException($"不支持的非线性 integrationMethod \"{intm}\"；支持 newmark/wilson_theta/central_difference。")
                };
            }

            if (OptString(options, "solver") is string solverStr)
                nl.SolverType = ParseSolverType(solverStr);

            if (TryReadCurveData(options, out double[]? globalCurve))
                nl.SetTimeCurve2(globalCurve, out _);

            int setErr = study.SetNonLinearStudyOptions(nl);
            if (setErr != 0)
                throw new InvalidOperationException($"提交非线性算例选项失败：{EnumLabel<swsNonLinearStudyOptionsError_e>(setErr)}。");

            bool saveAllSteps = OptBool(options, "saveAllSteps", true);
            if (saveAllSteps && study.StudyResultOptions is ICWStudyResultOptions resOpts)
            {
                try
                {
                    resOpts.SaveResultsForSolutionStepsOption = (int)swsSaveResultsOption_e.swsSaveResultsOption_ForAllSolutionSteps;
                    resOpts.SaveStresses2 = true;
                }
                catch { }
            }
        }

        return DescribeNonlinearOptions(study);
    }

    // =========================================================================
    // 3. 线性动力学 (Linear Dynamic: Modal Time History / Harmonic / Random)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureDynamicStudy(IModelDoc2 doc, string documentId, ICWStudy study, JsonElement options)
    {
        var dyn = study.DynamicStudyOptions
            ?? throw new InvalidOperationException("当前算例不支持 DynamicStudyOptions。");
        int subType = study.DynamicAnalysisSubType;

        int modeCount = options.ValueKind == JsonValueKind.Object
            ? (OptionalInt(options, "modeCount") ?? OptionalInt(options, "numberOfModes") ?? 5)
            : 5;
        Need(modeCount is >= 1 and <= 200, "线性动力学 modeCount 范围 1..200。");
        dyn.SetFrequencyOption2((int)swsFrequencyStudyOption_e.swsFrequencyStudyOptionNumberFrequencies, modeCount);

        double rangeStart = 0.0;
        double rangeEnd = 1.0;

        if (subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeTransient)
        {
            dyn.GetTimeHistoryTimeRangeValues2(out double curStart, out double curEnd, out double curInc);
            double tStart = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "startTimeSec") ?? (curStart >= 0 ? curStart : 0.0)) : 0.0;
            double tEnd = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "endTimeSec") ?? (curEnd > tStart ? curEnd : 0.1)) : 0.1;
            double tInc = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "timeIncrementSec") ?? (curInc > 0 ? curInc : (tEnd - tStart) / 20.0)) : (tEnd - tStart) / 20.0;
            Need(tStart >= 0 && tEnd > tStart && tInc > 0 && tInc <= (tEnd - tStart),
                "模态时间历史必须满足 0 <= startTimeSec < endTimeSec 且 0 < timeIncrementSec <= (endTimeSec - startTimeSec)。");
            dyn.SetTimeHistoryTimeRangeValues2(tStart, tEnd, tInc);

            if (options.ValueKind == JsonValueKind.Object && OptString(options, "integrationMethod") is string im)
            {
                int code = im.Trim().ToLowerInvariant() switch
                {
                    "newmark" => (int)swsTimeIntegrationMethod_e.swsTimeIntegrationMethod_Newmark,
                    "wilson_theta" or "wilson" => (int)swsTimeIntegrationMethod_e.swsTimeIntegrationMethod_WilsonTheta,
                    _ => throw new ArgumentException($"模态时间历史不支持 integrationMethod \"{im}\"；支持 newmark/wilson_theta。")
                };
                dyn.SetTimeHistoryIntegrationMethod2(code);
            }

            if (study.StudyResultOptions is ICWStudyResultOptions resOpts)
            {
                try
                {
                    resOpts.SaveResultsForSolutionStepsOption = (int)swsSaveResultsOption_e.swsSaveResultsOption_ForAllSolutionSteps;
                    resOpts.SaveStresses2 = true;
                }
                catch { }
            }
            rangeStart = tStart;
            rangeEnd = tEnd;
        }
        else if (subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeHarmonic)
        {
            dyn.SetHarmonicFrequencyUnits2((int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec);
            try { dyn.HarmonicFrequencyUnits = (int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec; } catch { }

            dyn.GetHarmonicFrequencyLowerLimit2(out double curLow);
            dyn.GetHarmonicFrequencyUpperLimit2(out double curHigh);
            double lowHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "lowerFrequencyHz") ?? OptionalDouble(options, "minFrequencyHz") ?? (curLow >= 0 ? curLow : 0.0))
                : 0.0;
            double highHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "upperFrequencyHz") ?? OptionalDouble(options, "maxFrequencyHz") ?? (curHigh > lowHz ? curHigh : Math.Max(1000.0, lowHz + 500.0)))
                : Math.Max(1000.0, lowHz + 500.0);
            Need(lowHz >= 0 && highHz > lowHz, "谐波分析频率范围必须满足 0 <= lowerFrequencyHz < upperFrequencyHz。");

            if (lowHz >= curHigh)
            {
                dyn.SetHarmonicFrequencyUpperLimit2(highHz);
                dyn.SetHarmonicFrequencyLowerLimit2(lowHz);
            }
            else
            {
                dyn.SetHarmonicFrequencyLowerLimit2(lowHz);
                dyn.SetHarmonicFrequencyUpperLimit2(highHz);
            }

            if (options.ValueKind == JsonValueKind.Object && (OptionalInt(options, "frequencyPoints") ?? OptionalInt(options, "noOfPoints")) is int pts && pts >= 2)
                dyn.SetHarmonicNoOfPoints2(pts);

            rangeStart = lowHz;
            rangeEnd = highHz;
        }
        else if (subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom)
        {
            dyn.SetRandomVibrationFrequencyUnits2((int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec);
            try { dyn.RandomVibrationFrequencyUnits = (int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec; } catch { }

            dyn.GetRandomVibrationFrequencyLowerLimit2(out double curLow);
            dyn.GetRandomVibrationFrequencyUpperLimit2(out double curHigh);
            double lowHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "lowerFrequencyHz") ?? OptionalDouble(options, "minFrequencyHz") ?? (curLow > 0 ? curLow : 10.0))
                : 10.0;
            double highHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "upperFrequencyHz") ?? OptionalDouble(options, "maxFrequencyHz") ?? (curHigh > lowHz ? curHigh : Math.Max(2000.0, lowHz + 500.0)))
                : Math.Max(2000.0, lowHz + 500.0);
            Need(lowHz > 0 && highHz > lowHz, "随机振动频率范围必须满足 0 < lowerFrequencyHz < upperFrequencyHz。");

            if (lowHz >= curHigh)
            {
                dyn.SetRandomVibrationFrequencyUpperLimit2(highHz);
                dyn.SetRandomVibrationFrequencyLowerLimit2(lowHz);
            }
            else
            {
                dyn.SetRandomVibrationFrequencyLowerLimit2(lowHz);
                dyn.SetRandomVibrationFrequencyUpperLimit2(highHz);
            }

            if (options.ValueKind == JsonValueKind.Object && (OptionalInt(options, "frequencyPoints") ?? OptionalInt(options, "noOfPoints")) is int pts && pts >= 2)
                dyn.SetRandomVibrationNoOfFrequencyPoints2(pts);

            rangeStart = lowHz;
            rangeEnd = highHz;
        }

        if (options.ValueKind == JsonValueKind.Object && OptString(options, "solver") is string solverStr)
            dyn.SolverType = ParseSolverType(solverStr);

        // 配置阻尼选项 (ICWDampingOptions)
        var damp = study.DampingOptions;
        if (damp != null)
        {
            string dampType = options.ValueKind == JsonValueKind.Object
                ? (OptString(options, "dampingType") ?? "modal")
                : "modal";
            if (string.Equals(dampType, "rayleigh", StringComparison.OrdinalIgnoreCase))
            {
                double alpha = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "rayleighAlpha") ?? 0.0) : 0.0;
                double beta = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "rayleighBeta") ?? 0.001) : 0.001;
                damp.DampingType = (int)swsDampingType_e.swsDampingType_Rayleigh;
                damp.ComputeFromMaterialDamping = 0;
                try { damp.ComputeFromMaterialDamping2 = false; } catch { }
                damp.SetRayleighDampingCoefficients(alpha, beta);
            }
            else
            {
                double ratio = options.ValueKind == JsonValueKind.Object
                    ? (OptionalDouble(options, "dampingRatio") ?? 0.02)
                    : 0.02;
                Need(ratio is >= 0.0 and < 1.0, "模态阻尼比 dampingRatio 必须在 [0, 1) 范围内（例如 0.02 表示 2%）。");
                damp.DampingType = (int)swsDampingType_e.swsDampingType_Modal;
                damp.ComputeFromMaterialDamping = 0;
                try { damp.ComputeFromMaterialDamping2 = false; } catch { }
                damp.ClearAllDampingRatios();

                int dErr = damp.SetDampingRatios(1, new double[] { 1.0, modeCount, ratio });
                if (dErr != 0)
                    dErr = damp.SetDampingRatios(1, new object[] { 1, modeCount, ratio });
                if (dErr != 0)
                    throw new InvalidOperationException($"设置模态阻尼比失败：{EnumLabel<swsSetDampingRatiosError_e>(dErr)}。");
            }
        }

        // 可选统一基础激励 (Uniform Base Excitation)
        object? addedExcitation = null;
        if (options.ValueKind == JsonValueKind.Object
            && (options.TryGetProperty("baseExcitation", out var excEl) || options.TryGetProperty("excitation", out excEl))
            && excEl.ValueKind == JsonValueKind.Object)
        {
            addedExcitation = AddDynamicBaseExcitation(doc, documentId, study, excEl, subType, rangeStart, rangeEnd);
        }

        return new
        {
            options = DescribeDynamicOptions(study),
            addedBaseExcitation = addedExcitation
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object AddDynamicBaseExcitation(
        IModelDoc2 doc,
        string documentId,
        ICWStudy study,
        JsonElement excEl,
        int subType,
        double rangeStart,
        double rangeEnd)
    {
        string kind = (OptString(excEl, "kind") ?? OptString(excEl, "type") ?? "acceleration").Trim().ToLowerInvariant();
        int excType;
        int unitCode;
        double value;

        switch (kind)
        {
            case "acceleration":
            {
                excType = (int)swsBaseExcitationType_e.swsBaseExcitationType_Acceleration;
                if (OptionalDouble(excEl, "valueG") is double gVal)
                {
                    unitCode = (int)swsAccelerationUnit_e.swsAccelerationUnit_g;
                    value = gVal;
                }
                else
                {
                    unitCode = (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec;
                    value = OptionalDouble(excEl, "valueMS2") ?? OptionalDouble(excEl, "value") ?? 9.81;
                }
                break;
            }
            case "velocity":
                excType = (int)swsBaseExcitationType_e.swsBaseExcitationType_Velocity;
                unitCode = (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec;
                value = OptionalDouble(excEl, "valueMS") ?? OptionalDouble(excEl, "value") ?? 1.0;
                break;
            case "displacement":
                excType = (int)swsBaseExcitationType_e.swsBaseExcitationType_Displacement;
                unitCode = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
                value = OptionalDouble(excEl, "valueMm") ?? OptionalDouble(excEl, "value") ?? 1.0;
                break;
            default:
                throw new ArgumentException($"不支持的 baseExcitation.kind \"{kind}\"；支持 acceleration/velocity/displacement。");
        }

        object dirEntity = ResolveGravityOrReferenceEntity(
            doc,
            documentId,
            OptString(excEl, "direction") ?? OptString(excEl, "reference"),
            preferredPlaneIndex: 1);

        var lrm = study.LoadsAndRestraintsManager;
        // 平面/基准面法向在 SOLIDWORKS BaseExcitation 中为第 3 分量 (Dir3)，直边/基准轴为第 1 分量 (Dir1)
        var exc = lrm.AddUniformBaseExcitation2(excType, dirEntity, unitCode, false, 0.0, false, 0.0, true, value, out int err);
        if (err != 0 || exc == null)
            exc = lrm.AddUniformBaseExcitation2(excType, dirEntity, unitCode, true, value, false, 0.0, false, 0.0, out err);
        if (err != 0 || exc == null)
            throw new InvalidOperationException($"添加基础激励失败：{EnumLabel<swsBaseExcitationEndEditError_e>(err)}。");

        double[]? curveData = null;
        if (!TryReadCurveData(excEl, out curveData))
        {
            double x0 = subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom
                ? Math.Max(1.0, rangeStart)
                : Math.Max(0.0, rangeStart);
            double x1 = Math.Max(x0 + 1e-3, rangeEnd);
            curveData = [2.0, x0, 1.0, x1, 1.0];
        }

        exc.BaseExcitationBeginEdit();
        if (OptBool(excEl, "reverse", false))
            exc.SetExcitationReverseDirections2(true, true, true, false);
        exc.SetTimeOrFrequencyCurve2(curveData, out int curveErr);
        int endErr = exc.BaseExcitationEndEdit();
        if (endErr != 0)
            throw new InvalidOperationException($"提交基础激励曲线失败：{EnumLabel<swsBaseExcitationEndEditError_e>(endErr)} (curveErr={curveErr})。");

        var lr = (ICWLoadsAndRestraints)exc;
        return new { kind, value, unitCode, name = lr.Name, handle = Pack(exc, documentId) };
    }

    // =========================================================================
    // 4. 疲劳分析 (Fatigue)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureFatigueStudy(IModelDoc2 doc, string documentId, ICWStudyManager sm, ICWStudy study, JsonElement options)
    {
        var fOpts = study.FatigueStudyOptions
            ?? throw new InvalidOperationException("当前算例不支持 FatigueStudyOptions。");

        if (options.ValueKind == JsonValueKind.Object)
        {
            if (OptString(options, "alternatingStress") is string altStr)
            {
                fOpts.ComputingAlternatingStressOption = altStr.Trim().ToLowerInvariant() switch
                {
                    "stress_intensity" or "intensity" or "tresca" => (int)swsFatigueAlternatingStressOption_e.swsFatigueAlternatingStressOption_StressIntensity,
                    "von_mises" or "equivalent" => (int)swsFatigueAlternatingStressOption_e.swsFatigueAlternatingStressOption_EquivalentStress,
                    "max_principal" or "p1" => (int)swsFatigueAlternatingStressOption_e.swsFatigueAlternatingStressOption_MaxAbsPrincipal,
                    _ => throw new ArgumentException($"不支持的 alternatingStress \"{altStr}\"；支持 stress_intensity/von_mises/max_principal。")
                };
            }

            if (OptString(options, "meanStressCorrection") is string msc)
            {
                fOpts.MeanStressCorrectionOption = msc.Trim().ToLowerInvariant() switch
                {
                    "none" => (int)swsFatigueMeanStressCorrectionType_e.swsFatigueMeanStressCorrectionType_None,
                    "goodman" => (int)swsFatigueMeanStressCorrectionType_e.swsFatigueMeanStressCorrectionType_Goodman,
                    "gerber" => (int)swsFatigueMeanStressCorrectionType_e.swsFatigueMeanStressCorrectionType_Gerber,
                    "soderberg" => (int)swsFatigueMeanStressCorrectionType_e.swsFatigueMeanStressCorrectionType_Soderberg,
                    _ => throw new ArgumentException($"不支持的 meanStressCorrection \"{msc}\"；支持 none/goodman/gerber/soderberg。")
                };
            }

            if (OptionalDouble(options, "strengthReductionFactor") is double kf)
            {
                Need(kf is > 0.0 and <= 1.0, "strengthReductionFactor (Kf) 必须在 (0, 1] 范围内。");
                fOpts.FatigueStrengthReductionFactor = kf;
            }

            if (OptionalDouble(options, "infiniteLifeCycles") is double infCycles && infCycles > 0)
                fOpts.SetInfiniteLifeSettings2(true, infCycles);
        }

        bool clearExistingEvents = options.ValueKind == JsonValueKind.Object && OptBool(options, "replaceEvents", true);
        if (clearExistingEvents && options.ValueKind == JsonValueKind.Object && (options.TryGetProperty("events", out _) || options.TryGetProperty("sourceStudy", out _) || options.TryGetProperty("associatedStudy", out _)))
        {
            for (int i = fOpts.LoadingEventCount - 1; i >= 0; i--)
            {
                var oldEv = fOpts.GetFatigueEvent(i, out _);
                if (oldEv != null)
                {
                    try { fOpts.DeleteFatigueEvent(oldEv.Name); } catch { }
                }
            }
        }

        var assocStudies = new List<string>();
        var addedEvents = new List<object>();

        if (options.ValueKind == JsonValueKind.Object)
        {
            var eventElements = new List<JsonElement>();
            if (options.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in evArr.EnumerateArray()) eventElements.Add(el);
            }
            else if (OptString(options, "sourceStudy") != null || OptString(options, "associatedStudy") != null)
            {
                eventElements.Add(options);
            }

            bool autoSolveRef = OptBool(options, "autoSolveReferencedStudies", true);
            foreach (var evItem in eventElements)
            {
                string srcName = OptString(evItem, "sourceStudy") ?? OptString(evItem, "associatedStudy") ?? OptString(evItem, "studyName") ?? "";
                Need(!string.IsNullOrWhiteSpace(srcName), "疲劳事件必须指定已求解参考算例名称 sourceStudy。");
                var (srcIdx, srcStudy) = FindStudy(sm, srcName);

                if (autoSolveRef && SafeSteps(srcStudy.Results) <= 0)
                {
                    EnsureStudyMeshedAndSolved(sm, srcIdx, srcStudy);
                    var (fIdx, _) = FindStudy(sm, study.Name);
                    sm.ActiveStudy = fIdx;
                }

                double cycles = OptionalDouble(evItem, "cycles") ?? 100000.0;
                Need(cycles >= 1.0, "疲劳事件 cycles 必须 >= 1。");
                double scaleFactor = OptionalDouble(evItem, "scaleFactor") ?? OptionalDouble(evItem, "scale") ?? 1.0;
                Need(scaleFactor != 0.0, "疲劳事件 scaleFactor 不能为 0。");
                int assocStep = OptionalInt(evItem, "step") ?? 1;

                double? loadRatio = OptionalDouble(evItem, "loadRatio") ?? OptionalDouble(evItem, "stressRatio");
                string? loadingTypeStr = OptString(evItem, "loadingType");
                int loadingTypeCode;
                double ratioToApply = -1.0;

                if (!string.IsNullOrWhiteSpace(loadingTypeStr))
                {
                    loadingTypeCode = loadingTypeStr!.Trim().ToLowerInvariant() switch
                    {
                        "fully_reversed" or "reversed" => (int)swsFatigueLoadingType_e.swsFatigueLoadingType_FullyReversed,
                        "zero_based" or "zero" => (int)swsFatigueLoadingType_e.swsFatigueLoadingType_ZeroBased,
                        "loading_ratio" or "ratio" => (int)swsFatigueLoadingType_e.swsFatigueLoadingType_LoadingRatio,
                        _ => throw new ArgumentException($"不支持的疲劳载荷类型 \"{loadingTypeStr}\"；支持 fully_reversed/zero_based/loading_ratio。")
                    };
                    if (loadingTypeCode == (int)swsFatigueLoadingType_e.swsFatigueLoadingType_LoadingRatio)
                        ratioToApply = loadRatio ?? -0.5;
                    else if (loadingTypeCode == (int)swsFatigueLoadingType_e.swsFatigueLoadingType_ZeroBased)
                        ratioToApply = 0.0;
                }
                else if (loadRatio.HasValue)
                {
                    if (Math.Abs(loadRatio.Value - (-1.0)) < 1e-9)
                    {
                        loadingTypeCode = (int)swsFatigueLoadingType_e.swsFatigueLoadingType_FullyReversed;
                        ratioToApply = -1.0;
                    }
                    else if (Math.Abs(loadRatio.Value) < 1e-9)
                    {
                        loadingTypeCode = (int)swsFatigueLoadingType_e.swsFatigueLoadingType_ZeroBased;
                        ratioToApply = 0.0;
                    }
                    else
                    {
                        loadingTypeCode = (int)swsFatigueLoadingType_e.swsFatigueLoadingType_LoadingRatio;
                        ratioToApply = loadRatio.Value;
                    }
                }
                else
                {
                    loadingTypeCode = (int)swsFatigueLoadingType_e.swsFatigueLoadingType_FullyReversed;
                    ratioToApply = -1.0;
                }

                var cwEv = fOpts.AddFatigueEventForConstantAmplitude(srcStudy.Name, scaleFactor, assocStep, out int addEvErr);
                if (addEvErr != 0 || cwEv == null)
                    throw new InvalidOperationException($"添加恒幅疲劳事件（关联算例 \"{srcStudy.Name}\"）失败：{EnumLabel<swsFatigueEventEndEditError_e>(addEvErr)}。");

                cwEv.FatigueEventBeginEdit();
                cwEv.Cycles2 = cycles;
                if (cycles <= int.MaxValue) cwEv.Cycles = (int)Math.Round(cycles);
                cwEv.LoadingType = loadingTypeCode;
                if (loadingTypeCode == (int)swsFatigueLoadingType_e.swsFatigueLoadingType_LoadingRatio)
                    cwEv.LoadingRatio = ratioToApply;
                int evEndErr = cwEv.FatigueEventEndEdit();
                if (evEndErr != 0)
                    throw new InvalidOperationException($"保存疲劳事件 \"{cwEv.Name}\" 失败：{EnumLabel<swsFatigueEventEndEditError_e>(evEndErr)}。");

                if (!assocStudies.Contains(srcStudy.Name, StringComparer.Ordinal))
                    assocStudies.Add(srcStudy.Name);

                addedEvents.Add(new
                {
                    name = cwEv.Name,
                    sourceStudy = srcStudy.Name,
                    cycles,
                    scaleFactor,
                    step = assocStep,
                    loadingType = EnumLabel<swsFatigueLoadingType_e>(loadingTypeCode),
                    loadRatio = ratioToApply
                });
            }
        }

        // 配置或自动推导 S-N 曲线
        string snSource = "elastic_modulus_asme_carbon";
        double snRatio = -1.0;
        FatigueSnPoint[]? customPoints = null;

        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("snCurve", out var snEl) && snEl.ValueKind == JsonValueKind.Object)
        {
            snSource = (OptString(snEl, "source") ?? OptString(snEl, "mode") ?? "elastic_modulus").Trim().ToLowerInvariant();
            snRatio = OptionalDouble(snEl, "stressRatio") ?? -1.0;
            if (snEl.TryGetProperty("points", out var ptsEl) && ptsEl.ValueKind == JsonValueKind.Array && ptsEl.GetArrayLength() >= 2)
            {
                customPoints = ParseFatigueSnPoints(ptsEl);
                snSource = "custom";
            }
        }

        var fatigueRecord = new FatigueConfigRecord(assocStudies.ToArray(), snSource, snRatio, customPoints);
        fatigueConfigs[(documentId, study.Name)] = fatigueRecord;

        object? snApplied = ApplyFatigueSnCurveToStudyBodies(sm, study, fatigueRecord);

        return new
        {
            options = DescribeFatigueOptions(study, documentId),
            addedEvents,
            snCurve = snApplied
        };
    }

    static FatigueSnPoint[] ParseFatigueSnPoints(JsonElement ptsEl)
    {
        var list = new List<FatigueSnPoint>();
        foreach (var p in ptsEl.EnumerateArray())
        {
            if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
            {
                double c = p[0].GetDouble();
                double s = p[1].GetDouble();
                list.Add(new FatigueSnPoint(c, s));
            }
            else if (p.ValueKind == JsonValueKind.Object)
            {
                double c = RequiredDouble(p, "cycles");
                double s = OptionalDouble(p, "stressMpa") ?? RequiredDouble(p, "alternatingStressMpa");
                list.Add(new FatigueSnPoint(c, s));
            }
            else
            {
                throw new ArgumentException("snCurve.points 元素必须为 [cycles, stressMpa] 或 {cycles, stressMpa}。");
            }
        }
        Need(list.Count >= 2, "自定义 S-N 曲线至少需要 2 个数据点。");
        list.Sort((a, b) => a.Cycles.CompareTo(b.Cycles));
        for (int i = 1; i < list.Count; i++)
            Need(list[i].Cycles > list[i - 1].Cycles, "S-N 曲线 cycles 必须严格递增。");
        Need(list.All(x => x.Cycles > 0 && x.AlternatingStressMpa > 0), "S-N 曲线 cycles 与 stressMpa 必须大于 0。");
        return list.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object ApplyFatigueSnCurveToStudyBodies(ICWStudyManager sm, ICWStudy targetStudy, FatigueConfigRecord cfg)
    {
        var bodies = CollectTargetBodies(targetStudy, null);
        ICWStudy? fallbackAssoc = null;
        if (cfg.AssociatedStudies.Length > 0 && TryFindStudy(sm, cfg.AssociatedStudies[0], out _, out var found))
            fallbackAssoc = found;
        var assocBodies = fallbackAssoc != null ? CollectTargetBodies(fallbackAssoc, null) : [];

        var updated = new List<object>();
        for (int i = 0; i < bodies.Count; i++)
        {
            var (compName, cwBody) = bodies[i];
            CWMaterial? mat = null;
            try { mat = cwBody.GetSolidBodyMaterial(); } catch { }
            if (mat == null && i < assocBodies.Count)
            {
                try { mat = assocBodies[i].body.GetSolidBodyMaterial(); } catch { }
            }
            mat ??= cwBody.GetDefaultMaterial();
            if (mat == null) continue;

            ConfigureMaterialSnCurveObject(mat, cfg);
            int mErr = cwBody.SetSolidBodyMaterial(mat);
            updated.Add(new
            {
                component = compName,
                body = cwBody.SolidBodyName,
                material = mat.MaterialName,
                snCurveSource = EnumLabel<swsMaterialSNCurveSource_e>(mat.SNCurveSource),
                setMaterialError = mErr
            });
        }

        return new
        {
            mode = cfg.SnSource,
            stressRatio = cfg.StressRatio,
            pointCount = cfg.CustomPoints?.Length ?? 0,
            bodies = updated
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ConfigureMaterialSnCurveObject(CWMaterial mat, FatigueConfigRecord cfg)
    {
        if (cfg.CustomPoints is { Length: >= 2 })
        {
            mat.MaterialUnits = (int)swsUnit_e.swsUnitSI; // SI: Pa
            mat.SNCurveSource = (int)swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceUserDefined;

            // 格式 1: [n, cycles1, stress1_Pa, cycles2, stress2_Pa, ...]
            var withCount = new double[1 + cfg.CustomPoints.Length * 2];
            withCount[0] = cfg.CustomPoints.Length;
            for (int i = 0; i < cfg.CustomPoints.Length; i++)
            {
                withCount[1 + i * 2] = cfg.CustomPoints[i].Cycles;
                withCount[2 + i * 2] = cfg.CustomPoints[i].AlternatingStressMpa * 1e6;
            }
            mat.SetFatigueSNCurve(0, cfg.StressRatio, withCount, out int snErr);

            if (snErr != 0)
            {
                // 格式 2 兜底: [cycles1, stress1_Pa, cycles2, stress2_Pa, ...]
                var flat = new double[cfg.CustomPoints.Length * 2];
                for (int i = 0; i < cfg.CustomPoints.Length; i++)
                {
                    flat[i * 2] = cfg.CustomPoints[i].Cycles;
                    flat[i * 2 + 1] = cfg.CustomPoints[i].AlternatingStressMpa * 1e6;
                }
                mat.SetFatigueSNCurve(0, cfg.StressRatio, flat, out snErr);
            }
            Need(snErr == 0, $"设置自定义 S-N 曲线失败：{EnumLabel<swsMaterialFatigueSNCurveError_e>(snErr)}。");
            return;
        }

        string mName = (mat.MaterialName ?? "").ToLowerInvariant();
        string src = (cfg.SnSource ?? "").ToLowerInvariant();
        if (src.Contains("austen") || (!src.Contains("carbon") && (mName.Contains("304") || mName.Contains("316") || mName.Contains("austen"))))
            mat.SNCurveSource = (int)swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceASMEAustenticSteel;
        else
            mat.SNCurveSource = (int)swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceASMECarbonSteel;
    }

    // =========================================================================
    // 5. 压力容器设计 (Pressure Vessel)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigurePressureVesselStudy(IModelDoc2 doc, string documentId, ICWStudyManager sm, ICWStudy study, JsonElement options)
    {
        Need(options.ValueKind == JsonValueKind.Object, "pressure_vessel 模式必须提供 options（包含 combinations 数组）。");
        string comboTypeStr = (OptString(options, "combinationType") ?? OptString(options, "method") ?? "linear").Trim().ToLowerInvariant();
        int comboCode = comboTypeStr switch
        {
            "linear" => (int)swsPVResultCombinationType_e.swsPVResultCombinationType_Linear,
            "srss" => (int)swsPVResultCombinationType_e.swsPVResultCombinationType_SRSS,
            _ => throw new ArgumentException($"不支持的压力容器组合方式 \"{comboTypeStr}\"；支持 linear/srss。")
        };

        Need(options.TryGetProperty("combinations", out var combEl) && combEl.ValueKind == JsonValueKind.Array,
            "pressure_vessel.options 必须包含 combinations 数组（至少 2 个已求解静力算例及系数）。");

        var items = new List<PressureVesselComboItem>();
        foreach (var el in combEl.EnumerateArray())
        {
            string sName = OptString(el, "studyName") ?? OptString(el, "study") ?? "";
            double factor = OptionalDouble(el, "factor") ?? OptionalDouble(el, "coefficient") ?? 1.0;
            Need(!string.IsNullOrWhiteSpace(sName), "combinations 每项必须指定 studyName。");
            Need(double.IsFinite(factor) && Math.Abs(factor) > 0, $"combinations 算例 \"{sName}\" 的组合系数 factor 不能为 0。");
            items.Add(new PressureVesselComboItem(sName, factor));
        }
        Need(items.Count >= 2, "压力容器设计至少需要组合 2 个已求解的静力算例（SOLIDWORKS 限制）。");

        bool autoSolve = OptBool(options, "autoSolveStaticStudies", true);
        var resolvedStudies = new List<(int idx, ICWStudy st)>();
        foreach (var item in items)
        {
            var found = FindStudy(sm, item.StudyName);
            Need(found.study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic,
                $"压力容器组合算例 \"{item.StudyName}\" 必须为静应力分析（static）。");
            resolvedStudies.Add(found);
        }

        if (autoSolve)
        {
            EnsureCompatibleStaticStudiesSolved(sm, resolvedStudies);
            var (pvIdx, _) = FindStudy(sm, study.Name);
            sm.ActiveStudy = pvIdx;
        }

        // cosworks.dll 中 CCWStudy::SetResultCombinationSetup 按 SAFEARRAY(VARIANT) 24 字节步长读取系数与算例名，必须传 object[]
        object[] factors = items.Select(x => (object)x.Factor).ToArray();
        object[] names = items.Select(x => (object)x.StudyName).ToArray();

        int pvErr = study.SetResultCombinationSetup(comboCode, items.Count, factors, names);
        if (pvErr == (int)swsPVResultCombinationError_e.swsPVResultCombinationError_CombineIncompatibleMesh)
        {
            SynchronizeStaticMeshesAndResolve(sm, resolvedStudies);
            var (pvIdx, _) = FindStudy(sm, study.Name);
            sm.ActiveStudy = pvIdx;
            pvErr = study.SetResultCombinationSetup(comboCode, items.Count, factors, names);
        }
        if (pvErr != 0)
            throw new InvalidOperationException($"配置压力容器线性组合失败：{EnumLabel<swsPVResultCombinationError_e>(pvErr)}。");

        double[]? sclP1 = null;
        double[]? sclP2 = null;
        int sclPts = 12;
        if (options.TryGetProperty("sclLine", out var sclEl) && sclEl.ValueKind == JsonValueKind.Object)
        {
            if (sclEl.TryGetProperty("point1Mm", out _))
                sclP1 = ReadDoubleArray3(sclEl, "point1Mm", null);
            else if (OptString(sclEl, "vertex1") is string v1 && !string.IsNullOrWhiteSpace(v1) && ResolveLocalRawEntity(documentId, v1, "SCL 起点顶点") is IVertex vx1 && vx1.GetPoint() is double[] p1m && p1m.Length >= 3)
                sclP1 = [p1m[0] * 1000.0, p1m[1] * 1000.0, p1m[2] * 1000.0];

            if (sclEl.TryGetProperty("point2Mm", out _))
                sclP2 = ReadDoubleArray3(sclEl, "point2Mm", null);
            else if (OptString(sclEl, "vertex2") is string v2 && !string.IsNullOrWhiteSpace(v2) && ResolveLocalRawEntity(documentId, v2, "SCL 终点顶点") is IVertex vx2 && vx2.GetPoint() is double[] p2m && p2m.Length >= 3)
                sclP2 = [p2m[0] * 1000.0, p2m[1] * 1000.0, p2m[2] * 1000.0];

            sclPts = OptionalInt(sclEl, "intermediatePoints") ?? 12;
            Need(sclPts is >= 1 and <= 200, "sclLine.intermediatePoints 范围 1..200。");
        }

        var record = new PressureVesselConfigRecord(comboTypeStr, comboCode, items.ToArray(), sclP1, sclP2, sclPts);
        pressureVesselConfigs[(documentId, study.Name)] = record;

        return DescribePressureVesselOptions(study, documentId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void EnsureStudyMeshedAndSolved(ICWStudyManager sm, int idx, ICWStudy st)
    {
        sm.ActiveStudy = idx;
        var mesh = st.Mesh;
        if (mesh != null && (mesh.ElementCount <= 0 || mesh.IsMeshFailed2))
        {
            mesh.GetDefaultElementSizeAndTolerance((int)swsLinearUnit_e.swsLinearUnitMillimeters, out double defSize, out double defTol);
            int mErr = st.CreateMesh((int)swsLinearUnit_e.swsLinearUnitMillimeters, defSize, defTol);
            if (mErr != 0)
                throw new InvalidOperationException($"自动划分关联算例 \"{st.Name}\" 网格失败：{EnumLabel<swsStudyMeshError_e>(mErr)}。");
        }
        int rErr = st.RunAnalysis();
        if (rErr != 0)
            throw new InvalidOperationException($"自动求解关联算例 \"{st.Name}\" 失败：{DescribeRunError(rErr)}。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void EnsureCompatibleStaticStudiesSolved(ICWStudyManager sm, List<(int idx, ICWStudy st)> studies)
    {
        if (studies.Count == 0) return;
        var first = studies[0];
        if (SafeSteps(first.st.Results) <= 0)
            EnsureStudyMeshedAndSolved(sm, first.idx, first.st);

        for (int i = 1; i < studies.Count; i++)
        {
            var cur = studies[i];
            if (SafeSteps(cur.st.Results) <= 0)
            {
                sm.ActiveStudy = cur.idx;
                int copyErr = cur.st.CopyMeshFromStudy(first.st.Name);
                if (copyErr != 0 && (cur.st.Mesh == null || cur.st.Mesh.ElementCount <= 0))
                {
                    cur.st.Mesh!.GetDefaultElementSizeAndTolerance((int)swsLinearUnit_e.swsLinearUnitMillimeters, out double ds, out double dt);
                    cur.st.CreateMesh((int)swsLinearUnit_e.swsLinearUnitMillimeters, ds, dt);
                }
                int rErr = cur.st.RunAnalysis();
                if (rErr != 0)
                    throw new InvalidOperationException($"自动求解压力容器子算例 \"{cur.st.Name}\" 失败：{DescribeRunError(rErr)}。");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SynchronizeStaticMeshesAndResolve(ICWStudyManager sm, List<(int idx, ICWStudy st)> studies)
    {
        if (studies.Count < 2) return;
        var first = studies[0];
        EnsureStudyMeshedAndSolved(sm, first.idx, first.st);

        for (int i = 1; i < studies.Count; i++)
        {
            var cur = studies[i];
            sm.ActiveStudy = cur.idx;
            int copyErr = cur.st.CopyMeshFromStudy(first.st.Name);
            Need(copyErr == 0, $"同步压力容器算例 \"{cur.st.Name}\" 网格自 \"{first.st.Name}\" 失败：{EnumLabel<swsMeshCopyErrorCode_e>(copyErr)}。");
            int rErr = cur.st.RunAnalysis();
            Need(rErr == 0, $"同步网格后重算静力算例 \"{cur.st.Name}\" 失败：{DescribeRunError(rErr)}。");
        }
    }

    // =========================================================================
    // 6. 拓扑优化 (Topology Optimization)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureTopologyStudy(string documentId, ICWStudy study, JsonElement options)
    {
        var topoMgr = study.TopologyStudyManager
            ?? throw new InvalidOperationException("当前算例不支持 TopologyStudyManager。");

        string goalStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "goal") ?? "best_stiffness_to_weight")
            : "best_stiffness_to_weight";
        int goalCode = goalStr.Trim().ToLowerInvariant() switch
        {
            "best_stiffness_to_weight" or "maximize_stiffness" or "stiffness" => (int)swsTopologyStudyGoalType_e.swsTopologyGoalType_MaximizeStiffness,
            "minimize_max_displacement" or "minimize_displacement" => (int)swsTopologyStudyGoalType_e.swsTopologyGoalType_MinimizeMaximumDisplacement,
            "minimize_mass" => (int)swsTopologyStudyGoalType_e.swsTopologyGoalType_MinimizeMass,
            _ => throw new ArgumentException($"不支持的拓扑优化目标 \"{goalStr}\"；支持 best_stiffness_to_weight/minimize_max_displacement/minimize_mass。")
        };

        double? reduceMassPct = options.ValueKind == JsonValueKind.Object
            ? (OptionalDouble(options, "reduceMassPercentage") ?? OptionalDouble(options, "massReductionPercent"))
            : 30.0;
        double? targetMassKg = options.ValueKind == JsonValueKind.Object
            ? OptionalDouble(options, "targetMassKg")
            : null;
        double? maxStressMpa = options.ValueKind == JsonValueKind.Object ? OptionalDouble(options, "maxStressMpa") : null;
        double? maxDispMm = options.ValueKind == JsonValueKind.Object ? OptionalDouble(options, "maxDisplacementMm") : null;
        double? minFos = options.ValueKind == JsonValueKind.Object ? OptionalDouble(options, "minFactorOfSafety") : null;

        if (!reduceMassPct.HasValue && !targetMassKg.HasValue && goalCode == (int)swsTopologyStudyGoalType_e.swsTopologyGoalType_MaximizeStiffness)
            reduceMassPct = 30.0;

        var preservedNames = new List<string>();
        string? demoldName = null;
        string? symmetryName = null;
        string? thicknessName = null;

        topoMgr.BeginEdit();
        {
            int goalErr = topoMgr.CreateGoal(goalCode);
            Need(goalErr == 0, $"设置拓扑优化目标失败：{EnumLabel<swsTopologyStudyError_e>(goalErr)}。");

            if (reduceMassPct.HasValue || targetMassKg.HasValue)
            {
                // CreateGoal(0/1) 已自动创建唯一允许的质量约束（"质量约束 1" / "Mass Constraint 1"），仅 MinimizeMass(2) 需新建
                bool createMassFirst = goalCode == (int)swsTopologyStudyGoalType_e.swsTopologyGoalType_MinimizeMass;
                var mc = ResolveTopologyMassConstraint(topoMgr, createMassFirst);
                Need(mc != null, "无法获取或创建拓扑优化质量约束（ICWTopologyMassConstraint）。");
                mc!.BeginEdit();
                if (targetMassKg.HasValue)
                {
                    Need(targetMassKg.Value > 0, "targetMassKg 必须大于 0。");
                    mc.SetMassPreference((int)swsTopologyStudyMassConstraintOption_e.swsTopologyMassConstraintOption_AbsoluteValue);
                    mc.SetUnit((int)swsMassUnits_e.swsMassUnit_Kilogram);
                    mc.SetValue(targetMassKg.Value);
                }
                else if (reduceMassPct.HasValue)
                {
                    Need(reduceMassPct.Value is > 0.0 and < 100.0, "reduceMassPercentage 必须在 (0, 100) 百分比范围内（例如 30 表示减重 30%）。");
                    mc.SetMassPreference((int)swsTopologyStudyMassConstraintOption_e.swsTopologyMassConstraintOption_Percentage);
                    mc.SetValue(reduceMassPct.Value);
                }
                int mcEndErr = mc.EndEdit();
                Need(mcEndErr == 0, $"保存拓扑优化质量约束失败：{EnumLabel<swsTopologyStudy_MassConstraintErrors_e>(mcEndErr)}。");
            }

            if (maxStressMpa.HasValue)
            {
                Need(maxStressMpa.Value > 0, "maxStressMpa 必须大于 0。");
                var sc = topoMgr.CreateStressConstraint(out int scErr);
                Need(sc != null && scErr == 0, $"创建拓扑应力约束失败：{EnumLabel<swsTopologyStudyError_e>(scErr)}。");
                sc!.BeginEdit();
                sc.SetComponent((int)swsTopologyStudyStressComponentType_e.swsTopologyStressCompType_VONMises);
                sc.SetValuationPreference((int)swsTopologyStudyStressConstraintValuationOption_e.swsTopologyStressConstraintValuation_AbsValue);
                sc.SetComparator((int)swsTopologyStudyConstraintComparator_e.swsTopologyConstraintComparator_IsLessThan);
                sc.SetUnit((int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter);
                sc.SetValue(maxStressMpa.Value);
                int scEnd = sc.EndEdit();
                Need(scEnd == 0, $"保存拓扑应力约束失败：{EnumLabel<swsTopologyStudy_StressConstraintErrors_e>(scEnd)}。");
            }

            if (maxDispMm.HasValue)
            {
                Need(maxDispMm.Value > 0, "maxDisplacementMm 必须大于 0。");
                bool createDispFirst = goalCode != (int)swsTopologyStudyGoalType_e.swsTopologyGoalType_MinimizeMass;
                var dc = ResolveTopologyDisplacementConstraint(topoMgr, createDispFirst);
                Need(dc != null, "无法获取或创建拓扑位移约束（ICWTopologyDisplacementConstraint）。");
                dc!.BeginEdit();
                dc.SetComponent((int)swsTopologyStudyDisplacementComponentType_e.swsTopologyDisplacementCompType_URES);
                dc.SetValuationPreference((int)swsTopologyStudyDisplacementConstraintValuationOption_e.swsTopologyDisplacementConstraintValuation_AbsValue);
                dc.SetComparator((int)swsTopologyStudyConstraintComparator_e.swsTopologyConstraintComparator_IsLessThan);
                dc.SetUnit((int)swsLinearUnit_e.swsLinearUnitMillimeters);
                dc.SetValue(maxDispMm.Value);
                int dcEnd = dc.EndEdit();
                Need(dcEnd == 0, $"保存拓扑位移约束失败：{EnumLabel<swsTopologyStudy_DisplacementConstraintErrors_e>(dcEnd)}。");
            }

            if (minFos.HasValue)
            {
                Need(minFos.Value > 0, "minFactorOfSafety 必须大于 0。");
                var fc = topoMgr.CreateFactorOfSafetyConstraint(out int fcErr);
                Need(fc != null && fcErr == 0, $"创建拓扑安全系数约束失败：{EnumLabel<swsTopologyStudyError_e>(fcErr)}。");
                fc!.BeginEdit();
                fc.SetComponent((int)swsTopologyStudyFactorOfSafetyComponentType_e.swsTopologyFactorOfSafetyCompType_MaxVONMises);
                fc.SetComparator((int)swsTopologyStudyConstraintComparator_e.swsTopologyConstraintComparator_IsGreaterThan);
                fc.SetValue(minFos.Value);
                int fcEnd = fc.EndEdit();
                Need(fcEnd == 0, $"保存拓扑安全系数约束失败：{EnumLabel<swsTopologyStudy_FOSConstraintErrors_e>(fcEnd)}。");
            }

            // 制造控制 1: 保留区域 (Preserved Regions)
            if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("preservedRegions", out var prArr) && prArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var prItem in prArr.EnumerateArray())
                {
                    string[] faceHandles = prItem.TryGetProperty("faces", out _)
                        ? ReadStringArray(prItem, "faces")
                        : ReadStringArray(prItem, "entities");
                    var faces = ToDispatchArray(documentId, faceHandles, "拓扑保留区域面");
                    var prCtrl = topoMgr.CreatePreservedRegionControl(out int prErr);
                    Need(prErr == 0 && prCtrl != null, $"创建拓扑保留区域制造控制失败：{EnumLabel<swsTopologyStudyError_e>(prErr)}。");
                    prCtrl!.BeginEdit();
                    int selErr = prCtrl.SelectFaces(faces);
                    Need(selErr == 0, $"选择拓扑保留区域面失败：{EnumLabel<swsTopologyStudy_PreservedRegionErrors_e>(selErr)}。");
                    if (OptionalDouble(prItem, "depthMm") is double depthMm && depthMm > 0)
                    {
                        prCtrl.SetIncludeRegionDepth2(true);
                        prCtrl.SetAreaDepthUnit((int)swsLinearUnit_e.swsLinearUnitMillimeters);
                        prCtrl.SetAreaDepth(depthMm);
                    }
                    else
                    {
                        prCtrl.SetIncludeRegionDepth2(false);
                    }
                    if (OptString(prItem, "name") is string cname && !string.IsNullOrWhiteSpace(cname))
                        prCtrl.SetName(cname);
                    int prEnd = prCtrl.EndEdit();
                    Need(prEnd == 0, $"保存拓扑保留区域控制失败：{EnumLabel<swsTopologyStudy_PreservedRegionErrors_e>(prEnd)}。");
                    preservedNames.Add(prCtrl.GetName());
                }
            }

            // 制造控制 2: 脱模方向控制 (Demold Control)
            if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("demoldControl", out var dmEl) && dmEl.ValueKind == JsonValueKind.Object)
            {
                var dmCtrl = topoMgr.CreateDemoldControl(out int dmErr);
                Need(dmErr == 0 && dmCtrl != null, $"创建脱模制造控制失败：{EnumLabel<swsTopologyStudyError_e>(dmErr)}。");
                dmCtrl!.BeginEdit();
                bool stampingFlag = OptBool(dmEl, "stamping", false);
                string dmMode = (OptString(dmEl, "type") ?? OptString(dmEl, "directionOption") ?? (stampingFlag ? "stamping" : "pull_direction")).Trim().ToLowerInvariant();
                int dmDirCode = dmMode switch
                {
                    "mid_plane" or "two_direction" => (int)swsTopologyDemoldDirectionOption_e.swsTopologyDemoldDirection_TwoDirectionMidPlane,
                    "pull_direction" or "single" => (int)swsTopologyDemoldDirectionOption_e.swsTopologyDemoldDirection_PullDirectionOnly,
                    "stamping" => (int)swsTopologyDemoldDirectionOption_e.swsTopologyDemoldDirection_Stamping,
                    _ => throw new ArgumentException($"不支持的脱模类型 \"{dmMode}\"；支持 pull_direction/mid_plane/stamping。")
                };
                dmCtrl.SelectDemoldDirection(dmDirCode);
                string? planeHandle = OptString(dmEl, "plane");
                string? edgeHandle = OptString(dmEl, "pullEdge");
                if (OptString(dmEl, "pullDirectionEntity") is string dirEnt && !string.IsNullOrWhiteSpace(dirEnt))
                {
                    var rawEnt = ResolveLocalRawEntity(documentId, dirEnt, "脱模拔模方向实体");
                    if (rawEnt is IRefPlane or IFace2 && string.IsNullOrWhiteSpace(planeHandle)) planeHandle = dirEnt;
                    else if (string.IsNullOrWhiteSpace(edgeHandle)) edgeHandle = dirEnt;
                }

                if (!string.IsNullOrWhiteSpace(planeHandle))
                {
                    dmCtrl.SetAutoDetermineCentralMidPlane2(false);
                    dmCtrl.SelectPlaneForDirection(ResolveLocalRawEntity(documentId, planeHandle!, "脱模分型面"));
                }
                else if (dmDirCode == (int)swsTopologyDemoldDirectionOption_e.swsTopologyDemoldDirection_TwoDirectionMidPlane)
                {
                    dmCtrl.SetAutoDetermineCentralMidPlane2(OptBool(dmEl, "autoMidPlane", true));
                }

                if (!string.IsNullOrWhiteSpace(edgeHandle))
                    dmCtrl.SelectEdgeForPullDirection(ResolveLocalRawEntity(documentId, edgeHandle!, "脱模拔模方向边"));

                if ((dmEl.TryGetProperty("reverse", out var rv) || dmEl.TryGetProperty("reversePull", out rv)) && rv.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    dmCtrl.SetReverseDirection2(rv.GetBoolean());

                int dmEnd = dmCtrl.EndEdit();
                Need(dmEnd == 0, $"保存脱模制造控制失败：{EnumLabel<swsTopologyStudy_DemoldControlErrors_e>(dmEnd)}。");
                demoldName = dmCtrl.GetName();
            }

            // 制造控制 3: 对称制造控制 (Symmetry Control)
            if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("symmetryControl", out var symEl) && symEl.ValueKind == JsonValueKind.Object)
            {
                var symCtrl = topoMgr.CreateSymmetryControl(out int symErr);
                Need(symErr == 0 && symCtrl != null, $"创建对称制造控制失败：{EnumLabel<swsTopologyStudyError_e>(symErr)}。");
                symCtrl!.BeginEdit();
                string symType = (OptString(symEl, "type") ?? "half").Trim().ToLowerInvariant();
                int symCode = symType switch
                {
                    "half" => (int)swsTopologySymmetryControlOption_e.swsTopologySymmetryControlType_HalfSymmetry,
                    "quarter" => (int)swsTopologySymmetryControlOption_e.swsTopologySymmetryControlType_QuarterSymmetry,
                    "eighth" or "one_eighth" => (int)swsTopologySymmetryControlOption_e.swsTopologySymmetryControlType_OneEighthSymmetry,
                    _ => throw new ArgumentException($"不支持的对称控制类型 \"{symType}\"；支持 half/quarter/eighth。")
                };
                symCtrl.SelectSymmetryType(symCode);
                string[] planes = symEl.TryGetProperty("planes", out _)
                    ? ReadStringArray(symEl, "planes")
                    : (OptString(symEl, "planeEntity") ?? OptString(symEl, "plane")) is string sp && !string.IsNullOrWhiteSpace(sp) ? [sp] : [];
                if (planes.Length >= 1) symCtrl.SelectFirstSymmetryPlane(ResolveLocalRawEntity(documentId, planes[0], "第一对称基准面"));
                if (planes.Length >= 2) symCtrl.SelectSecondSymmetryPlane(ResolveLocalRawEntity(documentId, planes[1], "第二对称基准面"));
                if (planes.Length >= 3) symCtrl.SelectThirdSymmetryPlane(ResolveLocalRawEntity(documentId, planes[2], "第三对称基准面"));
                int symEnd = symCtrl.EndEdit();
                Need(symEnd == 0, $"保存对称制造控制失败：{EnumLabel<swsTopologyStudy_SymmetryControlErrors_e>(symEnd)}。");
                symmetryName = symCtrl.GetName();
            }

            // 制造控制 4: 最小/最大壁厚控制 (Thickness Control)
            if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("thicknessControl", out var thEl) && thEl.ValueKind == JsonValueKind.Object)
            {
                var thCtrl = topoMgr.CreateThicknessControl(out int thErr);
                Need(thErr == 0 && thCtrl != null, $"创建壁厚制造控制失败：{EnumLabel<swsTopologyStudyError_e>(thErr)}。");
                thCtrl!.BeginEdit();
                if ((OptionalDouble(thEl, "minThicknessMm") ?? OptionalDouble(thEl, "minMm")) is double minT && minT > 0)
                {
                    thCtrl.SetIncludeMinMemberThickness2(true);
                    thCtrl.SetMinimumMemberThicknessUnit((int)swsLinearUnit_e.swsLinearUnitMillimeters);
                    thCtrl.SetMinimumMemberThickness(minT);
                }
                if ((OptionalDouble(thEl, "maxThicknessMm") ?? OptionalDouble(thEl, "maxMm")) is double maxT && maxT > 0)
                {
                    thCtrl.SetIncludeMaxMemberThickness2(true);
                    thCtrl.SetMaxMemberThicknessUnit((int)swsLinearUnit_e.swsLinearUnitMillimeters);
                    thCtrl.SetMaxMemberThickness(maxT);
                }
                int thEnd = thCtrl.EndEdit();
                Need(thEnd == 0, $"保存壁厚制造控制失败：{EnumLabel<swsTopologyStudy_ThicknessControlErrors_e>(thEnd)}。");
                thicknessName = thCtrl.GetName();
            }

            // 确保粘滞错误码归零后仅在正常配置路径提交 EndEdit；发生异常时不再强行提交半成品。
            topoMgr.BeginEdit();
            int topoEndErr = topoMgr.EndEdit();
            Need(topoEndErr == 0, $"提交拓扑优化目标与约束失败：{EnumLabel<swsTopologyStudyError_e>(topoEndErr)}。");
        }

        // 拓扑算例求解控制 (迭代上限与默认保留载荷/夹具区域)
        var topoOpts = study.TopologyStudyOptions;
        if (topoOpts != null && options.ValueKind == JsonValueKind.Object)
        {
            if (OptionalInt(options, "maxIterations") is int maxIter && maxIter >= 1)
            {
                topoOpts.SetIterationOption((int)swsTopologyIterationOption_e.IterationOption_UserDef);
                topoOpts.SetIterationLimit(maxIter);
            }
            if (OptBool(options, "preserveLoadAndFixtureRegions", true))
            {
                try { topoOpts.SetPreservedRegionSetting((int)swsTopologyPreservedRegionOption_e.PreservedRegion_LoadsAndFixtures); } catch { }
            }
        }

        var topoRecord = new TopologyConfigRecord(
            goalStr,
            reduceMassPct,
            targetMassKg,
            maxStressMpa,
            maxDispMm,
            minFos,
            preservedNames.ToArray(),
            demoldName,
            symmetryName,
            thicknessName);
        topologyConfigs[(documentId, study.Name)] = topoRecord;

        return DescribeTopologyOptions(study, documentId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ICWTopologyMassConstraint? ResolveTopologyMassConstraint(ICWTopologyStudyManager topoMgr, bool createFirst)
    {
        if (createFirst)
        {
            var created = topoMgr.CreateMassConstraint(out int cErr);
            if (created != null && cErr == 0) return created;
            topoMgr.BeginEdit(); // 重置探测粘滞错误码
        }

        string lang = "";
        try { lang = App.GetCurrentLanguage() ?? ""; } catch { }
        bool zhFirst = lang.Contains("chinese", StringComparison.OrdinalIgnoreCase);

        string[] candidates = zhFirst
            ? ["质量约束 1", "Mass Constraint 1", "质量约束 2", "Mass Constraint 2", "质量约束-1", "Mass Constraint-1"]
            : ["Mass Constraint 1", "质量约束 1", "Mass Constraint 2", "质量约束 2", "Mass Constraint-1", "质量约束-1"];

        foreach (var name in candidates)
        {
            var found = topoMgr.GetMassConstraint(name, out int gErr);
            if (found != null && gErr == 0)
            {
                topoMgr.BeginEdit(); // 清除前序语言候选未命中留下的粘滞错误码 9
                return found;
            }
        }

        topoMgr.BeginEdit();
        if (!createFirst)
        {
            var fallback = topoMgr.CreateMassConstraint(out int fbErr);
            if (fallback != null && fbErr == 0) return fallback;
            topoMgr.BeginEdit();
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ICWTopologyDisplacementConstraint? ResolveTopologyDisplacementConstraint(ICWTopologyStudyManager topoMgr, bool createFirst)
    {
        if (createFirst)
        {
            var created = topoMgr.CreateDisplacementConstraint(out int cErr);
            if (created != null && cErr == 0) return created;
            topoMgr.BeginEdit();
        }

        string lang = "";
        try { lang = App.GetCurrentLanguage() ?? ""; } catch { }
        bool zhFirst = lang.Contains("chinese", StringComparison.OrdinalIgnoreCase);

        string[] candidates = zhFirst
            ? ["位移约束 1", "Displacement Constraint 1", "位移约束 2", "Displacement Constraint 2"]
            : ["Displacement Constraint 1", "位移约束 1", "Displacement Constraint 2", "位移约束 2"];

        foreach (var name in candidates)
        {
            var found = topoMgr.GetDisplacementConstraint(name, out int gErr);
            if (found != null && gErr == 0)
            {
                topoMgr.BeginEdit();
                return found;
            }
        }

        topoMgr.BeginEdit();
        if (!createFirst)
        {
            var fallback = topoMgr.CreateDisplacementConstraint(out int fbErr);
            if (fallback != null && fbErr == 0) return fallback;
            topoMgr.BeginEdit();
        }
        return null;
    }

    // =========================================================================
    // 7. 设计参数优化 (Design Parameter Optimization)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object HandleOptimizationWorkflow(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        string studyName,
        string act,
        string meshType,
        JsonElement material,
        JsonElement restraints,
        JsonElement loads,
        JsonElement options,
        double? elementSizeMm,
        double? toleranceMm,
        string quality,
        bool solve,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        string? activatePlot)
    {
        if (act is "setup" or "create" or "configure" or "setup_and_run")
        {
            Need(options.ValueKind == JsonValueKind.Object, "optimization 模式必须提供 options（包含 variables、constraints、objective）。");

            string? requestedBase = OptString(options, "baseStudyName") ?? OptString(options, "referenceStudy");
            ICWStudy baseStudy;
            int baseIdx;

            if (!string.IsNullOrWhiteSpace(requestedBase))
            {
                (baseIdx, baseStudy) = FindStudy(sm, requestedBase!);
            }
            else if (TryFindStudy(sm, studyName, out int existIdx, out var existStudy) && existStudy != null)
            {
                baseIdx = existIdx;
                baseStudy = existStudy;
            }
            else
            {
                int meshCode = ParseMeshType(meshType);
                int sErr;
                var created = meshCode == (int)swsMeshType_e.swsMeshTypeSolid
                    ? sm.CreateNewStudy3(studyName, (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic, 0, out sErr)
                    : sm.CreateNewStudy(studyName, (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic, meshCode, out sErr);
                if (sErr != 0 || created == null)
                    throw new InvalidOperationException($"创建参数优化基准算例 \"{studyName}\" 失败：{EnumLabel<swsStudyError_e>(sErr)}。");
                (baseIdx, baseStudy) = FindStudy(sm, created.Name);
            }

            sm.ActiveStudy = baseIdx;
            if (material.ValueKind == JsonValueKind.Object)
                ApplyStudyMaterial(doc, baseStudy, material);
            if (restraints.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in restraints.EnumerateArray())
                    AddStudyRestraint(documentId, baseStudy, r);
            }
            if (loads.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in loads.EnumerateArray())
                    AddStudyLoad(documentId, baseStudy, l);
            }

            var rec = BuildOptimizationStudyRecord(doc, documentId, studyName, baseStudy.Name, options, elementSizeMm, toleranceMm, quality);
            optimizationRecords[(documentId, studyName)] = rec;
            if (!string.Equals(studyName, baseStudy.Name, StringComparison.Ordinal))
                optimizationRecords[(documentId, baseStudy.Name)] = rec;

            if (act != "setup_and_run")
            {
                return new
                {
                    action = act,
                    mode = "optimization",
                    studyName,
                    baseStudyName = baseStudy.Name,
                    configured = DescribeOptimizationRecord(rec),
                    study = DescribeStudy(doc, documentId, sm, baseIdx, baseStudy)
                };
            }

            var runPayload = ExecuteOptimizationIterations(doc, documentId, sm, rec, elementSizeMm, toleranceMm, quality);
            return new
            {
                action = act,
                mode = "optimization",
                studyName,
                baseStudyName = baseStudy.Name,
                configured = DescribeOptimizationRecord(rec),
                run = runPayload,
                results = BuildOptimizationResultsObject(rec)
            };
        }

        if (!optimizationRecords.TryGetValue((documentId, studyName), out var existingRec))
            throw new ArgumentException($"未找到设计参数优化记录 \"{studyName}\"；请先调用 sw_simulation_advanced(mode=\"optimization\", action=\"setup\")。");

        if (act == "run")
        {
            if (!solve)
                return new { studyName, mode = "optimization", solved = false, configured = DescribeOptimizationRecord(existingRec) };
            return ExecuteOptimizationIterations(doc, documentId, sm, existingRec, elementSizeMm, toleranceMm, quality);
        }

        // act == "results"
        Need(existingRec.Executed, $"参数优化 \"{studyName}\" 尚未运行，请先调用 action=\"run\"。");
        object? baseStudyResults = null;
        if (TryFindStudy(sm, existingRec.BaseStudyName, out int bIdx, out var bSt) && bSt?.Results is ICWResults bRes)
        {
            sm.ActiveStudy = bIdx;
            baseStudyResults = BuildFullAdvancedResultsResponse(doc, documentId, sm, bIdx, bSt, bRes, step, stressComponent, displacementComponent, fosCriterion, activatePlot);
        }
        return new
        {
            studyName,
            mode = "optimization",
            baseStudyName = existingRec.BaseStudyName,
            optimization = BuildOptimizationResultsObject(existingRec),
            optimalBaselineResults = baseStudyResults
        };
    }

    OptimizationStudyRecord BuildOptimizationStudyRecord(
        IModelDoc2 doc,
        string documentId,
        string studyName,
        string baseStudyName,
        JsonElement options,
        double? elementSizeMm,
        double? toleranceMm,
        string quality)
    {
        Need(options.TryGetProperty("variables", out var varArr) && varArr.ValueKind == JsonValueKind.Array && varArr.GetArrayLength() >= 1,
            "optimization.options 必须提供非空 variables 数组（设计尺寸变量）。");

        var vars = new List<OptimizationVariableSpec>();
        foreach (var vEl in varArr.EnumerateArray())
        {
            string rawName = OptString(vEl, "name") ?? OptString(vEl, "dimension") ?? OptString(vEl, "handle") ?? "";
            Need(!string.IsNullOrWhiteSpace(rawName), "variables 每项必须提供尺寸名称 name（如 D1@草图1）或句柄 handle。");
            var dim = ResolveDrivingDimension(doc, documentId, rawName);
            string unit = (OptString(vEl, "unit") ?? (dim.GetType() == 1 ? "deg" : "mm")).Trim().ToLowerInvariant();
            CheckDimensionUnit(dim, unit);

            double currentVal = SystemValueToUserUnit(dim.SystemValue, unit);
            double[]? discrete = null;
            double minVal;
            double maxVal;
            int samples;

            if (vEl.TryGetProperty("values", out var discEl) && discEl.ValueKind == JsonValueKind.Array && discEl.GetArrayLength() >= 1)
            {
                discrete = discEl.EnumerateArray().Select(x => x.GetDouble()).ToArray();
                Need(discrete.All(double.IsFinite), "variables.values 元素必须是有限数值。");
                minVal = discrete.Min();
                maxVal = discrete.Max();
                samples = discrete.Length;
            }
            else
            {
                minVal = OptionalDouble(vEl, "minMm") ?? OptionalDouble(vEl, "min") ?? throw new ArgumentException($"设计变量 \"{rawName}\" 必须提供 minMm（或 min）。");
                maxVal = OptionalDouble(vEl, "maxMm") ?? OptionalDouble(vEl, "max") ?? throw new ArgumentException($"设计变量 \"{rawName}\" 必须提供 maxMm（或 max）。");
                Need(maxVal >= minVal, $"设计变量 \"{rawName}\" 必须满足 maxMm >= minMm。");
                if ((OptionalDouble(vEl, "stepMm") ?? OptionalDouble(vEl, "step")) is double stepVal && stepVal > 0)
                {
                    var pts = new List<double>();
                    for (double x = minVal; x <= maxVal + 1e-9; x += stepVal)
                        pts.Add(Math.Min(x, maxVal));
                    if (Math.Abs(pts[^1] - maxVal) > 1e-7) pts.Add(maxVal);
                    discrete = pts.ToArray();
                    samples = discrete.Length;
                }
                else
                {
                    samples = OptionalInt(vEl, "samples") ?? OptionalInt(vEl, "steps") ?? 5;
                    Need(samples is >= 2 and <= 50, $"设计变量 \"{rawName}\" 的采样点数 samples 范围 2..50。");
                }
            }

            if (unit is "mm" or "m") Need(minVal > 0, $"线性设计变量 \"{rawName}\" 的下限必须大于 0。");

            vars.Add(new OptimizationVariableSpec(
                rawName,
                dim.FullName,
                LocalDimensionName(dim),
                unit,
                currentVal,
                minVal,
                maxVal,
                samples,
                discrete));
        }

        var constraints = new List<OptimizationConstraintSpec>();
        if (options.TryGetProperty("constraints", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var cEl in cArr.EnumerateArray())
            {
                string metric = NormalizeOptMetric(OptString(cEl, "metric") ?? OptString(cEl, "type") ?? "von_mises_stress");
                string comp = NormalizeOptComparator(OptString(cEl, "comparator") ?? OptString(cEl, "operator") ?? DefaultComparatorForMetric(metric));
                double limit = OptionalDouble(cEl, "limit") ?? OptionalDouble(cEl, "max") ?? OptionalDouble(cEl, "min") ?? OptionalDouble(cEl, "value")
                    ?? throw new ArgumentException($"约束 \"{metric}\" 必须指定 limit（或 max/min）。");
                constraints.Add(new OptimizationConstraintSpec(
                    metric,
                    comp,
                    limit,
                    OptString(cEl, "stressComponent"),
                    OptString(cEl, "displacementComponent"),
                    OptString(cEl, "fosCriterion")));
            }
        }

        string objMetric = "mass";
        string objGoal = "minimize";
        double? objTarget = null;
        if (options.TryGetProperty("objective", out var objEl))
        {
            if (objEl.ValueKind == JsonValueKind.String)
            {
                string s = objEl.GetString()!.Trim().ToLowerInvariant();
                if (s.Contains("stress")) objMetric = "von_mises_stress";
                else if (s.Contains("disp")) objMetric = "displacement";
                else if (s.Contains("freq")) { objMetric = "frequency"; objGoal = "maximize"; }
                else if (s.Contains("fos")) { objMetric = "factor_of_safety"; objGoal = "maximize"; }
            }
            else if (objEl.ValueKind == JsonValueKind.Object)
            {
                objMetric = NormalizeOptMetric(OptString(objEl, "metric") ?? OptString(objEl, "type") ?? "mass");
                objGoal = (OptString(objEl, "goal") ?? OptString(objEl, "direction") ?? "minimize").Trim().ToLowerInvariant() switch
                {
                    "minimize" or "min" => "minimize",
                    "maximize" or "max" => "maximize",
                    "target" or "is_close_to" => "target",
                    _ => throw new ArgumentException("objective.goal 支持 minimize/maximize/target。")
                };
                objTarget = OptionalDouble(objEl, "target");
            }
        }

        return new OptimizationStudyRecord
        {
            StudyName = studyName,
            BaseStudyName = baseStudyName,
            ObjectiveMetric = objMetric,
            ObjectiveGoal = objGoal,
            ObjectiveTarget = objTarget,
            ApplyOptimal = OptBool(options, "applyOptimal", true),
            ElementSizeMm = elementSizeMm ?? OptionalDouble(options, "elementSizeMm"),
            ToleranceMm = toleranceMm ?? OptionalDouble(options, "toleranceMm"),
            Quality = OptString(options, "quality") ?? quality,
            Variables = vars,
            Constraints = constraints
        };
    }

    static string NormalizeOptMetric(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "mass" or "mass_kg" or "weight" or "weight_kg" => "mass",
        "volume" or "volume_mm3" or "volume_m3" => "volume",
        "stress" or "von_mises_stress" or "von_mises_stress_mpa" or "stress_mpa" or "max_stress" or "max_stress_mpa" or "von_mises" => "von_mises_stress",
        "displacement" or "displacement_mm" or "max_displacement" or "max_displacement_mm" or "ures" or "ures_mm" => "displacement",
        "fos" or "factor_of_safety" or "min_fos" or "min_factor_of_safety" => "factor_of_safety",
        "frequency" or "frequency_hz" or "first_frequency" or "first_frequency_hz" or "fundamental_frequency" or "fundamental_frequency_hz" => "frequency",
        "buckling" or "buckling_factor" or "buckling_load_factor" => "buckling_factor",
        "temperature" or "temperature_c" or "temperature_celsius" or "max_temperature" => "temperature",
        _ => throw new ArgumentException($"不支持的优化指标 \"{raw}\"；支持 mass_kg/volume_mm3/von_mises_stress_mpa/displacement_mm/factor_of_safety/first_frequency_hz/buckling_factor/temperature（及简写别名）。")
    };

    static string DefaultComparatorForMetric(string metric) => metric switch
    {
        "factor_of_safety" or "frequency" or "buckling_factor" => "ge",
        _ => "le"
    };

    static string NormalizeOptComparator(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "<=" or "<" or "le" or "lt" or "less_than" or "max" => "le",
        ">=" or ">" or "ge" or "gt" or "greater_than" or "min" => "ge",
        _ => throw new ArgumentException($"不支持的约束比较符 \"{raw}\"；支持 le (<=) 或 ge (>=)。")
    };

    IDimension ResolveDrivingDimension(IModelDoc2 doc, string documentId, string nameOrHandle)
    {
        if (nameOrHandle.StartsWith("sw:", StringComparison.OrdinalIgnoreCase) && Resolve(nameOrHandle) is IDimension byHandle)
            return byHandle;

        if (doc.Parameter(nameOrHandle) is IDimension byParam)
            return byParam;

        foreach (var feat in Features(doc))
        {
            for (var dd = feat.GetFirstDisplayDimension() as IDisplayDimension; dd != null; dd = feat.GetNextDisplayDimension(dd) as IDisplayDimension)
            {
                if (dd.GetDimension2(0) is not IDimension dim) continue;
                string local = LocalDimensionName(dim);
                if (string.Equals(dim.FullName, nameOrHandle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(local, nameOrHandle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dim.Name, nameOrHandle, StringComparison.OrdinalIgnoreCase))
                {
                    return dim;
                }
            }
        }
        throw new ArgumentException($"未在当前模型中找到驱动尺寸 \"{nameOrHandle}\"；请先通过 sw_features 核对尺寸全名或 localName。");
    }

    static double SystemValueToUserUnit(double sysVal, string unit) => unit switch
    {
        "mm" => sysVal * 1000.0,
        "m" or "rad" => sysVal,
        "deg" => sysVal * 180.0 / Math.PI,
        _ => sysVal
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    object ExecuteOptimizationIterations(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        OptimizationStudyRecord rec,
        double? overrideElemMm = null,
        double? overrideTolMm = null,
        string? overrideQuality = null)
    {
        var (baseIdx, baseStudy) = FindStudy(sm, rec.BaseStudyName);
        double? elemMm = overrideElemMm ?? rec.ElementSizeMm;
        double? tolMm = overrideTolMm ?? rec.ToleranceMm;
        string qual = overrideQuality ?? rec.Quality;

        int qualityCode = qual.Trim().ToLowerInvariant() == "draft"
            ? (int)swsMeshQuality_e.swsMeshQualityDraft
            : (int)swsMeshQuality_e.swsMeshQualityHigh;

        // 生成候选设计点网格（上限保护 64 个迭代点，避免指数爆炸）
        var grids = rec.Variables.Select(v =>
        {
            if (v.DiscreteValues is { Length: > 0 }) return v.DiscreteValues;
            if (v.Samples <= 1 || Math.Abs(v.MaxValue - v.MinValue) < 1e-12) return new[] { v.MinValue };
            var arr = new double[v.Samples];
            for (int i = 0; i < v.Samples; i++)
                arr[i] = v.MinValue + (v.MaxValue - v.MinValue) * i / (v.Samples - 1);
            return arr;
        }).ToList();

        var candidates = BuildCartesianCandidates(grids, maxCandidates: 64);

        // 先评估初始尺寸基准（Iteration 0）
        var initialMap = rec.Variables.ToDictionary(v => v.LocalName, v => v.InitialValue);
        try
        {
            rec.InitialIteration = EvaluateSingleOptimizationCandidate(doc, documentId, sm, baseIdx, baseStudy, rec, 0, initialMap, elemMm, tolMm, qualityCode);

            var history = new List<OptimizationIterationRecord>();
            for (int idx = 0; idx < candidates.Count; idx++)
            {
                var pt = candidates[idx];
                var varValues = new Dictionary<string, double>();
                for (int v = 0; v < rec.Variables.Count; v++)
                    varValues[rec.Variables[v].LocalName] = pt[v];

                var iterRec = EvaluateSingleOptimizationCandidate(doc, documentId, sm, baseIdx, baseStudy, rec, idx + 1, varValues, elemMm, tolMm, qualityCode);
                history.Add(iterRec);
            }

            rec.Iterations = history;
            rec.Executed = true;

            var feasible = history.Where(x => x.Feasible && x.ObjectiveValue.HasValue).ToList();
            OptimizationIterationRecord? best = null;
            if (feasible.Count > 0)
            {
                best = rec.ObjectiveGoal switch
                {
                    "maximize" => feasible.OrderByDescending(x => x.ObjectiveValue!.Value).First(),
                    "target" => feasible.OrderBy(x => Math.Abs(x.ObjectiveValue!.Value - (rec.ObjectiveTarget ?? 0.0))).First(),
                    _ => feasible.OrderBy(x => x.ObjectiveValue!.Value).First()
                };
            }
            rec.OptimalIteration = best;

            // 将 CAD 模型与 Simulation 算例落位到最优解（无可行解或 applyOptimal=false 时恢复初始值）
            var finalVars = (rec.ApplyOptimal && best != null) ? best.Variables : initialMap;
            ApplyDimensionVector(doc, documentId, rec.Variables, finalVars);
            bool finalRebuildOk = doc.ForceRebuild3(false);
            sm.ActiveStudy = baseIdx;
            if (!finalRebuildOk)
            {
                rec.FinalPlacementVerified = false;
                rec.FinalPlacementError = "最终落位 CAD 重建失败。";
            }
            else
            {
                var (finalOk, finalErr) = MeshAndSolveBaselineForOptimization(baseStudy, elemMm, tolMm, qualityCode);
                rec.FinalPlacementVerified = finalOk;
                rec.FinalPlacementError = finalOk ? null : $"最终落位基准算例求解失败：{finalErr ?? "未知错误"}";
            }

            return BuildOptimizationResultsObject(rec);
        }
        catch (Exception primaryError)
        {
            try
            {
                ApplyDimensionVector(doc, documentId, rec.Variables, initialMap);
                doc.ForceRebuild3(false);
            }
            catch (Exception restoreError)
            {
                throw new AggregateException(
                    $"优化迭代发生异常，且恢复初始 CAD 尺寸失败：{restoreError.Message}",
                    primaryError,
                    restoreError);
            }
            throw;
        }
    }

    static List<double[]> BuildCartesianCandidates(List<double[]> grids, int maxCandidates)
    {
        var result = new List<double[]> { Array.Empty<double>() };
        foreach (var g in grids)
        {
            var next = new List<double[]>();
            foreach (var prefix in result)
            {
                foreach (double val in g)
                {
                    var row = new double[prefix.Length + 1];
                    Array.Copy(prefix, row, prefix.Length);
                    row[^1] = val;
                    next.Add(row);
                }
            }
            result = next;
        }
        if (result.Count <= maxCandidates) return result;

        var sampled = new List<double[]>(maxCandidates);
        for (int i = 0; i < maxCandidates; i++)
        {
            int srcIdx = (int)Math.Round(i * (result.Count - 1.0) / (maxCandidates - 1.0));
            sampled.Add(result[srcIdx]);
        }
        return sampled;
    }

    void ApplyDimensionVector(IModelDoc2 doc, string documentId, List<OptimizationVariableSpec> specs, Dictionary<string, double> values)
    {
        foreach (var spec in specs)
        {
            if (!values.TryGetValue(spec.LocalName, out double val)) continue;
            var dim = ResolveDrivingDimension(doc, documentId, spec.FullName);
            double si = Unit(val, spec.Unit);
            int status = dim.SetSystemValue3(si, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            Need(status == 0, $"设置优化设计变量 \"{spec.LocalName}\"={val} 失败（status={status}）。");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (bool ok, string? error) MeshAndSolveBaselineForOptimization(ICWStudy study, double? elemMm, double? tolMm, int qualityCode)
    {
        var mesh = study.Mesh;
        mesh.Quality = qualityCode;
        mesh.GetDefaultElementSizeAndTolerance((int)swsLinearUnit_e.swsLinearUnitMillimeters, out double defSize, out double defTol);
        double useSize = elemMm ?? defSize;
        double useTol = tolMm ?? (elemMm.HasValue ? useSize * 0.05 : defTol);

        int mErr = study.CreateMesh((int)swsLinearUnit_e.swsLinearUnitMillimeters, useSize, useTol);
        if (mErr != 0 || mesh.IsMeshFailed2 || mesh.ElementCount <= 0)
            return (false, $"网格失败：{EnumLabel<swsStudyMeshError_e>(mErr)}");

        int rErr = study.RunAnalysis();
        if (rErr != 0)
            return (false, $"求解失败：{DescribeRunError(rErr)}");

        return (true, null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    OptimizationIterationRecord EvaluateSingleOptimizationCandidate(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        int baseIdx,
        ICWStudy baseStudy,
        OptimizationStudyRecord rec,
        int iterIndex,
        Dictionary<string, double> varValues,
        double? elemMm,
        double? tolMm,
        int qualityCode)
    {
        ApplyDimensionVector(doc, documentId, rec.Variables, varValues);
        bool rebuildOk = doc.ForceRebuild3(false);
        bool hasFeatureError = Features(doc).Any(f => f.GetErrorCode2(out bool isWarning) != 0 && !isWarning);
        if (!rebuildOk || hasFeatureError)
        {
            return new OptimizationIterationRecord(
                iterIndex, new Dictionary<string, double>(varValues), false, false, "模型几何重建失败",
                null, null, null, null, null, null, null, null, null, false, new());
        }

        var (massKg, volMm3) = ReadModelMassAndVolume(doc, baseStudy);
        sm.ActiveStudy = baseIdx;
        try { baseStudy.UpdateAllComponents(); } catch { }

        var (solveOk, solveErr) = MeshAndSolveBaselineForOptimization(baseStudy, elemMm, tolMm, qualityCode);
        if (!solveOk || baseStudy.Results is not ICWResults res)
        {
            return new OptimizationIterationRecord(
                iterIndex, new Dictionary<string, double>(varValues), true, false, solveErr ?? "无结果",
                massKg, volMm3, null, null, null, null, null, null, null, false, new());
        }

        double? maxStress = TryReadScalarMaxStressMpa(res, (int)swsStressComponent_e.swsStressComponentVON, 1);
        double? maxDisp = TryReadScalarMaxDisplacementMm(res, (int)swsDisplacementComponent_e.swsDisplacementComponentURES, 1);
        double? minFos = TryReadScalarMinFos(res, (int)swsFOS_NonCompositeCriterion_e.swsFOSNonCompositeCriterion_VonMisesHencky, 1);
        double? firstFreq = TryReadFirstFrequencyHz(res);
        double? minBuck = TryReadFirstBucklingFactor(res, SafeBucklingModeCount(baseStudy));
        double? maxTemp = TryReadMaxTemperatureC(res, 1);

        var constraintVals = new Dictionary<string, double>();
        var metricCounts = rec.Constraints
            .GroupBy(x => x.Metric, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        bool feasible = true;
        foreach (var c in rec.Constraints)
        {
            double? actual = ResolveMetricValue(c.Metric, res, massKg, volMm3, maxStress, maxDisp, minFos, firstFreq, minBuck, maxTemp, c.StressComponent, c.DisplacementComponent, c.FosCriterion);
            if (!actual.HasValue || !double.IsFinite(actual.Value))
            {
                feasible = false;
                continue;
            }
            string key;
            if (metricCounts.TryGetValue(c.Metric, out int count) && count <= 1 && !constraintVals.ContainsKey(c.Metric))
            {
                key = c.Metric;
            }
            else
            {
                string? qualifier = !string.IsNullOrWhiteSpace(c.StressComponent) ? c.StressComponent
                    : !string.IsNullOrWhiteSpace(c.DisplacementComponent) ? c.DisplacementComponent
                    : !string.IsNullOrWhiteSpace(c.FosCriterion) ? c.FosCriterion
                    : null;
                string baseKey = string.IsNullOrWhiteSpace(qualifier)
                    ? $"{c.Metric}_{c.Comparator}"
                    : $"{c.Metric}_{qualifier}_{c.Comparator}";
                key = baseKey;
                int suffix = 2;
                while (constraintVals.ContainsKey(key))
                    key = $"{baseKey}#{suffix++}";
            }
            constraintVals[key] = actual.Value;
            bool pass = c.Comparator == "le" ? actual.Value <= c.Limit + 1e-9 : actual.Value >= c.Limit - 1e-9;
            if (!pass) feasible = false;
        }

        double? objVal = ResolveMetricValue(rec.ObjectiveMetric, res, massKg, volMm3, maxStress, maxDisp, minFos, firstFreq, minBuck, maxTemp, null, null, null);
        if (!objVal.HasValue) feasible = false;

        return new OptimizationIterationRecord(
            iterIndex,
            new Dictionary<string, double>(varValues),
            true,
            true,
            null,
            massKg,
            volMm3,
            maxStress,
            maxDisp,
            minFos,
            firstFreq,
            minBuck,
            maxTemp,
            objVal,
            feasible,
            constraintVals);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (double? massKg, double? volumeMm3) ReadModelMassAndVolume(IModelDoc2 doc, ICWStudy? study)
    {
        double? cadMassKg = null;
        double? cadVolMm3 = null;
        try
        {
            var ext = doc.Extension;
            var mp = ext.GetMassProperties2(2, out int status, false) as double[];
            if (status == 0 && mp is { Length: >= 6 })
            {
                cadVolMm3 = mp[3] * 1e9;
                cadMassKg = mp[5];
            }
        }
        catch { }

        // 若零件未设置 CAD 级材料但 Simulation 算例设置了材料密度，用实体体积 * Simulation 材料密度兜底计算真实质量
        if ((!cadMassKg.HasValue || cadMassKg.Value <= 0) && cadVolMm3 is > 0 && study != null)
        {
            var bodies = CollectTargetBodies(study, null);
            if (bodies.Count > 0)
            {
                try
                {
                    var cwMat = bodies[0].body.GetSolidBodyMaterial();
                    if (cwMat != null)
                    {
                        double dens = cwMat.GetPropertyByName((int)swsUnit_e.swsUnitSI, "DENS", out _);
                        if (dens > 0) cadMassKg = (cadVolMm3.Value * 1e-9) * dens;
                    }
                }
                catch { }
            }
        }

        return (cadMassKg, cadVolMm3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? ResolveMetricValue(
        string metric,
        ICWResults res,
        double? massKg,
        double? volMm3,
        double? defStress,
        double? defDisp,
        double? defFos,
        double? firstFreq,
        double? minBuck,
        double? maxTemp,
        string? stressComp,
        string? dispComp,
        string? fosCrit)
    {
        return metric switch
        {
            "mass" => massKg,
            "volume" => volMm3,
            "von_mises_stress" => !string.IsNullOrWhiteSpace(stressComp)
                ? TryReadScalarMaxStressMpa(res, ParseStressComponent(stressComp!), 1)
                : defStress,
            "displacement" => !string.IsNullOrWhiteSpace(dispComp)
                ? TryReadScalarMaxDisplacementMm(res, ParseDisplacementComponent(dispComp!), 1)
                : defDisp,
            "factor_of_safety" => !string.IsNullOrWhiteSpace(fosCrit)
                ? TryReadScalarMinFos(res, ParseFosCriterion(fosCrit!), 1)
                : defFos,
            "frequency" => firstFreq,
            "buckling_factor" => minBuck,
            "temperature" => maxTemp,
            _ => null
        };
    }

    static object DescribeOptimizationRecord(OptimizationStudyRecord rec) => new
    {
        studyName = rec.StudyName,
        baseStudyName = rec.BaseStudyName,
        objective = new { metric = rec.ObjectiveMetric, goal = rec.ObjectiveGoal, target = rec.ObjectiveTarget },
        applyOptimal = rec.ApplyOptimal,
        executed = rec.Executed,
        variables = rec.Variables.Select(v => new
        {
            v.Name,
            v.FullName,
            v.LocalName,
            v.Unit,
            v.InitialValue,
            v.MinValue,
            v.MaxValue,
            v.Samples,
            v.DiscreteValues
        }).ToArray(),
        constraints = rec.Constraints.Select(c => new
        {
            c.Metric,
            c.Comparator,
            c.Limit
        }).ToArray()
    };

    static object BuildOptimizationResultsObject(OptimizationStudyRecord rec)
    {
        double? massReductionPct = null;
        if (rec.InitialIteration?.MassKg is > 0 && rec.OptimalIteration?.MassKg is double optMass)
            massReductionPct = (rec.InitialIteration.MassKg.Value - optMass) / rec.InitialIteration.MassKg.Value * 100.0;

        return new
        {
            studyName = rec.StudyName,
            baseStudyName = rec.BaseStudyName,
            executed = rec.Executed,
            converged = rec.OptimalIteration != null,
            totalIterations = rec.Iterations.Count,
            feasibleIterations = rec.Iterations.Count(x => x.Feasible),
            objective = new { metric = rec.ObjectiveMetric, goal = rec.ObjectiveGoal, target = rec.ObjectiveTarget },
            appliedToModel = rec.ApplyOptimal && rec.OptimalIteration != null && rec.FinalPlacementVerified,
            finalPlacementVerified = rec.FinalPlacementVerified,
            finalPlacementError = rec.FinalPlacementError,
            massReductionPercent = massReductionPct,
            initial = rec.InitialIteration,
            optimal = rec.OptimalIteration,
            iterations = rec.Iterations
        };
    }

    // =========================================================================
    // 求解与结果提取公共核心
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object RunAdvancedStudyCore(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        int idx,
        ICWStudy study,
        string normMode,
        double? elementSizeMm,
        double? toleranceMm,
        string quality,
        bool remesh,
        bool solve,
        out ICWResults? results)
    {
        sm.ActiveStudy = idx;
        int atype = study.AnalysisType;
        bool requiresOwnMesh = atype is not ((int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel);

        int qualityCode = quality.Trim().ToLowerInvariant() switch
        {
            "high" => (int)swsMeshQuality_e.swsMeshQualityHigh,
            "draft" => (int)swsMeshQuality_e.swsMeshQualityDraft,
            _ => throw new ArgumentException("quality 必须为 high 或 draft。")
        };

        var mesh = study.Mesh;
        bool meshed = false;
        double usedSizeMm = mesh != null ? MeshLengthToMm(mesh, mesh.ElementSize) : 0;
        double usedTolMm = mesh != null ? MeshLengthToMm(mesh, mesh.Tolerance) : 0;

        if (requiresOwnMesh && mesh != null)
        {
            mesh.Quality = qualityCode;
            if (remesh || mesh.ElementCount == 0 || elementSizeMm.HasValue || toleranceMm.HasValue)
            {
                mesh.GetDefaultElementSizeAndTolerance((int)swsLinearUnit_e.swsLinearUnitMillimeters, out double defSize, out double defTol);
                usedSizeMm = elementSizeMm ?? defSize;
                usedTolMm = toleranceMm ?? (elementSizeMm.HasValue ? usedSizeMm * 0.05 : defTol);
                Need(double.IsFinite(usedSizeMm) && usedSizeMm > 0, "elementSizeMm 必须大于 0。");
                Need(double.IsFinite(usedTolMm) && usedTolMm > 0, "toleranceMm 必须大于 0。");

                int meshErr = study.CreateMesh((int)swsLinearUnit_e.swsLinearUnitMillimeters, usedSizeMm, usedTolMm);
                if (meshErr != 0 || mesh.IsMeshFailed2 || mesh.ElementCount <= 0)
                {
                    var failedComps = SafeStringArray(() => mesh.GetFailedComponents(out _));
                    throw new InvalidOperationException($"高级算例 \"{study.Name}\" 网格划分失败：{EnumLabel<swsStudyMeshError_e>(meshErr)}（nodes={mesh.NodeCount}, elements={mesh.ElementCount}, failedComponents=[{string.Join(", ", failedComps)}]）。");
                }
                meshed = true;
            }
        }

        int runErr = 0;
        if (solve)
            runErr = RunStudyWithSmartFallbacks(documentId, sm, idx, study);

        results = ReadRunResults(study, solve, out var plots, out var availableSteps);
        return new
        {
            mode = normMode,
            studyName = study.Name,
            studyIndex = idx,
            handle = Pack(study, documentId),
            meshed,
            solved = solve,
            runErrorCode = runErr,
            solutionTimeSec = solve ? (int?)study.GetTotalSolutionTime() : null,
            mesh = mesh == null ? null : new
            {
                handle = Pack(mesh, documentId),
                meshState = mesh.MeshState,
                quality = qualityCode == (int)swsMeshQuality_e.swsMeshQualityHigh ? "high" : "draft",
                elementSizeMm = usedSizeMm,
                toleranceMm = usedTolMm,
                nodeCount = mesh.NodeCount,
                elementCount = mesh.ElementCount,
                isMeshFailed = mesh.IsMeshFailed2,
                worstJacobianRatio = SafeJacobian(mesh)
            },
            availableSteps,
            plots
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    int RunStudyWithSmartFallbacks(string documentId, ICWStudyManager sm, int studyIdx, ICWStudy study)
    {
        sm.ActiveStudy = studyIdx;
        int runErr = study.RunAnalysis();

        // 兜底 1：疲劳算例缺少 S-N 曲线 (swsRunAnalysisErrorNoSNCurve = 9) -> 将 S-N 曲线写入关联静力算例材料并重算
        if (runErr == (int)swsRunAnalysisError_e.swsRunAnalysisErrorNoSNCurve
            && study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue)
        {
            var cfg = fatigueConfigs.TryGetValue((documentId, study.Name), out var saved)
                ? saved
                : new FatigueConfigRecord(DiscoverFatigueAssociatedStudies(study), "elastic_modulus_asme_carbon", -1.0, null);

            foreach (var srcName in cfg.AssociatedStudies)
            {
                if (!TryFindStudy(sm, srcName, out int srcIdx, out var srcStudy) || srcStudy == null) continue;
                sm.ActiveStudy = srcIdx;
                ApplyFatigueSnCurveToStudyBodies(sm, srcStudy, cfg);
                int reErr = srcStudy.RunAnalysis();
                if (reErr != 0)
                    throw new InvalidOperationException($"为疲劳算例补写 S-N 曲线后重算参考算例 \"{srcName}\" 失败：{DescribeRunError(reErr)}。");
            }
            sm.ActiveStudy = studyIdx;
            ApplyFatigueSnCurveToStudyBodies(sm, study, cfg);
            runErr = study.RunAnalysis();
        }

        // 兜底 2：压力容器算例网格不一致 (swsRunAnalysisErrorMeshNotIdentical = 11) -> 自动同步子算例网格
        if (runErr == (int)swsRunAnalysisError_e.swsRunAnalysisErrorMeshNotIdentical
            && study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel
            && pressureVesselConfigs.TryGetValue((documentId, study.Name), out var pvCfg))
        {
            var resolved = pvCfg.Items.Select(x => FindStudy(sm, x.StudyName)).ToList();
            SynchronizeStaticMeshesAndResolve(sm, resolved);
            sm.ActiveStudy = studyIdx;
            study.SetResultCombinationSetup(pvCfg.CombinationCode, pvCfg.Items.Length, pvCfg.Items.Select(x => (object)x.Factor).ToArray(), pvCfg.Items.Select(x => (object)x.StudyName).ToArray());
            runErr = study.RunAnalysis();
        }

        if (runErr != 0)
            throw new InvalidOperationException($"算例 \"{study.Name}\" 求解失败：{DescribeRunError(runErr)}。");

        return runErr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string[] DiscoverFatigueAssociatedStudies(ICWStudy study)
    {
        var names = new List<string>();
        var fOpts = study.FatigueStudyOptions;
        if (fOpts == null) return [];
        for (int i = 0; i < fOpts.LoadingEventCount; i++)
        {
            var ev = fOpts.GetFatigueEvent(i, out _);
            if (ev == null) continue;
            if (ev.GetStudyAssociationData(out object varNames, out _, out _) == 0 && varNames is Array arr)
            {
                foreach (var item in arr)
                {
                    if (item?.ToString() is string s && !string.IsNullOrWhiteSpace(s) && !names.Contains(s, StringComparer.Ordinal))
                        names.Add(s);
                }
            }
        }
        return names.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object BuildFullAdvancedResultsResponse(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        int idx,
        ICWStudy study,
        ICWResults res,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        string? activatePlot)
    {
        int maxSteps = SafeSteps(res);
        int effectiveStep = maxSteps > 0 ? Math.Clamp(step, 1, maxSteps) : 1;

        var plots = SafePlotNames(res);
        string? activatedPlot = null;
        if (!string.IsNullOrWhiteSpace(activatePlot))
        {
            Need(res.ActivatePlot(activatePlot), $"未找到或无法激活云图 \"{activatePlot}\"；当前可用云图：[{string.Join(", ", plots)}]。");
            activatedPlot = activatePlot;
        }

        var advanced = ExtractAdvancedResultsForStudy(doc, documentId, sm, study, res, effectiveStep, stressComponent, displacementComponent, fosCriterion);

        return new
        {
            studyName = study.Name,
            studyIndex = idx,
            analysisType = study.AnalysisType,
            analysisTypeName = StudyTypeName(study.AnalysisType),
            step = effectiveStep,
            availableSteps = maxSteps,
            activatedPlot,
            plots,
            advancedOptions = DescribeAdvancedStudyOptions(doc, documentId, study),
            advanced
        };
    }

    // =========================================================================
    // DescribeStudy 与 SimulationResults 共享的高级摘要/结果提取器
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal object? DescribeAdvancedStudyOptions(IModelDoc2 doc, string documentId, ICWStudy study)
    {
        object? optSummary = optimizationRecords.TryGetValue((documentId, study.Name), out var optRec)
            ? DescribeOptimizationRecord(optRec)
            : null;

        object? typeSummary = study.AnalysisType switch
        {
            (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest => DescribeDropTestOptions(study),
            (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear => DescribeNonlinearOptions(study),
            (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic => DescribeDynamicOptions(study),
            (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue => DescribeFatigueOptions(study, documentId),
            (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel => DescribePressureVesselOptions(study, documentId),
            (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static => DescribeTopologyOptions(study, documentId),
            _ => null
        };

        if (typeSummary == null && optSummary == null) return null;
        if (typeSummary != null && optSummary == null) return typeSummary;
        if (typeSummary == null && optSummary != null) return new { mode = "optimization", optimization = optSummary };
        return new { studyOptions = typeSummary, optimization = optSummary };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DescribeDropTestOptions(ICWStudy study)
    {
        ICWDropTestSetup? s = null;
        try { s = study.DropTestSetup; } catch { }
        var dtOpts = study.DropTestStudyOptions;
        var resOpts = study.DropTestResultOptions;
        if (s == null) return new { mode = "droptest", configured = false };

        return new
        {
            mode = "droptest",
            configured = true,
            dropType = s.DropType == (int)swsDropType_e.swsDropType_DropHeight ? "height" : "velocity",
            dropHeightMm = LinearValueToMm(s.DropHeightUnit, s.DropHeight),
            dropHeightFrom = s.DropHeightType == (int)swsDropHeightType_e.swsDropHeightType_FromCentroid ? "centroid" : "lowest_point",
            impactVelocityMS = VelocityValueToMS(s.VelocityUnit, s.Velocity),
            gravityMS2 = s.Gravity,
            flipGravity = s.FlipGravityDirection2,
            targetOrientation = s.TargetOrientationType == (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_NormalToGravity
                ? "normal_to_gravity"
                : "parallel_to_plane",
            targetStiffness = s.TargetStiffnessType == (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_RigidTarget
                ? "rigid"
                : "flexible",
            frictionCoefficient = s.FrictionCoefficient,
            criticalDampingRatio = s.CriticalDampingRatio,
            largeDisplacement = dtOpts?.LargeDisplacement2,
            solutionTimeAfterImpactMicrosec = resOpts?.SolutionTimeAfterImpact,
            noOfPlots = resOpts?.NoOfPlots,
            noOfGraphSteps = resOpts?.NoOfGraphSteps
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DescribeNonlinearOptions(ICWStudy study)
    {
        var nl = study.NonLinearStudyOptions;
        if (nl == null) return new { mode = "nonlinear", configured = false };
        nl.GetAutomaticTimeIncrement(out double initStep, out double minStep, out double maxStep, out int maxAdj);
        return new
        {
            mode = "nonlinear",
            subType = study.NonlinearAnalysisSubType == (int)swsNonlinearAnalysisSubType_e.swsNonlinearAnalysisSubTypeDynamic ? "dynamic" : "static",
            startTime = nl.StartTime,
            endTime = nl.EndTime,
            steppingMode = nl.TimeIncrement == 1 ? "fixed" : "automatic",
            fixedTimeIncrement = nl.FixedTimeIncrement,
            automaticStepping = new { initialStep = initStep, minStep, maxStep, maxStepAdjustments = maxAdj },
            largeDisplacement = nl.UseLargeDisplacement2,
            largeStrain = nl.UseLargeStrain2,
            updateLoadDirection = nl.UseUpdateLoadDirection2,
            controlMethod = EnumLabel<swsNonLinearOptionControlMethodType_e>(nl.ControlMethodType),
            iterativeMethod = EnumLabel<swsNonLinearOptionIterativeMethodType_e>(nl.IterativeMethodType),
            integrationMethod = EnumLabel<swsNonLinearOptionIntegrationMethodType_e>(nl.IntegrationMethodType),
            solver = EnumLabel<swsSolverType_e>(nl.SolverType)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DescribeDynamicOptions(ICWStudy study)
    {
        var dyn = study.DynamicStudyOptions;
        int sub = study.DynamicAnalysisSubType;
        if (dyn == null) return new { mode = "dynamic", subType = DynamicSubTypeName(sub) };

        dyn.GetFrequencyOption2(out int freqOpt, out double freqVal);
        dyn.GetTimeHistoryTimeRangeValues2(out double tStart, out double tEnd, out double tInc);
        dyn.GetHarmonicFrequencyLowerLimit2(out double hLow);
        dyn.GetHarmonicFrequencyUpperLimit2(out double hHigh);
        dyn.GetHarmonicNoOfPoints2(out int hPts);
        dyn.GetRandomVibrationFrequencyLowerLimit2(out double rLow);
        dyn.GetRandomVibrationFrequencyUpperLimit2(out double rHigh);
        dyn.GetRandomVibrationNoOfFrequencyPoints2(out int rPts);

        var damp = study.DampingOptions;
        object? dampSummary = null;
        if (damp != null)
        {
            damp.GetRayleighDampingCoefficients(out double alpha, out double beta);
            var rawRatios = damp.GetDampingRatios() as Array;
            double[]? modalTable = rawRatios?.Cast<object>().Select(Convert.ToDouble).ToArray();
            dampSummary = new
            {
                dampingType = damp.DampingType == (int)swsDampingType_e.swsDampingType_Rayleigh ? "rayleigh" : "modal",
                modalDampingTable = modalTable,
                rayleighAlpha = alpha,
                rayleighBeta = beta
            };
        }

        return new
        {
            mode = "dynamic",
            subTypeCode = sub,
            subType = DynamicSubTypeName(sub),
            frequencyOption = freqOpt,
            modeCount = (int)Math.Round(freqVal),
            timeHistory = sub == 0 ? new { startTimeSec = tStart, endTimeSec = tEnd, timeIncrementSec = tInc } : null,
            harmonic = sub == 1 ? new { lowerFrequencyHz = hLow, upperFrequencyHz = hHigh, frequencyPoints = hPts } : null,
            randomVibration = sub == 2 ? new { lowerFrequencyHz = rLow, upperFrequencyHz = rHigh, frequencyPoints = rPts } : null,
            damping = dampSummary,
            solver = EnumLabel<swsSolverType_e>(dyn.SolverType)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object DescribeFatigueOptions(ICWStudy study, string documentId)
    {
        var fOpts = study.FatigueStudyOptions;
        if (fOpts == null) return new { mode = "fatigue", configured = false };

        fOpts.GetInfiniteLifeSettings2(out bool infEnabled, out double infCycles);
        var events = new List<object>();
        for (int i = 0; i < fOpts.LoadingEventCount; i++)
        {
            var ev = fOpts.GetFatigueEvent(i, out _);
            if (ev == null) continue;
            string[]? studies = null;
            double[]? scales = null;
            int[]? steps = null;
            if (ev.GetStudyAssociationData(out object vStudies, out object vScales, out object vSteps) == 0)
            {
                studies = (vStudies as Array)?.Cast<object?>().Select(x => x?.ToString() ?? "").ToArray();
                scales = (vScales as Array)?.Cast<object>().Select(Convert.ToDouble).ToArray();
                steps = (vSteps as Array)?.Cast<object>().Select(Convert.ToInt32).ToArray();
            }
            events.Add(new
            {
                name = ev.Name,
                cycles = ev.Cycles2 > 0 ? ev.Cycles2 : ev.Cycles,
                loadingType = EnumLabel<swsFatigueLoadingType_e>(ev.LoadingType),
                loadRatio = ev.LoadingRatio,
                associatedStudies = studies,
                scales,
                steps
            });
        }

        fatigueConfigs.TryGetValue((documentId, study.Name), out var rec);
        return new
        {
            mode = "fatigue",
            eventCount = fOpts.LoadingEventCount,
            alternatingStress = EnumLabel<swsFatigueAlternatingStressOption_e>(fOpts.ComputingAlternatingStressOption),
            meanStressCorrection = EnumLabel<swsFatigueMeanStressCorrectionType_e>(fOpts.MeanStressCorrectionOption),
            strengthReductionFactor = fOpts.FatigueStrengthReductionFactor,
            infiniteLife = new { enabled = infEnabled, cycles = infCycles },
            snCurveSource = rec?.SnSource,
            events
        };
    }

    object DescribePressureVesselOptions(ICWStudy study, string documentId)
    {
        if (!pressureVesselConfigs.TryGetValue((documentId, study.Name), out var rec))
            return new { mode = "pressure_vessel", configured = false };

        return new
        {
            mode = "pressure_vessel",
            configured = true,
            combinationType = rec.CombinationType,
            combinations = rec.Items.Select(x => new { x.StudyName, x.Factor }).ToArray(),
            sclLine = rec.SclPoint1Mm != null && rec.SclPoint2Mm != null
                ? new { point1Mm = rec.SclPoint1Mm, point2Mm = rec.SclPoint2Mm, intermediatePoints = rec.SclIntermediatePoints }
                : null
        };
    }

    object DescribeTopologyOptions(ICWStudy study, string documentId)
    {
        if (!topologyConfigs.TryGetValue((documentId, study.Name), out var rec))
            return new { mode = "topology", configured = true, goal = "best_stiffness_to_weight" };

        return new
        {
            mode = "topology",
            configured = true,
            rec.Goal,
            rec.ReduceMassPercentage,
            rec.TargetMassKg,
            rec.MaxStressMpa,
            rec.MaxDisplacementMm,
            rec.MinFactorOfSafety,
            manufacturingControls = new
            {
                preservedRegions = rec.PreservedControlNames,
                demoldControl = rec.DemoldControlName,
                symmetryControl = rec.SymmetryControlName,
                thicknessControl = rec.ThicknessControlName
            }
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool HasAdvancedStudyResults(ICWStudy study, ICWResults? res, int steps)
    {
        if (res == null) return false;
        if (steps > 0) return true;
        int atype = study.AnalysisType;
        if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue)
        {
            res.GetMinMaxFatigue((int)swsFatigueComponent_e.swsFatigueComponent_Life, out int err);
            return err == 0;
        }
        if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic
            && study.DynamicAnalysisSubType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom)
        {
            res.GetMinMaxStressRMS((int)swsStressComponent_e.swsStressComponentVON, 0, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int err);
            return err == 0;
        }
        if (atype is (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel)
        {
            var plots = SafePlotNames(res);
            if (plots.Length == 0) return false;
            var p = res.GetPlot(plots[0], out int pErr);
            if (pErr != 0 || p == null) return false;
            p.GetMinMaxResultValues(out int vErr);
            return vErr == 0;
        }
        return false;
    }

    internal sealed record SimulationCoreReadout(
        object? StressMpa,
        object? DisplacementMm,
        object? Strain,
        object? FactorOfSafety,
        object? ResonantFrequencies,
        string StressComponent,
        string DisplacementComponent,
        string FosCriterion);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal object? ExtractAdvancedResultsForStudy(
        IModelDoc2 doc,
        string documentId,
        ICWStudyManager sm,
        ICWStudy study,
        ICWResults res,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        SimulationCoreReadout? precomputed = null)
    {
        int atype = study.AnalysisType;
        var mesh = study.Mesh;
        int stressCode = ParseStressComponent(stressComponent);
        int dispCode = ParseDisplacementComponent(displacementComponent);
        int fosCode = ParseFosCriterion(fosCriterion);

        switch (atype)
        {
            case (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest:
            {
                int maxSteps = SafeSteps(res);
                double[] stepTimes = ReadStepTimesOrFrequencies(res, maxSteps);
                var stressAtStep = precomputed?.StressMpa ?? ParseNodeMinMax(mesh, res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int sErr), sErr, stressComponent, "MPa");
                var contactPressure = ParseNodeMinMax(mesh, res.GetMinMaxStress((int)swsStressComponent_e.swsStressComponentCP, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int cpErr), cpErr, "contact_pressure", "MPa");
                var dispAtStep = precomputed?.DisplacementMm ?? ParseNodeMinMax(mesh, res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr), dErr, displacementComponent, "mm");
                var velAtStep = ParseNodeMinMax(mesh, res.GetMinMaxVelocity((int)swsVelocityComponent_e.swsVelocityComponentVRES, step, null, (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec, out int vErr), vErr, "VRES", "m/s");
                var accAtStep = ParseNodeMinMax(mesh, res.GetMinMaxAcceleration((int)swsAccelerationComponent_e.swsAccelerationComponentARES, step, null, (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec, out int aErr), aErr, "ARES", "m/s²");
                var (history, peaks) = CollectMultiStepEnvelope(res, maxSteps, stepTimes, stressCode, dispCode, includeKinematics: true, harmonic: false);

                return new
                {
                    mode = "droptest",
                    step,
                    stepTimeSec = step >= 1 && step <= stepTimes.Length ? (double?)stepTimes[step - 1] : null,
                    stressMpa = stressAtStep,
                    contactPressureMpa = contactPressure,
                    displacementMm = dispAtStep,
                    velocityMS = velAtStep,
                    accelerationMS2 = accAtStep,
                    peakAcrossSteps = peaks,
                    stepHistory = history
                };
            }

            case (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear:
            {
                int maxSteps = SafeSteps(res);
                double[] stepTimes = ReadStepTimesOrFrequencies(res, maxSteps);
                var stressAtStep = precomputed?.StressMpa ?? ParseNodeMinMax(mesh, res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int sErr), sErr, stressComponent, "MPa");
                var dispAtStep = precomputed?.DisplacementMm ?? ParseNodeMinMax(mesh, res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr), dErr, displacementComponent, "mm");
                var strainAtStep = precomputed?.Strain ?? ParseElementMinMax(mesh, res.GetMinMaxStrain((int)swsStrainComponent_e.swsStrainComponentESTRN, 0, step, null, out int eErr), eErr, "ESTRN", "dimensionless");
                object? fosObj = precomputed?.FactorOfSafety;
                if (fosObj == null)
                {
                    var fosRaw = res.GetMinMaxFactorOfSafety2(true, null, fosCode, 0, step, out int fosErr);
                    if (fosErr != 0) fosRaw = res.GetMinMaxFactorOfSafety(true, null, fosCode, 0, out fosErr);
                    fosObj = ParseFos(fosRaw, fosErr, fosCriterion);
                }
                var (history, peaks) = CollectMultiStepEnvelope(res, maxSteps, stepTimes, stressCode, dispCode, includeKinematics: study.NonlinearAnalysisSubType == 1, harmonic: false);

                return new
                {
                    mode = "nonlinear",
                    subType = study.NonlinearAnalysisSubType == 1 ? "dynamic" : "static",
                    step,
                    pseudoTime = step >= 1 && step <= stepTimes.Length ? (double?)stepTimes[step - 1] : null,
                    stressMpa = stressAtStep,
                    displacementMm = dispAtStep,
                    strain = strainAtStep,
                    factorOfSafety = fosObj,
                    peakAcrossSteps = peaks,
                    stepHistory = history
                };
            }

            case (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic:
            {
                int sub = study.DynamicAnalysisSubType;
                object? modes = precomputed?.ResonantFrequencies;
                if (modes == null)
                {
                    var freqRaw = res.GetResonantFrequencies(out int fErr);
                    var massRaw = res.GetMassParticipation(out int mErr);
                    modes = ParseFrequencies(freqRaw, fErr, massRaw, mErr);
                }

                if (sub == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom)
                {
                    var rmsStress = precomputed?.StressMpa ?? ParseNodeMinMax(mesh, res.GetMinMaxStressRMS(stressCode, 0, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int rsErr), rsErr, stressComponent, "MPa (RMS)");
                    var rmsDisp = precomputed?.DisplacementMm ?? ParseNodeMinMax(mesh, res.GetMinMaxDisplacementRMS(dispCode, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int rdErr), rdErr, displacementComponent, "mm (RMS)");
                    return new
                    {
                        mode = "dynamic",
                        subType = "random_vibration",
                        modalBasis = modes,
                        rmsStressMpa = rmsStress,
                        rmsDisplacementMm = rmsDisp
                    };
                }

                bool isHarmonic = sub == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeHarmonic;
                int maxSteps = SafeSteps(res);
                double[] stepX = ReadStepTimesOrFrequencies(res, maxSteps);

                object? stressAtStep = precomputed?.StressMpa;
                object? dispAtStep = precomputed?.DisplacementMm;
                if (stressAtStep == null || dispAtStep == null)
                {
                    if (isHarmonic)
                    {
                        if (stressAtStep == null)
                        {
                            var hsRaw = res.GetMinMaxStressForHarmonic2(stressCode, false, true, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int hsErr);
                            if (hsErr != 0) hsRaw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out hsErr);
                            stressAtStep = ParseNodeMinMax(mesh, hsRaw, hsErr, stressComponent, "MPa");
                        }
                        if (dispAtStep == null)
                        {
                            var hdRaw = res.GetMinMaxDisplacementForHarmonic(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int hdErr);
                            if (hdErr != 0) hdRaw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out hdErr);
                            dispAtStep = ParseNodeMinMax(mesh, hdRaw, hdErr, displacementComponent, "mm");
                        }
                    }
                    else
                    {
                        stressAtStep ??= ParseNodeMinMax(mesh, res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int sErr), sErr, stressComponent, "MPa");
                        dispAtStep ??= ParseNodeMinMax(mesh, res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr), dErr, displacementComponent, "mm");
                    }
                }

                var velAtStep = ParseNodeMinMax(mesh, res.GetMinMaxVelocity((int)swsVelocityComponent_e.swsVelocityComponentVRES, step, null, (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec, out int vErr), vErr, "VRES", "m/s");
                var accAtStep = ParseNodeMinMax(mesh, res.GetMinMaxAcceleration((int)swsAccelerationComponent_e.swsAccelerationComponentARES, step, null, (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec, out int aErr), aErr, "ARES", "m/s²");
                var (history, peaks) = CollectMultiStepEnvelope(res, maxSteps, stepX, stressCode, dispCode, includeKinematics: true, harmonic: isHarmonic);

                return new
                {
                    mode = "dynamic",
                    subType = DynamicSubTypeName(sub),
                    modalBasis = modes,
                    step,
                    stepTimeOrFrequency = step >= 1 && step <= stepX.Length ? (double?)stepX[step - 1] : null,
                    stepAxisUnit = isHarmonic ? "Hz" : "s",
                    stressMpa = stressAtStep,
                    displacementMm = dispAtStep,
                    velocityMS = velAtStep,
                    accelerationMS2 = accAtStep,
                    peakAcrossSteps = peaks,
                    stepHistory = history
                };
            }

            case (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue:
            {
                var lifeRaw = res.GetMinMaxFatigue((int)swsFatigueComponent_e.swsFatigueComponent_Life, out int lErr);
                var dmgRaw = res.GetMinMaxFatigue((int)swsFatigueComponent_e.swsFatigueComponent_Damage, out int dErr);
                var lfRaw = res.GetMinMaxFatigue((int)swsFatigueComponent_e.swsFatigueComponent_LoadFactor, out int fErr);
                var biRaw = res.GetMinMaxFatigue((int)swsFatigueComponent_e.swsFatigueComponent_BiaxialityIndicator, out int bErr);

                double? minLifeCycles = ExtractArrayScalar(lifeRaw, lErr, takeMin: true);
                double? maxDamagePct = ExtractArrayScalar(dmgRaw, dErr, takeMin: false);
                double? minLoadFos = ExtractArrayScalar(lfRaw, fErr, takeMin: true);

                return new
                {
                    mode = "fatigue",
                    minLifeCycles,
                    maxDamagePercent = maxDamagePct,
                    minLoadFactorOfSafety = minLoadFos,
                    lifeCycles = ParseNodeMinMax(mesh, lifeRaw, lErr, "life", "cycles"),
                    damagePercent = ParseNodeMinMax(mesh, dmgRaw, dErr, "damage", "%"),
                    loadFactorOfSafety = ParseNodeMinMax(mesh, lfRaw, fErr, "load_factor", "ratio"),
                    biaxialityIndicator = ParseNodeMinMax(mesh, biRaw, bErr, "biaxiality", "ratio")
                };
            }

            case (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel:
            {
                var vonMises = (precomputed != null && ParseStressComponent(precomputed.StressComponent) == (int)swsStressComponent_e.swsStressComponentVON ? precomputed.StressMpa : null)
                    ?? ParseNodeMinMax(mesh, res.GetMinMaxStress((int)swsStressComponent_e.swsStressComponentVON, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int vErr), vErr, "von_mises", "MPa");
                var intensity = ParseNodeMinMax(mesh, res.GetMinMaxStress((int)swsStressComponent_e.swsStressComponentINT, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int iErr), iErr, "stress_intensity", "MPa");
                var p1 = ParseNodeMinMax(mesh, res.GetMinMaxStress((int)swsStressComponent_e.swsStressComponentP1, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int p1Err), p1Err, "p1", "MPa");
                var p3 = ParseNodeMinMax(mesh, res.GetMinMaxStress((int)swsStressComponent_e.swsStressComponentP3, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int p3Err), p3Err, "p3", "MPa");
                var disp = precomputed?.DisplacementMm ?? ParseNodeMinMax(mesh, res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr), dErr, displacementComponent, "mm");
                object? fosObj = precomputed?.FactorOfSafety;
                if (fosObj == null)
                {
                    var fosRaw = res.GetMinMaxFactorOfSafety(true, null, fosCode, 0, out int fosErr);
                    fosObj = ParseFos(fosRaw, fosErr, fosCriterion);
                }

                object? linearizedScl = null;
                if (pressureVesselConfigs.TryGetValue((documentId, study.Name), out var pvCfg)
                    && pvCfg.SclPoint1Mm is { Length: 3 } pA
                    && pvCfg.SclPoint2Mm is { Length: 3 } pB)
                {
                    var sclRaw = res.GetLinearizedStressValues(
                        (int)swsStressComponent_e.swsStressComponentINT,
                        pA[0] / 1000.0, pA[1] / 1000.0, pA[2] / 1000.0,
                        pB[0] / 1000.0, pB[1] / 1000.0, pB[2] / 1000.0,
                        pvCfg.SclIntermediatePoints,
                        (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter,
                        out int sclErr);
                    linearizedScl = new
                    {
                        available = sclErr == 0 && sclRaw is Array,
                        errorCode = sclErr,
                        errorName = EnumLabel<swsResultStressLinearizationErrors_e>(sclErr),
                        valuesMpa = (sclRaw as Array)?.Cast<object>().Select(Convert.ToDouble).ToArray()
                    };
                }

                return new
                {
                    mode = "pressure_vessel",
                    combinationConfig = DescribePressureVesselOptions(study, documentId),
                    vonMisesStressMpa = vonMises,
                    stressIntensityMpa = intensity,
                    firstPrincipalStressMpa = p1,
                    thirdPrincipalStressMpa = p3,
                    displacementMm = disp,
                    factorOfSafety = fosObj,
                    linearizedScl
                };
            }

            case (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static:
            {
                var plotNames = SafePlotNames(res);
                var plotSummaries = new List<object>();
                var materialPlots = new List<object>();
                // SW 2026 (major 34, verified on 34.5.2) reports 53 for mesh quality and 70 for material mass.
                // Neither code is named in this release's swsPlotResultTypes_e.
                // Do not rely on localized, user-editable plot titles.
                bool filterMass = SwCompatibility.BuildMajor == 34;
                foreach (var pName in plotNames)
                {
                    var plot = res.GetPlot(pName, out int pErr);
                    if (pErr != 0 || plot == null) continue;
                    int? isoVal = null;
                    try { isoVal = plot.IsoValue; } catch { }
                    var mmRaw = plot.GetMinMaxResultValues(out int mmErr) as Array;
                    double[]? mmVals = mmErr == 0 && mmRaw != null ? mmRaw.Cast<object>().Select(Convert.ToDouble).ToArray() : null;
                    int? plotType = null;
                    string? componentName = null;
                    if (filterMass)
                    {
                        try
                        {
                            if (res.GetPlotDefinition(pName, out int kind, out string component, out _, out _, out _) == 0)
                            {
                                plotType = kind;
                                componentName = component;
                            }
                        }
                        catch (System.Runtime.InteropServices.COMException) { /* Keep the unclassified entry. */ }
                    }
                    var summary = new { name = pName, plotType, componentName, isoValue = isoVal, minMaxValues = mmVals };
                    plotSummaries.Add(summary);
                    if (!filterMass || plotType == 70) materialPlots.Add(summary);
                }

                var (origMassKg, origVolMm3) = ReadModelMassAndVolume(doc, study);
                topologyConfigs.TryGetValue((documentId, study.Name), out var topoCfg);
                double? expectedTargetMassKg = topoCfg?.TargetMassKg
                    ?? (origMassKg.HasValue && topoCfg?.ReduceMassPercentage is double pct ? origMassKg.Value * (1.0 - pct / 100.0) : null);

                int maxSteps = SafeSteps(res);
                int topoStep = maxSteps > 0 ? Math.Clamp(step, 1, maxSteps) : 1;
                var stress = precomputed?.StressMpa ?? ParseNodeMinMax(mesh, res.GetMinMaxStress(stressCode, 0, topoStep, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int sErr), sErr, stressComponent, "MPa");
                var disp = precomputed?.DisplacementMm ?? ParseNodeMinMax(mesh, res.GetMinMaxDisplacement(dispCode, topoStep, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr), dErr, displacementComponent, "mm");

                return new
                {
                    mode = "topology",
                    step = topoStep,
                    // Compatibility indicator only. The API exposes result steps, not solver convergence history.
                    converged = materialPlots.Count > 0 && (!filterMass || maxSteps > 0),
                    convergenceBasis = filterMass ? "material_mass_plot_and_result_step" : "plot_present",
                    solverConvergenceVerified = false,
                    convergenceIterations = maxSteps,
                    originalMassKg = origMassKg,
                    originalVolumeMm3 = origVolMm3,
                    targetReducedMassKg = expectedTargetMassKg,
                    configuredGoal = topoCfg?.Goal ?? "best_stiffness_to_weight",
                    reduceMassPercentage = topoCfg?.ReduceMassPercentage,
                    plotSummaries,
                    materialMassPlots = materialPlots,
                    materialMassPlotsFiltered = filterMass,
                    stressMpa = stress,
                    displacementMm = disp
                };
            }

            default:
                return optimizationRecords.TryGetValue((documentId, study.Name), out var optRec) && optRec.Executed
                    ? BuildOptimizationResultsObject(optRec)
                    : null;
        }
    }

    // =========================================================================
    // 辅助解析方法
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    static (object[] history, object peaks) CollectMultiStepEnvelope(
        ICWResults res,
        int maxSteps,
        double[] stepX,
        int stressCode,
        int dispCode,
        bool includeKinematics,
        bool harmonic)
    {
        int total = Math.Max(1, maxSteps);
        // 超过 30 步时均匀采样并确保包含第 1 步与最后一步，防止超大步数导致 COM 往返耗时过长
        var stepIndices = new List<int>();
        if (total <= 30)
        {
            for (int s = 1; s <= total; s++) stepIndices.Add(s);
        }
        else
        {
            for (int i = 0; i < 30; i++)
            {
                int s = 1 + (int)Math.Round(i * (total - 1.0) / 29.0);
                if (!stepIndices.Contains(s)) stepIndices.Add(s);
            }
        }

        double peakStress = double.NegativeInfinity;
        int peakStressStep = 1;
        double? peakStressX = null;

        double peakDisp = double.NegativeInfinity;
        int peakDispStep = 1;
        double? peakDispX = null;

        double peakVel = double.NegativeInfinity;
        int peakVelStep = 1;

        double peakAcc = double.NegativeInfinity;
        int peakAccStep = 1;

        var rows = new List<object>(stepIndices.Count);
        foreach (int s in stepIndices)
        {
            double? xVal = s >= 1 && s <= stepX.Length ? stepX[s - 1] : null;
            double? sMax = harmonic
                ? TryReadHarmonicMaxStressMpa(res, stressCode, s)
                : TryReadScalarMaxStressMpa(res, stressCode, s);
            double? dMax = harmonic
                ? TryReadHarmonicMaxDispMm(res, dispCode, s)
                : TryReadScalarMaxDisplacementMm(res, dispCode, s);
            double? vMax = includeKinematics ? TryReadScalarMaxVelocityMS(res, s) : null;
            double? aMax = includeKinematics ? TryReadScalarMaxAccelerationMS2(res, s) : null;

            if (sMax.HasValue && sMax.Value > peakStress)
            {
                peakStress = sMax.Value;
                peakStressStep = s;
                peakStressX = xVal;
            }
            if (dMax.HasValue && dMax.Value > peakDisp)
            {
                peakDisp = dMax.Value;
                peakDispStep = s;
                peakDispX = xVal;
            }
            if (vMax.HasValue && vMax.Value > peakVel)
            {
                peakVel = vMax.Value;
                peakVelStep = s;
            }
            if (aMax.HasValue && aMax.Value > peakAcc)
            {
                peakAcc = aMax.Value;
                peakAccStep = s;
            }

            rows.Add(new
            {
                step = s,
                timeOrFrequency = xVal,
                maxStressMpa = sMax,
                maxDisplacementMm = dMax,
                maxVelocityMS = vMax,
                maxAccelerationMS2 = aMax
            });
        }

        var peaks = new
        {
            sampledSteps = stepIndices.Count,
            totalSteps = maxSteps,
            maxStressMpa = double.IsFinite(peakStress) ? (double?)peakStress : null,
            maxStressStep = double.IsFinite(peakStress) ? (int?)peakStressStep : null,
            maxStressTimeOrFrequency = peakStressX,
            maxDisplacementMm = double.IsFinite(peakDisp) ? (double?)peakDisp : null,
            maxDisplacementStep = double.IsFinite(peakDisp) ? (int?)peakDispStep : null,
            maxDisplacementTimeOrFrequency = peakDispX,
            maxVelocityMS = includeKinematics && double.IsFinite(peakVel) ? (double?)peakVel : null,
            maxVelocityStep = includeKinematics && double.IsFinite(peakVel) ? (int?)peakVelStep : null,
            maxAccelerationMS2 = includeKinematics && double.IsFinite(peakAcc) ? (double?)peakAcc : null,
            maxAccelerationStep = includeKinematics && double.IsFinite(peakAcc) ? (int?)peakAccStep : null
        };

        return (rows.ToArray(), peaks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double[] ReadStepTimesOrFrequencies(ICWResults res, int maxSteps)
    {
        try
        {
            var raw = res.GetTimeOrFrequencyAtEachStep2(true, out int err) as Array;
            if ((err != 0 || raw == null || raw.Length == 0))
                raw = res.GetTimeOrFrequencyAtEachStep2(false, out err) as Array;
            if (err != 0 || raw == null || raw.Length == 0) return [];

            if (maxSteps > 0 && raw.Length == maxSteps * 2
                && Math.Abs(Convert.ToDouble(raw.GetValue(0)) - 1.0) < 1e-9
                && (maxSteps < 2 || Math.Abs(Convert.ToDouble(raw.GetValue(2)) - 2.0) < 1e-9))
            {
                var paired = new double[maxSteps];
                for (int i = 0; i < maxSteps; i++)
                    paired[i] = Convert.ToDouble(raw.GetValue(i * 2 + 1));
                return paired;
            }

            return raw.Cast<object>().Select(Convert.ToDouble).ToArray();
        }
        catch
        {
            return [];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxStressMpa(ICWResults res, int stressCode, int step)
    {
        var raw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadHarmonicMaxStressMpa(ICWResults res, int stressCode, int step)
    {
        var raw = res.GetMinMaxStressForHarmonic2(stressCode, false, true, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int err);
        if (err != 0) raw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxDisplacementMm(ICWResults res, int dispCode, int step)
    {
        var raw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false, absMax: dispCode != (int)swsDisplacementComponent_e.swsDisplacementComponentURES);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadHarmonicMaxDispMm(ICWResults res, int dispCode, int step)
    {
        var raw = res.GetMinMaxDisplacementForHarmonic(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int err);
        if (err != 0) raw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxVelocityMS(ICWResults res, int step)
    {
        var raw = res.GetMinMaxVelocity((int)swsVelocityComponent_e.swsVelocityComponentVRES, step, null, (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxAccelerationMS2(ICWResults res, int step)
    {
        var raw = res.GetMinMaxAcceleration((int)swsAccelerationComponent_e.swsAccelerationComponentARES, step, null, (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMinFos(ICWResults res, int fosCode, int step)
    {
        var raw = res.GetMinMaxFactorOfSafety(true, null, fosCode, 0, out int err);
        if (err != 0) raw = res.GetMinMaxFactorOfSafety2(true, null, fosCode, 0, step, out err);
        if (err != 0 || raw is not Array arr) return null;
        if (arr.Length == 2) return Convert.ToDouble(arr.GetValue(0));
        if (arr.Length >= 4) return Convert.ToDouble(arr.GetValue(1));
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadFirstFrequencyHz(ICWResults res)
    {
        var raw = res.GetResonantFrequencies(out int err);
        if (err != 0 || raw is not Array arr || arr.Length < 4) return null;
        return Convert.ToDouble(arr.GetValue(2));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadFirstBucklingFactor(ICWResults res, int? expectedModeCount = null)
    {
        var raw = res.GetBucklingLoadFactors(out int err);
        if (err != 0 || raw is not Array arr || arr.Length < 1) return null;
        var vals = new double[arr.Length];
        for (int i = 0; i < arr.Length; i++) vals[i] = Convert.ToDouble(arr.GetValue(i));
        return EngineeringMath.IsBucklingFactorArrayPaired(vals, expectedModeCount) ? vals[1] : vals[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadMaxTemperatureC(ICWResults res, int step)
    {
        var raw = res.GetMinMaxThermal((int)swsThermalResultComponentTypes_e.swsThermalResultComponentTypes_TEMP, step, null, (int)swsTemperatureUnit_e.swsTemperatureUnitCelsius, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    static double? ExtractArrayScalar(object? raw, int err, bool takeMin, bool absMax = false)
    {
        if (err != 0 || raw is not Array arr || arr.Length < 4) return null;
        double vMin = Convert.ToDouble(arr.GetValue(1));
        double vMax = Convert.ToDouble(arr.GetValue(3));
        if (absMax) return Math.Max(Math.Abs(vMin), Math.Abs(vMax));
        return takeMin ? vMin : vMax;
    }

    object ResolveGravityOrReferenceEntity(IModelDoc2 doc, string documentId, string? explicitHandle, int preferredPlaneIndex)
    {
        if (!string.IsNullOrWhiteSpace(explicitHandle))
            return ResolveLocalRawEntity(documentId, explicitHandle!, "方向参考几何");

        var refPlanes = Features(doc).Where(f => f.GetTypeName2() == "RefPlane").ToList();
        Need(refPlanes.Count > 0, "未找到模型默认基准面，请显式传入参考基准面/平面/边句柄。");
        int idx = Math.Clamp(preferredPlaneIndex, 0, refPlanes.Count - 1);
        return refPlanes[idx];
    }

    static int ParseSolverType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "automatic" or "auto" => (int)swsSolverType_e.swsSolverTypeAutomatic,
        "direct_sparse" or "direct" => (int)swsSolverType_e.swsSolverTypeDirectSparse,
        "ffeplus" or "iterative" => (int)swsSolverType_e.swsSolverTypeFFEPlus,
        "intel" or "intel_direct_sparse" => (int)swsSolverType_e.swsSolverTypeINTEL,
        _ => throw new ArgumentException($"不支持的求解器类型 \"{value}\"；支持 automatic/direct_sparse/ffeplus/intel。")
    };

    static double LinearValueToMm(int unitCode, double val) => unitCode switch
    {
        (int)swsLinearUnit_e.swsLinearUnitMillimeters => val,
        (int)swsLinearUnit_e.swsLinearUnitCentimeters => val * 10.0,
        (int)swsLinearUnit_e.swsLinearUnitMeters => val * 1000.0,
        (int)swsLinearUnit_e.swsLinearUnitInches => val * 25.4,
        (int)swsLinearUnit_e.swsLinearUnitFeet => val * 304.8,
        _ => val
    };

    static double VelocityValueToMS(int unitCode, double val) => unitCode switch
    {
        (int)swsVelocityUnit_e.swsVelocityUnit_MillimetersPerSec => val / 1000.0,
        (int)swsVelocityUnit_e.swsVelocityUnit_CentimetersPerSec => val / 100.0,
        (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec => val,
        (int)swsVelocityUnit_e.swsVelocityUnit_InchesPerSec => val * 0.0254,
        _ => val
    };

    internal static bool TryReadCurveData(JsonElement obj, out double[]? curveData)
    {
        curveData = null;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty("timeCurve", out var cEl) && !obj.TryGetProperty("curve", out cEl))
            return false;
        if (cEl.ValueKind != JsonValueKind.Array || cEl.GetArrayLength() < 2)
            throw new ArgumentException("timeCurve/curve 必须是至少包含 2 个数据点的数组，如 [[0,0],[1,1]]。");

        var pts = new List<(double x, double y)>();
        foreach (var pt in cEl.EnumerateArray())
        {
            if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
            {
                pts.Add((pt[0].GetDouble(), pt[1].GetDouble()));
            }
            else if (pt.ValueKind == JsonValueKind.Object)
            {
                double x = OptionalDouble(pt, "x") ?? OptionalDouble(pt, "time") ?? RequiredDouble(pt, "frequencyHz");
                double y = OptionalDouble(pt, "y") ?? RequiredDouble(pt, "value");
                pts.Add((x, y));
            }
            else
            {
                throw new ArgumentException("timeCurve/curve 数据点必须为 [x, y] 或 {x, y}。");
            }
        }
        Need(pts.All(p => double.IsFinite(p.x) && double.IsFinite(p.y)), "曲线数据点必须是有限数值。");
        for (int i = 1; i < pts.Count; i++)
            Need(pts[i].x > pts[i - 1].x, "曲线横坐标（时间/频率）必须严格递增。");

        var raw = new double[1 + pts.Count * 2];
        raw[0] = pts.Count;
        for (int i = 0; i < pts.Count; i++)
        {
            raw[1 + i * 2] = pts[i].x;
            raw[2 + i * 2] = pts[i].y;
        }
        curveData = raw;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal double[]? BuildDefaultDynamicLoadCurveIfNeeded(ICWStudy study)
    {
        if (study.AnalysisType != (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic)
            return null;
        var dyn = study.DynamicStudyOptions;
        int sub = study.DynamicAnalysisSubType;
        if (dyn == null) return [2.0, 0.0, 1.0, 1.0, 1.0];

        if (sub == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeTransient)
        {
            dyn.GetTimeHistoryTimeRangeValues2(out double t0, out double t1, out _);
            double end = t1 > t0 ? t1 : 0.1;
            return [2.0, Math.Max(0.0, t0), 1.0, end, 1.0];
        }
        if (sub == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeHarmonic)
        {
            dyn.GetHarmonicFrequencyLowerLimit2(out double f0);
            dyn.GetHarmonicFrequencyUpperLimit2(out double f1);
            double low = Math.Max(0.0, f0);
            double high = f1 > low ? f1 : low + 1000.0;
            return [2.0, low, 1.0, high, 1.0];
        }
        if (sub == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom)
        {
            dyn.GetRandomVibrationFrequencyLowerLimit2(out double f0);
            dyn.GetRandomVibrationFrequencyUpperLimit2(out double f1);
            double low = Math.Max(1.0, f0);
            double high = f1 > low ? f1 : low + 2000.0;
            return [2.0, low, 1.0, high, 1.0];
        }
        return null;
    }

    static string? OptString(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        return obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    static int? OptionalInt(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        Need(el.ValueKind == JsonValueKind.Number, $"{prop} 必须是整数。");
        return el.GetInt32();
    }

    static bool OptBool(JsonElement obj, string prop, bool fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return fallback;
        return el.ValueKind == JsonValueKind.True || (el.ValueKind != JsonValueKind.False && fallback);
    }
}
