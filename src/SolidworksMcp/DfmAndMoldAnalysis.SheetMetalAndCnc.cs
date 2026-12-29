using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    DfmCheckItem EvaluateCncFilletsAndPocketsCheck(
        string mode,
        DfmThresholds th,
        string document,
        IBody2[] bodies,
        double[] toolDir,
        List<SharpConcaveEdgeInfo> sharpConcaveEdges,
        List<NarrowChannelInfo> narrowChannels,
        FaceAnalysisCache? faceCache = null)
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
            foreach (IFace2 face in (IEnumerable<IFace2>)(faceCache != null ? faceCache.GetBodyFaces(body) : Items(body.GetFaces()).OfType<IFace2>().ToArray()))
            {
                string fh = Ref(face, document);
                var cachedFace = faceCache?.GetFace(face, fh);
                var surf = cachedFace != null ? cachedFace.Surface : face.GetSurface() as ISurface;
                if (surf == null || (cachedFace != null ? cachedFace.IsPlane : surf.IsPlane())) continue;

                var curv = InspGeo.EvaluateFaceCurvature(face, fh, samplesPerFace: 20, minAllowedRadiusMm: th.MinInternalRadiusMm, concaveOnly: true, cachedFace);
                if (curv.MinConcaveRadiusMm is not double minR) continue;

                if (!minConcaveRadiusMm.HasValue || minR < minConcaveRadiusMm.Value)
                    minConcaveRadiusMm = minR;

                double depthMm = 0;
                bool isVerticalPocketCorner = false;
                if ((cachedFace != null ? cachedFace.IsCylinder : surf.IsCylinder())
                    && (cachedFace != null ? cachedFace.CylinderParams : surf.CylinderParams as double[]) is double[] cp && cp.Length >= 7
                    && InspGeo.TryNormalize([cp[3], cp[4], cp[5]], out double[] cylAxis))
                {
                    double sMinM, sMaxM;
                    bool hasFull;
                    if (cachedFace != null)
                        cachedFace.GetOrComputeAxialSpan([cp[0], cp[1], cp[2]], cylAxis, out sMinM, out sMaxM, out _, out hasFull, out _);
                    else
                        InspGeo.ComputeAxialSpanAndAzimuthSectors(face, [cp[0], cp[1], cp[2]], cylAxis, out sMinM, out sMaxM, out _, out hasFull, out _);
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
        List<ThinWallPairInfo> thinWalls,
        FaceAnalysisCache? faceCache = null)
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
            foreach (IFace2 face in (IEnumerable<IFace2>)(faceCache != null ? faceCache.GetBodyFaces(body) : Items(body.GetFaces()).OfType<IFace2>().ToArray()))
            {
                string fh = Ref(face, document);
                var cachedFace = faceCache?.GetFace(face, fh);
                var surf = cachedFace != null ? cachedFace.Surface : face.GetSurface() as ISurface;
                if (surf == null || !(cachedFace != null ? cachedFace.IsCylinder : surf.IsCylinder())
                    || (cachedFace != null ? cachedFace.CylinderParams : surf.CylinderParams as double[]) is not double[] cp || cp.Length < 7)
                    continue;
                double radiusMm = Math.Abs(cp[6]) * 1000.0;
                double diaMm = 2.0 * radiusMm;
                if (!InspGeo.TryNormalize([cp[3], cp[4], cp[5]], out double[] cylAxis)) continue;

                double[] pt;
                double[] nOut;
                if (cachedFace != null)
                {
                    var cachedPts = cachedFace.GetAreaSamplesWithNormals(1);
                    if (cachedPts.Count == 0 || cachedPts[0].NormalOut == null) continue;
                    pt = cachedPts[0].PointM;
                    nOut = cachedPts[0].NormalOut!;
                }
                else
                {
                    double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                    var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 1);
                    if (pts.Count == 0) continue;
                    pt = pts[0].PointM;
                    if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out nOut)) continue;
                }

                double projS = InspGeo.VecDot([pt[0] - cp[0], pt[1] - cp[1], pt[2] - cp[2]], cylAxis);
                double[] radial = [pt[0] - (cp[0] + projS * cylAxis[0]), pt[1] - (cp[1] + projS * cylAxis[1]), pt[2] - (cp[2] + projS * cylAxis[2])];
                double rLen = InspGeo.VecLen(radial);
                if (rLen <= 1e-7 || InspGeo.VecDot(nOut, radial) / rLen <= 1e-4) continue; // Only convex cylindrical bosses/pins

                double sMinM, sMaxM;
                bool[] sectors;
                bool fullCircle;
                if (cachedFace != null)
                    cachedFace.GetOrComputeAxialSpan([cp[0], cp[1], cp[2]], cylAxis, out sMinM, out sMaxM, out sectors, out fullCircle, out _);
                else
                    InspGeo.ComputeAxialSpanAndAzimuthSectors(face, [cp[0], cp[1], cp[2]], cylAxis, out sMinM, out sMaxM, out sectors, out fullCircle, out _);
                double spanDeg = fullCircle ? 360.0 : sectors.Count(b => b) * 5.0;
                if (spanDeg < 180.0) continue;

                double heightMm = Math.Max(0, (sMaxM - sMinM) * 1000.0);
                double hdRatio = diaMm > 1e-4 ? heightMm / diaMm : 0;
                if (diaMm < th.MinWallThicknessMm * 1.2 || hdRatio > 4.0)
                {
                    slenderBosses.Add(new SlenderBossInfo(
                        fh,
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

    List<PartHoleInfo> ExtractPartHoles(string document, IBody2[] bodies, FaceAnalysisCache? faceCache = null)
    {
        if (bodies.Length > 1) return bodies.SelectMany(body => ExtractPartHoles(document, [body], faceCache)).ToList();
        var raw = new List<RawConcaveHoleFace>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var body in bodies)
        {
            foreach (IFace2 face in (IEnumerable<IFace2>)(faceCache != null ? faceCache.GetBodyFaces(body) : Items(body.GetFaces()).OfType<IFace2>().ToArray()))
            {
                string fh = Ref(face, document);
                if (!seen.Add(fh)) continue;
                var cachedFace = faceCache?.GetFace(face, fh);
                var surf = cachedFace != null ? cachedFace.Surface : face.GetSurface() as ISurface;
                if (surf == null) continue;
                bool isCyl = cachedFace != null ? cachedFace.IsCylinder : surf.IsCylinder();
                bool isCone = !isCyl && (cachedFace != null ? cachedFace.IsCone : surf.IsCone());
                if (!isCyl && !isCone) continue;

                double[]? originM = null, axisRaw = null;
                double radiusM = 0;
                if (isCyl && (cachedFace != null ? cachedFace.CylinderParams : surf.CylinderParams as double[]) is double[] cp && cp.Length >= 7)
                {
                    originM = [cp[0], cp[1], cp[2]]; axisRaw = [cp[3], cp[4], cp[5]]; radiusM = Math.Abs(cp[6]);
                }
                else if (isCone && (cachedFace != null ? cachedFace.ConeParams : surf.ConeParams as double[]) is double[] kn && kn.Length >= 8)
                {
                    originM = [kn[0], kn[1], kn[2]]; axisRaw = [kn[3], kn[4], kn[5]]; radiusM = Math.Abs(kn[6]);
                }
                if (originM == null || axisRaw == null || !InspGeo.TryNormalize(axisRaw, out double[] axisUnit)) continue;
                axisUnit = InspGeo.CanonicalizeAxisDirection(axisUnit);

                double[] pt;
                double[] nOut;
                if (cachedFace != null)
                {
                    var cachedPts = cachedFace.GetAreaSamplesWithNormals(3);
                    if (cachedPts.Count == 0 || cachedPts[0].NormalOut == null) continue;
                    pt = cachedPts[0].PointM;
                    nOut = cachedPts[0].NormalOut!;
                }
                else
                {
                    double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                    var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 3);
                    if (pts.Count == 0) continue;
                    pt = pts[0].PointM;
                    if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out nOut)) continue;
                }

                double projS = InspGeo.VecDot([pt[0] - originM[0], pt[1] - originM[1], pt[2] - originM[2]], axisUnit);
                double[] radial = [pt[0] - (originM[0] + projS * axisUnit[0]), pt[1] - (originM[1] + projS * axisUnit[1]), pt[2] - (originM[2] + projS * axisUnit[2])];
                double rLen = InspGeo.VecLen(radial);
                if (rLen <= 1e-7 || InspGeo.VecDot(nOut, radial) / rLen >= -1e-4) continue;

                double sMinM, sMaxM, meanR;
                bool[] sectors;
                bool hasFull;
                if (cachedFace != null)
                    cachedFace.GetOrComputeAxialSpan(originM, axisUnit, out sMinM, out sMaxM, out sectors, out hasFull, out meanR);
                else
                    InspGeo.ComputeAxialSpanAndAzimuthSectors(face, originM, axisUnit, out sMinM, out sMaxM, out sectors, out hasFull, out meanR);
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

    WallPairAnalysis AnalyzeOpposingPlanarWalls(string document, IBody2[] bodies, double[] pullDir, FaceAnalysisCache? faceCache = null)
    {
        // A rib needs an exposed end and a lower shoulder. Opposite exterior stock faces alone
        // are not evidence of a rib, and a gap between separate bodies is not a milled slot.
        var planarFaces = new List<(IBody2 Body, string Handle, double[] Normal, double[] SampleM,
            double AreaMm2, double[] BoxMm, Dictionary<string, double> Levels)>();
        Dictionary<string,double> AdjacentLevels(IFace2 side, FaceAnalysisCache.FaceEntry? sideEntry)
        {
            var levels = new Dictionary<string,double>();
            foreach (var edge in (IEnumerable<IEdge>)(sideEntry != null ? sideEntry.Edges : Items(side.GetEdges()).OfType<IEdge>().ToArray()))
            foreach (var face in Items(edge.GetTwoAdjacentFaces2()).OfType<IFace2>())
            {
                string afh = Ref(face, document);
                var adjEntry = faceCache?.GetFace(face, afh);
                if (adjEntry != null)
                {
                    if (adjEntry.IsPlane && adjEntry.TryGetPlanarOutwardNormal(out var normal) && normal != null &&
                        InspGeo.VecDot(normal, pullDir) > 0.999 && Point(edge.GetStartVertex()) is { } point)
                        levels[afh] = InspGeo.VecDot(point, pullDir);
                }
                else if (face.GetSurface() is ISurface surface && surface.IsPlane() &&
                    InspGeo.TryGetPlanarFaceOutwardNormal(face, surface, out var normal) &&
                    InspGeo.VecDot(normal, pullDir) > 0.999 && Point(edge.GetStartVertex()) is { } point)
                    levels[afh] = InspGeo.VecDot(point, pullDir);
            }
            return levels;
        }
        foreach (var body in bodies)
        {
            foreach (IFace2 face in (IEnumerable<IFace2>)(faceCache != null ? faceCache.GetBodyFaces(body) : Items(body.GetFaces()).OfType<IFace2>().ToArray()))
            {
                string fh = Ref(face, document);
                var cachedFace = faceCache?.GetFace(face, fh);
                double[]? nOut;
                if (cachedFace != null)
                {
                    if (!cachedFace.IsPlane || !cachedFace.TryGetPlanarOutwardNormal(out nOut) || nOut == null) continue;
                }
                else
                {
                    var surf = face.GetSurface() as ISurface;
                    if (surf == null || !surf.IsPlane()) continue;
                    if (!InspGeo.TryGetPlanarFaceOutwardNormal(face, surf, out nOut)) continue;
                }

                double areaMm2 = cachedFace != null ? cachedFace.AreaMm2 : Math.Max(0, face.GetArea() * 1e6);
                if (areaMm2 < 0.1) continue;
                var pts = cachedFace != null ? cachedFace.GetAreaSamples(1) : InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 1);
                if (pts.Count == 0) continue;
                double[] boxMm = cachedFace != null
                    ? (cachedFace.BoxMm ?? [0, 0, 0, 0, 0, 0])
                    : ((face.GetBox() as double[]) is { Length: >= 6 } fb ? fb.Select(v => v * 1000.0).ToArray() : [0, 0, 0, 0, 0, 0]);
                planarFaces.Add((body, fh, nOut, pts[0].PointM, areaMm2, boxMm,
                    Math.Abs(InspGeo.VecDot(nOut, pullDir)) < 0.01 ? AdjacentLevels(face, cachedFace) : []));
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
        double minHoleEdgeRatio,
        FaceAnalysisCache? faceCache = null)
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
            foreach (IFace2 face in (IEnumerable<IFace2>)(faceCache != null ? faceCache.GetBodyFaces(body) : Items(body.GetFaces()).OfType<IFace2>().ToArray()))
            {
                string fh = Ref(face, document);
                var cachedFace = faceCache?.GetFace(face, fh);
                var surf = cachedFace != null ? cachedFace.Surface : face.GetSurface() as ISurface;
                if (surf == null || !(cachedFace != null ? cachedFace.IsCylinder : surf.IsCylinder())
                    || (cachedFace != null ? cachedFace.CylinderParams : surf.CylinderParams as double[]) is not double[] cp || cp.Length < 7)
                    continue;
                if (!InspGeo.TryNormalize([cp[3], cp[4], cp[5]], out double[] axis)) continue;
                axis = InspGeo.CanonicalizeAxisDirection(axis);

                double[] pt;
                double[] nOut;
                if (cachedFace != null)
                {
                    var cachedPts = cachedFace.GetAreaSamplesWithNormals(1);
                    if (cachedPts.Count == 0 || cachedPts[0].NormalOut == null) continue;
                    pt = cachedPts[0].PointM;
                    nOut = cachedPts[0].NormalOut!;
                }
                else
                {
                    double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                    var pts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 1);
                    if (pts.Count == 0) continue;
                    pt = pts[0].PointM;
                    if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out nOut)) continue;
                }

                double projS = InspGeo.VecDot([pt[0] - cp[0], pt[1] - cp[1], pt[2] - cp[2]], axis);
                double[] rad = [pt[0] - (cp[0] + projS * axis[0]), pt[1] - (cp[1] + projS * axis[1]), pt[2] - (cp[2] + projS * axis[2])];
                double rLen = InspGeo.VecLen(rad);
                if (rLen <= 1e-7) continue;
                bool isConcave = InspGeo.VecDot(nOut, rad) / rLen < -1e-4;

                double s0, s1;
                bool[] sectors;
                bool full;
                if (cachedFace != null)
                    cachedFace.GetOrComputeAxialSpan([cp[0], cp[1], cp[2]], axis, out s0, out s1, out sectors, out full, out _);
                else
                    InspGeo.ComputeAxialSpanAndAzimuthSectors(face, [cp[0], cp[1], cp[2]], axis, out s0, out s1, out sectors, out full, out _);
                double? edgeArcDeg = null;
                foreach (IEdge edge in (IEnumerable<IEdge>)(cachedFace != null ? cachedFace.Edges : Items(face.GetEdges()).OfType<IEdge>().ToArray()))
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
                cylRecords.Add((fh, isConcave, Math.Abs(cp[6]) * 1000.0, [cp[0], cp[1], cp[2]], axis, spanDeg, Math.Max(0, (s1 - s0) * 1000.0)));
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
