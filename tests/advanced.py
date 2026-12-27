"""阵列、扫描、放样机械组件：解析精度、显式约束、实例位置及装配干涉实测。"""
import argparse
import json
import math
from pathlib import Path
from real_helpers import Scenario
from mechanical import anchor

PI=math.pi


def positioned_circle(s,d,r,xy=(0,0)):
    c=s.circle(d,r,xy);dim=s.diameter(d,c,2*r)
    cp=s.api(c,'ISketchArc','GetCenterPoint2',d)['ref'];origin=s.origin(d)
    if abs(xy[0])+abs(xy[1])>1e-8:
        anchor(s,d,cp,xy)
        if abs(xy[1])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,cp],relation='sgHORIZONTALPOINTS2D')
        if abs(xy[0])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,cp],relation='sgVERTICALPOINTS2D')
    return c,dim


def circle_sketch(s,d,r,z=0,plane=None):
    args={'support':plane} if plane else {}
    sk=s.c.tool('sw_sketch_begin',document=d,**args)['sketch']['ref']
    xy=s.world_points(d,sk,[[0,0,z]])[0]
    s.check('偏置草图位于设计截面',abs(xy[2])<1e-7,xy)
    _,dim=positioned_circle(s,d,r,xy[:2]);return s.full(d),dim


def save_part(s,d,label,expected,box=None):
    planes=[f['handle'] for f in s.c.tool('sw_features',document=d) if f['type']=='RefPlane']
    s.c.tool('sw_select',document=d,entities=planes)
    s.api(d,'IModelDoc2','BlankRefGeom',d)
    s.c.tool('sw_select',document=d,entities=[])
    result=s.validate(d,label,expected,box)
    s.c.tool('sw_document_save',document=d,path=str(s.output/(label+'.SLDPRT')))
    exported=s.c.tool('sw_document_save',document=d,path=str(s.output/(label+'.step')))
    s.capture(d,label)
    s.advanced_cases.append({'name':label,'expectedMm3':expected,'actualMm3':result['volumeMm3'],
        'nativeVolumeMm3':result['nativeVolumeMm3'],'toleranceMm3':1e-4,'boxMm':box,
        'volumeIntegration':result.get('volumeIntegration'),'step':label+'.step','export':exported['precision']})
    return result


def cylinders(s,d,r):
    s.active(d)
    rows=[]
    for f in s.faces(d):
        surface=f['surface']['ref']
        if s.api(surface,'ISurface','IsCylinder',d):
            p=s.api(surface,'ISurface','CylinderParams',operation='get')
            if abs(p[6]*1000-r)<1e-6:rows.append((f,p))
    return rows


def check_centers(s,d,r,expected,label):
    actual=[tuple(p[i]*1000 for i in range(2)) for _,p in cylinders(s,d,r)]
    remaining=list(actual)
    for xy in expected:
        match=next((a for a in remaining if math.dist(a,xy)<1e-6),None)
        s.check(label+' 孔位 '+str(xy),match is not None,actual)
        remaining.remove(match)
    s.check(label+' 无额外孔',len(actual)==len(expected) and not remaining)


def radial_holes(s,d,axis_r,depth,r=2.1,count=8):
    s.c.tool('sw_sketch_begin',document=d);positioned_circle(s,d,r,[22,0]);sk=s.full(d)
    seed=s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=depth,cut=True,reverse=True,name='螺栓种子孔')['feature']['ref']
    axis=s.cylinder(d,axis_r)
    before=len(s.c.tool('sw_features',document=d))
    s.c.tool('sw_circular_pattern',document=d,features=[seed],axis=axis,count=8,angleDeg=60,equalSpacing=False,expect_error=True)
    s.check('重叠整圈参数未创建阵列',len(s.c.tool('sw_features',document=d))==before)
    pattern=s.c.tool('sw_circular_pattern',document=d,features=[seed],axis=axis,count=count,name='八孔圆周阵列')
    check_centers(s,d,r,[(22*math.cos(2*PI*i/count),22*math.sin(2*PI*i/count)) for i in range(count)],'圆周阵列')
    return pattern,seed


def base_plate(s):
    c=s.c;d=s.new();c.tool('sw_sketch_begin',document=d)
    lines=c.tool('sw_sketch_entities',document=d,entities=[{'kind':'rectangle','start':[-60,-40],'end':[60,40]}])['entities'][0]['objects']
    first=s.api(lines[0]['ref'],'ISketchLine','GetStartPoint2',d)['ref'];anchor(s,d,first,s.point(first,d)[:2])
    sk=s.full(d);c.tool('sw_extrude',document=d,sketch=sk,depthMm=12,name='歧管安装底板')
    s.disc(d,10,12,'中心流道',cut=True)
    c.tool('sw_sketch_begin',document=d);positioned_circle(s,d,3.1,[-45,-30]);sk=s.full(d)
    seed=c.tool('sw_extrude',document=d,sketch=sk,depthMm=12,cut=True,reverse=True,name='机架安装种子孔')['feature']['ref']
    directions=[]
    for item in lines:
        a=s.point(s.api(item['ref'],'ISketchLine','GetStartPoint2',d)['ref'],d)
        b=s.point(s.api(item['ref'],'ISketchLine','GetEndPoint2',d)['ref'],d)
        directions.append((item['ref'],a,b))
    x=next(h for h,a,b in directions if b[0]-a[0]>100);y=next(h for h,a,b in directions if b[1]-a[1]>50)
    before=len(c.tool('sw_features',document=d))
    c.tool('sw_linear_pattern',document=d,features=[seed],direction=x,count=1,spacingMm=30,expect_error=True)
    s.check('非法阵列数量未创建特征',len(c.tool('sw_features',document=d))==before)
    lp=c.tool('sw_linear_pattern',document=d,features=[seed],direction=x,count=4,spacingMm=30,direction2=y,count2=2,spacing2Mm=60,name='四乘二安装孔阵列')
    check_centers(s,d,3.1,[(x,y) for x in [-45,-15,15,45] for y in [-30,30]],'线性二维阵列')
    radial_holes(s,d,10,12)
    expected=120*80*12-PI*(10**2+8*3.1**2+8*2.1**2)*12
    save_part(s,d,'阵列安装底板',expected,[-60,-40,0,60,40,12])
    return d


def retaining_flange(s):
    d=s.new();c=s.c;c.tool('sw_sketch_begin',document=d)
    for r in [28,18.01]:positioned_circle(s,d,r)
    sk=s.full(d);c.tool('sw_extrude',document=d,sketch=sk,depthMm=6,name='压紧法兰环')
    radial_holes(s,d,28,6)
    save_part(s,d,'圆周孔压紧法兰',PI*(28**2-18.01**2-8*2.1**2)*6,[-28,-28,0,28,28,6])
    return d


def reducer(s):
    c=s.c;d=s.new();s.disc(d,19.5,4,'安装定位肩')
    base=next(f['handle'] for f in c.tool('sw_features',document=d) if f['type']=='RefPlane')
    before=len(c.tool('sw_features',document=d))
    c.tool('sw_reference_plane',document=d,reference=base,offsetMm=0,expect_error=True)
    s.check('零偏置未创建基准面',len(c.tool('sw_features',document=d))==before)
    planes={}
    for z in [4,21,38]:
        planes[z]=c.tool('sw_reference_plane',document=d,reference=base,offsetMm=z,name=f'过渡截面_{z}')['feature']['ref']
    outer=[circle_sketch(s,d,r,z,planes[z]) for z,r in [(4,18),(21,16.5),(38,14)]]
    profiles=[item[0] for item in outer]
    before=len(c.tool('sw_features',document=d))
    c.tool('sw_loft',document=d,profiles=[profiles[0],profiles[0]],expect_error=True)
    c.tool('sw_loft',document=d,profiles=profiles,mode='sectionwise',closed=True,expect_error=True)
    s.check('无效放样参数未创建特征',len(c.tool('sw_features',document=d))==before)
    loft=c.tool('sw_loft',document=d,profiles=profiles,mode='sectionwise',name='三截面外锥放样')
    s.check('三个外截面生成两段关联放样',len(loft['features'])==2)
    sk,_=circle_sketch(s,d,14,38,planes[38])
    c.tool('sw_extrude',document=d,sketch=sk,depthMm=10,name='弯管插接套筒')
    # 先切除轴肩流道，再以三个截面放样切除过渡流道。
    s.disc(d,10,4,'轴肩进口',cut=True)
    inside=[circle_sketch(s,d,r,z,planes[z])[0] for z,r in [(4,10),(21,8.5),(38,7.5)]]
    loft=c.tool('sw_loft',document=d,profiles=inside,cut=True,mode='sectionwise',name='三截面内锥流道')
    s.check('三个内截面生成两段关联切除',len(loft['features'])==2)
    end=s.planar(d,48,1);sk,_=circle_sketch(s,d,10,48,end)
    c.tool('sw_extrude',document=d,sketch=sk,depthMm=10,cut=True,name='精密弯管插孔')
    frustum=lambda a,b:17/3*(a*a+a*b+b*b)
    expected=PI*((19.5**2-10**2)*4+frustum(18,16.5)+frustum(16.5,14)-frustum(10,8.5)-frustum(8.5,7.5)+(14**2-10**2)*10)
    result=save_part(s,d,'三截面空心过渡接头',expected,[-19.5,-19.5,0,19.5,19.5,48])
    s.check('放样体积使用同轴圆边界积分',result['volumeIntegration']['method']=='analytic_axisymmetric_boundary')
    # 读回三组外轮廓和三组内轮廓的直径，不能用总量掩盖错截面。
    radii=[]
    for f in s.faces(d):
        surface=f['surface']['ref']
        if s.api(surface,'ISurface','IsCone',d):
            uv=s.api(f['handle'],'IFace2','GetUVBounds',d)
            ev=s.api(surface,'ISurface','Evaluate',d,UParam=(uv[0]+uv[1])/2,VParam=(uv[2]+uv[3])/2,NumUDeriv=0,NumVDeriv=0)
            z=ev[2]*1000;r=math.hypot(ev[0],ev[1])*1000
            expected_r=min([18-(z-4)*1.5/17,10-(z-4)*1.5/17] if z<21 else [16.5-(z-21)*2.5/17,8.5-(z-21)/17],key=lambda x:abs(x-r))
            s.near('放样中间截面半径',r,expected_r,1e-7);radii.append(r)
    s.check('四个内外过渡锥面均存在',len(radii)==4)
    # 改中间截面，证明两段都关联到该草图，而不是丢弃中间轮廓。
    middle=outer[1][1]['localName']
    c.tool('sw_dimension_set',document=d,name=middle,value=34)
    changed=expected+PI*(frustum(18,17)+frustum(17,14)-frustum(18,16.5)-frustum(16.5,14))
    s.validate(d,'中间截面参数驱动两段锥面',changed,[-19.5,-19.5,0,19.5,19.5,48])
    c.tool('sw_dimension_set',document=d,name=middle,value=33)
    s.validate(d,'恢复中间截面',expected)
    c.tool('sw_document_save',document=d,path=str(s.output/'三截面空心过渡接头.SLDPRT'),overwrite=True)
    return d


def elbow(s):
    c=s.c;d=s.new();path_sketch=c.tool('sw_sketch_begin',document=d)['sketch']['ref']
    arc=c.tool('sw_sketch_entities',document=d,entities=[{'kind':'arc','center':[0,0],'start':[30,0],'end':[0,30]}])['entities'][0]['objects']['ref']
    origin=s.origin(d);center=s.api(arc,'ISketchArc','GetCenterPoint2',d)['ref'];start=s.api(arc,'ISketchArc','GetStartPoint2',d)['ref'];end=s.api(arc,'ISketchArc','GetEndPoint2',d)['ref']
    for a,b,rel in [(origin,center,'sgCOINCIDENT'),(origin,start,'sgHORIZONTALPOINTS2D'),(origin,end,'sgVERTPOINTS2D')]:
        c.tool('sw_sketch_relation',document=d,entities=[a,b],relation=rel)
    # 点间竖直为 VERTPOINTS；VERTICAL 是线段约束，不能混用。
    vertical=c.tool('sw_api_describe',type='swConstraintType_e')['values']['swConstraintType_VERTPOINTS']
    relations=s.api(end,'ISketchPoint','GetRelations',d)
    types=[s.api(item['ref'],'ISketchRelation','GetRelationType',d) for item in relations]
    s.check('旧竖直参数确实创建关系对象',vertical in types,types)
    c.tool('sw_dimension_add',document=d,entities=[arc],positionMm=[40,40,0],value=30,dimensionType=5)
    line1=c.tool('sw_sketch_entities',document=d,entities=[{'kind':'line','start':[30,-10],'end':[30,0]}])['entities'][0]['objects']['ref']
    line2=c.tool('sw_sketch_entities',document=d,entities=[{'kind':'line','start':[0,30],'end':[-10,30]}])['entities'][0]['objects']['ref']
    for line,relation in [(line1,'sgVERTICAL2D'),(line2,'sgHORIZONTAL2D')]:
        c.tool('sw_sketch_relation',document=d,entities=[line],relation=relation)
        c.tool('sw_dimension_add',document=d,entities=[line],positionMm=[40,-20,0],value=10)
    for line,member,point in [(line1,'GetEndPoint2',start),(line2,'GetStartPoint2',end)]:
        lp=s.api(line,'ISketchLine',member,d)['ref'];c.tool('sw_sketch_relation',document=d,entities=[lp,point],relation='sgCOINCIDENT')
    s.check('扫描路径在自动补尺寸前已完全约束',s.api(path_sketch,'ISketch','GetConstrainedStatus',d)==3)
    path=s.full(d)
    # 本机 Top 平面法向为 -Y；显式检查偏置草图确实落在路径起点。
    top=[f for f in c.tool('sw_features',document=d) if f['type']=='RefPlane'][1]['handle']
    plane=c.tool('sw_reference_plane',document=d,reference=top,offsetMm=10,reverse=True,name='弯管入口截面')['feature']['ref']
    sk=c.tool('sw_sketch_begin',document=d,support=plane)['sketch']['ref'];xy=s.world_points(d,sk,[[30,-10,0]])[0]
    s.check('扫描截面通过路径起点',abs(xy[2])<1e-7,xy)
    _,diameter=positioned_circle(s,d,9.99,xy[:2]);profile=s.full(d)
    before=len(c.tool('sw_features',document=d))
    c.tool('sw_sweep',document=d,path=path,profile=profile,diameterMm=10,expect_error=True)
    c.tool('sw_sweep',document=d,path=path,diameterMm=-10,expect_error=True)
    s.check('无效扫描参数未创建特征',len(c.tool('sw_features',document=d))==before)
    c.tool('sw_sweep',document=d,path=path,profile=profile,name='弯管外轮廓扫描')
    c.tool('sw_sweep',document=d,path=path,diameterMm=10,cut=True,name='弯管内流道扫描切除')
    expected=PI*(9.99**2-5**2)*(20+30*PI/2)
    save_part(s,d,'带直段精密弯管',expected,[-10,-10,-9.99,39.99,39.99,9.99])
    return d,diameter['localName']


def bolt(s):
    c=s.c;d=s.new();s.disc(d,1.99,22,'螺栓杆')
    top=s.planar(d,22,1);sk,_=circle_sketch(s,d,3.5,22,top)
    c.tool('sw_extrude',document=d,sketch=sk,depthMm=3,name='螺栓头')
    save_part(s,d,'压紧螺栓',PI*(1.99**2*22+3.5**2*3),[-3.5,-3.5,0,3.5,3.5,25]);return d


def assembly(s,docs):
    c=s.c;base,flange,red=docs['base'],docs['flange'],docs['reducer'];pipe,diameter=docs['elbow'];fastener=docs['bolt']
    bax=s.cylinder(base,10);btop=s.planar(base,12,1)
    rax=s.cylinder(red,19.5);rbase=s.planar(red,0,-1);rshoulder=s.planar(red,4,1)
    socket=s.cylinder(red,10);floor=s.planar(red,38,1)
    fax=s.cylinder(flange,18.01);fbottom=s.planar(flange,0,-1);ftop=s.planar(flange,6,1)
    pax=next(f['handle'] for f,p in cylinders(s,pipe,9.99) if abs(abs(p[4])-1)<1e-8)
    pend=None
    for f in s.faces(pipe):
        if f['normal'] and abs(f['normal'][1]+1)<1e-8:
            p=s.api(f['surface']['ref'],'ISurface','PlaneParams',operation='get')
            if abs(p[4]*1000+10)<1e-7:pend=f['handle']
    s.check('弯管入口端面精确定位',pend is not None)
    boltaxis=s.cylinder(fastener,1.99);boltunder=s.planar(fastener,22,-1)
    boltxy=[(22*math.cos(i*PI/4),22*math.sin(i*PI/4)) for i in range(8)]
    holes=[s.cylinder(base,2.1,xy) for xy in boltxy]
    references={}
    for d,items in [(base,[bax,btop,*holes]),(flange,[fax,fbottom,ftop]),(red,[rax,rbase,rshoulder,socket,floor]),(pipe,[pax,pend]),(fastener,[boltaxis,boltunder])]:
        for entity in items:references[entity]=(d,c.tool('sw_reference_create',document=d,handle=entity)['base64'])
    a=s.new('assembly');directory=getattr(s,'model_directory',s.output)
    def add(filename,position,fixed=False):
        return c.tool('sw_component_add',document=a,path=str(directory/(filename+'.SLDPRT')),translationMm=position,fixedComponent=fixed)['component']['ref']
    plate=add('阵列安装底板',[0,0,0],True)
    nozzle=add('三截面空心过渡接头',[0.1,-0.1,12.1])
    clamp=add('圆周孔压紧法兰',[0.1,0.1,16.1])
    tube=add('带直段精密弯管',[-30,0,60]);rotation=[1,0,0,0,0,1,0,-1,0]
    c.tool('sw_component_transform',document=a,component=tube,translationMm=[-30,0,60],rotation=rotation)
    bolts=[add('压紧螺栓',[x+.1,y-.1,.1]) for x,y in boltxy]
    align=c.tool('sw_api_describe',type='swMateAlign_e')['values']['swMateAlignCLOSEST']
    def mapped(comp,entity):
        d,token=references[entity]
        fresh=c.tool('sw_reference_resolve',document=d,base64=token)['entity']['ref']
        return c.tool('sw_component_entity',document=a,component=comp,sourceEntity=fresh)['entity']['ref']
    mate_count=0
    def mate(c1,e1,c2,e2,kind=0,lock=False):
        nonlocal mate_count
        c.tool('sw_mate_add',document=a,entities=[mapped(c1,e1),mapped(c2,e2)],mateType=kind,alignment=align,lockRotation=lock)
        mate_count+=1
    mate(plate,bax,nozzle,rax,1,True);mate(plate,btop,nozzle,rbase)
    mate(nozzle,rax,clamp,fax,1,True);mate(nozzle,rshoulder,clamp,fbottom)
    mate(nozzle,socket,tube,pax,1,True)
    state=next(x for x in c.tool('sw_components',document=a) if x['handle']==tube)
    s.check('弯管同心锁转后仍保留轴向自由度',state['constrainedStatus']==2)
    mate(nozzle,floor,tube,pend)
    for comp,hole in zip(bolts,holes):
        mate(plate,hole,comp,boltaxis,1,True);mate(clamp,ftop,comp,boltunder)
    s.check('真实创建二十二个配合',mate_count==22)
    positions={plate:[0,0,0],nozzle:[0,0,12],clamp:[0,0,16],tube:[-30,0,60],**{b:[x,y,0] for b,(x,y) in zip(bolts,boltxy)}}
    rows=c.tool('sw_components',document=a)
    for handle,expected in positions.items():
        row=next(x for x in rows if x['handle']==handle)
        s.check('完整约束 '+row['name'],row['fixedComponent'] or row['constrainedStatus']==3,row['constrainedStatus'])
        actual=[x*1000 for x in row['transform'][9:12]]
        s.check('组件位置 '+row['name'],all(abs(x-y)<1e-6 for x,y in zip(actual,expected)),{'actualMm':actual,'expectedMm':expected})
    state=next(x for x in rows if x['handle']==tube)
    s.check('弯管空间旋转读回',all(abs(x-y)<1e-10 for x,y in zip(state['transform'][:9],rotation)),state['transform'])
    baseline=c.tool('sw_interference',document=a)
    s.check('完整十二组件装配无干涉',baseline['complete'] and baseline['count']==0,baseline)
    cases=[]
    for radius in [9.99,10,10.005,10.05]:
        s.active(pipe);c.tool('sw_dimension_set',document=pipe,name=diameter,value=2*radius)
        s.validate(pipe,f'弯管 R{radius}',PI*(radius**2-25)*(20+30*PI/2))
        s.active(a);report=c.tool('sw_validate',document=a)
        s.check('参数修改后装配约束保持',report['rebuild'] and not report['featureIssues'] and report['assembly']['allActiveComponentsConstrained'])
        c.tool('sw_select',document=a,entities=[bolts[-1]])
        actual=c.tool('sw_interference',document=a)
        expected=max(0,PI*(radius**2-100)*10)
        s.check(f'弯管 R{radius} 全范围干涉检查',actual['complete'] and actual['count']==(1 if radius>10 else 0),actual)
        s.near(f'弯管 R{radius} 干涉体积',actual['totalVolumeMm3'],expected,1e-5)
        if radius>10:s.check('干涉组件确为接头和弯管',len(actual['interferences'])==1 and set(actual['interferences'][0]['components'])=={'三截面空心过渡接头-1','带直段精密弯管-1'})
        cases.append({'radiusMm':radius,'expectedMm3':expected,'result':actual})
    s.active(pipe);c.tool('sw_dimension_set',document=pipe,name=diameter,value=19.98)
    c.tool('sw_document_save',document=pipe,path=str(directory/'带直段精密弯管.SLDPRT'),overwrite=True)
    s.active(a);c.tool('sw_validate',document=a)
    restored=c.tool('sw_interference',document=a);s.check('恢复设计直径后零干涉',restored['complete'] and restored['count']==0,restored)
    s.capture(a,'精密弯管歧管总成')
    c.tool('sw_document_save',document=a,path=str(s.output/'精密弯管歧管总成.SLDASM'))
    (s.output/'assembly-cases.json').write_text(json.dumps({'positions':rows,'mateCount':mate_count,'interference':cases},ensure_ascii=False,indent=2),encoding='utf8')
    for d in [a,fastener,pipe,red,flange,base]:s.close(d)
    reopened=c.tool('sw_document_open',path=str(s.output/'精密弯管歧管总成.SLDASM'))['document']['document'];s.owned.append(reopened);s.active(reopened)
    report=c.tool('sw_validate',document=reopened)
    s.check('总成重开保持十二组件及完全约束',report['rebuild'] and not report['featureIssues'] and report['assembly']['activeComponents']==12 and report['assembly']['allActiveComponentsConstrained'])
    again=c.tool('sw_interference',document=reopened);s.check('总成重开保持零干涉',again['complete'] and again['count']==0,again)


def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--output',required=True)
    p.add_argument('--assembly-from',type=Path,help='复用本测试生成的五类零件，仅诊断装配；完整验收不使用此选项')
    p.add_argument('--case',choices=['base','flange','reducer','elbow','bolt','all'],default='all');args=p.parse_args()
    with Scenario(args.dll,Path(args.output).resolve()) as s:
        s.advanced_cases=[]
        if args.assembly_from:
            s.model_directory=args.assembly_from.resolve();docs={}
            names={'base':'阵列安装底板','flange':'圆周孔压紧法兰','reducer':'三截面空心过渡接头','elbow':'带直段精密弯管','bolt':'压紧螺栓'}
            existing={str(Path(row['path']).resolve()).casefold() for row in s.before if row['path']}
            for name in names.values():
                if str(s.model_directory/(name+'.SLDPRT')).casefold() in existing:raise RuntimeError('诊断零件已打开，拒绝接管其生命周期')
            for key,name in names.items():
                d=s.c.tool('sw_document_open',path=str(s.model_directory/(name+'.SLDPRT')),readOnly=False)['document']['document'];s.owned.append(d);docs[key]=d
            dims=[dim for f in s.c.tool('sw_features',document=docs['elbow']) for dim in f['dimensions'] if abs(dim['systemValue']-.01998)<1e-10]
            s.check('恢复弯管驱动直径唯一',len(dims)==1)
            docs['elbow']=(docs['elbow'],dims[0]['localName'])
            assembly(s,docs);return
        builders={'base':base_plate,'flange':retaining_flange,'reducer':reducer,'elbow':elbow,'bolt':bolt}
        docs={}
        for key,builder in builders.items():
            if args.case in ['all',key]:docs[key]=builder(s)
        (s.output/'geometry-cases.json').write_text(json.dumps(s.advanced_cases,ensure_ascii=False,indent=2),encoding='utf-8')
        if args.case=='all':assembly(s,docs)


if __name__=='__main__':main()
