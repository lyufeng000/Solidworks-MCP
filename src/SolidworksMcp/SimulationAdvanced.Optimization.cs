using System.Runtime.CompilerServices;
using System.Text.Json;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
}
