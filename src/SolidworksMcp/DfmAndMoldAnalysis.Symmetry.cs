using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // ======================== 3. Geometric & Topological Symmetry Check (sw_symmetry_check) ========================

    internal sealed record SymmetryPlaneSpec(string Name, double[] OriginM, double[] NormalUnit);

    internal sealed record FaceSymmetrySampleMeta(
        string Handle,
        string SurfaceType,
        double AreaMm2,
        double[] BoxMm,
        bool HasValidBox,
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
            toleranceMm,
            mirrorPlane: pSpec);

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

        using (ActivateScope(doc, document))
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
                bool hasValidBox = false;
                double[] boxMm = [0, 0, 0, 0, 0, 0];
                if (face.GetBox() is double[] fb && EngineeringMath.IsValidAabb(fb))
                {
                    boxMm = [fb[0] * 1000.0, fb[1] * 1000.0, fb[2] * 1000.0, fb[3] * 1000.0, fb[4] * 1000.0, fb[5] * 1000.0];
                    hasValidBox = true;
                }

                var pts = new List<(double[] PointM, double[] NormalOut)>();
                foreach (var (ptM, _) in SampleFaceDenseWithAreaWeights(face, areaMm2, minSamples: 5, maxSamples: 12))
                {
                    if (InspGeo.TryEvaluateFaceOutwardNormal(face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                    {
                        pts.Add((ptM, nOut));
                        if (hasValidBox)
                        {
                            double px = ptM[0] * 1000.0, py = ptM[1] * 1000.0, pz = ptM[2] * 1000.0;
                            if (px < boxMm[0]) boxMm[0] = px;
                            if (py < boxMm[1]) boxMm[1] = py;
                            if (pz < boxMm[2]) boxMm[2] = pz;
                            if (px > boxMm[3]) boxMm[3] = px;
                            if (py > boxMm[4]) boxMm[4] = py;
                            if (pz > boxMm[5]) boxMm[5] = pz;
                        }
                    }
                }
                result.Add(new FaceSymmetrySampleMeta(fh, sType, areaMm2, boxMm, hasValidBox, pts, face));
            }
        }
        return result;
    }

    static (string[] SymmetricHandles, string[] AsymmetricHandles, int SelfSymmetricCount, int PairedSymmetricCount, double SymmetricAreaMm2, double AsymmetricAreaMm2, List<object> AsymmetricDetails)
        EvaluateFaceTransformSymmetry(
            List<FaceSymmetrySampleMeta> faces,
            Func<double[], double[]> transformPointM,
            Func<double[], double[]> transformNormal,
            double toleranceMm,
            SymmetryPlaneSpec? mirrorPlane = null)
    {
        double tolM = toleranceMm / 1000.0;
        // Include a small 0.05 mm safety slack for SW approximate face boxes so AABB pruning has zero false negatives.
        double boxExpandMm = toleranceMm + Math.Max(0.05, toleranceMm * 0.1);
        double[]? planeOriginMm = mirrorPlane != null
            ? [mirrorPlane.OriginM[0] * 1000.0, mirrorPlane.OriginM[1] * 1000.0, mirrorPlane.OriginM[2] * 1000.0]
            : null;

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

            // Pre-transform sample points and normals once per source face instead of recomputing per candidate.
            var transformedSamples = new (double[] PtM, double[] PtMm, double[] Norm)[src.Samples.Count];
            for (int s = 0; s < src.Samples.Count; s++)
            {
                var (ptM, nOut) = src.Samples[s];
                double[] tPt = transformPointM(ptM);
                double[] tNorm = transformNormal(nOut);
                transformedSamples[s] = (tPt, [tPt[0] * 1000.0, tPt[1] * 1000.0, tPt[2] * 1000.0], tNorm);
            }

            double[]? transformedSrcBoxMm = null;
            if (src.HasValidBox)
            {
                transformedSrcBoxMm = mirrorPlane != null
                    ? EngineeringMath.ReflectAabb(src.BoxMm, planeOriginMm!, mirrorPlane.NormalUnit)
                    : EngineeringMath.TransformAabb(src.BoxMm, ptMm =>
                    {
                        var m = transformPointM([ptMm[0] / 1000.0, ptMm[1] / 1000.0, ptMm[2] / 1000.0]);
                        return [m[0] * 1000.0, m[1] * 1000.0, m[2] * 1000.0];
                    });
                for (int s = 0; s < transformedSamples.Length; s++)
                {
                    var p = transformedSamples[s].PtMm;
                    if (p[0] < transformedSrcBoxMm[0]) transformedSrcBoxMm[0] = p[0];
                    if (p[1] < transformedSrcBoxMm[1]) transformedSrcBoxMm[1] = p[1];
                    if (p[2] < transformedSrcBoxMm[2]) transformedSrcBoxMm[2] = p[2];
                    if (p[0] > transformedSrcBoxMm[3]) transformedSrcBoxMm[3] = p[0];
                    if (p[1] > transformedSrcBoxMm[4]) transformedSrcBoxMm[4] = p[1];
                    if (p[2] > transformedSrcBoxMm[5]) transformedSrcBoxMm[5] = p[2];
                }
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
                // Pure-C# AABB pruning before any cross-process COM GetClosestPointOn call.
                if (transformedSrcBoxMm != null && cand.HasValidBox)
                {
                    if (!EngineeringMath.AabbIntersectsExpanded(transformedSrcBoxMm, cand.BoxMm, boxExpandMm))
                        continue;
                    if (mirrorPlane != null
                        && !EngineeringMath.MirroredAabbIntersects(src.BoxMm, cand.BoxMm, planeOriginMm!, mirrorPlane.NormalUnit, boxExpandMm))
                        continue;
                }

                double maxDevM = 0;
                bool allOnCand = true;
                for (int s = 0; s < transformedSamples.Length; s++)
                {
                    var (tPt, _, tNorm) = transformedSamples[s];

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
                for (int s = 0; s < transformedSamples.Length; s++)
                {
                    var (tPt, tPtMm, tNorm) = transformedSamples[s];
                    double minPtDistM = double.PositiveInfinity;
                    bool ptOk = false;

                    foreach (var cand in faces)
                    {
                        if (cand.SurfaceType != src.SurfaceType) continue;
                        if (cand.HasValidBox && !EngineeringMath.PointInExpandedAabb(tPtMm, cand.BoxMm, boxExpandMm)) continue;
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
}
