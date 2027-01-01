using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    IModelDoc2 FeaturePart(string document)
    {
        var d = Document(document); Required<IPartDoc>(d, "实体零件");
        Need(d.SketchManager.ActiveSketch == null, "请先结束草图。");
        return d;
    }

    object LocalEntity(string document, string handle)
    {
        var entity = Resolve(handle);
        Need(owners.TryGetValue(handle, out var owner) && owner == document, "实体必须属于目标零件文档。");
        return entity;
    }

    IFeature SketchFeature(string document, string handle)
    {
        var feature = Required<IFeature>(LocalEntity(document, handle), "草图特征");
        Required<ISketch>(feature.GetSpecificFeature2(), "草图"); return feature;
    }

    void PatternSeeds(string document, string[] features)
    {
        Need(features.Length is > 0 and <= 100 && features.Distinct().Count() == features.Length, "阵列需要 1..100 个不重复的种子特征。");
        foreach (var id in features)
        {
            var f = Required<IFeature>(LocalEntity(document, id), "种子特征");
            Need(f.GetTypeName2() is not ("ProfileFeature" or "3DProfileFeature" or "RefPlane" or "RefAxis"), "种子必须是实体建模特征，不能是草图或基准。");
        }
    }

    object FinishedFeature(string document, object? created, string action, string? name, object? parameters = null)
    {
        var f = Required<IFeature>(created, action);
        string? renameWarning = TryRenameFeature(f, name);
        Document(document).ClearSelection2(true);
        return new { feature = Pack(f, document), name = f.Name, renameWarning, type = f.GetTypeName2(), parameters, validation = Validate(document) };
    }

    public object LinearPattern(string document, string[] features, string direction, int count, double spacingMm,
        bool reverse, string? direction2, int count2, double spacing2Mm, bool reverse2, bool geometryPattern, string? name)
    {
        var d = FeaturePart(document); PatternSeeds(document, features); LocalEntity(document, direction);
        Need(count is >= 2 and <= 1000 && count2 is >= 1 and <= 1000 && (long)count * count2 <= 10000, "阵列数量包含种子：count=2..1000，count2=1..1000，总数不超过 10000。");
        double spacing = Positive(spacingMm);
        Need((direction2 != null) == (count2 > 1), "二维阵列必须同时指定 direction2 和 count2>1。");
        double spacing2 = direction2 != null ? Positive(spacing2Mm) : 0;
        if (direction2 != null) LocalEntity(document, direction2);
        Exception? primaryError = null;
        try
        {
            Select(document, features, 4, false); Select(document, [direction], 1, true);
            if (direction2 != null) Select(document, [direction2], 2, true);
            var data = Required<ILinearPatternFeatureData>(d.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmLPattern), "线性阵列定义");
            data.D1EndCondition = 0; data.D1TotalInstances = count; data.D1Spacing = spacing; data.D1ReverseDirection = reverse;
            data.D2EndCondition = 0; data.D2TotalInstances = count2; data.D2Spacing = spacing2; data.D2ReverseDirection = reverse2;
            data.D2PatternSeedOnly = false; data.GeometryPattern = geometryPattern; data.VarySketch = false;
            return FinishedFeature(document, d.FeatureManager.CreateFeature(data), "线性阵列", name,
                new { count, spacingMm, reverse, count2, spacing2Mm, reverse2, geometryPattern });
        }
        catch (Exception ex) { primaryError = ex; throw; }
        finally { RunCleanup(primaryError, () => d.ClearSelection2(true), "线性阵列后清除选择失败"); }
    }

    public object CircularPattern(string document, string[] features, string axis, int count, double angleDeg,
        bool equalSpacing, bool reverse, bool geometryPattern, string? name)
    {
        var d = FeaturePart(document); PatternSeeds(document, features); LocalEntity(document, axis);
        Need(count is >= 2 and <= 1000, "count=2..1000，包含种子。");
        Need(double.IsFinite(angleDeg) && angleDeg > 0 && angleDeg <= 360, "angleDeg 范围 (0,360]。");
        Need(equalSpacing || angleDeg * (count - 1) < 360, "逐项角度模式不能重叠整圈种子。");
        Exception? primaryError = null;
        try
        {
            Select(document, features, 4, false); Select(document, [axis], 1, true);
            var data = Required<ICircularPatternFeatureData>(d.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmCirPattern), "圆周阵列定义");
            data.TotalInstances = count; data.Spacing = angleDeg * Math.PI / 180; data.EqualSpacing = equalSpacing;
            data.ReverseDirection = reverse; data.Direction2 = false; data.GeometryPattern = geometryPattern; data.VarySketch = false;
            return FinishedFeature(document, d.FeatureManager.CreateFeature(data), "圆周阵列", name,
                new { count, angleDeg, equalSpacing, reverse, geometryPattern });
        }
        catch (Exception ex) { primaryError = ex; throw; }
        finally { RunCleanup(primaryError, () => d.ClearSelection2(true), "圆周阵列后清除选择失败"); }
    }

    public object ReferencePlane(string document, string reference, double offsetMm, bool reverse, string? name)
    {
        var d = FeaturePart(document); var entity = LocalEntity(document, reference); double offset = Positive(offsetMm);
        Need(entity is IFace2 face && ((ISurface)face.GetSurface()).IsPlane() ||
            entity is IFeature f && f.GetTypeName2() == "RefPlane", "reference 需要平面面或基准面特征。");
        Exception? primaryError = null;
        try
        {
            Select(document, [reference], 0, false);
            int constraint = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Distance;
            if (reverse) constraint |= (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_OptionFlip;
            return FinishedFeature(document, d.FeatureManager.InsertRefPlane(constraint, offset, 0, 0, 0, 0), "偏置基准面", name,
                new { offsetMm, reverse });
        }
        catch (Exception ex) { primaryError = ex; throw; }
        finally { RunCleanup(primaryError, () => d.ClearSelection2(true), "创建基准面后清除选择失败"); }
    }

    public object Sweep(string document, string path, string? profile, double? diameterMm, bool cut, bool merge,
        string[]? guides, string? name, string mode = "native", double twistAngleDeg = 0)
    {
        var d = FeaturePart(document); SketchFeature(document, path);
        Need((profile != null) != diameterMm.HasValue, "profile 与 diameterMm 必须且只能提供一个。");
        if (profile != null) { SketchFeature(document, profile); Need(profile != path, "轮廓与路径必须是不同草图。"); }
        double diameter = diameterMm.HasValue ? Positive(diameterMm.Value) : 0;
        guides ??= []; Need(guides.Length <= 20 && guides.Distinct().Count() == guides.Length, "导引草图最多 20 条，不能重复。");
        foreach (var guide in guides) { SketchFeature(document, guide); Need(guide != profile && guide != path, "导引草图不能复用轮廓或路径。"); }
        Need(profile != null || guides.Length == 0, "圆形截面模式不接受导引草图。");
        Need(double.IsFinite(twistAngleDeg)&&Math.Abs(twistAngleDeg)<=360,"twistAngleDeg 范围 [-360,360]。");
        Need(mode is "native" or "analytic" or "polynomial", "扫描 mode=native/analytic/polynomial。");
        if(mode=="polynomial")
        {
            Need(profile!=null&&!cut&&merge&&guides.Length==0,"多项式扭转要求矩形 profile、cut=false、merge=true，不接受外部导引。");
            return PolynomialTwist(document,profile!,path,twistAngleDeg,name);
        }
        if (mode == "analytic")
        {
            Need(profile != null && !cut && merge && twistAngleDeg==0, "解析扫描要求显式圆截面、cut=false、merge=true、twistAngleDeg=0。");
            return AnalyticGuided(document, [profile!], guides, path, false, name);
        }
        Exception? primaryError = null;
        try
        {
            d.ClearSelection2(true);
            if (profile != null) Select(document, [profile], 1, true);
            Select(document, [path], 4, true);
            if (guides.Length > 0) Select(document, guides, 2, true);
            var data = Required<ISweepFeatureData>(d.FeatureManager.CreateDefinition((int)(cut ? swFeatureNameID_e.swFmSweepCut : swFeatureNameID_e.swFmSweep)), "扫描定义");
            data.CircularProfile = diameterMm.HasValue;
            if (diameterMm.HasValue) data.CircularProfileDiameter = diameter;
            Need(twistAngleDeg==0||(profile!=null&&guides.Length==0),"原生恒定扭转要求显式截面且没有导引曲线。");
            data.Direction = 0; data.TwistControlType = (short)(twistAngleDeg==0?0:8); data.ThinFeature = false;
            // 保留圆柱/圆环等分段解析面，避免合并光滑面后转成近似样条。
            data.AdvancedSmoothing = false; data.MaintainTangency = false; data.MergeSmoothFaces = false;
            data.AlignWithEndFaces = false; data.PathAlignmentType = 0; data.Merge = merge;
            data.FeatureScope = false; data.AutoSelect = true;
            if(twistAngleDeg!=0){data.SetTwistAngle(Math.Abs(twistAngleDeg)*Math.PI/180);data.D1ReverseTwistDir=twistAngleDeg<0;}
            var feature = Required<IFeature>(d.FeatureManager.CreateFeature(data), "扫描；有导引时请以 Pierce 关系驱动截面，检查独立尺寸是否锁死变形");
            var actual = Required<ISweepFeatureData>(feature.GetDefinition(), "扫描定义读回");
            Need(actual.AccessSelections(d, null), "扫描已创建，但无法读取其引用；请检查特征树。");
            int guideCount;
            try { guideCount = actual.GetGuideCurvesCount();
                Need(twistAngleDeg==0||(actual.TwistControlType==8&&
                    Math.Abs(actual.GetTwistAngle()-Math.Abs(twistAngleDeg)*Math.PI/180)<1e-10&&actual.D1ReverseTwistDir==(twistAngleDeg<0)),"扫描实际扭转定义与请求不符。"); }
            finally { actual.ReleaseSelectionAccess(); }
            Need(guideCount == guides.Length, "扫描已创建，但实际导引数量不符；请检查特征树。");
            return FinishedFeature(document, feature, "扫描", name,
                new { cut, merge, diameterMm, guideCount, twistAngleDeg, definitionVerified = true });
        }
        catch (Exception ex) { primaryError = ex; throw; }
        finally { RunCleanup(primaryError, () => d.ClearSelection2(true), "扫描操作后清除选择失败"); }
    }

    public object Loft(string document, string[] profiles, string[]? guides, bool cut, bool merge, bool closed, string mode, int guideInfluence, string? name)
    {
        var d = FeaturePart(document);
        Need(profiles.Length is >= 2 and <= 100 && profiles.Distinct().Count() == profiles.Length, "放样需要 2..100 个不重复的有序轮廓草图。");
        Need(!closed || profiles.Length >= 3, "闭合放样（closed=true）至少需要 3 个不重复的轮廓草图。");
        foreach (var p in profiles) SketchFeature(document, p);
        guides ??= []; Need(guides.Length <= 20 && guides.Distinct().Count() == guides.Length, "导引草图最多 20 条，不能重复。");
        foreach (var g in guides) { SketchFeature(document, g); Need(!profiles.Contains(g), "导引草图不能复用截面。"); }
        Need(mode is "smooth" or "sectionwise" or "analytic", "mode 只能为 smooth、sectionwise 或 analytic。");
        Need(guideInfluence is >= 0 and <= 3, "guideInfluence=0 下一导引、1 下一尖角、2 下一边、3 全局。");
        Need(guideInfluence == 0 || (guides.Length > 0 && !cut), "非默认 guideInfluence 仅适用于带导引的凸台放样。");
        Need(mode != "sectionwise" || (!closed && guides.Length == 0 && merge), "sectionwise 逐段放样要求 merge=true、closed=false，且无导引草图。");
        if (mode == "analytic")
        {
            Need(!cut && merge && guideInfluence == 0, "解析放样要求 cut=false、merge=true、guideInfluence=0；它不使用插值影响范围。");
            return AnalyticGuided(document, profiles, guides, null, closed, name);
        }
        Exception? primaryError = null;
        try
        {
            // 逐段模式明确改变截面间插值规则；保留每个截面的参数依赖，不跳过中间草图。
            var groups = mode == "sectionwise"
                ? Enumerable.Range(0, profiles.Length - 1).Select(i => new[] { profiles[i], profiles[i + 1] }).ToArray()
                : new[] { profiles };
            var features = new List<object>(); IFeature? last = null;
            var renameWarnings = new List<string>();
            for (int i = 0; i < groups.Length; i++)
            {
                Select(document, groups[i], 1, false);
                if (guides.Length > 0) Select(document, guides, 2, true);
                object? created = cut
                    ? d.FeatureManager.InsertCutBlend(closed, false, false, 1, 0, 0, false, 0, 0, 0, false, true)
                    : d.FeatureManager.InsertProtrusionBlend2(closed, false, false, 1, 0, 0, 1, 1, false, false, false, 0, 0, 0, merge, false, true, guideInfluence);
                last = Required<IFeature>(created, $"放样第 {i + 1} 段；前序段若已创建，请检查特征树");
                var actual = Required<ILoftFeatureData>(last.GetDefinition(), "放样定义读回");
                Need(actual.AccessSelections(d, null), "放样已创建，但无法读取其引用；请检查特征树。");
                try
                {
                    Need(actual.GetGuideCurvesCount() == guides.Length && actual.GetProfileCount() == groups[i].Length && actual.Close == closed,
                        "放样已创建，但实际导引、截面数量或闭合状态不符；请检查特征树。");
                    Need(cut || guides.Length == 0 || actual.GuideCurveInfluence == guideInfluence,
                        "放样已创建，但实际导引影响范围不符；请检查特征树。");
                }
                finally { actual.ReleaseSelectionAccess(); }
                if (!string.IsNullOrWhiteSpace(name))
                {
                    string requestedSegName = groups.Length > 1 ? $"{name}_{i + 1}" : name;
                    if (TryRenameFeature(last, requestedSegName) is { } warn)
                        renameWarnings.Add(warn);
                }
                features.Add(Pack(last, document)!);
            }
            d.ClearSelection2(true);
            return new { feature = Pack(last!, document), features, name = last!.Name,
                renameWarning = renameWarnings.Count == 0 ? null : string.Join(" ", renameWarnings),
                type = last.GetTypeName2(),
                parameters = new { cut, merge, closed, mode, guideInfluence, profileCount = profiles.Length, guideCount = guides.Length, definitionVerified = true }, validation = Validate(document) };
        }
        catch (Exception ex) { primaryError = ex; throw; }
        finally { RunCleanup(primaryError, () => d.ClearSelection2(true), "放样操作后清除选择失败"); }
    }

    static double[]? ExtractTargetConservativeBoxM(object entity, double[]? bodyBoxM)
    {
        // Add a 0.05 mm safety margin for SOLIDWORKS approximate face boxes to guarantee zero false pruning.
        const double approxPadM = 5e-5;
        static double[] ExpandBox(double[] b, double pad) =>
            [b[0] - pad, b[1] - pad, b[2] - pad, b[3] + pad, b[4] + pad, b[5] + pad];

        if (entity is IFace2 face)
        {
            if (face.GetBox() is double[] fb && EngineeringMath.IsValidAabb(fb))
                return ExpandBox(fb, approxPadM);
            return bodyBoxM;
        }

        if (entity is IEdge edge)
        {
            try
            {
                if (edge.GetCurve() is ICurve curve)
                {
                    if (curve.IsLine()
                        && (edge.GetStartVertex() as IVertex)?.GetPoint() is double[] sp && sp.Length >= 3
                        && (edge.GetEndVertex() as IVertex)?.GetPoint() is double[] ep && ep.Length >= 3)
                    {
                        double[] lineBox =
                        [
                            Math.Min(sp[0], ep[0]), Math.Min(sp[1], ep[1]), Math.Min(sp[2], ep[2]),
                            Math.Max(sp[0], ep[0]), Math.Max(sp[1], ep[1]), Math.Max(sp[2], ep[2])
                        ];
                        if (EngineeringMath.IsValidAabb(lineBox))
                            return ExpandBox(lineBox, 1e-6);
                    }
                    else if (curve.IsCircle() && curve.CircleParams is double[] cp && cp.Length >= 7 && double.IsFinite(cp[6]))
                    {
                        double r = Math.Abs(cp[6]) + 1e-6;
                        double[] circleBox = [cp[0] - r, cp[1] - r, cp[2] - r, cp[0] + r, cp[1] + r, cp[2] + r];
                        if (EngineeringMath.IsValidAabb(circleBox))
                            return circleBox;
                    }
                }
            }
            catch { }

            try
            {
                var adjFaces = Items(edge.GetTwoAdjacentFaces2()).OfType<IFace2>().ToArray();
                double[]? intersected = null;
                foreach (var adj in adjFaces)
                {
                    if (adj.GetBox() is not double[] fb || !EngineeringMath.IsValidAabb(fb)) continue;
                    var padded = ExpandBox(fb, approxPadM);
                    if (intersected == null)
                    {
                        intersected = padded;
                    }
                    else
                    {
                        double[] inter =
                        [
                            Math.Max(intersected[0], padded[0]), Math.Max(intersected[1], padded[1]), Math.Max(intersected[2], padded[2]),
                            Math.Min(intersected[3], padded[3]), Math.Min(intersected[4], padded[4]), Math.Min(intersected[5], padded[5])
                        ];
                        if (EngineeringMath.IsValidAabb(inter))
                            intersected = inter;
                    }
                }
                if (intersected != null) return intersected;
            }
            catch { }
        }

        return bodyBoxM;
    }

    public object CurveCheck(string document, string[] sketches, double toleranceMm, int samplesPerSegment, string target)
    {
        var d = Document(document, false, allowReferencedComponent: true); var part = Required<IPartDoc>(d, "实体零件");
        Need(sketches.Length is > 0 and <= 20 && sketches.Distinct().Count() == sketches.Length, "需要 1..20 个不重复草图特征。");
        Need(double.IsFinite(toleranceMm) && toleranceMm > 0, "toleranceMm 必须为正有限值。");
        Need(samplesPerSegment is >= 3 and <= 257, "samplesPerSegment=3..257。");
        Need(target is "edges" or "faces", "target 必须为 edges 或 faces。");

        var bodies = Items(part.GetBodies2(0, false)).Cast<IBody2>().ToArray();
        var targetEntries = new List<(object Entity, double[]? BoxM)>();
        foreach (var body in bodies)
        {
            double[]? bodyBoxM = body.GetBodyBox() is double[] bb && EngineeringMath.IsValidAabb(bb)
                ? [bb[0] - 5e-5, bb[1] - 5e-5, bb[2] - 5e-5, bb[3] + 5e-5, bb[4] + 5e-5, bb[5] + 5e-5]
                : null;
            foreach (var ent in Items(target == "edges" ? body.GetEdges() : body.GetFaces()))
                targetEntries.Add((ent, ExtractTargetConservativeBoxM(ent, bodyBoxM)));
        }
        Need(targetEntries.Count is > 0 and <= 10000, "目标需要包含实体边/面，且数量不超过 10000。");

        var rows = new List<object>(); double maximum = 0; int segments = 0;
        foreach (var id in sketches)
        {
            var sk = (ISketch)SketchFeature(document, id).GetSpecificFeature2();
            var toModel = ReadAffineTransform((IMathTransform)sk.ModelToSketchTransform.Inverse());
            int index = 0;
            foreach (ISketchSegment segment in Items(sk.GetSketchSegments()))
            {
                index++; if (segment.ConstructionGeometry) continue;
                Need(++segments <= 100, "单次最多检查 100 条非构造草图曲线。");
                var curve = (ICurve)segment.GetCurve();
                // GetCurve 返回未裁剪底层曲线：直线可能无限延伸，圆弧可能是整圆。
                ISketchPoint? a = null, b = null;
                ISketchArc? nonCircleArc = null;
                if (segment is ISketchLine line) { a = (ISketchPoint)line.GetStartPoint2(); b = (ISketchPoint)line.GetEndPoint2(); }
                else if (segment is ISketchArc arc && arc.IsCircle() == 0) { a = (ISketchPoint)arc.GetStartPoint2(); b = (ISketchPoint)arc.GetEndPoint2(); nonCircleArc = arc; }
                else Need(segment is ISketchArc or ISketchSpline, "目前只支持直线、圆、圆弧、样条草图段。");
                if (a != null && b != null)
                {
                    var trimmed = (ICurve)curve.CreateTrimmedCurve2(a.X, a.Y, a.Z, b.X, b.Y, b.Z);
                    Need(trimmed.GetEndParams(out double lo, out double hi, out _, out _), "无法读取裁剪曲线范围。");
                    bool needFlip = Math.Abs(trimmed.GetLength3(lo, hi) - segment.GetLength()) > 1e-10;
                    // 对 180° 半圆弧（正反两段弧长相等），通过弧中点与旋转方向/法向叉积判别正确分支
                    if (!needFlip && nonCircleArc != null)
                    {
                        double radius = nonCircleArc.GetRadius();
                        if (radius > 1e-12 && Math.Abs(segment.GetLength() - Math.PI * radius) <= 1e-6 * Math.Max(1.0, radius))
                        {
                            var center = (ISketchPoint)nonCircleArc.GetCenterPoint2();
                            double ux = a.X - center.X, uy = a.Y - center.Y, uz = a.Z - center.Z;
                            double ax = 0, ay = 0, az = nonCircleArc.GetRotationDir() < 0 ? -1.0 : 1.0;
                            if (sk.Is3D() && nonCircleArc.GetNormalVector() is double[] nv && nv.Length >= 3)
                            {
                                double nLen = Math.Sqrt(nv[0] * nv[0] + nv[1] * nv[1] + nv[2] * nv[2]);
                                if (nLen > 1e-12)
                                {
                                    ax = nv[0] / nLen;
                                    ay = nv[1] / nLen;
                                    az = nv[2] / nLen;
                                }
                            }
                            // 绕旋转轴逆时针（或顺时针）旋转 90° 得到半圆弧预期中点方向：axis × u
                            double ex = ay * uz - az * uy;
                            double ey = az * ux - ax * uz;
                            double ez = ax * uy - ay * ux;
                            if (trimmed.Evaluate2(0.5 * (lo + hi), 0) is double[] mid && mid.Length >= 3)
                            {
                                double wx = mid[0] - center.X, wy = mid[1] - center.Y, wz = mid[2] - center.Z;
                                if (wx * ex + wy * ey + wz * ez < 0)
                                    needFlip = true;
                            }
                        }
                    }
                    if (needFlip)
                        trimmed = (ICurve)curve.CreateTrimmedCurve2(b.X, b.Y, b.Z, a.X, a.Y, a.Z);
                    curve = trimmed;
                }
                Need(curve.GetEndParams(out double start, out double end, out _, out _), "无法读取草图曲线参数范围。");
                Need(Math.Abs(curve.GetLength3(start, end) - segment.GetLength()) <= 1e-10, "裁剪曲线长度不符，拒绝在错误参数范围上报告偏差。");

                // Pre-sample model points and build segment AABB for coarse filtering + branch-and-bound pruning.
                var samplePoints = new double[samplesPerSegment][];
                for (int i = 0; i < samplesPerSegment; i++)
                {
                    var rawEv = (double[])curve.Evaluate2(start + (end - start) * i / (samplesPerSegment - 1), 0);
                    samplePoints[i] = toModel.TransformPoint(rawEv[0], rawEv[1], rawEv[2]);
                }

                double worst = -1; double[]? worstPoint = null, nearestPoint = null;
                int lastBestIdx = -1;

                void ProbeTarget(int idx, double[] model, ref double bestM, ref double[]? nearestM, ref int bestIdx)
                {
                    var (entity, boxM) = targetEntries[idx];
                    if (boxM != null && double.IsFinite(bestM) && EngineeringMath.PointToAabbDistance(model, boxM) >= bestM)
                        return;
                    var q = (entity is IEdge edge
                        ? edge.GetClosestPointOn(model[0], model[1], model[2])
                        : ((IFace2)entity).GetClosestPointOn(model[0], model[1], model[2])) as double[];
                    if (q is not { Length: >= 3 }) return;
                    double dx = model[0] - q[0], dy = model[1] - q[1], dz = model[2] - q[2];
                    double distM = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (distM < bestM)
                    {
                        bestM = distM;
                        nearestM = [q[0], q[1], q[2]];
                        bestIdx = idx;
                    }
                }

                for (int i = 0; i < samplesPerSegment; i++)
                {
                    var model = samplePoints[i];
                    double bestM = double.PositiveInfinity;
                    double[]? nearestM = null;
                    int bestIdx = -1;

                    // Probe the previous sample's winning target first to tighten the branch-and-bound upper bound immediately.
                    if (lastBestIdx >= 0)
                        ProbeTarget(lastBestIdx, model, ref bestM, ref nearestM, ref bestIdx);

                    for (int tIdx = 0; tIdx < targetEntries.Count; tIdx++)
                    {
                        if (tIdx == lastBestIdx) continue;
                        ProbeTarget(tIdx, model, ref bestM, ref nearestM, ref bestIdx);
                    }

                    Need(double.IsFinite(bestM), "无法确定曲线到实体边的距离。");
                    lastBestIdx = bestIdx;
                    double bestMm = bestM * 1000.0;
                    if (bestMm > worst)
                    {
                        worst = bestMm;
                        worstPoint = [model[0] * 1000.0, model[1] * 1000.0, model[2] * 1000.0];
                        nearestPoint = nearestM != null ? [nearestM[0] * 1000.0, nearestM[1] * 1000.0, nearestM[2] * 1000.0] : null;
                    }
                }
                maximum = Math.Max(maximum, worst);
                rows.Add(new { sketch = id, segment = index, samples = samplesPerSegment, maximumDistanceMm = worst, worstPointMm = worstPoint, nearestBoundaryPointMm = nearestPoint });
            }
        }
        Need(segments > 0, "草图中没有非构造曲线。");
        return new { target, toleranceMm, samplesPerSegment, segmentCount = segments, maximumDistanceMm = maximum,
            sampledDeviationWithinTolerance = maximum <= toleranceMm, curves = rows,
            note = "在裁剪草图参数域采样，计算到实体边或裁剪面的最近距离。用于应落在实体边界上的导引/轮廓，不用于实体内部中心路径。采样通过不是全区间误差证明。" };
    }
}
