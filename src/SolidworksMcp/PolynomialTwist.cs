using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const string TwistProperty="SolidworksMcp.PolynomialTwist.v1";
    sealed record TwistInput(GPoint Origin,GPoint Axis,GPoint[] Corners,double Length);
    sealed record TwistContract(string Profile,string Path,string Feature,double AngleDeg,TwistInput Input,int Spans,double BoundMm);
    sealed record TwistStatus(string Name,bool Valid,string? Error);
    TwistInput ReadTwistInput(IFeature profile,IFeature path)
    {
        var p=GRead(profile);var vertices=GVertices(p);var q=GRead(path);
        Need(q.Curves.Length==1&&q.Curves[0].Kind==0,"多项式扭转要求单一直线路径。");
        var origin=vertices.Aggregate(default(GPoint),(a,b)=>a+b)*.25;var line=q.Curves[0];
        if(GNear(line.B,origin))line=line with { A=line.B,B=line.A };
        var axis=(line.B-line.A).Normalized;
        Need(GNear(line.A,origin)&&GParallel(axis,p.Normal),"路径必须从矩形中心出发并垂直截面。");
        var x=(vertices[0]-origin).Normalized;var y=Cross(axis,x);
        vertices=vertices.OrderBy(v=>Math.Atan2((v-origin).Dot(y),(v-origin).Dot(x))).ToArray();
        return new(origin,axis,vertices,line.Length);
    }
    static bool SameTwistInput(TwistInput a,TwistInput b)=>GNear(a.Origin,b.Origin)&&GNear(a.Axis,b.Axis)&&Math.Abs(a.Length-b.Length)<=1e-12&&
        a.Corners.Length==b.Corners.Length&&a.Corners.All(p=>b.Corners.Any(q=>(p-q).Length<=1e-12));
    static string TwistText(IModelDoc2 d){d.Extension.CustomPropertyManager[""].Get6(TwistProperty,false,out string text,out _,out _,out _);return text??"";}
    TwistStatus[] CheckTwistContracts(IModelDoc2 d)
    {
        if(d is not IPartDoc||TwistText(d).Length==0)return [];
        try
        {
            var c=JsonSerializer.Deserialize<TwistContract>(TwistText(d))??throw new InvalidOperationException("扭转输入记录损坏。");
            var f=GResolve(d,c.Feature);
            Need(f.GetTypeName2()=="BaseBody","受控扭转结果特征类型已改变。");
            Need(!Items(f.IsSuppressed2(1,null)).Cast<bool>().Any(v=>v),"扭转结果被抑制。");
            Need(SameTwistInput(c.Input,ReadTwistInput(GResolve(d,c.Profile),GResolve(d,c.Path))),"扭转源尺寸已变化；此模式是显式生成的实体，需要重新生成，不能保存旧形状冒充更新结果。");
            return [new(f.Name,true,null)];
        }
        catch(Exception e){return [new(TwistProperty,false,e.Message)];}
    }
    object PolynomialTwist(string document,string profile,string path,double angleDeg,string? name)
    {
        var d=FeaturePart(document);var part=(IPartDoc)d;
        Need(Items(part.GetBodies2(-1,false)).Length==0&&TwistText(d).Length==0,"多项式扭转模式只创建首个实体；后续可添加加工特征。修改源输入需在新零件中重新生成。");
        Need(double.IsFinite(angleDeg)&&Math.Abs(angleDeg)>0&&Math.Abs(angleDeg)<=360,"多项式扭转角范围为 [-360,360] 且不能为 0。");
        var input=ReadTwistInput(SketchFeature(document,profile),SketchFeature(document,path));
        double radius=input.Corners.Max(p=>(p-input.Origin).Length),theta=angleDeg*Math.PI/180;
        double area=Cross(input.Corners[1]-input.Corners[0],input.Corners[3]-input.Corners[0]).Length;
        double idealVolumeScale=area*input.Length*1e9;
        // Hermite 插值余项：各分量 <= R*h^4/384；以 sqrt(2)R 保守控制向量误差。
        // 分辨率仅由尺寸及误差预算决定；报告的体积仍由实际 B-rep 积分产生。
        double targetMm=Math.Min(1e-8,1e-6*radius*1000/(8*idealVolumeScale));
        int spans=Math.Max(1,(int)Math.Ceiling(Math.Abs(theta)/Math.Pow(targetMm/1000*384/(Math.Sqrt(2)*radius),.25)));
        Need(spans<=1024,"此尺寸/角度组合超过受控构造上限，不能降低精度自动通过。");
        double boundMm=Math.Sqrt(2)*radius*Math.Pow(theta/spans,4)/384*1000;
        var modeler=(IModeler)App.GetModeler();var sheets=new List<IBody2>();var tempSurfaces=new List<ISurface>();var sewnBodies=new List<object>();IBody2? body=null;
        GPoint Point(GPoint corner,double t)
        {var r=corner-input.Origin;return input.Origin+r*Math.Cos(theta*t)+Cross(input.Axis,r)*Math.Sin(theta*t)+input.Axis*(input.Length*t);}
        GPoint Derivative(GPoint corner,double t)
        {var r=corner-input.Origin;return (r*(-Math.Sin(theta*t))+Cross(input.Axis,r)*Math.Cos(theta*t))*theta+input.Axis*input.Length;}
        var guides=input.Corners.Select(c=>
        {
            var points=new List<GPoint>{Point(c,0)};
            for(int i=0;i<spans;i++){double a=(double)i/spans,b=(double)(i+1)/spans;points.Add(Point(c,a)+Derivative(c,a)*(1.0/(3*spans)));points.Add(Point(c,b)-Derivative(c,b)*(1.0/(3*spans)));points.Add(Point(c,b));}
            return points.ToArray();
        }).ToArray();
        var knots=Enumerable.Repeat(0.0,4).Concat(Enumerable.Range(1,spans-1).SelectMany(i=>Enumerable.Repeat((double)i/spans,3))).Concat(Enumerable.Repeat(1.0,4)).ToArray();
        void Sheet(int ou,int ov,int nu,int nv,double[] uk,double[] vk,GPoint[] points)
        {
            int[] values=[ou,ov,nv,nu,0,0,3,0];var props=new double[4];Buffer.BlockCopy(values,0,props,0,32);
            var surface=Required<ISurface>(modeler.CreateBsplineSurface(props,uk,vk,points.SelectMany(p=>p.Array).ToArray()),"多项式边界面");
            tempSurfaces.Add(surface);
            sheets.Add(Required<IBody2>(modeler.CreateSheetFromSurface(surface,new double[]{0,1,0,1}),"矩形参数域曲面"));
        }
        Exception? primaryError = null;
        try
        {
            for(int i=0;i<4;i++)Sheet(2,4,2,guides[i].Length,[0,0,1,1],knots,guides[i].Zip(guides[(i+1)%4],(a,b)=>new[]{a,b}).SelectMany(x=>x).ToArray());
            foreach(double t in new[]{0.0,1.0})
            {
                var corners=input.Corners.Select(c=>Point(c,t)).ToArray();
                var cap=Required<ISurface>(modeler.CreatePlanarSurface2(corners[0].Array,input.Axis.Array,(corners[1]-corners[0]).Normalized.Array),"扭转平面端盖曲面");
                tempSurfaces.Add(cap);
                sheets.Add(Required<IBody2>(modeler.CreateSheetFromSurface(cap,new double[]{0,(corners[1]-corners[0]).Length,0,(corners[3]-corners[0]).Length}),"扭转平面端盖"));
            }
            int error=0;var sewn=Items(modeler.CreateBodiesFromSheets2(sheets.Select(s=>new DispatchWrapper(s)).ToArray(),0,1e-10,ref error));
            sewnBodies.AddRange(sewn);
            Need(error==0&&sewn.Length==1,"多项式面缝合失败，未创建结果特征。");body=(IBody2)sewn[0];Need(body.GetType()==0,"缝合未形成实体。");
            var integral=PolynomialBoundaryVolume(body);Need(integral!=null,"生成实体未通过独立边界积分检查。");
            var feature=Required<IFeature>(part.CreateFeatureFromBody3(body,false,0),"插入受控扭转实体");feature.Name=name??"多项式扭转实体";
            var contract=new TwistContract(GPersist(d,Resolve(profile)),GPersist(d,Resolve(path)),GPersist(d,feature),angleDeg,input,spans,boundMm);
            string json=JsonSerializer.Serialize(contract);d.Extension.CustomPropertyManager[""].Add3(TwistProperty,30,json,2);Need(TwistText(d)==json,"扭转输入记录未保存。");
            Select(document,[profile,path],0,false);d.BlankSketch();d.ClearSelection2(true);
            return new { feature=Pack(feature,document),name=feature.Name,type=feature.GetTypeName2(),parameters=new {mode="polynomial",twistAngleDeg=angleDeg,spans,interpolationBoundMm=boundMm,nativeInterpolation=false},validation=Validate(document),
                note="显式多项式扭转构造，结果为导入实体；原始矩形与直线路径保留并检查一致性。不是原生 Sweep 特征，源尺寸变化后必须重新生成。" };
        }
        catch (Exception ex) { primaryError = ex; throw; }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "多项式扭转后清除选择失败");
            foreach (var surf in tempSurfaces.Distinct(ReferenceEqualityComparer.Instance)) SafeReleaseCom(surf);
            foreach (var sheet in sheets.Distinct(ReferenceEqualityComparer.Instance)) SafeReleaseCom(sheet);
            foreach (var sb in sewnBodies.Distinct(ReferenceEqualityComparer.Instance))
                if (body == null || !Same(sb, body)) SafeReleaseCom(sb);
            SafeReleaseCom(body);
        }
    }
}
