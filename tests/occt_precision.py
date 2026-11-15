"""只读 STEP 独立内核复核；严格体积容差失败时保留证据并返回退出码 2。"""
import argparse
import hashlib
import importlib.metadata
import json
from pathlib import Path
from OCP.STEPControl import STEPControl_Reader
from OCP.IFSelect import IFSelect_RetDone
from OCP.Interface import Interface_Static
from OCP.BRepCheck import BRepCheck_Analyzer
from OCP.BRepGProp import BRepGProp
from OCP.GProp import GProp_GProps
from OCP.TopExp import TopExp_Explorer
from OCP.TopAbs import TopAbs_SOLID
from OCP.Bnd import Bnd_Box
from OCP.BRepBndLib import BRepBndLib


def analytic_boundary_box(shape):
    """受限平面/圆柱边界的凸包上界与真实点下界，不改变验收容差。"""
    import math
    from OCP.TopAbs import TopAbs_FACE,TopAbs_EDGE
    from OCP.TopoDS import TopoDS
    from OCP.BRepAdaptor import BRepAdaptor_Surface,BRepAdaptor_Curve
    from OCP.GeomAbs import GeomAbs_Plane,GeomAbs_Cylinder,GeomAbs_Line,GeomAbs_Circle,GeomAbs_Ellipse,GeomAbs_BSplineCurve
    from OCP.BndLib import BndLib_Add3dCurve
    faces=TopExp_Explorer(shape,TopAbs_FACE)
    while faces.More():
        face=TopoDS.Face_s(faces.Current());surface=BRepAdaptor_Surface(face)
        if surface.GetType()==GeomAbs_Cylinder:
            # 圆弧端边与平行轴线的直边限定柱面；包含周期面细分后的矩形片。
            circles=[];edges=TopExp_Explorer(face,TopAbs_EDGE)
            while edges.More():
                curve=BRepAdaptor_Curve(TopoDS.Edge_s(edges.Current()))
                if curve.GetType()==GeomAbs_Circle:
                    circles.append(curve.Circle().Location())
                elif curve.GetType()==GeomAbs_Line:
                    if abs(abs(curve.Line().Direction().Dot(surface.Cylinder().Axis().Direction()))-1)>1e-12:return None
                else:return None
                edges.Next()
            if not any(a.Distance(b)>1e-10 for a in circles for b in circles):return None
        elif surface.GetType()!=GeomAbs_Plane:return None
        faces.Next()
    result=Bnd_Box();witness=Bnd_Box();edges=TopExp_Explorer(shape,TopAbs_EDGE)
    while edges.More():
        curve=BRepAdaptor_Curve(TopoDS.Edge_s(edges.Current()))
        kind=curve.GetType()
        if kind not in (GeomAbs_Line,GeomAbs_Circle,GeomAbs_Ellipse,GeomAbs_BSplineCurve):return None
        BndLib_Add3dCurve.Add_s(curve,0.,result)
        lo,hi=curve.FirstParameter(),curve.LastParameter();params=[lo,hi]
        if kind in (GeomAbs_Circle,GeomAbs_Ellipse):
            conic=curve.Circle() if kind==GeomAbs_Circle else curve.Ellipse()
            rx=conic.Radius() if kind==GeomAbs_Circle else conic.MajorRadius()
            ry=rx if kind==GeomAbs_Circle else conic.MinorRadius()
            x,y=conic.XAxis().Direction(),conic.YAxis().Direction()
            for j in range(1,4):
                base=math.atan2(ry*y.Coord(j),rx*x.Coord(j))
                for k in range(math.floor((lo-base)/math.pi)-1,math.ceil((hi-base)/math.pi)+2):
                    t=base+k*math.pi
                    if lo<=t<=hi:params.append(t)
        elif kind==GeomAbs_BSplineCurve:params.extend(lo+(hi-lo)*i/256 for i in range(1,256))
        for t in params:witness.Add(curve.Value(t))
        edges.Next()
    # 控制凸包给上界、真实曲线点给下界，夹逼不到 1e-10 mm 就不用此通道。
    bound=list(result.Get());seen=list(witness.Get())
    return {'bound':bound,'witness':seen} if all(abs(a-b)<=1e-10 for a,b in zip(bound,seen)) else None


def box_matches(row,expected):
    if expected is None:return True
    boxes=[row['boxMm']]
    if row.get('boxWitnessMm') is not None:boxes.append(row['boxWitnessMm'])
    return all(abs(a-b)<=1e-7 for box in boxes for a,b in zip(box,expected))


def independent_reference(expected):
    # 直接由理想圆柱/长方体重新做布尔运算，独立核对解析预期，绝不修补 SW 输出。
    from OCP.BRepPrimAPI import BRepPrimAPI_MakeCylinder as Cylinder, BRepPrimAPI_MakeBox as Box
    from OCP.BRepAlgoAPI import BRepAlgoAPI_Cut as Cut, BRepAlgoAPI_Fuse as Fuse
    from OCP.gp import gp_Pnt, gp_Ax2, gp_Dir
    shape=Fuse(Cylinder(9.99,100).Shape(),Cylinder(14,4).Shape()).Shape()
    shape=Cut(shape,Cylinder(3,100).Shape()).Shape()
    shape=Cut(shape,Box(gp_Pnt(8,-2,70),4,4,30).Shape()).Shape()
    shape=Cut(shape,Cylinder(gp_Ax2(gp_Pnt(-13,0,50),gp_Dir(1,0,0)),2,26).Shape()).Shape()
    props=GProp_GProps()
    estimated=BRepGProp.VolumePropertiesGK_s(shape,props,1e-12,True,True)
    return {'volumeMm3':props.Mass(),'expectedMm3':expected,'absoluteErrorMm3':abs(props.Mass()-expected),
        'estimatedRelativeIntegrationError':estimated,
        'passed':BRepCheck_Analyzer(shape).IsValid() and abs(props.Mass()-expected)<=1e-4}


def inspect(path,expected):
    reader=STEPControl_Reader()
    Interface_Static.SetCVal_s('xstep.cascade.unit','MM')
    assert reader.ReadFile(str(path))==IFSelect_RetDone
    assert reader.TransferRoots()>0
    shape=reader.OneShape()
    exp=TopExp_Explorer(shape,TopAbs_SOLID); solids=0
    while exp.More(): solids+=1;exp.Next()
    valid=BRepCheck_Analyzer(shape).IsValid()
    gauss=GProp_GProps(); kronrod=GProp_GProps()
    e1=BRepGProp.VolumeProperties_s(shape,gauss,1e-12,True,False)
    e2=BRepGProp.VolumePropertiesGK_s(shape,kronrod,1e-12,True,True)
    box=Bnd_Box();BRepBndLib.AddOptimal_s(shape,box,False,False)
    exact_box=analytic_boundary_box(shape)
    error=abs(kronrod.Mass()-expected)
    return {'file':path.name,'sha256':hashlib.sha256(path.read_bytes()).hexdigest(),
        'valid':valid,'solids':solids,'boxMm':exact_box['bound'] if exact_box else list(box.Get()),
        'boxWitnessMm':exact_box['witness'] if exact_box else None,
        'conservativeBoxMm':list(box.Get()),'boxMethod':'analytic_boundary' if exact_box else 'BRepBndLib.AddOptimal',
        'expectedMm3':expected,
        'gaussMm3':gauss.Mass(),'gaussKronrodMm3':kronrod.Mass(),
        'estimatedRelativeIntegrationErrors':[e1,e2],
        'integrationAgreementMm3':abs(gauss.Mass()-kronrod.Mass()),
        'absoluteErrorMm3':error,'toleranceMm3':1e-4,
        'geometryChecksPassed':valid and solids==1 and e1>=0 and e2>=0 and abs(gauss.Mass()-kronrod.Mass())<1e-5,
        'strictVolumePassed':error<=1e-4}


def cross_edge_residuals(path,radius,z):
    # 以相邻圆柱面识别真正交线，排除周期缝线与其他 B-spline 边。
    from OCP.TopExp import TopExp
    from OCP.TopTools import TopTools_IndexedDataMapOfShapeListOfShape
    from OCP.TopAbs import TopAbs_EDGE, TopAbs_FACE
    from OCP.TopoDS import TopoDS
    from OCP.BRepAdaptor import BRepAdaptor_Surface, BRepAdaptor_Curve
    from OCP.GeomAbs import GeomAbs_Cylinder
    import math
    reader=STEPControl_Reader(); Interface_Static.SetCVal_s('xstep.cascade.unit','MM')
    assert reader.ReadFile(str(path))==IFSelect_RetDone; reader.TransferRoots()
    mapping=TopTools_IndexedDataMapOfShapeListOfShape()
    TopExp.MapShapesAndAncestors_s(reader.OneShape(),TopAbs_EDGE,TopAbs_FACE,mapping)
    rows=[]
    for i in range(1,mapping.Extent()+1):
        main=None; cross=False
        for face in mapping.FindFromIndex(i):
            surface=BRepAdaptor_Surface(TopoDS.Face_s(face))
            if surface.GetType()!=GeomAbs_Cylinder: continue
            cylinder=surface.Cylinder(); axis=cylinder.Axis().Direction()
            if abs(abs(axis.Z())-1)<1e-8 and min(abs(cylinder.Radius()-r) for r in [3,9.99])<1e-6:
                main=cylinder.Radius()
            if abs(abs(axis.X())-1)<1e-8 and abs(cylinder.Radius()-radius)<1e-6: cross=True
        if main is None or not cross: continue
        curve=BRepAdaptor_Curve(TopoDS.Edge_s(mapping.FindKey(i)))
        u,v=curve.FirstParameter(),curve.LastParameter(); residuals=[]
        for j in range(65):
            p=curve.Value(u+(v-u)*j/64)
            residuals.append(max(abs(math.hypot(p.X(),p.Y())-main),abs(math.hypot(p.Y(),p.Z()-z)-radius)))
        rows.append({'type':str(curve.GetType()),'samples':65,'maxCylinderResidualMm':max(residuals)})
    assert rows,'STEP 中未识别到圆柱相交边'
    return {'edges':len(rows),'samples':sum(r['samples'] for r in rows),
        'maxCylinderResidualMm':max(r['maxCylinderResidualMm'] for r in rows),'curves':rows}


def guided_boundary_residuals(path,name,scale=1.,parameters=None):
    """仅用于本套件明确给定的设计方程；从实际 STEP 读面和边，不修补几何。"""
    import math
    from OCP.TopExp import TopExp
    from OCP.TopTools import TopTools_IndexedMapOfShape
    from OCP.TopAbs import TopAbs_FACE,TopAbs_EDGE
    from OCP.TopoDS import TopoDS
    from OCP.BRepAdaptor import BRepAdaptor_Surface,BRepAdaptor_Curve
    from OCP.BRepTools import BRepTools
    from OCP.GeomAbs import GeomAbs_Cone,GeomAbs_Plane
    from OCP.gp import gp_Pnt
    assert scale>0
    parameters=parameters or {};arc_radius=parameters.get('radiusMm',20.)
    ring_radii=[parameters.get('innerRadiusMm',27.),parameters.get('outerRadiusMm',33.)]
    def normalized(p):return gp_Pnt(p.X()/scale,p.Y()/scale,p.Z()/scale)
    if name not in ['双导引精密喷口','四导引冷却分流块','圆弧导引放样检验件','圆弧导引扫描检验件','闭合导引放样检验环']:return None
    reader=STEPControl_Reader();Interface_Static.SetCVal_s('xstep.cascade.unit','MM')
    assert reader.ReadFile(str(path))==IFSelect_RetDone;assert reader.TransferRoots()>0
    shape=reader.OneShape();residuals=[];entities=0;cone_sides=set()
    if name in ['双导引精密喷口','圆弧导引扫描检验件']:
        faces=TopExp_Explorer(shape,TopAbs_FACE)
        while faces.More():
            face=TopoDS.Face_s(faces.Current());surface=BRepAdaptor_Surface(face);kind=surface.GetType()
            wanted=kind==GeomAbs_Cone if name=='双导引精密喷口' else kind!=GeomAbs_Plane
            if wanted:
                entities+=1;u0,u1,v0,v1=BRepTools.UVBounds_s(face)
                middle=normalized(surface.Value((u0+u1)/2,(v0+v1)/2));outer=math.hypot(middle.X(),middle.Y())>4
                cone_sides.add(outer)
                for i in range(17):
                    for j in range(17):
                        p=normalized(surface.Value(u0+(u1-u0)*i/16,v0+(v1-v0)*j/16));z=p.Z()
                        if name=='双导引精密喷口':expected=5+z/3 if outer else 2+z/12
                        else:expected=25-math.sqrt(arc_radius**2-z*z)
                        residuals.append(abs(math.hypot(p.X(),p.Y())-expected)*scale)
            faces.Next()
        assert entities>=2 and cone_sides=={True,False} if name=='双导引精密喷口' else entities>=1
    else:
        mapping=TopTools_IndexedMapOfShape();TopExp.MapShapes_s(shape,TopAbs_EDGE,mapping)
        for index in range(1,mapping.Extent()+1):
            curve=BRepAdaptor_Curve(TopoDS.Edge_s(mapping.FindKey(index)));lo,hi=curve.FirstParameter(),curve.LastParameter()
            points=[normalized(curve.Value(lo+(hi-lo)*i/64)) for i in range(65)]
            if name=='闭合导引放样检验环':
                if not all(abs(abs(p.Z())-3)<1e-6 for p in points):continue
                radii=[math.hypot(p.X(),p.Y()) for p in points]
                expected=min(ring_radii,key=lambda r:abs(r-radii[0]))
                values=[abs(x-expected) for x in radii]
            else:
                if max(p.Z() for p in points)-min(p.Z() for p in points)<1e-5:continue
                if not all(abs(abs(p.Y())-3)<1e-6 and abs(p.X())>0 for p in points):continue
                if name=='四导引冷却分流块':values=[abs(abs(p.X())-(5+p.Z()/3)) for p in points]
                else:values=[abs(math.hypot(p.X()-(25 if p.X()>0 else -25),p.Z())-arc_radius) for p in points]
            entities+=1;residuals.extend(x*scale for x in values)
        assert entities>=4,'STEP 中未识别到全部设计导引边界'
    assert residuals
    return {'entities':entities,'samples':len(residuals),'maximumResidualMm':max(residuals),'toleranceMm':1e-6,'passed':max(residuals)<=1e-6}


def main():
    p=argparse.ArgumentParser();p.add_argument('--mechanical',type=Path,required=True)
    p.add_argument('--precision',type=Path)
    p.add_argument('--advanced',type=Path)
    p.add_argument('--guided',type=Path)
    p.add_argument('--analytic',type=Path)
    p.add_argument('--output',type=Path,required=True);args=p.parse_args()
    if args.output.exists(): raise FileExistsError(args.output)
    source=json.loads((args.mechanical/'result.json').read_text(encoding='utf-8'))
    rows=[inspect(args.mechanical/(x['name'].replace(' SW 体积 mm³','')+'.step'),x['expected'])
        for x in source['precisionObservations']]
    assert len(rows)==2,'需要交叉孔及最终轴两个 STEP 样本'
    reference=independent_reference(rows[0]['expectedMm3'])
    variants=[]
    if args.precision:
        for case in json.loads((args.precision/'cases.json').read_text(encoding='utf-8')):
            raw=inspect(args.precision/case['native'],case['expectedMm3'])
            refined=inspect(args.precision/case['precise'],case['expectedMm3'])
            raw['crossEdges']=cross_edge_residuals(args.precision/case['native'],case['radiusMm'],case['zMm'])
            refined['crossEdges']=cross_edge_residuals(args.precision/case['precise'],case['radiusMm'],case['zMm'])
            variants.append({'radiusMm':case['radiusMm'],'native':raw,'precise':refined})
    advanced=[]
    if args.advanced:
        for case in json.loads((args.advanced/'geometry-cases.json').read_text(encoding='utf-8')):
            row=inspect(args.advanced/case['step'],case['expectedMm3'])
            row['name']=case['name']
            row['exactBoxPassed']=box_matches(row,case['boxMm'])
            advanced.append(row)
        assert len(advanced)==5,'需要五种复杂机械零件 STEP 样本'
    guided=[]
    if args.guided:
        for case in json.loads((args.guided/'geometry-cases.json').read_text(encoding='utf-8')):
            raw=inspect(args.guided/case['rawStep'],case['expectedMm3'])
            precise=inspect(args.guided/case['step'],case['expectedMm3']) if case['step'] else None
            raw['designBoundary']=guided_boundary_residuals(args.guided/case['rawStep'],case['name'])
            if precise:precise['designBoundary']=guided_boundary_residuals(args.guided/case['step'],case['name'])
            chosen=precise or raw
            box_passed=box_matches(chosen,case['boxMm'])
            analytic_mode=bool(case['validation'].get('analyticGuided'))
            raw_analytic_passed=not analytic_mode or (raw['strictVolumePassed'] and raw['geometryChecksPassed']
                and box_matches(raw,case['boxMm']) and raw['designBoundary'] is not None and raw['designBoundary']['passed'])
            guided.append({'name':case['name'],'requiredBaseline':case['requiredBaseline'],'raw':raw,'precise':precise,
                'analyticallyConstructed':analytic_mode,'rawAnalyticPassed':raw_analytic_passed,
                'exactBoxPassed':box_passed,'strictVolumePassed':bool(precise and precise['strictVolumePassed']),
                'geometryChecksPassed':chosen['geometryChecksPassed'] and box_passed and
                    (chosen['designBoundary'] is None or chosen['designBoundary']['passed']) and raw_analytic_passed})
        assert len(guided)==7,'需要四种基准机械零件和三种曲线/闭合检验件'
    analytic=[]
    if args.analytic:
        for case in json.loads((args.analytic/'cases.json').read_text(encoding='utf-8')):
            row=inspect(args.analytic/case['step'],case['expectedMm3'])
            row['name']=case['name'];row['scale']=case['scale']
            row['exactBoxPassed']=box_matches(row,case['boxMm'])
            row['designBoundary']=guided_boundary_residuals(args.analytic/case['step'],case['name'],case['scale'],case.get('parameters'))
            analytic.append(row)
        assert len(analytic)==9,'需要三个解析模型各两组尺寸及一组独立形状参数变体'
    report={'engine':'Open CASCADE / cadquery-ocp-novtk',
        'version':importlib.metadata.version('cadquery-ocp-novtk'),
        'lengthUnit':'mm','integrationToleranceRelative':1e-12,
        'independentReference':reference,
        'geometryChecksPassed':reference['passed'] and all(r['geometryChecksPassed'] for r in rows)
            and all(v['precise']['geometryChecksPassed'] and v['precise']['crossEdges']['maxCylinderResidualMm']<=1e-5 for v in variants)
            and all(r['geometryChecksPassed'] and r['exactBoxPassed'] for r in advanced)
            and all(r['geometryChecksPassed'] for r in guided)
            and all(r['geometryChecksPassed'] and r['exactBoxPassed'] and r['designBoundary']['passed'] for r in analytic),
        'strictVolumePassed':all(r['strictVolumePassed'] for r in rows)
            and all(v['precise']['strictVolumePassed'] for v in variants)
            and all(r['strictVolumePassed'] for r in advanced) and all(r['strictVolumePassed'] for r in guided)
            and all(r['strictVolumePassed'] for r in analytic),
        'guidedBaselinePassed':all(r['strictVolumePassed'] and r['geometryChecksPassed'] for r in guided if r['requiredBaseline']),
        'cases':rows,'parameterVariants':variants,'advancedCases':advanced,'guidedCases':guided,'analyticVariants':analytic,'sampledCrossEdgeToleranceMm':1e-5}
    args.output.parent.mkdir(parents=True,exist_ok=True)
    args.output.write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps(report,ensure_ascii=False,indent=2))
    if not report['geometryChecksPassed'] or not report['strictVolumePassed']: raise SystemExit(2)


if __name__=='__main__':main()
