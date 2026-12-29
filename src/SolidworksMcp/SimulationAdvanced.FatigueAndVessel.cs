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
    sealed record FatigueInput(string Source, double Scale, int Step, double Cycles, int Loading, double Ratio);
    sealed record FatiguePlan(List<FatigueInput> Events, FatigueConfigRecord Curve, bool Replace,
        bool Solve, int? Alt, int? Correction, double? Factor, double? Infinite);

    static FatiguePlan PlanFatigue(ICWStudyManager sm, string studyName, JsonElement options)
    {
        static string? Text(JsonElement obj, string key)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value)) return null;
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                throw new ArgumentException($"{key} 必须是非空字符串。");
            return value.GetString();
        }
        static bool Flag(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var value)) return true;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException($"{key} 必须是布尔值。");
            return value.GetBoolean();
        }
        int? alt = null, correction = null;
        double? factor = null, infinite = null;
        var events = new List<FatigueInput>();
        bool autoSolveRef = true;
        Need(options.ValueKind is JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null, "options 必须为对象。");
        if (options.ValueKind == JsonValueKind.Object)
        {
            if (Text(options, "alternatingStress") is string altStr)
            {
                alt = altStr.Trim().ToLowerInvariant() switch
                {
                    "stress_intensity" or "intensity" or "tresca" => (int)swsFatigueAlternatingStressOption_e.swsFatigueAlternatingStressOption_StressIntensity,
                    "von_mises" or "equivalent" => (int)swsFatigueAlternatingStressOption_e.swsFatigueAlternatingStressOption_EquivalentStress,
                    "max_principal" or "p1" => (int)swsFatigueAlternatingStressOption_e.swsFatigueAlternatingStressOption_MaxAbsPrincipal,
                    _ => throw new ArgumentException($"不支持的 alternatingStress \"{altStr}\"；支持 stress_intensity/von_mises/max_principal。")
                };
            }

            if (Text(options, "meanStressCorrection") is string msc)
            {
                correction = msc.Trim().ToLowerInvariant() switch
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
                factor = kf;
            }

            if (OptionalDouble(options, "infiniteLifeCycles") is double infCycles )
            {
                Need(infCycles > 0 && double.IsFinite(infCycles), "infiniteLifeCycles 必须为正数。");
                infinite = infCycles;
            }
        }
        if (options.ValueKind == JsonValueKind.Object)
        {
            var eventElements = new List<JsonElement>();
            if (options.TryGetProperty("events", out var evArr))
            {
                Need(evArr.ValueKind == JsonValueKind.Array && evArr.GetArrayLength() > 0, "events 必须是非空数组。");
                eventElements.AddRange(evArr.EnumerateArray());
            }
            else if (Text(options, "sourceStudy") != null || Text(options, "associatedStudy") != null)
            {
                eventElements.Add(options);
            }

            autoSolveRef = Flag(options, "autoSolveReferencedStudies");
            foreach (var evItem in eventElements)
            {
                Need(evItem.ValueKind == JsonValueKind.Object, "事件必须为对象。");
                string srcName = Text(evItem, "sourceStudy") ?? Text(evItem, "associatedStudy") ?? Text(evItem, "studyName") ?? "";
                Need(!string.IsNullOrWhiteSpace(srcName), "疲劳事件必须指定已求解参考算例名称 sourceStudy。");
                var (_, srcStudy) = FindStudy(sm, srcName);
                Need(!srcName.Equals(studyName, StringComparison.OrdinalIgnoreCase), "疲劳事件不能引用自身。");
                double cycles = OptionalDouble(evItem, "cycles") ?? 100000.0;
                Need(cycles >= 1.0, "疲劳事件 cycles 必须 >= 1。");
                double scaleFactor = OptionalDouble(evItem, "scaleFactor") ?? OptionalDouble(evItem, "scale") ?? 1.0;
                Need(scaleFactor != 0.0, "疲劳事件 scaleFactor 不能为 0。");
                int assocStep = OptionalInt(evItem, "step") ?? 1;
                int solvedSteps = SafeSteps(srcStudy.Results);
                Need(autoSolveRef || solvedSteps > 0, "参考算例未求解，且已禁用自动求解。");
                Need(solvedSteps <= 0 || assocStep <= solvedSteps, "关联步号超过参考算例的结果范围。");

                double? loadRatio = OptionalDouble(evItem, "loadRatio") ?? OptionalDouble(evItem, "stressRatio");
                string? loadingTypeStr = Text(evItem, "loadingType");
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
                Need(assocStep > 0 && double.IsFinite(scaleFactor) && double.IsFinite(cycles) && double.IsFinite(ratioToApply), "疲劳事件参数无效。");
                if (loadRatio.HasValue) Need(Math.Abs(ratioToApply - loadRatio.Value) < 1e-9, "loadingType 与 loadRatio 冲突。");
                events.Add(new(srcStudy.Name, scaleFactor, assocStep, cycles, loadingTypeCode, ratioToApply));
            }
        }

        string snSource = "elastic_modulus_asme_carbon";
        double snRatio = -1.0;
        FatigueSnPoint[]? customPoints = null;
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("snCurve", out var snEl))
        {
            Need(snEl.ValueKind == JsonValueKind.Object, "snCurve 必须是对象。");
            bool points = snEl.TryGetProperty("points", out var pts);
            snSource = (Text(snEl, "source") ?? Text(snEl, "mode") ??
                (points ? "custom" : "elastic_modulus")).Trim().ToLowerInvariant();
            if (snSource is not ("custom" or "elastic_modulus" or "elastic_modulus_asme_carbon" or
                "elastic_modulus_asme_austenitic" or "asme_carbon" or "asme_austenitic"))
                throw new ArgumentException("不支持的 snCurve.source。");
            snRatio = OptionalDouble(snEl, "stressRatio") ?? -1;
            Need(double.IsFinite(snRatio), "stressRatio 必须为有限值。");
            if (snSource == "custom")
            {
                if (!points || pts.ValueKind != JsonValueKind.Array || pts.GetArrayLength() < 2)
                    throw new ArgumentException("custom S-N 曲线至少需要两个有效数据点。");
                customPoints = ParseFatigueSnPoints(pts);
            }
            else if (points) throw new ArgumentException("非 custom 曲线不能提供 points。");
        }
        var curve = new FatigueConfigRecord(events.Select(x => x.Source).Distinct().ToArray(), snSource, snRatio, customPoints);
        bool replace = events.Count != 0 && Flag(options, "replaceEvents");
        if (replace && TryFindStudy(sm, studyName, out _, out var prior) && prior != null &&
            prior.FatigueStudyOptions?.LoadingEventCount > 1)
            throw new InvalidOperationException("多事件覆盖无法保证逐项删除失败后的完整恢复，请使用独立算例或显式追加。");
        return new(events, curve, replace, autoSolveRef, alt, correction, factor, infinite);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureFatigueStudy(string documentId, ICWStudyManager sm, ICWStudy study, FatiguePlan plan)
    {
        var fOpts = study.FatigueStudyOptions ?? throw new InvalidOperationException("算例不支持疲劳选项。");
        string[] Names() => Enumerable.Range(0, fOpts.LoadingEventCount)
            .Select(i => fOpts.GetFatigueEvent(i, out _)?.Name ?? throw new InvalidOperationException("无法确认疲劳事件名称。")).ToArray();
        void Delete(string name)
        {
            fOpts.DeleteFatigueEvent(name);
            Need(!Names().Contains(name), $"删除疲劳事件 {name} 后仍可回读。");
        }
        string[] original = Names();
        Need(original.Distinct().Count() == original.Length && original.All(x => !string.IsNullOrWhiteSpace(x)),
            "原事件名称缺失或不唯一。");
        Need(!plan.Replace || original.Length <= 1, "无法保证多事件替换的完整性。");
        var addedEvents = new List<object>();
        var staged = new List<string>();
        var (fIdx, _) = FindStudy(sm, study.Name);
        if (plan.Solve)
        {
            try
            {
                foreach (string name in plan.Curve.AssociatedStudies)
                {
                    var (index, source) = FindStudy(sm, name);
                    if (SafeSteps(source.Results) <= 0) EnsureStudyMeshedAndSolved(sm, index, source);
                    int steps = SafeSteps(source.Results);
                    Need(steps > 0 && plan.Events.Where(x => x.Source == name).All(x => x.Step <= steps),
                        "求解后无法确认疲劳关联步号。");
                }
            }
            finally { sm.ActiveStudy = fIdx; }
        }
        var previousAlt = fOpts.ComputingAlternatingStressOption;
        var previousMean = fOpts.MeanStressCorrectionOption;
        var previousFactor = fOpts.FatigueStrengthReductionFactor;
        fOpts.GetInfiniteLifeSettings2(out bool wasInfinite, out double previousLimit);
        bool updatingMaterials = false;
        bool removingOriginal = false;
        try
        {
            foreach (var (source, scaleFactor, assocStep, cycles, loadingTypeCode, ratioToApply) in plan.Events)
            {
                var cwEv = fOpts.AddFatigueEventForConstantAmplitude(source, scaleFactor, assocStep, out int addEvErr);
                if (addEvErr != 0 || cwEv == null)
                    throw new InvalidOperationException($"添加恒幅疲劳事件（关联算例 \"{source}\"）失败：{EnumLabel<swsFatigueEventEndEditError_e>(addEvErr)}。");
                string name = cwEv.Name;
                Need(!string.IsNullOrWhiteSpace(name) && !original.Contains(name) && !staged.Contains(name), "新疲劳事件身份不明确。");
                staged.Add(name);
                cwEv.FatigueEventBeginEdit();
                cwEv.Cycles2 = cycles;
                if (cycles <= int.MaxValue) cwEv.Cycles = (int)Math.Round(cycles);
                cwEv.LoadingType = loadingTypeCode;
                if (loadingTypeCode == (int)swsFatigueLoadingType_e.swsFatigueLoadingType_LoadingRatio)
                    cwEv.LoadingRatio = ratioToApply;
                int evEndErr = cwEv.FatigueEventEndEdit();
                if (evEndErr != 0)
                    throw new InvalidOperationException($"保存疲劳事件 \"{cwEv.Name}\" 失败：{EnumLabel<swsFatigueEventEndEditError_e>(evEndErr)}。");
                double readCycles = cwEv.Cycles2 > 0 ? cwEv.Cycles2 : cwEv.Cycles;
                Need(Math.Abs(readCycles - cycles) <= Math.Max(1e-6, 1e-9 * cycles), "新疲劳事件循环次数回读不一致。");
                Need(cwEv.LoadingType == loadingTypeCode && (loadingTypeCode != (int)swsFatigueLoadingType_e.swsFatigueLoadingType_LoadingRatio ||
                    Math.Abs(cwEv.LoadingRatio - ratioToApply) < 1e-8), "新疲劳事件载荷比回读不一致。");
                addedEvents.Add(new { name, sourceStudy = source, cycles, scaleFactor, step = assocStep,
                    loadingType = EnumLabel<swsFatigueLoadingType_e>(loadingTypeCode), loadRatio = ratioToApply });
            }
            Need(Names().Order().SequenceEqual(original.Concat(staged).Order()), "疲劳事件列表已变化，取消替换。");
            if (plan.Alt is int alt) fOpts.ComputingAlternatingStressOption = alt;
            if (plan.Correction is int correction) fOpts.MeanStressCorrectionOption = correction;
            if (plan.Factor is double factor) fOpts.FatigueStrengthReductionFactor = factor;
            if (plan.Infinite is double limit) fOpts.SetInfiniteLifeSettings2(true, limit);
            var cfg = plan.Curve;
            if (!plan.Replace)
            {
                fatigueConfigs.TryGetValue((documentId, study.Name), out var existing);
                cfg = cfg with { AssociatedStudies = cfg.AssociatedStudies.Concat(existing?.AssociatedStudies ?? [])
                    .Concat(DiscoverFatigueAssociatedStudies(study)).Distinct().ToArray() };
            }
            updatingMaterials = true;
            var snApplied = ApplyFatigueSnCurveToStudyBodies(sm, study, cfg);
            if (plan.Replace && original.Length == 1)
            {
                removingOriginal = true;
                Delete(original[0]);
            }
            fatigueConfigs[(documentId, study.Name)] = cfg;
            return new { options = DescribeFatigueOptions(study, documentId), addedEvents, snCurve = snApplied };
        }
        catch (Exception failure)
        {
            try
            {
                if (removingOriginal && !Names().Contains(original[0]))
                    throw new InvalidOperationException("旧事件已移除，保留已写入的新事件，请回读确认。");
                foreach (var name in staged.AsEnumerable().Reverse()) Delete(name);
                if (plan.Alt.HasValue) fOpts.ComputingAlternatingStressOption = previousAlt;
                if (plan.Correction.HasValue) fOpts.MeanStressCorrectionOption = previousMean;
                if (plan.Factor.HasValue) fOpts.FatigueStrengthReductionFactor = previousFactor;
                if (plan.Infinite.HasValue) fOpts.SetInfiniteLifeSettings2(wasInfinite, previousLimit);
                Need(Names().Order().SequenceEqual(original.Order()), "事件回滚后列表不匹配。");
            }
            catch (Exception rollback) { throw new AggregateException("疲劳配置失败且事件恢复无法确认。", failure, rollback); }
            if (updatingMaterials)
                throw new InvalidOperationException($"疲劳事件已恢复，实体材料可能部分写入，请核对。{failure.Message}", failure);
            throw;
        }
    }

    static string EffectiveSnSource(int code) => (swsMaterialSNCurveSource_e)code switch
    {
        swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceUserDefined => "custom",
        swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceASMEAustenticSteel => "asme_austenitic",
        swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceASMECarbonSteel => "asme_carbon",
        _ => "unknown"
    };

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
        Need(list.All(x => double.IsFinite(x.Cycles) && double.IsFinite(x.AlternatingStressMpa * 1e6) && x.Cycles > 0 && x.AlternatingStressMpa > 0), "S-N 曲线 cycles 与 stressMpa 必须大于 0。");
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

        Need(bodies.Count > 0, "没有可写入 S-N 曲线的实体。");
        var sources = new HashSet<string>();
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
            if (mat == null) throw new InvalidOperationException($"实体 {cwBody.SolidBodyName} 缺少材料。");

            int expectedSource = ConfigureMaterialSnCurveObject(mat, cfg);
            Need(EffectiveSnSource(expectedSource) != "unknown", "材料未接受受支持的 S-N 曲线来源。");
            int mErr = cwBody.SetSolidBodyMaterial(mat);
            Need(mErr == 0, $"实体 {cwBody.SolidBodyName} 材料写入失败 ({mErr})。");
            mat = cwBody.GetSolidBodyMaterial() ?? throw new InvalidOperationException("写入后无法回读材料。");
            Need(mat.SNCurveSource == expectedSource, "材料 S-N 曲线来源回读不一致。");
            sources.Add(EffectiveSnSource(mat.SNCurveSource));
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
            mode = sources.Count == 1 ? sources.Single() : "mixed",
            requestedMode = cfg.SnSource,
            stressRatio = cfg.StressRatio,
            pointCount = cfg.CustomPoints?.Length ?? 0,
            bodies = updated
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ConfigureMaterialSnCurveObject(CWMaterial mat, FatigueConfigRecord cfg)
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
            return (int)swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceUserDefined;
        }

        string mName = (mat.MaterialName ?? "").ToLowerInvariant();
        string src = (cfg.SnSource ?? "").ToLowerInvariant();
        bool austenitic = src.Contains("austen") || (!src.Contains("carbon") &&
            (mName.Contains("304") || mName.Contains("316") || mName.Contains("austen")));
        int expected = austenitic ? (int)swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceASMEAustenticSteel
            : (int)swsMaterialSNCurveSource_e.swsMaterialSNCurveSourceASMECarbonSteel;
        mat.SNCurveSource = expected;
        return expected;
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
                loadRatio = (swsFatigueLoadingType_e)ev.LoadingType switch
                {
                    swsFatigueLoadingType_e.swsFatigueLoadingType_FullyReversed => -1.0,
                    swsFatigueLoadingType_e.swsFatigueLoadingType_ZeroBased => 0.0,
                    _ => ev.LoadingRatio
                },
                rawLoadingRatio = ev.LoadingRatio,
                associatedStudies = studies,
                scales,
                steps
            });
        }

        fatigueConfigs.TryGetValue((documentId, study.Name), out var rec);
        string? effectiveSource = null;
        if (rec != null)
        {
            var readSources = CollectTargetBodies(study, null).Select(item =>
            {
                var material = item.body.GetSolidBodyMaterial();
                return material == null ? "unknown" : EffectiveSnSource(material.SNCurveSource);
            }).Distinct().ToArray();
            effectiveSource = readSources.Length == 0 ? "unknown" : readSources.Length > 1 ? "mixed" : readSources[0];
        }
        return new
        {
            mode = "fatigue",
            eventCount = fOpts.LoadingEventCount,
            alternatingStress = EnumLabel<swsFatigueAlternatingStressOption_e>(fOpts.ComputingAlternatingStressOption),
            meanStressCorrection = EnumLabel<swsFatigueMeanStressCorrectionType_e>(fOpts.MeanStressCorrectionOption),
            strengthReductionFactor = fOpts.FatigueStrengthReductionFactor,
            infiniteLife = new { enabled = infEnabled, cycles = infCycles },
            snCurveSource = effectiveSource,
            requestedSnCurveSource = rec?.SnSource,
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
