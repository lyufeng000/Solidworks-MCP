using System.Runtime.CompilerServices;
using System.Text.Json;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
}
