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

        var fatiguePlan = normMode == "fatigue" && (act is "setup" or "create" or "configure" or "setup_and_run" or "run")
            ? PlanFatigue(sm, studyName, options) : null;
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
                configured = ConfigureAdvancedModeOptions(doc, document, sm, study, normMode, options, fatiguePlan);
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
                configured = ConfigureAdvancedModeOptions(doc, document, sm, study, normMode, options, fatiguePlan);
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
                ConfigureAdvancedModeOptions(doc, document, sm, study, normMode, options, fatiguePlan);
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
        JsonElement options, FatiguePlan? fatiguePlan)
    {
        return normMode switch
        {
            "droptest" => ConfigureDropTestStudy(doc, documentId, study, options),
            "nonlinear" => ConfigureNonlinearStudy(documentId, study, options),
            "dynamic" => ConfigureDynamicStudy(doc, documentId, study, options),
            "fatigue" => ConfigureFatigueStudy(documentId, sm, study, fatiguePlan ?? throw new InvalidOperationException("疲劳输入未通过校验。")),
            "pressure_vessel" => ConfigurePressureVesselStudy(doc, documentId, sm, study, options),
            "topology" => ConfigureTopologyStudy(documentId, study, options),
            _ => null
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
                : throw new InvalidOperationException("缺少已验证的 S-N 曲线配置，请先明确配置疲劳材料。");

            try
            {
                foreach (var srcName in cfg.AssociatedStudies)
                {
                    var (srcIdx, srcStudy) = FindStudy(sm, srcName);
                    sm.ActiveStudy = srcIdx;
                    ApplyFatigueSnCurveToStudyBodies(sm, srcStudy, cfg);
                    int reErr = srcStudy.RunAnalysis();
                    if (reErr != 0)
                        throw new InvalidOperationException($"为疲劳算例补写 S-N 曲线后重算参考算例 \"{srcName}\" 失败：{DescribeRunError(reErr)}。");
                }
            }
            finally { sm.ActiveStudy = studyIdx; }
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
