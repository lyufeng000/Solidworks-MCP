"""样条导引、受控扭转和机械夹具实机验收；固定原有精度阈值。"""
import argparse,json,math
from pathlib import Path
from real_helpers import Scenario
from guided import plane,begin_world,rectangle,line
from guided_acceptance import boundary,holes,bolt

PI=math.pi

def record(s,d,name,expected,box,parameters):
    v=s.validate(d,name,expected,box)
    s.precision_observations.append(dict(name=name,actual=v['volumeMm3'],expected=expected,
        tolerance=1e-4,passed=abs(v['volumeMm3']-expected)<=1e-4))
    s.c.tool('sw_document_save',document=d,path=str(s.output/(name+'.SLDPRT')))
    raw=s.c.tool('sw_document_save',document=d,path=str(s.output/(name+'-raw.step')),precise=False)
    exported=s.c.tool('sw_document_save',document=d,path=str(s.output/(name+'.step')))
    s.capture(d,name)
    s.cases.append(dict(name=name,expectedMm3=expected,boxMm=box,parameters=parameters,
        step=name+'.step',rawStep=name+'-raw.step',validation=v,export=exported))
    return v

def spline_block(s,a=5,b=9,length=12,width=6,cooling=True):
    d=s.new();c=s.c
    sections=[rectangle(s,d,plane(s,d,0),[-a,-width/2,0],[a,width/2,0]),
              rectangle(s,d,plane(s,d,0,length),[-b,-width/2,length],[b,width/2,length])]
    guides=[]
    for y in [-width/2,width/2]:
        support=plane(s,d,1,y)
        for sign in [-1,1]:
            sk,pts=begin_world(s,d,support,[[sign*x,y,z] for x,z in [(a,0),(a,length/3),(b,2*length/3),(b,length)]])
            before=s.api(sk,'ISketch','GetSketchSegments',d)
            c.tool('sw_sketch_spline',document=d,controlPointsMm=[p[:2] for p in pts],knots=[0]*3+[1]*5,expect_error=True)
            s.check('错误节点在创建前拒绝',s.api(sk,'ISketch','GetSketchSegments',d)==before)
            created=c.tool('sw_sketch_spline',document=d,controlPointsMm=[p[:2] for p in pts],fixedShape=True)
            s.check('样条控制点定义与实际曲线一致',created['maximumReadbackDeviationMm']<=1e-7 and created['constrainedStatus']==3,created)
            guides.append(c.tool('sw_sketch_end',document=d)['feature']['ref'])
    result=c.tool('sw_loft',document=d,profiles=sections,guides=guides,guideInfluence=3,name='四三次样条导引流道')
    s.check('原生全局导引放样定义已读回',result['parameters']['definitionVerified'] and result['parameters']['guideInfluence']==3)
    boundary(s,d,'样条导引流道',guides)
    if cooling:holes(s,d,[(-3,0),(0,0),(3,0)],.8,length,'三条独立冷却通道')
    expected=width*(a+b)*length-(3*PI*.8**2*length if cooling else 0)
    name='样条导引冷却分流块' if cooling else '样条导引尺寸变体'
    record(s,d,name,expected,[-b,-width/2,0,b,width/2,length],dict(kind='spline',a=a,b=b,length=length,width=width,cooling=cooling))
    return d

def twist_boundary(s,d,label,angle,width,height,length,required=True):
    maximum=0.;points=0;surfaces=0
    for face in s.faces(d):
        sf=face['surface']['ref']
        if s.api(sf,'ISurface','Identity',d)!=4006:continue
        uv=s.api(face['handle'],'IFace2','GetUVBounds',d);surfaces+=1
        for i in range(9):
            for j in range(33):
                ev=s.api(sf,'ISurface','Evaluate',d,UParam=uv[0]+(uv[1]-uv[0])*i/8,VParam=uv[2]+(uv[3]-uv[2])*j/32,NumUDeriv=0,NumVDeriv=0)
                x,y,z=[v*1000 for v in ev[:3]];theta=math.radians(angle)*z/length
                a=x*math.cos(theta)+y*math.sin(theta);b=-x*math.sin(theta)+y*math.cos(theta)
                maximum=max(maximum,min(abs(abs(a)-width/2),abs(abs(b)-height/2)));points+=1
    row=dict(name=label+' 全截面扭转边界',actual=maximum,expected=0,tolerance=1e-6,passed=surfaces==4 and maximum<=1e-6,samples=points)
    if required:s.geometry_observations.append(row);s.check(row['name'],row['passed'],row)
    return row

def rotor_volume(radius=4,width=4,height=2,length=20):return width*height*(length-2)+PI*radius**2*2-PI*.4**2*length

def twist(s,angle=90,width=4,height=2,length=20,machined=False):
    c=s.c;d=s.new();profile=rectangle(s,d,plane(s,d,0),[-width/2,-height/2,0],[width/2,height/2,0]);path=line(s,d,plane(s,d,1),[0,0,0],[0,0,length])
    path_name=s.api(path,'IFeature','Name',d,operation='get')
    c.tool('sw_sweep',document=d,profile=profile,path=path,mode='polynomial',twistAngleDeg=361,expect_error=True)
    s.check('超范围角度不生成实体',c.tool('sw_validate',document=d)['solidBodies']==0)
    result=c.tool('sw_sweep',document=d,profile=profile,path=path,mode='polynomial',twistAngleDeg=angle,name='有界误差扭转轴')
    s.check('显式构造模式和误差预算披露',result['type']=='BaseBody' and not result['parameters']['nativeInterpolation'] and result['parameters']['interpolationBoundMm']<1e-8,result['parameters'])
    s.check('源草图一致性约束有效',all(x['valid'] for x in result['validation']['polynomialTwist']))
    twist_boundary(s,d,f'{angle}度扭转轴',angle,width,height,length)
    flange=None
    if machined:
        flange,_=s.disc(d,4,2,'可调配合定位法兰');holes(s,d,[(0,0)],.4,length,'轴向润滑通孔')
    radius=math.hypot(width/2,height/2)
    expected=rotor_volume() if machined else width*height*length
    name='样条扭转润滑转子' if machined else f'扭转{angle}度尺寸检验件'
    box=[-4,-4,0,4,4,length] if machined else [-radius,-radius,0,radius,radius,length]
    record(s,d,name,expected,box,dict(kind='twist',angle=angle,width=width,height=height,length=length,machined=machined))
    # 生成实体不能假装随源尺寸自动更新；明确检测、拒绝保存，并恢复原值。
    dim=next(x for f in c.tool('sw_features',document=d) if f['name']==path_name for x in f['dimensions'] if abs(x['systemValue']-length/1000)<1e-10)
    changed=c.tool('sw_dimension_set',document=d,name=dim['localName'],value=length+1)
    s.check('修改源路径会使结果一致性检查失败',not changed['validation']['rebuild'] and any(not x['valid'] for x in changed['validation']['polynomialTwist']))
    rejected=s.output/(name+'-不应保存.SLDPRT');c.tool('sw_document_save',document=d,path=str(rejected),expect_error=True);s.check('失效输入禁止保存',not rejected.exists())
    c.tool('sw_dimension_set',document=d,name=dim['localName'],value=length)
    s.validate(d,'恢复扭转源参数',expected,box)
    c.tool('sw_document_save',document=d,path=str(s.output/(name+'.SLDPRT')),overwrite=True)
    return d,flange['localName'] if flange else None

def fixture(s):
    from mechanical import anchor
    d=s.new()
    _,pts=begin_world(s,d,plane(s,d,0),[[-60,-40,0],[60,40,0]])
    # 基板曾在完全约束后变成 80 × 80。绘制时关闭自动捕捉，开孔前核对实体。
    lines=s.c.tool('sw_sketch_entities',document=d,inferRelations=False,
        entities=[dict(kind='rectangle',start=pts[0][:2],end=pts[1][:2])])['entities'][0]['objects']
    corner=s.api(lines[0]['ref'],'ISketchLine','GetStartPoint2',d)['ref']
    anchor(s,d,corner,s.point(corner,d)[:2])
    sk=s.full(d)
    s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=6,name='基板')
    s.validate(d,'开孔前夹具基板',120*80*6,[-60,-40,0,60,40,6])
    holes(s,d,[(-25,0),(25,0)],2.5,6,'两条转子让位孔');holes(s,d,[(0,-25),(0,25)],.8,6,'分流块定位孔')
    holes(s,d,[(-50,-30),(-50,30),(50,-30),(50,30)],3.1,6,'螺栓孔')
    from advanced import positioned_circle
    sk,pts=begin_world(s,d,s.planar(d,6,1),[[-25,0,6],[25,0,6]])
    for p in pts:positioned_circle(s,d,4.01,p[:2])
    sk=s.full(d);s.c.tool('sw_extrude',document=d,sketch=sk,depthMm=2,cut=True,name='十微米间隙定位沉孔')
    expected=120*80*6-PI*(2*2.5**2*6+2*.8**2*6+4*3.1**2*6+2*(4.01**2-2.5**2)*2)
    record(s,d,'扭转转子冷却夹具',expected,[-60,-40,0,60,40,6],dict(kind='fixture'))
    return d

def assembly(s,base,rotor,block,fastener):
    # 与前轮夹具相同的完整约束方法，换成实测的样条/扭转机械零件。
    from freeform_assembly import run
    run(s,base,rotor,block,fastener)

def native_control(s):
    d=s.new();profile=rectangle(s,d,plane(s,d,0),[-2,-1,0],[2,1,0]);path=line(s,d,plane(s,d,1),[0,0,0],[0,0,20])
    result=s.c.tool('sw_sweep',document=d,profile=profile,path=path,twistAngleDeg=90,mode='native')
    s.check('原生恒定扭转参数经官方定义读回',result['parameters']['twistAngleDeg']==90 and result['parameters']['definitionVerified'])
    measured=twist_boundary(s,d,'原生扭转失败对照',90,4,2,20,False)
    s.check('精度检查能识别原生扭转的实际超差',not measured['passed'] and measured['actual']>1e-6,measured)
    s.c.tool('sw_document_save',document=d,path=str(s.output/'原生扭转失败对照.SLDPRT'))
    s.c.tool('sw_document_save',document=d,path=str(s.output/'原生扭转失败对照-raw.step'),precise=False)
    (s.output/'native-control.json').write_text(json.dumps(dict(expectedAcceptance=False,measurement=measured,validation=result['validation']),ensure_ascii=False,indent=2),encoding='utf8')
    s.close(d)

def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--output',required=True);p.add_argument('--case',choices=['all','spline','twist'],default='all');args=p.parse_args()
    with Scenario(args.dll,Path(args.output).resolve()) as s:
        s.cases=[];s.guided_cases=[]
        try:
            if args.case=='spline':spline_block(s);return
            if args.case=='twist':twist(s,machined=True);return
            block=spline_block(s);rotor=twist(s,machined=True);base=fixture(s);fastener=bolt(s)
            fast=s.guided_cases[-1];s.cases.append(dict(name=fast['name'],expectedMm3=fast['expectedMm3'],boxMm=fast['boxMm'],parameters=dict(kind='fastener'),step=fast['step'],rawStep=fast['rawStep']))
            assembly(s,base,rotor,block,fastener)
            d=spline_block(s,6,10,15,8,False);s.close(d)
            for angle,w,h,l in [(-120,4,2,20),(360,6,2,25)]:
                d,_=twist(s,angle,w,h,l);s.close(d)
            native_control(s)
        finally:(s.output/'cases.json').write_text(json.dumps(s.cases,ensure_ascii=False,indent=2),encoding='utf8')

if __name__=='__main__':main()
