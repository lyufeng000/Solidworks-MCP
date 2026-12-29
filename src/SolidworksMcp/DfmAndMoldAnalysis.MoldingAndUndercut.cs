using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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

        using var activateScope = ActivateScope(doc, document);
        var faceCache = new FaceAnalysisCache(obj => Ref(obj, document));
        var core = RunBidirectionalUndercutCore(doc, document, bodies, pullDir, minDraftAngleDeg, normRes, faceCache);

        object[]? candidateEvaluations = null;
        double[]? recommendedPullDir = null;
        if (evaluateCandidateDirections)
        {
            double[][] dirs = [[1, 0, 0], [-1, 0, 0], [0, 1, 0], [0, -1, 0], [0, 0, 1], [0, 0, -1]];
            var evals = new List<(double[] Dir, UndercutCoreResult Res)>();
            foreach (var d in dirs)
            {
                var r = RunBidirectionalUndercutCore(doc, document, bodies, d, minDraftAngleDeg, "low", faceCache);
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
        string resolution,
        FaceAnalysisCache? faceCache = null)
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
            foreach (IFace2 face in (IEnumerable<IFace2>)(faceCache != null ? faceCache.GetBodyFaces(body) : Items(body.GetFaces()).OfType<IFace2>().ToArray()))
            {
                string fh = Ref(face, document);
                if (!seenFaces.Add(fh)) continue;

                var cachedFace = faceCache?.GetFace(face, fh);
                var surf = cachedFace != null ? cachedFace.Surface : face.GetSurface() as ISurface;
                string sType = cachedFace != null ? cachedFace.SurfaceType : InspGeo.SurfaceTypeName(surf?.Identity() ?? 0);
                string? featName = cachedFace != null ? cachedFace.FeatureName : (face.GetFeature() as IFeature)?.Name;
                double areaMm2 = cachedFace != null ? cachedFace.AreaMm2 : Math.Max(0, face.GetArea() * 1e6);
                totalAreaMm2 += areaMm2;

                var (minDeg, maxDeg) = InspGeo.ComputeFaceDraftAngleRangeDeg(face, surf, areaMm2, pullDir, cachedFace);
                int fIdx = faceMeta.Count;
                faceMeta.Add((face, surf, fh, sType, featName, areaMm2, minDeg, maxDeg));

                // Subdivide large triangles so 2-triangle planar faces still get dense spatial ray coverage
                if (cachedFace != null)
                {
                    var denseWithNormals = cachedFace.GetOrComputeDenseSamplesWithNormals(
                        minSamples,
                        maxSamples,
                        static (entry, minS, maxS) => SampleFaceDenseWithAreaWeights(entry.Face, entry.AreaMm2, minS, maxS, entry.TessTriangles));
                    foreach (var (ptM, wMm2, nOut) in denseWithNormals)
                    {
                        if (nOut != null)
                        {
                            double dot = Math.Clamp(InspGeo.VecDot(nOut, pullDir), -1.0, 1.0);
                            double deg = Math.Asin(dot) * (180.0 / Math.PI);
                            samples.Add(new BidirectionalSample(fIdx, wMm2, ptM, nOut, dot, deg));
                        }
                    }
                }
                else
                {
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

        using (ActivateScope(doc, document))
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
}
