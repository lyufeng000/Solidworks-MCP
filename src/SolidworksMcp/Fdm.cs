using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record PrintedFit(double MaleNominalMm, double FemaleNominalMm, double MinGapMm, double MaxGapMm,
        double[]? MaleMeasuredMm = null, double[]? FemaleMeasuredMm = null);
    sealed record FdmProfile(double[]? BuildVolumeMm = null, double[]? MarginMm = null,
        double[]? BedXAxis = null, double[]? RotationsDeg = null, double? NozzleDiameterMm = null,
        double? LineWidthMm = null, double? LayerHeightMm = null, int? MinPerimeters = null,
        double MaxOverhangDeg = 45, PrintedFit? Fit = null);

    static bool? ScreenVerdict(string status) => status switch { "pass" => true, "fail" => false, _ => null };

    static (double Min, double Max) ProjectBodies(IBody2[] bodies, double[] axis)
    {
        double Extreme(IBody2 b, int sign)
        {
            Need(b.GetExtremePoint(sign*axis[0], sign*axis[1], sign*axis[2], out double x, out double y, out double z),
                "成形坐标系极值读取失败。");
            return 1000 * InspGeo.VecDot(axis, [x,y,z]);
        }
        return (bodies.Min(b => Extreme(b,-1)), bodies.Max(b => Extreme(b,1)));
    }

    object InspectFdm(IModelDoc2 doc, string document, IBody2[] bodies, double[] z, string directionSource,
        double? minWall, double? maxWall, string resolution, JsonElement? input)
    {
        var p = input is { } json ? ReadSpec<FdmProfile>(json, "fdmProfile") : new FdmProfile();
        var margin = p.MarginMm ?? [0,0,0];
        var angles = p.RotationsDeg ?? [0,45,90,-45];
        Need(p.BuildVolumeMm == null || p.BuildVolumeMm.Length == 3 && p.BuildVolumeMm.All(x => double.IsFinite(x) && x > 0),
            "buildVolumeMm 必须是用户提供的三轴正尺寸。");
        Need(margin.Length == 3 && margin.All(x => double.IsFinite(x) && x >= 0),
            "marginMm 为三轴各自两侧合计预留量。");
        Need(angles.Length is > 0 and <= 360 && angles.All(double.IsFinite), "rotationsDeg 需要 1 到 360 个有限角度。");
        Need(new[] { minWall, maxWall, p.NozzleDiameterMm, p.LineWidthMm, p.LayerHeightMm }
                .All(v => !v.HasValue || double.IsFinite(v.Value) && v > 0) &&
            p.MinPerimeters is not < 1 && p.MaxOverhangDeg is >= 0 and <= 90,
            "FDM 尺寸、层高和道数必须为正，悬垂角范围 0..90°。");

        double[] hint = p.BedXAxis ?? (Math.Abs(z[0]) < 0.99 ? [1,0,0] : [0,1,0]);
        if (hint.Length != 3 || !hint.All(double.IsFinite) ||
            !InspGeo.TryNormalize(InspGeo.VecCross(z,hint), out double[] y))
            throw new ArgumentException("bedXAxis 必须是与成形方向不平行的有效三维向量。");
        var x = InspGeo.VecCross(y,z);
        var height = ProjectBodies(bodies,z);
        var candidates = angles.Distinct().Select(angleDeg =>
        {
            double r = (angleDeg % 360) * Math.PI / 180;
            var u = x.Zip(y, (a,b) => a*Math.Cos(r) + b*Math.Sin(r)).ToArray();
            var v = InspGeo.VecCross(z,u);
            var a = ProjectBodies(bodies,u);
            var b = ProjectBodies(bodies,v);
            double[] sizeMm = [a.Max-a.Min, b.Max-b.Min, height.Max-height.Min];
            var requiredMm = sizeMm.Zip(margin, (span,reserve) => span+reserve).ToArray();
            bool? fits = p.BuildVolumeMm == null ? null :
                requiredMm.Zip(p.BuildVolumeMm).All(pair => pair.First <= pair.Second + 1e-9);
            return new { angleDeg, sizeMm, requiredMm, fits };
        }).ToArray();
        var checks = new List<DfmCheckItem>();
        void Add(string id, string name, string status, string summary, object metrics, object limits,
            string[]? faces = null, string? advice = null) => checks.Add(new(id, "FDM", name, status,
                status != "notApplicable", summary, metrics, limits, faces ?? [], [], [], advice));

        string envelope = p.BuildVolumeMm == null ? "unknown" : candidates.Any(c => c.fits == true) ? "pass" : "fail";
        Add("build_envelope", "成形包络", envelope, envelope switch
        {
            "unknown" => "用户未提供打印尺寸，仅报告候选摆放所需空间。",
            "fail" => "所评估角度均超出可用尺寸，其他方向尚未核实。",
            _ => "至少一个候选角度的整体包络满足输入尺寸。"
        }, new { candidates, bedXAxis = x, bedYAxis = y }, new { p.BuildVolumeMm, marginMm = margin },
            advice: envelope == "fail" ? "先核实方向、边距、支撑及设备限制，未经确认不拆件。" : null);

        double? perimeterWidth = p.MinPerimeters * p.LineWidthMm;
        double? lower = minWall ?? perimeterWidth;
        Need(lower == null || maxWall == null || maxWall >= lower, "最大壁厚不得小于筛查下限。");
        RayThicknessResult? ray = null;
        if (lower.HasValue || maxWall.HasValue)
            ray = RunRayCastThicknessAnalysis(doc, document, bodies, lower ?? maxWall!.Value / 2,
                maxWall ?? lower!.Value * 3.5, "both", resolution);
        bool outside = ray?.MinThicknessMm < lower - 1e-9 || ray?.MaxThicknessMm > maxWall + 1e-9;
        string wallStatus = outside ? (minWall.HasValue || ray?.MaxThicknessMm > maxWall + 1e-9 ? "fail" : "warning")
            : ray?.MinThicknessMm == null || lower == null || (maxWall.HasValue && ray.MaxThicknessMm == null)
                ? "unknown" : "pass";
        Add("wall_thickness", "打印壁厚", wallStatus,
            "按显式壁厚优先筛查。线宽乘道数仅作参考，实际路径和结构强度需单独验证。",
            new { minThicknessMm = ray?.MinThicknessMm, maxThicknessMm = ray?.MaxThicknessMm, perimeterWidthMm = perimeterWidth },
            new { minWallThicknessMm = minWall, maxWallThicknessMm = maxWall, p.LineWidthMm, p.MinPerimeters,
                p.LayerHeightMm, p.NozzleDiameterMm }, advice: wallStatus == "pass" ? null : "核对切片路径、层间载荷和关键截面。");

        int samples = 0, unmeasured = 0;
        var risky = new List<string>();
        int faceSampleBudget = resolution == "high" ? 64 : resolution == "low" ? 16 : 32;
        foreach (var face in bodies.SelectMany(b => Items(b.GetFaces()).OfType<IFace2>()))
        {
            var points = InspGeo.SampleFacePointsWithAreaWeights(face, face.GetArea()*1e6, faceSampleBudget);
            bool risk = false;
            if (points.Count == 0) unmeasured++;
            foreach (var sample in points)
            {
                var point = sample.PointM;
                if (!InspGeo.TryEvaluateFaceOutwardNormal(face, point[0], point[1], point[2], out var normal))
                { unmeasured++; continue; }
                samples++;
                if (InspGeo.VecDot(point,z)*1000 <= height.Min + 1e-6) continue;
                double tilt = Math.Asin(Math.Clamp(-InspGeo.VecDot(normal,z), -1, 1))*180/Math.PI;
                risk |= tilt > p.MaxOverhangDeg + 1e-9;
            }
            if (risk) risky.Add(Ref(face, document));
        }
        Add("overhang", "悬垂与支撑", unmeasured > 0 || samples == 0 ? "unknown" : risky.Count > 0 ? "warning" : "pass",
            "按偏离竖直壁的角度采样，水平朝下为 90°，排除接触底板的点。需在切片器检查桥接、支撑及拆除空间。",
            new { samples, unmeasured, riskyFaces = risky.Count }, new { p.MaxOverhangDeg }, risky.ToArray());

        if (p.Fit is { } fit)
        {
            static bool Range(double[]? pair) => pair == null || pair.Length == 2 &&
                pair.All(v => double.IsFinite(v) && v > 0) && pair[0] <= pair[1];
            Need(fit.MaleNominalMm > 0 && fit.FemaleNominalMm > 0 && fit.MinGapMm <= fit.MaxGapMm &&
                Range(fit.MaleMeasuredMm) && Range(fit.FemaleMeasuredMm), "配合需要正尺寸和有序上下限。");
            double? min = fit.FemaleMeasuredMm?[0] - fit.MaleMeasuredMm?[1];
            double? max = fit.FemaleMeasuredMm?[1] - fit.MaleMeasuredMm?[0];
            string status = min == null ? "unknown" : min < fit.MinGapMm - 1e-9 || max > fit.MaxGapMm + 1e-9 ? "fail" : "pass";
            Add("printed_fit", "配合试片", status, "同方向同工艺的试片尺寸区间，母件减公件为总间隙，负数为过盈。",
                new { nominalGapMm = fit.FemaleNominalMm-fit.MaleNominalMm, minGapMm = min, maxGapMm = max }, fit);
        }
        else Add("printed_fit", "配合试片", "notApplicable", "未指定配合验收目标。", new { }, new { });

        var defects = ScanBrepGeometryDefects((IPartDoc)doc, document, shortEdgeMm: 0.1, smallFaceMm2: 0.2,
            sliverFaceMm: 0.1, knifeAngleDeg: 15.0);
        checks.Add(EvaluateSharpEdgesAndTopologyCheck(defects));
        var overallStatus = EngineeringMath.Status(checks.Select(c => c.Status));
        int Count(string status) => checks.Count(c => c.Status == status);
        return new { mode = "fdm", resolution, evaluatedDirection = z, directionSource, overallStatus,
            manufacturable = ScreenVerdict(overallStatus), checks,
            counts = new { totalChecks = checks.Count, applicable = checks.Count(c => c.Applicable),
                passed = Count("pass"), failed = Count("fail"), warnings = Count("warning"),
                unknown = Count("unknown"), notApplicable = Count("notApplicable") },
            partMetrics = new { bodyCount = bodies.Length, boundingBoxMm = ComputeCombinedExactBoxMm(bodies) },
            thresholds = p, recommendations = checks.Where(c => c.Recommendation != null)
                .Select(c => new { checkId = c.Id, severity = c.Status, message = c.Recommendation }).ToArray(),
            scope = "仅筛查当前刚性组合及候选朝向。未改动模型，不自动拆件，不证明打印成功、强度或配合寿命。" };
    }
}
