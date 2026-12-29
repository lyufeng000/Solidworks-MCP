using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record DrillingRule(string Language, string Name, double Ratio, string AreaName, double? AreaPercent,
        string? StandardUnit, string? ToleranceUnit, double? Tolerance);

    // dfmconfigresu string IDs 4, 14, 68, 69 and 70 identify the registry fields.
    // Ignore stale entries from other languages. Optional checks must never
    // invent settings or invalidate previously available depth/diameter results.
    static DrillingRule ReadDrillingRule()
    {
        string root = $@"Software\SolidWorks\{SwCompatibility.Profile.DataFolder}\DFMXpress";
        using var common = Registry.CurrentUser.OpenSubKey(root+@"\CommonSettings");
        using var preferences = Registry.CurrentUser.OpenSubKey(root+@"\Add-in");
        string? language = common?.GetValue("CurrentLanguage") as string;
        bool zh = language?.ToLowerInvariant() switch
        {
            "chinese-simplified" => true, "english" => false,
            _ => throw new InvalidOperationException("未取得已核验语言的 DFMXpress 配置，需要简体中文或英文配置。")
        };
        double? Number(string key)
        {
            if (preferences?.GetValue(key) is not byte[] { Length: 8 } raw) return null;
            double value = BitConverter.ToDouble(raw,0);
            return double.IsFinite(value) && value >= 0 ? value : null;
        }
        string name = zh ? "孔比率" : "Hole Ratio", area = zh ? "部分孔区域" : "Partial Hole Area";
        double? ratio = Number(name), percent = Number(area);
        Need(ratio is <= 100000, "未找到有效的 DFMXpress 孔深径比设置，不能推定用户的规则。");
        return new(language!, name, ratio!.Value, area, percent is <= 100 ? percent : null,
            preferences?.GetValue(zh ? "标准孔单位" : "Standard Hole Unit") as string,
            preferences?.GetValue(zh ? "公差单位" : "Tolerance Unit") as string,
            Number(zh ? "公差值" : "Tolerance Value"));
    }

    static DfmDrillCatalog DrillCatalog(IModelDoc2 doc, DrillingRule rule)
    {
        var unit = (swLengthUnit_e)doc.LengthUnit;
        string? system = unit switch
        {
            swLengthUnit_e.swMM or swLengthUnit_e.swCM or swLengthUnit_e.swMETER or
                swLengthUnit_e.swMICRON or swLengthUnit_e.swNANOMETER or swLengthUnit_e.swANGSTROM => "metric",
            swLengthUnit_e.swINCHES or swLengthUnit_e.swFEET or swLengthUnit_e.swFEETINCHES or
                swLengthUnit_e.swMIL or swLengthUnit_e.swUIN => "inch",
            _ => null
        };
        string folder = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
            "SOLIDWORKS", SwCompatibility.Profile.DataFolder, "DFMXpress");
        return DfmDrillCatalog.Load(folder,rule.StandardUnit,system,rule.ToleranceUnit,rule.Tolerance);
    }

    sealed record DrillPlane(ScanPoint Point, ScanPoint Normal, IFace2 Face);
    sealed record DrillRim(ScanPoint Center, double Sweep, DrillPlane? Plane, ScanPoint AxialGradient);
    sealed record DrillEnd(string Kind, double? NormalDeviationDeg);
    sealed record DrillWall(DrillRim[] Rims, DrillEnd[] Ends, double DepthMm,
        double MinDepthMm, double MaxDepthMm, double? EdgeDistanceMm, double AreaInsidePercent);

    static DrillPlane? AdjacentDrillPlane(IEdge edge)
    {
        foreach (IFace2 adjacent in Items(edge.GetTwoAdjacentFaces2()))
            if (adjacent.GetSurface() is ISurface plane && plane.IsPlane() &&
                InspGeo.TryGetPlanarFaceOutwardNormal(adjacent,plane,out var normal))
                return new(ScanPoint.At((double[])plane.PlaneParams,3),ScanPoint.At(normal),adjacent);
        return null;
    }

    static DrillEnd ClassifyDrillEnd(DrillRim rim, ScanPoint outward, double radius)
    {
        if (rim.Plane is not { } plane) return new("transition",null);
        double cosine = outward.Dot(plane.Normal);
        double deviation = Math.Atan2(outward.Cross(plane.Normal).Norm(),Math.Abs(cosine))*180/Math.PI;
        if (cosine > 0) return new("opening",deviation);
        // A counterbore shoulder has an inner loop. Only a complete, single
        // circular disk with material behind it can be a flat blind bottom.
        if (deviation < 1e-6 && plane.Face.GetLoopCount() == 1 && plane.Face.GetEdgeCount() == 1 &&
            Math.Abs(plane.Face.GetArea()/(Math.PI*radius*radius)-1) < 1e-6)
            return new("flat_bottom",deviation);
        return new("transition",null);
    }

    static DrillWall? MeasureDrillWall(IFace2 face, ScanPoint origin, ScanPoint axis, double radius)
    {
        var rims = new List<DrillRim>();
        var sides = new List<DrillPlane>();
        foreach (IEdge edge in Items(face.GetEdges()))
        {
            var curve = (ICurve)edge.GetCurve();
            if (curve.IsLine())
            {
                if (AdjacentDrillPlane(edge) is not { } side || Math.Abs(side.Normal.Dot(axis)) > 1e-8)
                    return null;
                sides.Add(side);
                continue;
            }
            var range = (ICurveParamData)edge.GetCurveParams3();
            double sweep = Math.Abs(range.UMaxValue-range.UMinValue);
            var plane = AdjacentDrillPlane(edge);
            ScanPoint center, gradient = default;
            if (curve.IsCircle())
            {
                var cp = (double[])curve.CircleParams;
                center = ScanPoint.At(cp);
                if (Math.Abs(cp[6]-radius) > 1e-9 || Math.Abs(axis.Dot(ScanPoint.At(cp,3))) < 1-1e-9 ||
                    (center-origin).Cross(axis).Norm() > 1e-9) return null;
            }
            else if (curve.IsEllipse() && Math.Abs(sweep-Math.Tau) < 1e-8 &&
                plane != null && Math.Abs(plane.Normal.Dot(axis)) > 1e-8)
            {
                // For an inclined plane the axial intersection is the center
                // of the complete ellipse. Do not use an extremal edge point.
                double projection = plane.Normal.Dot(axis);
                center = origin+axis*(plane.Normal.Dot(plane.Point-origin)/projection);
                gradient = axis-plane.Normal/projection;
            }
            else return null;
            rims.Add(new(center,sweep,plane,gradient));
        }
        if (rims.Count != 2 || Math.Abs(rims[0].Sweep-rims[1].Sweep) > 1e-8) return null;
        double theta = rims[0].Sweep;
        if (theta <= 1e-8 || theta > Math.Tau+1e-8) return null;
        double delta = axis.Dot(rims[1].Center-rims[0].Center);
        double depth = Math.Abs(delta)*1000;
        // At a radial offset r, each end plane's axial position changes by
        // r dot AxialGradient. The exact depth range over the circle follows
        // from the difference of the two gradients. Reject intersecting cuts.
        double variation = 1000*radius*(rims[1].AxialGradient-rims[0].AxialGradient).Norm();
        if (!double.IsFinite(depth) || !double.IsFinite(variation) || depth <= variation+1e-8) return null;
        // GetArea is approximate at elliptical trims. For those walls enforce
        // two complete conics, no additional edges and positive depth above.
        if (rims.All(r => r.AxialGradient == default))
        {
            double area = theta*radius*1000*depth;
            if (!double.IsFinite(area) || area <= 0 || Math.Abs(face.GetArea()*1e6-area) > Math.Max(1e-5,area*1e-6))
                return null;
        }
        var forward = axis*Math.Sign(delta);
        DrillEnd[] ends = [ClassifyDrillEnd(rims[0],forward*-1,radius),ClassifyDrillEnd(rims[1],forward,radius)];
        if (rims.All(r => Math.Abs(r.Sweep-Math.Tau) < 1e-8))
            return sides.Count == 0 ? new(rims.ToArray(),ends,depth,depth-variation,depth+variation,null,100) : null;

        // A straight stock edge clips both rims along the same chord. Two
        // unrelated tangent planes typically indicate a fillet or a slot.
        if (sides.Count != 2 || sides[0].Normal.Dot(sides[1].Normal) < 1-1e-10 ||
            ends.Any(e => e.Kind != "opening" || e.NormalDeviationDeg > 1e-6)) return null;
        double distance = -radius*Math.Cos(theta/2);
        if (sides.Any(s => Math.Abs((s.Point-rims[0].Center).Dot(s.Normal)-distance) > 1e-9)) return null;
        // Cross-sectional material area, not percentage of the cylindrical arc.
        double percent = 100*(theta-Math.Sin(theta))/Math.Tau;
        return new(rims.ToArray(),ends,depth,depth,depth,distance*1000,percent);
    }

    internal object CheckDrilling(string? document,string process)
    {
        Need(!string.IsNullOrWhiteSpace(document) && process is "current" or "machining",
            "drill 需要零件 document，按机械加工规则检查，process 可省略或传 machining。");
        var doc = Document(document!,false);
        Need(doc is IPartDoc && doc.SketchManager.ActiveSketch == null,"需要退出草图的零件。");
        var rule = ReadDrillingRule();
        var catalog = DrillCatalog(doc,rule);
        var holes = new List<object>();
        int skipped = 0, external = 0, failed = 0;
        var bodies = GetSolidBodiesOrThrow((IPartDoc)doc,"零件没有实体。");
        foreach (var body in bodies)
        foreach (IFace2 face in Items(body.GetFaces()))
        {
            var surf = (ISurface)face.GetSurface();
            if (!surf.IsCylinder()) continue;
            var cyl = (double[])surf.CylinderParams;
            var axis = ScanPoint.At(cyl,3).Unit();
            var samples = InspGeo.SampleFacePointsWithAreaWeights(face,face.GetArea()*1e6,1);
            if (samples.Count == 0) { skipped++; continue; }
            var xyz = samples[0].PointM;
            if (!InspGeo.TryEvaluateFaceOutwardNormal(face,xyz[0],xyz[1],xyz[2],out var normal))
            { skipped++; continue; }
            var delta = ScanPoint.At(xyz)-ScanPoint.At(cyl);
            double sense = ScanPoint.At(normal).Dot(delta-axis*axis.Dot(delta));
            if (sense > 0) { external++; continue; }
            if (sense >= -1e-10 || MeasureDrillWall(face,ScanPoint.At(cyl),axis,cyl[6]) is not { } wall)
            { skipped++; continue; }
            double diameterMm = 2000*cyl[6], ratio = wall.DepthMm/diameterMm;
            var standard = catalog.Compare(diameterMm);
            var issues = new List<string>();
            if (diameterMm < 3-1e-8) issues.Add("diameter_below_3mm");
            if (ratio > rule.Ratio+1e-9) issues.Add("depth_diameter_ratio");
            if (standard is { WithinTolerance:false }) issues.Add("nonstandard_diameter");
            if (wall.Ends.Any(e => e.Kind == "flat_bottom")) issues.Add("flat_bottom");
            if (wall.Ends.Any(e => e.Kind == "opening" && e.NormalDeviationDeg > 1e-6)) issues.Add("oblique_opening");
            if (wall.EdgeDistanceMm is double distance)
            {
                if (Math.Abs(distance) <= 1e-6) issues.Add("axis_on_edge");
                if (wall.AreaInsidePercent+1e-8 < rule.AreaPercent) issues.Add("partial_hole_area");
            }
            if (issues.Count != 0) failed++;
            holes.Add(new { face = Ref(face,document), persistent = GPersist(doc,face), diameterMm, wall.DepthMm, ratio,
                wall.MinDepthMm, wall.MaxDepthMm,
                endsMm = wall.Rims.Select(r => (r.Center*1000).Values()), wall.Ends, wall.EdgeDistanceMm,
                wall.AreaInsidePercent, partial = wall.EdgeDistanceMm.HasValue, standard, issues });
        }
        Need(rule == ReadDrillingRule() && catalog.SameAs(DrillCatalog(doc,rule)), "检查期间 DFMXpress 规则发生变化。");
        return new { action = "drill", document, process = "machining", engine = "brep_drilling_rules",
            analysisVerified = false, nativeExecuted = false, scope = "full_and_straight_edge_cylindrical_segments",
            thresholds = new { source = "DFMXpress", rule.Language, registryValue = rule.Name,
                maxDepthDiameterRatio = rule.Ratio, referenceMinDiameterMm = 3.0,
                partialAreaRegistryValue = rule.AreaName, minAreaInsidePercent = rule.AreaPercent,
                partialAreaAvailable = rule.AreaPercent.HasValue,
                standardSizes = new { available = catalog.Unavailable == null, catalog.Unavailable,
                    catalog.Units, catalog.ToleranceMm, enabledCount = catalog.SizesMm.Length } },
            checkedSegments = holes.Count, flaggedSegments = failed, skippedCylinders = skipped, externalCylinders = external, holes };
    }
}
