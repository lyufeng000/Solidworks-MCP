"""导引特征、显式解析构造和九组件夹具实测；沿用原有严格容差。"""
import argparse
import json
import math
from pathlib import Path
from real_helpers import Scenario
from guided import plane,begin_world,rectangle,circle,line,arc,definition
from advanced import positioned_circle,check_centers

PI=math.pi
VOL_TOL=1e-4
CURVE_TOL=1e-6


def pierced_profile(s,d,support,guide,r):
    gsk=s.api(guide,'IFeature','GetSpecificFeature2',d)['ref']
    segment=s.api(gsk,'ISketch','GetSketchSegments',d)[0]['ref']
    sk,_=begin_world(s,d,support,[[0,0,0]])
    c=s.circle(d,r)
    sm=s.api(d,'IModelDoc2','SketchManager',operation='get')['ref']
    pt=s.api(sm,'ISketchManager','CreatePoint',d,X=r/1000,Y=0.,Z=0.)['ref']
    s.c.tool('sw_sketch_relation',document=d,entities=[pt,segment],relation='sgATPIERCE')
    s.c.tool('sw_sketch_relation',document=d,entities=[pt,c],relation='sgCOINCIDENT')
    relations=s.api(pt,'ISketchPoint','GetRelations',d)
    kinds=[s.api(x['ref'],'ISketchRelation','GetRelationType',d) for x in relations]
    s.check('截面实际存在 Pierce 关系',40 in kinds,kinds)
    s.check('Pierce 驱动半径且自动补尺寸前完全约束',s.api(sk,'ISketch','GetConstrainedStatus',d)==3)
    return s.full(d)


def boundary(s,d,label,guides,target='edges',required=True):
    result=s.c.tool('sw_curve_check',document=d,sketches=guides,target=target,toleranceMm=CURVE_TOL,samplesPerSegment=65)
    row={'name':label,'actual':result['maximumDistanceMm'],'expected':0.,'tolerance':CURVE_TOL,
         'passed':result['sampledDeviationWithinTolerance'],'measurement':result}
    s.geometry_observations.append(row)
    if required:s.check(label+' 导引边界偏差达标',row['passed'],result)
    return result


def record_part(s,d,label,expected,box=None,required=True):
    v=s.validate(d,label,box=box)
    s.check(label+' 单一实体',v['solidBodies']==1)
    error=abs(v['volumeMm3']-expected)
    s.precision_observations.append({'name':label+' SW 体积 mm³','actual':v['volumeMm3'],'expected':expected,
        'absoluteError':error,'tolerance':VOL_TOL,'passed':error<=VOL_TOL,'nativeVolumeMm3':v['nativeVolumeMm3']})
    if required:s.near(label+' 严格体积',v['volumeMm3'],expected,VOL_TOL)
    s.c.tool('sw_document_save',document=d,path=str(s.output/(label+'.SLDPRT')))
    # 原始 STEP 与精细 STEP 分开保存，暴露导出或积分偏差。
    s.c.tool('sw_document_save',document=d,path=str(s.output/(label+'-raw.step')),precise=False)
    precision=v.get('volumeRefinement');converged=not precision or precision['converged']
    step=label+'.step'
    if converged:
        saved=s.c.tool('sw_document_save',document=d,path=str(s.output/step))
    else:
        rejected=s.c.tool('sw_document_save',document=d,path=str(s.output/step),expect_error=True)
        s.check(label+' 未收敛 STEP 拒绝输出',not (s.output/step).exists(),rejected)
        step=None;saved=None
    s.capture(d,label)
    row={'name':label,'expectedMm3':expected,'actualMm3':v['volumeMm3'],'nativeVolumeMm3':v['nativeVolumeMm3'],
         'strictVolumePassed':error<=VOL_TOL,'requiredBaseline':required,'boxMm':box,'step':step,
         'rawStep':label+'-raw.step','export':saved,'validation':v}
    s.guided_cases.append(row)
    return v


def holes(s,d,centers,r,depth,name):
    s.c.tool('sw_sketch_begin',document=d)
    for xy in centers:positioned_circle(s,d,r,xy)
    sk=s.full(d)
    s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=depth,cut=True,reverse=True,name=name)


def nozzle_volume(r=16):
    a=5+2/3
    return PI*(r*r*2+10/3*(a*a+a*9+81)-12/3*(4+6+9)-4*1.6**2*2)


def nozzle(s):
    d=s.new();front=plane(s,d,0);top=plane(s,d,1)
    path=line(s,d,top,[0,0,0],[0,0,12])
    outer=line(s,d,top,[5,0,0],[9,0,12]);profile=pierced_profile(s,d,front,outer,5)
    count=len(s.c.tool('sw_features',document=d))
    s.c.tool('sw_sweep',document=d,path=path,profile=profile,guides=[outer],mode='analytic',expect_error=True)
    s.check('不支持的解析导引在建模前拒绝且没有残留特征',len(s.c.tool('sw_features',document=d))==count)
    feature=s.c.tool('sw_sweep',document=d,path=path,profile=profile,guides=[outer],name='Pierce外锥导引扫描')
    definition(s,d,feature['feature']['ref'],'ISweepFeatureData',1)
    s.validate(d,'导引外锥',PI*12/3*(25+45+81),[-9,-9,0,9,9,12])
    boundary(s,d,'直线导引外锥', [outer],target='faces')
    # 与内部路径对照，防止偏差工具总是返回通过。
    negative=s.c.tool('sw_curve_check',document=d,sketches=[path],target='faces',toleranceMm=CURVE_TOL)
    s.check('内部中心路径明确不在实体表面',not negative['sampledDeviationWithinTolerance'] and negative['maximumDistanceMm']>1,negative)
    s.c.tool('sw_curve_check',document=d,sketches=[outer],samplesPerSegment=2,expect_error=True)
    flange,_=s.disc(d,16,2,'四孔定位法兰')
    inner=line(s,d,top,[2,0,0],[3,0,12]);profile=pierced_profile(s,d,front,inner,2)
    feature=s.c.tool('sw_sweep',document=d,path=path,profile=profile,guides=[inner],cut=True,name='Pierce内锥导引切除')
    definition(s,d,feature['feature']['ref'],'ISweepFeatureData',1)
    boundary(s,d,'直线导引内锥切除',[inner],target='faces')
    centers=[(12,0),(0,12),(-12,0),(0,-12)]
    holes(s,d,centers,1.6,2,'四个法兰安装孔');check_centers(s,d,1.6,centers,'喷口安装孔')
    record_part(s,d,'双导引精密喷口',nozzle_volume(),[-16,-16,0,16,16,12])
    return d,flange['localName']


def block(s):
    d=s.new();sections=[rectangle(s,d,plane(s,d,0),[-5,-3,0],[5,3,0]),
                        rectangle(s,d,plane(s,d,0,12),[-9,-3,12],[9,3,12])]
    guides=[]
    for y in [-3,3]:
        p=plane(s,d,1,y)
        for sign in [-1,1]:guides.append(line(s,d,p,[5*sign,y,0],[9*sign,y,12]))
    before=len(s.c.tool('sw_features',document=d))
    s.c.tool('sw_loft',document=d,profiles=sections,guides=guides,guideInfluence=4,expect_error=True)
    s.check('无效导引影响范围未创建特征',len(s.c.tool('sw_features',document=d))==before)
    result=s.c.tool('sw_loft',document=d,profiles=sections,guides=guides,name='四直线导引分流体')
    definition(s,d,result['feature']['ref'],'ILoftFeatureData',4,False,2)
    boundary(s,d,'四直线导引放样',guides)
    holes(s,d,[(-3,0),(0,0),(3,0)],.8,12,'三条冷却通道')
    record_part(s,d,'四导引冷却分流块',1008-3*PI*.8**2*12,[-9,-3,0,9,3,12])
    return d


def fixture(s):
    d=s.new();sk=rectangle(s,d,plane(s,d,0),[-60,-40,0],[60,40,0])
    s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=6,name='夹具基板')
    holes(s,d,[(-25,0),(25,0)],6,6,'两条喷口通道')
    holes(s,d,[(0,-25),(0,25)],.8,6,'分流块定位孔')
    holes(s,d,[(-50,-30),(-50,30),(50,-30),(50,30)],3.1,6,'四角螺栓通孔')
    support=s.planar(d,6,1);sk,pts=begin_world(s,d,support,[[-25,0,6],[25,0,6]])
    for p in pts:positioned_circle(s,d,16.01,p[:2])
    sk=s.full(d);s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=2,cut=True,name='十微米径向间隙定位沉孔')
    expected=120*80*6-PI*(2*36*6+2*.8**2*6+4*3.1**2*6+2*(16.01**2-36)*2)
    record_part(s,d,'双喷口定位夹具',expected,[-60,-40,0,60,40,6])
    return d


def bolt(s):
    d=s.new();s.disc(d,2.99,6,'螺杆')
    p=s.planar(d,6,1);sk=circle(s,d,p,[0,0,6],4.99)
    s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=2,name='螺栓头')
    record_part(s,d,'夹具定位螺栓',PI*(2.99**2*6+4.99**2*2),[-4.99,-4.99,0,4.99,4.99,8])
    return d


def assembly(s,base,nozzle_info,diverter,fastener):
    n,diameter=nozzle_info;c=s.c;references={}
    def remember(d,entity):
        references[entity]=(d,c.tool('sw_reference_create',document=d,handle=entity)['base64']);return entity
    entities={}
    for key,d,r in [('nozzle',n,16),('block',diverter,.8),('bolt',fastener,2.99)]:
        entities[key]=(remember(d,s.cylinder(d,r,(0,0))),remember(d,s.planar(d,6 if key=='bolt' else 0,-1)))
    s.active(base)
    floor=remember(base,s.planar(base,4));top=remember(base,s.planar(base,6,1))
    nxy=[(-25,0),(25,0)];bxy=[(0,-25),(0,25)];boltxy=[(-50,-30),(-50,30),(50,-30),(50,30)]
    axes={xy:remember(base,s.cylinder(base,r,xy)) for r,centers in [(6,nxy),(.8,bxy),(3.1,boltxy)] for xy in centers}
    a=s.new('assembly')
    directory=getattr(s,'model_directory',s.output)
    def add(name,xyz,fixed=False):return c.tool('sw_component_add',document=a,path=str(directory/(name+'.SLDPRT')),translationMm=xyz,fixedComponent=fixed)['component']['ref']
    root=add('双喷口定位夹具',[0,0,0],True)
    parts=[('nozzle',xy,4,add('双导引精密喷口',[xy[0]+.1,xy[1]-.1,4.2])) for xy in nxy]
    parts += [('block',xy,6,add('四导引冷却分流块',[xy[0]+.1,xy[1]-.1,6.2])) for xy in bxy]
    parts += [('bolt',xy,0,add('夹具定位螺栓',[xy[0]+.1,xy[1]-.1,.2])) for xy in boltxy]
    align=c.tool('sw_api_describe',type='swMateAlign_e')['values']['swMateAlignCLOSEST']
    def mapped(component,entity):
        doc,token=references[entity];source=c.tool('sw_reference_resolve',document=doc,base64=token)['entity']['ref']
        return c.tool('sw_component_entity',document=a,component=component,sourceEntity=source)['entity']['ref']
    for kind,xy,z,component in parts:
        axis,end=entities[kind]
        c.tool('sw_mate_add',document=a,entities=[mapped(root,axes[xy]),mapped(component,axis)],mateType=1,alignment=align,lockRotation=True)
        state=next(row for row in c.tool('sw_components',document=a) if row['handle']==component)
        s.check(kind+' 同心锁转后保留轴向自由度',state['constrainedStatus']==2)
        c.tool('sw_mate_add',document=a,entities=[mapped(root,floor if kind=='nozzle' else top),mapped(component,end)],mateType=0,alignment=align)
    v=c.tool('sw_validate',document=a)
    s.check('九组件十六配合完全约束',v['rebuild'] and not v['featureIssues'] and v['assembly']['activeComponents']==9 and v['assembly']['allActiveComponentsConstrained'],v['assembly'])
    rows=c.tool('sw_components',document=a)
    for kind,xy,z,component in parts:
        row=next(r for r in rows if r['handle']==component);actual=[v*1000 for v in row['transform'][9:12]]
        s.check(kind+' 定位精度',all(abs(x-y)<=1e-6 for x,y in zip(actual,[*xy,z])),actual)
        s.check(kind+' 旋转姿态精度',all(abs(x-y)<=1e-10 for x,y in zip(row['transform'][:9],[1,0,0,0,1,0,0,0,1])),row['transform'][:9])
    baseline=c.tool('sw_interference',document=a);s.check('设计状态完整装配零干涉',baseline['complete'] and baseline['count']==0,baseline)
    observations=[]
    for radius in [16,16.01,16.015,16.06]:
        s.active(n);c.tool('sw_dimension_set',document=n,name=diameter,value=radius*2)
        s.validate(n,f'喷口定位半径 {radius}',nozzle_volume(radius))
        s.active(a);v=c.tool('sw_validate',document=a)
        s.check('参数改变后约束保持',v['rebuild'] and not v['featureIssues'] and v['assembly']['allActiveComponentsConstrained'])
        c.tool('sw_select',document=a,entities=[parts[-1][3]])
        report=c.tool('sw_interference',document=a)
        expected=2*max(0,PI*(radius**2-16.01**2)*2)
        s.check(f'R{radius} 全装配干涉对数',report['complete'] and report['count']==(2 if radius>16.01 else 0),report)
        s.near(f'R{radius} 双喷口干涉体积',report['totalVolumeMm3'],expected,1e-5)
        if radius>16.01:s.check('干涉仅限夹具与两喷口',all(any('双导引精密喷口' in name for name in pair['components']) and any('双喷口定位夹具' in name for name in pair['components']) for pair in report['interferences']))
        observations.append({'radiusMm':radius,'expectedMm3':expected,'report':report})
    s.active(n);c.tool('sw_dimension_set',document=n,name=diameter,value=32)
    c.tool('sw_document_save',document=n,path=str(directory/'双导引精密喷口.SLDPRT'),overwrite=True)
    s.active(a);c.tool('sw_validate',document=a)
    s.capture(a,'双导引喷口冷却夹具总成')
    c.tool('sw_document_save',document=a,path=str(s.output/'双导引喷口冷却夹具总成.SLDASM'))
    (s.output/'assembly-cases.json').write_text(json.dumps({'componentCount':9,'mateCount':16,'positions':rows,'interference':observations},ensure_ascii=False,indent=2),encoding='utf8')
    for doc in [a,fastener,diverter,n,base]:s.close(doc)
    reopened=c.tool('sw_document_open',path=str(s.output/'双导引喷口冷却夹具总成.SLDASM'))['document']['document'];s.owned.append(reopened);s.active(reopened)
    report=c.tool('sw_validate',document=reopened)
    s.check('重开保持九组件完整约束',report['rebuild'] and not report['featureIssues'] and report['assembly']['activeComponents']==9 and report['assembly']['allActiveComponentsConstrained'])
    interference=c.tool('sw_interference',document=reopened);s.check('恢复参数后重开零干涉',interference['complete'] and interference['count']==0,interference)
    s.close(reopened)


def diagnostics(s):
    # v0.5 原生 Blend/Sweep 偏差保留在旧证据；v0.6 明确请求解析算法。
    d=s.new();sections=[rectangle(s,d,plane(s,d,0),[-5,-3,0],[5,3,0]),rectangle(s,d,plane(s,d,0,12),[-9,-3,12],[9,3,12])]
    guides=[]
    for y in [-3,3]:
        p=plane(s,d,1,y)
        for sign in [-1,1]:guides.append(arc(s,d,p,[25*sign,y,0],[5*sign,y,0],[9*sign,y,12]))
    result=s.c.tool('sw_loft',document=d,profiles=sections,guides=guides,mode='analytic',name='四圆弧导引变截面流道')
    analytic_definition(s,d,result,'arc_translation',4,2)
    boundary(s,d,'四圆弧导引放样',guides)
    record_part(s,d,'圆弧导引放样检验件',12*(300-.5*(192+400*math.asin(.6))),[-9,-3,0,9,3,12]);s.close(d)
    d=s.new();front=plane(s,d,0);top=plane(s,d,1)
    path=line(s,d,top,[0,0,0],[0,0,12]);guide=arc(s,d,top,[25,0,0],[5,0,0],[9,0,12])
    profile=pierced_profile(s,d,front,guide,5)
    result=s.c.tool('sw_sweep',document=d,path=path,profile=profile,guides=[guide],mode='analytic',name='圆弧导引喷口')
    analytic_definition(s,d,result,'arc_revolution',1,1)
    boundary(s,d,'圆弧导引扫描',[guide],target='faces')
    record_part(s,d,'圆弧导引扫描检验件',PI*(1025*12-12**3/3-25*(192+400*math.asin(.6))),[-9,-9,0,9,9,12]);s.close(d)
    d=s.new();xz=plane(s,d,1);yz=plane(s,d,2)
    sections=[rectangle(s,d,xz,[27,0,-3],[33,0,3]),rectangle(s,d,yz,[0,27,-3],[0,33,3]),
              rectangle(s,d,xz,[-27,0,-3],[-33,0,3]),rectangle(s,d,yz,[0,-27,-3],[0,-33,3])]
    guides=[]
    for z in [-3,3]:
        p=plane(s,d,0,z)
        for r in [27,33]:guides.append(circle(s,d,p,[0,0,z],r))
    result=s.c.tool('sw_loft',document=d,profiles=sections,guides=guides,closed=True,mode='analytic',name='四圆导引闭合放样环')
    analytic_definition(s,d,result,'annular_translation',4,4)
    boundary(s,d,'四圆导引闭合放样',guides)
    record_part(s,d,'闭合导引放样检验环',PI*(33**2-27**2)*6,[-33,-33,-3,33,33,3]);s.close(d)


def analytic_definition(s,d,result,kind,guides,profiles):
    p=result['parameters']
    s.check('解析算法及全部输入数量明确披露',p['mode']=='analytic' and p['algorithm']==kind and not p['nativeInterpolation'] and p['guideCount']==guides and p['profileCount']==profiles,p)
    v=result['validation'];s.check('持久化解析输入与原生关联特征一致',len(v['analyticGuided'])==1 and all(x['valid'] for x in v['analyticGuided']),v['analyticGuided'])
    s.check('解析实体无需体积补偿或边界细分',v['volumeRefinement'] is None and v['volumeIntegration'] is None)


def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--output',required=True)
    p.add_argument('--case',choices=['all','positive','diagnostics'],default='all')
    p.add_argument('--assembly-from',type=Path,help='仅诊断装配；完整验收不使用此选项');args=p.parse_args()
    with Scenario(args.dll,Path(args.output).resolve()) as s:
        s.guided_cases=[]
        try:
            if args.assembly_from:
                s.model_directory=args.assembly_from.resolve();docs=[]
                opened={str(Path(x['path']).resolve()).casefold() for x in s.before if x['path']}
                for name in ['双喷口定位夹具','双导引精密喷口','四导引冷却分流块','夹具定位螺栓']:
                    path=s.model_directory/(name+'.SLDPRT')
                    if str(path).casefold() in opened:raise RuntimeError('诊断零件已打开，拒绝接管生命周期')
                    d=s.c.tool('sw_document_open',path=str(path),readOnly=False)['document']['document'];s.owned.append(d);docs.append(d)
                dims=list({dim['localName']:dim for f in s.c.tool('sw_features',document=docs[1]) for dim in f['dimensions'] if abs(dim['systemValue']-.032)<1e-10}.values())
                s.check('恢复喷口法兰驱动直径唯一',len(dims)==1)
                assembly(s,docs[0],(docs[1],dims[0]['localName']),docs[2],docs[3]);return
            if args.case in ['all','positive']:
                n=nozzle(s);b=block(s);f=fixture(s);fastener=bolt(s);assembly(s,f,n,b,fastener)
            if args.case in ['all','diagnostics']:diagnostics(s)
        finally:
            (s.output/'geometry-cases.json').write_text(json.dumps(s.guided_cases,ensure_ascii=False,indent=2),encoding='utf8')


if __name__=='__main__':main()
