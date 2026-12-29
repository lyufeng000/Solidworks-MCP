using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const double RayAirOffsetM = 5e-6;     // 0.005 mm outside surface into surrounding air
    const double RayMinHitProjM = 2e-5;    // 0.020 mm minimum travel to reject grazing self-hits
    const int RayBatchChunkSize = 500;

    // ======================== 1. Full-Spectrum DFM Check (sw_dfm_check) ========================

    internal sealed record DfmCheckItem(
        string Id,
        string Category,
        string Name,
        string Status,
        bool Applicable,
        string Summary,
        object Metrics,
        object Thresholds,
        string[] AffectedFaceHandles,
        string[] AffectedEdgeHandles,
        string[] AffectedFeatureNames,
        string? Recommendation);

    internal sealed record DfmThresholds(
        string Mode,
        double MinWallThicknessMm,
        double? MaxWallThicknessMm,
        double MinDraftAngleDeg,
        double MinInternalRadiusMm,
        double MaxPocketDepthRatio,
        double MaxHoleDepthDiameterRatio,
        double MinHoleDiameterMm,
        double MinBendRadiusRatio,
        double MinHoleEdgeDistanceRatio);

    internal sealed record PartHoleInfo(
        string PrimaryFaceHandle,
        string[] FaceHandles,
        string HoleType,
        double DiameterMm,
        double DepthMm,
        double AspectRatioLD,
        double[] CenterMm,
        double[] AxisUnit,
        double[] StartMm,
        double[] EndMm,
        bool FullCircle);

    internal sealed record SheetBendInfo(
        string InnerFaceHandle,
        string? OuterFaceHandle,
        double InnerRadiusMm,
        double? OuterRadiusMm,
        double? MeasuredThicknessMm,
        double? RadiusToThicknessRatio,
        double BendAngleDeg,
        double BendLengthMm);

    internal sealed record HoleEdgeViolationInfo(
        string HoleFaceHandle,
        double HoleDiameterMm,
        double MinEdgeClearanceMm,
        double SheetThicknessMm,
        double Ratio,
        string Boundary,
        string EdgeHandle);

    internal sealed record ThinWallPairInfo(
        string Face1Handle,
        string Face2Handle,
        double ThicknessMm,
        double HeightMm,
        double HeightToThicknessRatio);

    internal sealed record NarrowChannelInfo(
        string Face1Handle,
        string Face2Handle,
        double WidthMm,
        double DepthMm,
        double DepthToWidthRatio);

    internal sealed record SharpConcaveEdgeInfo(
        string Handle,
        double ConcaveAngleDeg,
        bool IsVerticalAlongToolAxis,
        string Face1Handle,
        string Face2Handle);

    internal sealed record SlenderBossInfo(
        string FaceHandle,
        double DiameterMm,
        double HeightMm,
        double HeightToDiameterRatio);

    internal sealed record SheetMetalAnalysis(
        bool IsSheetMetalBody,
        bool HasSheetMetalFeatures,
        double? FeatureThicknessMm,
        double? FeatureBendRadiusMm,
        double? FeatureKFactor,
        bool? UseAutoRelief,
        double? ReliefRatio,
        double? DominantWallThicknessMm,
        bool HasUniformThickness,
        List<SheetBendInfo> Bends,
        List<HoleEdgeViolationInfo> HoleEdgeViolations,
        List<HoleEdgeViolationInfo> HoleEdgeMeasurements,
        List<string> UnmeasuredHoles);

    internal sealed record WallPairAnalysis(
        List<ThinWallPairInfo> ThinRibsOrWalls,
        List<NarrowChannelInfo> NarrowChannels,
        double? DominantPairThicknessMm);

    internal sealed record ConcaveCornerInfo(
        string Kind,
        string Handle,
        double? RadiusMm,
        double DepthMm,
        double? DepthToToolDiameterRatio,
        string[] FaceHandles,
        double[]? PointMm);

    /// <summary>
    /// 全维度可制造性（DFM）检查：支持 all / cnc / injection_mold / sheet_metal / fdm 模式，
    /// 基于 SOLIDWORKS 原生 B-rep 拓扑、主曲率与双向射线求交输出 pass/warning/fail 检查明细。
    /// </summary>
    public object DfmCheck(
        string document,
        string mode = "all",
        double[]? pullDirection = null,
        string? directionEntity = null,
        double? minWallThicknessMm = null,
        double? maxWallThicknessMm = null,
        double? minDraftAngleDeg = null,
        double? minInternalRadiusMm = null,
        double? maxPocketDepthRatio = null,
        double? maxHoleDepthDiameterRatio = null,
        double? minHoleDiameterMm = null,
        double? minBendRadiusRatio = null,
        double? minHoleEdgeDistanceRatio = null,
        string resolution = "medium",
        JsonElement? fdmProfile = null)
    {
        string normMode = NormalizeDfmMode(mode);
        string normRes = NormalizeRayResolution(resolution);
        Need(normMode == "fdm" || fdmProfile == null, "fdmProfile 仅适用于 mode=fdm。");
        var doc = Document(document, active: false);
        Need(doc is IPartDoc, "sw_dfm_check 仅支持零件文档（IPartDoc）。");
        var part = (IPartDoc)doc;
        var bodies = GetSolidBodiesOrThrow(part, "零件中没有可供可制造性分析的实体（SolidBody）。");
        if (normMode == "fdm")
        {
            Need(new[] { minDraftAngleDeg, minInternalRadiusMm, maxPocketDepthRatio, maxHoleDepthDiameterRatio,
                minHoleDiameterMm, minBendRadiusRatio, minHoleEdgeDistanceRatio }.All(x => x == null),
                "FDM 请仅提供打印参数和壁厚阈值。");
            var (axis, source) = ResolveDfmPullDirection(doc, document, bodies, normMode, directionEntity, pullDirection);
            return InspectFdm(doc, document, bodies, axis, source, minWallThicknessMm, maxWallThicknessMm, normRes, fdmProfile);
        }
        var thresholds = ResolveDfmThresholds(
            normMode,
            minWallThicknessMm, maxWallThicknessMm, minDraftAngleDeg, minInternalRadiusMm,
            maxPocketDepthRatio, maxHoleDepthDiameterRatio, minHoleDiameterMm,
            minBendRadiusRatio, minHoleEdgeDistanceRatio);

        var (totalVolMm3, totalAreaMm2, comMm) = SumBodiesMassProperties(bodies);
        var partBoxMm = ComputeCombinedExactBoxMm(bodies);

        // Per-call transient face geometry cache + single document activation scope (discarded on return).
        var faceCache = new FaceAnalysisCache(obj => Ref(obj, document));
        using var activateScope = ActivateScope(doc, document);

        var (pullDir, dirSource) = ResolveDfmPullDirection(doc, document, bodies, normMode, directionEntity, pullDirection, faceCache);

        // 1. 壁厚分布（采样面片内向法线射线求交）
        double effectiveMaxWallMm = thresholds.MaxWallThicknessMm ?? Math.Max(thresholds.MinWallThicknessMm * 3.5, 6.0);
        var thickRes = RunRayCastThicknessAnalysis(
            doc, document, bodies, thresholds.MinWallThicknessMm, effectiveMaxWallMm, "both", normRes, faceCache);

        // 2. B-rep 对置平面壁厚与窄槽、凹角/深腔、孔特征、锐边拓扑缺陷
        var wallPairs = AnalyzeOpposingPlanarWalls(document, bodies, pullDir, faceCache);
        var holes = ExtractPartHoles(document, bodies, faceCache);
        var sheetInfo = AnalyzeSheetMetalGeometry(doc, document, bodies, holes, wallPairs.DominantPairThicknessMm, thresholds.MinHoleEdgeDistanceRatio, faceCache);
        var defectScan = ScanBrepGeometryDefects(part, document, shortEdgeMm: 0.1, smallFaceMm2: 0.2, sliverFaceMm: 0.1, knifeAngleDeg: 15.0, faceCache);
        var sharpConcaveEdges = ScanConcaveSharpEdges(document, bodies, pullDir);
        var undercutCore = RunBidirectionalUndercutCore(doc, document, bodies, pullDir, Math.Max(0.5, thresholds.MinDraftAngleDeg), normRes, faceCache);

        var checks = new List<DfmCheckItem>();

        // Check A: 壁厚检查
        checks.Add(EvaluateWallThicknessCheck(normMode, thresholds, thickRes, sheetInfo));

        // Check B: CNC 内圆角、锐利内角与深窄腔刀具可达性
        checks.Add(EvaluateCncFilletsAndPocketsCheck(normMode, thresholds, document, bodies, pullDir, sharpConcaveEdges, wallPairs.NarrowChannels, faceCache));

        // Check C: 小孔径与孔长径比（L/D）
        checks.Add(EvaluateHoleAspectRatioCheck(normMode, thresholds, holes, sheetInfo));

        // Check D: 薄筋 / 薄立壁 / 细长凸台
        checks.Add(EvaluateThinRibsAndBossesCheck(normMode, thresholds, document, bodies, pullDir, thickRes, wallPairs.ThinRibsOrWalls, faceCache));

        // Check E: 尖角 / 零厚度边 / 狭长银面 / B-rep 内核拓扑故障
        checks.Add(EvaluateSharpEdgesAndTopologyCheck(defectScan));

        // Check F: 拔模角不足（注塑核心检查）
        checks.Add(EvaluateDraftAngleCheck(normMode, thresholds, pullDir, dirSource, undercutCore));

        // Check G: 倒扣与刀具/开模可达性
        checks.Add(EvaluateUndercutAccessibilityCheck(normMode, pullDir, undercutCore));

        // Check H: 钣金折弯半径、等壁厚与孔边距
        checks.Add(EvaluateSheetMetalCheck(normMode, thresholds, sheetInfo));

        var applicableChecks = checks.Where(c => c.Applicable).ToArray();
        int failedCount = applicableChecks.Count(c => c.Status == "fail");
        int warningCount = applicableChecks.Count(c => c.Status == "warning");
        int passedCount = applicableChecks.Count(c => c.Status == "pass");
        int notAppCount = checks.Count(c => !c.Applicable);

        string overallStatus = EngineeringMath.Status(applicableChecks.Select(c => c.Status));
        var recommendations = checks
            .Where(c => c.Applicable && c.Status != "pass" && !string.IsNullOrWhiteSpace(c.Recommendation))
            .Select(c => new { checkId = c.Id, severity = c.Status, message = c.Recommendation! })
            .ToArray();

        return new
        {
            mode = normMode,
            resolution = normRes,
            overallStatus,
            manufacturable = normMode == "all" ? null : ScreenVerdict(overallStatus),
            scope = normMode == "all" ? "跨工艺风险概览，FDM 需单独指定。未对任何工艺放行。" : "指定工艺的几何筛查，须另核实材料、设备和工艺能力。",
            evaluatedDirection = pullDir.Select(v => Math.Round(v, 8)).ToArray(),
            directionSource = dirSource,
            counts = new
            {
                totalChecks = checks.Count,
                applicable = applicableChecks.Length,
                passed = passedCount,
                unknown = applicableChecks.Count(c => c.Status == "unknown"),
                warnings = warningCount,
                failed = failedCount,
                notApplicable = notAppCount
            },
            thresholds,
            partMetrics = new
            {
                bodyCount = bodies.Length,
                totalFaces = defectScan.TotalFaces,
                totalEdges = defectScan.TotalEdges,
                volumeMm3 = Math.Round(totalVolMm3, 6),
                surfaceAreaMm2 = Math.Round(totalAreaMm2, 6),
                centerOfMassMm = comMm,
                boundingBoxMm = partBoxMm,
                isSheetMetal = sheetInfo.IsSheetMetalBody || sheetInfo.HasSheetMetalFeatures,
                minThicknessMm = thickRes.MinThicknessMm,
                maxThicknessMm = thickRes.MaxThicknessMm,
                avgWeightedThicknessMm = thickRes.AvgWeightedThicknessMm,
                thicknessIntervals = thickRes.Intervals,
                holeCount = holes.Count,
                undercutFaceCount = undercutCore.UndercutFaceCount
            },
            checks,
            recommendations
        };
    }

    static string NormalizeDfmMode(string? mode)
    {
        string raw = string.IsNullOrWhiteSpace(mode) ? "all" : mode.Trim().ToLowerInvariant();
        return raw switch
        {
            "all" => "all",
            "fdm" => "fdm",
            "cnc" or "machining" or "milling" or "cnc_machining" => "cnc",
            "injection_mold" or "mold" or "injection" or "molding" or "plastic" => "injection_mold",
            "sheet_metal" or "sheetmetal" or "sheet" => "sheet_metal",
            _ => throw new ArgumentException("mode 必须为 all、cnc、injection_mold、sheet_metal 或 fdm。")
        };
    }

    static string NormalizeRayResolution(string? resolution)
    {
        string norm = string.IsNullOrWhiteSpace(resolution) ? "medium" : resolution.Trim().ToLowerInvariant();
        Need(norm is "low" or "medium" or "high", "resolution 必须为 low、medium 或 high。");
        return norm;
    }

    static DfmThresholds ResolveDfmThresholds(
        string mode,
        double? minWallMm,
        double? maxWallMm,
        double? minDraftDeg,
        double? minRadiusMm,
        double? maxPocketRatio,
        double? maxHoleLdRatio,
        double? minHoleDiaMm,
        double? minBendRatio,
        double? minHoleEdgeRatio)
    {
        double defMinWall = mode switch { "injection_mold" => 1.2, "sheet_metal" => 0.5, _ => 1.0 };
        double? defMaxWall = mode switch { "injection_mold" => 4.5, "sheet_metal" => 12.0, _ => null };
        double defMinDraft = mode switch { "injection_mold" => 1.5, "all" => 1.0, _ => 0.0 };
        double defMinRadius = mode switch { "cnc" => 1.5, "injection_mold" => 0.5, "sheet_metal" => 0.5, _ => 1.0 };
        double defPocketRatio = mode switch { "injection_mold" => 5.0, _ => 4.0 };
        double defHoleLd = mode switch { "cnc" => 6.0, "injection_mold" => 4.0, "sheet_metal" => 3.0, _ => 5.0 };

        double effMinWall = minWallMm ?? defMinWall;
        double? effMaxWall = maxWallMm ?? defMaxWall;
        double effMinDraft = minDraftDeg ?? defMinDraft;
        double effMinRadius = minRadiusMm ?? defMinRadius;
        double effPocketRatio = maxPocketRatio ?? defPocketRatio;
        double effHoleLd = maxHoleLdRatio ?? defHoleLd;
        double effMinHoleDia = minHoleDiaMm ?? 1.0;
        double effMinBendRatio = minBendRatio ?? 1.0;
        double effHoleEdgeRatio = minHoleEdgeRatio ?? (mode == "sheet_metal" ? 2.0 : 1.5);

        Need(double.IsFinite(effMinWall) && effMinWall > 0, "minWallThicknessMm 必须大于 0。");
        Need(!effMaxWall.HasValue || (double.IsFinite(effMaxWall.Value) && effMaxWall.Value >= effMinWall), "maxWallThicknessMm 必须大于或等于 minWallThicknessMm。");
        Need(double.IsFinite(effMinDraft) && effMinDraft is >= 0 and <= 45, "minDraftAngleDeg 必须在 [0, 45] 度之间。");
        Need(double.IsFinite(effMinRadius) && effMinRadius > 0, "minInternalRadiusMm 必须大于 0。");
        Need(double.IsFinite(effPocketRatio) && effPocketRatio > 0, "maxPocketDepthRatio 必须大于 0。");
        Need(double.IsFinite(effHoleLd) && effHoleLd > 0, "maxHoleDepthDiameterRatio 必须大于 0。");
        Need(double.IsFinite(effMinHoleDia) && effMinHoleDia > 0, "minHoleDiameterMm 必须大于 0。");
        Need(double.IsFinite(effMinBendRatio) && effMinBendRatio > 0, "minBendRadiusRatio 必须大于 0。");
        Need(double.IsFinite(effHoleEdgeRatio) && effHoleEdgeRatio > 0, "minHoleEdgeDistanceRatio 必须大于 0。");

        return new DfmThresholds(mode, effMinWall, effMaxWall, effMinDraft, effMinRadius, effPocketRatio, effHoleLd, effMinHoleDia, effMinBendRatio, effHoleEdgeRatio);
    }

    (double[] Direction, string Source) ResolveDfmPullDirection(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        string mode,
        string? directionEntity,
        double[]? pullDirection,
        FaceAnalysisCache? faceCache = null)
    {
        if (!string.IsNullOrWhiteSpace(directionEntity) || pullDirection != null)
            return ResolvePullDirectionVector(doc, document, directionEntity, pullDirection, flipDirection: false);

        if (mode is "sheet_metal" or "fdm")
            return ([0.0, 0.0, 1.0], "default_Z");

        // Auto-select the principal axis (+Z, +Y, +X) with lowest undercut occluded area; tie-break favors [0,1,0] for mold, [0,0,1] for CNC
        double[][] candidates = mode == "injection_mold"
            ? [[0.0, 1.0, 0.0], [0.0, 0.0, 1.0], [1.0, 0.0, 0.0]]
            : [[0.0, 0.0, 1.0], [0.0, 1.0, 0.0], [1.0, 0.0, 0.0]];

        double bestScore = double.PositiveInfinity;
        double[] bestAxis = candidates[0];
        foreach (var cand in candidates)
        {
            var eval = RunBidirectionalUndercutCore(doc, document, bodies, cand, 0.5, "low", faceCache);
            double score = eval.UndercutSurfaceAreaMm2 * 100.0 + eval.ZeroDraftAreaMm2 * 0.1;
            if (score + 1e-3 < bestScore)
            {
                bestScore = score;
                bestAxis = cand;
            }
        }
        return (bestAxis, $"auto_principal_axis([{bestAxis[0]},{bestAxis[1]},{bestAxis[2]}])");
    }

    DfmCheckItem EvaluateWallThicknessCheck(
        string mode,
        DfmThresholds th,
        RayThicknessResult thickRes,
        SheetMetalAnalysis sheetInfo)
    {
        double? minT = thickRes.MinThicknessMm;
        double? maxT = thickRes.MaxThicknessMm;
        double? avgT = thickRes.AvgWeightedThicknessMm;
        var thinFaces = thickRes.FaceSummaries.Where(f => f.IsThinRisk).Select(f => f.Handle).ToArray();
        var thickFaces = thickRes.FaceSummaries.Where(f => f.IsThickRisk).Select(f => f.Handle).ToArray();

        bool hasThin = minT.HasValue && minT.Value < th.MinWallThicknessMm - 1e-3;
        bool severeThin = minT.HasValue && minT.Value < th.MinWallThicknessMm * 0.8;
        bool checkThick = th.MaxWallThicknessMm.HasValue;
        bool hasThickLimit = th.MaxWallThicknessMm.HasValue && maxT.HasValue && maxT.Value > th.MaxWallThicknessMm.Value + 1e-3;
        double variationRatio = (minT is > 1e-4 && maxT.HasValue) ? maxT.Value / minT.Value : 1.0;
        bool severeNonUniformMold = mode == "injection_mold" && hasThickLimit && (variationRatio > 3.5 || maxT!.Value > th.MaxWallThicknessMm!.Value * 1.5);
        bool allModeUniformWarn = mode == "all" && !th.MaxWallThicknessMm.HasValue && variationRatio > 4.0 && (maxT ?? 0) > 6.0;

        string status;
        string summary;
        string? rec = null;
        var affectedFaces = new List<string>();

        if (minT == null || (checkThick && maxT == null))
        {
            status = "unknown";
            summary = "未能获取有效壁厚射线命中，请检查实体拓扑是否封闭。";
            rec = "确认实体为闭合实体并提高采样分辨率重新检查。";
        }
        else if (hasThin)
        {
            status = (severeThin || mode == "injection_mold" || mode == "sheet_metal") ? "fail" : "warning";
            affectedFaces.AddRange(thinFaces);
            summary = $"检测到最小壁厚 {minT:F3} mm 低于工艺推荐下限 {th.MinWallThicknessMm:F2} mm（共 {thinFaces.Length} 个薄壁风险面）。";
            rec = mode == "injection_mold"
                ? $"注塑件最小壁厚建议 ≥ {th.MinWallThicknessMm:F2} mm，以防短射、填充不足和脱模顶白变形。"
                : $"建议加厚薄壁区域至 ≥ {th.MinWallThicknessMm:F2} mm，避免加工振刀变形或强度不足。";
        }
        else if (severeNonUniformMold)
        {
            status = "fail";
            affectedFaces.AddRange(thickFaces);
            summary = $"注塑壁厚存在严重厚薄不均或超厚区（最大 {maxT:F3} mm > 上限 {th.MaxWallThicknessMm:F2} mm，厚薄比 {variationRatio:F2}x）。";
            rec = $"将超厚区抽芯减薄或镂空掏胶，使壁厚尽量均匀（≤ {th.MaxWallThicknessMm:F2} mm，厚薄比 ≤ 2.5x），避免缩痕、气泡与翘曲。";
        }
        else if ((checkThick && hasThickLimit) || allModeUniformWarn)
        {
            status = "warning";
            affectedFaces.AddRange(thickFaces);
            summary = hasThickLimit
                ? $"最大壁厚 {maxT:F3} mm 超过推荐上限 {th.MaxWallThicknessMm:F2} mm（最小 {minT:F3} mm，厚薄比 {variationRatio:F2}x），请按实际工艺核查截面。"
                : $"实体壁厚差异较大（最小 {minT:F3} mm，最大 {maxT:F3} mm，比值 {variationRatio:F2}x），若采用成型工艺需注意缩痕与内应力。";
            rec = "若零件用于注塑/铸造，建议对厚大 Boss 或实心块做掏空减重，保持均匀壁厚。";
        }
        else
        {
            status = "pass";
            summary = $"壁厚分布合理：最小 {minT:F3} mm、最大 {maxT:F3} mm、面积加权平均 {avgT:F3} mm。";
        }

        return new DfmCheckItem(
            "wall_thickness",
            "壁厚分布",
            "最小/最大壁厚与均匀性检查",
            status,
            Applicable: true,
            summary,
            new
            {
                minThicknessMm = minT,
                maxThicknessMm = maxT,
                avgWeightedThicknessMm = avgT,
                thicknessVariationRatio = Math.Round(variationRatio, 3),
                thinRiskFaceCount = thinFaces.Length,
                thickRiskFaceCount = thickFaces.Length,
                intervals = thickRes.Intervals,
                sheetDominantThicknessMm = sheetInfo.DominantWallThicknessMm
            },
            new { minWallThicknessMm = th.MinWallThicknessMm, maxWallThicknessMm = th.MaxWallThicknessMm },
            affectedFaces.Distinct(StringComparer.Ordinal).ToArray(),
            [],
            thickRes.CriticalFeatureNames,
            rec);
    }

    DfmCheckItem EvaluateSharpEdgesAndTopologyCheck(BrepDefectScanResult scan)
    {
        var severeKnifeEdges = scan.KnifeEdges.Where(k => k.DihedralAngleDeg < 5.0).ToArray();
        var mildKnifeEdges = scan.KnifeEdges.Where(k => k.DihedralAngleDeg >= 5.0).ToArray();
        var severeKnifeVertices = scan.KnifeVertices.Where(v => v.MinCornerAngleDeg < 5.0).ToArray();

        bool hasFail = scan.KernelFaults.Count > 0 || severeKnifeEdges.Length > 0 || severeKnifeVertices.Length > 0;
        bool hasWarn = !hasFail && (mildKnifeEdges.Length > 0 || scan.KnifeVertices.Count > 0 || scan.SliverFaces.Count > 0 || scan.ShortEdges.Count > 0);

        string status = hasFail ? "fail" : hasWarn ? "warning" : "pass";
        var affectedFaces = scan.SliverFaces.Select(s => s.Handle)
            .Concat(scan.KnifeEdges.SelectMany(k => new[] { k.Face1Handle, k.Face2Handle }))
            .Distinct(StringComparer.Ordinal).ToArray();
        var affectedEdges = scan.KnifeEdges.Select(k => k.Handle)
            .Concat(scan.ShortEdges.Select(s => s.Handle))
            .Distinct(StringComparer.Ordinal).ToArray();

        string summary;
        string? rec = null;
        if (hasFail)
        {
            summary = $"检测到严重尖角或零厚度/拓扑故障：内核故障 {scan.KernelFaults.Count}、极锐刀刃边(<5°) {severeKnifeEdges.Length}、极锐尖角点 {severeKnifeVertices.Length}。";
            rec = "请对极锐夹角做倒角/圆角钝化（避免零厚边与崩刃/飞边烧焦），并修复 B-rep 内核 Check3 拓扑异常。";
        }
        else if (hasWarn)
        {
            summary = $"检测到潜在几何瑕疵：锐角刀刃边(<15°) {mildKnifeEdges.Length}、锐角顶点 {scan.KnifeVertices.Count}、狭长银面 {scan.SliverFaces.Count}、极短边(<0.1mm) {scan.ShortEdges.Count}。";
            rec = "建议清理多余狭长银面/极短碎边，并对小于 15° 的锐边适当加倒角或圆角过渡。";
        }
        else
        {
            summary = "B-rep 拓扑健康，无零厚度边、尖角刀刃边、狭长银面或内核几何故障。";
        }

        return new DfmCheckItem(
            "sharp_edges_and_topology",
            "尖角与拓扑",
            "尖角、零厚度边与狭长微面检查",
            status,
            Applicable: true,
            summary,
            new
            {
                kernelFaultCount = scan.KernelFaults.Count,
                knifeEdgeCount = scan.KnifeEdges.Count,
                severeKnifeEdgeCount = severeKnifeEdges.Length,
                knifeVertexCount = scan.KnifeVertices.Count,
                sliverFaceCount = scan.SliverFaces.Count,
                shortEdgeCount = scan.ShortEdges.Count,
                knifeEdges = scan.KnifeEdges.Take(20).ToArray(),
                sliverFaces = scan.SliverFaces.Take(20).ToArray(),
                kernelFaults = scan.KernelFaults.Take(20).ToArray()
            },
            new { knifeAngleDeg = 15.0, severeKnifeAngleDeg = 5.0, shortEdgeMm = 0.1, sliverFaceMm = 0.1 },
            affectedFaces,
            affectedEdges,
            [],
            rec);
    }

    // ======================== Shared B-rep Geometry & Symmetry Helpers ========================

    IBody2[] GetSolidBodiesOrThrow(IPartDoc part, string message)
    {
        var bodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
        Need(bodies.Length > 0, message);
        return bodies;
    }

    static double[] ComputeCombinedExactBoxMm(IBody2[] bodies)
    {
        double[] acc = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        foreach (var b in bodies)
        {
            var box = ExactBox(b);
            for (int i = 0; i < 3; i++)
            {
                if (box[i] < acc[i]) acc[i] = box[i];
                if (box[i + 3] > acc[i + 3]) acc[i + 3] = box[i + 3];
            }
        }
        return acc;
    }

    static int CountModelFeatures(IModelDoc2 doc)
    {
        int count = 0;
        for (var f = doc.FirstFeature() as IFeature; f != null; f = f.GetNextFeature() as IFeature)
            count++;
        return count;
    }

    // ======================== DFM Feature & Topology Scanners ========================

    static List<(double[] PointM, double WeightAreaMm2)> SampleFaceDenseWithAreaWeights(
        IFace2 face,
        double faceAreaMm2,
        int minSamples,
        int maxSamples,
        float[]? cachedTriangles = null)
    {
        try
        {
            if ((cachedTriangles ?? face.GetTessTriangles(true) as float[]) is float[] tris && tris.Length >= 9)
            {
                int triCount = tris.Length / 9;
                var rawTris = new List<(double[] V0, double[] V1, double[] V2, double AreaMm2)>(triCount);
                double sumAreaMm2 = 0;

                for (int t = 0; t < triCount; t++)
                {
                    int b = t * 9;
                    double[] v0 = [tris[b], tris[b + 1], tris[b + 2]];
                    double[] v1 = [tris[b + 3], tris[b + 4], tris[b + 5]];
                    double[] v2 = [tris[b + 6], tris[b + 7], tris[b + 8]];
                    double area = 0.5 * InspGeo.VecLen(InspGeo.VecCross([v1[0] - v0[0], v1[1] - v0[1], v1[2] - v0[2]], [v2[0] - v0[0], v2[1] - v0[1], v2[2] - v0[2]])) * 1e6;
                    if (!double.IsFinite(area) || area <= 1e-12) continue;
                    rawTris.Add((v0, v1, v2, area));
                    sumAreaMm2 += area;
                }

                if (rawTris.Count > 0 && sumAreaMm2 > 0)
                {
                    // If tessellation has fewer triangles than minSamples (e.g., 2 triangles on a large planar rectangle),
                    // subdivide each triangle barycentrically into k*k sub-triangles so partial overhangs/shadows are never missed.
                    if (rawTris.Count < minSamples)
                    {
                        int k = Math.Clamp((int)Math.Ceiling(Math.Sqrt((double)minSamples / rawTris.Count)), 2, 4);
                        var pts = new List<(double[] PointM, double WeightAreaMm2)>(rawTris.Count * k * k);
                        double areaScale = faceAreaMm2 > 0 ? faceAreaMm2 / sumAreaMm2 : 1.0;

                        foreach (var (v0, v1, v2, area) in rawTris)
                        {
                            double subWeight = (area * areaScale) / (k * k);
                            for (int i = 0; i < k; i++)
                            {
                                for (int j = 0; j < k - i; j++)
                                {
                                    // Upward sub-triangle centroid
                                    double a = (i + 1.0 / 3.0) / k;
                                    double b = (j + 1.0 / 3.0) / k;
                                    double c = 1.0 - a - b;
                                    double[] p = [c * v0[0] + a * v1[0] + b * v2[0], c * v0[1] + a * v1[1] + b * v2[1], c * v0[2] + a * v1[2] + b * v2[2]];
                                    pts.Add((InspGeo.ProjectOntoTrimmedFace(face, p), subWeight));

                                    // Inverted sub-triangle centroid
                                    if (i + j + 1 < k)
                                    {
                                        double a2 = (i + 2.0 / 3.0) / k;
                                        double b2 = (j + 2.0 / 3.0) / k;
                                        double c2 = 1.0 - a2 - b2;
                                        double[] p2 = [c2 * v0[0] + a2 * v1[0] + b2 * v2[0], c2 * v0[1] + a2 * v1[1] + b2 * v2[1], c2 * v0[2] + a2 * v1[2] + b2 * v2[2]];
                                        pts.Add((InspGeo.ProjectOntoTrimmedFace(face, p2), subWeight));
                                    }
                                }
                            }
                        }
                        if (pts.Count <= maxSamples) return pts;
                    }
                }
            }
        }
        catch { }

        return InspGeo.SampleFacePointsWithAreaWeights(face, faceAreaMm2, maxSamples, cachedTriangles);
    }
}
