using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // 这是显式的解析构造模式，不冒充 SOLIDWORKS 的 Blend/Sweep 插值。
    // 所有识别均读取实际草图；从不读取测试预期体积，也不拟合/缩放结果来补偿误差。
    const double GuidedGeometryTolerance = 1e-10; // m，严于 1e-6 mm 的边界验收
    const string GuidedContractProperty = "SolidworksMcp.AnalyticGuided.v1";
    readonly record struct GPoint(double X, double Y, double Z)
    {
        public static GPoint operator +(GPoint a, GPoint b) => new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
        public static GPoint operator -(GPoint a, GPoint b) => new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        public static GPoint operator *(GPoint a, double b) => new(a.X*b,a.Y*b,a.Z*b);
        public double Dot(GPoint b) => X*b.X+Y*b.Y+Z*b.Z;
        [System.Text.Json.Serialization.JsonIgnore] public double Length => Math.Sqrt(Dot(this));
        [System.Text.Json.Serialization.JsonIgnore] public GPoint Normalized => this * (1/Length);
        [System.Text.Json.Serialization.JsonIgnore] public double[] Array => [X,Y,Z];
    }
    sealed record GCurve(ISketchSegment? Segment, int Kind, GPoint A, GPoint B, GPoint Center, GPoint Normal, double Radius, double Length, bool Circle);
    sealed record GSketch(IFeature Feature, ISketch Sketch, GPoint Origin, GPoint Normal, object Support, GCurve[] Curves);
    sealed record GPlan(string Kind, object Support, object? End, bool Reverse, GCurve[] Project, GCurve[] Boundary);
    sealed record GuidedContract(string Kind, string[] Profiles, string[] Guides, string? Path, string Feature, string Helper, string NativeType);
    sealed record GuidedContractStatus(string Name, string Kind, bool Valid, string? Error);

    static bool GNear(GPoint a, GPoint b) => (a-b).Length <= GuidedGeometryTolerance;
    static bool GParallel(GPoint a, GPoint b) => Math.Abs(Math.Abs(a.Dot(b))-1) < 1e-10;
    static GPoint GTransform(double[] p, in AffineTransform3D transform)
    {
        var a = transform.TransformPoint(p[0], p[1], p[2]);
        return new(a[0], a[1], a[2]);
    }
    static AffineTransform3D ReadAffineTransform(IMathTransform transform) =>
        AffineTransform3D.FromSwArrayData((double[])transform.ArrayData);
    GSketch GRead(IFeature feature)
    {
        var sk = Required<ISketch>(feature.GetSpecificFeature2(), "解析输入草图");
        Need(sk.GetConstrainedStatus()==3, $"解析输入 {feature.Name} 必须完全约束。");
        var transform = ReadAffineTransform((IMathTransform)sk.ModelToSketchTransform.Inverse());
        GPoint At(ISketchPoint p) => GTransform([p.X,p.Y,p.Z], in transform);
        var o = GTransform([0,0,0], in transform); var n = (GTransform([0,0,1], in transform)-o).Normalized;
        int referenceType = 0; var support = sk.GetReferenceEntity(ref referenceType);
        Need(support is IFeature or IEntity, "解析模式仅接受有平面/平面面支撑的二维草图。");
        var curves = new List<GCurve>();
        foreach (ISketchSegment seg in Items(sk.GetSketchSegments()))
        {
            if (seg.ConstructionGeometry) continue;
            if (seg is ISketchLine line)
                curves.Add(new(seg,0,At((ISketchPoint)line.GetStartPoint2()),At((ISketchPoint)line.GetEndPoint2()),default,n,0,seg.GetLength(),false));
            else if (seg is ISketchArc arc)
                curves.Add(new(seg,1,At((ISketchPoint)arc.GetStartPoint2()),At((ISketchPoint)arc.GetEndPoint2()),At((ISketchPoint)arc.GetCenterPoint2()),n,arc.GetRadius(),seg.GetLength(),arc.IsCircle()!=0));
            else throw new InvalidOperationException("解析模式只接受直线、精确圆和圆弧，不接受样条拟合替代。");
        }
        Need(curves.Count is > 0 and <= 4, "解析输入草图必须含 1..4 条非构造曲线。");
        return new(feature,sk,o,n,support,curves.ToArray());
    }
    static GPoint[] GVertices(GSketch s)
    {
        Need(s.Curves.Length==4 && s.Curves.All(c=>c.Kind==0), "解析放样的截面必须是四条直线组成的矩形。");
        var points = new List<GPoint>();
        foreach(var p in s.Curves.SelectMany(c=>new[]{c.A,c.B})) if(!points.Any(q=>GNear(p,q))) points.Add(p);
        Need(points.Count==4, "截面必须闭合且无重复边。");
        foreach(var p in points)
        {
            var edges=s.Curves.Where(c=>GNear(p,c.A)||GNear(p,c.B)).ToArray();
            Need(edges.Length==2 && Math.Abs((edges[0].B-edges[0].A).Normalized.Dot((edges[1].B-edges[1].A).Normalized))<1e-10, "截面必须具有四个直角。");
        }
        return points.ToArray();
    }
    static bool GSame(GCurve a,GCurve b)
    {
        if(a.Kind!=b.Kind||a.Circle!=b.Circle||Math.Abs(a.Length-b.Length)>GuidedGeometryTolerance) return false;
        if(a.Kind==1 && (!GNear(a.Center,b.Center)||Math.Abs(a.Radius-b.Radius)>GuidedGeometryTolerance||!GParallel(a.Normal,b.Normal))) return false;
        return a.Circle || (GNear(a.A,b.A)&&GNear(a.B,b.B)) || (GNear(a.A,b.B)&&GNear(a.B,b.A));
    }
    static GCurve GLine(GPoint a,GPoint b) => new(null,0,a,b,default,default,0,(a-b).Length,false);

    GPlan GRecognize(string kind,IFeature[] profiles,IFeature[] guides,IFeature? path)
    {
        var ps=profiles.Select(GRead).ToArray();var gs=guides.Select(GRead).ToArray();
        Need(gs.All(g=>g.Curves.Length==1), "每条解析导引必须独占一个草图。");
        var gc=gs.Select(g=>g.Curves[0]).ToArray();
        if(kind=="arc_revolution")
        {
            Need(ps.Length==1&&gs.Length==1&&path!=null,"解析扫描需要一个圆截面、一条直线路径和一条圆弧导引。");
            var p=ps[0];var q=GRead(path!);
            Need(p.Curves.Length==1&&p.Curves[0].Circle&&q.Curves.Length==1&&q.Curves[0].Kind==0&&gc[0].Kind==1&&!gc[0].Circle,"解析扫描只支持圆截面、直线路径和圆弧导引。");
            var circle=p.Curves[0];var axis=q.Curves[0];var arc=gc[0];
            if(!GNear(axis.A,circle.Center)) axis=axis with { A=axis.B,B=axis.A };
            var z=(axis.B-axis.A).Normalized;double h=axis.Length;
            Need(GNear(axis.A,circle.Center)&&GParallel(z,p.Normal)&&Math.Abs(z.Dot(gs[0].Normal))<1e-10,"路径必须从圆心开始、垂直截面并位于导引平面。");
            if(Math.Abs((arc.A-axis.A).Dot(z))>GuidedGeometryTolerance) arc=arc with { A=arc.B,B=arc.A };
            var radial=arc.Center-axis.A;double major=radial.Length;var x=radial.Normalized;
            Need(major>arc.Radius&&h>0&&h<arc.Radius&&Math.Abs(radial.Dot(z))<=GuidedGeometryTolerance,"解析圆弧必须是无自交的内侧圆环母线，轴向跨度小于导引半径。");
            Need(GNear(arc.A,axis.A+x*(major-arc.Radius))&&Math.Abs(circle.Radius-(major-arc.Radius))<=GuidedGeometryTolerance,
                "圆截面必须与圆弧导引起点一致（可使用 Pierce 驱动）。");
            Need(GNear(arc.B,axis.B+x*(major-Math.Sqrt(arc.Radius*arc.Radius-h*h)))&&Math.Abs(arc.Length-arc.Radius*Math.Asin(h/arc.Radius))<=GuidedGeometryTolerance,
                "导引端点、圆弧分支或路径长度不满足解析旋转条件。");
            Need(Math.Abs((axis.A-gs[0].Origin).Dot(gs[0].Normal))<=GuidedGeometryTolerance,"轴线不在导引平面内。");
            return new(kind,gs[0].Support,null,false,[arc,axis],[arc,axis,GLine(axis.A,arc.A),GLine(axis.B,arc.B)]);
        }
        Need(gs.Length==4, "解析放样需要四条导引。");
        var vertices=ps.Select(GVertices).ToArray();
        var normal=gs[0].Normal;var origin=gs[0].Origin;
        Need(gs.All(g=>GParallel(g.Normal,normal)),"解析导引所在平面必须平行。");
        var near=Enumerable.Range(0,4).Where(i=>Math.Abs((gs[i].Origin-origin).Dot(normal))<=GuidedGeometryTolerance).ToArray();
        var far=Enumerable.Range(0,4).Except(near).ToArray();
        Need(near.Length==2&&far.Length==2,"四条导引必须位于两个不同平面，每面两条。");
        double depth=(gs[far[0]].Origin-origin).Dot(normal);var shift=normal*depth;
        Need(Math.Abs(depth)>GuidedGeometryTolerance&&Math.Abs((gs[far[1]].Origin-origin).Dot(normal)-depth)<=GuidedGeometryTolerance,"导引终止平面不一致。");
        foreach(int i in near)
        {
            var translated=gc[i] with { A=gc[i].A+shift,B=gc[i].B+shift,Center=gc[i].Center+shift };
            Need(far.Count(j=>GSame(translated,gc[j]))==1,"两侧导引不是一一对应的精确平移，不能按解析拉伸求解。");
        }
        if(kind=="arc_translation")
        {
            Need(ps.Length==2&&gc.All(c=>c.Kind==1&&!c.Circle),"开口解析放样需要两个矩形截面和四条圆弧导引。");
            Need(GParallel(ps[0].Normal,ps[1].Normal)&&Math.Abs(ps[0].Normal.Dot(normal))<1e-10,"两个截面必须平行且垂直导引平面。");
            var all=vertices.SelectMany(v=>v).ToArray();
            Need(all.All(p=>gc.Count(c=>GNear(c.A,p)||GNear(c.B,p))==1)&&gc.All(c=>vertices.All(v=>v.Count(p=>GNear(c.A,p)||GNear(c.B,p))==1)),"每条导引必须精确连接两个截面的对应顶点。");
            var caps=ps.Select(p=>p.Curves.Where(c=>Math.Abs((c.A-origin).Dot(normal))<=GuidedGeometryTolerance&&Math.Abs((c.B-origin).Dot(normal))<=GuidedGeometryTolerance).ToArray()).ToArray();
            Need(caps.All(c=>c.Length==1),"无法从全部截面确定唯一封口边。");
            var boundary=near.Select(i=>gc[i]).Concat(caps.Select(c=>c[0])).ToArray();
            return new(kind,gs[near[0]].Support,gs[far[0]].Support,depth<0,boundary,boundary);
        }
        Need(kind=="annular_translation"&&ps.Length>=3&&gc.All(c=>c.Circle),"闭合解析放样需要至少三个径向矩形和四条整圆导引。");
        var baseCurves=near.Select(i=>gc[i]).OrderBy(c=>c.Radius).ToArray();var center=baseCurves[0].Center;
        double inner=baseCurves[0].Radius,outer=baseCurves[1].Radius;
        Need(outer-inner>GuidedGeometryTolerance&&GNear(center,baseCurves[1].Center),"圆环的内外圆必须同心且半径不同。");
        var directions=new List<GPoint>();
        foreach(var v in vertices)
        {
            GPoint? direction=null;var hits=new HashSet<(int,int)>();
            foreach(var point in v)
            {
                double z=(point-center).Dot(normal);int end=Math.Abs(z)<GuidedGeometryTolerance?0:Math.Abs(z-depth)<GuidedGeometryTolerance?1:-1;
                var r=point-center-normal*z;int radius=Math.Abs(r.Length-inner)<GuidedGeometryTolerance?0:Math.Abs(r.Length-outer)<GuidedGeometryTolerance?1:-1;
                Need(end>=0&&radius>=0&&hits.Add((end,radius)),"闭合截面必须完整连接上下内外四圆。");
                direction??=r.Normalized;Need(GNear(direction.Value,r.Normalized),"闭合截面必须为同一径向的矩形。");
            }
            Need(!directions.Any(x=>GNear(x,direction!.Value)),"闭合截面的方位不得重复。");directions.Add(direction!.Value);
        }
        return new(kind,gs[near[0]].Support,gs[far[0]].Support,depth<0,baseCurves,baseCurves);
    }

    object AnalyticGuided(string document,string[] profiles,string[] guides,string? path,bool closed,string? name)
    {
        var d=FeaturePart(document);
        Need(Items(((IPartDoc)d).GetBodies2(-1,false)).Length==0,"解析导引模式目前只创建零件的首个实体；后续可追加常规加工特征。");
        string kind=path!=null?"arc_revolution":closed?"annular_translation":"arc_translation";
        var plan=GRecognize(kind,profiles.Select(p=>SketchFeature(document,p)).ToArray(),guides.Select(g=>SketchFeature(document,g)).ToArray(),path==null?null:SketchFeature(document,path));
        var sm=d.SketchManager;bool add=sm.AddToDB;IFeature? helper=null;IFeature? result=null;
        bool enteredSketch = false;
        Exception? primaryError = null;
        try
        {
            Select(document,[Ref(plan.Support,document)],0,false);sm.InsertSketch(true);
            enteredSketch = sm.ActiveSketch != null;
            var sk=Required<ISketch>(sm.ActiveSketch,"解析构造草图");helper=Required<IFeature>(sk,"解析构造草图特征");
            Select(document,plan.Project.Select(c=>Ref(c.Segment!,document)).ToArray(),0,false);
            Need(sm.SketchUseEdge3(false,false),"源曲线转换失败；请检查已创建的辅助草图。");
            ISketchLine? axis=null;
            if(kind=="arc_revolution")
            {
                var segs=Items(sk.GetSketchSegments());axis=segs.OfType<ISketchLine>().Single();var arc=segs.OfType<ISketchArc>().Single();
                var ends=new[]{(ISketchPoint)axis.GetStartPoint2(),(ISketchPoint)axis.GetEndPoint2(),(ISketchPoint)arc.GetStartPoint2(),(ISketchPoint)arc.GetEndPoint2()};
                var toModel = ReadAffineTransform((IMathTransform)sk.ModelToSketchTransform.Inverse());
                foreach(var bridge in plan.Boundary.Skip(2))
                {
                    var a=ends.Single(p=>GNear(GTransform([p.X,p.Y,p.Z], in toModel),bridge.A));
                    var b=ends.Single(p=>GNear(GTransform([p.X,p.Y,p.Z], in toModel),bridge.B));
                    sm.AddToDB=true;var line=(ISketchLine)sm.CreateLine(a.X,a.Y,a.Z,b.X,b.Y,b.Z);sm.AddToDB=add;
                    foreach(var pair in new[]{((ISketchPoint)line.GetStartPoint2(),a),((ISketchPoint)line.GetEndPoint2(),b)})
                    { Select(document,[Ref(pair.Item1,document),Ref(pair.Item2,document)],0,false);d.SketchAddConstraints("sgCOINCIDENT"); }
                }
            }
            Need(sk.GetConstrainedStatus()==3,"辅助草图必须通过源引用完全定义，拒绝添加独立补偿尺寸。");
            sm.InsertSketch(true);
            enteredSketch = sm.ActiveSketch != null;
            helper.Name=(name??"解析导引")+"_关联截面";
            Select(document,[Ref(helper,document)],0,false);
            if(kind=="arc_revolution")
            {
                Select(document,[Ref(axis!,document)],4,true);
                result=Required<IFeature>(d.FeatureManager.FeatureRevolve2(true,true,false,false,false,false,0,0,2*Math.PI,0,false,false,0,0,0,0,0,true,true,true),"解析圆弧旋转");
            }
            else
            {
                Select(document,[Ref(plan.End!,document)],1,true);
                result=Required<IFeature>(d.FeatureManager.FeatureExtrusion3(true,false,plan.Reverse,4,0,0,0,false,false,false,false,0,0,false,false,false,false,true,false,true,0,0,false),"解析导引至面拉伸");
            }
            result.Name=name??"解析导引实体";d.ClearSelection2(true);
            var contracts=GContracts(d);
            contracts.Add(new(kind,profiles.Select(p=>GPersist(d,Resolve(p))).ToArray(),guides.Select(g=>GPersist(d,Resolve(g))).ToArray(),path==null?null:GPersist(d,Resolve(path)),GPersist(d,result),GPersist(d,helper),result.GetTypeName2()));
            string json=JsonSerializer.Serialize(contracts);
            d.Extension.CustomPropertyManager[""].Add3(GuidedContractProperty,30,json,2);
            Need(GContractText(d)==json,"解析输入约束记录未完整持久化，不能报告成功。");
            var statuses=CheckAnalyticContracts(d);Need(statuses.All(x=>x.Valid),"解析构造后依赖检查失败："+string.Join("；",statuses.Where(x=>!x.Valid).Select(x=>x.Error)));
            return new { feature=Pack(result,document),features=new[]{Pack(result,document)},helper=Pack(helper,document),name=result.Name,type=result.GetTypeName2(),
                parameters=new { mode="analytic",algorithm=kind,profileCount=profiles.Length,guideCount=guides.Length,closed,inputGeometryVerified=true,nativeInterpolation=false },
                validation=Validate(document),note="显式解析构造：原生关联草图加至面拉伸/旋转。所有输入保留；MCP 重建和保存检查持久化输入条件，不将其称为原生 Blend/Sweep。" };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () =>
            {
                sm.AddToDB = add;
                if (enteredSketch && sm.ActiveSketch != null)
                    sm.InsertSketch(true);
                d.ClearSelection2(true);
            }, "解析导引退出草图/清理状态失败");
        }
    }

    static string GPersist(IModelDoc2 d,object o) => Convert.ToBase64String((byte[])d.Extension.GetPersistReference3(o));
    static bool GSameReference(IModelDoc2 d,object a,object b)
    {
        // GetReferenceEntity/GetEndConditionReference 可返回同一特征的不同 COM 包装。
        // IUnknown 地址不同不代表原生对象不同，使用文档内持久引用判断。
        if(Same(a,b)) return true;
        return d.Extension.GetPersistReference3(a) is byte[] x && x.Length>0 &&
            d.Extension.GetPersistReference3(b) is byte[] y && x.SequenceEqual(y);
    }
    static IFeature GResolve(IModelDoc2 d,string id)
    {
        var o=d.Extension.GetObjectByPersistReference3(Convert.FromBase64String(id),out int error);
        Need(error==0&&o is IFeature,"解析输入/构造特征的持久引用失效。");return (IFeature)o;
    }
    static string GContractText(IModelDoc2 d)
    {
        d.Extension.CustomPropertyManager[""].Get6(GuidedContractProperty,false,out string text,out _,out _,out _);return text??"";
    }
    static List<GuidedContract> GContracts(IModelDoc2 d)
    {
        string text=GContractText(d);return text.Length==0?[]:JsonSerializer.Deserialize<List<GuidedContract>>(text)??throw new InvalidOperationException("解析输入记录损坏。");
    }
    GuidedContractStatus[] CheckAnalyticContracts(IModelDoc2 d)
    {
        if(d is not IPartDoc) return [];
        var result=new List<GuidedContractStatus>();List<GuidedContract> contracts;
        try { contracts=GContracts(d); } catch(Exception e) { return [new(GuidedContractProperty,"unknown",false,e.Message)]; }
        foreach(var c in contracts)
        {
            string name=c.Kind;
            try
            {
                var feature=GResolve(d,c.Feature);name=feature.Name;
                Need(feature.GetTypeName2()==c.NativeType&&!Items(feature.IsSuppressed2(1,null)).Cast<bool>().Any(v=>v),"解析结果特征被替换或抑制。");
                var plan=GRecognize(c.Kind,c.Profiles.Select(p=>GResolve(d,p)).ToArray(),c.Guides.Select(g=>GResolve(d,g)).ToArray(),c.Path==null?null:GResolve(d,c.Path));
                var helperFeature=GResolve(d,c.Helper);var helper=GRead(helperFeature);
                Need(Items(feature.GetParents()).Any(p=>GSameReference(d,p,helperFeature)),"解析结果已不再引用原关联截面。");
                Need(helper.Curves.Length==plan.Boundary.Length&&helper.Curves.All(a=>plan.Boundary.Count(b=>GSame(a,b))==1),"关联截面与当前输入不一致；请修复依赖后重建。");
                if(plan.End!=null)
                {
                    var def=Required<IExtrudeFeatureData2>(feature.GetDefinition(),"解析拉伸定义");Need(def.AccessSelections(d,null),"无法读取解析拉伸引用。");
                    try { Need(def.GetEndCondition(true)==4&&GSameReference(d,def.GetEndConditionReference(true,out _),plan.End)&&def.ReverseDirection==plan.Reverse&&!def.BothDirections&&!def.IsThinFeature()&&def.FromType==0&&!def.GetDraftWhileExtruding(true),"解析拉伸的起止条件、方向或拔模被修改。"); }
                    finally { def.ReleaseSelectionAccess(); }
                }
                else
                {
                    var def=Required<IRevolveFeatureData2>(feature.GetDefinition(),"解析旋转定义");
                    Need(def.AccessSelections(d,null),"无法读取解析旋转引用。");
                    try
                    {
                        var axis=helper.Curves.Single(x=>GSame(x,plan.Project[1]));
                        Need(Math.Abs(def.GetRevolutionAngle(true)-2*Math.PI)<1e-10&&!def.IsThinFeature()&&GSameReference(d,def.Axis,axis.Segment!),"解析旋转必须保持原路径轴线及完整实体 360°。");
                    }
                    finally { def.ReleaseSelectionAccess(); }
                }
                result.Add(new(name,c.Kind,true,null));
            }
            catch(Exception e) { result.Add(new(name,c.Kind,false,e.Message)); }
        }
        return result.ToArray();
    }
}
