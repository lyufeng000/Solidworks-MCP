using Microsoft.Win32;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // dfmconfigresu string 4 carries the registry value name. Do not
    // reinterpret a different language's stale values as the current profile.
    static (string Language,string Name,double Ratio) ReadDrillingRule()
    {
        string root=$@"Software\SolidWorks\{SwCompatibility.Profile.DataFolder}\DFMXpress";
        using var common=Registry.CurrentUser.OpenSubKey(root+@"\CommonSettings");
        using var preferences=Registry.CurrentUser.OpenSubKey(root+@"\Add-in");
        string? language=common?.GetValue("CurrentLanguage") as string;
        string key=language?.ToLowerInvariant() switch
        {
            "chinese-simplified"=>"孔比率",
            "english"=>"Hole Ratio",
            _=>throw new InvalidOperationException("未取得已核验语言的 DFMXpress 配置，需要简体中文或英文配置。")
        };
        byte[]? raw=preferences?.GetValue(key) as byte[];
        Need(raw is {Length:8},"未找到 DFMXpress 的孔深径比设置，不能推定用户的规则。");
        double value=BitConverter.ToDouble(raw!,0);
        Need(value is >=0 and <=100000,"DFMXpress 孔深径比超出范围。");
        return (language!,key,value);
    }

    internal object CheckDrilling(string? document,string process)
    {
        Need(!string.IsNullOrWhiteSpace(document) && process is "current" or "machining",
            "drill 需要零件 document，按机械加工规则检查，process 可省略或传 machining。");
        var doc=Document(document!,false);
        Need(doc is IPartDoc && doc.SketchManager.ActiveSketch==null,"需要退出草图的零件。");
        var rule=ReadDrillingRule();
        var holes=new List<object>();
        int skipped=0, external=0, failed=0;
        var bodies=GetSolidBodiesOrThrow((IPartDoc)doc,"零件没有实体。");
        foreach (var body in bodies)
        foreach (IFace2 face in Items(body.GetFaces()))
        {
            var surf=(ISurface)face.GetSurface();
            if (!surf.IsCylinder()) continue;
            var cyl=(double[])surf.CylinderParams;
            var axis=ScanPoint.At(cyl,3).Unit();
            var samples=InspGeo.SampleFacePointsWithAreaWeights(face,face.GetArea()*1e6,1);
            if (samples.Count==0) { skipped++; continue; }
            var xyz=samples[0].PointM;
            if (!InspGeo.TryEvaluateFaceOutwardNormal(face,xyz[0],xyz[1],xyz[2],out var normal))
            { skipped++; continue; }
            var delta=ScanPoint.At(xyz)-ScanPoint.At(cyl);
            double sense=ScanPoint.At(normal).Dot(delta-axis*axis.Dot(delta));
            if (sense>0) { external++; continue; }
            // A full-length straight hole wall is bounded by two complete
            // coaxial circles. Partial arcs and intersecting cuts are excluded.
            var ends=new List<ScanPoint>();
            foreach (IEdge edge in Items(face.GetEdges()))
            {
                var curve=(ICurve)edge.GetCurve();
                if (!curve.IsCircle()) continue;
                var limits=(ICurveParamData)edge.GetCurveParams3();
                if (Math.Abs(Math.Abs(limits.UMaxValue-limits.UMinValue)-2*Math.PI)>1e-8) continue;
                var circle=(double[])curve.CircleParams;
                if (Math.Abs(circle[6]-cyl[6])<1e-9 && Math.Abs(axis.Dot(ScanPoint.At(circle,3)))>1-1e-9)
                    ends.Add(ScanPoint.At(circle));
            }
            if (ends.Count!=2 || sense>=-1e-10) { skipped++; continue; }
            double diameterMm=2000*cyl[6],depthMm=1000*Math.Abs(axis.Dot(ends[1]-ends[0]));
            double area=Math.PI*diameterMm*depthMm;
            if (!double.IsFinite(area) || area<=0 || Math.Abs(face.GetArea()*1e6-area)>Math.Max(1e-5,area*1e-6))
            { skipped++; continue; }
            double ratio=depthMm/diameterMm;
            var issues=new List<string>();
            if (diameterMm < 3-1e-8) issues.Add("diameter_below_3mm");
            if (ratio > rule.Ratio+1e-9) issues.Add("depth_diameter_ratio");
            if (issues.Count!=0) failed++;
            holes.Add(new { face=Ref(face,document),persistent=GPersist(doc,face),diameterMm,depthMm,ratio,
                endsMm=ends.Select(p=>(p*1000).Values()),issues });
        }
        Need(rule==ReadDrillingRule(),"检查期间 DFMXpress 规则发生变化。");
        return new { action="drill",document,process="machining",engine="brep_drilling_rules",
            analysisVerified=false,nativeExecuted=false,scope="full_cylindrical_segments",
            thresholds=new { source="DFMXpress",rule.Language,registryValue=rule.Name,
                maxDepthDiameterRatio=rule.Ratio,referenceMinDiameterMm=3.0 },
            checkedSegments=holes.Count,flaggedSegments=failed,skippedCylinders=skipped,externalCylinders=external,holes };
    }
}
