using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // ======================== B-rep Geometry & Ray-Cast Wall Thickness ========================

    IModelDoc2 ResolvePlasticsDocument(string? document, out string docId)
    {
        if (string.IsNullOrWhiteSpace(document) || document.Equals("active", StringComparison.OrdinalIgnoreCase))
        {
            var active = app?.ActiveDoc as IModelDoc2
                ?? throw new ArgumentException("未提供 document 句柄且当前无活动 SOLIDWORKS 文档。");
            docId = Ref(active);
            return active;
        }

        var doc = Document(document, active: false);
        docId = document;
        return doc;
    }

    PlasticsBrepGeometryMetrics ExtractBrepMetricsForPlastics(
        IModelDoc2 doc,
        string docId,
        string? bodyHandle,
        double[]? moldOpeningDirection,
        double[]? gateLocationMm,
        double? wallThicknessOverrideMm)
    {
        var tempCopies = new List<IBody2>();
        var tempFaces = new List<IFace2>();
        try
        {
            var collected = CollectSolidBodiesForPlastics(doc, bodyHandle, tempCopies);
            var bodies = collected.Select(x => x.Body).ToArray();
            PlasticsNeed(bodies.Length > 0, "当前文档未检测到可用于注塑分析的实体（swSolidBody）。");

            double totalVolM3 = 0.0;
            double totalAreaM2 = 0.0;
            double weightedComX = 0.0, weightedComY = 0.0, weightedComZ = 0.0;

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

            var bodyNames = new List<string>(collected.Length);
            var allFaces = new List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)>();
            int internalLoopCount = 0;

            foreach (var (body, displayName, isTempCopy) in collected)
            {
                bodyNames.Add(string.IsNullOrWhiteSpace(displayName) ? $"Body_{bodyNames.Count + 1}" : displayName);
                if (body.GetMassProperties(1.0) is double[] mp && mp.Length >= 5 && double.IsFinite(mp[3]) && mp[3] > 0)
                {
                    double v = mp[3];
                    totalVolM3 += v;
                    totalAreaM2 += Math.Max(0.0, mp[4]);
                    weightedComX += mp[0] * v;
                    weightedComY += mp[1] * v;
                    weightedComZ += mp[2] * v;
                }

                if (body.GetBodyBox() is double[] bb && bb.Length >= 6)
                {
                    minX = Math.Min(minX, bb[0]); minY = Math.Min(minY, bb[1]); minZ = Math.Min(minZ, bb[2]);
                    maxX = Math.Max(maxX, bb[3]); maxY = Math.Max(maxY, bb[4]); maxZ = Math.Max(maxZ, bb[5]);
                }

                foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
                {
                    if (isTempCopy) tempFaces.Add(face);
                    double areaM2 = Math.Max(0.0, face.GetArea());
                    int loopCount = 1;
                    try { loopCount = Math.Max(1, face.GetLoopCount()); } catch { }
                    internalLoopCount += Math.Max(0, loopCount - 1);

                    float[]? tris = null;
                    try { tris = face.GetTessTriangles(true) as float[]; } catch { }

                    double[] fCent = EstimateFaceCentroidFromTrisOrBox(face, tris);
                    allFaces.Add((face, areaM2, fCent, loopCount, tris));
                }
            }

            PlasticsNeed(totalVolM3 > 1e-13 && totalAreaM2 > 1e-10, "实体体积或表面积为零，无法执行注塑成型分析。");
            double[] comM = [weightedComX / totalVolM3, weightedComY / totalVolM3, weightedComZ / totalVolM3];

            if (!double.IsFinite(minX) || !double.IsFinite(maxX))
            {
                minX = comM[0] - 0.01; maxX = comM[0] + 0.01;
                minY = comM[1] - 0.01; maxY = comM[1] + 0.01;
                minZ = comM[2] - 0.01; maxZ = comM[2] + 0.01;
            }

            double[] spanM = [Math.Max(1e-6, maxX - minX), Math.Max(1e-6, maxY - minY), Math.Max(1e-6, maxZ - minZ)];

            // Determine mold opening direction unit vector (user vector or shortest bbox axis)
            double[] dOpen = [0.0, 0.0, 1.0];
            if (moldOpeningDirection != null)
            {
                PlasticsNeed(
                    moldOpeningDirection.Length >= 3
                    && moldOpeningDirection.Take(3).All(double.IsFinite)
                    && InspGeo.TryNormalize([moldOpeningDirection[0], moldOpeningDirection[1], moldOpeningDirection[2]], out dOpen),
                    "moldOpeningDirection 必须是长度至少为 3 的非零有限向量。");
            }
            else
            {
                dOpen = spanM[2] <= spanM[0] && spanM[2] <= spanM[1]
                    ? [0.0, 0.0, 1.0]
                    : (spanM[1] <= spanM[0] ? [0.0, 1.0, 0.0] : [1.0, 0.0, 0.0]);
            }

            // Compute true projected silhouette area normal to dOpen via UV rasterization + normal integral cross-check
            ComputeProjectedAreaM2(allFaces, dOpen, out double projectedAreaM2, out double bboxProjectedAreaM2);

            // Ray-cast wall thickness measurement (unless explicitly overridden)
            PlasticsRayThicknessMetrics thicknessMetrics = MeasurePlasticsWallThickness(
                doc,
                docId,
                bodies,
                allFaces,
                totalVolM3,
                totalAreaM2,
                spanM,
                wallThicknessOverrideMm);

            // Gate placement & geodesic/Euclidean longest flow path
            bool gateAutoSelected;
            double[] gateM;
            if (gateLocationMm != null)
            {
                PlasticsNeed(
                    gateLocationMm.Length >= 3 && gateLocationMm.Take(3).All(double.IsFinite),
                    "gateLocationMm 必须是包含 [x, y, z]（mm）的三维有限坐标数组。");
                gateM = [gateLocationMm[0] * 1e-3, gateLocationMm[1] * 1e-3, gateLocationMm[2] * 1e-3];
                gateAutoSelected = false;
            }
            else
            {
                var largestFace = allFaces.OrderByDescending(f => f.AreaM2).First();
                gateM = largestFace.Face.GetClosestPointOn(comM[0], comM[1], comM[2]) is double[] cp && cp.Length >= 3
                    ? [cp[0], cp[1], cp[2]]
                    : largestFace.CentroidM;
                gateAutoSelected = true;
            }

            double flowLengthM = EstimateMaxFlowLengthM(allFaces, gateM, thicknessMetrics.NominalThicknessMm, spanM);
            double nominalThicknessM = Math.Max(1e-4, thicknessMetrics.NominalThicknessMm * 1e-3);
            double effWidthM = Math.Clamp(totalVolM3 / Math.Max(flowLengthM * nominalThicknessM, 1e-10), nominalThicknessM, Math.Sqrt(totalAreaM2));
            double ltRatio = flowLengthM / nominalThicknessM;
            int estimatedObstructions = Math.Max(0, internalLoopCount / 2);

            return new PlasticsBrepGeometryMetrics(
                bodies.Length,
                [.. bodyNames],
                totalVolM3,
                totalAreaM2,
                comM,
                [minX, minY, minZ],
                [maxX, maxY, maxZ],
                spanM,
                dOpen,
                projectedAreaM2,
                bboxProjectedAreaM2,
                gateM,
                gateAutoSelected,
                flowLengthM,
                effWidthM,
                ltRatio,
                internalLoopCount,
                estimatedObstructions,
                thicknessMetrics);
        }
        finally
        {
            foreach (var face in tempFaces) SafeReleaseCom(face);
            foreach (var copy in tempCopies) SafeReleaseCom(copy);
        }
    }

    (IBody2 Body, string DisplayName, bool IsTempCopy)[] CollectSolidBodiesForPlastics(
        IModelDoc2 doc,
        string? bodyHandle,
        List<IBody2> tempCopiesToRelease)
    {
        if (!string.IsNullOrWhiteSpace(bodyHandle))
        {
            var b = Resolve(bodyHandle) as IBody2
                ?? throw new ArgumentException("bodyHandle 必须是有效的 IBody2 句柄。");
            return [(b, b.Name ?? "Body_1", false)];
        }

        if (doc is IPartDoc part)
        {
            return Items(part.GetBodies2((int)swBodyType_e.swSolidBody, true))
                .OfType<IBody2>()
                .Select((b, idx) => (b, string.IsNullOrWhiteSpace(b.Name) ? $"Body_{idx + 1}" : b.Name, false))
                .ToArray();
        }

        if (doc is IAssemblyDoc asm)
        {
            var list = new List<(IBody2 Body, string DisplayName, bool IsTempCopy)>();
            foreach (IComponent2 comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
            {
                if (comp.IsSuppressed()) continue;
                var compXform = comp.Transform2;
                string compName = comp.Name2 ?? "Component";
                foreach (IBody2 b in Items(comp.GetBodies3((int)swBodyType_e.swSolidBody, out _)).OfType<IBody2>())
                {
                    string displayName = string.IsNullOrWhiteSpace(b.Name) ? compName : $"{compName}:{b.Name}";
                    object? copiedObj = null;
                    try { copiedObj = b.Copy2(true); } catch { }
                    if (copiedObj is IBody2 copy)
                    {
                        tempCopiesToRelease.Add(copy);
                        if (compXform != null)
                        {
                            try { copy.ApplyTransform(compXform); }
                            catch { /* 保持单位变换回退，不修改原模型实体 */ }
                        }
                        list.Add((copy, displayName, true));
                    }
                    else
                    {
                        list.Add((b, displayName, false));
                    }
                }
            }
            return [.. list];
        }

        throw new ArgumentException("sw_plastics 仅支持零件（IPartDoc）或装配体（IAssemblyDoc）文档。");
    }

    static double[] EstimateFaceCentroidFromTrisOrBox(IFace2 face, float[]? tris)
    {
        if (tris is { Length: >= 9 })
        {
            double sx = 0, sy = 0, sz = 0, areaSum = 0;
            int triCount = tris.Length / 9;
            for (int i = 0; i < triCount; i++)
            {
                int b = i * 9;
                double x0 = tris[b], y0 = tris[b + 1], z0 = tris[b + 2];
                double x1 = tris[b + 3], y1 = tris[b + 4], z1 = tris[b + 5];
                double x2 = tris[b + 6], y2 = tris[b + 7], z2 = tris[b + 8];
                double[] e1 = [x1 - x0, y1 - y0, z1 - z0];
                double[] e2 = [x2 - x0, y2 - y0, z2 - z0];
                double a = 0.5 * InspGeo.VecLen(InspGeo.VecCross(e1, e2));
                if (!double.IsFinite(a) || a <= 0) continue;
                sx += a * (x0 + x1 + x2) / 3.0;
                sy += a * (y0 + y1 + y2) / 3.0;
                sz += a * (z0 + z1 + z2) / 3.0;
                areaSum += a;
            }
            if (areaSum > 0) return [sx / areaSum, sy / areaSum, sz / areaSum];
        }

        if (face.GetBox() is double[] fb && fb.Length >= 6)
            return [(fb[0] + fb[3]) * 0.5, (fb[1] + fb[4]) * 0.5, (fb[2] + fb[5]) * 0.5];
        return [0.0, 0.0, 0.0];
    }

    static void ComputeProjectedAreaM2(
        List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)> allFaces,
        double[] dOpen,
        out double silhouetteAreaM2,
        out double bboxProjectedAreaM2)
    {
        InspGeo.BuildOrthonormalBasis(dOpen, out double[] uAxis, out double[] vAxis);

        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        double halfNormalIntegral = 0.0;
        var uvTris = new List<(double u0, double v0, double u1, double v1, double u2, double v2)>();

        foreach (var f in allFaces)
        {
            if (f.Tris is not { Length: >= 9 } tris) continue;
            int triCount = tris.Length / 9;
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 9;
                double[] p0 = [tris[b], tris[b + 1], tris[b + 2]];
                double[] p1 = [tris[b + 3], tris[b + 4], tris[b + 5]];
                double[] p2 = [tris[b + 6], tris[b + 7], tris[b + 8]];

                double[] e1 = [p1[0] - p0[0], p1[1] - p0[1], p1[2] - p0[2]];
                double[] e2 = [p2[0] - p0[0], p2[1] - p0[1], p2[2] - p0[2]];
                double[] cross = InspGeo.VecCross(e1, e2);
                halfNormalIntegral += 0.25 * Math.Abs(InspGeo.VecDot(cross, dOpen)); // 0.5 * triArea = 0.25 * |cross.d|

                double u0 = InspGeo.VecDot(p0, uAxis), v0 = InspGeo.VecDot(p0, vAxis);
                double u1 = InspGeo.VecDot(p1, uAxis), v1 = InspGeo.VecDot(p1, vAxis);
                double u2 = InspGeo.VecDot(p2, uAxis), v2 = InspGeo.VecDot(p2, vAxis);

                uMin = Math.Min(uMin, Math.Min(u0, Math.Min(u1, u2)));
                uMax = Math.Max(uMax, Math.Max(u0, Math.Max(u1, u2)));
                vMin = Math.Min(vMin, Math.Min(v0, Math.Min(v1, v2)));
                vMax = Math.Max(vMax, Math.Max(v0, Math.Max(v1, v2)));
                uvTris.Add((u0, v0, u1, v1, u2, v2));
            }
        }

        if (uvTris.Count == 0 || !double.IsFinite(uMin))
        {
            silhouetteAreaM2 = Math.Max(1e-6, halfNormalIntegral);
            bboxProjectedAreaM2 = silhouetteAreaM2;
            return;
        }

        double du = Math.Max(1e-6, uMax - uMin);
        double dv = Math.Max(1e-6, vMax - vMin);
        bboxProjectedAreaM2 = du * dv;

        // 2D rasterized non-overlapping silhouette in UV plane (96 x 96 grid)
        const int grid = 96;
        var filled = new bool[grid * grid];
        double invCellU = grid / du;
        double invCellV = grid / dv;

        static double EdgeFn(double ax, double ay, double bx, double by, double px, double py)
            => (px - ax) * (by - ay) - (py - ay) * (bx - ax);

        foreach (var tri in uvTris)
        {
            double triArea2 = Math.Abs(EdgeFn(tri.u0, tri.v0, tri.u1, tri.v1, tri.u2, tri.v2));
            if (triArea2 <= 1e-16) continue;

            int ix0 = Math.Clamp((int)Math.Floor((Math.Min(tri.u0, Math.Min(tri.u1, tri.u2)) - uMin) * invCellU), 0, grid - 1);
            int ix1 = Math.Clamp((int)Math.Floor((Math.Max(tri.u0, Math.Max(tri.u1, tri.u2)) - uMin) * invCellU), 0, grid - 1);
            int iy0 = Math.Clamp((int)Math.Floor((Math.Min(tri.v0, Math.Min(tri.v1, tri.v2)) - vMin) * invCellV), 0, grid - 1);
            int iy1 = Math.Clamp((int)Math.Floor((Math.Max(tri.v0, Math.Max(tri.v1, tri.v2)) - vMin) * invCellV), 0, grid - 1);

            for (int iy = iy0; iy <= iy1; iy++)
            {
                double py = vMin + (iy + 0.5) / invCellV;
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    if (filled[iy * grid + ix]) continue;
                    double px = uMin + (ix + 0.5) / invCellU;

                    double w0 = EdgeFn(tri.u1, tri.v1, tri.u2, tri.v2, px, py);
                    double w1 = EdgeFn(tri.u2, tri.v2, tri.u0, tri.v0, px, py);
                    double w2 = EdgeFn(tri.u0, tri.v0, tri.u1, tri.v1, px, py);
                    if ((w0 >= -1e-14 && w1 >= -1e-14 && w2 >= -1e-14)
                     || (w0 <= 1e-14 && w1 <= 1e-14 && w2 <= 1e-14))
                    {
                        filled[iy * grid + ix] = true;
                    }
                }
            }
        }

        int hitCells = 0;
        for (int i = 0; i < filled.Length; i++)
            if (filled[i]) hitCells++;

        double rasterAreaM2 = bboxProjectedAreaM2 * ((double)hitCells / (grid * grid));
        silhouetteAreaM2 = rasterAreaM2 > 1e-10 ? rasterAreaM2 : Math.Max(1e-6, halfNormalIntegral);
    }

    PlasticsRayThicknessMetrics MeasurePlasticsWallThickness(
        IModelDoc2 doc,
        string docId,
        IBody2[] bodies,
        List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)> allFaces,
        double totalVolM3,
        double totalAreaM2,
        double[] spanM,
        double? wallThicknessOverrideMm)
    {
        if (wallThicknessOverrideMm.HasValue)
        {
            double ov = wallThicknessOverrideMm.Value;
            return new PlasticsRayThicknessMetrics(0, 0, ov, ov, ov, ov, ov, ov, 1.0, "user_override");
        }

        const int targetTotalRays = 360;
        var samples = new List<(double[] PointM, double[] InwardDir, double WeightAreaMm2)>();
        foreach (var f in allFaces.OrderByDescending(x => x.AreaM2))
        {
            double frac = f.AreaM2 / Math.Max(totalAreaM2, 1e-12);
            if (allFaces.Count > 60 && frac < 0.001 && samples.Count >= 120) continue;
            int countForFace = Math.Clamp((int)Math.Ceiling(frac * targetTotalRays), 3, 24);
            double faceAreaMm2 = f.AreaM2 * 1e6;
            foreach (var (ptM, weightMm2) in InspGeo.SampleFacePointsWithAreaWeights(f.Face, faceAreaMm2, countForFace))
            {
                if (InspGeo.TryEvaluateFaceOutwardNormal(f.Face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                {
                    samples.Add((ptM, [-nOut[0], -nOut[1], -nOut[2]], weightMm2));
                }
            }
            if (samples.Count >= 480) break;
        }

        var rayHits = new List<(double ThicknessMm, double WeightAreaMm2)>();
        if (samples.Count > 0)
        {
            const double inwardOffsetM = 1e-6;
            var basePoints = new double[samples.Count * 3];
            var vectors = new double[samples.Count * 3];
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                basePoints[i * 3] = s.PointM[0] + inwardOffsetM * s.InwardDir[0];
                basePoints[i * 3 + 1] = s.PointM[1] + inwardOffsetM * s.InwardDir[1];
                basePoints[i * 3 + 2] = s.PointM[2] + inwardOffsetM * s.InwardDir[2];
                vectors[i * 3] = s.InwardDir[0];
                vectors[i * 3 + 1] = s.InwardDir[1];
                vectors[i * 3 + 2] = s.InwardDir[2];
            }

            using (ActivateScope(doc, docId))
            {
                int options = (int)swRayPtsOpts_e.swRayPtsOptsNORMALS | (int)swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT;
                int hitCount = PlasticsInvokeRayIntersections(doc, bodies, basePoints, vectors, options);
                double?[] minRayMm = new double?[samples.Count];
                if (hitCount > 0 && doc.GetRayIntersectionsPoints() is double[] rawHits && rawHits.Length >= hitCount * 6)
                {
                    int stride = rawHits.Length % hitCount == 0 ? rawHits.Length / hitCount : 9;
                    for (int h = 0; h < hitCount; h++)
                    {
                        int baseIdx = h * stride;
                        if (baseIdx + 5 >= rawHits.Length) break;
                        int rIdx = (int)Math.Round(rawHits[baseIdx + 1]);
                        if ((uint)rIdx >= (uint)samples.Count) continue;

                        var s = samples[rIdx];
                        double projM = (rawHits[baseIdx + 3] - s.PointM[0]) * s.InwardDir[0]
                                     + (rawHits[baseIdx + 4] - s.PointM[1]) * s.InwardDir[1]
                                     + (rawHits[baseIdx + 5] - s.PointM[2]) * s.InwardDir[2];
                        if (projM <= 2e-6) continue;
                        double tMm = projM * 1000.0;
                        if (!minRayMm[rIdx].HasValue || tMm < minRayMm[rIdx]!.Value)
                            minRayMm[rIdx] = tMm;
                    }
                }

                for (int i = 0; i < samples.Count; i++)
                {
                    if (minRayMm[i] is double tMm && double.IsFinite(tMm))
                        rayHits.Add((tMm, Math.Max(samples[i].WeightAreaMm2, 1e-6)));
                }
            }
        }

        if (rayHits.Count > 0)
        {
            rayHits.Sort((a, b) => a.ThicknessMm.CompareTo(b.ThicknessMm));
            double minMeasured = rayHits[0].ThicknessMm;
            double maxMeasured = rayHits[^1].ThicknessMm;
            double wSum = rayHits.Sum(x => x.WeightAreaMm2);
            double wMean = rayHits.Sum(x => x.ThicknessMm * x.WeightAreaMm2) / Math.Max(wSum, 1e-9);

            // Area-weighted quantiles suppress side-edge chord outliers on thin-walled parts
            double nominal = WeightedQuantile(rayHits, wSum, 0.50);
            double effThin = WeightedQuantile(rayHits, wSum, 0.10);
            double effThick = WeightedQuantile(rayHits, wSum, 0.85);
            // If side-edge chords exceed 3.5 * median, cap effectiveThick from in-wall quantile (0.75)
            if (effThick > nominal * 3.5)
                effThick = Math.Min(effThick, WeightedQuantile(rayHits, wSum, 0.75));
            effThick = Math.Max(effThick, nominal);
            effThin = Math.Min(effThin, nominal);

            return new PlasticsRayThicknessMetrics(
                samples.Count,
                rayHits.Count,
                minMeasured,
                maxMeasured,
                wMean,
                nominal,
                effThick,
                effThin,
                effThick / Math.Max(effThin, 1e-4),
                "brep_ray_intersections");
        }

        double estMm = Math.Clamp(2.0 * totalVolM3 / Math.Max(totalAreaM2, 1e-10) * 1000.0, 0.3, spanM.Min() * 1000.0);
        return new PlasticsRayThicknessMetrics(samples.Count, 0, estMm, estMm, estMm, estMm, estMm, estMm, 1.0, "volume_surface_fallback");
    }

    static double WeightedQuantile(List<(double ThicknessMm, double WeightAreaMm2)> sortedHits, double totalWeight, double q)
    {
        double target = q * totalWeight;
        double cum = 0.0;
        for (int i = 0; i < sortedHits.Count; i++)
        {
            cum += sortedHits[i].WeightAreaMm2;
            if (cum >= target)
                return sortedHits[i].ThicknessMm;
        }
        return sortedHits[^1].ThicknessMm;
    }

    static int PlasticsInvokeRayIntersections(IModelDoc2 doc, IBody2[] bodies, double[] basePoints, double[] vectors, int options)
    {
        try
        {
            var wrappers = bodies.Select(b => new DispatchWrapper(b)).ToArray();
            return doc.Extension.RayIntersections(wrappers, basePoints, vectors, options, 0.0, 1e-6, true);
        }
        catch
        {
            object[] objBodies = bodies.Cast<object>().ToArray();
            return doc.Extension.RayIntersections(objBodies, basePoints, vectors, options, 0.0, 1e-6, true);
        }
    }

    static double EstimateMaxFlowLengthM(
        List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)> allFaces,
        double[] gateM,
        double nominalThicknessMm,
        double[] spanM)
    {
        // Collect sparse representative vertices from tessellation (up to ~160 nodes) to capture bent shells (L/U shapes)
        var nodes = new List<double[]> { gateM };
        double maxEuclid = 0.0;
        double minStepSq = Math.Pow(Math.Max(nominalThicknessMm * 1e-3 * 1.5, 0.002), 2);

        foreach (var f in allFaces)
        {
            double dc = InspGeo.VecDist(gateM, f.CentroidM);
            if (dc > maxEuclid) maxEuclid = dc;
            if (nodes.Count < 160 && nodes.All(n =>
            {
                double dx = n[0] - f.CentroidM[0], dy = n[1] - f.CentroidM[1], dz = n[2] - f.CentroidM[2];
                return dx * dx + dy * dy + dz * dz >= minStepSq;
            }))
            {
                nodes.Add(f.CentroidM);
            }

            if (f.Tris is { Length: >= 9 } tris)
            {
                int vCount = tris.Length / 3;
                int stride = Math.Max(1, vCount / 64);
                for (int v = 0; v < vCount; v += stride)
                {
                    int b = v * 3;
                    double[] pt = [tris[b], tris[b + 1], tris[b + 2]];
                    double d = InspGeo.VecDist(gateM, pt);
                    if (d > maxEuclid) maxEuclid = d;
                    if (nodes.Count < 160 && nodes.All(n =>
                    {
                        double dx = n[0] - pt[0], dy = n[1] - pt[1], dz = n[2] - pt[2];
                        return dx * dx + dy * dy + dz * dz >= minStepSq;
                    }))
                    {
                        nodes.Add(pt);
                    }
                }
            }
        }

        // K-nearest-neighbor geodesic bound along surface nodes
        int count = nodes.Count;
        if (count >= 4)
        {
            double maxNeighborRadius = Math.Max(0.025, 0.45 * Math.Sqrt(spanM[0] * spanM[0] + spanM[1] * spanM[1] + spanM[2] * spanM[2]));
            double[] dist = new double[count];
            bool[] visited = new bool[count];
            Array.Fill(dist, double.PositiveInfinity);
            dist[0] = 0.0;

            for (int iter = 0; iter < count; iter++)
            {
                int u = -1;
                double best = double.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (!visited[i] && dist[i] < best)
                    {
                        best = dist[i];
                        u = i;
                    }
                }
                if (u < 0 || !double.IsFinite(best)) break;
                visited[u] = true;

                // Connect to up to 8 closest nodes within maxNeighborRadius
                var neighbors = new List<(int idx, double d)>();
                for (int v = 0; v < count; v++)
                {
                    if (v == u || visited[v]) continue;
                    double d = InspGeo.VecDist(nodes[u], nodes[v]);
                    if (d <= maxNeighborRadius)
                        neighbors.Add((v, d));
                }
                neighbors.Sort((a, b) => a.d.CompareTo(b.d));
                int take = Math.Min(8, neighbors.Count);
                for (int k = 0; k < take; k++)
                {
                    int v = neighbors[k].idx;
                    double nd = best + neighbors[k].d;
                    if (nd < dist[v]) dist[v] = nd;
                }
            }

            double maxGeodesic = dist.Where(double.IsFinite).DefaultIfEmpty(maxEuclid).Max();
            // Guard against indirect zigzag inflation on simple convex plates
            if (maxGeodesic > maxEuclid * 1.05 && maxGeodesic <= maxEuclid * 2.5)
                return Math.Max(maxEuclid, maxGeodesic * 0.92);
        }

        return Math.Max(maxEuclid, 0.5 * nominalThicknessMm * 1e-3);
    }

    // ======================== Physics Solver (Cross-WLF + Hele-Shaw + Tait PVT + 1D Fourier) ========================

    static string[] ResolveRequestedStages(string action, string? stagesArg)
    {
        if (action is "fill" or "pack" or "cool" or "warp")
            return [action];

        if (string.IsNullOrWhiteSpace(stagesArg) || stagesArg.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            return ["fill", "pack", "cool", "warp"];

        var list = new List<string>();
        foreach (string raw in stagesArg.Split([',', ';', '+', '|', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string s = raw.Trim().ToLowerInvariant();
            if (s is "flow") s = "fill";
            else if (s is "packing") s = "pack";
            else if (s is "cooling") s = "cool";
            else if (s is "warpage") s = "warp";
            if (s is "fill" or "pack" or "cool" or "warp" && !list.Contains(s))
                list.Add(s);
        }
        return [.. list];
    }

    object RunCrossWlfHeleShawPhysicsSimulation(
        IModelDoc2 doc,
        string docId,
        string[] stages,
        PlasticsPolymerRecord polymer,
        bool materialMatchedExact,
        string[] candidateMatches,
        PlasticsAuxMaterialRecord moldMat,
        PlasticsAuxMaterialRecord coolantMat,
        PlasticsBrepGeometryMetrics geom,
        double? meltTempOverrideC,
        double? moldTempOverrideC,
        double? ejectTempOverrideC,
        double? coolantTempOverrideC,
        double? fillTimeOverrideSec,
        double? packTimeOverrideSec,
        double? packPressureOverrideMPa,
        double maxInjectionPressureMPa,
        double runnerLengthMm,
        double runnerDiameterMm,
        bool requireAddIn,
        string nativeUnavailableReason,
        object nativeProbeSummary)
    {
        double tMeltC = meltTempOverrideC ?? polymer.MeltTempC;
        double tMoldC = moldTempOverrideC ?? polymer.MoldTempC;
        double tEjectC = ejectTempOverrideC ?? polymer.EjectTempC;
        double tCoolantC = coolantTempOverrideC ?? 25.0;

        PlasticsNeed(tMeltC > tMoldC + 10.0, $"熔体温度 ({tMeltC:F1} °C) 必须显著高于模壁温度 ({tMoldC:F1} °C)。");
        PlasticsNeed(tEjectC > tMoldC + 1.0, $"顶出温度 ({tEjectC:F1} °C) 必须高于模壁温度 ({tMoldC:F1} °C)，否则无法完成有效冷却。");

        double tMeltK = tMeltC + 273.15;
        double tMoldK = tMoldC + 273.15;
        double tEjectK = tEjectC + 273.15;
        double tRefAmbK = 298.15;

        double hNomM = Math.Max(1e-4, geom.Thickness.NominalThicknessMm * 1e-3);
        double hThickM = Math.Max(hNomM, geom.Thickness.EffectiveThickSectionMm * 1e-3);
        double runnerLenM = runnerLengthMm * 1e-3;
        double runnerDiaM = runnerDiameterMm * 1e-3;
        double runnerVolM3 = runnerLenM > 0 ? Math.PI * 0.25 * runnerDiaM * runnerDiaM * runnerLenM : 0.0;
        double shotVolM3 = geom.VolumeM3 + runnerVolM3;

        // Polymer densities & thermal diffusivity in SI
        double rhoMeltKgM3 = polymer.Pvt != null
            ? EvaluateTaitDensityKgPerM3(polymer.Pvt, tMeltK, PlasticsAtmosphericPressurePa)
            : polymer.MeltDensityKgPerM3;
        double rhoSolidKgM3 = polymer.Pvt != null
            ? EvaluateTaitDensityKgPerM3(polymer.Pvt, tRefAmbK, PlasticsAtmosphericPressurePa)
            : polymer.SolidDensityKgPerM3;
        double rhoAvgKgM3 = 0.5 * (rhoMeltKgM3 + rhoSolidKgM3);
        double thermalDiffusivityM2PerS = polymer.ConductivityWPerMK / Math.Max(rhoAvgKgM3 * polymer.SpecificHeatJPerKgK, 100.0);

        double partMassKg = geom.VolumeM3 * rhoSolidKgM3;
        double runnerMassKg = runnerVolM3 * rhoSolidKgM3;
        double shotMassKg = partMassKg + runnerMassKg;

        // 1. Fill stage: auto fill time -> Rabinowitsch shear rate -> Cross-WLF viscosity -> Hele-Shaw slit drop
        double tFreezeScaleSec = Math.Pow(hNomM * 0.5, 2) / Math.Max(thermalDiffusivityM2PerS, 1e-9);
        double autoFillSec = Math.Clamp(
            0.09 * tFreezeScaleSec,
            0.25,
            Math.Clamp(0.45 * Math.Pow(shotVolM3 * 1e6, 0.36), 0.4, 8.0));
        double tFillSec = fillTimeOverrideSec ?? autoFillSec;

        double volFlowRateM3PerS = shotVolM3 / Math.Max(tFillSec, 1e-3);
        double nIdx = Math.Clamp(polymer.Viscosity.PowerLawN, 0.12, 0.95);
        double rabinowitschSlit = (2.0 * nIdx + 1.0) / (3.0 * nIdx);
        double apparentShearRate = (6.0 * volFlowRateM3PerS) / Math.Max(geom.EffectiveFlowWidthM * hNomM * hNomM, 1e-15);
        double wallShearRate = apparentShearRate * rabinowitschSlit;

        // Frozen skin thickness fraction (dimensionless Stefan/Graetz estimate)
        double thetaDim = Math.Clamp((polymer.GlassTempC - tMoldC) / Math.Max(tMeltC - tMoldC, 1.0), 0.15, 0.85);
        double frozenLayerFraction = Math.Clamp(0.55 * thetaDim * Math.Sqrt(thermalDiffusivityM2PerS * tFillSec) / Math.Max(hNomM * 0.5, 1e-5), 0.03, 0.42);
        double hEffM = hNomM * (1.0 - frozenLayerFraction);

        double effectiveApparentShear = (6.0 * volFlowRateM3PerS) / Math.Max(geom.EffectiveFlowWidthM * hEffM * hEffM, 1e-15);
        double effectiveWallShear = effectiveApparentShear * rabinowitschSlit;

        // Pressure-coupled Cross-WLF fixed-point loop (converges P_inj <-> D3 pressure dependence)
        double pEstPa = 2.0e7;
        double effViscPaS = 0.0;
        double wallShearStressPa = 0.0;
        double dpCavityPa = 0.0;
        double dpRunnerPa = 0.0;
        double dpGatePa = 0.0;
        double meltTempDropC = 0.0;
        double shearHeatingC = 0.0;

        for (int iter = 0; iter < 6; iter++)
        {
            double meanP = 0.5 * pEstPa;
            double v0 = EvaluateCrossWlfViscosityPaS(polymer.Viscosity, tMeltK, meanP, effectiveWallShear);
            double tauPreview = v0 * effectiveWallShear;

            // Conduction loss vs viscous dissipation heating (Brinkman balance)
            double gzInv = (thermalDiffusivityM2PerS * tFillSec) / Math.Max(Math.Pow(hEffM * 0.5, 2), 1e-10);
            meltTempDropC = (tMeltC - tMoldC) * Math.Clamp(0.28 * Math.Sqrt(gzInv), 0.01, 0.28);
            double brinkmanHeating = (tauPreview * effectiveWallShear * tFillSec) / Math.Max(rhoMeltKgM3 * polymer.SpecificHeatJPerKgK, 1000.0);
            shearHeatingC = Math.Clamp(0.35 * brinkmanHeating, 0.0, 22.0);
            double tFlowEffK = Math.Max(tEjectK + 15.0, tMeltK - meltTempDropC + shearHeatingC);

            effViscPaS = EvaluateCrossWlfViscosityPaS(polymer.Viscosity, tFlowEffK, meanP, effectiveWallShear);
            wallShearStressPa = effViscPaS * effectiveWallShear;
            dpCavityPa = (2.0 * wallShearStressPa * geom.FlowLengthM) / Math.Max(hEffM, 1e-5);

            if (runnerLenM > 0)
            {
                double rabinowitschPipe = (3.0 * nIdx + 1.0) / (4.0 * nIdx);
                double srRun = (32.0 * volFlowRateM3PerS / (Math.PI * Math.Pow(runnerDiaM, 3))) * rabinowitschPipe;
                double viscRun = EvaluateCrossWlfViscosityPaS(polymer.Viscosity, tMeltK, pEstPa * 0.85, srRun);
                dpRunnerPa = (4.0 * viscRun * srRun * runnerLenM) / Math.Max(runnerDiaM, 1e-4);
            }

            // Bagley entrance / gate loss estimate (~1.5 MPa + minor orifice term)
            dpGatePa = Math.Max(3.0e5, 0.05 * dpCavityPa);
            pEstPa = dpCavityPa + dpRunnerPa + dpGatePa;
        }

        double maxAllowedInjPa = maxInjectionPressureMPa * 1e6;
        double peakInjPa = pEstPa;
        bool isShortShot = peakInjPa > maxAllowedInjPa;
        double fillPressureRatio = peakInjPa / maxAllowedInjPa;

        // 2. Pack stage: Tait PVT shrinkage + gate seal time
        double autoPackSec = Math.Clamp(0.38 * tFreezeScaleSec * 2.2, 1.0, 25.0);
        double tPackSec = packTimeOverrideSec ?? autoPackSec;
        double pPackPa = packPressureOverrideMPa.HasValue
            ? packPressureOverrideMPa.Value * 1e6
            : Math.Min(0.80 * peakInjPa, 0.85 * maxAllowedInjPa);

        double cavityMeanPressureDuringFillPa = 0.48 * dpCavityPa;
        double effectiveClampingPressurePa = Math.Max(cavityMeanPressureDuringFillPa, 0.72 * pPackPa);
        double clampingForceN = effectiveClampingPressurePa * geom.ProjectedAreaM2;
        double clampingForceTonne = clampingForceN / 9806.65;

        double volShrinkagePct;
        double unpackedVolShrinkagePct;
        double meltSpecificVolM3Kg;
        double packedSpecificVolM3Kg;
        double finalSpecificVolM3Kg;
        if (polymer.Pvt != null)
        {
            // Effective cavity freeze temperature under holding pressure (~ average between T_melt and T_eject weighted to T_trans)
            double tEffectiveSealK = 0.30 * tMeltK + 0.70 * tEjectK;
            double pEffectivePackPa = pPackPa * 0.78;
            meltSpecificVolM3Kg = EvaluateTaitSpecificVolumeM3PerKg(polymer.Pvt, tMeltK, PlasticsAtmosphericPressurePa);
            packedSpecificVolM3Kg = EvaluateTaitSpecificVolumeM3PerKg(polymer.Pvt, tEffectiveSealK, pEffectivePackPa);
            finalSpecificVolM3Kg = EvaluateTaitSpecificVolumeM3PerKg(polymer.Pvt, tRefAmbK, PlasticsAtmosphericPressurePa);

            unpackedVolShrinkagePct = Math.Max(0.2, (meltSpecificVolM3Kg - finalSpecificVolM3Kg) / meltSpecificVolM3Kg * 100.0);
            volShrinkagePct = Math.Clamp((packedSpecificVolM3Kg - finalSpecificVolM3Kg) / packedSpecificVolM3Kg * 100.0, 0.15, unpackedVolShrinkagePct);
        }
        else
        {
            meltSpecificVolM3Kg = 1.0 / rhoMeltKgM3;
            finalSpecificVolM3Kg = 1.0 / rhoSolidKgM3;
            packedSpecificVolM3Kg = 0.5 * (meltSpecificVolM3Kg + finalSpecificVolM3Kg);
            unpackedVolShrinkagePct = Math.Max(0.5, (meltSpecificVolM3Kg - finalSpecificVolM3Kg) / meltSpecificVolM3Kg * 100.0);
            volShrinkagePct = unpackedVolShrinkagePct * 0.55;
        }

        double linearShrinkageIsoPct = (1.0 - Math.Pow(Math.Max(1e-4, 1.0 - volShrinkagePct / 100.0), 1.0 / 3.0)) * 100.0;
        double anisoRatio = polymer.FiberPercent > 0 ? 0.42 : 0.92;
        double linearShrinkageParallelPct = linearShrinkageIsoPct * anisoRatio;
        double linearShrinkageNormalPct = linearShrinkageIsoPct * (polymer.FiberPercent > 0 ? 1.55 : 1.08);
        double sinkMarkRiskIndex = geom.Thickness.ThicknessUniformityRatio;
        double estimatedSinkDepthMm = geom.Thickness.EffectiveThickSectionMm * (volShrinkagePct / 100.0) * Math.Max(0.0, sinkMarkRiskIndex - 1.05) * 0.35;

        // 3. Cool stage: 1D Transient Fourier conduction equation
        double moldThermalResistanceFactor = 1.0 + 0.08 * (polymer.ConductivityWPerMK / Math.Max(moldMat.ConductivityWPerMK, 1.0)) * 100.0;
        double logRatio = Math.Log(Math.Max(1.0001, (4.0 / Math.PI) * ((tMeltC - tMoldC) / Math.Max(tEjectC - tMoldC, 0.5))));
        double nominalCoolingTimeSec = (hNomM * hNomM / (Math.PI * Math.PI * thermalDiffusivityM2PerS)) * logRatio * moldThermalResistanceFactor;
        double thickSectionCoolingTimeSec = (hThickM * hThickM / (Math.PI * Math.PI * thermalDiffusivityM2PerS)) * logRatio * moldThermalResistanceFactor;
        double partCoolingTimeSec = Math.Max(nominalCoolingTimeSec, thickSectionCoolingTimeSec);
        double moldOpenCloseSec = 4.5;
        double estimatedCycleTimeSec = tFillSec + tPackSec + partCoolingTimeSec + moldOpenCloseSec;

        double heatRemovalPerShotJ = shotMassKg * polymer.SpecificHeatJPerKgK * (tMeltC - tEjectC);
        double avgCoolingHeatLoadW = heatRemovalPerShotJ / Math.Max(estimatedCycleTimeSec, 0.5);
        double requiredCoolantFlowKgPerS = avgCoolingHeatLoadW / Math.Max(coolantMat.SpecificHeatJPerKgK * 2.0, 100.0); // dT_coolant = 2 K
        double requiredCoolantFlowLPerMin = (requiredCoolantFlowKgPerS / Math.Max(coolantMat.DensityKgPerM3, 500.0)) * 60000.0;

        // 4. Warp stage: differential shrinkage + thermal asymmetry + fiber anisotropy
        double freeShrinkageDispM = (linearShrinkageIsoPct / 100.0) * geom.FlowLengthM;
        double moldTempDiffK = Math.Max(2.0, 0.15 * Math.Abs(tMoldC - tCoolantC));
        double thermalBendingStrain = polymer.CteParallelPerK * moldTempDiffK;
        double thicknessDiffStrain = ((linearShrinkageNormalPct - linearShrinkageParallelPct) / 100.0)
                                   + 0.25 * (linearShrinkageIsoPct / 100.0) * Math.Clamp(geom.Thickness.ThicknessUniformityRatio - 1.0, 0.0, 1.5);
        double totalCurvatureStrain = thermalBendingStrain + thicknessDiffStrain;
        // Out-of-plane bending deflection ~ k_geom * (strain / h) * L^2 / 8, damped by structural rigidity (aspect & modulus)
        double slendernessFactor = Math.Clamp(geom.FlowLengthM / Math.Max(hNomM, 1e-4), 1.0, 220.0);
        double structuralStiffnessFactor = Math.Clamp(2.2e9 / Math.Max(polymer.YoungModulusParallelPa, 5.0e7), 0.25, 2.5);
        double warpageOutOfPlaneM = (totalCurvatureStrain / (8.0 * hNomM)) * geom.FlowLengthM * geom.FlowLengthM * 0.22 * Math.Sqrt(structuralStiffnessFactor);
        warpageOutOfPlaneM = Math.Min(warpageOutOfPlaneM, geom.BboxSpanM.Max() * 0.15);
        double totalWarpageDispM = Math.Sqrt(warpageOutOfPlaneM * warpageOutOfPlaneM + Math.Pow(freeShrinkageDispM * 0.35, 2));

        // 5. Flow defects & diagnostics (aligned with Standard/STRING.STD engineering limits)
        string shearStressStatus = wallShearStressPa > polymer.MaxShearStressPa
            ? "exceeded"
            : (wallShearStressPa > 0.75 * polymer.MaxShearStressPa ? "warning" : "ok");
        string shearRateStatus = effectiveWallShear > polymer.MaxShearRatePerS
            ? "exceeded"
            : (effectiveWallShear > 0.75 * polymer.MaxShearRatePerS ? "warning" : "ok");

        string weldLineRisk = geom.EstimatedThroughObstructionCount >= 2 || (geom.EstimatedThroughObstructionCount >= 1 && geom.Thickness.ThicknessUniformityRatio > 1.8)
            ? "high"
            : (geom.EstimatedThroughObstructionCount == 1 || geom.Thickness.ThicknessUniformityRatio > 1.6 ? "medium" : "low");

        string airTrapRisk = (geom.FlowLengthToThicknessRatio > 140 || isShortShot || geom.InternalLoopCount >= 4)
            ? "high"
            : (geom.FlowLengthToThicknessRatio > 90 || geom.Thickness.ThicknessUniformityRatio > 1.75 ? "medium" : "low");

        bool includeFill = stages.Contains("fill");
        bool includePack = stages.Contains("pack");
        bool includeCool = stages.Contains("cool");
        bool includeWarp = stages.Contains("warp");

        var warnings = new List<string>();
        if (isShortShot)
            warnings.Add($"峰值注射压力 {peakInjPa * 1e-6:F2} MPa 超过机台上限 {maxInjectionPressureMPa:F1} MPa，存在短射（Short Shot）风险。");
        else if (fillPressureRatio > 0.90)
            warnings.Add($"峰值注射压力达上限的 {fillPressureRatio * 100:F1}%（>90%），建议提高熔温或增厚壁厚/多点浇口。");
        else if (fillPressureRatio > 0.66)
            warnings.Add($"峰值注射压力占机台能力 {fillPressureRatio * 100:F1}%（>66%）。");

        if (shearStressStatus != "ok")
            warnings.Add($"壁面剪切应力 {wallShearStressPa * 1e-3:F1} kPa 接近或超过材料上限 {polymer.MaxShearStressPa * 1e-3:F1} kPa，存在表面熔体破裂/喷射纹风险。");
        if (shearRateStatus != "ok")
            warnings.Add($"壁面剪切速率 {effectiveWallShear:F0} 1/s 接近或超过材料上限 {polymer.MaxShearRatePerS:F0} 1/s，可能引起降解。");
        if (geom.Thickness.ThicknessUniformityRatio > 2.0)
            warnings.Add($"壁厚不均匀度 {geom.Thickness.ThicknessUniformityRatio:F2}x（{geom.Thickness.EffectiveThinSectionMm:F2}..{geom.Thickness.EffectiveThickSectionMm:F2} mm），易产生迟滞与缩痕/翘曲。");
        if (!materialMatchedExact)
            warnings.Add($"材料名称按关键字匹配为 '{polymer.Id}'（候选：{string.Join(" / ", candidateMatches)}）。");

        return new
        {
            engine = "cross_wlf_heleshaw_native",
            resultKind = "engineering_estimate",
            unitSystem = "SI_with_engineering_aliases",
            document = new
            {
                id = docId,
                title = doc.GetTitle()
            },
            stagesRequested = stages,
            nativeAddInProbe = new
            {
                requireAddIn,
                available = false,
                reason = nativeUnavailableReason,
                details = nativeProbeSummary
            },
            material = new
            {
                id = polymer.Id,
                family = polymer.FamilyName,
                company = polymer.Company,
                grade = polymer.GradeName,
                source = polymer.Source,
                matchedExact = materialMatchedExact,
                moldMaterial = moldMat.Name,
                coolantMaterial = coolantMat.Name,
                processTemperaturesC = new
                {
                    meltTempC = InspGeo.CleanDouble(tMeltC),
                    moldTempC = InspGeo.CleanDouble(tMoldC),
                    ejectTempC = InspGeo.CleanDouble(tEjectC),
                    coolantTempC = InspGeo.CleanDouble(tCoolantC)
                },
                propertiesSI = new
                {
                    meltTempK = InspGeo.CleanDouble(tMeltK),
                    moldTempK = InspGeo.CleanDouble(tMoldK),
                    ejectTempK = InspGeo.CleanDouble(tEjectK),
                    specificHeatJPerKgK = InspGeo.CleanDouble(polymer.SpecificHeatJPerKgK),
                    conductivityWPerMK = InspGeo.CleanDouble(polymer.ConductivityWPerMK),
                    thermalDiffusivityM2PerS,
                    solidDensityKgPerM3 = InspGeo.CleanDouble(rhoSolidKgM3),
                    meltDensityKgPerM3 = InspGeo.CleanDouble(rhoMeltKgM3),
                    youngModulusParallelPa = polymer.YoungModulusParallelPa,
                    poissonRatio12 = polymer.PoissonRatio12,
                    cteParallelPerK = polymer.CteParallelPerK,
                    fiberPercent = polymer.FiberPercent,
                    crossWlf = polymer.Viscosity
                }
            },
            geometry = new
            {
                bodyCount = geom.BodyCount,
                bodyNames = geom.BodyNames,
                volumeM3 = geom.VolumeM3,
                volumeCm3 = InspGeo.CleanDouble(geom.VolumeM3 * 1e6),
                surfaceAreaM2 = geom.SurfaceAreaM2,
                surfaceAreaMm2 = InspGeo.CleanDouble(geom.SurfaceAreaM2 * 1e6),
                projectedAreaM2 = geom.ProjectedAreaM2,
                projectedAreaCm2 = InspGeo.CleanDouble(geom.ProjectedAreaM2 * 1e4),
                bboxProjectedAreaM2 = geom.BboxProjectedAreaM2,
                moldOpeningDirection = geom.MoldOpeningDirectionUnit.Select(InspGeo.CleanDouble).ToArray(),
                bboxSpanMm = geom.BboxSpanM.Select(v => InspGeo.CleanDouble(v * 1000.0)).ToArray(),
                gateLocationM = geom.GateLocationM,
                gateLocationMm = geom.GateLocationM.Select(v => InspGeo.CleanDouble(v * 1000.0)).ToArray(),
                gateAutoSelected = geom.GateAutoSelected,
                flowLengthM = geom.FlowLengthM,
                flowLengthMm = InspGeo.CleanDouble(geom.FlowLengthM * 1000.0),
                flowLengthToThicknessRatio = InspGeo.CleanDouble(geom.FlowLengthToThicknessRatio),
                partMassKg = partMassKg,
                partMassG = InspGeo.CleanDouble(partMassKg * 1000.0),
                shotMassKg = shotMassKg,
                shotMassG = InspGeo.CleanDouble(shotMassKg * 1000.0),
                wallThickness = new
                {
                    source = geom.Thickness.Source,
                    totalRays = geom.Thickness.TotalRays,
                    hitRays = geom.Thickness.HitRays,
                    nominalWallThicknessMm = InspGeo.CleanDouble(geom.Thickness.NominalThicknessMm),
                    nominalWallThicknessM = hNomM,
                    effectiveThinSectionMm = InspGeo.CleanDouble(geom.Thickness.EffectiveThinSectionMm),
                    effectiveThickSectionMm = InspGeo.CleanDouble(geom.Thickness.EffectiveThickSectionMm),
                    minMeasuredMm = geom.Thickness.MinMeasuredMm.HasValue ? (double?)InspGeo.CleanDouble(geom.Thickness.MinMeasuredMm.Value) : null,
                    maxMeasuredMm = geom.Thickness.MaxMeasuredMm.HasValue ? (double?)InspGeo.CleanDouble(geom.Thickness.MaxMeasuredMm.Value) : null,
                    areaWeightedMeanMm = geom.Thickness.AreaWeightedMeanMm.HasValue ? (double?)InspGeo.CleanDouble(geom.Thickness.AreaWeightedMeanMm.Value) : null,
                    uniformityRatio = InspGeo.CleanDouble(geom.Thickness.ThicknessUniformityRatio)
                }
            },
            fill = !includeFill ? null : new
            {
                fillTimeSec = InspGeo.CleanDouble(tFillSec),
                autoCalculatedFillTime = !fillTimeOverrideSec.HasValue,
                volumetricFlowRateM3PerS = volFlowRateM3PerS,
                volumetricFlowRateCcPerSec = InspGeo.CleanDouble(volFlowRateM3PerS * 1e6),
                effectiveViscosityPaS = InspGeo.CleanDouble(effViscPaS),
                wallShearRatePerS = InspGeo.CleanDouble(effectiveWallShear),
                maxShearRateLimitPerS = polymer.MaxShearRatePerS,
                shearRateStatus,
                wallShearStressPa = wallShearStressPa,
                wallShearStressMPa = InspGeo.CleanDouble(wallShearStressPa * 1e-6),
                maxShearStressLimitPa = polymer.MaxShearStressPa,
                shearStressStatus,
                frozenLayerFractionAtEndOfFill = InspGeo.CleanDouble(frozenLayerFraction),
                meltTemperatureChangeC = new
                {
                    coolingLossC = InspGeo.CleanDouble(-meltTempDropC),
                    viscousShearHeatingC = InspGeo.CleanDouble(shearHeatingC),
                    effectiveBulkTempC = InspGeo.CleanDouble(tMeltC - meltTempDropC + shearHeatingC)
                },
                cavityPressureDropPa = dpCavityPa,
                runnerPressureDropPa = dpRunnerPa,
                gatePressureDropPa = dpGatePa,
                peakInjectionPressurePa = peakInjPa,
                peakInjectionPressureMPa = InspGeo.CleanDouble(peakInjPa * 1e-6),
                machineMaxInjectionPressurePa = maxAllowedInjPa,
                machinePressureUtilizationPct = InspGeo.CleanDouble(fillPressureRatio * 100.0),
                shortShotRisk = isShortShot,
                clampingForceN = clampingForceN,
                clampingForceKN = InspGeo.CleanDouble(clampingForceN * 1e-3),
                clampingForceTonne = InspGeo.CleanDouble(clampingForceTonne),
                weldLineRisk = new
                {
                    level = weldLineRisk,
                    internalFaceLoopCount = geom.InternalLoopCount,
                    estimatedFlowSplittingObstructions = geom.EstimatedThroughObstructionCount
                },
                airTrapRisk = new
                {
                    level = airTrapRisk,
                    flowLengthToThicknessRatio = InspGeo.CleanDouble(geom.FlowLengthToThicknessRatio)
                }
            },
            pack = !includePack ? null : new
            {
                packTimeSec = InspGeo.CleanDouble(tPackSec),
                packPressurePa = pPackPa,
                packPressureMPa = InspGeo.CleanDouble(pPackPa * 1e-6),
                clampingForceDuringPackN = clampingForceN,
                clampingForceDuringPackTonne = InspGeo.CleanDouble(clampingForceTonne),
                pvtModel = polymer.Pvt?.ModelKind ?? "constant_density_fallback",
                meltSpecificVolumeM3PerKg = meltSpecificVolM3Kg,
                packedSpecificVolumeM3PerKg = packedSpecificVolM3Kg,
                finalSpecificVolumeM3PerKg = finalSpecificVolM3Kg,
                volumetricShrinkagePct = InspGeo.CleanDouble(volShrinkagePct),
                unpackedVolumetricShrinkagePct = InspGeo.CleanDouble(unpackedVolShrinkagePct),
                linearShrinkageIsotropicPct = InspGeo.CleanDouble(linearShrinkageIsoPct),
                linearShrinkageParallelPct = InspGeo.CleanDouble(linearShrinkageParallelPct),
                linearShrinkageNormalPct = InspGeo.CleanDouble(linearShrinkageNormalPct),
                sinkMarkRisk = sinkMarkRiskIndex > 1.6 ? "high" : (sinkMarkRiskIndex > 1.25 ? "medium" : "low"),
                estimatedMaxSinkDepthMm = InspGeo.CleanDouble(estimatedSinkDepthMm)
            },
            cool = !includeCool ? null : new
            {
                equation = "1D_Fourier_Transient_Conduction",
                nominalWallCoolingTimeSec = InspGeo.CleanDouble(nominalCoolingTimeSec),
                thickestSectionCoolingTimeSec = InspGeo.CleanDouble(thickSectionCoolingTimeSec),
                recommendedCoolingTimeSec = InspGeo.CleanDouble(partCoolingTimeSec),
                estimatedTotalCycleTimeSec = InspGeo.CleanDouble(estimatedCycleTimeSec),
                heatRemovalPerShotJ = heatRemovalPerShotJ,
                averageCoolingHeatLoadW = InspGeo.CleanDouble(avgCoolingHeatLoadW),
                requiredCoolantFlowKgPerS = requiredCoolantFlowKgPerS,
                requiredCoolantFlowLPerMin = InspGeo.CleanDouble(requiredCoolantFlowLPerMin)
            },
            warp = !includeWarp ? null : new
            {
                totalMaxDisplacementM = totalWarpageDispM,
                totalMaxDisplacementMm = InspGeo.CleanDouble(totalWarpageDispM * 1000.0),
                freeLinearShrinkageDisplacementM = freeShrinkageDispM,
                freeLinearShrinkageDisplacementMm = InspGeo.CleanDouble(freeShrinkageDispM * 1000.0),
                outOfPlaneBendingWarpageM = warpageOutOfPlaneM,
                outOfPlaneBendingWarpageMm = InspGeo.CleanDouble(warpageOutOfPlaneM * 1000.0),
                warpageToLengthRatioPct = InspGeo.CleanDouble(totalWarpageDispM / Math.Max(geom.FlowLengthM, 1e-6) * 100.0),
                governingDrivers = new
                {
                    differentialShrinkageStrain = InspGeo.CleanDouble(thicknessDiffStrain),
                    moldThermalAsymmetryStrain = InspGeo.CleanDouble(thermalBendingStrain),
                    assumedMoldTempGradientK = InspGeo.CleanDouble(moldTempDiffK),
                    slendernessRatio = InspGeo.CleanDouble(slendernessFactor),
                    fiberOrientationAnisotropy = polymer.FiberPercent > 0
                },
                riskLevel = (totalWarpageDispM * 1000.0 > Math.Max(0.5, geom.FlowLengthM * 1000.0 * 0.005))
                    ? "high"
                    : (totalWarpageDispM * 1000.0 > 0.25 ? "medium" : "low")
            },
            warnings
        };
    }
}
