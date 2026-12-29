using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // Use a section strictly inside the interval. Contact with a step face
    // would make the cut ambiguous. All B-Rep operations use disposable copies.
    SectionLoop[] SliceLoops(IBody2 body, double[] box, int axis, double at)
    {
        double extent = 2*Enumerable.Range(0,3).Max(i => box[i+3]-box[i])+2;
        double[] dims = [Mm((box[0]+box[3])/2),Mm((box[1]+box[4])/2),Mm((box[2]+box[5])/2),
            0,0,0,Mm(extent),Mm(extent),Mm(extent)];
        dims[axis] = Mm(at);
        dims[axis+3] = 1;
        IBody2? clip = null, copy = null;
        IBody2[] pieces = [];
        try
        {
            clip = Required<IBody2>(((IModeler)App.GetModeler()).CreateBodyFromBox3(dims),"创建临时截面体");
            copy = Required<IBody2>(body.Copy2(false),"复制待截实体");
            var result = copy.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT,clip,out int code);
            pieces = Items(result).OfType<IBody2>().ToArray();
            Need(code == 0 && pieces.Length == 1, "分层截面必须连续，不能分叉。");
            var caps = Items(pieces[0].GetFaces()).OfType<IFace2>().Where(face =>
            {
                var s = (ISurface)face.GetSurface();
                if (!s.IsPlane()) return false;
                var p = (double[])s.PlaneParams;
                return Math.Abs(p[axis]) > 1-1e-10 && Math.Abs(p[axis+3]*1000-at) < 1e-5;
            }).ToArray();
            Need(caps.Length == 1,"每层需要一个连通的外轮廓。");
            var loops = Items(caps[0].GetLoops()).Cast<ILoop2>().Select(ReadSectionLoop).ToArray();
            Need(loops.Count(l => l.Outer) == 1, "分层截面外轮廓数量错误。");
            return loops;
        }
        finally
        {
            foreach (var p in pieces) SafeReleaseTempBody(p,body,body);
            SafeReleaseTempBody(clip,body,body);
            SafeReleaseTempBody(copy,body,body);
        }
    }

    static bool SameOuter(ExtrusionSection a, ExtrusionSection b)
    {
        // Merging is only an optimization. Leave arc profiles as separate levels.
        var left = a.Loops.Single(l => l.Outer).Edges;
        var right = b.Loops.Single(l => l.Outer).Edges;
        bool SamePoint(double[] p,double[] q) =>
            Enumerable.Range(0,3).All(i => i == a.Axis || Math.Abs(p[i]-q[i]) < 1e-10);
        return left.Length == right.Length && left.All(e => e.Axis == null &&
            right.Any(f => f.Axis == null && Math.Abs(e.Radius-f.Radius) < 1e-10 &&
            (e.End == null && f.End == null && SamePoint(e.Start,f.Start) ||
             e.End != null && f.End != null && (SamePoint(e.Start,f.Start) && SamePoint(e.End,f.End) ||
             SamePoint(e.Start,f.End) && SamePoint(e.End,f.Start)))));
    }

    sealed record Level(ExtrusionSection Section, double? BlindDepthMm = null);
    Level[] RecognizeLayers(IBody2 body, BodyMetrics metrics)
    {
        var simple = RecognizeSection(body,metrics);
        if (simple != null) return [new(simple)];
        var box = metrics.BoxMm;
        var surfaces = Items(body.GetFaces()).Cast<IFace2>().Select(f => (ISurface)f.GetSurface()).ToArray();
        var planes = surfaces.Where(s => s.IsPlane()).Select(s => (double[])s.PlaneParams).ToArray();
        var cylinders = surfaces.Where(s => s.IsCylinder()).Select(s => (double[])s.CylinderParams).ToArray();
        foreach (int axis in new[] {2,1,0}.OrderBy(i => box[i+3]-box[i]))
        {
            if (cylinders.Any(p => Math.Abs(p[3+axis]) < 1-1e-10) ||
                planes.Any(p => Math.Abs(p[axis]) is > 1e-9 and < .9999999999)) continue;
            var levels = new List<double>();
            foreach (double z in planes.Where(p => Math.Abs(p[axis]) > 1-1e-10).Select(p => p[axis+3]*1000).Order())
                if (levels.Count == 0 || z-levels[^1] > 1e-6) levels.Add(z);
            if (levels.Count is < 3 or > 17 || Math.Abs(levels[0]-box[axis]) > 1e-5 ||
                Math.Abs(levels[^1]-box[axis+3]) > 1e-5) continue;
            var layers = new List<Level>();
            int edges = 0;
            for (int i=1; i<levels.Count; i++)
            {
                double low = levels[i-1], high = levels[i];
                Need(high-low >= .001,"分层厚度不足 0.001 mm。");
                var loops = SliceLoops(body,box,axis,(low+high)/2);
                edges += loops.Sum(l => l.Edges.Length);
                Need(edges <= 1000,"分层截面边总数不能超过 1000。");
                var section = new ExtrusionSection(axis,low,high,loops);
                double? cut = loops.Length > 1 ? high-low : null;
                if (layers.Count > 0 && layers[^1].Section.Loops.Length == 1 && SameOuter(layers[^1].Section,section))
                {
                    section = section with {LowMm = layers[^1].Section.LowMm};
                    layers.RemoveAt(layers.Count-1);
                }
                layers.Add(new(section,cut));
            }
            return layers.ToArray();
        }
        throw new ArgumentException("未识别到单向等截面或分层拉伸，拔模和交叉孔不适用。");
    }

    sealed record CornerFinish(string Kind, double WidthMm, double[] VertexMm);
    // Convert a rectangular profile with truncated corners back to a base
    // rectangle plus editable longitudinal edge features. Require all four
    // box sides, two equal setbacks, and for a radius its actual arc center.
    static (ExtrusionSection,CornerFinish[]) RestoreCorners(ExtrusionSection section, double[] box)
    {
        int z = section.Axis, x = (z+1)%3, y = (z+2)%3;
        var outer = section.Loops.Single(l => l.Outer);
        var list = new List<CornerFinish>();
        var sides = new HashSet<int>();
        (ExtrusionSection,CornerFinish[]) No() => (section, []);
        if (outer.Edges.Length is < 5 or > 8) return No();
        int Side(double[] p,int i) => Math.Abs(p[i]*1000-box[i]) < 1e-6 ? i :
            Math.Abs(p[i]*1000-box[i+3]) < 1e-6 ? i+3 : -1;
        foreach (var edge in outer.Edges)
        {
            if (edge.End == null) return No();
            var a = edge.Start; var b = edge.End;
            if (edge.Axis == null)
            {
                int side = Side(a,x);
                if (side >= 0 && side == Side(b,x)) { sides.Add(side); continue; }
                side = Side(a,y);
                if (side >= 0 && side == Side(b,y)) { sides.Add(side); continue; }
            }
            if (Side(a,x) < 0) (a,b) = (b,a);
            int i = Side(a,x), j = Side(b,y);
            if (i < 0 || j < 0) return No();
            double width = Math.Abs(a[x]-b[x])*1000;
            if (width < .001 || Math.Abs(Math.Abs(a[y]-b[y])*1000-width) > 1e-6) return No();
            if (edge.Center != null && (Math.Abs(edge.Center[x]-b[x]) > 1e-9 ||
                Math.Abs(edge.Center[y]-a[y]) > 1e-9 || Math.Abs(edge.Radius*1000-width) > 1e-6)) return No();
            double[] at = new double[3];
            at[x]=box[i]; at[y]=box[j]; at[z]=section.LowMm;
            list.Add(new(edge.Axis == null ? "chamfer" : "fillet",width,at));
        }
        if (sides.Count != 4 || list.Count is < 1 or > 4 || list.Count+4 != outer.Edges.Length) return No();
        double[] Corner(int i)
        {
            var point = new double[3];
            point[x] = Mm(box[x+(i is 1 or 2 ? 3 : 0)]);
            point[y] = Mm(box[y+(i >= 2 ? 3 : 0)]);
            point[z] = Mm(section.LowMm);
            return point;
        }
        var rect = new SectionLoop(true,Enumerable.Range(0,4).Select(i => new SectionEdge(Corner(i),Corner((i+1)%4))).ToArray());
        return (section with { Loops = [rect,..section.Loops.Where(l => !l.Outer)] },list.ToArray());
    }

    void RestoreEdge(IModelDoc2 doc,string id,ExtrusionSection section,CornerFinish finish)
    {
        int axis = section.Axis;
        bool Match(IVertex? vertex)
        {
            if (vertex == null) return false;
            var p = (double[])vertex.GetPoint();
            return Enumerable.Range(0,3).All(i => i == axis || Math.Abs(p[i]*1000-finish.VertexMm[i]) < 1e-5);
        }
        var edge = Items(SingleReconstructionBody(doc).GetEdges()).OfType<IEdge>().Single(e =>
            ((ICurve)e.GetCurve()).IsLine() && Match(e.GetStartVertex() as IVertex) && Match(e.GetEndVertex() as IVertex));
        string handle = Ref(edge,id);
        if (finish.Kind == "fillet") Fillet(id,[handle],finish.WidthMm,null);
        else Chamfer(id,[handle],finish.WidthMm,45,null);
        Need(doc.ForceRebuild3(false),"边缘特征重建失败。");
    }
}
