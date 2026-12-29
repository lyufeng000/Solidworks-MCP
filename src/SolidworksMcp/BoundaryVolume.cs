using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record BoundaryIntegral(double VolumeMm3,double ChangeMm3,int Faces,int Order);
    static GPoint Cross(GPoint a,GPoint b)=>new(a.Y*b.Z-a.Z*b.Y,a.Z*b.X-a.X*b.Z,a.X*b.Y-a.Y*b.X);
    static GPoint Vec(double[] a,int i=0)=>new(a[i],a[i+1],a[i+2]);
    static (double X,double W)[] Gauss(int n)
    {
        var result=new (double,double)[n];
        for(int i=0;i<(n+1)/2;i++)
        {
            double z=Math.Cos(Math.PI*(i+.75)/(n+.5)),derivative=0;
            for(int iter=0;iter<30;iter++)
            { double p0=1,p1=z;for(int k=2;k<=n;k++){double p=((2*k-1)*z*p1-(k-1)*p0)/k;p0=p1;p1=p;}derivative=n*(z*p1-p0)/(z*z-1);double next=z-p1/derivative;if(Math.Abs(next-z)<1e-15){z=next;break;}z=next; }
            double w=2/((1-z*z)*derivative*derivative);result[i]=(-z,w);result[n-1-i]=(z,w);
        }
        return result;
    }
    static double Quad(Func<double,double> f,double a,double b,(double X,double W)[] nodes)=>nodes.Sum(q=>q.W*f((a+b)/2+(b-a)*q.X/2))*(b-a)/2;
    static (int,int) IntPair(double value){long b=BitConverter.DoubleToInt64Bits(value);return ((int)b,(int)(b>>32));}
    sealed record PolyPatch(int Nu,int Nv,int Pu,int Pv,double[] U,double[] V,double[][] Points,double[] Bounds);

    static PolyPatch? RectangularPolynomialPatch(IFace2 face)
    {
        var surface=(ISurface)face.GetSurface();
        // 不把圆柱等周期面转换成近似样条；原有周期面通道继续负责它们。
        if(surface.Identity()!=4006||face.GetLoopCount()!=1) return null;
        var original=(IBSurfParamData)surface.GetBSurfParams3(false,false,surface.Parameterization2(),1e-12,out _);
        if(original.ControlPointDimension!=3||original.UPeriodicity||original.VPeriodicity||original.UOrder is <2 or >4||original.VOrder is <2 or >4)return null;
        face.IGetTrimCurveSize2(1,0);
        var a=(double[])face.GetTrimCurves2(true,false);
        _=face.GetEdges(); // 清除 GetTrimCurves2 的临时边缓冲，不能影响后续拓扑查询。
        int k=0;var (loops,count)=IntPair(a[k++]);if(loops!=1||count!=4)return null;
        k+=(loops+1)/2;var headers=new (int Order,int Dim,int Count)[count];
        for(int i=0;i<count;i++){var (order,periodic)=IntPair(a[k++]);var (dim,n)=IntPair(a[k++]);if(periodic!=0||order!=2||dim!=2||n!=2)return null;headers[i]=(order,dim,n);}
        foreach(var h in headers)k+=h.Order+h.Count;
        var ends=new List<(double U,double V)>();var edges=new List<double[]>();
        foreach(var h in headers){var p=a.Skip(k).Take(4).ToArray();k+=4;edges.Add(p);ends.Add((p[0],p[1]));ends.Add((p[2],p[3]));}
        double u0=ends.Min(p=>p.U),u1=ends.Max(p=>p.U),v0=ends.Min(p=>p.V),v1=ends.Max(p=>p.V);
        if(u1-u0<=1e-14||v1-v0<=1e-14)return null;
        // 四条 SP-curve 必须逐条等于参数矩形的四条边；核对全部系数，不能用稀疏采样代替。
        var sides=new HashSet<int>();
        foreach(var p in edges)
        {
            bool Near(double x,double y)=>Math.Abs(x-y)<=1e-12*Math.Max(1,Math.Max(Math.Abs(x),Math.Abs(y)));
            bool Full(double x,double y,double lo,double hi)=>(Near(x,lo)&&Near(y,hi))||(Near(y,lo)&&Near(x,hi));
            int side=Near(p[0],u0)&&Near(p[2],u0)&&Full(p[1],p[3],v0,v1)?0:Near(p[0],u1)&&Near(p[2],u1)&&Full(p[1],p[3],v0,v1)?1:Near(p[1],v0)&&Near(p[3],v0)&&Full(p[0],p[2],u0,u1)?2:Near(p[1],v1)&&Near(p[3],v1)&&Full(p[0],p[2],u0,u1)?3:-1;
            if(side<0||!sides.Add(side))return null;
        }
        var (dimension,_unused)=IntPair(a[k++]);var (ou,ov)=IntPair(a[k++]);var (nu,nv)=IntPair(a[k++]);var (up,vp)=IntPair(a[k++]);
        if(dimension!=3||up!=0||vp!=0||ou is <2 or >4||ov is <2 or >4||nu<ou||nv<ov||(long)nu*nv>100000)return null;
        var uk=a.Skip(k).Take(nu+ou).ToArray();k+=uk.Length;var vk=a.Skip(k).Take(nv+ov).ToArray();k+=vk.Length;
        var points=Enumerable.Range(0,nu*nv).Select(i=>a.Skip(k+3*i).Take(3).ToArray()).ToArray();k+=3*nu*nv;
        if(k!=a.Length-1||IntPair(a[k]).Item1!=1)return null;
        return new(nu,nv,ou-1,ov-1,uk,vk,points,[u0,u1,v0,v1]);
    }
    static (int Start,double[] N,double[] D) Basis(int n,int p,double[] knots,double t) =>
        EngineeringMath.BSplineBasis(n, p, knots, t);
    static (GPoint Point,GPoint Normal) PatchEval(PolyPatch p,double u,double v)
    {
        var (su,un,ud)=Basis(p.Nu,p.Pu,p.U,u);var (sv,vn,vd)=Basis(p.Nv,p.Pv,p.V,v);GPoint point=default,du=default,dv=default;
        for(int j=0;j<=p.Pv;j++)for(int i=0;i<=p.Pu;i++)
        {var c=Vec(p.Points[(sv+j)*p.Nu+su+i]);point+=c*(un[i]*vn[j]);du+=c*(ud[i]*vn[j]);dv+=c*(un[i]*vd[j]);}
        return (point,Cross(du,dv));
    }
    static double? PlanarFlux(IFace2 face,(double X,double W)[] nodes)
    {
        if (face.GetSurface() is not ISurface sf || sf.PlaneParams is not double[] pars || pars.Length < 6) return null;
        var normal=Vec(pars).Normalized*(face.FaceInSurfaceSense()?-1:1);var origin=Vec(pars,3);
        double area=0;
        foreach(ILoop2 loop in Items(face.GetLoops()))
        {
            double integral=0;var coedges=Items(loop.GetCoEdges()).Cast<ICoEdge>().ToArray();
            if(coedges.Length==1)
            {
                var edge=(IEdge)coedges[0].GetEdge();var curve=(ICurve)edge.GetCurve();var range=(ICurveParamData)edge.GetCurveParams3();
                if(curve.IsCircle()&&Math.Abs(range.UMaxValue-range.UMinValue-2*Math.PI)<1e-10)
                {double r=((double[])curve.CircleParams)[6];area+=(loop.IsOuter()?1:-1)*Math.PI*r*r;continue;}
            }
            foreach(ICoEdge coedge in coedges)
            {
                var edge=(IEdge)coedge.GetEdge();var curve=(ICurve)edge.GetCurve();
                if(curve.IsLine())
                {var a=Vec((double[])((IVertex)edge.GetStartVertex()).GetPoint());var b=Vec((double[])((IVertex)edge.GetEndVertex()).GetPoint());integral+=(coedge.GetSense()?1:-1)*Cross(a-origin,b-origin).Dot(normal);}
                else
                {var range=(double[])coedge.GetCurveParams();integral+=Quad(t=>{var ev=(double[])coedge.Evaluate2(t,1);return Cross(Vec(ev)-origin,Vec(ev,3)).Dot(normal);},Math.Min(range[6],range[7]),Math.Max(range[6],range[7]),nodes);}
            }
            area+=(loop.IsOuter()?1:-1)*Math.Abs(integral)/2;
        }
        if (!(area > 0 && double.IsFinite(area))) return null;
        return origin.Dot(normal)*area/3;
    }

    static bool TryExtractPolynomialBoundaryData(
        IBody2 body,
        out IFace2[] faces,
        out Dictionary<IFace2, PolyPatch> patches,
        out Dictionary<IFace2, double> cylinders)
    {
        faces = Items(body.GetFaces()).Cast<IFace2>().ToArray();
        patches = new Dictionary<IFace2, PolyPatch>();
        cylinders = new Dictionary<IFace2, double>();
        if (!faces.Any(f => ((ISurface)f.GetSurface()).Identity() == 4006)) return false;
        foreach (var face in faces)
        {
            var sf = (ISurface)face.GetSurface();
            if (sf.IsPlane())
            {
                if (sf.PlaneParams is not double[] pars || pars.Length < 6) return false;
                continue;
            }
            var cylinder = CompleteCylinderFlux(face);
            if (cylinder.HasValue) { cylinders.Add(face, cylinder.Value); continue; }
            var p = RectangularPolynomialPatch(face);
            if (p == null) return false;
            patches.Add(face, p);
        }
        return true;
    }

    /// <summary>
    /// Lightweight geometric eligibility check for polynomial-boundary bodies without running
    /// the 8+16-order 2D Gaussian quadrature. Used by STEP export qualification.
    /// </summary>
    static bool HasPolynomialBoundaryGeometry(IBody2 body)
    {
        try
        {
            if (!TryExtractPolynomialBoundaryData(body, out _, out var patches, out _))
                return false;
            foreach (var (face, p) in patches)
            {
                var mid = PatchEval(p, (p.Bounds[0] + p.Bounds[1]) / 2, (p.Bounds[2] + p.Bounds[3]) / 2);
                if (((ISurface)face.GetSurface()).EvaluateAtPoint(mid.Point.X, mid.Point.Y, mid.Point.Z) is not double[] norm || norm.Length < 3)
                    return false;
                if (Math.Sign(mid.Normal.Dot(Vec(norm))) == 0)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidCastException or NullReferenceException or IndexOutOfRangeException or ArgumentException or COMException)
        {
            return false;
        }
    }

    static BoundaryIntegral? PolynomialBoundaryVolume(IBody2 body)
    {
        try
        {
            if (!TryExtractPolynomialBoundaryData(body, out var faces, out var patches, out var cylinders))
                return null;
            double? Integrate(int order)
            {
                var nodes=Gauss(order);double sum=0;
                foreach(var face in faces)
                {
                    if(cylinders.TryGetValue(face,out double flux)){sum+=flux;continue;}
                    if(!patches.TryGetValue(face,out var p))
                    {
                        var pf = PlanarFlux(face, nodes);
                        if (!pf.HasValue) return null;
                        sum += pf.Value;
                        continue;
                    }
                    var mid=PatchEval(p,(p.Bounds[0]+p.Bounds[1])/2,(p.Bounds[2]+p.Bounds[3])/2);
                    if (((ISurface)face.GetSurface()).EvaluateAtPoint(mid.Point.X,mid.Point.Y,mid.Point.Z) is not double[] norm || norm.Length < 3) return null;
                    int sign=Math.Sign(mid.Normal.Dot(Vec(norm)))*(face.FaceInSurfaceSense()?-1:1);
                    if (sign == 0) return null;
                    var us=p.U.Where(x=>x>p.Bounds[0]&&x<p.Bounds[1]).Append(p.Bounds[0]).Append(p.Bounds[1]).Distinct().Order().ToArray();
                    var vs=p.V.Where(x=>x>p.Bounds[2]&&x<p.Bounds[3]).Append(p.Bounds[2]).Append(p.Bounds[3]).Distinct().Order().ToArray();
                    for(int i=1;i<us.Length;i++)for(int j=1;j<vs.Length;j++)
                        sum+=sign*Quad(u=>Quad(v=>{var e=PatchEval(p,u,v);return e.Point.Dot(e.Normal)/3;},vs[j-1],vs[j],nodes),us[i-1],us[i],nodes);
                }
                return sum*1e9;
            }
            var a=Integrate(8);var b=Integrate(16);
            if(!a.HasValue || !b.HasValue) return null;
            double change=Math.Abs(a.Value-b.Value);
            if(!double.IsFinite(b.Value)||b.Value<=0||change>1e-6)return null;
            return new(b.Value,change,faces.Length,16);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidCastException or NullReferenceException or IndexOutOfRangeException or ArgumentException or COMException)
        {
            return null;
        }
    }
    static double? CompleteCylinderFlux(IFace2 face)
    {
        var sf=(ISurface)face.GetSurface();if(!sf.IsCylinder()||face.GetLoopCount()>2)return null;
        var cp=(double[])sf.CylinderParams;var origin=Vec(cp);var axis=Vec(cp,3).Normalized;double r=cp[6];var circles=new List<GPoint>();
        foreach(IEdge e in Items(face.GetEdges()))
        {
            var curve=(ICurve)e.GetCurve();if(curve.IsLine()){if(!GParallel(Vec((double[])curve.LineParams,3).Normalized,axis))return null;continue;}if(!curve.IsCircle())return null;
            var p=(double[])curve.CircleParams;var range=(ICurveParamData)e.GetCurveParams3();
            var delta=Vec(p)-origin;
            if(Math.Abs(Math.Abs(range.UMaxValue-range.UMinValue)-2*Math.PI)>1e-10||Math.Abs(p[6]-r)>1e-12||(delta-axis*delta.Dot(axis)).Length>1e-12||!GParallel(Vec(p,3),axis))return null;
            circles.Add(Vec(p));
        }
        if(circles.Count!=2)return null;double length=Math.Abs((circles[1]-circles[0]).Dot(axis));if(length<=1e-12)return null;
        var uv=(double[])face.GetUVBounds();var ev=(double[])sf.Evaluate((uv[0]+uv[1])/2,(uv[2]+uv[3])/2,0,0);var radial=Vec(ev)-origin;radial-=axis*radial.Dot(axis);
        int sign=Math.Sign(radial.Dot(Vec(ev,3)))*(face.FaceInSurfaceSense()?-1:1);
        return sign*2*Math.PI*r*r*length/3;
    }
}
