using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // A geometry-only reconstruction. No call to the FeatureWorks wizard or
    // transfer of feature history, dimensions, names or external references.
    sealed record SectionEdge(double[] Start, double[]? End, double Radius = 0,
        double[]? Center = null, double[]? Axis = null);
    sealed record SectionLoop(bool Outer, SectionEdge[] Edges);
    sealed record ExtrusionSection(int Axis, double LowMm, double HighMm, SectionLoop[] Loops);

    static IBody2 SingleReconstructionBody(IModelDoc2 doc)
    {
        Need(doc is IPartDoc && doc.SketchManager.ActiveSketch == null, "需要退出草图的零件。");
        var part = (IPartDoc)doc;
        var solids = Items(part.GetBodies2(0,false)).OfType<IBody2>().ToArray();
        Need(solids.Length == 1 && Items(part.GetBodies2(1,false)).Length == 0, "重建只支持单实体、不含曲面体的零件。");
        return solids[0];
    }

    static SectionLoop ReadSectionLoop(ILoop2 loop)
    {
        var edges = new List<SectionEdge>();
        foreach (ICoEdge co in Items(loop.GetCoEdges()))
        {
            var edge = (IEdge)co.GetEdge();
            var curve = (ICurve)edge.GetCurve();
            var range = (ICurveParamData)edge.GetCurveParams3();
            if (curve.IsCircle() && Math.Abs(Math.Abs(range.UMaxValue-range.UMinValue)-2*Math.PI) < 1e-9)
            {
                var circle = (double[])curve.CircleParams;
                edges.Add(new(circle[..3],null,circle[6]));
                continue;
            }
            Need(curve.IsLine() || curve.IsCircle(), "截面仅支持直线、圆弧和完整圆。");
            var a = (double[])((IVertex)edge.GetStartVertex()).GetPoint();
            var b = (double[])((IVertex)edge.GetEndVertex()).GetPoint();
            bool forward = co.GetSense();
            if (!forward) (a,b) = (b,a);
            if (curve.IsLine()) edges.Add(new(a,b));
            else
            {
                // Opposite-sense edges can have negative U parameters. The
                // circle axis plus the two orientation flags is unambiguous.
                var cp = (double[])curve.CircleParams;
                var axis = cp[3..6];
                if (forward != range.Sense) axis = axis.Select(x => -x).ToArray();
                edges.Add(new(a,b,cp[6],cp[..3],axis));
            }
        }
        Need(edges.Count > 0, "轮廓为空。");
        return new(loop.IsOuter(),edges.ToArray());
    }

    static ExtrusionSection? RecognizeSection(IBody2 body, BodyMetrics metrics)
    {
        Need(metrics.Faces is >= 3 and <= 1002, "实体面数超出等截面重建范围。");
        var planes = new List<(IFace2 Face, double[] Parameters)>();
        var cylinders = new List<double[]>();
        foreach (IFace2 face in Items(body.GetFaces()))
        {
            var surface = (ISurface)face.GetSurface();
            if (surface.IsPlane()) planes.Add((face,(double[])surface.PlaneParams));
            else if (surface.IsCylinder()) cylinders.Add((double[])surface.CylinderParams);
            else throw new ArgumentException("仅支持轴向拉伸件及完整同轴圆柱、圆台和平端面构成的回转件。");
        }
        var box = metrics.BoxMm;
        foreach (int axis in new[]{2,1,0}.OrderBy(i => box[i+3]-box[i]))
        {
            double depth = box[axis+3]-box[axis];
            if (depth < .001 || cylinders.Any(c => Math.Abs(c[axis+3]) < 1-1e-10)) continue;
            var caps = planes.Where(p => Math.Abs(p.Parameters[axis]) > 1-1e-10)
                .OrderBy(p => p.Parameters[axis+3]).ToArray();
            if (caps.Length != 2 || planes.Any(p => Math.Abs(p.Parameters[axis]) is > 1e-9 and < .9999999999))
                continue;
            if (Math.Abs(caps[0].Parameters[axis+3]*1000-box[axis]) > 1e-5 ||
                Math.Abs(caps[1].Parameters[axis+3]*1000-box[axis+3]) > 1e-5 ||
                caps.Any(p => Math.Abs(p.Face.GetArea()*1e6*depth-metrics.VolumeMm3) >
                    Math.Max(1e-6,metrics.VolumeMm3*1e-7))) continue;
            var loops = Items(caps[0].Face.GetLoops()).Cast<ILoop2>().Select(ReadSectionLoop).ToArray();
            Need(loops.Count(l => l.Outer) == 1 && loops.Sum(l => l.Edges.Length) <= 1000,
                "只支持单一外轮廓和不超过 1000 条截面边。");
            return new(axis,box[axis],box[axis+3],loops);
        }
        return null;
    }

    IFeature RebuildSection(IModelDoc2 doc, string id, ExtrusionSection section, IFace2? support, double? blindMm = null)
    {
        bool cut = support != null;
        int plane = section.Axis switch { 2 => 0, 1 => 1, _ => 2 };
        SketchBegin(id, support == null ? null : Ref(support,id), plane);
        var sm = doc.SketchManager;
        var sketch = (ISketch)sm.ActiveSketch;
        var transform = ReadAffineTransform(sketch.ModelToSketchTransform);
        var normal = new double[3]; normal[section.Axis] = 1;
        double sign = transform.TransformVector(normal[0],normal[1],normal[2])[2];
        Need(Math.Abs(sign) > .999999999, "草图方向与识别出的截面不一致。");
        bool prior = sm.AddToDB;
        try
        {
            sm.AddToDB = true;
            foreach (var edge in section.Loops.Where(l => l.Outer != cut).SelectMany(l => l.Edges))
            {
                var a = transform.TransformPoint(edge.Start);
                if (edge.End == null)
                {
                    Need(sm.CreateCircleByRadius(a[0],a[1],0,edge.Radius) != null, "重建圆轮廓失败。");
                    continue;
                }
                var b = transform.TransformPoint(edge.End);
                if (edge.Axis == null)
                    Need(sm.CreateLine(a[0],a[1],0,b[0],b[1],0) != null, "重建直线失败。");
                else
                {
                    var center = transform.TransformPoint(edge.Center!);
                    double turn = transform.TransformVector(edge.Axis[0],edge.Axis[1],edge.Axis[2])[2];
                    Need(Math.Abs(turn) > .999999999, "圆弧轴与草图面不垂直。");
                    Need(sm.CreateArc(center[0],center[1],0,a[0],a[1],0,b[0],b[1],0,(short)Math.Sign(turn)) != null,
                        "重建圆弧失败。");
                }
            }
        }
        finally { sm.AddToDB = prior; }
        SketchEnd(id);
        Need(((IFeature)sketch).Select2(false,0), "无法选择重建草图。");
        // Always extrude towards the sketch normal, including on an offset plane.
        double start = sign > 0 ? section.LowMm : -section.HighMm;
        double depth = Mm(section.HighMm-section.LowMm);
        int condition = Math.Abs(start) < 1e-8 ? 0 : (int)swStartConditions_e.swStartOffset;
        var feature = Required<IFeature>(cut ?
            doc.FeatureManager.FeatureCut4(true,false,false,
                (int)(blindMm.HasValue ? swEndConditions_e.swEndCondBlind : swEndConditions_e.swEndCondThroughAll),0,
                Mm(blindMm ?? 0),0,false,false,false,false,0,0,false,false,false,false,false,true,true,false,false,false,0,0,false,false) :
            doc.FeatureManager.FeatureExtrusion3(true,false,false,0,0,depth,0,false,false,false,false,0,0,false,
                false,false,false,true,true,true,condition,Mm(Math.Abs(start)),start < 0), cut ? "重建通孔" : "重建拉伸");
        doc.ClearSelection2(true);
        Need(doc.ForceRebuild3(false) && feature.GetErrorCode2(out _) == 0, "特征重建失败。");
        return feature;
    }

    object ReconstructExtrusion(string? document, string? path, bool confirm)
    {
        Need(confirm && (document == null) != (path == null), "reconstruct 需要 confirm=true，document 和 path 二选一。");
        Need(RunningCommandInfo() == null, "请在空闲会话中重建。");
        var prior = Items(App.GetDocuments()).OfType<IModelDoc2>().ToArray();
        var active = App.ActiveDoc as IModelDoc2;
        if (path != null)
        {
            path = Absolute(path);
            Need(!path.StartsWith(@"\\") && File.Exists(path) && Path.GetExtension(path).ToLowerInvariant() is ".x_t" or ".x_b",
                "path 需要本地 Parasolid .x_t 或 .x_b 文件。");
            Need(!prior.Any(d => string.Equals(Path.GetFileNameWithoutExtension(d.GetTitle()),Path.GetFileNameWithoutExtension(path),
                StringComparison.OrdinalIgnoreCase)), "已有同名文档，请避免重用。");
        }
        if (document != null) Document(document);
        VerifyCurrentSession();
        return WithCamGuard(() =>
        {
            string? imported = null, created = null;
            bool complete = false;
            try
            {
                IModelDoc2 source;
                if (path != null)
                {
                    int error = 0;
                    source = Required<IModelDoc2>(App.LoadFile4(path,"r",null,ref error), "导入 Parasolid");
                    Need(!prior.Any(d => Same(d,source)), "拒绝复用已打开的文档。");
                    RequireVisibleDocument(source);
                    imported = Ref(source);
                    ownedDocuments.Add(imported);
                    Need(error == 0 && Same(source,App.ActiveDoc), $"导入失败或没有激活，错误 {error}。");
                }
                else source = Document(document!);
                var body = SingleReconstructionBody(source);
                var before = MeasureBody(body);
                var revolution = RecognizeTurning(body,before);
                var plate = revolution == null ? RecognizeBoredPlate(body,before) : null;
                TurningProfile[] revolvedCuts = plate?.Cuts ?? [];
                Level[] levels = revolution != null ? [] :
                    plate != null ? [new(plate.Section)] : RecognizeLayers(body,before);
                int axis = revolution?.Axis ?? levels[0].Section.Axis;
                CornerFinish[] finishes = [];
                if (levels.Length == 1 && levels[0].BlindDepthMm == null)
                {
                    var (section,restored) = RestoreCorners(levels[0].Section,before.BoxMm);
                    levels[0] = new(section);
                    finishes = restored;
                }
                var template = App.GetDocumentTemplate(1,"",0,0,0);
                Need(File.Exists(template), "未找到零件模板。");
                VerifyCurrentSession();
                var doc = Required<IModelDoc2>(App.NewDocument(template,0,0,0), "新建重建零件");
                Need(!Same(source,doc) && !prior.Any(d => Same(d,doc)), "未获得独立工作零件。");
                RequireVisibleDocument(doc);
                created = Ref(doc);
                ownedDocuments.Add(created);
                Need(Items(((IPartDoc)doc).GetBodies2(-1,false)).Length == 0, "零件模板已包含几何体。");
                int expected = finishes.Length;
                if (revolution != null)
                {
                    RebuildTurning(doc,created,revolution);
                    expected++;
                }
                foreach (var level in levels)
                {
                    var profile = level.Section;
                    RebuildSection(doc,created,profile,null);
                    expected++;
                    if (profile.Loops.Length <= 1) continue;
                    var endFace = Items(SingleReconstructionBody(doc).GetFaces()).OfType<IFace2>()
                        .Single(f => f.Normal is double[] { Length: >= 3 } n && n[axis] > .999999999 &&
                            Math.Abs(((double[])((ISurface)f.GetSurface()).PlaneParams)[axis+3]*1000-profile.HighMm) < 1e-5);
                    RebuildSection(doc,created,profile,endFace,level.BlindDepthMm);
                    expected++;
                }
                foreach (var cut in revolvedCuts)
                {
                    RebuildTurning(doc,created,cut,true);
                    expected++;
                }
                foreach (var finish in finishes) RestoreEdge(doc,created,levels[0].Section,finish);
                var result = SingleReconstructionBody(doc);
                var after = MeasureBody(result);
                int allocated = 0, released = 0;
                Need(TryIntersectTempBodiesMm3(body,result,before.VolumeMm3,after.VolumeMm3,
                    out double overlapMm3,ref allocated,ref released) && allocated == released, "布尔交集核验失败。");
                double differenceMm3 = before.VolumeMm3+after.VolumeMm3-2*overlapMm3;
                double boxDeltaMm = before.BoxMm.Zip(after.BoxMm,(a,b) => Math.Abs(a-b)).Max();
                var features = RecognizedNodes(doc);
                Need(features.Length == expected && !PartNodes(doc).Any(IsImported) &&
                    PartNodes(doc).Where(IsResultFeature).All(f => f.GetErrorCode2(out _) == 0) &&
                    Math.Abs(differenceMm3) <= Math.Max(1e-6,before.VolumeMm3*1e-7) && boxDeltaMm <= 1e-5 &&
                    Math.Abs(before.AreaMm2-after.AreaMm2) <= Math.Max(1e-6,before.AreaMm2*1e-7),
                    $"重建未通过几何核验，体积对称差 {differenceMm3:G8} mm³，包围盒差 {boxDeltaMm:G8} mm。");
                Document(created);
                if (imported != null)
                {
                    // Closing a non-active Parasolid import can reactivate a
                    // previous document in SW. Restore only our new result.
                    Close(imported,true);
                    imported = null;
                    if (!Same(doc,App.ActiveDoc)) Activate(created);
                }
                Document(created);
                complete = true;
                return new { action = "reconstruct", engine = revolution == null ? "brep_extrusion" : "brep_revolution",
                    nativeFeatureWorks = false, document = created, sourceDocument = document, path, features,
                    axis = "xyz"[axis].ToString(), depthMm = before.BoxMm[axis+3]-before.BoxMm[axis], finishes, revolution, revolvedCuts,
                    throughProfiles = levels.Where(l => l.BlindDepthMm == null).Sum(l => l.Section.Loops.Length-1)
                        + revolvedCuts.Count(c => c.ThroughBore),
                    layers = levels.Select(l => new { l.Section.LowMm,l.Section.HighMm,
                        cutProfiles = l.Section.Loops.Length-1,l.BlindDepthMm }).ToArray(), before, after,
                    overlapMm3, differenceMm3, boxDeltaMm, verified = true, saved = false };
            }
            finally
            {
                if (!complete)
                {
                    try { if (created != null) Close(created,true); }
                    finally
                    {
                        try { if (imported != null) Close(imported,true); }
                        finally
                        {
                            if (active != null && !Same(active,App.ActiveDoc) && Items(App.GetDocuments()).Any(o => Same(o,active)))
                                Activate(Ref(active));
                        }
                    }
                }
            }
        });
    }
}
