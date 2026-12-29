using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // ======================== 1. Built-in Draft & Mold Pull Analysis ========================

    internal sealed record DraftFaceDetail(
        string Handle,
        string SurfaceType,
        double AreaMm2,
        double MinDraftAngleDeg,
        double MaxDraftAngleDeg,
        string Classification);

    public object DraftAnalysis(
        string document,
        string? directionEntity = null,
        double draftAngleDeg = 1.0,
        bool flipDirection = false,
        double[]? pullDirection = null)
    {
        Need(double.IsFinite(draftAngleDeg) && draftAngleDeg is > 0 and <= 89.0, "draftAngleDeg 必须在 (0, 89] 度之间。");
        var doc = Document(document, active: false);
        Need(doc is IPartDoc, "sw_draft_analysis 仅支持零件文档（IPartDoc）。");
        var part = (IPartDoc)doc;

        var (pullDir, dirSource) = ResolvePullDirectionVector(doc, document, directionEntity, pullDirection, flipDirection);

        var bodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
        if (bodies.Length == 0)
            bodies = Items(part.GetBodies2((int)swBodyType_e.swSheetBody, false)).Cast<IBody2>().ToArray();
        Need(bodies.Length > 0, "零件中没有可供拔模分析的实体或曲面体。");

        var positive = new List<DraftFaceDetail>();
        var negative = new List<DraftFaceDetail>();
        var requiresDraft = new List<DraftFaceDetail>();
        var straddle = new List<DraftFaceDetail>();

        double straddleZeroTolDeg = Math.Min(0.02, draftAngleDeg * 0.1);
        const double thresholdEpsDeg = 1e-4;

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
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                totalAreaMm2 += areaMm2;

                var (minDeg, maxDeg) = InspGeo.ComputeFaceDraftAngleRangeDeg(face, surf, areaMm2, pullDir);

                string category;
                if (minDeg < -straddleZeroTolDeg && maxDeg > straddleZeroTolDeg)
                {
                    category = "straddle";
                }
                else if (minDeg >= draftAngleDeg - thresholdEpsDeg)
                {
                    category = "positive";
                }
                else if (maxDeg <= -draftAngleDeg + thresholdEpsDeg)
                {
                    category = "negative";
                }
                else
                {
                    category = "requiresDraft";
                }

                var detail = new DraftFaceDetail(
                    fh,
                    sType,
                    Math.Round(areaMm2, 6),
                    Math.Round(minDeg, 6),
                    Math.Round(maxDeg, 6),
                    category);

                switch (category)
                {
                    case "positive": positive.Add(detail); break;
                    case "negative": negative.Add(detail); break;
                    case "straddle": straddle.Add(detail); break;
                    default: requiresDraft.Add(detail); break;
                }
            }
        }

        static object PackCategory(List<DraftFaceDetail> items) => new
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
            draftAngleDeg,
            bodyCount = bodies.Length,
            totalFaces = seenFaces.Count,
            totalAreaMm2 = Math.Round(totalAreaMm2, 6),
            hasUndercutOrStraddle = straddle.Count > 0,
            needsAdditionalDraft = requiresDraft.Count > 0,
            summaryCounts = new
            {
                positive = positive.Count,
                negative = negative.Count,
                requiresDraft = requiresDraft.Count,
                straddle = straddle.Count
            },
            positive = PackCategory(positive),
            negative = PackCategory(negative),
            requiresDraft = PackCategory(requiresDraft),
            straddle = PackCategory(straddle)
        };
    }

    (double[] Direction, string Source) ResolvePullDirectionVector(
        IModelDoc2 doc,
        string document,
        string? directionEntity,
        double[]? pullDirection,
        bool flipDirection)
    {
        double[] rawDir;
        string source;

        if (!string.IsNullOrWhiteSpace(directionEntity))
        {
            var obj = Resolve(directionEntity!);
            if (owners.TryGetValue(directionEntity!, out var owner) && owner != null && owner != document)
                throw new ArgumentException("directionEntity 属于其他文档；请传入当前零件的基准面、平面面、直边或基准轴句柄。");

            rawDir = ExtractEntityDirectionVector(obj, out source);
        }
        else if (pullDirection != null)
        {
            Need(pullDirection.Length == 3 && pullDirection.All(double.IsFinite), "pullDirection 必须是包含 3 个有限数的方向向量 [x, y, z]。");
            rawDir = [pullDirection[0], pullDirection[1], pullDirection[2]];
            source = "vector";
        }
        else
        {
            throw new ArgumentException("必须指定脱模方向参考实体 directionEntity（基准面/平面面/直边/基准轴句柄）或显式方向向量 pullDirection=[x,y,z]。");
        }

        Need(InspGeo.TryNormalize(rawDir, out double[] unit), "脱模参考方向向量长度为零，无法归一化。");
        if (flipDirection)
            unit = [-unit[0], -unit[1], -unit[2]];
        return (unit, source);
    }

    double[] ExtractEntityDirectionVector(object entity, out string sourceKind)
    {
        if (entity is IFeature feat)
        {
            string fType = feat.GetTypeName2() ?? "";
            object? spec = feat.GetSpecificFeature2();
            if (fType == "RefPlane" || spec is IRefPlane)
            {
                var rp = Required<IRefPlane>(spec ?? entity, "基准面");
                sourceKind = $"RefPlane:{feat.Name}";
                return ExtractRefPlaneNormal(rp);
            }
            if (fType == "RefAxis" || spec is IRefAxis)
            {
                var ra = Required<IRefAxis>(spec ?? entity, "基准轴");
                sourceKind = $"RefAxis:{feat.Name}";
                return ExtractRefAxisVector(ra);
            }
            if (spec is ISketch sk)
            {
                var segs = Items(sk.GetSketchSegments()).OfType<ISketchLine>().ToArray();
                if (segs.Length == 1)
                {
                    sourceKind = $"SketchLine:{feat.Name}";
                    return ExtractSketchLineVector(segs[0], sk);
                }
            }
            throw new ArgumentException($"特征 {feat.Name}（类型 {fType}）不支持作为脱模方向；请使用基准面（RefPlane）、基准轴（RefAxis）、平面面或直边。");
        }

        if (entity is IRefPlane directPlane)
        {
            sourceKind = "IRefPlane";
            return ExtractRefPlaneNormal(directPlane);
        }

        if (entity is IRefAxis directAxis)
        {
            sourceKind = "IRefAxis";
            return ExtractRefAxisVector(directAxis);
        }

        if (entity is IFace2 face)
        {
            var surf = face.GetSurface() as ISurface;
            Need(surf != null && surf.IsPlane(), "用作脱模方向的 IFace2 必须是平面面（Planar Face）。");
            sourceKind = "PlanarFace";
            if (InspGeo.TryGetPlanarFaceOutwardNormal(face, surf!, out double[] nOut))
                return nOut;
            if (face.Normal is double[] fn && fn.Length >= 3)
                return [fn[0], fn[1], fn[2]];
            throw new InvalidOperationException("无法读取平面面法向。");
        }

        if (entity is IEdge edge)
        {
            var curve = edge.GetCurve() as ICurve;
            Need(curve != null && curve.IsLine(), "用作脱模方向的 IEdge 必须是直边（Linear Edge）。");
            sourceKind = "LinearEdge";
            var s = (edge.GetStartVertex() as IVertex)?.GetPoint() as double[];
            var e = (edge.GetEndVertex() as IVertex)?.GetPoint() as double[];
            if (s is { Length: >= 3 } && e is { Length: >= 3 })
            {
                double[] chord = [e[0] - s[0], e[1] - s[1], e[2] - s[2]];
                if (InspGeo.VecLen(chord) > 1e-9)
                    return chord;
            }
            if (curve!.LineParams is double[] lp && lp.Length >= 6)
                return [lp[3], lp[4], lp[5]];
            throw new InvalidOperationException("无法读取直边方向向量。");
        }

        if (entity is ISketchLine skLine)
        {
            sourceKind = "SketchLine";
            var sk = (skLine as ISketchSegment)?.GetSketch();
            return ExtractSketchLineVector(skLine, sk);
        }

        if (entity is ISketchSegment seg)
        {
            var line = seg as ISketchLine ?? throw new ArgumentException("草图段作为脱模方向时必须是直线段（ISketchLine）。");
            sourceKind = "SketchLine";
            return ExtractSketchLineVector(line, seg.GetSketch());
        }

        throw new ArgumentException($"不支持的方向参考对象类型 {entity.GetType().Name}；请提供基准面、基准轴、平面面或直边句柄。");
    }

    double[] ExtractRefPlaneNormal(IRefPlane rp)
    {
        var math = (IMathUtility)App.GetMathUtility();
        var localZ = (IMathVector)math.CreateVector(new double[] { 0.0, 0.0, 1.0 });
        if (rp.Transform is IMathTransform xf)
        {
            var worldZ = (IMathVector)localZ.MultiplyTransform(xf);
            if (worldZ.ArrayData is double[] arr && arr.Length >= 3 && InspGeo.VecLen(arr) > 1e-9)
                return [arr[0], arr[1], arr[2]];
        }
        if (rp.GetRefPlaneParams() is double[] p && p.Length >= 9)
        {
            // Origin p[0..2], XAxis p[3..5], ZNormal or YAxis
            double[] v1 = [p[3] - p[0], p[4] - p[1], p[5] - p[2]];
            double[] v2 = [p[6] - p[0], p[7] - p[1], p[8] - p[2]];
            var cross = InspGeo.VecCross(v1, v2);
            if (InspGeo.VecLen(cross) > 1e-9) return cross;
        }
        throw new InvalidOperationException("无法解析基准面（IRefPlane）的法向量。");
    }

    static double[] ExtractRefAxisVector(IRefAxis ra)
    {
        if (ra.GetRefAxisParams() is double[] p && p.Length >= 6)
            return [p[3] - p[0], p[4] - p[1], p[5] - p[2]];
        throw new InvalidOperationException("无法读取基准轴（IRefAxis）参数。");
    }

    double[] ExtractSketchLineVector(ISketchLine line, ISketch? sketch)
    {
        var sp = line.GetStartPoint2() as ISketchPoint;
        var ep = line.GetEndPoint2() as ISketchPoint;
        Need(sp != null && ep != null, "无法读取草图直线端点。");
        double[] localVec = [ep!.X - sp!.X, ep.Y - sp.Y, ep.Z - sp.Z];
        if (sketch?.ModelToSketchTransform is IMathTransform m2s && m2s.Inverse() is IMathTransform s2m)
        {
            var math = (IMathUtility)App.GetMathUtility();
            var mv = (IMathVector)math.CreateVector(localVec);
            var wv = (IMathVector)mv.MultiplyTransform(s2m);
            if (wv.ArrayData is double[] arr && arr.Length >= 3)
                return [arr[0], arr[1], arr[2]];
        }
        return localVec;
    }

    // ======================== 2. Assembly Hole Alignment Check ========================

    internal sealed record RawConcaveHoleFace(
        string AsmFaceHandle,
        string HoleKind,
        double[] LocalOriginM,
        double[] LocalAxisUnit,
        double DiameterMm,
        double SMinM,
        double SMaxM,
        bool[] CoveredSectors,
        bool HasFullCircleEdge);

    internal sealed record AssemblyHoleFeature(
        int ComponentIndex,
        string ComponentHandle,
        string ComponentName,
        string HoleKind,
        string PrimaryFaceHandle,
        string[] FaceHandles,
        double DiameterMm,
        double MinDiameterMm,
        double MaxDiameterMm,
        double AngularSpanDeg,
        double DepthMm,
        double[] CenterMm,
        double[] StartMm,
        double[] EndMm,
        double[] AxisUnit);

    public object HoleAlignment(
        string document,
        double maxDeviationMm = 0.1,
        double maxAngleDeg = 0.5,
        double? searchRadiusMm = null,
        double maxAxialGapMm = 100.0)
    {
        Need(double.IsFinite(maxDeviationMm) && maxDeviationMm >= 0, "maxDeviationMm 必须为非负有限数。");
        Need(double.IsFinite(maxAngleDeg) && maxAngleDeg is >= 0 and <= 90, "maxAngleDeg 范围必须在 [0, 90] 度之间。");
        Need(!searchRadiusMm.HasValue || (double.IsFinite(searchRadiusMm.Value) && searchRadiusMm.Value > 0), "searchRadiusMm 必须为大于 0 的有限数。");
        Need(double.IsFinite(maxAxialGapMm) && maxAxialGapMm >= 0, "maxAxialGapMm 必须为非负有限数。");

        var doc = Document(document, active: false);
        Need(doc is IAssemblyDoc, "sw_hole_alignment 仅支持装配体文档（IAssemblyDoc）。");
        var asm = (IAssemblyDoc)doc;

        var allComponents = Items(asm.GetComponents(false)).OfType<IComponent2>().ToArray();
        var math = (IMathUtility)App.GetMathUtility();
        var detectedHoles = new List<AssemblyHoleFeature>();
        var unresolvedLightweightComponents = new List<object>();
        int partComponentCount = 0;

        for (int compIdx = 0; compIdx < allComponents.Length; compIdx++)
        {
            var comp = allComponents[compIdx];
            if (comp.IsSuppressed()) continue;
            int supState = comp.GetSuppression2();
            if (supState is (int)swComponentSuppressionState_e.swComponentLightweight
                or (int)swComponentSuppressionState_e.swComponentFullyLightweight)
            {
                unresolvedLightweightComponents.Add(new
                {
                    componentHandle = Ref(comp, document),
                    componentName = comp.Name2 ?? $"Component_{compIdx + 1}",
                    path = comp.GetPathName() ?? "",
                    suppressionState = supState
                });
                continue;
            }
            if (comp.GetModelDoc2() is not IPartDoc partDoc) continue;
            partComponentCount++;

            string compHandle = Ref(comp, document);
            string compName = comp.Name2 ?? $"Component_{compIdx + 1}";
            string partDocId = Ref(partDoc);
            var xf = comp.Transform2;

            var compHoles = ExtractComponentHoles(comp, compIdx, compHandle, compName, partDoc, partDocId, document, xf, math);
            detectedHoles.AddRange(compHoles);
        }

        // Match corresponding holes between distinct components
        double maxCandidateAngleDeg = Math.Max(15.0, maxAngleDeg * 5.0);
        var alignedPairs = new List<object>();
        var misalignedPairs = new List<object>();
        double maxObservedDevMm = 0;
        double maxObservedAngleDeg = 0;

        var holesByComponent = detectedHoles
            .GroupBy(h => h.ComponentIndex)
            .OrderBy(g => g.Key)
            .ToArray();

        for (int gA = 0; gA < holesByComponent.Length; gA++)
        {
            var listA = holesByComponent[gA].ToArray();
            for (int gB = gA + 1; gB < holesByComponent.Length; gB++)
            {
                var listB = holesByComponent[gB].ToArray();
                var candidates = new List<(int IdxA, int IdxB, double DeviationMm, double AxisAngleDeg, double AxialGapMm)>();

                for (int i = 0; i < listA.Length; i++)
                {
                    var h1 = listA[i];
                    for (int j = 0; j < listB.Length; j++)
                    {
                        var h2 = listB[j];
                        if (!TryMeasureHolePairAlignment(
                                h1, h2, maxCandidateAngleDeg, maxAxialGapMm, searchRadiusMm,
                                out double devMm, out double angleDeg, out double gapMm))
                        {
                            continue;
                        }

                        candidates.Add((i, j, devMm, angleDeg, gapMm));
                    }
                }

                // Greedy mutual closest matching between component A and component B
                var usedA = new HashSet<int>();
                var usedB = new HashSet<int>();
                foreach (var cand in candidates.OrderBy(c => c.DeviationMm).ThenBy(c => c.AxialGapMm))
                {
                    if (usedA.Contains(cand.IdxA) || usedB.Contains(cand.IdxB))
                        continue;
                    usedA.Add(cand.IdxA);
                    usedB.Add(cand.IdxB);

                    var h1 = listA[cand.IdxA];
                    var h2 = listB[cand.IdxB];
                    if (cand.DeviationMm > maxObservedDevMm) maxObservedDevMm = cand.DeviationMm;
                    if (cand.AxisAngleDeg > maxObservedAngleDeg) maxObservedAngleDeg = cand.AxisAngleDeg;

                    bool devExceeded = cand.DeviationMm > maxDeviationMm + 1e-6;
                    bool angleExceeded = cand.AxisAngleDeg > maxAngleDeg + 1e-6;
                    bool isMisaligned = devExceeded || angleExceeded;

                    string? reason = !isMisaligned ? null
                        : (devExceeded && angleExceeded) ? "center_deviation_and_axis_tilt"
                        : devExceeded ? "center_deviation"
                        : "axis_tilt";

                    var pairPayload = new
                    {
                        aligned = !isMisaligned,
                        reason,
                        deviationMm = Math.Round(cand.DeviationMm, 6),
                        axisAngleDeg = Math.Round(cand.AxisAngleDeg, 6),
                        axialGapMm = Math.Round(cand.AxialGapMm, 6),
                        diameter1Mm = Math.Round(h1.DiameterMm, 6),
                        diameter2Mm = Math.Round(h2.DiameterMm, 6),
                        diameterDeltaMm = Math.Round(Math.Abs(h1.DiameterMm - h2.DiameterMm), 6),
                        hole1 = new
                        {
                            componentHandle = h1.ComponentHandle,
                            componentName = h1.ComponentName,
                            faceHandle = h1.PrimaryFaceHandle,
                            faceHandles = h1.FaceHandles,
                            holeType = h1.HoleKind,
                            diameterMm = Math.Round(h1.DiameterMm, 6),
                            depthMm = Math.Round(h1.DepthMm, 6),
                            centerMm = h1.CenterMm,
                            axisDirection = h1.AxisUnit
                        },
                        hole2 = new
                        {
                            componentHandle = h2.ComponentHandle,
                            componentName = h2.ComponentName,
                            faceHandle = h2.PrimaryFaceHandle,
                            faceHandles = h2.FaceHandles,
                            holeType = h2.HoleKind,
                            diameterMm = Math.Round(h2.DiameterMm, 6),
                            depthMm = Math.Round(h2.DepthMm, 6),
                            centerMm = h2.CenterMm,
                            axisDirection = h2.AxisUnit
                        }
                    };

                    if (isMisaligned)
                        misalignedPairs.Add(pairPayload);
                    else
                        alignedPairs.Add(pairPayload);
                }
            }
        }

        int lightweightCount = Math.Max(unresolvedLightweightComponents.Count, asm.GetLightWeightComponentCount());
        bool completeCheck = unresolvedLightweightComponents.Count == 0 && lightweightCount == 0;
        string? incompleteReason = completeCheck
            ? null
            : $"装配体包含 {lightweightCount} 个未解析轻化组件；本次孔对齐检查仅覆盖已解析组件且未静默更改装配轻化状态，结果不完整。";

        return new
        {
            thresholds = new
            {
                maxDeviationMm,
                maxAngleDeg,
                searchRadiusMm,
                maxAxialGapMm
            },
            completeCheck,
            incompleteReason,
            unresolvedLightweightCount = lightweightCount,
            unresolvedLightweightComponents,
            totalComponents = allComponents.Length,
            partComponentCount,
            totalHolesDetected = detectedHoles.Count,
            checkedPairCount = alignedPairs.Count + misalignedPairs.Count,
            alignedPairCount = alignedPairs.Count,
            misalignedPairCount = misalignedPairs.Count,
            hasMisalignment = misalignedPairs.Count > 0,
            maxObservedDeviationMm = Math.Round(maxObservedDevMm, 6),
            maxObservedAngleDeg = Math.Round(maxObservedAngleDeg, 6),
            misalignedPairs,
            alignedPairs,
            holes = detectedHoles.Select(h => new
            {
                componentHandle = h.ComponentHandle,
                componentName = h.ComponentName,
                faceHandle = h.PrimaryFaceHandle,
                faceHandles = h.FaceHandles,
                holeType = h.HoleKind,
                diameterMm = Math.Round(h.DiameterMm, 6),
                depthMm = Math.Round(h.DepthMm, 6),
                angularSpanDeg = Math.Round(h.AngularSpanDeg, 2),
                centerMm = h.CenterMm,
                axisDirection = h.AxisUnit
            }).ToArray()
        };
    }

    List<AssemblyHoleFeature> ExtractComponentHoles(
        IComponent2 comp,
        int compIdx,
        string compHandle,
        string compName,
        IPartDoc partDoc,
        string partDocId,
        string asmDocId,
        IMathTransform? xf,
        IMathUtility math)
    {
        var rawFaces = new List<RawConcaveHoleFace>();
        var bodies = Items(partDoc.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
        var seenPartFaces = new HashSet<string>(StringComparer.Ordinal);

        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                string partFh = Ref(face, partDocId);
                if (!seenPartFaces.Add(partFh)) continue;

                var surf = face.GetSurface() as ISurface;
                if (surf == null) continue;

                bool isCyl = surf.IsCylinder();
                bool isCone = !isCyl && surf.IsCone();
                if (!isCyl && !isCone) continue;

                double[]? originM = null;
                double[]? axisRaw = null;
                double radiusM = 0;

                if (isCyl && surf.CylinderParams is double[] cp && cp.Length >= 7)
                {
                    originM = [cp[0], cp[1], cp[2]];
                    axisRaw = [cp[3], cp[4], cp[5]];
                    radiusM = Math.Abs(cp[6]);
                }
                else if (isCone && surf.ConeParams is double[] kn && kn.Length >= 8)
                {
                    originM = [kn[0], kn[1], kn[2]];
                    axisRaw = [kn[3], kn[4], kn[5]];
                    radiusM = Math.Abs(kn[6]);
                }

                if (originM == null || axisRaw == null || !InspGeo.TryNormalize(axisRaw, out double[] axisUnit))
                    continue;

                // Canonicalize axis sign for consistent coaxial grouping within the component
                axisUnit = InspGeo.CanonicalizeAxisDirection(axisUnit);

                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                var samplePts = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, 3);
                if (samplePts.Count == 0) continue;

                var testPt = samplePts[0].PointM;
                if (!InspGeo.TryEvaluateFaceOutwardNormal(face, testPt[0], testPt[1], testPt[2], out double[] nOut))
                    continue;

                double projS = InspGeo.VecDot([testPt[0] - originM[0], testPt[1] - originM[1], testPt[2] - originM[2]], axisUnit);
                double[] onAxis = [originM[0] + projS * axisUnit[0], originM[1] + projS * axisUnit[1], originM[2] + projS * axisUnit[2]];
                double[] radialOut = [testPt[0] - onAxis[0], testPt[1] - onAxis[1], testPt[2] - onAxis[2]];
                double localRadM = InspGeo.VecLen(radialOut);
                if (localRadM <= 1e-7) continue;

                // Concave internal hole check: solid outward normal points TOWARD the hole axis
                double radialDot = InspGeo.VecDot(nOut, radialOut) / localRadM;
                if (radialDot >= -1e-4) continue; // Convex boss/shaft -> skip

                InspGeo.ComputeAxialSpanAndAzimuthSectors(
                    face, originM, axisUnit,
                    out double sMinM, out double sMaxM,
                    out bool[] sectors, out bool hasFullCircle, out double meanRadiusM);

                double effectiveDiaMm = (isCyl && radiusM > 1e-7 ? radiusM : meanRadiusM) * 2000.0;
                if (effectiveDiaMm <= 1e-4) continue;

                object? asmEnt = null;
                try { asmEnt = comp.GetCorrespondingEntity(face); } catch { }
                string asmFh = asmEnt != null && Marshal.IsComObject(asmEnt)
                    ? Ref(asmEnt, asmDocId)
                    : partFh;

                rawFaces.Add(new RawConcaveHoleFace(
                    asmFh,
                    isCyl ? "cylindrical" : "conical",
                    originM,
                    axisUnit,
                    effectiveDiaMm,
                    sMinM,
                    sMaxM,
                    sectors,
                    hasFullCircle));
            }
        }

        // Group coaxial concave hole faces in the same component (merges split 180° half-faces & counterbore/countersink segments)
        var groups = new List<List<RawConcaveHoleFace>>();
        foreach (var rf in rawFaces)
        {
            List<RawConcaveHoleFace>? matched = null;
            foreach (var g in groups)
            {
                var seed = g[0];
                double cos = Math.Abs(InspGeo.VecDot(rf.LocalAxisUnit, seed.LocalAxisUnit));
                if (cos < 0.999996) continue; // <= ~0.15 deg

                double[] diff = [rf.LocalOriginM[0] - seed.LocalOriginM[0], rf.LocalOriginM[1] - seed.LocalOriginM[1], rf.LocalOriginM[2] - seed.LocalOriginM[2]];
                double perpDistM = InspGeo.VecLen(InspGeo.VecCross(diff, seed.LocalAxisUnit));
                if (perpDistM <= 5e-5) // <= 0.05 mm coaxial tolerance
                {
                    // Check axial adjacency/overlap so two completely separate inline holes far apart on a bracket stay distinct if > 50mm gap,
                    // Wait: inline coaxial bores on the SAME clevis bracket ARE coaxial on the same pin axis! Merging or keeping them coaxial gives identical axis!
                    matched = g;
                    break;
                }
            }

            if (matched != null) matched.Add(rf);
            else groups.Add([rf]);
        }

        var result = new List<AssemblyHoleFeature>();
        double scale = 1.0;
        if (xf?.ArrayData is double[] xfArr && xfArr.Length >= 13 && xfArr[12] > 1e-9)
            scale = xfArr[12];

        foreach (var g in groups)
        {
            bool fullCircle = g.Any(x => x.HasFullCircleEdge);
            int coveredBins = 0;
            if (!fullCircle)
            {
                int sectorCount = g[0].CoveredSectors.Length;
                for (int b = 0; b < sectorCount; b++)
                {
                    if (g.Any(x => x.CoveredSectors[b]))
                        coveredBins++;
                }
            }
            double spanDeg = fullCircle ? 360.0 : coveredBins * (360.0 / 72.0);
            // Exclude 90° internal pocket fillets; keep >= 165° (semicircular 180° & full 360° holes)
            if (spanDeg < 165.0) continue;

            var seed = g[0];
            double[] axisLocal = seed.LocalAxisUnit;
            double[] originLocal = seed.LocalOriginM;

            double minS = double.PositiveInfinity;
            double maxS = double.NegativeInfinity;
            foreach (var item in g)
            {
                double shift = InspGeo.VecDot(
                    [item.LocalOriginM[0] - originLocal[0], item.LocalOriginM[1] - originLocal[1], item.LocalOriginM[2] - originLocal[2]],
                    axisLocal);
                double s0 = shift + item.SMinM;
                double s1 = shift + item.SMaxM;
                if (s0 < minS) minS = s0;
                if (s1 > maxS) maxS = s1;
            }
            if (!double.IsFinite(minS) || !double.IsFinite(maxS) || maxS < minS)
            {
                minS = 0;
                maxS = 0;
            }

            double midS = 0.5 * (minS + maxS);
            double[] startLocalM = [originLocal[0] + minS * axisLocal[0], originLocal[1] + minS * axisLocal[1], originLocal[2] + minS * axisLocal[2]];
            double[] endLocalM = [originLocal[0] + maxS * axisLocal[0], originLocal[1] + maxS * axisLocal[1], originLocal[2] + maxS * axisLocal[2]];
            double[] midLocalM = [originLocal[0] + midS * axisLocal[0], originLocal[1] + midS * axisLocal[1], originLocal[2] + midS * axisLocal[2]];

            double[] startAsmMm = TransformPointToMm(math, xf, startLocalM);
            double[] endAsmMm = TransformPointToMm(math, xf, endLocalM);
            double[] centerAsmMm = TransformPointToMm(math, xf, midLocalM);
            double[] axisAsm = TransformUnitVector(math, xf, axisLocal);

            // Primary bore = smallest cylindrical diameter if cylindrical segment exists (e.g. bolt clearance bore inside counterbore), else min diameter
            var cylItems = g.Where(x => x.HoleKind == "cylindrical").ToArray();
            double primaryDiaMm = (cylItems.Length > 0 ? cylItems.Min(x => x.DiameterMm) : g.Min(x => x.DiameterMm)) * scale;
            double minDiaMm = g.Min(x => x.DiameterMm) * scale;
            double maxDiaMm = g.Max(x => x.DiameterMm) * scale;
            string holeKind = g.All(x => x.HoleKind == "cylindrical")
                ? (g.Select(x => Math.Round(x.DiameterMm, 3)).Distinct().Count() > 1 ? "stepped_cylindrical" : "cylindrical")
                : g.All(x => x.HoleKind == "conical") ? "conical" : "countersunk_cylindrical";

            double depthMm = InspGeo.VecDist(startAsmMm, endAsmMm);
            var faceHandles = g.Select(x => x.AsmFaceHandle).Distinct(StringComparer.Ordinal).ToArray();

            result.Add(new AssemblyHoleFeature(
                compIdx,
                compHandle,
                compName,
                holeKind,
                faceHandles[0],
                faceHandles,
                primaryDiaMm,
                minDiaMm,
                maxDiaMm,
                spanDeg,
                depthMm,
                centerAsmMm.Select(v => Math.Round(v, 6)).ToArray(),
                startAsmMm.Select(v => Math.Round(v, 6)).ToArray(),
                endAsmMm.Select(v => Math.Round(v, 6)).ToArray(),
                axisAsm.Select(v => Math.Round(v, 8)).ToArray()));
        }

        return result;
    }

    static double[] TransformPointToMm(IMathUtility math, IMathTransform? xf, double[] ptM)
    {
        if (xf != null)
        {
            var mp = (IMathPoint)math.CreatePoint(ptM);
            var tp = (IMathPoint)mp.MultiplyTransform(xf);
            if (tp.ArrayData is double[] arr && arr.Length >= 3)
                return [arr[0] * 1000.0, arr[1] * 1000.0, arr[2] * 1000.0];
        }
        return [ptM[0] * 1000.0, ptM[1] * 1000.0, ptM[2] * 1000.0];
    }

    static double[] TransformUnitVector(IMathUtility math, IMathTransform? xf, double[] vec)
    {
        if (xf != null)
        {
            var mv = (IMathVector)math.CreateVector(vec);
            var tv = (IMathVector)mv.MultiplyTransform(xf);
            if (tv.ArrayData is double[] arr && arr.Length >= 3 && InspGeo.TryNormalize([arr[0], arr[1], arr[2]], out double[] u))
                return u;
        }
        return InspGeo.TryNormalize(vec, out double[] fallback) ? fallback : [0, 0, 1];
    }

    static bool TryMeasureHolePairAlignment(
        AssemblyHoleFeature h1,
        AssemblyHoleFeature h2,
        double maxCandidateAngleDeg,
        double maxAxialGapMm,
        double? explicitSearchRadiusMm,
        out double deviationMm,
        out double axisAngleDeg,
        out double axialGapMm)
    {
        deviationMm = 0;
        axisAngleDeg = 0;
        axialGapMm = 0;

        double rawDot = InspGeo.VecDot(h1.AxisUnit, h2.AxisUnit);
        double sign = rawDot >= 0 ? 1.0 : -1.0;
        double[] a1 = h1.AxisUnit;
        double[] a2 = [h2.AxisUnit[0] * sign, h2.AxisUnit[1] * sign, h2.AxisUnit[2] * sign];

        double cosTheta = Math.Clamp(Math.Abs(rawDot), -1.0, 1.0);
        axisAngleDeg = Math.Acos(cosTheta) * (180.0 / Math.PI);
        if (axisAngleDeg > maxCandidateAngleDeg) return false;

        if (!InspGeo.TryNormalize([a1[0] + a2[0], a1[1] + a2[1], a1[2] + a2[2]], out double[] aMid))
            aMid = a1;

        double[] midOrigin =
        [
            0.5 * (h1.CenterMm[0] + h2.CenterMm[0]),
            0.5 * (h1.CenterMm[1] + h2.CenterMm[1]),
            0.5 * (h1.CenterMm[2] + h2.CenterMm[2])
        ];

        double z1Start = InspGeo.VecDot([h1.StartMm[0] - midOrigin[0], h1.StartMm[1] - midOrigin[1], h1.StartMm[2] - midOrigin[2]], aMid);
        double z1End = InspGeo.VecDot([h1.EndMm[0] - midOrigin[0], h1.EndMm[1] - midOrigin[1], h1.EndMm[2] - midOrigin[2]], aMid);
        double z1Min = Math.Min(z1Start, z1End), z1Max = Math.Max(z1Start, z1End);

        double z2Start = InspGeo.VecDot([h2.StartMm[0] - midOrigin[0], h2.StartMm[1] - midOrigin[1], h2.StartMm[2] - midOrigin[2]], aMid);
        double z2End = InspGeo.VecDot([h2.EndMm[0] - midOrigin[0], h2.EndMm[1] - midOrigin[1], h2.EndMm[2] - midOrigin[2]], aMid);
        double z2Min = Math.Min(z2Start, z2End), z2Max = Math.Max(z2Start, z2End);

        double overlapStart = Math.Max(z1Min, z2Min);
        double overlapEnd = Math.Min(z1Max, z2Max);
        axialGapMm = Math.Max(0.0, overlapStart - overlapEnd);
        if (axialGapMm > maxAxialGapMm) return false;

        double zInterface = overlapStart <= overlapEnd
            ? 0.5 * (overlapStart + overlapEnd)
            : (z1Max < z2Min ? 0.5 * (z1Max + z2Min) : 0.5 * (z2Max + z1Min));

        double z1Center = InspGeo.VecDot([h1.CenterMm[0] - midOrigin[0], h1.CenterMm[1] - midOrigin[1], h1.CenterMm[2] - midOrigin[2]], aMid);
        double z2Center = InspGeo.VecDot([h2.CenterMm[0] - midOrigin[0], h2.CenterMm[1] - midOrigin[1], h2.CenterMm[2] - midOrigin[2]], aMid);

        double denom1 = Math.Max(0.1, InspGeo.VecDot(a1, aMid));
        double denom2 = Math.Max(0.1, InspGeo.VecDot(a2, aMid));
        double t1 = (zInterface - z1Center) / denom1;
        double t2 = (zInterface - z2Center) / denom2;

        double[] q1 = [h1.CenterMm[0] + t1 * a1[0], h1.CenterMm[1] + t1 * a1[1], h1.CenterMm[2] + t1 * a1[2]];
        double[] q2 = [h2.CenterMm[0] + t2 * a2[0], h2.CenterMm[1] + t2 * a2[1], h2.CenterMm[2] + t2 * a2[2]];

        double[] delta = [q2[0] - q1[0], q2[1] - q1[1], q2[2] - q1[2]];
        double along = InspGeo.VecDot(delta, aMid);
        double[] radial = [delta[0] - along * aMid[0], delta[1] - along * aMid[1], delta[2] - along * aMid[2]];
        deviationMm = InspGeo.VecLen(radial);

        double maxRadiusMm = explicitSearchRadiusMm
            ?? Math.Max(Math.Max(h1.MaxDiameterMm, h2.MaxDiameterMm) * 1.25, 5.0);

        return deviationMm <= maxRadiusMm;
    }

    // ======================== 3. Surface Curvature & Minimum Fillet Radius Check ========================

    internal sealed record FaceCurvatureReport(
        string Handle,
        string SurfaceType,
        double AreaMm2,
        int SampleCount,
        bool IsPlanar,
        string Concavity,
        double? MinRadiusMm,
        double? MinConcaveRadiusMm,
        double? MinConvexRadiusMm,
        bool ViolatesMinRadius,
        double[]? CriticalPointMm,
        double K1AtMinRadiusPerMm,
        double K2AtMinRadiusPerMm,
        double[] K1RangePerMm,
        double[] K2RangePerMm,
        double[] GaussianCurvatureRangePerMm2,
        double[] MeanCurvatureRangePerMm);

    public object CurvatureCheck(
        string document,
        double minAllowedRadiusMm = 1.0,
        string[]? faceHandles = null,
        int samplesPerFace = 32,
        bool concaveOnly = false)
    {
        Need(double.IsFinite(minAllowedRadiusMm) && minAllowedRadiusMm > 0, "minAllowedRadiusMm 必须为大于 0 的有限数。");
        Need(samplesPerFace is >= 4 and <= 500, "samplesPerFace 范围必须在 4..500 之间。");

        var doc = Document(document, active: false);
        var targetFaces = new List<(IFace2 Face, string Handle)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (faceHandles is { Length: > 0 })
        {
            foreach (var h in faceHandles)
            {
                var obj = Resolve(h);
                if (owners.TryGetValue(h, out var owner) && owner != null && owner != document)
                    throw new ArgumentException($"面句柄 {h} 属于其他文档。");
                var f = Required<IFace2>(obj, $"解析面句柄 {h}");
                if (seen.Add(h))
                    targetFaces.Add((f, h));
            }
        }
        else
        {
            Need(doc is IPartDoc, "未显式指定 faceHandles 时，sw_curvature_check 需要零件文档（IPartDoc）。");
            var part = (IPartDoc)doc;
            var bodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
            if (bodies.Length == 0)
                bodies = Items(part.GetBodies2((int)swBodyType_e.swSheetBody, false)).Cast<IBody2>().ToArray();
            Need(bodies.Length > 0, "零件中没有可供曲率检查的实体或片体。");

            foreach (var body in bodies)
            {
                foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
                {
                    string fh = Ref(face, document);
                    if (seen.Add(fh))
                        targetFaces.Add((face, fh));
                }
            }
        }

        Need(targetFaces.Count > 0, "没有可评估的目标面。");

        var faceReports = new List<FaceCurvatureReport>(targetFaces.Count);
        double? globalMinRadiusMm = null;
        string? globalMinFaceHandle = null;
        double[]? globalMinPointMm = null;

        foreach (var (face, fh) in targetFaces)
        {
            var report = InspGeo.EvaluateFaceCurvature(face, fh, samplesPerFace, minAllowedRadiusMm, concaveOnly);
            faceReports.Add(report);

            double? relevantRadius = concaveOnly ? report.MinConcaveRadiusMm : report.MinRadiusMm;
            if (relevantRadius is double r && (!globalMinRadiusMm.HasValue || r < globalMinRadiusMm.Value))
            {
                globalMinRadiusMm = r;
                globalMinFaceHandle = fh;
                globalMinPointMm = report.CriticalPointMm;
            }
        }

        var violating = faceReports.Where(f => f.ViolatesMinRadius).OrderBy(f => f.MinRadiusMm ?? double.MaxValue).ToArray();

        return new
        {
            minAllowedRadiusMm,
            concaveOnly,
            samplesPerFace,
            evaluatedFaceCount = faceReports.Count,
            hasSharpCurvatureViolation = violating.Length > 0,
            violatingFaceCount = violating.Length,
            violatingAreaMm2 = Math.Round(violating.Sum(f => f.AreaMm2), 6),
            violatingFaceHandles = violating.Select(f => f.Handle).ToArray(),
            globalMinRadiusMm,
            globalMinRadiusFaceHandle = globalMinFaceHandle,
            globalMinRadiusPointMm = globalMinPointMm,
            curvatureConvention = "主曲率 k1 >= k2（单位 1/mm）：正值表示外凸（convex，背离实体外法向弯曲），负值表示内凹（concave，朝实体外法向内凹，如内圆角/凹槽）；高斯曲率 K = k1*k2（1/mm²），平均曲率 H = (k1+k2)/2（1/mm）。平面 minRadiusMm 返回 null（无穷大）。",
            violatingFaces = violating,
            faces = faceReports
        };
    }
}

internal static class InspGeo
{
    internal static string ResolveSwInstallDirectory() => SwCompatibility.InstallDir;

    internal static double CleanDouble(double value) => double.IsFinite(value) ? Math.Round(value, 6) : 0.0;

    internal static string SurfaceTypeName(int id) => id switch
    {
        4001 => "plane",
        4002 => "cylinder",
        4003 => "cone",
        4004 => "sphere",
        4005 => "torus",
        4006 => "bspline",
        4007 => "blend",
        4008 => "offset",
        4009 => "extrusion",
        4010 => "revolution",
        _ => $"surface_{id}"
    };

    internal static string CurveTypeName(int id) => id switch
    {
        3001 => "line",
        3002 => "circle",
        3003 => "ellipse",
        3004 => "intersection",
        3005 => "bspline",
        3006 => "spcurve",
        3008 => "constparam",
        3009 => "trimmed",
        _ => $"curve_{id}"
    };

    internal static double VecDot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

    internal static double[] VecCross(double[] a, double[] b) =>
    [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0]
    ];

    internal static double VecLen(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

    internal static double VecDist(double[] a, double[] b)
    {
        double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    internal static bool TryNormalize(double[] v, out double[] unit)
    {
        double len = VecLen(v);
        if (!double.IsFinite(len) || len <= 1e-13)
        {
            unit = [0, 0, 0];
            return false;
        }
        unit = [v[0] / len, v[1] / len, v[2] / len];
        return true;
    }

    internal static double[] CanonicalizeAxisDirection(double[] unit)
    {
        const double eps = 1e-9;
        if (unit[2] < -eps) return [-unit[0], -unit[1], -unit[2]];
        if (Math.Abs(unit[2]) <= eps)
        {
            if (unit[1] < -eps) return [-unit[0], -unit[1], -unit[2]];
            if (Math.Abs(unit[1]) <= eps && unit[0] < -eps) return [-unit[0], -unit[1], -unit[2]];
        }
        return unit;
    }

    internal static void BuildOrthonormalBasis(double[] axisUnit, out double[] u, out double[] v)
    {
        double[] seed = Math.Abs(axisUnit[0]) < 0.9 ? [1, 0, 0] : [0, 1, 0];
        TryNormalize(VecCross(axisUnit, seed), out u);
        TryNormalize(VecCross(axisUnit, u), out v);
    }

    internal static bool TryGetPlanarFaceOutwardNormal(IFace2 face, ISurface surf, out double[] nOut)
    {
        nOut = [0, 0, 0];
        double sense = face.FaceInSurfaceSense() ? -1.0 : 1.0;
        if (surf.PlaneParams is double[] pp && pp.Length >= 3)
        {
            return TryNormalize([pp[0] * sense, pp[1] * sense, pp[2] * sense], out nOut);
        }
        if (face.Normal is double[] fn && fn.Length >= 3)
        {
            return TryNormalize([fn[0], fn[1], fn[2]], out nOut);
        }
        return false;
    }

    internal static bool TryEvaluateFaceOutwardNormal(IFace2 face, double xM, double yM, double zM, out double[] nOut)
    {
        nOut = [0, 0, 0];
        var surf = face.GetSurface() as ISurface;
        if (surf == null) return false;

        if (surf.IsPlane() && TryGetPlanarFaceOutwardNormal(face, surf, out nOut))
            return true;

        double sense = face.FaceInSurfaceSense() ? -1.0 : 1.0;
        if (surf.EvaluateAtPoint(xM, yM, zM) is double[] ev && ev.Length >= 3)
        {
            if (TryNormalize([ev[0] * sense, ev[1] * sense, ev[2] * sense], out nOut))
                return true;
        }

        if (face.GetClosestPointOn(xM, yM, zM) is double[] cp && cp.Length >= 3
            && surf.EvaluateAtPoint(cp[0], cp[1], cp[2]) is double[] ev2 && ev2.Length >= 3)
        {
            return TryNormalize([ev2[0] * sense, ev2[1] * sense, ev2[2] * sense], out nOut);
        }

        return false;
    }

    internal static List<(double[] PointM, double WeightAreaMm2)> SampleFacePointsWithAreaWeights(
        IFace2 face,
        double faceAreaMm2,
        int maxSamples,
        float[]? cachedTriangles = null)
    {
        var results = new List<(double[] PointM, double WeightAreaMm2)>();
        try
        {
            if ((cachedTriangles ?? face.GetTessTriangles(true) as float[]) is float[] tris && tris.Length >= 9)
            {
                int triCount = tris.Length / 9;
                var validTris = new List<(double[] CentroidM, double AreaMm2)>(triCount);
                double sumTriAreaMm2 = 0;

                for (int t = 0; t < triCount; t++)
                {
                    int b = t * 9;
                    double x0 = tris[b], y0 = tris[b + 1], z0 = tris[b + 2];
                    double x1 = tris[b + 3], y1 = tris[b + 4], z1 = tris[b + 5];
                    double x2 = tris[b + 6], y2 = tris[b + 7], z2 = tris[b + 8];

                    double[] e1 = [x1 - x0, y1 - y0, z1 - z0];
                    double[] e2 = [x2 - x0, y2 - y0, z2 - z0];
                    double triAreaMm2 = 0.5 * VecLen(VecCross(e1, e2)) * 1e6;
                    if (!double.IsFinite(triAreaMm2) || triAreaMm2 <= 1e-12) continue;

                    double[] centroid = [(x0 + x1 + x2) / 3.0, (y0 + y1 + y2) / 3.0, (z0 + z1 + z2) / 3.0];
                    validTris.Add((centroid, triAreaMm2));
                    sumTriAreaMm2 += triAreaMm2;
                }

                if (validTris.Count > 0 && sumTriAreaMm2 > 0)
                {
                    double areaScale = faceAreaMm2 > 0 ? faceAreaMm2 / sumTriAreaMm2 : 1.0;
                    if (validTris.Count <= maxSamples)
                    {
                        foreach (var (c, a) in validTris)
                        {
                            double[] pt = ProjectOntoTrimmedFace(face, c);
                            results.Add((pt, a * areaScale));
                        }
                        return results;
                    }

                    // Stratified cumulative-area sampling so samples cover the face uniformly by area
                    double stratumArea = sumTriAreaMm2 / maxSamples;
                    int triIdx = 0;
                    double accum = 0;
                    for (int s = 0; s < maxSamples; s++)
                    {
                        double targetCum = (s + 0.5) * stratumArea;
                        while (triIdx < validTris.Count - 1 && accum + validTris[triIdx].AreaMm2 < targetCum)
                        {
                            accum += validTris[triIdx].AreaMm2;
                            triIdx++;
                        }
                        double[] pt = ProjectOntoTrimmedFace(face, validTris[triIdx].CentroidM);
                        results.Add((pt, stratumArea * areaScale));
                    }
                    return results;
                }
            }
        }
        catch { }

        // Fallback via UV bounds midpoint
        var surf = face.GetSurface() as ISurface;
        if (surf != null && face.GetUVBounds() is double[] uv && uv.Length >= 4)
        {
            double uMid = 0.5 * (uv[0] + uv[1]);
            double vMid = 0.5 * (uv[2] + uv[3]);
            if (surf.Evaluate(uMid, vMid, 0, 0) is double[] ev && ev.Length >= 3)
            {
                results.Add((ProjectOntoTrimmedFace(face, [ev[0], ev[1], ev[2]]), Math.Max(faceAreaMm2, 1e-6)));
                return results;
            }
        }

        if (face.GetBox() is double[] box && box.Length >= 6)
        {
            double[] center = [0.5 * (box[0] + box[3]), 0.5 * (box[1] + box[4]), 0.5 * (box[2] + box[5])];
            results.Add((ProjectOntoTrimmedFace(face, center), Math.Max(faceAreaMm2, 1e-6)));
        }

        return results;
    }

    internal static double[] ProjectOntoTrimmedFace(IFace2 face, double[] candidateM)
    {
        try
        {
            if (face.GetClosestPointOn(candidateM[0], candidateM[1], candidateM[2]) is double[] cp && cp.Length >= 3)
                return [cp[0], cp[1], cp[2]];
        }
        catch { }
        return candidateM;
    }

    // ======================== Draft Angle Exact + Sampled Evaluator ========================

    internal static (double MinAngleDeg, double MaxAngleDeg) ComputeFaceDraftAngleRangeDeg(
        IFace2 face,
        ISurface? surf,
        double faceAreaMm2,
        double[] pullDir,
        FaceAnalysisCache.FaceEntry? cachedFace = null)
    {
        if (surf == null) return (0.0, 0.0);

        // 1. Exact analytical Plane
        if (cachedFace != null ? cachedFace.IsPlane : surf.IsPlane())
        {
            double[]? planeN = null;
            bool ok = cachedFace != null
                ? cachedFace.TryGetPlanarOutwardNormal(out planeN)
                : TryGetPlanarFaceOutwardNormal(face, surf, out planeN);
            if (ok && planeN != null)
            {
                double deg = DraftAngleDegFromNormal(planeN, pullDir);
                if (Math.Abs(deg) < 1e-7) deg = 0.0;
                return (deg, deg);
            }
        }

        // 2. Exact analytical Cylinder parallel check & extremum probe
        if ((cachedFace != null ? cachedFace.IsCylinder : surf.IsCylinder())
            && (cachedFace != null ? cachedFace.CylinderParams : surf.CylinderParams as double[]) is double[] cyl && cyl.Length >= 7)
        {
            double[] origin = [cyl[0], cyl[1], cyl[2]];
            if (TryNormalize([cyl[3], cyl[4], cyl[5]], out double[] cylAxis))
            {
                double cosAxis = Math.Clamp(VecDot(pullDir, cylAxis), -1.0, 1.0);
                double sinPsi = Math.Sqrt(Math.Max(0.0, 1.0 - cosAxis * cosAxis));
                if (sinPsi < 1e-7)
                {
                    // Cylinder axis is strictly parallel to pull direction -> exact 0° draft everywhere
                    return (0.0, 0.0);
                }

                double sMin, sMax;
                bool[] sectors;
                bool hasFullCircle;
                if (cachedFace != null)
                    cachedFace.GetOrComputeAxialSpan(origin, cylAxis, out sMin, out sMax, out sectors, out hasFullCircle, out _);
                else
                    ComputeAxialSpanAndAzimuthSectors(face, origin, cylAxis, out sMin, out sMax, out sectors, out hasFullCircle, out _);

                if (hasFullCircle || sectors.All(x => x))
                {
                    double maxMag = Math.Asin(Math.Clamp(sinPsi, 0.0, 1.0)) * (180.0 / Math.PI);
                    return (-maxMag, maxMag);
                }

                // Partial cylinder (e.g. fillet or partial arc): combine boundary/interior samples + exact radial extrema along ±pullDir_perp
                double r = Math.Abs(cyl[6]);
                double sMid = 0.5 * (sMin + sMax);
                double[] axisMid = [origin[0] + sMid * cylAxis[0], origin[1] + sMid * cylAxis[1], origin[2] + sMid * cylAxis[2]];
                double[] pullPerp = [pullDir[0] - cosAxis * cylAxis[0], pullDir[1] - cosAxis * cylAxis[1], pullDir[2] - cosAxis * cylAxis[2]];
                var extraProbes = new List<double[]>();
                if (TryNormalize(pullPerp, out double[] pUnit) && r > 1e-7)
                {
                    extraProbes.Add([axisMid[0] + r * pUnit[0], axisMid[1] + r * pUnit[1], axisMid[2] + r * pUnit[2]]);
                    extraProbes.Add([axisMid[0] - r * pUnit[0], axisMid[1] - r * pUnit[1], axisMid[2] - r * pUnit[2]]);
                }
                return SampleGeneralFaceDraftRangeDeg(face, faceAreaMm2, pullDir, extraProbes, cachedFace);
            }
        }

        // 3. Exact analytical Cone coaxial check & radial extremum probe
        if ((cachedFace != null ? cachedFace.IsCone : surf.IsCone())
            && (cachedFace != null ? cachedFace.ConeParams : surf.ConeParams as double[]) is double[] cone && cone.Length >= 8)
        {
            double[] origin = [cone[0], cone[1], cone[2]];
            if (TryNormalize([cone[3], cone[4], cone[5]], out double[] coneAxis))
            {
                double cosAxis = Math.Clamp(VecDot(pullDir, coneAxis), -1.0, 1.0);
                double sinPsi = Math.Sqrt(Math.Max(0.0, 1.0 - cosAxis * cosAxis));
                if (sinPsi < 1e-7)
                {
                    // Cone axis is strictly parallel to pull direction -> constant draft angle everywhere on the cone!
                    if (cachedFace != null)
                    {
                        var oneCached = cachedFace.GetAreaSamplesWithNormals(1);
                        if (oneCached.Count > 0 && oneCached[0].NormalOut is double[] nConeCached)
                        {
                            double deg = DraftAngleDegFromNormal(nConeCached, pullDir);
                            if (Math.Abs(deg) < 1e-7) deg = 0.0;
                            return (deg, deg);
                        }
                    }
                    else
                    {
                        var oneSample = SampleFacePointsWithAreaWeights(face, faceAreaMm2, 1);
                        if (oneSample.Count > 0 && TryEvaluateFaceOutwardNormal(face, oneSample[0].PointM[0], oneSample[0].PointM[1], oneSample[0].PointM[2], out double[] nCone))
                        {
                            double deg = DraftAngleDegFromNormal(nCone, pullDir);
                            if (Math.Abs(deg) < 1e-7) deg = 0.0;
                            return (deg, deg);
                        }
                    }
                }
            }
        }

        // 4. General surface (Sphere, Torus, B-spline, Blend, tilted Cone, etc.)
        var boxProbes = new List<double[]>();
        double[]? box = cachedFace != null ? cachedFace.BoxM : face.GetBox() as double[];
        if (box is { Length: >= 6 })
        {
            double cx = 0.5 * (box[0] + box[3]), cy = 0.5 * (box[1] + box[4]), cz = 0.5 * (box[2] + box[5]);
            double diag = Math.Max(0.01, VecDist([box[0], box[1], box[2]], [box[3], box[4], box[5]]));
            boxProbes.Add([cx + diag * pullDir[0], cy + diag * pullDir[1], cz + diag * pullDir[2]]);
            boxProbes.Add([cx - diag * pullDir[0], cy - diag * pullDir[1], cz - diag * pullDir[2]]);
        }
        return SampleGeneralFaceDraftRangeDeg(face, faceAreaMm2, pullDir, boxProbes, cachedFace);
    }

    static (double MinAngleDeg, double MaxAngleDeg) SampleGeneralFaceDraftRangeDeg(
        IFace2 face,
        double faceAreaMm2,
        double[] pullDir,
        List<double[]> extraCandidatePointsM,
        FaceAnalysisCache.FaceEntry? cachedFace = null)
    {
        double minDeg = double.PositiveInfinity;
        double maxDeg = double.NegativeInfinity;

        void EvalNormal(double[] nOut)
        {
            double deg = DraftAngleDegFromNormal(nOut, pullDir);
            if (deg < minDeg) minDeg = deg;
            if (deg > maxDeg) maxDeg = deg;
        }

        void EvalPoint(double[] ptM)
        {
            if (TryEvaluateFaceOutwardNormal(face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                EvalNormal(nOut);
        }

        if (cachedFace != null)
        {
            foreach (var (_, _, nOut) in cachedFace.GetAreaSamplesWithNormals(64))
                if (nOut != null) EvalNormal(nOut);
            foreach (var nOut in cachedFace.GetBoundarySampleNormals())
                EvalNormal(nOut);
        }
        else
        {
            foreach (var (ptM, _) in SampleFacePointsWithAreaWeights(face, faceAreaMm2, 64))
                EvalPoint(ptM);

            // Boundary loop points catch exact edge extrema on fillets, lofts, and trimmed B-splines
            foreach (ILoop2 loop in SwWorker.Items(face.GetLoops()).OfType<ILoop2>())
            {
                foreach (ICoEdge ce in SwWorker.Items(loop.GetCoEdges()).OfType<ICoEdge>())
                {
                    if (ce.GetCurveParams() is double[] cp && cp.Length >= 8)
                    {
                        double t0 = cp[6], t1 = cp[7];
                        foreach (double frac in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
                        {
                            double t = t0 + frac * (t1 - t0);
                            if (ce.Evaluate2(t, 0) is double[] ev && ev.Length >= 3)
                                EvalPoint(ProjectOntoTrimmedFace(face, [ev[0], ev[1], ev[2]]));
                        }
                    }
                }
            }
        }

        foreach (var cand in extraCandidatePointsM)
        {
            double[] proj = ProjectOntoTrimmedFace(face, cand);
            EvalPoint(proj);
        }

        if (!double.IsFinite(minDeg) || !double.IsFinite(maxDeg))
            return (0.0, 0.0);

        if (Math.Abs(minDeg) < 1e-7) minDeg = 0.0;
        if (Math.Abs(maxDeg) < 1e-7) maxDeg = 0.0;
        return (minDeg, maxDeg);
    }

    static double DraftAngleDegFromNormal(double[] unitNormal, double[] unitPullDir)
    {
        double sinVal = Math.Clamp(VecDot(unitNormal, unitPullDir), -1.0, 1.0);
        return Math.Asin(sinVal) * (180.0 / Math.PI);
    }

    // ======================== Hole Axial Span & Azimuth Coverage ========================

    internal static void ComputeAxialSpanAndAzimuthSectors(
        IFace2 face,
        double[] originM,
        double[] axisUnit,
        out double sMinM,
        out double sMaxM,
        out bool[] coveredSectors,
        out bool hasFullCircleEdge,
        out double meanRadiusM,
        IEdge[]? cachedEdges = null,
        float[]? cachedTriangles = null)
    {
        const int sectorCount = 72; // 5° per bin
        var sectors = new bool[sectorCount];
        bool fullCircle = false;
        double localSMin = double.PositiveInfinity;
        double localSMax = double.NegativeInfinity;
        double sumRad = 0;
        int radSamples = 0;

        BuildOrthonormalBasis(axisUnit, out double[] uBasis, out double[] vBasis);

        void RecordPoint(double x, double y, double z)
        {
            double dx = x - originM[0], dy = y - originM[1], dz = z - originM[2];
            double s = dx * axisUnit[0] + dy * axisUnit[1] + dz * axisUnit[2];
            if (s < localSMin) localSMin = s;
            if (s > localSMax) localSMax = s;

            double cu = dx * uBasis[0] + dy * uBasis[1] + dz * uBasis[2];
            double cv = dx * vBasis[0] + dy * vBasis[1] + dz * vBasis[2];
            double r = Math.Sqrt(cu * cu + cv * cv);
            if (r > 1e-7)
            {
                sumRad += r;
                radSamples++;
                double ang = Math.Atan2(cv, cu);
                if (ang < 0) ang += 2.0 * Math.PI;
                int bin = (int)Math.Floor(ang / (2.0 * Math.PI) * sectorCount) % sectorCount;
                sectors[bin] = true;
            }
        }

        // Check circular edges for closed 360° circle
        foreach (IEdge edge in (IEnumerable<IEdge>)(cachedEdges ?? SwWorker.Items(face.GetEdges()).OfType<IEdge>().ToArray()))
        {
            var curve = edge.GetCurve() as ICurve;
            if (curve != null && curve.IsCircle())
            {
                var sv = edge.GetStartVertex() as IVertex;
                var ev = edge.GetEndVertex() as IVertex;
                if (sv == null && ev == null)
                {
                    fullCircle = true;
                }
                else if (edge.GetCurveParams3() is ICurveParamData cpd)
                {
                    double spanRad = Math.Abs(cpd.UMaxValue - cpd.UMinValue);
                    if (spanRad >= 2.0 * Math.PI - 1e-2)
                        fullCircle = true;
                }
            }

            if ((edge.GetStartVertex() as IVertex)?.GetPoint() is double[] sp && sp.Length >= 3)
                RecordPoint(sp[0], sp[1], sp[2]);
            if ((edge.GetEndVertex() as IVertex)?.GetPoint() is double[] ep && ep.Length >= 3)
                RecordPoint(ep[0], ep[1], ep[2]);
        }

        // Use tessellation triangles to mark continuous azimuth intervals covered by each triangle
        try
        {
            if ((cachedTriangles ?? face.GetTessTriangles(true) as float[]) is float[] tris && tris.Length >= 9)
            {
                int triCount = tris.Length / 9;
                for (int t = 0; t < triCount; t++)
                {
                    int b = t * 9;
                    double[] angles = new double[3];
                    int validAngles = 0;
                    for (int k = 0; k < 3; k++)
                    {
                        double x = tris[b + k * 3], y = tris[b + k * 3 + 1], z = tris[b + k * 3 + 2];
                        RecordPoint(x, y, z);
                        double dx = x - originM[0], dy = y - originM[1], dz = z - originM[2];
                        double cu = dx * uBasis[0] + dy * uBasis[1] + dz * uBasis[2];
                        double cv = dx * vBasis[0] + dy * vBasis[1] + dz * vBasis[2];
                        if (cu * cu + cv * cv > 1e-14)
                        {
                            double a = Math.Atan2(cv, cu);
                            if (a < 0) a += 2.0 * Math.PI;
                            angles[validAngles++] = a;
                        }
                    }

                    // Fill bins along short triangle chord (< 60°) so coarse tessellation doesn't leave empty gaps
                    if (validAngles == 3)
                    {
                        for (int e = 0; e < 3; e++)
                        {
                            double a0 = angles[e];
                            double a1 = angles[(e + 1) % 3];
                            double diff = a1 - a0;
                            while (diff > Math.PI) diff -= 2.0 * Math.PI;
                            while (diff < -Math.PI) diff += 2.0 * Math.PI;
                            if (Math.Abs(diff) < Math.PI / 2.5)
                            {
                                int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(diff) / (2.0 * Math.PI / sectorCount)));
                                for (int s = 0; s <= steps; s++)
                                {
                                    double aInterp = a0 + diff * s / steps;
                                    if (aInterp < 0) aInterp += 2.0 * Math.PI;
                                    if (aInterp >= 2.0 * Math.PI) aInterp -= 2.0 * Math.PI;
                                    int bin = (int)Math.Floor(aInterp / (2.0 * Math.PI) * sectorCount) % sectorCount;
                                    sectors[bin] = true;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { }

        if (!double.IsFinite(localSMin) || !double.IsFinite(localSMax))
        {
            localSMin = 0;
            localSMax = 0;
        }
        sMinM = localSMin;
        sMaxM = localSMax;
        coveredSectors = sectors;
        hasFullCircleEdge = fullCircle;
        meanRadiusM = radSamples > 0 ? sumRad / radSamples : 0;
    }

    // ======================== Surface Principal Curvature Evaluator ========================

    internal static SwWorker.FaceCurvatureReport EvaluateFaceCurvature(
        IFace2 face,
        string handle,
        int samplesPerFace,
        double minAllowedRadiusMm,
        bool concaveOnly,
        FaceAnalysisCache.FaceEntry? cachedFace = null)
    {
        if (cachedFace != null && cachedFace.TryGetCurvatureReport(samplesPerFace, minAllowedRadiusMm, concaveOnly, out var cachedReport))
            return cachedReport;

        var surf = cachedFace != null ? cachedFace.Surface : face.GetSurface() as ISurface;
        string sType = cachedFace != null ? cachedFace.SurfaceType : SurfaceTypeName(surf?.Identity() ?? 0);
        double areaMm2 = cachedFace != null ? cachedFace.AreaMm2 : Math.Max(0, face.GetArea() * 1e6);

        if (surf == null || (cachedFace != null ? cachedFace.IsPlane : surf.IsPlane()))
        {
            var planar = new SwWorker.FaceCurvatureReport(
                handle,
                sType,
                Math.Round(areaMm2, 6),
                1,
                true,
                "planar",
                null,
                null,
                null,
                false,
                null,
                0.0,
                0.0,
                [0.0, 0.0],
                [0.0, 0.0],
                [0.0, 0.0],
                [0.0, 0.0]);
            cachedFace?.SetCurvatureReport(samplesPerFace, minAllowedRadiusMm, concaveOnly, planar);
            return planar;
        }

        // Gather candidate 3D points on the trimmed face (meters)
        var evalPointsM = new List<double[]>();
        var sampledPts = cachedFace != null
            ? cachedFace.GetAreaSamples(samplesPerFace)
            : SampleFacePointsWithAreaWeights(face, areaMm2, samplesPerFace);
        foreach (var (ptM, _) in sampledPts)
            evalPointsM.Add(ptM);

        // UV grid interior probe
        double[]? uvBounds = face.GetUVBounds() as double[];
        if (uvBounds is { Length: >= 4 })
        {
            const int gridN = 5;
            for (int iu = 0; iu < gridN; iu++)
            {
                double u = uvBounds[0] + (iu + 0.5) / gridN * (uvBounds[1] - uvBounds[0]);
                for (int iv = 0; iv < gridN; iv++)
                {
                    double v = uvBounds[2] + (iv + 0.5) / gridN * (uvBounds[3] - uvBounds[2]);
                    try
                    {
                        if (surf.Evaluate(u, v, 0, 0) is double[] evUv && evUv.Length >= 3)
                        {
                            double[] cand = [evUv[0], evUv[1], evUv[2]];
                            double[] proj = ProjectOntoTrimmedFace(face, cand);
                            if (VecDist(cand, proj) <= 2e-5)
                                evalPointsM.Add(proj);
                        }
                    }
                    catch { }
                }
            }

            // ISurface.FindMinimumRadius exact kernel search
            try
            {
                double[] uArr = [uvBounds[0], uvBounds[1]];
                double[] vArr = [uvBounds[2], uvBounds[3]];
                int numMinR = 0;
                object? radiiObj = null;
                object? locObj = null;
                object? uvObj = null;
                if (surf.FindMinimumRadius(uArr, vArr, ref numMinR, ref radiiObj, ref locObj, ref uvObj)
                    && numMinR > 0 && locObj is Array locArr)
                {
                    foreach (var item in locArr)
                    {
                        if (item is IMathPoint mp && mp.ArrayData is double[] coords && coords.Length >= 3)
                        {
                            double[] proj = ProjectOntoTrimmedFace(face, [coords[0], coords[1], coords[2]]);
                            if (VecDist([coords[0], coords[1], coords[2]], proj) <= 5e-5)
                                evalPointsM.Add(proj);
                        }
                    }
                }
            }
            catch { }
        }

        // Boundary coedge midpoints (minimum fillet/loft radius often lies on trimmed boundary)
        foreach (ILoop2 loop in (IEnumerable<ILoop2>)(cachedFace != null ? cachedFace.Loops : SwWorker.Items(face.GetLoops()).OfType<ILoop2>().ToArray()))
        {
            foreach (ICoEdge ce in SwWorker.Items(loop.GetCoEdges()).OfType<ICoEdge>())
            {
                if (ce.GetCurveParams() is double[] cp && cp.Length >= 8)
                {
                    double tMid = 0.5 * (cp[6] + cp[7]);
                    if (ce.Evaluate2(tMid, 0) is double[] ev && ev.Length >= 3)
                        evalPointsM.Add(ProjectOntoTrimmedFace(face, [ev[0], ev[1], ev[2]]));
                }
            }
        }

        // Calibrate curvature sign once per face so positive k = convex (curves away from outward solid normal),
        // negative k = concave (curves toward outward solid normal, i.e., inner fillet / cavity)
        double signCalibration = DetermineConvexPositiveSignMultiplier(face, surf, evalPointsM);

        double k1Min = double.PositiveInfinity, k1Max = double.NegativeInfinity;
        double k2Min = double.PositiveInfinity, k2Max = double.NegativeInfinity;
        double gMin = double.PositiveInfinity, gMax = double.NegativeInfinity;
        double hMin = double.PositiveInfinity, hMax = double.NegativeInfinity;

        double maxAbsKPerMm = 0;
        double maxConcaveKPerMm = 0; // magnitude of most negative k
        double maxConvexKPerMm = 0;  // magnitude of most positive k
        double critK1 = 0, critK2 = 0;
        double[]? critPointMm = null;
        int validCount = 0;

        foreach (var pt in evalPointsM)
        {
            if (surf.EvaluateAtPoint(pt[0], pt[1], pt[2]) is not double[] ev || ev.Length < 11)
                continue;
            if (!double.IsFinite(ev[9]) || !double.IsFinite(ev[10]))
                continue;

            // Convert 1/m to 1/mm and apply physical convex-positive sign
            double ka = (ev[9] / 1000.0) * signCalibration;
            double kb = (ev[10] / 1000.0) * signCalibration;
            if (Math.Abs(ka) < 1e-10) ka = 0.0;
            if (Math.Abs(kb) < 1e-10) kb = 0.0;

            double k1 = Math.Max(ka, kb);
            double k2 = Math.Min(ka, kb);
            double gauss = k1 * k2;
            double mean = 0.5 * (k1 + k2);

            validCount++;
            if (k1 < k1Min) k1Min = k1;
            if (k1 > k1Max) k1Max = k1;
            if (k2 < k2Min) k2Min = k2;
            if (k2 > k2Max) k2Max = k2;
            if (gauss < gMin) gMin = gauss;
            if (gauss > gMax) gMax = gauss;
            if (mean < hMin) hMin = mean;
            if (mean > hMax) hMax = mean;

            if (k1 > maxConvexKPerMm) maxConvexKPerMm = k1;
            if (-k2 > maxConcaveKPerMm) maxConcaveKPerMm = -k2;

            double relevantK = concaveOnly ? Math.Max(0.0, -k2) : Math.Max(Math.Abs(k1), Math.Abs(k2));
            if (relevantK > maxAbsKPerMm || critPointMm == null)
            {
                maxAbsKPerMm = relevantK;
                critK1 = k1;
                critK2 = k2;
                critPointMm = [Math.Round(pt[0] * 1000.0, 6), Math.Round(pt[1] * 1000.0, 6), Math.Round(pt[2] * 1000.0, 6)];
            }
        }

        // Cross-check analytical exact radius for analytic surfaces (cylinder, sphere, cone, torus)
        double overallMaxAbsK = Math.Max(maxConvexKPerMm, maxConcaveKPerMm);
        bool hasAnalyticCurvature = false;
        double analyticK1 = 0.0, analyticK2 = 0.0;
        bool analyticConcave = face.FaceInSurfaceSense();

        void ApplyAnalyticCurvature(double exactK, double secondaryK, bool overrideSampled)
        {
            if (overrideSampled || validCount == 0)
            {
                hasAnalyticCurvature = true;
                overallMaxAbsK = exactK;
                bool useConcave = validCount > 0 && (maxConcaveKPerMm > 0 || maxConvexKPerMm > 0)
                    ? maxConcaveKPerMm >= maxConvexKPerMm
                    : analyticConcave;
                if (useConcave)
                {
                    maxConcaveKPerMm = exactK;
                    if (validCount == 0) maxConvexKPerMm = 0.0;
                    analyticK1 = -secondaryK;
                    analyticK2 = -exactK;
                }
                else
                {
                    maxConvexKPerMm = exactK;
                    if (validCount == 0) maxConcaveKPerMm = 0.0;
                    analyticK1 = exactK;
                    analyticK2 = secondaryK;
                }
            }
        }

        if (surf.IsCylinder() && surf.CylinderParams is double[] cpCyl && cpCyl.Length >= 7
            && double.IsFinite(cpCyl[6]) && Math.Abs(cpCyl[6]) > 1e-9)
        {
            double exactK = 1.0 / (Math.Abs(cpCyl[6]) * 1000.0);
            ApplyAnalyticCurvature(exactK, 0.0, overrideSampled: true);
        }
        else if (surf.IsSphere() && surf.SphereParams is double[] spSph && spSph.Length >= 4
            && double.IsFinite(spSph[3]) && Math.Abs(spSph[3]) > 1e-9)
        {
            double exactK = 1.0 / (Math.Abs(spSph[3]) * 1000.0);
            ApplyAnalyticCurvature(exactK, exactK, overrideSampled: true);
        }
        else if (surf.IsCone() && surf.ConeParams is double[] knCone && knCone.Length >= 8
            && double.IsFinite(knCone[6]) && double.IsFinite(knCone[7]) && Math.Abs(knCone[6]) > 1e-9)
        {
            double cosHalf = Math.Abs(Math.Cos(knCone[7]));
            if (cosHalf > 1e-9)
            {
                double exactK = cosHalf / (Math.Abs(knCone[6]) * 1000.0);
                ApplyAnalyticCurvature(exactK, 0.0, overrideSampled: false);
            }
        }
        else if (surf.IsTorus() && surf.TorusParams is double[] tpTor && tpTor.Length >= 8
            && double.IsFinite(tpTor[6]) && double.IsFinite(tpTor[7]) && Math.Abs(tpTor[7]) > 1e-9)
        {
            double minorR = Math.Abs(tpTor[7]);
            double majorR = Math.Abs(tpTor[6]);
            double exactK = 1.0 / (minorR * 1000.0);
            double secondaryK = majorR > 1e-9 ? 1.0 / ((majorR + minorR) * 1000.0) : 0.0;
            ApplyAnalyticCurvature(exactK, secondaryK, overrideSampled: false);
        }

        if ((!hasAnalyticCurvature && validCount == 0) || overallMaxAbsK <= 1e-9)
        {
            return new SwWorker.FaceCurvatureReport(
                handle,
                sType,
                Math.Round(areaMm2, 6),
                validCount,
                overallMaxAbsK <= 1e-9,
                "planar",
                null,
                null,
                null,
                false,
                critPointMm,
                0.0,
                0.0,
                [0.0, 0.0],
                [0.0, 0.0],
                [0.0, 0.0],
                [0.0, 0.0]);
        }

        if (validCount == 0 && hasAnalyticCurvature)
        {
            critK1 = analyticK1;
            critK2 = analyticK2;
            k1Min = k1Max = analyticK1;
            k2Min = k2Max = analyticK2;
            double g = analyticK1 * analyticK2;
            double h = 0.5 * (analyticK1 + analyticK2);
            gMin = gMax = g;
            hMin = hMax = h;
        }

        double? minRadiusMm = Math.Round(1.0 / overallMaxAbsK, 6);
        double? minConcaveRadiusMm = maxConcaveKPerMm > 1e-9 ? Math.Round(1.0 / maxConcaveKPerMm, 6) : null;
        double? minConvexRadiusMm = maxConvexKPerMm > 1e-9 ? Math.Round(1.0 / maxConvexKPerMm, 6) : null;

        string concavity = (maxConvexKPerMm > 1e-7 && maxConcaveKPerMm > 1e-7) ? "saddle"
            : maxConcaveKPerMm > 1e-7 ? "concave"
            : maxConvexKPerMm > 1e-7 ? "convex"
            : "planar";

        bool violates = concaveOnly
            ? (minConcaveRadiusMm.HasValue && minConcaveRadiusMm.Value < minAllowedRadiusMm - 1e-6)
            : (minRadiusMm.HasValue && minRadiusMm.Value < minAllowedRadiusMm - 1e-6);

        var resultReport = new SwWorker.FaceCurvatureReport(
            handle,
            sType,
            Math.Round(areaMm2, 6),
            validCount,
            false,
            concavity,
            minRadiusMm,
            minConcaveRadiusMm,
            minConvexRadiusMm,
            violates,
            critPointMm,
            Math.Round(critK1, 6),
            Math.Round(critK2, 6),
            [Math.Round(k1Min, 6), Math.Round(k1Max, 6)],
            [Math.Round(k2Min, 6), Math.Round(k2Max, 6)],
            [Math.Round(gMin, 8), Math.Round(gMax, 8)],
            [Math.Round(hMin, 6), Math.Round(hMax, 6)]);
        cachedFace?.SetCurvatureReport(samplesPerFace, minAllowedRadiusMm, concaveOnly, resultReport);
        return resultReport;
    }

    static double DetermineConvexPositiveSignMultiplier(IFace2 face, ISurface surf, List<double[]> pointsM)
    {
        double sense = face.FaceInSurfaceSense() ? -1.0 : 1.0;

        foreach (var pt in pointsM)
        {
            if (surf.EvaluateAtPoint(pt[0], pt[1], pt[2]) is not double[] ev || ev.Length < 11)
                continue;

            int pick = Math.Abs(ev[9]) >= Math.Abs(ev[10]) ? 0 : 1;
            double rawK = pick == 0 ? ev[9] : ev[10];
            if (!double.IsFinite(rawK) || Math.Abs(rawK) < 1e-3) continue; // Need R < 1000 m for crisp finite-step sign test

            double[] dir = pick == 0 ? [ev[3], ev[4], ev[5]] : [ev[6], ev[7], ev[8]];
            if (!TryNormalize(dir, out double[] dUnit)) continue;
            if (!TryNormalize([ev[0] * sense, ev[1] * sense, ev[2] * sense], out double[] nOut)) continue;

            double rM = 1.0 / Math.Abs(rawK);
            double stepM = Math.Clamp(rM * 0.05, 1e-5, 1e-3);
            double[] shifted = [pt[0] + stepM * dUnit[0], pt[1] + stepM * dUnit[1], pt[2] + stepM * dUnit[2]];
            if (surf.GetClosestPointOn(shifted[0], shifted[1], shifted[2]) is double[] onSurf && onSurf.Length >= 3)
            {
                // Normal deflection along outward normal: < 0 means surface bends into solid (convex), > 0 means bends into space (concave)
                double normalDeflection = (onSurf[0] - pt[0]) * nOut[0] + (onSurf[1] - pt[1]) * nOut[1] + (onSurf[2] - pt[2]) * nOut[2];
                if (Math.Abs(normalDeflection) > 1e-11)
                {
                    bool physicallyConvex = normalDeflection < 0;
                    double desiredSign = physicallyConvex ? 1.0 : -1.0;
                    return (rawK > 0 ? 1.0 : -1.0) * desiredSign;
                }
            }
        }

        return -sense;
    }
}
