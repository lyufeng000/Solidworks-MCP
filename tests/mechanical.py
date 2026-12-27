"""法兰轴系实机验收：多特征零件、完整配合、微米级配合间隙与干涉。"""
import argparse
import math
from pathlib import Path
from real_helpers import Scenario

PI=math.pi
HOLES=[(24,24),(-24,24),(-24,-24),(24,-24)]


def anchor(s,d,point,xy):
    origin=s.origin(d)
    for axis,value in enumerate(xy):
        if abs(value)>1e-7:
            s.c.tool('sw_dimension_add',document=d,entities=[origin,point],positionMm=[-45,-45,0],
                value=abs(value),dimensionType=11+axis)


def holes(s,d,r,depth,name):
    c=s.c; c.tool('sw_sketch_begin',document=d)
    sm=s.api(d,'IModelDoc2','SketchManager',operation='get')['ref']
    circles=[]
    # 显式关闭自动推断，避免相邻孔/已有圆边产生未经计划的外部关系。
    old=s.api(sm,'ISketchManager','AddToDB',operation='get')
    try:
        s.api(sm,'ISketchManager','AddToDB',d,operation='set',value=True)
        for x,y in HOLES:
            circles.append(s.api(sm,'ISketchManager','CreateCircleByRadius',d,XC=x/1000,YC=y/1000,Zc=0,Radius=r/1000)['ref'])
    finally:
        s.api(sm,'ISketchManager','AddToDB',d,operation='set',value=old)
    dims=[]
    for circle,xy in zip(circles,HOLES):
        dims.append(s.diameter(d,circle,2*r))
        center=s.api(circle,'ISketchArc','GetCenterPoint2',d)['ref']
        anchor(s,d,center,xy)
    sk=s.full(d)
    c.tool('sw_extrude',document=d,sketch=sk,depthMm=depth,cut=True,reverse=True,name=name)
    return dims


def build_housing(s):
    c=s.c; d=s.new()
    s.disc(d,40,8,'法兰基体')
    s.disc(d,22,30,'轴承座颈部')
    s.disc(d,12,30,'衬套安装通孔',cut=True)
    through=holes(s,d,3,8,'四个螺栓通孔')
    holes(s,d,5,3,'四个螺栓沉孔')
    edges=c.tool('sw_geometry',document=d,kind='edges')['items']
    topface=s.planar(d,30,1)
    topedges=s.api(topface,'IFace2','GetEdges',d)
    # 圆边没有离散起终点；以几何圆半径筛选，而不是边序号。
    outer=[]
    for edge in topedges:
        curve=s.api(edge['ref'],'IEdge','GetCurve',d)['ref']
        if s.api(curve,'ICurve','IsCircle',d):
            params=s.api(curve,'ICurve','CircleParams',operation='get')
            if abs(params[6]-.022)<1e-8: outer.append(edge['ref'])
    s.check('按半径唯一定位颈部倒角边',len(outer)==1)
    c.tool('sw_chamfer',document=d,edges=outer,widthMm=1,name='颈部装配导向倒角')
    expected=PI*(40**2*8+22**2*22-12**2*30-4*3**2*8-4*(5**2-3**2)*3-(22-1/3))
    s.validate(d,'法兰轴承座',expected,[-40,-40,0,40,40,30])
    # 修改单个驱动孔径后，沉孔占据的前 3 mm 不应重复扣除。
    c.tool('sw_dimension_set',document=d,name=through[0]['name'],value=6.2)
    s.validate(d,'法兰孔径参数修改',expected-PI*(3.1**2-3**2)*5)
    c.tool('sw_dimension_set',document=d,name=through[0]['name'],value=6)
    s.validate(d,'法兰孔径恢复',expected)
    c.tool('sw_document_save',document=d,path=str(s.output/'法兰轴承座.SLDPRT'))
    return d,expected


def build_sleeve(s):
    c=s.c; d=s.new(); c.tool('sw_sketch_begin',document=d)
    for r in [11.99,10]: s.diameter(d,s.circle(d,r),r*2)
    sk=s.full(d); c.tool('sw_extrude',document=d,sketch=sk,depthMm=30,name='精密衬套')
    s.validate(d,'精密衬套',PI*(11.99**2-10**2)*30,[-11.99,-11.99,0,11.99,11.99,30])
    c.tool('sw_document_save',document=d,path=str(s.output/'精密衬套.SLDPRT'))
    return d


def cross_bore_volume(R,a,r):
    # 正交圆柱相交体积：先减去已存在的轴向孔，再用 Simpson 积分独立计算。
    def f(t): return (math.sqrt(R*R-r*r*math.sin(t)**2)-math.sqrt(a*a-r*r*math.sin(t)**2))*math.cos(t)**2
    n=4096; h=(PI/2)/n
    return 8*r*r*h/3*(f(0)+f(PI/2)+sum((4 if i%2 else 2)*f(i*h) for i in range(1,n)))


def cross_precision(s,d,label,expected,box=None):
    # 固定原绝对容差，并核对实际细分收敛；STEP 由独立内核再次验收。
    v=s.validate(d,label,volume=expected,box=box)
    s.check(label+' 精细体积收敛',v['volumeRefinement']['converged'])
    s.check(label+' 单实体',v['solidBodies']==1)
    actual=v['volumeMm3']; error=abs(actual-expected)
    s.precision_observations.append({'name':label+' SW 体积 mm³','actual':actual,'expected':expected,
        'absoluteError':error,'tolerance':1e-4,'passed':error<=1e-4,'nativeVolumeMm3':v['nativeVolumeMm3'],
        'source':'SOLIDWORKS 临时实体周期面细分积分','refinement':v['volumeRefinement']})
    saved=s.c.tool('sw_document_save',document=d,path=str(s.output/(label+'.step')))
    s.check(label+' STEP 精度处理已应用',saved['precision']['applied'])


def build_shaft(s):
    c=s.c; d=s.new(); R=9.99
    s.disc(d,R,100,'轴身')
    s.disc(d,14,4,'定位轴肩')
    s.disc(d,3,100,'轴向润滑孔',cut=True)
    base=PI*(R*R*100+(14**2-R*R)*4-3**2*100)
    s.validate(d,'带轴肩空心轴',base,[-14,-14,0,14,14,100])
    top=s.planar(d,100,1)
    sk=c.tool('sw_sketch_begin',document=d,support=top)['sketch']['ref']
    coords=s.world_points(d,sk,[[8,-2,100],[12,2,100]])
    s.check('端面草图坐标变换落在平面',all(abs(p[2])<1e-8 for p in coords),coords)
    rectangle=c.tool('sw_sketch_entities',document=d,entities=[{'kind':'rectangle','start':coords[0],'end':coords[1]}])['entities'][0]['objects']
    first=s.api(rectangle[0]['ref'],'ISketchLine','GetStartPoint2',d)['ref']
    point=s.point(first,d)
    anchor(s,d,first,point[:2])
    sk=s.full(d)
    c.tool('sw_extrude',document=d,sketch=sk,depthMm=30,cut=True,name='端部键槽')
    key=(2*math.sqrt(R*R-4)+R*R*math.asin(2/R)-32)*30
    s.validate(d,'键槽轴',base-key)
    sk=c.tool('sw_sketch_begin',document=d,planeIndex=2)['sketch']['ref']
    center=s.world_points(d,sk,[[0,0,50]])[0]
    circle=s.circle(d,2,center)
    s.diameter(d,circle,4)
    cp=s.api(circle,'ISketchArc','GetCenterPoint2',d)['ref']
    c.tool('sw_sketch_relation',document=d,entities=[s.origin(d),cp],relation='sgHORIZONTALPOINTS2D')
    anchor(s,d,cp,center[:2]); sk=s.full(d)
    c.tool('sw_extrude',document=d,sketch=sk,depthMm=26,cut=True,endCondition='mid_plane',name='径向润滑交叉孔')
    cross=cross_bore_volume(R,3,2)
    c.tool('sw_document_save',document=d,path=str(s.output/'交叉孔检验件.SLDPRT'))
    surfaces=[]
    for f in s.faces(d):
        if s.api(f['surface']['ref'],'ISurface','IsCylinder',d):
            surfaces.append(s.api(f['surface']['ref'],'ISurface','CylinderParams',operation='get'))
    import json
    (s.output/'cross-bore-geometry.json').write_text(json.dumps({'cylindersSI':surfaces,'dimensionsSI':s.dimensions(d),'expectedVolumeMm3':base-key-cross},ensure_ascii=False,indent=2),encoding='utf-8')
    cross_precision(s,d,'键槽交叉孔轴',base-key-cross)
    bottom=s.planar(d,0,-1); outer=[]
    for e in s.api(bottom,'IFace2','GetEdges',d):
        curve=s.api(e['ref'],'IEdge','GetCurve',d)['ref']
        if s.api(curve,'ICurve','IsCircle',d):
            cp=s.api(curve,'ICurve','CircleParams',operation='get')
            if abs(cp[6]-.014)<1e-8: outer.append(e['ref'])
    c.tool('sw_chamfer',document=d,edges=outer,widthMm=.5,name='轴肩外缘倒角')
    expected=base-key-cross-PI*(14*.5**2-.5**3/3)
    cross_precision(s,d,'最终阶梯润滑轴',expected,[-14,-14,0,14,14,100])
    c.tool('sw_document_save',document=d,path=str(s.output/'阶梯润滑轴.SLDPRT'))
    s.capture(d,'阶梯润滑轴')
    return d


def build_pin(s,probe=False):
    c=s.c; d=s.new()
    r=9.99 if probe else 2.99
    dim,_=s.disc(d,r,10 if probe else 8,'校验芯轴' if probe else '螺栓杆')
    if not probe: s.disc(d,4.99,3,'沉入式螺栓头')
    expected=PI*r*r*10 if probe else PI*(2.99**2*5+4.99**2*3)
    s.validate(d,'校验芯轴' if probe else '简化紧固件',expected)
    c.tool('sw_document_save',document=d,path=str(s.output/('校验芯轴.SLDPRT' if probe else '简化紧固件.SLDPRT')))
    s.check('尺寸提供不依赖文件名的文档内名称','localName' in dim and dim['localName'].count('@')==1,dim)
    return d,dim['localName']


def assembly(s,housing,sleeve,shaft,bolt,probe,probe_dim):
    c=s.c
    # 先在零件上下文取得明确几何对象，再映射到每个组件实例。
    haxis=s.cylinder(housing,12); hfront=s.planar(housing,0,-1)
    hole_axes={xy:s.cylinder(housing,3,xy) for xy in HOLES}
    saxis=s.cylinder(sleeve,11.99); sfront=s.planar(sleeve,0,-1)
    xaxis=s.cylinder(shaft,9.99); shoulder=s.planar(shaft,4,1)
    baxis=s.cylinder(bolt,2.99); bfront=s.planar(bolt,0,-1)
    references={}
    for document,entities in [(housing,[haxis,hfront,*hole_axes.values()]),(sleeve,[saxis,sfront]),(shaft,[xaxis,shoulder]),(bolt,[baxis,bfront])]:
        for entity in entities:
            references[entity]=(document,c.tool('sw_reference_create',document=document,handle=entity)['base64'])
    a=s.new('assembly')
    def add(filename,xyz,fixed=False):
        return c.tool('sw_component_add',document=a,path=str(getattr(s,'model_directory',s.output)/filename),translationMm=xyz,fixedComponent=fixed)['component']['ref']
    root=add('法兰轴承座.SLDPRT',[0,0,0],True)
    rear=add('法兰轴承座.SLDPRT',[.3,-.2,61])
    front_sleeve=add('精密衬套.SLDPRT',[.2,.1,1])
    rear_sleeve=add('精密衬套.SLDPRT',[.1,-.2,61])
    axle=add('阶梯润滑轴.SLDPRT',[.2,0,-5])
    bolts=[add('简化紧固件.SLDPRT',[x+.2,y-.1,1]) for x,y in HOLES]
    gauge=add('校验芯轴.SLDPRT',[200,0,10])
    def mapped(comp,entity):
        document,token=references[entity]
        fresh=c.tool('sw_reference_resolve',document=document,base64=token)['entity']['ref']
        return c.tool('sw_component_entity',document=a,component=comp,sourceEntity=fresh)['entity']['ref']
    def mate(c1,e1,c2,e2,kind=0,alignment=0,distance=0,lock=False,flip=False):
        return c.tool('sw_mate_add',document=a,entities=[mapped(c1,e1),mapped(c2,e2)],mateType=kind,
            alignment=alignment,distanceMm=distance,lockRotation=lock,flip=flip)
    def status(component):
        return next(row for row in c.tool('sw_components',document=a) if row['handle']==component)
    s.check('未配合组件明确欠约束',status(rear)['constrainedStatus']==2,status(rear))
    mate(root,haxis,rear,haxis,1,lock=True)
    s.check('仅同心锁转后仍有轴向自由度',status(rear)['constrainedStatus']==2,status(rear))
    mate(root,hfront,rear,hfront,5,distance=60,flip=True)
    s.check('同心加距离后完全约束',status(rear)['constrainedStatus']==3,status(rear))
    s.near('距离配合方向为正 z mm',status(rear)['transform'][11]*1000,60,1e-6)
    for host,component in [(root,front_sleeve),(rear,rear_sleeve)]:
        mate(host,haxis,component,saxis,1,lock=True)
        mate(host,hfront,component,sfront)
    mate(root,haxis,axle,xaxis,1,lock=True)
    mate(root,hfront,axle,shoulder,alignment=1)
    for comp,xy in zip(bolts,HOLES):
        mate(root,hole_axes[xy],comp,baxis,1,lock=True)
        mate(root,hfront,comp,bfront)
    positions={root:[0,0,0],rear:[0,0,60],front_sleeve:[0,0,0],rear_sleeve:[0,0,60],axle:[0,0,-4],
        **{comp:[*xy,0] for comp,xy in zip(bolts,HOLES)}}
    rows=c.tool('sw_components',document=a)
    for comp,xyz in positions.items():
        row=next(x for x in rows if x['handle']==comp)
        s.check('组件约束状态 '+row['name'],row['fixedComponent'] or row['constrainedStatus']==3,row['constrainedStatus'])
        s.check('组件定位精度 '+row['name'],all(abs(row['transform'][i+9]*1000-xyz[i])<1e-6 for i in range(3)),{'actualMm':[v*1000 for v in row['transform'][9:12]],'expectedMm':xyz})
    instance_names={r['handle']:r['name'] for r in rows}
    def expected_state(inactive):
        return dict(active=[name for handle,name in instance_names.items() if handle!=inactive],
                    suppressed=[instance_names[inactive]])
    baseline=c.tool('sw_interference',document=a)
    s.check('完整轴系 10 µm 径向间隙无干涉',baseline['complete'] and baseline['count']==0,baseline)
    # 选中无关的单个组件，验证检测不会继承选择范围而漏检。
    s.api(axle,'IComponent2','SetSuppression2',a,State=0)
    c.tool('sw_component_transform',document=a,component=gauge,translationMm=[0,0,10])
    conditions=[]
    for radius in [9.99,9.995,10,10.005,10.05]:
        s.active(probe); c.tool('sw_dimension_set',document=probe,name=probe_dim,value=radius*2)
        s.active(a); c.tool('sw_validate',document=a)
        c.tool('sw_select',document=a,entities=[rear])
        result=c.tool('sw_interference',document=a,expectations=expected_state(axle))
        s.check(f'R{radius} 主轴抑制且校验芯轴参与检查', result['acceptance']['status']=='pass', result['acceptance'])
        selection=c.tool('sw_select',document=a,readOnly=True)
        s.check(f'R{radius} 干涉检查后保留原选组件', selection['count']==1 and
                selection['items'][0]['entity']['ref']==rear, selection['count'])
        expected=max(0,PI*(radius**2-100)*10)
        s.check(f'R{radius} 检测范围完整',result['complete'] and len(result['suppressedComponents'])==1,result)
        s.near(f'R{radius} 校验过盈体积 mm³',result['totalVolumeMm3'],expected,1e-5)
        s.check(f'R{radius} 干涉组件对数量',result['count']==(1 if radius>10 else 0),result['count'])
        conditions.append({'radiusMm':radius,'radialClearanceMm':10-radius,'expectedMm3':expected,'result':result})
    # 恢复设计状态；测试芯轴抑制，不计入有效装配自由度。
    s.active(probe); c.tool('sw_dimension_set',document=probe,name=probe_dim,value=19.98)
    s.active(a); s.api(gauge,'IComponent2','SetSuppression2',a,State=0)
    s.api(axle,'IComponent2','SetSuppression2',a,State=2)
    final=c.tool('sw_validate',document=a)
    s.check('九个有效组件全部固定或完全约束',final['assembly']['activeComponents']==9 and final['assembly']['allActiveComponentsConstrained'],final['assembly'])
    final_interference=c.tool('sw_interference',document=a,expectations=expected_state(gauge))
    s.check('恢复主轴并抑制校验芯轴', final_interference['acceptance']['status']=='pass', final_interference['acceptance'])
    s.check('恢复后整装配零干涉',final_interference['complete'] and final_interference['count']==0,final_interference)
    s.capture(a,'双支承法兰轴系')
    c.tool('sw_document_save',document=a,path=str(s.output/'双支承法兰轴系.SLDASM'))
    import json
    (s.output/'interference-cases.json').write_text(json.dumps(conditions,ensure_ascii=False,indent=2),encoding='utf-8')
    # 关闭本场景的全部文档，再由原生装配恢复引用、配合和抑制状态。
    for document in [a,probe,bolt,shaft,sleeve,housing]:s.close(document)
    reopened=c.tool('sw_document_open',path=str(s.output/'双支承法兰轴系.SLDASM'))['document']['document']
    s.owned.append(reopened);s.active(reopened)
    restored=c.tool('sw_validate',document=reopened)
    s.check('重开原生装配保持完全约束',restored['rebuild'] and not restored['featureIssues'] and
        restored['assembly']['activeComponents']==9 and restored['assembly']['allActiveComponentsConstrained'],restored['assembly'])
    again=c.tool('sw_interference',document=reopened)
    s.check('重开原生装配保持零干涉',again['complete'] and again['count']==0,again)


def main():
    p=argparse.ArgumentParser(); p.add_argument('--dll',required=True); p.add_argument('--output',required=True)
    p.add_argument('--parts-only',action='store_true')
    p.add_argument('--shaft-only',action='store_true')
    p.add_argument('--assembly-from',type=Path,help='复用本测试生成的零件目录，只重跑装配诊断')
    args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        if args.assembly_from:
            s.model_directory=args.assembly_from
            docs=[]
            existing={str(Path(row['path']).resolve()).casefold() for row in s.before if row['path']}
            for name in ['法兰轴承座','精密衬套','阶梯润滑轴','简化紧固件','校验芯轴']:
                if str((args.assembly_from/(name+'.SLDPRT')).resolve()).casefold() in existing:
                    raise RuntimeError('诊断零件已在本轮测试前打开，拒绝接管其生命周期')
            for name in ['法兰轴承座','精密衬套','阶梯润滑轴','简化紧固件','校验芯轴']:
                d=s.c.tool('sw_document_open',path=str(args.assembly_from/(name+'.SLDPRT')),readOnly=False)['document']['document']
                docs.append(d);s.owned.append(d)
            dim=next(n for n in s.dimensions(docs[-1]) if n.startswith('D1@草图'))
            assembly(s,*docs,dim)
            return
        if args.shaft_only:
            build_shaft(s)
            return
        h,_=build_housing(s); b=build_sleeve(s); shaft=build_shaft(s)
        bolt,_=build_pin(s); gauge,dim=build_pin(s,True)
        if not args.parts_only: assembly(s,h,b,shaft,bolt,gauge,dim)


if __name__=='__main__': main()
