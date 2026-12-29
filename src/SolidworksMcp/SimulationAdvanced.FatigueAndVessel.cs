using System.Runtime.CompilerServices;
using System.Text.Json;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
}
