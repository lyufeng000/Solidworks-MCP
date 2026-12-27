"""九组件十六配合，10 µm 间隙、接触和两档干涉的实机回归。"""
import json,math
PI=math.pi
def rotor_volume(radius):return 8*18+PI*radius**2*2-PI*.4**2*20

def run(s,base,rotor,diverter,fastener):
    n,diameter=rotor;c=s.c;references={}
    def remember(d,entity):
        references[entity]=(d,c.tool('sw_reference_create',document=d,handle=entity)['base64']);return entity
    entities={}
    for key,d,r in [('rotor',n,4),('block',diverter,.8),('bolt',fastener,2.99)]:
        entities[key]=(remember(d,s.cylinder(d,r,(0,0))),remember(d,s.planar(d,6 if key=='bolt' else 0,-1)))
    s.active(base)
    floor=remember(base,s.planar(base,4));top=remember(base,s.planar(base,6,1))
    nxy=[(-25,0),(25,0)];bxy=[(0,-25),(0,25)];boltxy=[(-50,-30),(-50,30),(50,-30),(50,30)]
    axes={xy:remember(base,s.cylinder(base,r,xy)) for r,centers in [(2.5,nxy),(.8,bxy),(3.1,boltxy)] for xy in centers}
    a=s.new('assembly')
    directory=getattr(s,'model_directory',s.output)
    def add(name,xyz,fixed=False):return c.tool('sw_component_add',document=a,path=str(directory/(name+'.SLDPRT')),translationMm=xyz,fixedComponent=fixed)['component']['ref']
    root=add('扭转转子冷却夹具',[0,0,0],True)
    parts=[('rotor',xy,4,add('样条扭转润滑转子',[xy[0]+.1,xy[1]-.1,4.2])) for xy in nxy]
    parts += [('block',xy,6,add('样条导引冷却分流块',[xy[0]+.1,xy[1]-.1,6.2])) for xy in bxy]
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
        c.tool('sw_mate_add',document=a,entities=[mapped(root,floor if kind=='rotor' else top),mapped(component,end)],mateType=0,alignment=align)
    v=c.tool('sw_validate',document=a)
    s.check('九组件十六配合完全约束',v['rebuild'] and not v['featureIssues'] and v['assembly']['activeComponents']==9 and v['assembly']['allActiveComponentsConstrained'],v['assembly'])
    rows=c.tool('sw_components',document=a)
    for kind,xy,z,component in parts:
        row=next(r for r in rows if r['handle']==component);actual=[v*1000 for v in row['transform'][9:12]]
        s.check(kind+' 定位精度',all(abs(x-y)<=1e-6 for x,y in zip(actual,[*xy,z])),actual)
        s.check(kind+' 旋转姿态精度',all(abs(x-y)<=1e-10 for x,y in zip(row['transform'][:9],[1,0,0,0,1,0,0,0,1])),row['transform'][:9])
    baseline=c.tool('sw_interference',document=a);s.check('设计状态完整装配零干涉',baseline['complete'] and baseline['count']==0,baseline)
    observations=[]
    for radius in [4,4.01,4.015,4.06]:
        s.active(n);c.tool('sw_dimension_set',document=n,name=diameter,value=radius*2)
        s.validate(n,f'转子定位半径 {radius}',rotor_volume(radius))
        s.active(a);v=c.tool('sw_validate',document=a)
        s.check('参数改变后约束保持',v['rebuild'] and not v['featureIssues'] and v['assembly']['allActiveComponentsConstrained'])
        c.tool('sw_select',document=a,entities=[parts[-1][3]])
        report=c.tool('sw_interference',document=a)
        expected=2*max(0,PI*(radius**2-4.01**2)*2)
        s.check(f'R{radius} 全装配干涉对数',report['complete'] and report['count']==(2 if radius>4.01 else 0),report)
        s.near(f'R{radius} 双转子干涉体积',report['totalVolumeMm3'],expected,1e-5)
        if radius>4.01:s.check('干涉仅限夹具与两转子',all(any('样条扭转润滑转子' in name for name in pair['components']) and any('扭转转子冷却夹具' in name for name in pair['components']) for pair in report['interferences']))
        observations.append({'radiusMm':radius,'expectedMm3':expected,'report':report})
    s.active(n);c.tool('sw_dimension_set',document=n,name=diameter,value=8)
    c.tool('sw_document_save',document=n,path=str(directory/'样条扭转润滑转子.SLDPRT'),overwrite=True)
    s.active(a);c.tool('sw_validate',document=a)
    s.capture(a,'样条扭转转子冷却总成')
    c.tool('sw_document_save',document=a,path=str(s.output/'样条扭转转子冷却总成.SLDASM'))
    (s.output/'assembly-cases.json').write_text(json.dumps({'componentCount':9,'mateCount':16,'positions':rows,'interference':observations},ensure_ascii=False,indent=2),encoding='utf8')
    for doc in [a,fastener,diverter,n,base]:s.close(doc)
    reopened=c.tool('sw_document_open',path=str(s.output/'样条扭转转子冷却总成.SLDASM'))['document']['document'];s.owned.append(reopened);s.active(reopened)
    report=c.tool('sw_validate',document=reopened)
    s.check('重开保持九组件完整约束',report['rebuild'] and not report['featureIssues'] and report['assembly']['activeComponents']==9 and report['assembly']['allActiveComponentsConstrained'])
    interference=c.tool('sw_interference',document=reopened);s.check('恢复参数后重开零干涉',interference['complete'] and interference['count']==0,interference)
    s.close(reopened)

