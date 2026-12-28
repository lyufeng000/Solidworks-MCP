using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    public object SketchSpline(string document, double[][] controlPointsMm, double[]? knots, bool fixedShape)
    {
        var d=Document(document);var sm=d.SketchManager;
        var sk=Required<ISketch>(sm.ActiveSketch,"活动二维草图");
        Need(!sk.Is3D(),"样条工具目前只接受二维草图。");
        int n=controlPointsMm.Length;
        Need(n is >=4 and <=100,"三次非有理样条需要 4..100 个控制点。");
        Need(controlPointsMm.All(p=>p.Length==2&&p.All(double.IsFinite)),"controlPointsMm 为有限的草图局部 [x,y] 控制点。");
        var points=controlPointsMm.Select(p=>new[]{Mm(p[0]),Mm(p[1]),0.0}).ToArray();
        Need(points.Zip(points.Skip(1),(a,b)=>Math.Sqrt(Math.Pow(a[0]-b[0],2)+Math.Pow(a[1]-b[1],2))).All(x=>x>1e-10),"相邻控制点不得重合。");
        knots??=Enumerable.Repeat(0.0,4).Concat(Enumerable.Range(1,n-4).Select(i=>(double)i/(n-3))).Concat(Enumerable.Repeat(1.0,4)).ToArray();
        Need(knots.Length==n+4&&knots.All(double.IsFinite)&&knots[0]==0&&knots[^1]==1,"knots 长度为控制点数+4，有限且端点为 0、1。");
        Need(knots.Take(4).All(x=>x==0)&&knots.TakeLast(4).All(x=>x==1)&&knots.Skip(4).Take(n-4).All(x=>x>0&&x<1)&&knots.Zip(knots.Skip(1),(a,b)=>a<=b).All(x=>x),"要求端点重复四次的夹持节点向量。");
        Need(knots.Skip(4).Take(n-4).GroupBy(x=>x).All(g=>g.Count()<=3),"内部节点重复次数不能超过三次。");
        var data=(ISplineParamData)sm.CreateSplineParamData();
        data.Dimension=3;data.Order=4;data.ControlPointsCount=n;data.Periodic=0;
        Need(data.SetControlPoints(points.SelectMany(p=>p).ToArray())&&data.SetKnotPoints(knots),"样条参数被 SOLIDWORKS 拒绝。");
        bool oldAddToDb = sm.AddToDB;
        Exception? splineError = null;
        object? rawSegments;
        try
        {
            sm.AddToDB = true;
            rawSegments = sm.CreateSplinesByEqnParams2((SplineParamData)data);
        }
        catch (Exception ex)
        {
            splineError = ex;
            throw;
        }
        finally
        {
            RunCleanup(splineError, () => sm.AddToDB = oldAddToDb, "创建样条后恢复 AddToDB 状态失败");
        }
        var segments=Items(rawSegments);
        Need(segments.Length==1,"样条未返回唯一曲线；请检查当前草图。");
        var seg=Required<ISketchSegment>(segments[0],"样条");
        var curve=(ICurve)seg.GetCurve();curve.GetEndParams(out double lo,out double hi,out bool closed,out bool periodic);
        Need(!closed&&!periodic,"本工具要求开放非周期样条。");
        var breaks=knots.Distinct().ToArray();
        var samples=Enumerable.Range(0,65).Select(i=>(double)i/64).Concat(breaks)
            .Concat(breaks.Zip(breaks.Skip(1),(a,b)=>Enumerable.Range(1,3).Select(i=>a+(b-a)*i/4)).SelectMany(x=>x)).Distinct().Order().ToArray();
        double maximum=0;
        foreach(double t in samples)
        {
            int span=t==1?n-1:Enumerable.Range(3,n-3).First(k=>knots[k]<=t&&t<knots[k+1]);
            var q=points.Skip(span-3).Take(4).Select(p=>p.ToArray()).ToArray();
            for(int r=1;r<=3;r++)for(int j=3;j>=r;j--)
            { int k=span-3+j;double a=(t-knots[k])/(knots[k+4-r]-knots[k]);for(int axis=0;axis<3;axis++)q[j][axis]=(1-a)*q[j-1][axis]+a*q[j][axis]; }
            var actual=(double[])curve.Evaluate2(lo+(hi-lo)*t,0);
            maximum=Math.Max(maximum,Math.Sqrt(Enumerable.Range(0,3).Sum(k=>Math.Pow(actual[k]-q[3][k],2))));
        }
        Need(maximum<=1e-10,"实际样条与控制点定义不一致；已创建曲线需要检查。");
        if(fixedShape)
        {
            Exception? fixError = null;
            try
            {
                Select(document,[Ref(seg,document)],0,false);
                d.SketchAddConstraints("sgFIXED");
            }
            catch (Exception ex)
            {
                fixError = ex;
                throw;
            }
            finally
            {
                RunCleanup(fixError, () => d.ClearSelection2(true), "固定样条后清除选择失败");
            }
        }
        return new { segment=Pack(seg,document),degree=3,controlPointsMm,knots,fixedShape,
            maximumReadbackDeviationMm=maximum*1000,samples=samples.Length,constrainedStatus=sk.GetConstrainedStatus(),
            note="控制多边形定义形状；fixedShape=true 明确固定此输入曲线，不代表其他设计尺寸已约束。" };
    }
}
