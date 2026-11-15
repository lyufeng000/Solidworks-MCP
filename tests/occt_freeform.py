"""独立 STEP 验证；保留原始 BRepBndLib 包围盒，另由真实低次曲线求极值。"""
import argparse,json,math
from pathlib import Path
from occt_precision import inspect,STEPControl_Reader
from OCP.TopAbs import TopAbs_EDGE,TopAbs_FACE
from OCP.TopExp import TopExp_Explorer
from OCP.TopoDS import TopoDS
from OCP.BRepAdaptor import BRepAdaptor_Curve,BRepAdaptor_Surface
from OCP.GeomAbs import GeomAbs_Line,GeomAbs_Circle,GeomAbs_Plane,GeomAbs_Cylinder,GeomAbs_BSplineCurve,GeomAbs_BSplineSurface
from OCP.GeomConvert import GeomConvert_BSplineCurveToBezierCurve

def polynomial_box(shape):
    faces=TopExp_Explorer(shape,TopAbs_FACE)
    while faces.More():
        face=TopoDS.Face_s(faces.Current());sf=BRepAdaptor_Surface(face);faces.Next()
        if sf.GetType()==GeomAbs_BSplineSurface:
            b=sf.BSpline()
            if b.IsURational() or b.IsVRational() or max(b.UDegree(),b.VDegree())>3:return None
            def linear(u):
                n,m,degree=(b.NbUPoles(),b.NbVPoles(),b.UDegree()) if u else (b.NbVPoles(),b.NbUPoles(),b.VDegree())
                if n!=degree+1:return False
                pole=lambda i,j:b.Pole(i,j) if u else b.Pole(j,i)
                return all(abs(pole(i,j).Coord(k)-((1-(i-1)/degree)*pole(1,j).Coord(k)+(i-1)/degree*pole(n,j).Coord(k)))<=2e-12 for i in range(1,n+1) for j in range(1,m+1) for k in range(1,4))
            if not (linear(True) or linear(False)):return None
        elif sf.GetType()==GeomAbs_Cylinder:
            around=[];es=TopExp_Explorer(face,TopAbs_EDGE)
            while es.More():
                edge=BRepAdaptor_Curve(TopoDS.Edge_s(es.Current()));es.Next()
                if edge.GetType()==GeomAbs_Circle:around.append(edge.Circle().Location())
                elif edge.GetType()!=GeomAbs_Line or abs(abs(edge.Line().Direction().Dot(sf.Cylinder().Axis().Direction()))-1)>1e-12:return None
            if not any(a.Distance(b)>1e-10 for a in around for b in around):return None
        elif sf.GetType()!=GeomAbs_Plane:return None
    values=[[] for _ in range(3)]
    def add(p):
        for k in range(3):values[k].append(p.Coord(k+1))
    edges=TopExp_Explorer(shape,TopAbs_EDGE)
    while edges.More():
        curve=BRepAdaptor_Curve(TopoDS.Edge_s(edges.Current()));edges.Next();lo,hi=curve.FirstParameter(),curve.LastParameter()
        add(curve.Value(lo));add(curve.Value(hi))
        if curve.GetType()==GeomAbs_Line:continue
        if curve.GetType()==GeomAbs_Circle:
            c=curve.Circle();x,y=c.XAxis().Direction(),c.YAxis().Direction()
            for axis in range(1,4):
                base=math.atan2(y.Coord(axis),x.Coord(axis))
                for i in range(math.floor((lo-base)/math.pi)-1,math.ceil((hi-base)/math.pi)+2):
                    t=base+i*math.pi
                    if lo<=t<=hi:add(curve.Value(t))
            continue
        if curve.GetType()!=GeomAbs_BSplineCurve:return None
        b=curve.BSpline()
        if b.IsRational() or b.Degree()>3:return None
        pieces=GeomConvert_BSplineCurveToBezierCurve(b,lo,hi,1e-12)
        for i in range(1,pieces.NbArcs()+1):
            bez=pieces.Arc(i);degree=bez.Degree();add(bez.StartPoint());add(bez.EndPoint())
            for axis in range(1,4):
                p=[bez.Pole(j).Coord(axis) for j in range(1,degree+2)]
                if degree==1:continue
                if degree==2:a=0.;b0=2*(p[0]-2*p[1]+p[2]);c=2*(p[1]-p[0])
                else:a=3*(-p[0]+3*p[1]-3*p[2]+p[3]);b0=6*(p[0]-2*p[1]+p[2]);c=3*(p[1]-p[0])
                roots=[]
                if abs(a)<1e-25:
                    if abs(b0)>1e-25:roots=[-c/b0]
                else:
                    disc=b0*b0-4*a*c
                    if disc>=0:
                        q=-.5*(b0+math.copysign(math.sqrt(disc),b0));roots=[q/a]
                        if q!=0:roots.append(c/q)
                for t in roots:
                    if 0<t<1:add(bez.Value(t))
    return [min(v) for v in values]+[max(v) for v in values]

def boundary(shape,p):
    if p['kind'] not in ['spline','twist']:return None
    faces=TopExp_Explorer(shape,TopAbs_FACE);maximum=0.;samples=0;count=0
    while faces.More():
        sf=BRepAdaptor_Surface(TopoDS.Face_s(faces.Current()));faces.Next()
        if sf.GetType()!=GeomAbs_BSplineSurface:continue
        count+=1
        u0,u1,v0,v1=sf.FirstUParameter(),sf.LastUParameter(),sf.FirstVParameter(),sf.LastVParameter()
        for i in range(33):
            for j in range(65):
                q=sf.Value(u0+(u1-u0)*i/32,v0+(v1-v0)*j/64);x,y,z=q.X(),q.Y(),q.Z()
                if p['kind']=='spline':
                    t=z/p['length'];r=p['a']+(p['b']-p['a'])*(3*t*t-2*t*t*t);error=abs(abs(x)-r)
                else:
                    theta=math.radians(p['angle'])*z/p['length'];a=x*math.cos(theta)+y*math.sin(theta);b=-x*math.sin(theta)+y*math.cos(theta)
                    error=min(abs(abs(a)-p['width']/2),abs(abs(b)-p['height']/2))
                maximum=max(maximum,error);samples+=1
    return dict(maximumDistanceMm=maximum,toleranceMm=1e-6,samples=samples,surfaces=count,passed=count==(2 if p['kind']=='spline' else 4) and maximum<=1e-6)

def main():
    p=argparse.ArgumentParser();p.add_argument('--results',type=Path,required=True);p.add_argument('--output',type=Path,required=True);args=p.parse_args();rows=[]
    for case in json.loads((args.results/'cases.json').read_text(encoding='utf8')):
        for kind in ['step','rawStep']:
            path=args.results/case[kind];r=inspect(path,case['expectedMm3']);reader=STEPControl_Reader();reader.ReadFile(str(path));reader.TransferRoots();shape=reader.OneShape()
            box=polynomial_box(shape);geometry=boundary(shape,case['parameters'])
            box_pass=box is not None and all(abs(a-b)<=1e-7 for a,b in zip(box,case['boxMm']))
            r.update(name=case['name'],exportKind=kind,polynomialBoundaryBoxMm=box,boxPassed=box_pass,boundary=geometry)
            r['passed']=r['strictVolumePassed'] and r['geometryChecksPassed'] and box_pass and (geometry is None or geometry['passed']);rows.append(r)
    passed=bool(rows) and all(r['passed'] for r in rows)
    args.output.write_text(json.dumps(dict(passed=passed,cases=rows),ensure_ascii=False,indent=2),encoding='utf8')
    print(json.dumps(dict(passed=passed,cases=len(rows),failures=[(r['name'],r['exportKind'],r['absoluteErrorMm3'],r['boxPassed'],r['boundary']) for r in rows if not r['passed']]),ensure_ascii=False))
    if not passed:raise SystemExit(2)

if __name__=='__main__':main()
