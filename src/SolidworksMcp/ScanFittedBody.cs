using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    static bool MatchesPrimitive(ISurface s, string shape) => shape switch
    {
        "sphere" => s.IsSphere(),
        "plane" => s.IsPlane(),
        "cylinder" => s.IsCylinder(),
        "cone" => s.IsCone(),
        _ => false
    };

    IBody2 FittedBody(ScanFit fit, bool solid)
    {
        var m = (IModeler)App.GetModeler();
        double[] origin = (fit.OriginMm/1000).Values(), axis = fit.Axis.Values(), u = fit.Reference.Values();
        double radius = fit.RadiusMm.GetValueOrDefault()/1000;
        double[] range = fit.RangeMm.Select(Mm).ToArray();
        if (fit.Shape == "plane")
        {
            Need(!solid, "平面只能生成曲面。");
            var plane = Required<ISurface>(m.CreatePlanarSurface2(origin,axis,u),"平面");
            return Required<IBody2>(m.CreateSheetFromSurface(plane,range),"裁剪平面");
        }
        if (fit.Shape == "sphere")
        {
            var sphere = Required<ISurface>(m.CreateSphericalSurface2(origin,axis,u,radius),"球面");
            var sheet = Required<IBody2>(m.CreateSheetFromSurface(sphere,
                new double[] { 0, 2*Math.PI, -Math.PI/2, Math.PI/2 }), "创建球面体");
            if (!solid) return sheet;
            int error = 0;
            var sewn = Items(m.CreateBodiesFromSheets2(new DispatchWrapper[]{new(sheet)},0,1e-8,ref error));
            Need(error == 0 && sewn.Length == 1, $"缝合球面失败，错误 {error}。");
            return (IBody2)sewn[0];
        }

        double[] args = [..origin,..axis,radius,range[1]];
        if (fit.Shape == "cone") args = [..origin,..axis,radius,fit.EndRadiusMm!.Value/1000,range[1]];
        var body = Required<IBody2>(fit.Shape == "cone" ? m.CreateBodyFromCone(args) : m.CreateBodyFromCyl(args),"回转体");
        if (solid) return body;
        var side = Items(body.GetFaces()).Cast<IFace2>().Single(f => MatchesPrimitive((ISurface)f.GetSurface(),fit.Shape));
        return Required<IBody2>(m.CreateSheetFromFaces(new DispatchWrapper[] { new(side) }), "提取侧面");
    }

    object FitScan(IModelDoc2 doc, ScanMesh data, string shape, string output, double[]? axis, double? toleranceMm)
    {
        string document = Ref(doc);
        Need(output is "report" or "surface" or "solid", "output=report/surface/solid。");
        var summary = data.Inspect();
        Need(summary.DegenerateFacets == 0 && summary.UnusedVertices == 0, "请选择有效的非退化三角面。");
        var fit = ScanFit.Fit(data,shape,axis);
        if (output == "report") return new { action = "fit", document, output, fit, summary, revisionWarning = RevisionBaselineWarning() };
        Need(toleranceMm is > 0 && double.IsFinite(toleranceMm.Value) && fit.MaxErrorMm <= toleranceMm.Value,
            $"写入前请给出正数 toleranceMm。最大顶点残差为 {fit.MaxErrorMm:G8} mm，公差不足或未提供。");
        var part = (IPartDoc)doc;
        bool solid = output == "solid";
        int type = solid ? 0 : 1;
        var original = Items(part.GetBodies2(type,false));
        var body = FittedBody(fit,solid);
        Need(body.GetType() == type && Same(doc,App.ActiveDoc), "目标体类型或活动文档错误。");
        doc.ClearSelection2(true);
        var feature = Required<IFeature>(part.CreateFeatureFromBody3(body,false,0),"插入拟合几何");
        bool rebuild = doc.ForceRebuild3(false);
        int error = feature.GetErrorCode2(out bool warning);
        Need(Items(part.GetBodies2(type,false)).Length == original.Length+1, "拟合没有产生独立的新体，请检查文档。");
        var added = Items(feature.GetFaces()).OfType<IFace2>()
            .SingleOrDefault(f => MatchesPrimitive((ISurface)f.GetSurface(), shape))
            ?? throw new InvalidOperationException("拟合已插入，但未读回唯一匹配的解析曲面。");
        var result = Required<IBody2>(added.GetBody(),"取得拟合结果体");
        double maxDistance = 0;
        int samples = Math.Min(64,data.Points.Length);
        for (int i = 0; i < samples; i++)
        {
            var probe = data.Points[i*(data.Points.Length-1)/(samples-1)];
            var nearest = (double[])added.GetClosestPointOn(Mm(probe.X),Mm(probe.Y),Mm(probe.Z));
            maxDistance = Math.Max(maxDistance,(ScanPoint.At(nearest)*1000-probe).Norm());
        }
        return new { action = "fit", document, output, fit, summary, feature = feature.Name,
            featureHandle = Ref(feature,document), body = Ref(result,document), face = Ref(added,document),
            boxMm = ExactBox(result), areaMm2 = added.GetArea()*1e6, metrics = solid ? MeasureBody(result) : null,
            samples, maxNativeDistanceMm = maxDistance, toleranceMm, rebuild, error, warning, saved = false,
            verified = rebuild && error == 0 && maxDistance <= toleranceMm.GetValueOrDefault(),
            revisionWarning = RevisionBaselineWarning() };
    }
}
