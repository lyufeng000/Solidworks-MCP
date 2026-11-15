"""解析导引的重开、参数更新、失效拒绝；所有输出均来自真实 stdio MCP。"""
import argparse
import hashlib
import json
import math
from pathlib import Path
from real_helpers import Scenario
from guided_acceptance import boundary


def digest(path):return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--guided',type=Path,required=True);p.add_argument('--output',type=Path,required=True);p.add_argument('--shape-only',action='store_true',help='开发诊断：只执行非等比例变体，完整验收不使用');args=p.parse_args()
    cases=json.loads((args.guided/'geometry-cases.json').read_text(encoding='utf-8'))[-3:]
    rows=[]
    with Scenario(args.dll,args.output.resolve()) as s:
        for case in cases:
            source=args.guided/(case['name']+'.SLDPRT');before=digest(source)
            d=s.c.tool('sw_document_open',path=str(source.resolve()))['document']['document'];s.owned.append(d);s.active(d)
            v=s.validate(d,case['name']+' 重开',case['expectedMm3'],case['boxMm'])
            s.check('重开保留输入契约',len(v['analyticGuided'])==1 and v['analyticGuided'][0]['valid'],v['analyticGuided'])
            metadata=json.loads(s.api(d,'IModelDoc2','CustomInfo2',operation='get',Configuration='',FieldName='SolidworksMcp.AnalyticGuided.v1'))[0]
            resolve=lambda ref:s.c.tool('sw_reference_resolve',document=d,base64=ref)['entity']['ref']
            guides=[resolve(x) for x in metadata['Guides']]
            guide_names=[s.api(g,'IFeature','Name',operation='get') for g in guides]
            profile_names=[s.api(resolve(x),'IFeature','Name',operation='get') for x in metadata['Profiles']]
            target='faces' if metadata['Kind']=='arc_revolution' else 'edges'
            fs=s.c.tool('sw_features',document=d)
            helper=resolve(metadata['Helper']);helper_name=s.api(helper,'IFeature','Name',operation='get')
            dims={dim['localName']:dim for f in fs if f['type'] in ['ProfileFeature','RefPlane'] and f['name']!=helper_name for dim in f['dimensions']}
            s.check('参数更新只包含真实源线性尺寸',len(dims)>=4 and all(x['type']==0 for x in dims.values()),list(dims))
            # 对未直接参与投影的远侧导引也必须检查；扫描检查路径和导引的轴向端点。
            bad_feature=resolve(metadata['Path']) if metadata['Path'] else guides[-1]
            bad_name=s.api(bad_feature,'IFeature','Name',operation='get')
            desired=.012 if metadata['Path'] else .066 if metadata['Kind']=='annular_translation' else .020
            bad=next(x for x in dims.values() if x['localName'].endswith('@'+bad_name) and abs(x['systemValue']-desired)<1e-10)
            response=s.c.tool('sw_dimension_set',document=d,name=bad['localName'],value=bad['systemValue']*1.01,unit='m')
            invalid=response['validation']
            s.check('不一致的全部输入被识别',not invalid['rebuild'] and any(not x['valid'] for x in invalid['analyticGuided']),invalid['analyticGuided'])
            rejected=s.output/(case['name']+'-invalid.step')
            s.c.tool('sw_document_save',document=d,path=str(rejected),expect_error=True)
            s.check('失效状态不得产生 STEP',not rejected.exists())
            restored=s.c.tool('sw_dimension_set',document=d,name=bad['localName'],value=bad['systemValue'],unit='m')['validation']
            s.check('恢复输入后依赖重新有效',restored['rebuild'] and all(x['valid'] for x in restored['analyticGuided']))
            for scale,shape in ([(.85,True)] if args.shape_only else [(1.1,False),(.85,False),(.85,True)]):
                values={key:dim['systemValue']*scale for key,dim in dims.items()};parameters={}
                expected=case['expectedMm3']*scale**3;box=[x*scale for x in case['boxMm']]
                if shape:
                    if metadata['Kind']=='annular_translation':
                        parameters={'innerRadiusMm':28.,'outerRadiusMm':34.}
                        for key,dim in dims.items():
                            owner=key.split('@',1)[1];value=dim['systemValue']
                            if owner in guide_names and any(abs(value-v)<1e-10 for v in [.054,.066]):values[key]=(value+.002)*scale
                            if owner in profile_names and abs(value-.027)<1e-10:values[key]=.028*scale
                        expected=math.pi*(34**2-28**2)*6*scale**3;box=[v*scale for v in [-34,-34,-3,34,34,3]]
                    else:
                        parameters={'radiusMm':21.};end=25-math.sqrt(21**2-12**2)
                        for key,dim in dims.items():
                            owner=key.split('@',1)[1];value=dim['systemValue']
                            if owner in guide_names and abs(value-.020)<1e-10:values[key]=.021*scale
                            if metadata['Kind']=='arc_translation':
                                for index,old_r,new_r in [(0,5.,4.),(1,9.,end)]:
                                    if owner==profile_names[index]:
                                        if abs(value-old_r/1000)<1e-10:values[key]=new_r/1000*scale
                                        elif abs(value-2*old_r/1000)<1e-10:values[key]=2*new_r/1000*scale
                        integral=12*math.sqrt(21**2-12**2)+21**2*math.asin(12/21)
                        expected=(6*(50*12-integral) if metadata['Kind']=='arc_translation' else math.pi*((25**2+21**2)*12-12**3/3-25*integral))*scale**3
                        y=3 if metadata['Kind']=='arc_translation' else end;box=[v*scale for v in [-end,-y,0,end,y,12]]
                for dim in dims.values():
                    current=s.api(d,'IModelDoc2','Parameter',d,StringIn=dim['localName'])['ref']
                    status=s.api(current,'IDimension','SetSystemValue3',d,NewValue=values[dim['localName']],WhichConfigurations=1,Config_names=None)
                    s.check('批量修改源尺寸成功',status==0,dim['localName'])
                label=case['name']+f'-scale-{scale:g}'+('-shape' if shape else '')
                v=s.validate(d,label,expected,box)
                s.check('源尺寸修改自动驱动原生构造',all(x['valid'] for x in v['analyticGuided']) and v['volumeRefinement'] is None and v['volumeIntegration'] is None,v['analyticGuided'])
                boundary(s,d,label,guides,target)
                s.precision_observations.append({'name':label+' SW 体积 mm³','actual':v['volumeMm3'],'expected':expected,'absoluteError':abs(v['volumeMm3']-expected),'tolerance':1e-4,'passed':abs(v['volumeMm3']-expected)<=1e-4})
                step=label+'.step';native=label+'.SLDPRT'
                for filename in [step,native]:s.c.tool('sw_document_save',document=d,path=str(s.output/filename))
                rows.append({'name':case['name'],'scale':scale,'parameters':parameters,'expectedMm3':expected,'boxMm':box,'step':step,'native':native})
            s.close(d)
            reopened=s.c.tool('sw_document_open',path=str(s.output/native))['document']['document'];s.owned.append(reopened);s.active(reopened)
            v=s.validate(reopened,label+' 再次重开',expected,box)
            s.check('修改后重开保留契约及原生依赖',len(v['analyticGuided'])==1 and v['analyticGuided'][0]['valid'])
            s.close(reopened);s.check('原始验收模型没有被覆盖',digest(source)==before)
        (s.output/'cases.json').write_text(json.dumps(rows,ensure_ascii=False,indent=2),encoding='utf-8')


if __name__=='__main__':main()
