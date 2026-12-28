using System.Runtime.InteropServices;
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

        var (pullDir, dirSource) = ResolveDfmPullDirection(doc, document, bodies, normMode, directionEntity, pullDirection);

        // 1. 壁厚分布（采样面片内向法线射线求交）
        double effectiveMaxWallMm = thresholds.MaxWallThicknessMm ?? Math.Max(thresholds.MinWallThicknessMm * 3.5, 6.0);
        var thickRes = RunRayCastThicknessAnalysis(
            doc, document, bodies, thresholds.MinWallThicknessMm, effectiveMaxWallMm, "both", normRes);

        // 2. B-rep 对置平面壁厚与窄槽、凹角/深腔、孔特征、锐边拓扑缺陷
        var wallPairs = AnalyzeOpposingPlanarWalls(document, bodies, pullDir);
        var holes = ExtractPartHoles(document, bodies);
        var sheetInfo = AnalyzeSheetMetalGeometry(doc, document, bodies, holes, wallPairs.DominantPairThicknessMm, thresholds.MinHoleEdgeDistanceRatio);
        var defectScan = ScanBrepGeometryDefects(part, document, shortEdgeMm: 0.1, smallFaceMm2: 0.2, sliverFaceMm: 0.1, knifeAngleDeg: 15.0);
        var sharpConcaveEdges = ScanConcaveSharpEdges(document, bodies, pullDir);
        var undercutCore = RunBidirectionalUndercutCore(doc, document, bodies, pullDir, Math.Max(0.5, thresholds.MinDraftAngleDeg), normRes);

        var checks = new List<DfmCheckItem>();

        // Check A: 壁厚检查
        checks.Add(EvaluateWallThicknessCheck(normMode, thresholds, thickRes, sheetInfo));

        // Check B: CNC 内圆角、锐利内角与深窄腔刀具可达性
        checks.Add(EvaluateCncFilletsAndPocketsCheck(normMode, thresholds, document, bodies, pullDir, sharpConcaveEdges, wallPairs.NarrowChannels));

        // Check C: 小孔径与孔长径比（L/D）
        checks.Add(EvaluateHoleAspectRatioCheck(normMode, thresholds, holes, sheetInfo));

        // Check D: 薄筋 / 薄立壁 / 细长凸台
        checks.Add(EvaluateThinRibsAndBossesCheck(normMode, thresholds, document, bodies, pullDir, thickRes, wallPairs.ThinRibsOrWalls));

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
        double[]? pullDirection)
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
            var eval = RunBidirectionalUndercutCore(doc, document, bodies, cand, 0.5, "low");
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

    DfmCheckItem EvaluateCncFilletsAndPocketsCheck(
        string mode,
        DfmThresholds th,
        string document,
        IBody2[] bodies,
        double[] toolDir,
        List<SharpConcaveEdgeInfo> sharpConcaveEdges,
        List<NarrowChannelInfo> narrowChannels)
    {
        bool applicable = mode is "all" or "cnc";
        if (!applicable)
        {
            return new DfmCheckItem(
                "cnc_fillets_and_pockets", "刀具可达性", "CNC 内角半径与深窄腔检查",
                "notApplicable", Applicable: false,
                $"当前模式 {mode} 不执行 CNC 铣刀半径与型腔深径比检查。",
                new { }, new { minInternalRadiusMm = th.MinInternalRadiusMm, maxPocketDepthRatio = th.MaxPocketDepthRatio },
                [], [], [], null);
        }

        var cornerViolations = new List<ConcaveCornerInfo>();
        var deepCavities = new List<ConcaveCornerInfo>();
        double? minConcaveRadiusMm = null;
        double maxObservedPocketRatio = 0;

        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                var surf = face.GetSurface() as ISurface;
                if (surf == null || surf.IsPlane()) continue;

                string fh = Ref(face, document);
                var curv = InspGeo.EvaluateFaceCurvature(face, fh, samplesPerFace: 20, minAllowedRadiusMm: th.MinInternalRadiusMm, concaveOnly: true);
                if (curv.MinConcaveRadiusMm is not double minR) continue;

                if (!minConcaveRadiusMm.HasValue || minR < minConcaveRadiusMm.Value)
                    minConcaveRadiusMm = minR;

                double depthMm = 0;
                bool isVerticalPocketCorner = false;
                if (surf.IsCylinder() && surf.CylinderParams is double[] cp && cp.Length >= 7
                    && InspGeo.TryNormalize([cp[3], cp[4], cp[5]], out double[] cylAxis))
                {
                    InspGeo.ComputeAxialSpanAndAzimuthSectors(
                        face, [cp[0], cp[1], cp[2]], cylAxis,
                        out double sMinM, out double sMaxM, out _, out bool hasFull, out _);
                    // Only treat partial concave corners (< 355°) or slots as pocket corners; full cylinders are holes handled in hole check
                    double axialMm = Math.Max(0, (sMaxM - sMinM) * 1000.0);
                    double axisAlign = Math.Abs(InspGeo.VecDot(cylAxis, toolDir));
                    if (!hasFull && axisAlign > 0.85)
                    {
                        isVerticalPocketCorner = true;
                        depthMm = axialMm;
                    }
                    else if (!hasFull)
                    {
                        depthMm = axialMm;
                    }
                }

                double toolDiaMm = 2.0 * minR;
                double? depthRatio = isVerticalPocketCorner && toolDiaMm > 1e-4 ? depthMm / toolDiaMm : null;
                if (depthRatio.HasValue && depthRatio.Value > maxObservedPocketRatio)
                    maxObservedPocketRatio = depthRatio.Value;

                if (minR < th.MinInternalRadiusMm - 1e-4)
                {
                    cornerViolations.Add(new ConcaveCornerInfo(
                        "small_concave_fillet", fh, Math.Round(minR, 4), Math.Round(depthMm, 3),
                        depthRatio.HasValue ? Math.Round(depthRatio.Value, 3) : null, [fh], curv.CriticalPointMm));
                }

                if (depthRatio.HasValue && depthRatio.Value > th.MaxPocketDepthRatio + 1e-3)
                {
                    deepCavities.Add(new ConcaveCornerInfo(
                        "deep_narrow_pocket_corner", fh, Math.Round(minR, 4), Math.Round(depthMm, 3),
                        Math.Round(depthRatio.Value, 3), [fh], curv.CriticalPointMm));
                }
            }
        }

        // Sharp unfilleted vertical internal edges (R = 0 -> impossible with rotating end mill!)
        var verticalSharpEdges = sharpConcaveEdges.Where(e => e.IsVerticalAlongToolAxis).ToArray();
        var horizontalSharpEdges = sharpConcaveEdges.Where(e => !e.IsVerticalAlongToolAxis).ToArray();
        var deepChannels = narrowChannels.Where(c => c.DepthToWidthRatio > th.MaxPocketDepthRatio).ToArray();

        var affectedFaces = cornerViolations.Select(x => x.Handle)
            .Concat(deepCavities.Select(x => x.Handle))
            .Distinct(StringComparer.Ordinal).ToArray();
        var affectedEdges = verticalSharpEdges.Select(e => e.Handle).ToArray();

        string status;
        string summary;
        string? rec = null;

        if (cornerViolations.Count > 0 || deepCavities.Count > 0 || verticalSharpEdges.Length > 0 || deepChannels.Length > 0)
        {
            status = (cornerViolations.Count > 0 || deepCavities.Count > 0 || deepChannels.Length > 0 || (mode == "cnc" && verticalSharpEdges.Length > 0))
                ? "fail" : "warning";

            var issues = new List<string>();
            if (cornerViolations.Count > 0)
                issues.Add($"{cornerViolations.Count} 处内圆角半径过小（最小 {minConcaveRadiusMm:F3} mm < 要求 {th.MinInternalRadiusMm:F2} mm）");
            if (deepCavities.Count > 0)
                issues.Add($"{deepCavities.Count} 处深窄型腔角部深径比超标（最大 {maxObservedPocketRatio:F2}x > 上限 {th.MaxPocketDepthRatio:F2}x）");
            if (verticalSharpEdges.Length > 0)
                issues.Add($"{verticalSharpEdges.Length} 条竖直内尖角边（R=0 铣刀无法直接清根）");
            if (deepChannels.Length > 0)
                issues.Add($"{deepChannels.Length} 处窄槽深宽比超过 {th.MaxPocketDepthRatio:F2}x");

            summary = "CNC 刀具可达性与内圆角存在风险：" + string.Join("；", issues) + "。";
            rec = $"建议将型腔竖直内角半径加大至 ≥ {th.MinInternalRadiusMm:F2} mm（推荐 ≥ 槽深/{th.MaxPocketDepthRatio:F1}，避免立铣刀过长悬伸振刀或被迫使用电火花 EDM 清角）。";
        }
        else if (horizontalSharpEdges.Length > 0)
        {
            status = "pass";
            summary = $"所有内角圆角半径（最小 {(minConcaveRadiusMm.HasValue ? $"{minConcaveRadiusMm:F3} mm" : "无内圆角")}）及深窄腔深径比均满足 CNC 加工要求。";
        }
        else
        {
            status = "pass";
            summary = $"内角圆角与型腔深径比满足 CNC 加工要求（最小内圆角 {(minConcaveRadiusMm.HasValue ? $"{minConcaveRadiusMm:F3} mm" : "无内凹圆角")}）。";
        }

        return new DfmCheckItem(
            "cnc_fillets_and_pockets",
            "刀具可达性",
            "CNC 内角半径与深窄腔深径比检查",
            status,
            Applicable: true,
            summary,
            new
            {
                minConcaveRadiusMm = minConcaveRadiusMm.HasValue ? Math.Round(minConcaveRadiusMm.Value, 4) : (double?)null,
                maxObservedPocketDepthToToolDiaRatio = Math.Round(maxObservedPocketRatio, 3),
                smallCornerCount = cornerViolations.Count,
                deepNarrowCornerCount = deepCavities.Count,
                verticalSharpInternalEdgeCount = verticalSharpEdges.Length,
                narrowChannelCount = narrowChannels.Count,
                deepNarrowChannelCount = deepChannels.Length,
                cornerViolations,
                deepCavities,
                verticalSharpEdges = verticalSharpEdges.Take(20).ToArray(),
                narrowChannels = narrowChannels.Take(20).ToArray()
            },
            new { minInternalRadiusMm = th.MinInternalRadiusMm, maxPocketDepthRatio = th.MaxPocketDepthRatio },
            affectedFaces,
            affectedEdges,
            [],
            rec);
    }

    DfmCheckItem EvaluateHoleAspectRatioCheck(
        string mode,
        DfmThresholds th,
        List<PartHoleInfo> holes,
        SheetMetalAnalysis sheetInfo)
    {
        double minAllowedDia = mode == "sheet_metal" && sheetInfo.DominantWallThicknessMm is double smT
            ? Math.Max(th.MinHoleDiameterMm, smT)
            : th.MinHoleDiameterMm;

        var smallDiaHoles = holes.Where(h => h.DiameterMm < minAllowedDia - 1e-3).ToArray();
        var highLdHoles = holes.Where(h => h.AspectRatioLD > th.MaxHoleDepthDiameterRatio + 1e-3).ToArray();
        var warnLdHoles = holes.Where(h => h.AspectRatioLD <= th.MaxHoleDepthDiameterRatio + 1e-3
                                        && h.AspectRatioLD > th.MaxHoleDepthDiameterRatio * 0.75).ToArray();

        double? minDia = holes.Count > 0 ? holes.Min(h => h.DiameterMm) : null;
        double? maxLd = holes.Count > 0 ? holes.Max(h => h.AspectRatioLD) : null;

        var affectedFaces = smallDiaHoles.Concat(highLdHoles).SelectMany(h => h.FaceHandles).Distinct(StringComparer.Ordinal).ToArray();

        string status;
        string summary;
        string? rec = null;

        if (holes.Count == 0)
        {
            status = "pass";
            summary = "零件中未检测到圆柱/圆锥内孔特征。";
        }
        else if (smallDiaHoles.Length > 0 || highLdHoles.Length > 0)
        {
            status = "fail";
            var parts = new List<string>();
            if (smallDiaHoles.Length > 0)
                parts.Add($"{smallDiaHoles.Length} 个小孔直径过小（最小 {minDia:F3} mm < 下限 {minAllowedDia:F2} mm）");
            if (highLdHoles.Length > 0)
                parts.Add($"{highLdHoles.Length} 个深孔长径比超标（最大 L/D = {maxLd:F2} > 上限 {th.MaxHoleDepthDiameterRatio:F2}）");
            summary = "孔加工/成型性不满足阈值：" + string.Join("；", parts) + "。";
            rec = mode == "injection_mold"
                ? $"深孔细型芯针易受注射压力弯曲折断，建议加大孔径至 ≥ {minAllowedDia:F2} mm 并控制盲孔 L/D ≤ {th.MaxHoleDepthDiameterRatio:F1}。"
                : mode == "sheet_metal"
                ? $"钣金冲孔直径建议 ≥ 板厚（当前要求 ≥ {minAllowedDia:F2} mm），防止冲头折断；深孔需改用激光或机加工。"
                : $"小直径深孔钻削排屑困难易断钻，建议加大孔径至 ≥ {minAllowedDia:F2} mm 或缩短孔深使 L/D ≤ {th.MaxHoleDepthDiameterRatio:F1}。";
        }
        else if (warnLdHoles.Length > 0)
        {
            status = "warning";
            affectedFaces = warnLdHoles.SelectMany(h => h.FaceHandles).Distinct(StringComparer.Ordinal).ToArray();
            summary = $"共 {holes.Count} 个孔，其中 {warnLdHoles.Length} 个孔长径比接近上限（最大 L/D = {maxLd:F2}，上限 {th.MaxHoleDepthDiameterRatio:F2}）。";
            rec = "建议深孔钻削采用啄钻（Peck Drilling）或通孔对钻工艺，并注意同轴排屑。";
        }
        else
        {
            status = "pass";
            summary = $"共 {holes.Count} 个孔，最小孔径 {minDia:F3} mm、最大长径比 L/D = {maxLd:F2}，全部满足加工要求。";
        }

        return new DfmCheckItem(
            "hole_aspect_ratio",
            "孔特征检查",
            "小孔径与孔深径比（L/D）检查",
            status,
            Applicable: true,
            summary,
            new
            {
                holeCount = holes.Count,
                minDiameterMm = minDia.HasValue ? Math.Round(minDia.Value, 4) : (double?)null,
                maxAspectRatioLD = maxLd.HasValue ? Math.Round(maxLd.Value, 3) : (double?)null,
                smallDiameterCount = smallDiaHoles.Length,
                excessiveAspectRatioCount = highLdHoles.Length,
                holes
            },
            new { minHoleDiameterMm = minAllowedDia, maxHoleDepthDiameterRatio = th.MaxHoleDepthDiameterRatio },
            affectedFaces,
            [],
            [],
            rec);
    }

    DfmCheckItem EvaluateThinRibsAndBossesCheck(
        string mode,
        DfmThresholds th,
        string document,
        IBody2[] bodies,
        double[] pullDir,
        RayThicknessResult thickRes,
        List<ThinWallPairInfo> thinWalls)
    {
        bool applicable = mode is "all" or "cnc" or "injection_mold";
        if (!applicable)
        {
            return new DfmCheckItem(
                "thin_ribs_and_bosses", "筋与凸台", "薄筋/薄立壁/细长凸台检查",
                "notApplicable", Applicable: false,
                $"当前模式 {mode} 不单独执行立筋/凸台高宽比检查。",
                new { }, new { minWallThicknessMm = th.MinWallThicknessMm }, [], [], [], null);
        }

        var slenderBosses = new List<SlenderBossInfo>();
        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                var surf = face.GetSurface() as ISurface;
                if (surf == null || !surf.IsCylinder() || surf.CylinderParams is not double[] cp || cp.Length < 7)
                    continue;
                double radiusMm = Math.Abs(cp[6]) * 1000.0;
                double diaMm = 2.0 * radiusMm;
                if (!InspGeo.TryNormalize([cp[3], cp[4], cp[5]], out double[] cylAxis)) continue;

                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 1);
                if (pts.Count == 0) continue;
                var pt = pts[0].PointM;
                if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out double[] nOut)) continue;

                double projS = InspGeo.VecDot([pt[0] - cp[0], pt[1] - cp[1], pt[2] - cp[2]], cylAxis);
                double[] radial = [pt[0] - (cp[0] + projS * cylAxis[0]), pt[1] - (cp[1] + projS * cylAxis[1]), pt[2] - (cp[2] + projS * cylAxis[2])];
                double rLen = InspGeo.VecLen(radial);
                if (rLen <= 1e-7 || InspGeo.VecDot(nOut, radial) / rLen <= 1e-4) continue; // Only convex cylindrical bosses/pins

                InspGeo.ComputeAxialSpanAndAzimuthSectors(face, [cp[0], cp[1], cp[2]], cylAxis, out double sMinM, out double sMaxM, out bool[] sectors, out bool fullCircle, out _);
                double spanDeg = fullCircle ? 360.0 : sectors.Count(b => b) * 5.0;
                if (spanDeg < 180.0) continue;

                double heightMm = Math.Max(0, (sMaxM - sMinM) * 1000.0);
                double hdRatio = diaMm > 1e-4 ? heightMm / diaMm : 0;
                if (diaMm < th.MinWallThicknessMm * 1.2 || hdRatio > 4.0)
                {
                    slenderBosses.Add(new SlenderBossInfo(
                        Ref(face, document),
                        Math.Round(diaMm, 4),
                        Math.Round(heightMm, 3),
                        Math.Round(hdRatio, 3)));
                }
            }
        }

        double maxRibRatio = mode == "injection_mold" ? 4.0 : 6.0;
        var ribRiskItems = thinWalls
            .Where(w => w.ThicknessMm < th.MinWallThicknessMm || w.HeightToThicknessRatio > maxRibRatio)
            .ToArray();

        var warnRibs = thinWalls
            .Where(w => w.ThicknessMm >= th.MinWallThicknessMm && w.HeightToThicknessRatio > 3.0 && w.HeightToThicknessRatio <= maxRibRatio)
            .ToArray();

        double? nomWallMm = thickRes.AvgWeightedThicknessMm;
        var thickRibWarnings = mode == "injection_mold" && nomWallMm is > 0.5
            ? thinWalls
                .Where(w => w.ThicknessMm > nomWallMm.Value * 0.8 && w.ThicknessMm < nomWallMm.Value * 1.5 && w.HeightToThicknessRatio >= 2.0)
                .ToArray()
            : [];

        var affectedFaces = new List<string>();
        foreach (var r in ribRiskItems.Concat(warnRibs))
        {
            affectedFaces.Add(r.Face1Handle);
            affectedFaces.Add(r.Face2Handle);
        }
        foreach (var b in slenderBosses)
            affectedFaces.Add(b.FaceHandle);

        string status;
        string summary;
        string? rec = null;

        if (ribRiskItems.Length > 0 || slenderBosses.Any(b => b.DiameterMm < th.MinWallThicknessMm || b.HeightToDiameterRatio > 5.0))
        {
            status = "fail";
            summary = $"发现 {ribRiskItems.Length} 处过薄/过高薄筋薄壁，以及 {slenderBosses.Count} 处细长凸台/立柱，存在加工振刀或成型断裂风险。";
            rec = mode == "injection_mold"
                ? "建议加强筋厚度控制在主体壁厚的 50%~65%，筋高不超过筋厚的 3~4 倍，必要时增设加强肋根部圆角。"
                : $"建议加厚薄立壁至 ≥ {th.MinWallThicknessMm:F2} mm，并将立壁/凸台高厚比控制在 4:1~6:1 以内（或分步降层铣削）。";
        }
        else if (warnRibs.Length > 0 || slenderBosses.Count > 0 || thickRibWarnings.Length > 0)
        {
            status = "warning";
            summary = $"检测到 {warnRibs.Length} 处高厚比偏高薄壁、{slenderBosses.Count} 处细长凸台" +
                      (thickRibWarnings.Length > 0 ? $" 及 {thickRibWarnings.Length} 处偏厚加强筋（>80% 主体壁厚，可能引发背面缩痕）" : "") + "。";
            rec = "建议优化立筋高厚比（≤ 3:1）或对注塑筋位适当减薄并加根部 R 角。";
        }
        else
        {
            status = "pass";
            summary = "未检测到高风险薄筋、薄立壁或细长凸台特征。";
        }

        return new DfmCheckItem(
            "thin_ribs_and_bosses",
            "筋与凸台",
            "薄筋、薄立壁与细长凸台检查",
            status,
            Applicable: true,
            summary,
            new
            {
                detectedWallPairCount = thinWalls.Count,
                riskyThinWallCount = ribRiskItems.Length,
                warningThinWallCount = warnRibs.Length,
                slenderBossCount = slenderBosses.Count,
                thinWalls = thinWalls.Take(20).ToArray(),
                slenderBosses
            },
            new { minWallThicknessMm = th.MinWallThicknessMm, maxRibHeightToThicknessRatio = mode == "injection_mold" ? 4.0 : 6.0 },
            affectedFaces.Distinct(StringComparer.Ordinal).ToArray(),
            [],
            [],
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

    DfmCheckItem EvaluateDraftAngleCheck(
        string mode,
        DfmThresholds th,
        double[] pullDir,
        string dirSource,
        UndercutCoreResult uc)
    {
        bool applicable = mode is "injection_mold" or "all" && th.MinDraftAngleDeg > 0;
        if (!applicable)
        {
            return new DfmCheckItem(
                "draft_angle", "拔模分析", "脱模拔模角检查",
                "notApplicable", Applicable: false,
                $"当前模式 {mode}（拔模阈值 {th.MinDraftAngleDeg:F2}°）不强制要求拔模斜度。",
                new { pullDirection = pullDir }, new { minDraftAngleDeg = th.MinDraftAngleDeg }, [], [], [], null);
        }

        var zeroVert = uc.ZeroDraftVertical;
        double zeroDegOnlyArea = zeroVert.Where(f => Math.Abs(f.MinDraftAngleDeg) < 0.25 && Math.Abs(f.MaxDraftAngleDeg) < 0.25).Sum(f => f.AreaMm2);
        string status;
        string summary;
        string? rec = null;

        if (zeroVert.Count > 0)
        {
            status = (mode == "injection_mold" || zeroDegOnlyArea > 5.0) ? "fail" : "warning";
            summary = $"沿方向 [{pullDir[0]:F2},{pullDir[1]:F2},{pullDir[2]:F2}] 检测到 {zeroVert.Count} 个零拔模或拔模角不足面（总面积 {zeroVert.Sum(f => f.AreaMm2):F2} mm²，角度要求 ≥ {th.MinDraftAngleDeg:F2}°）。";
            rec = $"为全部竖直侧壁及筋位添加 ≥ {th.MinDraftAngleDeg:F2}° 的脱模斜度（纹理面需增至 2°~5°），避免擦伤拉毛或粘模。";
        }
        else
        {
            status = "pass";
            summary = $"沿脱模方向 [{pullDir[0]:F2},{pullDir[1]:F2},{pullDir[2]:F2}] 所有侧壁均满足 ≥ {th.MinDraftAngleDeg:F2}° 拔模要求。";
        }

        return new DfmCheckItem(
            "draft_angle",
            "拔模分析",
            "脱模拔模角充足性检查",
            status,
            Applicable: true,
            summary,
            new
            {
                pullDirection = pullDir.Select(v => Math.Round(v, 6)).ToArray(),
                directionSource = dirSource,
                insufficientDraftFaceCount = zeroVert.Count,
                insufficientDraftAreaMm2 = Math.Round(zeroVert.Sum(f => f.AreaMm2), 4),
                positiveFaceCount = uc.Positive.Count,
                negativeFaceCount = uc.Negative.Count,
                straddleFaceCount = uc.Straddle.Count
            },
            new { minDraftAngleDeg = th.MinDraftAngleDeg },
            zeroVert.Select(f => f.Handle).ToArray(),
            [],
            zeroVert.Select(f => f.FeatureName).Where(n => !string.IsNullOrEmpty(n)).Cast<string>().Distinct().ToArray(),
            rec);
    }

    DfmCheckItem EvaluateUndercutAccessibilityCheck(string mode, double[] pullDir, UndercutCoreResult uc)
    {
        bool applicable = mode is "injection_mold" or "cnc" or "all";
        if (!applicable)
        {
            return new DfmCheckItem(
                "undercut_accessibility", "倒扣与可达性", "双向射线倒扣/遮挡可达性检查",
                "notApplicable", Applicable: false, $"当前模式 {mode} 不执行倒扣抽芯检查。",
                new { }, new { }, [], [], [], null);
        }

        string status;
        string summary;
        string? rec = null;

        if (uc.UndercutFaceCount > 0)
        {
            status = mode == "injection_mold" ? "fail" : "warning";
            summary = mode == "injection_mold"
                ? $"检测到 {uc.UndercutFaceCount} 个倒扣/遮挡面（表面积 {uc.UndercutSurfaceAreaMm2:F2} mm²，投影面积 {uc.UndercutProjectedAreaMm2:F2} mm²），主模无法直接开合脱模。"
                : $"沿主轴 [{pullDir[0]:F2},{pullDir[1]:F2},{pullDir[2]:F2}] 检测到 {uc.UndercutFaceCount} 个不可直达遮挡面（面积 {uc.UndercutSurfaceAreaMm2:F2} mm²），三轴无法单次装夹加工。";
            rec = mode == "injection_mold"
                ? "请增设侧向滑块（Slider）/斜顶（Lifter）抽芯机构，或修改局部孔槽避免倒扣以降低模具成本。"
                : "建议采用多面翻面装夹、五轴定向加工，或使用 T 型槽铣刀/燕尾刀加工侧面凹槽。";
        }
        else
        {
            status = "pass";
            summary = $"沿评估方向 [{pullDir[0]:F2},{pullDir[1]:F2},{pullDir[2]:F2}] 未检测到任何几何倒扣或射线遮挡面。";
        }

        return new DfmCheckItem(
            "undercut_accessibility",
            "倒扣与可达性",
            "双向射线倒扣与开模/加工可达性检查",
            status,
            Applicable: true,
            summary,
            new
            {
                pullDirection = pullDir.Select(v => Math.Round(v, 6)).ToArray(),
                undercutFaceCount = uc.UndercutFaceCount,
                undercutSurfaceAreaMm2 = Math.Round(uc.UndercutSurfaceAreaMm2, 4),
                undercutProjectedAreaMm2 = Math.Round(uc.UndercutProjectedAreaMm2, 4),
                straddleFaceCount = uc.Straddle.Count,
                undercutFaces = uc.SideCoreUndercut.Take(20).ToArray()
            },
            new { maxUndercutFaceCount = 0 },
            uc.SideCoreUndercut.Select(f => f.Handle).ToArray(),
            [],
            uc.SideCoreUndercut.Select(f => f.FeatureName).Where(n => !string.IsNullOrEmpty(n)).Cast<string>().Distinct().ToArray(),
            rec);
    }

    DfmCheckItem EvaluateSheetMetalCheck(string mode, DfmThresholds th, SheetMetalAnalysis sm)
    {
        bool isSm = sm.IsSheetMetalBody || sm.HasSheetMetalFeatures || sm.Bends.Count > 0;
        bool applicable = mode == "sheet_metal" || (mode == "all" && isSm);
        if (!applicable)
        {
            return new DfmCheckItem(
                "sheet_metal_features", "钣金工艺", "钣金折弯半径、等壁厚与孔边距检查",
                "notApplicable", Applicable: false, "当前零件未包含钣金特征或折弯结构，跳过钣金专项检验。",
                new { isSheetMetal = false }, new { minBendRadiusRatio = th.MinBendRadiusRatio, minHoleEdgeDistanceRatio = th.MinHoleEdgeDistanceRatio },
                [], [], [], null);
        }

        double? refThickness = sm.FeatureThicknessMm ?? sm.DominantWallThicknessMm;
        var tightBends = sm.Bends.Where(b => b.RadiusToThicknessRatio is double r && r < th.MinBendRadiusRatio - 1e-3).ToArray();
        var severeBends = sm.Bends.Where(b => b.RadiusToThicknessRatio is double r && r < th.MinBendRadiusRatio * 0.5).ToArray();

        bool incomplete = !isSm || !sm.HasUniformThickness || refThickness is not > 0 ||
            sm.UnmeasuredHoles.Count > 0 || sm.Bends.Any(b => b.RadiusToThicknessRatio == null || b.OuterFaceHandle == null);
        var affectedFaces = tightBends.Select(b => b.InnerFaceHandle)
            .Concat(sm.HoleEdgeViolations.Select(v => v.HoleFaceHandle))
            .Distinct(StringComparer.Ordinal).ToArray();

        string status;
        string summary;
        string? rec = null;

        if (severeBends.Length > 0 || tightBends.Length > 0 || sm.HoleEdgeViolations.Count > 0)
        {
            status = "fail";
            var issues = new List<string>();
            if (tightBends.Length > 0)
                issues.Add($"{tightBends.Length} 处折弯内圆角过小（R/T 低于 {th.MinBendRadiusRatio:F2}）");
            if (sm.HoleEdgeViolations.Count > 0)
                issues.Add($"{sm.HoleEdgeViolations.Count} 处孔边距/孔至折弯距离小于 {th.MinHoleEdgeDistanceRatio:F2}×T");
            summary = "钣金工艺性不满足规范：" + string.Join("；", issues) + "。";
            rec = $"建议折弯内半径 R ≥ {th.MinBendRadiusRatio:F2}×板厚（{refThickness?.ToString("F2") ?? "T"} mm），避免外侧拉裂；孔边至板边/折弯根部距离 ≥ {th.MinHoleEdgeDistanceRatio:F2}×板厚，防止折弯拉料导致孔变形。";
        }
        else if (incomplete)
        {
            status = "unknown";
            summary = "缺少可靠的钣金板厚、折弯或局部孔边距证据。";
            rec = "按实体分别核对实际板厚、展开轮廓、折弯和未测孔。";
        }
        else
        {
            status = "pass";
            summary = $"已测项目符合所给阈值（参考板厚 {refThickness?.ToString("F3") ?? "N/A"} mm，共检测 {sm.Bends.Count} 处折弯，折弯半径与孔边距均满足要求）。";
        }

        return new DfmCheckItem(
            "sheet_metal_features",
            "钣金工艺",
            "钣金折弯半径比（R/T）、等壁厚与孔边距检查",
            status,
            Applicable: true,
            summary,
            new
            {
                isSheetMetalBody = sm.IsSheetMetalBody,
                hasSheetMetalFeatures = sm.HasSheetMetalFeatures,
                referenceThicknessMm = refThickness.HasValue ? Math.Round(refThickness.Value, 4) : (double?)null,
                featureBendRadiusMm = sm.FeatureBendRadiusMm,
                featureKFactor = sm.FeatureKFactor,
                useAutoRelief = sm.UseAutoRelief,
                reliefRatio = sm.ReliefRatio,
                hasUniformThickness = sm.HasUniformThickness,
                bendCount = sm.Bends.Count,
                tightBendCount = tightBends.Length,
                holeEdgeViolationCount = sm.HoleEdgeViolations.Count,
                bends = sm.Bends,
                holeEdgeViolations = sm.HoleEdgeViolations,
                holeEdgeMeasurements = sm.HoleEdgeMeasurements,
                unmeasuredHoles = sm.UnmeasuredHoles
            },
            new { minBendRadiusRatio = th.MinBendRadiusRatio, minHoleEdgeDistanceRatio = th.MinHoleEdgeDistanceRatio },
            affectedFaces,
            [],
            [],
            rec);
    }

    // ======================== 2. Bidirectional Undercut & Parting Check (sw_undercut_check) ========================

    internal sealed record UndercutFaceDetail(
        string Handle,
        string SurfaceType,
        string? FeatureName,
        double AreaMm2,
        double MinDraftAngleDeg,
        double MaxDraftAngleDeg,
        string Classification,
        double UndercutAreaMm2,
        double UndercutProjectedAreaMm2,
        double UndercutFraction,
        double OccludedPlusRatio,
        double OccludedMinusRatio,
        bool PartialUndercut,
        string[] UndercutKinds,
        double[]? RecommendedSliderDirection);

    internal sealed record UndercutCoreResult(
        double[] PullDirection,
        int TotalFaces,
        double TotalAreaMm2,
        int TotalRaySamples,
        int UndercutFaceCount,
        double UndercutSurfaceAreaMm2,
        double UndercutProjectedAreaMm2,
        double ZeroDraftAreaMm2,
        double AreaWeightedAvgDraftAngleDeg,
        double MinObservedDraftAngleDeg,
        double MaxObservedDraftAngleDeg,
        List<UndercutFaceDetail> Positive,
        List<UndercutFaceDetail> Negative,
        List<UndercutFaceDetail> ZeroDraftVertical,
        List<UndercutFaceDetail> SideCoreUndercut,
        List<UndercutFaceDetail> Straddle,
        object[] AngleHistogram);

    internal sealed record BidirectionalSample(
        int FaceIndex,
        double WeightAreaMm2,
        double[] PointM,
        double[] NormalOut,
        double DotPull,
        double DraftAngleDeg);

    /// <summary>
    /// 精确倒扣与分型面检查：沿指定脱模方向（默认 [0,1,0]）执行 +pull / -pull 双向射线求交，
    /// 结合表面法向点积 dot(n, pull) 精确区分正拔模面、负拔模面、零拔模垂直面、侧抽芯/内倒扣面与跨模面。
    /// </summary>
    public object UndercutCheck(
        string document,
        double[]? pullDirection = null,
        string? directionEntity = null,
        bool flipDirection = false,
        double minDraftAngleDeg = 0.5,
        string resolution = "medium",
        bool evaluateCandidateDirections = false)
    {
        Need(double.IsFinite(minDraftAngleDeg) && minDraftAngleDeg is > 0 and <= 89.0, "minDraftAngleDeg 必须在 (0, 89] 度之间。");
        string normRes = NormalizeRayResolution(resolution);

        var doc = Document(document, active: false);
        Need(doc is IPartDoc, "sw_undercut_check 仅支持零件文档（IPartDoc）。");
        var part = (IPartDoc)doc;

        var bodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
        if (bodies.Length == 0)
            bodies = Items(part.GetBodies2((int)swBodyType_e.swSheetBody, false)).Cast<IBody2>().ToArray();
        Need(bodies.Length > 0, "零件中没有可供倒扣检查的实体或片体。");

        double[] effectivePull = pullDirection ?? (string.IsNullOrWhiteSpace(directionEntity) ? [0.0, 1.0, 0.0] : null!);
        var (pullDir, dirSource) = ResolvePullDirectionVector(doc, document, directionEntity, effectivePull, flipDirection);
        if (pullDirection == null && string.IsNullOrWhiteSpace(directionEntity))
            dirSource = flipDirection ? "default_[0,1,0]_flipped" : "default_[0,1,0]";

        var core = RunBidirectionalUndercutCore(doc, document, bodies, pullDir, minDraftAngleDeg, normRes);

        object[]? candidateEvaluations = null;
        double[]? recommendedPullDir = null;
        if (evaluateCandidateDirections)
        {
            double[][] dirs = [[1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0], [0, 0, 1], [0, 0, -1]];
            var evals = new List<(double[] Dir, UndercutCoreResult Res)>();
            foreach (var d in dirs)
            {
                var r = RunBidirectionalUndercutCore(doc, document, bodies, d, minDraftAngleDeg, "low");
                evals.Add((d, r));
            }
            var best = evals.OrderBy(e => e.Res.UndercutSurfaceAreaMm2)
                            .ThenBy(e => e.Res.ZeroDraftAreaMm2)
                            .ThenByDescending(e => InspGeo.VecDot(e.Dir, pullDir))
                            .First();
            recommendedPullDir = best.Dir;
            candidateEvaluations = evals.Select(e => (object)new
            {
                direction = e.Dir,
                isUndercutFree = e.Res.UndercutFaceCount == 0,
                undercutFaceCount = e.Res.UndercutFaceCount,
                undercutSurfaceAreaMm2 = Math.Round(e.Res.UndercutSurfaceAreaMm2, 4),
                undercutProjectedAreaMm2 = Math.Round(e.Res.UndercutProjectedAreaMm2, 4),
                zeroDraftFaceCount = e.Res.ZeroDraftVertical.Count,
                zeroDraftAreaMm2 = Math.Round(e.Res.ZeroDraftAreaMm2, 4),
                straddleFaceCount = e.Res.Straddle.Count
            }).ToArray();
        }

        var advice = BuildUndercutManufacturabilityAdvice(pullDir, minDraftAngleDeg, core, recommendedPullDir);

        static object PackCategory(List<UndercutFaceDetail> items) => new
        {
            count = items.Count,
            totalAreaMm2 = Math.Round(items.Sum(x => x.AreaMm2), 6),
            faceHandles = items.Select(x => x.Handle).ToArray(),
            faces = items
        };

        return new
        {
            pullDirection = pullDir.Select(v => Math.Round(v, 8)).ToArray(),
            directionSource = dirSource,
            flipDirection,
            minDraftAngleDeg,
            resolution = normRes,
            bodyCount = bodies.Length,
            totalFaces = core.TotalFaces,
            totalSurfaceAreaMm2 = Math.Round(core.TotalAreaMm2, 6),
            analyzedRayCount = core.TotalRaySamples,
            bidirectionalRaysCast = core.TotalRaySamples * 2,
            hasUndercut = core.UndercutFaceCount > 0,
            undercutFaceCount = core.UndercutFaceCount,
            undercutSurfaceAreaMm2 = Math.Round(core.UndercutSurfaceAreaMm2, 6),
            undercutProjectedAreaMm2 = Math.Round(core.UndercutProjectedAreaMm2, 6),
            needsDraftCount = core.ZeroDraftVertical.Count,
            straddleCount = core.Straddle.Count,
            summaryCounts = new
            {
                positive = core.Positive.Count,
                negative = core.Negative.Count,
                zeroDraftVertical = core.ZeroDraftVertical.Count,
                sideCoreUndercut = core.SideCoreUndercut.Count,
                straddle = core.Straddle.Count
            },
            angleStats = new
            {
                minDraftAngleDeg = Math.Round(core.MinObservedDraftAngleDeg, 4),
                maxDraftAngleDeg = Math.Round(core.MaxObservedDraftAngleDeg, 4),
                areaWeightedAvgDraftAngleDeg = Math.Round(core.AreaWeightedAvgDraftAngleDeg, 4),
                histogram = core.AngleHistogram
            },
            positive = PackCategory(core.Positive),
            negative = PackCategory(core.Negative),
            zeroDraftVertical = PackCategory(core.ZeroDraftVertical),
            sideCoreUndercut = PackCategory(core.SideCoreUndercut),
            straddle = PackCategory(core.Straddle),
            candidateDirections = candidateEvaluations,
            recommendedPullDirection = recommendedPullDir,
            partingAdvice = advice
        };
    }

    UndercutCoreResult RunBidirectionalUndercutCore(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        double[] pullDir,
        double minDraftAngleDeg,
        string resolution)
    {
        (int minSamples, int maxSamples) = resolution switch
        {
            "low" => (4, 9),
            "high" => (16, 49),
            _ => (9, 25)
        };

        var faceMeta = new List<(IFace2 Face, ISurface? Surf, string Handle, string SurfType, string? FeatureName, double AreaMm2, double MinDeg, double MaxDeg)>();
        var samples = new List<BidirectionalSample>();
        var seenFaces = new HashSet<string>(StringComparer.Ordinal);
        double totalAreaMm2 = 0;

        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                string fh = Ref(face, document);
                if (!seenFaces.Add(fh)) continue;

                var surf = face.GetSurface() as ISurface;
                string sType = InspGeo.SurfaceTypeName(surf?.Identity() ?? 0);
                string? featName = (face.GetFeature() as IFeature)?.Name;
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                totalAreaMm2 += areaMm2;

                var (minDeg, maxDeg) = InspGeo.ComputeFaceDraftAngleRangeDeg(face, surf, areaMm2, pullDir);
                int fIdx = faceMeta.Count;
                faceMeta.Add((face, surf, fh, sType, featName, areaMm2, minDeg, maxDeg));

                // Subdivide large triangles so 2-triangle planar faces still get dense spatial ray coverage
                var facePts = SampleFaceDenseWithAreaWeights(face, areaMm2, minSamples, maxSamples);
                foreach (var (ptM, wMm2) in facePts)
                {
                    if (InspGeo.TryEvaluateFaceOutwardNormal(face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                    {
                        double dot = Math.Clamp(InspGeo.VecDot(nOut, pullDir), -1.0, 1.0);
                        double deg = Math.Asin(dot) * (180.0 / Math.PI);
                        samples.Add(new BidirectionalSample(fIdx, wMm2, ptM, nOut, dot, deg));
                    }
                }
            }
        }

        // Cast bidirectional rays: +pullDir and -pullDir
        bool[] blockedPlus = CastPullRayOcclusionBatch(doc, document, bodies, samples, pullDir, positiveDir: true);
        bool[] blockedMinus = CastPullRayOcclusionBatch(doc, document, bodies, samples, pullDir, positiveDir: false);

        double sinZeroTol = Math.Sin(Math.Min(0.25, minDraftAngleDeg * 0.5) * Math.PI / 180.0);
        double straddleZeroTolDeg = Math.Min(0.05, minDraftAngleDeg * 0.1);
        const double thresholdEpsDeg = 1e-4;

        var perFaceSamples = new List<(int SampleIdx, bool IsUndercut, string Kind, bool BPlus, bool BMinus)>[faceMeta.Count];
        for (int i = 0; i < faceMeta.Count; i++) perFaceSamples[i] = [];

        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            bool bp = blockedPlus[i];
            bool bm = blockedMinus[i];
            bool isUc;
            string kind;

            if (s.DotPull > sinZeroTol)
            {
                isUc = bp;
                kind = bp ? "trapped_upward_ledge" : "clear_positive";
            }
            else if (s.DotPull < -sinZeroTol)
            {
                isUc = bm;
                kind = bm ? "overhang_or_dovetail_underside" : "clear_negative";
            }
            else
            {
                isUc = bp && bm;
                kind = isUc ? "internal_vertical_slot" : "vertical_wall";
            }

            perFaceSamples[s.FaceIndex].Add((i, isUc, kind, bp, bm));
        }

        var positive = new List<UndercutFaceDetail>();
        var negative = new List<UndercutFaceDetail>();
        var zeroDraft = new List<UndercutFaceDetail>();
        var sideCore = new List<UndercutFaceDetail>();
        var straddle = new List<UndercutFaceDetail>();

        double totalUcSurfaceMm2 = 0;
        double totalUcProjectedMm2 = 0;
        double weightedAngleSum = 0;
        double weightedAngleDenom = 0;
        double globalMinDeg = double.PositiveInfinity;
        double globalMaxDeg = double.NegativeInfinity;

        // 5 angle bins: [<-5], [-5,-minDraft], [-minDraft,+minDraft], [+minDraft,+5], [>+5]
        var binCounts = new int[5];
        var binAreas = new double[5];

        for (int fIdx = 0; fIdx < faceMeta.Count; fIdx++)
        {
            var meta = faceMeta[fIdx];
            var list = perFaceSamples[fIdx];
            if (meta.MinDeg < globalMinDeg) globalMinDeg = meta.MinDeg;
            if (meta.MaxDeg > globalMaxDeg) globalMaxDeg = meta.MaxDeg;

            double sumW = 0, ucW = 0, ucProjW = 0, bpW = 0, bmW = 0;
            var ucKinds = new HashSet<string>(StringComparer.Ordinal);
            var ucNormals = new List<double[]>();

            foreach (var item in list)
            {
                var s = samples[item.SampleIdx];
                sumW += s.WeightAreaMm2;
                weightedAngleSum += s.DraftAngleDeg * s.WeightAreaMm2;
                weightedAngleDenom += s.WeightAreaMm2;
                if (item.BPlus) bpW += s.WeightAreaMm2;
                if (item.BMinus) bmW += s.WeightAreaMm2;
                if (item.IsUndercut)
                {
                    ucW += s.WeightAreaMm2;
                    ucProjW += s.WeightAreaMm2 * Math.Abs(s.DotPull);
                    ucKinds.Add(item.Kind);
                    ucNormals.Add(s.NormalOut);
                }
            }

            double ucFraction = sumW > 0 ? Math.Clamp(ucW / sumW, 0.0, 1.0) : 0.0;
            double ucAreaMm2 = meta.AreaMm2 * ucFraction;
            double ucProjMm2 = sumW > 0 ? meta.AreaMm2 * (ucProjW / sumW) : 0.0;
            double occPlusRatio = sumW > 0 ? bpW / sumW : 0.0;
            double occMinusRatio = sumW > 0 ? bmW / sumW : 0.0;

            bool isUndercut = ucFraction >= 0.05 || ucAreaMm2 > 0.05;
            bool isPartial = isUndercut && ucFraction is > 0.01 and < 0.95;

            string category;
            if (isUndercut)
            {
                category = "side_core_undercut";
                totalUcSurfaceMm2 += ucAreaMm2;
                totalUcProjectedMm2 += ucProjMm2;
                if (meta.Surf != null && (meta.Surf.IsCylinder() || meta.Surf.IsCone()) && meta.MinDeg < -straddleZeroTolDeg && meta.MaxDeg > straddleZeroTolDeg)
                    ucKinds.Add("cross_hole_or_curved_undercut");
            }
            else if (meta.MinDeg < -straddleZeroTolDeg && meta.MaxDeg > straddleZeroTolDeg)
            {
                category = "straddle";
            }
            else if (meta.MinDeg >= minDraftAngleDeg - thresholdEpsDeg)
            {
                category = "positive";
            }
            else if (meta.MaxDeg <= -minDraftAngleDeg + thresholdEpsDeg)
            {
                category = "negative";
            }
            else
            {
                category = "zero_draft_vertical";
            }

            // Histogram assignment by midpoint draft angle
            double midDeg = 0.5 * (meta.MinDeg + meta.MaxDeg);
            int bin = midDeg < -5.0 ? 0
                : midDeg <= -minDraftAngleDeg ? 1
                : midDeg < minDraftAngleDeg ? 2
                : midDeg <= 5.0 ? 3
                : 4;
            binCounts[bin]++;
            binAreas[bin] += meta.AreaMm2;

            double[]? sliderDir = isUndercut
                ? SuggestSliderDirection(ucNormals, pullDir)
                : null;

            var detail = new UndercutFaceDetail(
                meta.Handle,
                meta.SurfType,
                meta.FeatureName,
                Math.Round(meta.AreaMm2, 6),
                Math.Round(meta.MinDeg, 6),
                Math.Round(meta.MaxDeg, 6),
                category,
                Math.Round(ucAreaMm2, 6),
                Math.Round(ucProjMm2, 6),
                Math.Round(ucFraction, 4),
                Math.Round(occPlusRatio, 4),
                Math.Round(occMinusRatio, 4),
                isPartial,
                ucKinds.OrderBy(x => x).ToArray(),
                sliderDir);

            switch (category)
            {
                case "side_core_undercut": sideCore.Add(detail); break;
                case "straddle": straddle.Add(detail); break;
                case "positive": positive.Add(detail); break;
                case "negative": negative.Add(detail); break;
                default: zeroDraft.Add(detail); break;
            }
        }

        string[] binLabels = [$"< -5°", $"[-5°, -{minDraftAngleDeg:F1}°]", $"(-{minDraftAngleDeg:F1}°, +{minDraftAngleDeg:F1}°)", $"[+{minDraftAngleDeg:F1}°, +5°]", "> +5°"];
        var histogram = Enumerable.Range(0, 5).Select(i => (object)new
        {
            range = binLabels[i],
            faceCount = binCounts[i],
            areaMm2 = Math.Round(binAreas[i], 4)
        }).ToArray();

        double avgDeg = weightedAngleDenom > 0 ? weightedAngleSum / weightedAngleDenom : 0.0;
        if (!double.IsFinite(globalMinDeg)) globalMinDeg = 0.0;
        if (!double.IsFinite(globalMaxDeg)) globalMaxDeg = 0.0;

        return new UndercutCoreResult(
            pullDir,
            faceMeta.Count,
            totalAreaMm2,
            samples.Count,
            sideCore.Count,
            totalUcSurfaceMm2,
            totalUcProjectedMm2,
            zeroDraft.Sum(x => x.AreaMm2),
            avgDeg,
            globalMinDeg,
            globalMaxDeg,
            positive,
            negative,
            zeroDraft,
            sideCore,
            straddle,
            histogram);
    }

    bool[] CastPullRayOcclusionBatch(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        List<BidirectionalSample> samples,
        double[] pullDir,
        bool positiveDir)
    {
        var blocked = new bool[samples.Count];
        if (samples.Count == 0) return blocked;

        double sign = positiveDir ? 1.0 : -1.0;
        double[] rayDir = [pullDir[0] * sign, pullDir[1] * sign, pullDir[2] * sign];

        string? prevActiveTitle = (App.ActiveDoc as IModelDoc2)?.GetTitle();
        bool switched = false;
        if (!Same(doc, App.ActiveDoc))
        {
            Activate(document);
            switched = true;
        }

        try
        {
            int options = (int)swRayPtsOpts_e.swRayPtsOptsNORMALS | (int)swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT;

            for (int start = 0; start < samples.Count; start += RayBatchChunkSize)
            {
                int count = Math.Min(RayBatchChunkSize, samples.Count - start);
                var basePoints = new double[count * 3];
                var vectors = new double[count * 3];

                for (int i = 0; i < count; i++)
                {
                    var s = samples[start + i];
                    basePoints[i * 3] = s.PointM[0] + RayAirOffsetM * s.NormalOut[0];
                    basePoints[i * 3 + 1] = s.PointM[1] + RayAirOffsetM * s.NormalOut[1];
                    basePoints[i * 3 + 2] = s.PointM[2] + RayAirOffsetM * s.NormalOut[2];
                    vectors[i * 3] = rayDir[0];
                    vectors[i * 3 + 1] = rayDir[1];
                    vectors[i * 3 + 2] = rayDir[2];
                }

                int hitCount = InvokeRayIntersections(doc, bodies, basePoints, vectors, options);
                if (hitCount > 0 && doc.GetRayIntersectionsPoints() is double[] rawHits && rawHits.Length >= hitCount * 6)
                {
                    int stride = rawHits.Length % hitCount == 0 ? rawHits.Length / hitCount : 9;
                    for (int h = 0; h < hitCount; h++)
                    {
                        int baseIdx = h * stride;
                        if (baseIdx + 5 >= rawHits.Length) break;
                        int localIdx = (int)Math.Round(rawHits[baseIdx + 1]);
                        if ((uint)localIdx >= (uint)count) continue;

                        double bx = basePoints[localIdx * 3];
                        double by = basePoints[localIdx * 3 + 1];
                        double bz = basePoints[localIdx * 3 + 2];
                        double projM = (rawHits[baseIdx + 3] - bx) * rayDir[0]
                                     + (rawHits[baseIdx + 4] - by) * rayDir[1]
                                     + (rawHits[baseIdx + 5] - bz) * rayDir[2];
                        if (projM > RayMinHitProjM)
                            blocked[start + localIdx] = true;
                    }
                }
            }
        }
        finally
        {
            if (switched && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
            }
        }

        return blocked;
    }

    static double[]? SuggestSliderDirection(
        List<double[]> ucNormals,
        double[] pullDir)
    {
        if (ucNormals.Count == 0) return null;
        double sx = 0, sy = 0, sz = 0;
        foreach (var n in ucNormals) { sx += n[0]; sy += n[1]; sz += n[2]; }
        // Project average outward normal onto plane perpendicular to pullDir
        double[] avg = [sx, sy, sz];
        double along = InspGeo.VecDot(avg, pullDir);
        double[] perp = [avg[0] - along * pullDir[0], avg[1] - along * pullDir[1], avg[2] - along * pullDir[2]];
        if (InspGeo.TryNormalize(perp, out double[] unitPerp))
            return unitPerp.Select(v => Math.Round(v, 4)).ToArray();

        // If outward normals are purely along ±pullDir (e.g. horizontal T-slot ceiling/floor), pick an orthogonal axis
        InspGeo.BuildOrthonormalBasis(pullDir, out double[] u, out double[] v);
        // Pick principal axis most aligned with u
        double[][] orthAxes = [[1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0], [0, 0, 1], [0, 0, -1]];
        var validAxes = orthAxes.Where(a => Math.Abs(InspGeo.VecDot(a, pullDir)) < 0.1).ToArray();
        return validAxes.Length > 0 ? validAxes[0] : u.Select(x => Math.Round(x, 4)).ToArray();
    }

    static object BuildUndercutManufacturabilityAdvice(double[] pullDir, double minDraftDeg, UndercutCoreResult core, double[]? recommendedPullDir)
    {
        var recs = new List<string>();
        if (core.UndercutFaceCount > 0)
            recs.Add($"检测到 {core.UndercutFaceCount} 个倒扣面（表面积 {core.UndercutSurfaceAreaMm2:F2} mm²），主分型方向无法脱模，需配置侧抽芯滑块（Slider）/斜顶（Lifter）或调整局部结构。");
        else
            recs.Add($"沿脱模方向 [{pullDir[0]:F2},{pullDir[1]:F2},{pullDir[2]:F2}] 无侧抽芯倒扣，主开模方向可行。");

        if (core.ZeroDraftVertical.Count > 0)
            recs.Add($"有 {core.ZeroDraftVertical.Count} 个零拔模或拔模不足面（面积 {core.ZeroDraftAreaMm2:F2} mm²），建议增加 ≥ {minDraftDeg:F1}° 拔模斜度以防粘模擦伤。");
        if (core.Straddle.Count > 0)
            recs.Add($"有 {core.Straddle.Count} 个跨模（Straddle）面跨过分型轮廓线，分型面需沿其最大轮廓线设计或采用阶梯分型面。");
        if (recommendedPullDir != null && InspGeo.VecDist(recommendedPullDir, pullDir) > 0.1)
            recs.Add($"多方向对比显示更优主脱模方向为 [{recommendedPullDir[0]:F2},{recommendedPullDir[1]:F2},{recommendedPullDir[2]:F2}]。");

        return new
        {
            partingNormal = pullDir.Select(v => Math.Round(v, 6)).ToArray(),
            needsSideCore = core.UndercutFaceCount > 0,
            needsSteppedParting = core.Straddle.Count > 0,
            needsDraftModification = core.ZeroDraftVertical.Count > 0,
            recommendations = recs
        };
    }

    // ======================== 3. Geometric & Topological Symmetry Check (sw_symmetry_check) ========================

    internal sealed record SymmetryPlaneSpec(string Name, double[] OriginM, double[] NormalUnit);

    internal sealed record FaceSymmetrySampleMeta(
        string Handle,
        string SurfaceType,
        double AreaMm2,
        double[] BoxMm,
        List<(double[] PointM, double[] NormalOut)> Samples,
        IFace2 FaceRef);

    internal sealed record PlaneEvaluationResult(
        SymmetryPlaneSpec Plane,
        double TotalVolumeMm3,
        double SymmetricVolumeMm3,
        double AsymmetricVolumeMm3,
        double SymmetryRatio,
        string VolumeMethod,
        double CentroidOffsetMm,
        double CentroidSignedOffsetMm,
        int SymmetricFaceCount,
        int AsymmetricFaceCount,
        int SelfSymmetricFaceCount,
        int PairedSymmetricFaceCount,
        double SymmetricFaceAreaMm2,
        double AsymmetricFaceAreaMm2,
        double FaceAreaSymmetryRatio,
        string[] SymmetricFaceHandles,
        string[] AsymmetricFaceHandles,
        List<object> AsymmetricFaceDetails,
        bool IsSymmetric);

    /// <summary>
    /// 精确几何与拓扑对称性检查：支持指定基准平面（XY/YZ/XZ/实体/原点+法向）或自动扫描主轴与包围盒中心对称面，
    /// 并支持按需旋转对称检查。全程仅使用临时内存副本，并在 finally 严格释放所有 COM 对象，绝不修改或污染用户模型。
    /// </summary>
    public object SymmetryCheck(
        string document,
        string? plane = null,
        double[]? planeOriginMm = null,
        double[]? planeNormal = null,
        string? planeEntity = null,
        bool checkRotational = false,
        int[]? rotationalOrders = null,
        double[]? rotationAxisOriginMm = null,
        double[]? rotationAxis = null,
        double toleranceMm = 0.05,
        double volumeSymmetryThreshold = 0.999)
    {
        Need(double.IsFinite(toleranceMm) && toleranceMm > 0, "toleranceMm 必须为大于 0 的有限数。");
        Need(double.IsFinite(volumeSymmetryThreshold) && volumeSymmetryThreshold is > 0 and <= 1.0, "volumeSymmetryThreshold 必须在 (0, 1] 之间。");

        var doc = Document(document, active: false);
        Need(doc is IPartDoc, "sw_symmetry_check 仅支持零件文档（IPartDoc）。");
        var part = (IPartDoc)doc;

        int featureCountBefore = CountModelFeatures(doc);
        bool dirtyBefore = doc.GetSaveFlag();
        int tempCreated = 0, tempReleased = 0;

        var bodies = GetSolidBodiesOrThrow(part, "零件中没有可供对称性分析的实体（SolidBody）。");
        var (totalVolMm3, totalAreaMm2, comMm) = SumBodiesMassProperties(bodies);
        Need(totalVolMm3 > 0, "实体总体积必须大于 0。");

        var bboxMm = ComputeCombinedExactBoxMm(bodies);
        var faceMetas = CollectFaceSymmetryMetadata(document, bodies);
        var (planesToEval, modeName) = ResolveSymmetryPlanes(doc, document, plane, planeOriginMm, planeNormal, planeEntity, bboxMm);

        var evaluatedPlanes = new List<PlaneEvaluationResult>(planesToEval.Count);
        foreach (var pSpec in planesToEval)
        {
            var res = EvaluatePlanarSymmetry(
                doc, document, bodies, faceMetas, pSpec,
                totalVolMm3, totalAreaMm2, comMm, bboxMm,
                toleranceMm, volumeSymmetryThreshold,
                ref tempCreated, ref tempReleased);
            evaluatedPlanes.Add(res);
        }

        var primary = evaluatedPlanes
            .OrderByDescending(e => e.SymmetryRatio)
            .ThenByDescending(e => e.FaceAreaSymmetryRatio)
            .ThenBy(e => e.CentroidOffsetMm)
            .First();

        object? rotationalResult = null;
        if (checkRotational)
        {
            rotationalResult = EvaluateRotationalSymmetry(
                bodies, faceMetas, primary.Plane, comMm, bboxMm,
                totalVolMm3, totalAreaMm2,
                rotationalOrders, rotationAxisOriginMm, rotationAxis,
                toleranceMm, volumeSymmetryThreshold,
                ref tempCreated, ref tempReleased);
        }

        int featureCountAfter = CountModelFeatures(doc);
        bool dirtyAfter = doc.GetSaveFlag();

        return new
        {
            document = new { handle = document, title = doc.GetTitle(), path = doc.GetPathName() },
            mode = modeName,
            toleranceMm,
            volumeSymmetryThreshold,
            totalBodies = bodies.Length,
            totalFaces = faceMetas.Count,
            totalVolumeMm3 = Math.Round(totalVolMm3, 6),
            totalSurfaceAreaMm2 = Math.Round(totalAreaMm2, 6),
            centerOfMassMm = comMm,
            boundingBoxMm = bboxMm,
            isSymmetric = primary.IsSymmetric,
            evaluatedPlane = new
            {
                name = primary.Plane.Name,
                originMm = primary.Plane.OriginM.Select(v => Math.Round(v * 1000.0, 6)).ToArray(),
                normal = primary.Plane.NormalUnit.Select(v => Math.Round(v, 8)).ToArray(),
                method = primary.VolumeMethod
            },
            symmetricVolumeMm3 = Math.Round(primary.SymmetricVolumeMm3, 6),
            asymmetricVolumeMm3 = Math.Round(primary.AsymmetricVolumeMm3, 6),
            symmetryRatio = Math.Round(primary.SymmetryRatio, 6),
            symmetryPercent = Math.Round(primary.SymmetryRatio * 100.0, 4),
            centroidOffsetFromPlaneMm = Math.Round(primary.CentroidOffsetMm, 6),
            centroidSignedOffsetMm = Math.Round(primary.CentroidSignedOffsetMm, 6),
            symmetricFaceCount = primary.SymmetricFaceCount,
            asymmetricFaceCount = primary.AsymmetricFaceCount,
            selfSymmetricFaceCount = primary.SelfSymmetricFaceCount,
            pairedSymmetricFaceCount = primary.PairedSymmetricFaceCount,
            symmetricFaceAreaMm2 = Math.Round(primary.SymmetricFaceAreaMm2, 6),
            asymmetricFaceAreaMm2 = Math.Round(primary.AsymmetricFaceAreaMm2, 6),
            faceAreaSymmetryRatio = Math.Round(primary.FaceAreaSymmetryRatio, 6),
            symmetricFaceHandles = primary.SymmetricFaceHandles,
            asymmetricFaceHandles = primary.AsymmetricFaceHandles,
            asymmetricFaces = primary.AsymmetricFaceDetails,
            candidatePlanes = modeName == "auto_scan"
                ? evaluatedPlanes.Select(e => new
                {
                    name = e.Plane.Name,
                    originMm = e.Plane.OriginM.Select(v => Math.Round(v * 1000.0, 6)).ToArray(),
                    normal = e.Plane.NormalUnit.Select(v => Math.Round(v, 8)).ToArray(),
                    method = e.VolumeMethod,
                    symmetricVolumeMm3 = Math.Round(e.SymmetricVolumeMm3, 6),
                    symmetryRatio = Math.Round(e.SymmetryRatio, 6),
                    symmetryPercent = Math.Round(e.SymmetryRatio * 100.0, 4),
                    centroidOffsetFromPlaneMm = Math.Round(e.CentroidOffsetMm, 6),
                    symmetricFaceCount = e.SymmetricFaceCount,
                    asymmetricFaceCount = e.AsymmetricFaceCount,
                    faceAreaSymmetryRatio = Math.Round(e.FaceAreaSymmetryRatio, 6),
                    isSymmetric = e.IsSymmetric
                }).ToArray()
                : null,
            rotationalSymmetry = rotationalResult,
            modelSafety = new
            {
                modelUnmodified = featureCountAfter == featureCountBefore && dirtyAfter == dirtyBefore,
                featureCountBefore,
                featureCountAfter,
                saveFlagUnchanged = dirtyAfter == dirtyBefore,
                tempComObjectsCreated = tempCreated,
                tempComObjectsReleased = tempReleased
            }
        };
    }

    (List<SymmetryPlaneSpec> Planes, string Mode) ResolveSymmetryPlanes(
        IModelDoc2 doc,
        string document,
        string? plane,
        double[]? planeOriginMm,
        double[]? planeNormal,
        string? planeEntity,
        double[] bboxMm)
    {
        if (!string.IsNullOrWhiteSpace(planeEntity))
        {
            var obj = Resolve(planeEntity!);
            if (owners.TryGetValue(planeEntity!, out var owner) && owner != null && owner != document)
                throw new ArgumentException("planeEntity 属于其他文档。");
            var (originM, normalUnit, name) = ExtractPlaneOriginAndNormal(obj);
            return ([new SymmetryPlaneSpec(name, originM, normalUnit)], "entity_plane");
        }

        if (planeNormal != null)
        {
            Need(planeNormal.Length == 3 && planeNormal.All(double.IsFinite), "planeNormal 必须为包含 3 个有限数的方向向量。");
            Need(InspGeo.TryNormalize(planeNormal, out double[] unitN), "planeNormal 长度不能为零。");
            double[] origM = [0, 0, 0];
            if (planeOriginMm != null)
            {
                Need(planeOriginMm.Length == 3 && planeOriginMm.All(double.IsFinite), "planeOriginMm 必须为 [x, y, z] 有限数。");
                origM = [planeOriginMm[0] / 1000.0, planeOriginMm[1] / 1000.0, planeOriginMm[2] / 1000.0];
            }
            return ([new SymmetryPlaneSpec("custom", origM, unitN)], "custom_plane");
        }

        string normPlane = string.IsNullOrWhiteSpace(plane) ? "auto" : plane.Trim().ToUpperInvariant();
        if (normPlane != "AUTO")
        {
            double[] origM = planeOriginMm != null
                ? (planeOriginMm.Length == 3 && planeOriginMm.All(double.IsFinite)
                    ? [planeOriginMm[0] / 1000.0, planeOriginMm[1] / 1000.0, planeOriginMm[2] / 1000.0]
                    : throw new ArgumentException("planeOriginMm 必须为 [x, y, z] 有限数。"))
                : [0, 0, 0];

            double[] normal = normPlane switch
            {
                "XY" or "FRONT" => [0, 0, 1],
                "YZ" or "RIGHT" => [1, 0, 0],
                "XZ" or "TOP" => [0, 1, 0],
                _ => throw new ArgumentException("plane 必须为 XY、YZ、XZ 或 auto。")
            };
            return ([new SymmetryPlaneSpec(normPlane, origM, normal)], "named_plane");
        }

        // Auto-scan: 3 coordinate origin planes + 3 bounding-box center planes (deduplicated)
        double cxM = 0.5 * (bboxMm[0] + bboxMm[3]) / 1000.0;
        double cyM = 0.5 * (bboxMm[1] + bboxMm[4]) / 1000.0;
        double czM = 0.5 * (bboxMm[2] + bboxMm[5]) / 1000.0;

        var candidates = new List<SymmetryPlaneSpec>
        {
            new("YZ_origin(x=0)", [0, 0, 0], [1, 0, 0]),
            new("XZ_origin(y=0)", [0, 0, 0], [0, 1, 0]),
            new("XY_origin(z=0)", [0, 0, 0], [0, 0, 1])
        };

        if (Math.Abs(cxM) > 1e-6) candidates.Add(new($"YZ_bbox_center(x={cxM * 1000.0:F2}mm)", [cxM, 0, 0], [1, 0, 0]));
        if (Math.Abs(cyM) > 1e-6) candidates.Add(new($"XZ_bbox_center(y={cyM * 1000.0:F2}mm)", [0, cyM, 0], [0, 1, 0]));
        if (Math.Abs(czM) > 1e-6) candidates.Add(new($"XY_bbox_center(z={czM * 1000.0:F2}mm)", [0, 0, czM], [0, 0, 1]));

        return (candidates, "auto_scan");
    }

    (double[] OriginM, double[] NormalUnit, string Name) ExtractPlaneOriginAndNormal(object obj)
    {
        if (obj is IFeature feat)
        {
            string ft = feat.GetTypeName2() ?? "";
            object? spec = feat.GetSpecificFeature2();
            if (ft == "RefPlane" || spec is IRefPlane)
            {
                var rp = Required<IRefPlane>(spec ?? obj, "基准面");
                double[] n = ExtractRefPlaneNormal(rp);
                Need(InspGeo.TryNormalize(n, out double[] unitN), "基准面法向量无效。");
                double[] origM = [0, 0, 0];
                if (rp.Transform is IMathTransform xf && xf.ArrayData is double[] arr && arr.Length >= 12)
                    origM = [arr[9], arr[10], arr[11]];
                else if (rp.GetRefPlaneParams() is double[] p && p.Length >= 3)
                    origM = [p[0], p[1], p[2]];
                return (origM, unitN, $"RefPlane:{feat.Name}");
            }
            throw new ArgumentException($"特征 {feat.Name} 不是基准面（RefPlane）。");
        }
        if (obj is IRefPlane directRp)
        {
            double[] n = ExtractRefPlaneNormal(directRp);
            Need(InspGeo.TryNormalize(n, out double[] unitN), "基准面法向量无效。");
            double[] origM = [0, 0, 0];
            if (directRp.Transform is IMathTransform xf && xf.ArrayData is double[] arr && arr.Length >= 12)
                origM = [arr[9], arr[10], arr[11]];
            return (origM, unitN, "IRefPlane");
        }
        if (obj is IFace2 face)
        {
            var surf = face.GetSurface() as ISurface;
            Need(surf != null && surf.IsPlane(), "用作对称平面的 IFace2 必须是平面面。");
            Need(InspGeo.TryGetPlanarFaceOutwardNormal(face, surf!, out double[] unitN), "无法读取平面法向量。");
            double[] origM = [0, 0, 0];
            if (surf!.PlaneParams is double[] pp && pp.Length >= 6)
                origM = [pp[3], pp[4], pp[5]];
            else if (InspGeo.SampleFacePointsWithAreaWeights(face, 1.0, 1) is { Count: > 0 } pts)
                origM = pts[0].PointM;
            return (origM, unitN, "PlanarFace");
        }
        throw new ArgumentException("planeEntity 必须是基准面（RefPlane）或平面面（IFace2）句柄。");
    }

    PlaneEvaluationResult EvaluatePlanarSymmetry(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        List<FaceSymmetrySampleMeta> faceMetas,
        SymmetryPlaneSpec pSpec,
        double totalVolMm3,
        double totalAreaMm2,
        double[]? comMm,
        double[] bboxMm,
        double toleranceMm,
        double volumeSymmetryThreshold,
        ref int tempCreated,
        ref int tempReleased)
    {
        double[] origMm = [pSpec.OriginM[0] * 1000.0, pSpec.OriginM[1] * 1000.0, pSpec.OriginM[2] * 1000.0];
        double signedOffsetMm = comMm != null
            ? (comMm[0] - origMm[0]) * pSpec.NormalUnit[0]
            + (comMm[1] - origMm[1]) * pSpec.NormalUnit[1]
            + (comMm[2] - origMm[2]) * pSpec.NormalUnit[2]
            : 0.0;
        double absCentroidOffsetMm = Math.Abs(signedOffsetMm);

        // Quick bounding-box disjoint check: project 8 bbox corners onto plane normal
        double minProj = double.PositiveInfinity, maxProj = double.NegativeInfinity;
        for (int ix = 0; ix < 2; ix++)
        for (int iy = 0; iy < 2; iy++)
        for (int iz = 0; iz < 2; iz++)
        {
            double px = bboxMm[ix == 0 ? 0 : 3] - origMm[0];
            double py = bboxMm[iy == 0 ? 1 : 4] - origMm[1];
            double pz = bboxMm[iz == 0 ? 2 : 5] - origMm[2];
            double s = px * pSpec.NormalUnit[0] + py * pSpec.NormalUnit[1] + pz * pSpec.NormalUnit[2];
            if (s < minProj) minProj = s;
            if (s > maxProj) maxProj = s;
        }

        double symVolMm3;
        string volMethod;
        if (minProj >= -1e-3 || maxProj <= 1e-3)
        {
            // Whole part lies strictly on one side of the symmetry plane
            symVolMm3 = 0.0;
            volMethod = "disjoint_bounding_box";
        }
        else
        {
            (symVolMm3, volMethod) = ComputeMirrorIntersectionVolumeMm3(
                doc, document, bodies, pSpec, totalVolMm3, ref tempCreated, ref tempReleased);
        }

        symVolMm3 = Math.Clamp(symVolMm3, 0.0, totalVolMm3);
        double asymVolMm3 = Math.Max(0.0, totalVolMm3 - symVolMm3);
        double symRatio = totalVolMm3 > 0 ? symVolMm3 / totalVolMm3 : 0.0;

        // Topological & face-level symmetry check
        var faceEval = EvaluateFaceTransformSymmetry(
            faceMetas,
            ptM => ReflectPoint(ptM, pSpec.OriginM, pSpec.NormalUnit),
            dir => ReflectVector(dir, pSpec.NormalUnit),
            toleranceMm);

        bool isSym = symRatio >= volumeSymmetryThreshold && absCentroidOffsetMm <= Math.Max(toleranceMm, 0.1);

        return new PlaneEvaluationResult(
            pSpec,
            totalVolMm3,
            symVolMm3,
            asymVolMm3,
            symRatio,
            volMethod,
            absCentroidOffsetMm,
            signedOffsetMm,
            faceEval.SymmetricHandles.Length,
            faceEval.AsymmetricHandles.Length,
            faceEval.SelfSymmetricCount,
            faceEval.PairedSymmetricCount,
            faceEval.SymmetricAreaMm2,
            faceEval.AsymmetricAreaMm2,
            totalAreaMm2 > 0 ? faceEval.SymmetricAreaMm2 / totalAreaMm2 : 0.0,
            faceEval.SymmetricHandles,
            faceEval.AsymmetricHandles,
            faceEval.AsymmetricDetails,
            isSym);
    }

    (double SymmetricVolumeMm3, string Method) ComputeMirrorIntersectionVolumeMm3(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        SymmetryPlaneSpec pSpec,
        double totalVolMm3,
        ref int tempCreated,
        ref int tempReleased)
    {
        var math = (IMathUtility)App.GetMathUtility();
        var n = pSpec.NormalUnit;
        double dOrigin = InspGeo.VecDot(pSpec.OriginM, n);

        // Householder reflection matrix R = I - 2 n n^T (symmetric, det = -1) + translation 2*(P0.n)*n
        var mat = new double[16];
        mat[0] = 1.0 - 2.0 * n[0] * n[0]; mat[1] = -2.0 * n[0] * n[1];       mat[2] = -2.0 * n[0] * n[2];
        mat[3] = -2.0 * n[1] * n[0];       mat[4] = 1.0 - 2.0 * n[1] * n[1]; mat[5] = -2.0 * n[1] * n[2];
        mat[6] = -2.0 * n[2] * n[0];       mat[7] = -2.0 * n[2] * n[1];       mat[8] = 1.0 - 2.0 * n[2] * n[2];
        mat[9] = 2.0 * dOrigin * n[0];
        mat[10] = 2.0 * dOrigin * n[1];
        mat[11] = 2.0 * dOrigin * n[2];
        mat[12] = 1.0;

        MathTransform? xform = null;
        var mirroredBodies = new List<(IBody2 Orig, IBody2 Mirror, double OrigVolMm3)>();
        bool booleanValid = true;
        double booleanOverlapMm3 = 0.0;

        try
        {
            xform = math.CreateTransform(mat) as MathTransform;
            if (xform != null)
            {
                foreach (var orig in bodies)
                {
                    double origVol = orig.GetMassProperties(1.0) is double[] omp && omp.Length >= 4 ? Math.Max(0, omp[3] * 1e9) : 0;
                    var mCopy = orig.Copy2(false) as IBody2;
                    if (mCopy == null) { booleanValid = false; break; }
                    tempCreated++;
                    mirroredBodies.Add((orig, mCopy, origVol));

                    bool applied = false;
                    try { applied = mCopy.ApplyTransform(xform); } catch { applied = false; }
                    if (!applied) { booleanValid = false; break; }

                    var mmp = mCopy.GetMassProperties(1.0) as double[];
                    if (mmp is { Length: >= 4 } && mmp[3] < 0)
                    {
                        // Reflection inverted face orientation in kernel -> flip back via Negate()
                        try { mCopy.Negate(); } catch { }
                        mmp = mCopy.GetMassProperties(1.0) as double[];
                    }

                    double mVol = mmp is { Length: >= 4 } ? mmp[3] * 1e9 : -1;
                    if (!double.IsFinite(mVol) || mVol <= 0 || Math.Abs(mVol - origVol) > Math.Max(1.0, origVol * 0.02))
                    {
                        booleanValid = false;
                        break;
                    }
                }
            }
            else
            {
                booleanValid = false;
            }

            if (booleanValid)
            {
                foreach (var (orig, mirror, origVol) in mirroredBodies)
                {
                    double pairSum = 0;
                    foreach (var targetOrig in bodies)
                    {
                        double targetVol = targetOrig.GetMassProperties(1.0) is double[] tmp && tmp.Length >= 4 ? Math.Max(0, tmp[3] * 1e9) : 0;
                        if (!TryIntersectTempBodiesMm3(targetOrig, mirror, targetVol, origVol, out double pieceVol, ref tempCreated, ref tempReleased))
                        {
                            booleanValid = false;
                            break;
                        }
                        pairSum += pieceVol;
                    }
                    if (!booleanValid) break;
                    booleanOverlapMm3 += Math.Min(pairSum, origVol);
                }
            }
        }
        finally
        {
            foreach (var pair in mirroredBodies)
            {
                SafeReleaseTempBody(pair.Mirror, pair.Orig, pair.Orig);
                tempReleased++;
            }
            UtilSafeReleaseCom(xform);
        }

        if (booleanValid)
            return (Math.Clamp(booleanOverlapMm3, 0.0, totalVolMm3), "boolean_intersect");

        // Fallback: exact 1D ray-interval intersection along plane normal (pure read-only, zero body mutation)
        double raySymMm3 = ComputeRayIntervalMirrorVolumeMm3(doc, document, bodies, pSpec, totalVolMm3);
        return (Math.Clamp(raySymMm3, 0.0, totalVolMm3), "ray_interval_integration");
    }

    static bool TryIntersectTempBodiesMm3(
        IBody2 origA,
        IBody2 copyOrOrigB,
        double volAMm3,
        double volBMm3,
        out double overlapMm3,
        ref int tempCreated,
        ref int tempReleased)
    {
        overlapMm3 = 0;
        IBody2? c1 = null;
        IBody2? c2 = null;
        var outPieces = new List<IBody2>();
        try
        {
            c1 = origA.Copy2(false) as IBody2;
            if (c1 == null) return false;
            tempCreated++;

            c2 = copyOrOrigB.Copy2(false) as IBody2;
            if (c2 == null) return false;
            tempCreated++;

            var resObj = c1.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, c2, out int err);
            if (err == (int)swBodyOperationError_e.swBodyOperationSameToolAndTarget)
            {
                overlapMm3 = Math.Min(volAMm3, volBMm3);
                return true;
            }
            if (err is (int)swBodyOperationError_e.swBodyOperationDisjointBodies or (int)swBodyOperationError_e.swBodyOperationNoIntersect)
            {
                overlapMm3 = 0;
                return true;
            }
            if (err != (int)swBodyOperationError_e.swBodyOperationNoError)
                return false;

            double sum = 0;
            foreach (var piece in Items(resObj).OfType<IBody2>())
            {
                outPieces.Add(piece);
                tempCreated++;
                if (piece.GetMassProperties(1.0) is double[] mp && mp.Length >= 4 && double.IsFinite(mp[3]) && mp[3] > 0)
                    sum += mp[3] * 1e9;
            }
            double limit = Math.Min(volAMm3, volBMm3);
            if (sum > limit + Math.Max(1.0, limit * 0.02))
                return false;
            overlapMm3 = Math.Min(sum, limit);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (var p in outPieces)
            {
                SafeReleaseTempBody(p, origA, copyOrOrigB);
                tempReleased++;
            }
            if (c1 != null) { SafeReleaseTempBody(c1, origA, copyOrOrigB); tempReleased++; }
            if (c2 != null) { SafeReleaseTempBody(c2, origA, copyOrOrigB); tempReleased++; }
        }
    }

    double ComputeRayIntervalMirrorVolumeMm3(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        SymmetryPlaneSpec pSpec,
        double totalVolMm3)
    {
        InspGeo.BuildOrthonormalBasis(pSpec.NormalUnit, out double[] u, out double[] v);
        var boxMm = ComputeCombinedExactBoxMm(bodies);

        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        double nMin = double.PositiveInfinity, nMax = double.NegativeInfinity;

        for (int ix = 0; ix < 2; ix++)
        for (int iy = 0; iy < 2; iy++)
        for (int iz = 0; iz < 2; iz++)
        {
            double px = boxMm[ix == 0 ? 0 : 3] / 1000.0 - pSpec.OriginM[0];
            double py = boxMm[iy == 0 ? 1 : 4] / 1000.0 - pSpec.OriginM[1];
            double pz = boxMm[iz == 0 ? 2 : 5] / 1000.0 - pSpec.OriginM[2];
            double su = px * u[0] + py * u[1] + pz * u[2];
            double sv = px * v[0] + py * v[1] + pz * v[2];
            double sn = px * pSpec.NormalUnit[0] + py * pSpec.NormalUnit[1] + pz * pSpec.NormalUnit[2];
            if (su < uMin) uMin = su; if (su > uMax) uMax = su;
            if (sv < vMin) vMin = sv; if (sv > vMax) vMax = sv;
            if (sn < nMin) nMin = sn; if (sn > nMax) nMax = sn;
        }

        const int gridN = 24;
        int totalRays = gridN * gridN;
        double du = Math.Max(1e-6, (uMax - uMin) / gridN);
        double dv = Math.Max(1e-6, (vMax - vMin) / gridN);
        double startS = nMin - 0.01;

        var basePoints = new double[totalRays * 3];
        var vectors = new double[totalRays * 3];
        for (int iu = 0; iu < gridN; iu++)
        {
            double uu = uMin + (iu + 0.5) * du;
            for (int iv = 0; iv < gridN; iv++)
            {
                double vv = vMin + (iv + 0.5) * dv;
                int idx = iu * gridN + iv;
                basePoints[idx * 3] = pSpec.OriginM[0] + uu * u[0] + vv * v[0] + startS * pSpec.NormalUnit[0];
                basePoints[idx * 3 + 1] = pSpec.OriginM[1] + uu * u[1] + vv * v[1] + startS * pSpec.NormalUnit[1];
                basePoints[idx * 3 + 2] = pSpec.OriginM[2] + uu * u[2] + vv * v[2] + startS * pSpec.NormalUnit[2];
                vectors[idx * 3] = pSpec.NormalUnit[0];
                vectors[idx * 3 + 1] = pSpec.NormalUnit[1];
                vectors[idx * 3 + 2] = pSpec.NormalUnit[2];
            }
        }

        var rayHits = new List<double>[totalRays];
        for (int i = 0; i < totalRays; i++) rayHits[i] = [];

        string? prevActiveTitle = (App.ActiveDoc as IModelDoc2)?.GetTitle();
        bool switched = false;
        if (!Same(doc, App.ActiveDoc))
        {
            Activate(document);
            switched = true;
        }

        try
        {
            int options = (int)swRayPtsOpts_e.swRayPtsOptsNORMALS | (int)swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT;
            for (int start = 0; start < totalRays; start += RayBatchChunkSize)
            {
                int count = Math.Min(RayBatchChunkSize, totalRays - start);
                var subPts = new double[count * 3];
                var subVec = new double[count * 3];
                Array.Copy(basePoints, start * 3, subPts, 0, count * 3);
                Array.Copy(vectors, start * 3, subVec, 0, count * 3);

                int hitCount = InvokeRayIntersections(doc, bodies, subPts, subVec, options);
                if (hitCount > 0 && doc.GetRayIntersectionsPoints() is double[] rawHits && rawHits.Length >= hitCount * 6)
                {
                    int stride = rawHits.Length % hitCount == 0 ? rawHits.Length / hitCount : 9;
                    for (int h = 0; h < hitCount; h++)
                    {
                        int baseIdx = h * stride;
                        if (baseIdx + 5 >= rawHits.Length) break;
                        int localIdx = (int)Math.Round(rawHits[baseIdx + 1]);
                        if ((uint)localIdx >= (uint)count) continue;
                        double sCoord = (rawHits[baseIdx + 3] - pSpec.OriginM[0]) * pSpec.NormalUnit[0]
                                      + (rawHits[baseIdx + 4] - pSpec.OriginM[1]) * pSpec.NormalUnit[1]
                                      + (rawHits[baseIdx + 5] - pSpec.OriginM[2]) * pSpec.NormalUnit[2];
                        rayHits[start + localIdx].Add(sCoord);
                    }
                }
            }
        }
        finally
        {
            if (switched && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
            }
        }

        double totalRayLen = 0;
        double symRayLen = 0;
        for (int i = 0; i < totalRays; i++)
        {
            var pts = rayHits[i];
            if (pts.Count < 2) continue;
            pts.Sort();

            // Deduplicate coincident hits (< 1 um) on shared internal body seams
            var clean = new List<double>(pts.Count);
            foreach (double p in pts)
            {
                if (clean.Count == 0 || Math.Abs(p - clean[^1]) > 1e-6)
                    clean.Add(p);
            }
            if (clean.Count < 2) continue;

            var intervals = new List<(double A, double B)>();
            for (int k = 0; k + 1 < clean.Count; k += 2)
            {
                double a = clean[k], b = clean[k + 1];
                if (b > a + 1e-7)
                {
                    intervals.Add((a, b));
                    totalRayLen += (b - a);
                }
            }

            foreach (var (a, b) in intervals)
            {
                foreach (var (c, d) in intervals)
                {
                    // Mirror of [c, d] across s=0 is [-d, -c]
                    double lo = Math.Max(a, -d);
                    double hi = Math.Min(b, -c);
                    if (hi > lo) symRayLen += (hi - lo);
                }
            }
        }

        if (totalRayLen <= 1e-9) return 0.0;
        return totalVolMm3 * Math.Clamp(symRayLen / totalRayLen, 0.0, 1.0);
    }

    object EvaluateRotationalSymmetry(
        IBody2[] bodies,
        List<FaceSymmetrySampleMeta> faceMetas,
        SymmetryPlaneSpec bestPlane,
        double[]? comMm,
        double[] bboxMm,
        double totalVolMm3,
        double totalAreaMm2,
        int[]? rotationalOrders,
        double[]? rotationAxisOriginMm,
        double[]? rotationAxis,
        double toleranceMm,
        double volumeSymmetryThreshold,
        ref int tempCreated,
        ref int tempReleased)
    {
        int[] orders = rotationalOrders is { Length: > 0 }
            ? rotationalOrders.Where(o => o >= 2 && o <= 36).Distinct().OrderBy(o => o).ToArray()
            : [2, 3, 4, 6];
        Need(orders.Length > 0, "rotationalOrders 必须包含 >= 2 且 <= 36 的整数阶数。");

        double[] axisOriginM = rotationAxisOriginMm != null
            ? (rotationAxisOriginMm.Length == 3 && rotationAxisOriginMm.All(double.IsFinite)
                ? [rotationAxisOriginMm[0] / 1000.0, rotationAxisOriginMm[1] / 1000.0, rotationAxisOriginMm[2] / 1000.0]
                : throw new ArgumentException("rotationAxisOriginMm 必须为 [x, y, z] 有限数。"))
            : comMm != null
                ? [comMm[0] / 1000.0, comMm[1] / 1000.0, comMm[2] / 1000.0]
                : [0.5 * (bboxMm[0] + bboxMm[3]) / 1000.0, 0.5 * (bboxMm[1] + bboxMm[4]) / 1000.0, 0.5 * (bboxMm[2] + bboxMm[5]) / 1000.0];

        double[] axisUnit;
        if (rotationAxis != null)
        {
            Need(rotationAxis.Length == 3 && rotationAxis.All(double.IsFinite), "rotationAxis 必须为 [ax, ay, az] 有限数。");
            Need(InspGeo.TryNormalize(rotationAxis, out axisUnit), "rotationAxis 长度不能为零。");
        }
        else
        {
            axisUnit = bestPlane.NormalUnit;
        }

        double centroidOffsetAxisMm = comMm != null
            ? InspGeo.VecLen(InspGeo.VecCross(
                [comMm[0] / 1000.0 - axisOriginM[0], comMm[1] / 1000.0 - axisOriginM[1], comMm[2] / 1000.0 - axisOriginM[2]],
                axisUnit)) * 1000.0
            : 0.0;

        var math = (IMathUtility)App.GetMathUtility();
        var orderResults = new List<object>();
        int? highestOrder = null;

        foreach (int k in orders)
        {
            double angleRad = 2.0 * Math.PI / k;
            double angleDeg = 360.0 / k;

            IMathPoint? mPt = null;
            IMathVector? mVec = null;
            MathTransform? rotXform = null;
            var rotatedBodies = new List<(IBody2 Orig, IBody2 Rot, double OrigVolMm3)>();
            double overlapMm3 = 0;
            bool ok = true;

            try
            {
                mPt = math.CreatePoint(axisOriginM) as IMathPoint;
                mVec = math.CreateVector(axisUnit) as IMathVector;
                rotXform = (mPt != null && mVec != null) ? math.CreateTransformRotateAxis(mPt, mVec, angleRad) as MathTransform : null;
                if (rotXform == null) { ok = false; }
                else
                {
                    foreach (var orig in bodies)
                    {
                        double origVol = orig.GetMassProperties(1.0) is double[] omp && omp.Length >= 4 ? Math.Max(0, omp[3] * 1e9) : 0;
                        var rCopy = orig.Copy2(false) as IBody2;
                        if (rCopy == null) { ok = false; break; }
                        tempCreated++;
                        rotatedBodies.Add((orig, rCopy, origVol));
                        if (!rCopy.ApplyTransform(rotXform)) { ok = false; break; }
                    }
                    if (ok)
                    {
                        foreach (var (orig, rot, origVol) in rotatedBodies)
                        {
                            double pairSum = 0;
                            foreach (var targetOrig in bodies)
                            {
                                double tVol = targetOrig.GetMassProperties(1.0) is double[] tmp && tmp.Length >= 4 ? Math.Max(0, tmp[3] * 1e9) : 0;
                                if (!TryIntersectTempBodiesMm3(targetOrig, rot, tVol, origVol, out double pieceVol, ref tempCreated, ref tempReleased))
                                {
                                    ok = false;
                                    break;
                                }
                                pairSum += pieceVol;
                            }
                            if (!ok) break;
                            overlapMm3 += Math.Min(pairSum, origVol);
                        }
                    }
                }
            }
            finally
            {
                foreach (var pair in rotatedBodies)
                {
                    SafeReleaseTempBody(pair.Rot, pair.Orig, pair.Orig);
                    tempReleased++;
                }
                UtilSafeReleaseCom(rotXform);
                UtilSafeReleaseCom(mVec);
                UtilSafeReleaseCom(mPt);
            }

            double ratio = ok && totalVolMm3 > 0 ? Math.Clamp(overlapMm3 / totalVolMm3, 0.0, 1.0) : 0.0;
            var faceEval = EvaluateFaceTransformSymmetry(
                faceMetas,
                ptM => RotatePointAroundAxis(ptM, axisOriginM, axisUnit, angleRad),
                dir => RotateVectorAroundAxis(dir, axisUnit, angleRad),
                toleranceMm);

            bool isOrderSym = ok && ratio >= volumeSymmetryThreshold;
            if (isOrderSym) highestOrder = k;

            orderResults.Add(new
            {
                order = k,
                angleDeg = Math.Round(angleDeg, 4),
                method = ok ? "boolean_intersect" : "failed",
                symmetricVolumeMm3 = Math.Round(overlapMm3, 6),
                symmetryRatio = Math.Round(ratio, 6),
                symmetryPercent = Math.Round(ratio * 100.0, 4),
                symmetricFaceCount = faceEval.SymmetricHandles.Length,
                asymmetricFaceCount = faceEval.AsymmetricHandles.Length,
                faceAreaSymmetryRatio = Math.Round(totalAreaMm2 > 0 ? faceEval.SymmetricAreaMm2 / totalAreaMm2 : 0.0, 6),
                isSymmetric = isOrderSym
            });
        }

        return new
        {
            checkedRotational = true,
            axisOriginMm = axisOriginM.Select(v => Math.Round(v * 1000.0, 6)).ToArray(),
            axisDirection = axisUnit.Select(v => Math.Round(v, 8)).ToArray(),
            centroidOffsetFromAxisMm = Math.Round(centroidOffsetAxisMm, 6),
            isRotationallySymmetric = highestOrder.HasValue,
            highestOrder,
            symmetryLabel = highestOrder.HasValue ? $"C{highestOrder.Value}" : "none",
            orders = orderResults
        };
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

    List<FaceSymmetrySampleMeta> CollectFaceSymmetryMetadata(string document, IBody2[] bodies)
    {
        var result = new List<FaceSymmetrySampleMeta>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                string fh = Ref(face, document);
                if (!seen.Add(fh)) continue;
                var surf = face.GetSurface() as ISurface;
                string sType = InspGeo.SurfaceTypeName(surf?.Identity() ?? 0);
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                double[] boxMm = (face.GetBox() as double[]) is { Length: >= 6 } fb
                    ? fb.Select(v => v * 1000.0).ToArray()
                    : [0, 0, 0, 0, 0, 0];

                var pts = new List<(double[] PointM, double[] NormalOut)>();
                foreach (var (ptM, _) in SampleFaceDenseWithAreaWeights(face, areaMm2, minSamples: 5, maxSamples: 12))
                {
                    if (InspGeo.TryEvaluateFaceOutwardNormal(face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                        pts.Add((ptM, nOut));
                }
                result.Add(new FaceSymmetrySampleMeta(fh, sType, areaMm2, boxMm, pts, face));
            }
        }
        return result;
    }

    static (string[] SymmetricHandles, string[] AsymmetricHandles, int SelfSymmetricCount, int PairedSymmetricCount, double SymmetricAreaMm2, double AsymmetricAreaMm2, List<object> AsymmetricDetails)
        EvaluateFaceTransformSymmetry(
            List<FaceSymmetrySampleMeta> faces,
            Func<double[], double[]> transformPointM,
            Func<double[], double[]> transformNormal,
            double toleranceMm)
    {
        double tolM = toleranceMm / 1000.0;
        var symmetricHandles = new List<string>();
        var asymmetricHandles = new List<string>();
        var asymDetails = new List<object>();
        int selfCount = 0, pairedCount = 0;
        double symArea = 0, asymArea = 0;

        foreach (var src in faces)
        {
            if (src.Samples.Count == 0)
            {
                asymmetricHandles.Add(src.Handle);
                asymArea += src.AreaMm2;
                asymDetails.Add(new { handle = src.Handle, surfaceType = src.SurfaceType, areaMm2 = Math.Round(src.AreaMm2, 4), maxDeviationMm = (double?)null, reason = "no_valid_samples" });
                continue;
            }

            // First look for a direct 1-to-1 target face (same surfaceType & similar area)
            var candidates = faces.Where(t =>
                t.SurfaceType == src.SurfaceType &&
                Math.Abs(t.AreaMm2 - src.AreaMm2) <= Math.Max(1.0, 0.05 * Math.Max(t.AreaMm2, src.AreaMm2)))
                .ToArray();

            bool matched = false;
            bool isSelf = false;
            double bestMaxDevMm = double.PositiveInfinity;

            foreach (var cand in candidates)
            {
                double maxDevM = 0;
                bool allOnCand = true;
                foreach (var (ptM, nOut) in src.Samples)
                {
                    double[] tPt = transformPointM(ptM);
                    double[] tNorm = transformNormal(nOut);

                    if (cand.FaceRef.GetClosestPointOn(tPt[0], tPt[1], tPt[2]) is not double[] cp || cp.Length < 3)
                    {
                        allOnCand = false; break;
                    }
                    double distM = InspGeo.VecDist(tPt, [cp[0], cp[1], cp[2]]);
                    if (distM > maxDevM) maxDevM = distM;
                    if (distM > tolM) { allOnCand = false; break; }

                    if (InspGeo.TryEvaluateFaceOutwardNormal(cand.FaceRef, cp[0], cp[1], cp[2], out double[] candN))
                    {
                        if (InspGeo.VecDot(tNorm, candN) < 0.985) { allOnCand = false; break; }
                    }
                }

                if (allOnCand)
                {
                    matched = true;
                    isSelf = cand.Handle == src.Handle;
                    bestMaxDevMm = maxDevM * 1000.0;
                    break;
                }
                if (maxDevM * 1000.0 < bestMaxDevMm) bestMaxDevMm = maxDevM * 1000.0;
            }

            // If a face straddles a split seam on the opposite side, check if every sample lands on ANY compatible face
            if (!matched)
            {
                double maxAnyDevM = 0;
                bool allCovered = true;
                foreach (var (ptM, nOut) in src.Samples)
                {
                    double[] tPt = transformPointM(ptM);
                    double[] tNorm = transformNormal(nOut);
                    double minPtDistM = double.PositiveInfinity;
                    bool ptOk = false;

                    foreach (var cand in faces)
                    {
                        if (cand.SurfaceType != src.SurfaceType) continue;
                        if (cand.FaceRef.GetClosestPointOn(tPt[0], tPt[1], tPt[2]) is not double[] cp || cp.Length < 3) continue;
                        double dM = InspGeo.VecDist(tPt, [cp[0], cp[1], cp[2]]);
                        if (dM < minPtDistM) minPtDistM = dM;
                        if (dM <= tolM && InspGeo.TryEvaluateFaceOutwardNormal(cand.FaceRef, cp[0], cp[1], cp[2], out double[] candN) && InspGeo.VecDot(tNorm, candN) >= 0.985)
                        {
                            ptOk = true;
                            break;
                        }
                    }

                    if (minPtDistM > maxAnyDevM) maxAnyDevM = minPtDistM;
                    if (!ptOk) allCovered = false;
                }

                if (allCovered)
                {
                    matched = true;
                    isSelf = false;
                }
                else if (maxAnyDevM * 1000.0 < bestMaxDevMm)
                {
                    bestMaxDevMm = maxAnyDevM * 1000.0;
                }
            }

            if (matched)
            {
                symmetricHandles.Add(src.Handle);
                symArea += src.AreaMm2;
                if (isSelf) selfCount++; else pairedCount++;
            }
            else
            {
                asymmetricHandles.Add(src.Handle);
                asymArea += src.AreaMm2;
                asymDetails.Add(new
                {
                    handle = src.Handle,
                    surfaceType = src.SurfaceType,
                    areaMm2 = Math.Round(src.AreaMm2, 4),
                    maxDeviationMm = double.IsFinite(bestMaxDevMm) ? Math.Round(bestMaxDevMm, 4) : (double?)null,
                    reason = "mirrored_or_rotated_counterpart_missing"
                });
            }
        }

        return (symmetricHandles.ToArray(), asymmetricHandles.ToArray(), selfCount, pairedCount, symArea, asymArea, asymDetails);
    }

    static double[] ReflectPoint(double[] p, double[] p0, double[] n)
    {
        double d = 2.0 * ((p[0] - p0[0]) * n[0] + (p[1] - p0[1]) * n[1] + (p[2] - p0[2]) * n[2]);
        return [p[0] - d * n[0], p[1] - d * n[1], p[2] - d * n[2]];
    }

    static double[] ReflectVector(double[] v, double[] n)
    {
        double d = 2.0 * (v[0] * n[0] + v[1] * n[1] + v[2] * n[2]);
        return [v[0] - d * n[0], v[1] - d * n[1], v[2] - d * n[2]];
    }

    static double[] RotatePointAroundAxis(double[] p, double[] p0, double[] u, double angleRad)
    {
        double[] rel = [p[0] - p0[0], p[1] - p0[1], p[2] - p0[2]];
        double[] rot = RotateVectorAroundAxis(rel, u, angleRad);
        return [p0[0] + rot[0], p0[1] + rot[1], p0[2] + rot[2]];
    }

    static double[] RotateVectorAroundAxis(double[] v, double[] u, double angleRad)
    {
        // Rodrigues' rotation formula
        double c = Math.Cos(angleRad);
        double s = Math.Sin(angleRad);
        double dot = InspGeo.VecDot(u, v);
        double[] cr = InspGeo.VecCross(u, v);
        return
        [
            v[0] * c + cr[0] * s + u[0] * dot * (1.0 - c),
            v[1] * c + cr[1] * s + u[1] * dot * (1.0 - c),
            v[2] * c + cr[2] * s + u[2] * dot * (1.0 - c)
        ];
    }

    // ======================== DFM Feature & Topology Scanners ========================

    static List<(double[] PointM, double WeightAreaMm2)> SampleFaceDenseWithAreaWeights(
        IFace2 face,
        double faceAreaMm2,
        int minSamples,
        int maxSamples)
    {
        try
        {
            if (face.GetTessTriangles(true) is float[] tris && tris.Length >= 9)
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

        return InspGeo.SampleFacePointsWithAreaWeights(face, faceAreaMm2, maxSamples);
    }

    List<PartHoleInfo> ExtractPartHoles(string document, IBody2[] bodies)
    {
        if (bodies.Length > 1) return bodies.SelectMany(body => ExtractPartHoles(document, [body])).ToList();
        var raw = new List<RawConcaveHoleFace>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                string fh = Ref(face, document);
                if (!seen.Add(fh)) continue;
                var surf = face.GetSurface() as ISurface;
                if (surf == null) continue;
                bool isCyl = surf.IsCylinder();
                bool isCone = !isCyl && surf.IsCone();
                if (!isCyl && !isCone) continue;

                double[]? originM = null, axisRaw = null;
                double radiusM = 0;
                if (isCyl && surf.CylinderParams is double[] cp && cp.Length >= 7)
                {
                    originM = [cp[0], cp[1], cp[2]]; axisRaw = [cp[3], cp[4], cp[5]]; radiusM = Math.Abs(cp[6]);
                }
                else if (isCone && surf.ConeParams is double[] kn && kn.Length >= 8)
                {
                    originM = [kn[0], kn[1], kn[2]]; axisRaw = [kn[3], kn[4], kn[5]]; radiusM = Math.Abs(kn[6]);
                }
                if (originM == null || axisRaw == null || !InspGeo.TryNormalize(axisRaw, out double[] axisUnit)) continue;
                axisUnit = InspGeo.CanonicalizeAxisDirection(axisUnit);

                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 3);
                if (pts.Count == 0) continue;
                var pt = pts[0].PointM;
                if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out double[] nOut)) continue;

                double projS = InspGeo.VecDot([pt[0] - originM[0], pt[1] - originM[1], pt[2] - originM[2]], axisUnit);
                double[] radial = [pt[0] - (originM[0] + projS * axisUnit[0]), pt[1] - (originM[1] + projS * axisUnit[1]), pt[2] - (originM[2] + projS * axisUnit[2])];
                double rLen = InspGeo.VecLen(radial);
                if (rLen <= 1e-7 || InspGeo.VecDot(nOut, radial) / rLen >= -1e-4) continue;

                InspGeo.ComputeAxialSpanAndAzimuthSectors(face, originM, axisUnit, out double sMinM, out double sMaxM, out bool[] sectors, out bool hasFull, out double meanR);
                double diaMm = (isCyl && radiusM > 1e-7 ? radiusM : meanR) * 2000.0;
                if (diaMm <= 1e-4) continue;

                raw.Add(new RawConcaveHoleFace(fh, isCyl ? "cylindrical" : "conical", originM, axisUnit, diaMm, sMinM, sMaxM, sectors, hasFull));
            }
        }

        // Group coaxial hole segments
        var groups = new List<List<RawConcaveHoleFace>>();
        foreach (var rf in raw)
        {
            var match = groups.FirstOrDefault(g =>
            {
                var seed = g[0];
                if (Math.Abs(InspGeo.VecDot(rf.LocalAxisUnit, seed.LocalAxisUnit)) < 0.999996) return false;
                double[] diff = [rf.LocalOriginM[0] - seed.LocalOriginM[0], rf.LocalOriginM[1] - seed.LocalOriginM[1], rf.LocalOriginM[2] - seed.LocalOriginM[2]];
                if (InspGeo.VecLen(InspGeo.VecCross(diff, seed.LocalAxisUnit)) > 1e-8) return false;
                // Separate blind bores can share an axis without sharing an opening.
                double shift = InspGeo.VecDot(diff, seed.LocalAxisUnit);
                return g.Any(other =>
                {
                    double offset = InspGeo.VecDot(other.LocalOriginM.Zip(seed.LocalOriginM, (a,b) => a-b).ToArray(),
                        seed.LocalAxisUnit);
                    return rf.SMinM + shift <= other.SMaxM + offset + 1e-8 &&
                        rf.SMaxM + shift >= other.SMinM + offset - 1e-8;
                });
            });
            if (match != null) match.Add(rf);
            else groups.Add([rf]);
        }

        var result = new List<PartHoleInfo>();
        foreach (var g in groups)
        {
            bool full = g.Any(x => x.HasFullCircleEdge);
            int covered = 0;
            if (!full)
            {
                for (int b = 0; b < 72; b++)
                    if (g.Any(x => x.CoveredSectors[b])) covered++;
            }
            if ((full ? 360.0 : covered * 5.0) < 165.0) continue;

            var seed = g[0];
            double[] axis = seed.LocalAxisUnit;
            double[] orig = seed.LocalOriginM;
            double minS = double.PositiveInfinity, maxS = double.NegativeInfinity;
            foreach (var item in g)
            {
                double shift = InspGeo.VecDot([item.LocalOriginM[0] - orig[0], item.LocalOriginM[1] - orig[1], item.LocalOriginM[2] - orig[2]], axis);
                minS = Math.Min(minS, shift + item.SMinM);
                maxS = Math.Max(maxS, shift + item.SMaxM);
            }
            if (!double.IsFinite(minS) || !double.IsFinite(maxS) || maxS < minS) { minS = 0; maxS = 0; }

            double[] startMm = [(orig[0] + minS * axis[0]) * 1000.0, (orig[1] + minS * axis[1]) * 1000.0, (orig[2] + minS * axis[2]) * 1000.0];
            double[] endMm = [(orig[0] + maxS * axis[0]) * 1000.0, (orig[1] + maxS * axis[1]) * 1000.0, (orig[2] + maxS * axis[2]) * 1000.0];
            double[] centerMm = [0.5 * (startMm[0] + endMm[0]), 0.5 * (startMm[1] + endMm[1]), 0.5 * (startMm[2] + endMm[2])];
            double depthMm = InspGeo.VecDist(startMm, endMm);
            var cyls = g.Where(x => x.HoleKind == "cylindrical").ToArray();
            double diaMm = cyls.Length > 0 ? cyls.Min(x => x.DiameterMm) : g.Min(x => x.DiameterMm);
            double ld = diaMm > 1e-4 ? depthMm / diaMm : 0;
            string kind = g.All(x => x.HoleKind == "cylindrical")
                ? (g.Select(x => Math.Round(x.DiameterMm, 3)).Distinct().Count() > 1 ? "stepped_cylindrical" : "cylindrical")
                : g.All(x => x.HoleKind == "conical") ? "conical" : "countersunk_cylindrical";

            var fHandles = g.Select(x => x.AsmFaceHandle).Distinct(StringComparer.Ordinal).ToArray();
            result.Add(new PartHoleInfo(
                fHandles[0], fHandles, kind,
                diaMm, depthMm, ld, centerMm, axis, startMm, endMm, full));
        }
        return result;
    }

    WallPairAnalysis AnalyzeOpposingPlanarWalls(string document, IBody2[] bodies, double[] pullDir)
    {
        // A rib needs an exposed end and a lower shoulder. Opposite exterior stock faces alone
        // are not evidence of a rib, and a gap between separate bodies is not a milled slot.
        var planarFaces = new List<(IBody2 Body, string Handle, double[] Normal, double[] SampleM,
            double AreaMm2, double[] BoxMm, Dictionary<string, double> Levels)>();
        Dictionary<string,double> AdjacentLevels(IFace2 side)
        {
            var levels = new Dictionary<string,double>();
            foreach (var edge in Items(side.GetEdges()).OfType<IEdge>())
            foreach (var face in Items(edge.GetTwoAdjacentFaces2()).OfType<IFace2>())
            {
                if (face.GetSurface() is ISurface surface && surface.IsPlane() &&
                    InspGeo.TryGetPlanarFaceOutwardNormal(face, surface, out var normal) &&
                    InspGeo.VecDot(normal, pullDir) > 0.999 && Point(edge.GetStartVertex()) is { } point)
                    levels[Ref(face, document)] = InspGeo.VecDot(point, pullDir);
            }
            return levels;
        }
        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                var surf = face.GetSurface() as ISurface;
                if (surf == null || !surf.IsPlane()) continue;
                if (!InspGeo.TryGetPlanarFaceOutwardNormal(face, surf, out double[] nOut)) continue;
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                if (areaMm2 < 0.1) continue;
                var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 1);
                if (pts.Count == 0) continue;
                double[] boxMm = (face.GetBox() as double[]) is { Length: >= 6 } fb ? fb.Select(v => v * 1000.0).ToArray() : [0, 0, 0, 0, 0, 0];
                planarFaces.Add((body, Ref(face, document), nOut, pts[0].PointM, areaMm2, boxMm,
                    Math.Abs(InspGeo.VecDot(nOut, pullDir)) < 0.01 ? AdjacentLevels(face) : []));
            }
        }

        var thinWalls = new List<ThinWallPairInfo>();
        var channels = new List<NarrowChannelInfo>();
        var thicknessHistogram = new Dictionary<double, double>();

        for (int i = 0; i < planarFaces.Count; i++)
        {
            var a = planarFaces[i];
            for (int j = i + 1; j < planarFaces.Count; j++)
            {
                var b = planarFaces[j];
                if (a.Body != b.Body || InspGeo.VecDot(a.Normal, b.Normal) > -0.995) continue; // Not anti-parallel

                double signedOffsetM = (b.SampleM[0] - a.SampleM[0]) * a.Normal[0]
                                     + (b.SampleM[1] - a.SampleM[1]) * a.Normal[1]
                                     + (b.SampleM[2] - a.SampleM[2]) * a.Normal[2];
                double distMm = Math.Abs(signedOffsetM) * 1000.0;
                if (distMm < 0.05 || distMm > 50.0) continue;

                // Check 3D bbox overlap projected perpendicular to normal
                double minOverlapMm = EstimateProjectedBoxOverlapMm(a.BoxMm, b.BoxMm, a.Normal);
                if (minOverlapMm <= 0.1) continue;

                var common = a.Levels.Keys.Intersect(b.Levels.Keys).Select(k => a.Levels[k]).ToArray();
                if (signedOffsetM < -1e-4)
                {
                    // Facing away from each other across solid -> wall / rib
                    double roundedT = Math.Round(distMm, 2);
                    thicknessHistogram[roundedT] = thicknessHistogram.GetValueOrDefault(roundedT) + Math.Min(a.AreaMm2, b.AreaMm2);

                    if (common.Length == 0) continue;
                    double top = common.Max();
                    double root = a.Levels.Values.Concat(b.Levels.Values).Where(z => z < top - 1e-6)
                        .DefaultIfEmpty(top).Max();
                    double wallHeightMm = top - root;
                    if (wallHeightMm <= 0) continue;
                    double hToT = distMm > 1e-4 ? wallHeightMm / distMm : 0;
                    if (hToT >= 2.0 || distMm <= 3.0)
                    {
                        thinWalls.Add(new ThinWallPairInfo(
                            a.Handle,
                            b.Handle,
                            Math.Round(distMm, 4),
                            Math.Round(wallHeightMm, 3),
                            Math.Round(hToT, 3)));
                    }
                }
                else if (signedOffsetM > 1e-4)
                {
                    // Facing toward each other across air gap -> slot / channel
                    if (common.Length == 0) continue;
                    double floor = common.Min();
                    double wallHeightMm = Math.Min(a.Levels.Values.Max(), b.Levels.Values.Max()) - floor;
                    double depthToWidth = distMm > 1e-4 ? wallHeightMm / distMm : 0;
                    if (depthToWidth >= 1.5 && distMm <= 25.0)
                    {
                        channels.Add(new NarrowChannelInfo(
                            a.Handle,
                            b.Handle,
                            Math.Round(distMm, 4),
                            Math.Round(wallHeightMm, 3),
                            Math.Round(depthToWidth, 3)));
                    }
                }
            }
        }

        double? dominantT = thicknessHistogram.Count > 0
            ? thicknessHistogram.OrderByDescending(kv => kv.Value).First().Key
            : null;

        return new WallPairAnalysis(thinWalls, channels, dominantT);
    }

    static double EstimateProjectedBoxOverlapMm(double[] boxA, double[] boxB, double[] normal)
    {
        InspGeo.BuildOrthonormalBasis(normal, out double[] u, out double[] v);
        static (double Min, double Max) ProjRange(double[] box, double[] axis)
        {
            double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
            for (int ix = 0; ix < 2; ix++)
            for (int iy = 0; iy < 2; iy++)
            for (int iz = 0; iz < 2; iz++)
            {
                double p = box[ix == 0 ? 0 : 3] * axis[0] + box[iy == 0 ? 1 : 4] * axis[1] + box[iz == 0 ? 2 : 5] * axis[2];
                if (p < lo) lo = p; if (p > hi) hi = p;
            }
            return (lo, hi);
        }

        var (ua0, ua1) = ProjRange(boxA, u);
        var (ub0, ub1) = ProjRange(boxB, u);
        var (va0, va1) = ProjRange(boxA, v);
        var (vb0, vb1) = ProjRange(boxB, v);
        double ou = Math.Min(ua1, ub1) - Math.Max(ua0, ub0);
        double ov = Math.Min(va1, vb1) - Math.Max(va0, vb0);
        return Math.Min(ou, ov);
    }

    List<SharpConcaveEdgeInfo> ScanConcaveSharpEdges(string document, IBody2[] bodies, double[] toolDir)
    {
        var result = new List<SharpConcaveEdgeInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var body in bodies)
        {
            foreach (IEdge edge in Items(body.GetEdges()).OfType<IEdge>())
            {
                string eh = Ref(edge, document);
                if (!seen.Add(eh)) continue;
                var coedges = Items(edge.GetCoEdges()).OfType<ICoEdge>().ToArray();
                if (coedges.Length != 2) continue;

                var f0 = (coedges[0].GetLoop() as ILoop2)?.GetFace() as IFace2;
                var f1 = (coedges[1].GetLoop() as ILoop2)?.GetFace() as IFace2;
                if (f0 == null || f1 == null || Same(f0, f1)) continue;

                if (coedges[0].GetCurveParams() is not double[] cp0 || cp0.Length < 8) continue;
                double tMid = 0.5 * (cp0[6] + cp0[7]);
                if (coedges[0].Evaluate2(tMid, 1) is not double[] ev0 || ev0.Length < 6) continue;
                double[] pt = [ev0[0], ev0[1], ev0[2]];
                if (!InspGeo.TryNormalize([ev0[3], ev0[4], ev0[5]], out double[] edgeTan)) continue;

                if (!InspGeo.TryEvaluateFaceOutwardNormal(f0, pt[0], pt[1], pt[2], out double[] n0)) continue;
                if (!InspGeo.TryEvaluateFaceOutwardNormal(f1, pt[0], pt[1], pt[2], out double[] n1)) continue;

                // Face 1 inward tangent from coedge 1
                if (coedges[1].GetCurveParams() is not double[] cp1 || cp1.Length < 8) continue;
                if (coedges[1].Evaluate2(0.5 * (cp1[6] + cp1[7]), 1) is not double[] ev1 || ev1.Length < 6) continue;
                if (!InspGeo.TryNormalize([ev1[3], ev1[4], ev1[5]], out double[] t1)) continue;
                if (!InspGeo.TryNormalize(InspGeo.VecCross(n1, t1), out double[] u1)) continue;

                // Concave edge: face 1 turns toward the exterior normal of face 0 (n0 . u1 > 0.05)
                if (InspGeo.VecDot(n0, u1) <= 0.05) continue;

                double cornerAngleDeg = Math.Acos(Math.Clamp(-InspGeo.VecDot(n0, n1), -1.0, 1.0)) * (180.0 / Math.PI);
                if (cornerAngleDeg < 170.0)
                {
                    bool isVertical = Math.Abs(InspGeo.VecDot(edgeTan, toolDir)) > 0.85;
                    result.Add(new SharpConcaveEdgeInfo(
                        eh,
                        Math.Round(cornerAngleDeg, 2),
                        isVertical,
                        Ref(f0, document),
                        Ref(f1, document)));
                }
            }
        }
        return result;
    }

    SheetMetalAnalysis AnalyzeSheetMetalGeometry(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        List<PartHoleInfo> holes,
        double? dominantPairThicknessMm,
        double minHoleEdgeRatio)
    {
        bool isSmBody = bodies.Any(b => { try { return b.IsSheetMetal(); } catch { return false; } });
        bool hasSmFeat = false;
        double? featThickMm = null, featBendRadMm = null, featKFactor = null, featReliefRatio = null;
        bool? useAutoRelief = null;

        for (var f = doc.FirstFeature() as IFeature; f != null; f = f.GetNextFeature() as IFeature)
        {
            string ft = f.GetTypeName2() ?? "";
            if (ft is "SheetMetal" or "SMBaseFlange" or "BaseFlange" or "EdgeFlange" or "OneBend" or "FlatPattern")
                hasSmFeat = true;

            if (ft == "SheetMetal" && f.GetDefinition() is ISheetMetalFeatureData smData)
            {
                hasSmFeat = true;
                try { if (smData.Thickness > 0) featThickMm = smData.Thickness * 1000.0; } catch { }
                try { if (smData.BendRadius > 0) featBendRadMm = Math.Round(smData.BendRadius * 1000.0, 4); } catch { }
                try { if (smData.KFactor > 0) featKFactor = Math.Round(smData.KFactor, 4); } catch { }
                try { useAutoRelief = smData.UseAutoRelief; } catch { }
                try { featReliefRatio = Math.Round(smData.ReliefRatio, 4); } catch { }
            }
        }

        double? refThicknessMm = featThickMm ?? dominantPairThicknessMm;
        // Detect concentric bend cylinder pairs (concave inner + convex outer)
        var cylRecords = new List<(string Handle, bool IsConcave, double RadiusMm, double[] OriginM, double[] AxisUnit, double SpanDeg, double LengthMm)>();
        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                var surf = face.GetSurface() as ISurface;
                if (surf == null || !surf.IsCylinder() || surf.CylinderParams is not double[] cp || cp.Length < 7) continue;
                if (!InspGeo.TryNormalize([cp[3], cp[4], cp[5]], out double[] axis)) continue;
                axis = InspGeo.CanonicalizeAxisDirection(axis);
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 1);
                if (pts.Count == 0) continue;
                var pt = pts[0].PointM;
                if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out double[] nOut)) continue;
                double projS = InspGeo.VecDot([pt[0] - cp[0], pt[1] - cp[1], pt[2] - cp[2]], axis);
                double[] rad = [pt[0] - (cp[0] + projS * axis[0]), pt[1] - (cp[1] + projS * axis[1]), pt[2] - (cp[2] + projS * axis[2])];
                double rLen = InspGeo.VecLen(rad);
                if (rLen <= 1e-7) continue;
                bool isConcave = InspGeo.VecDot(nOut, rad) / rLen < -1e-4;
                InspGeo.ComputeAxialSpanAndAzimuthSectors(face, [cp[0], cp[1], cp[2]], axis, out double s0, out double s1, out bool[] sectors, out bool full, out _);
                double? edgeArcDeg = null;
                foreach (IEdge edge in Items(face.GetEdges()).OfType<IEdge>())
                {
                    if (edge.GetCurve() is ICurve curve && curve.IsCircle() && edge.GetCurveParams3() is ICurveParamData cpd
                        && double.IsFinite(cpd.UMinValue) && double.IsFinite(cpd.UMaxValue))
                    {
                        double deg = Math.Abs(cpd.UMaxValue - cpd.UMinValue) * (180.0 / Math.PI);
                        if (deg > 0 && (!edgeArcDeg.HasValue || deg > edgeArcDeg.Value))
                            edgeArcDeg = deg;
                    }
                }
                double spanDeg = full ? 360.0 : (edgeArcDeg ?? sectors.Count(b => b) * 5.0);
                // Preserve 180° hem bends (even under 5° sector binning up to ~195°) while excluding full 360° holes/shafts.
                if (full || spanDeg > 195.0) continue;
                cylRecords.Add((Ref(face, document), isConcave, Math.Abs(cp[6]) * 1000.0, [cp[0], cp[1], cp[2]], axis, spanDeg, Math.Max(0, (s1 - s0) * 1000.0)));
            }
        }

        var bends = new List<SheetBendInfo>();
        foreach (var inner in cylRecords.Where(c => c.IsConcave))
        {
            var outer = cylRecords
                .Where(c => !c.IsConcave && c.RadiusMm > inner.RadiusMm + 0.1
                         && Math.Abs(InspGeo.VecDot(c.AxisUnit, inner.AxisUnit)) > 0.999
                         && InspGeo.VecLen(InspGeo.VecCross([c.OriginM[0] - inner.OriginM[0], c.OriginM[1] - inner.OriginM[1], c.OriginM[2] - inner.OriginM[2]], inner.AxisUnit)) <= 1e-4)
                .OrderBy(c => c.RadiusMm - inner.RadiusMm)
                .FirstOrDefault();

            double? thick = outer.Handle != null ? outer.RadiusMm - inner.RadiusMm : refThicknessMm;
            double? ratio = thick is > 1e-4 ? inner.RadiusMm / thick.Value : null;
            if (outer.Handle != null)
            {
                bends.Add(new SheetBendInfo(
                    inner.Handle,
                    outer.Handle,
                    Math.Round(inner.RadiusMm, 4),
                    outer.Handle != null ? Math.Round(outer.RadiusMm, 4) : null,
                    thick.HasValue ? Math.Round(thick.Value, 4) : null,
                    ratio.HasValue ? Math.Round(ratio.Value, 3) : null,
                    Math.Round(inner.SpanDeg, 1),
                    Math.Round(inner.LengthMm, 3)));
            }
        }

        if (!refThicknessMm.HasValue && bends.Count > 0)
            refThicknessMm = bends.Select(b => b.MeasuredThicknessMm).FirstOrDefault(t => t.HasValue);

        var measurements = new List<HoleEdgeViolationInfo>();
        var unmeasured = new List<string>();
        if (isSmBody || hasSmFeat || bends.Count > 0)
        {
            foreach (var hole in holes)
            {
                // A single document-level thickness cannot be assigned safely to different sheet bodies.
                if (bodies.Length != 1 || refThicknessMm is not > 0 ||
                    !MeasureHoleEdges(document, hole, bends, refThicknessMm.Value, measurements))
                    unmeasured.Add(hole.PrimaryFaceHandle);
            }
        }
        var violations = measurements.Where(m => m.Ratio + 1e-9 < minHoleEdgeRatio).ToList();
        bool uniform = bodies.Length == 1 && isSmBody && featThickMm.HasValue &&
            bends.All(b => b.MeasuredThicknessMm is double t && Math.Abs(t - featThickMm.Value) < 1e-3);
        return new SheetMetalAnalysis(isSmBody, hasSmFeat, featThickMm, featBendRadMm, featKFactor,
            useAutoRelief, featReliefRatio, refThicknessMm, uniform, bends, violations, measurements, unmeasured);
    }

    // Project each opening onto its own supporting sheet face. Evaluate trimmed edges, never
    // vertices/midpoints as a surrogate for distance. Do not mix unrelated flanges or bodies.
    bool MeasureHoleEdges(string document, PartHoleInfo hole, List<SheetBendInfo> bends, double thickness,
        List<HoleEdgeViolationInfo> measurements)
    {
        if (!hole.FullCircle || hole.HoleType != "cylindrical" || hole.FaceHandles.Length != 1) return false;
        var wall = (IFace2)Resolve(hole.PrimaryFaceHandle);
        var faces = new HashSet<string>();
        HoleEdgeViolationInfo? nearest = null;
        bool complete = true;
        try
        {
            foreach (var rim in Items(wall.GetEdges()).OfType<IEdge>())
            {
                if (rim.GetCurve() is not ICurve curve || !curve.IsCircle() ||
                    curve.CircleParams is not double[] cp) continue;
                double[] center = [cp[0]*1000, cp[1]*1000, cp[2]*1000];
                foreach (var face in Items(rim.GetTwoAdjacentFaces2()).OfType<IFace2>())
                {
                    if (face.GetSurface() is not ISurface surface || !surface.IsPlane() ||
                        !InspGeo.TryGetPlanarFaceOutwardNormal(face, surface, out var normal) ||
                        Math.Abs(InspGeo.VecDot(normal, hole.AxisUnit)) < 0.999999 ||
                        !faces.Add(Ref(face, document))) continue;
                    bool foundOuter = false;
                    foreach (var loop in Items(face.GetLoops()).OfType<ILoop2>())
                    foreach (var edge in Items(loop.GetEdges()).OfType<IEdge>())
                    {
                        var adjacent = Items(edge.GetTwoAdjacentFaces2()).OfType<IFace2>().Select(f => Ref(f, document)).ToArray();
                        if (adjacent.Contains(hole.PrimaryFaceHandle)) continue;
                        bool bend = bends.Any(b => adjacent.Contains(b.InnerFaceHandle) ||
                            (b.OuterFaceHandle != null && adjacent.Contains(b.OuterFaceHandle)));
                        string boundary = bend ? "bend" : loop.IsOuter() ? "outer" : "cutout";
                        double distance;
                        if (edge.GetCurve() is ICurve line && line.IsLine() &&
                            Point(edge.GetStartVertex()) is { } a && Point(edge.GetEndVertex()) is { } b)
                            distance = EngineeringMath.PointSegmentDistance(center, a, b);
                        else if (edge.GetClosestPointOn(cp[0], cp[1], cp[2]) is double[] xyz && xyz.Length >= 3)
                            distance = InspGeo.VecDist(center, [xyz[0]*1000, xyz[1]*1000, xyz[2]*1000]);
                        else { complete = false; continue; }
                        if (!double.IsFinite(distance)) { complete = false; continue; }
                        foundOuter |= loop.IsOuter();
                        double gap = distance - hole.DiameterMm / 2;
                        if (nearest == null || gap < nearest.MinEdgeClearanceMm)
                            nearest = new(hole.PrimaryFaceHandle, hole.DiameterMm, gap, thickness,
                                gap / thickness, boundary, Ref(edge, document));
                    }
                    complete &= foundOuter;
                }
            }
        }
        catch (COMException) { complete = false; }
        if (nearest != null) measurements.Add(nearest);
        return complete && nearest != null && faces.Count == 2 && Math.Abs(hole.DepthMm - thickness) < 1e-2;
    }
}
