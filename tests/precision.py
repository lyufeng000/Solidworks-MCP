"""交叉孔精度回归：原始读数、参数变化、源模型保护和可供独立内核读取的 STEP。"""
import argparse
import hashlib
import json
import math
from pathlib import Path
from mechanical import anchor, cross_bore_volume
from real_helpers import Scenario


def snapshot(s, d):
    return {'features': [(f['name'], f['type']) for f in s.c.tool('sw_features', document=d)],
            'dimensions': s.dimensions(d),
            'faces': s.c.tool('sw_geometry', document=d, kind='faces')['total'],
            'documents': s.c.tool('sw_documents')}


def native_edges(s, d, radius, z):
    rows=[]
    for edge in s.c.tool('sw_geometry', document=d, kind='edges')['items']:
        data=s.api(edge['handle'], 'IEdge', 'GetCurveParams3', d)['ref']
        kind=s.api(data, 'ICurveParamData', 'CurveType', operation='get')
        if kind in (3001, 3002, 3003): continue
        u=s.api(data, 'ICurveParamData', 'UMinValue', operation='get')
        v=s.api(data, 'ICurveParamData', 'UMaxValue', operation='get')
        points=[[x*1000 for x in s.api(edge['curve']['ref'], 'ICurve', 'Evaluate2', d,
            Parameter=u+(v-u)*i/64, NumberOfDerivatives=0)[:3]] for i in range(65)]
        main=min([3,9.99], key=lambda r:abs(math.hypot(*points[0][:2])-r))
        rows.append({'kind':kind, 'mainRadiusMm':main, 'pointsMm':points,
            'maxMainResidualMm':max(abs(math.hypot(p[0],p[1])-main) for p in points),
            'maxCrossResidualMm':max(abs(math.hypot(p[1],p[2]-z)-radius) for p in points)})
    s.check('原生四条交线采样满足两组圆柱方程', len(rows)==4 and
        max(max(r['maxMainResidualMm'],r['maxCrossResidualMm']) for r in rows)<1e-8,
        [{k:v for k,v in r.items() if k!='pointsMm'} for r in rows])
    return rows


def main():
    p=argparse.ArgumentParser(); p.add_argument('--dll', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True); args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        c=s.c; d=s.new(); s.disc(d,9.99,100,'轴身'); s.disc(d,3,100,'轴向通孔',cut=True)
        sk=c.tool('sw_sketch_begin',document=d,planeIndex=2)['sketch']['ref']
        center=s.world_points(d,sk,[[0,0,50]])[0]; circle=s.circle(d,2,center)
        dim=s.diameter(d,circle,4)
        cp=s.api(circle,'ISketchArc','GetCenterPoint2',d)['ref']
        c.tool('sw_sketch_relation',document=d,entities=[s.origin(d),cp],relation='sgHORIZONTALPOINTS2D')
        anchor(s,d,cp,center[:2]); sk=s.full(d)
        c.tool('sw_extrude',document=d,sketch=sk,depthMm=26,cut=True,endCondition='mid_plane',name='交叉孔')
        rows=[]
        # 同一原生参数模型连续修改和恢复，防止使用旧实体或硬编码补偿。
        for index,r in enumerate([2,1.5,2.5,2]):
            if index: c.tool('sw_dimension_set',document=d,name=dim['localName'],value=2*r)
            expected=math.pi*(9.99**2-3**2)*100-cross_bore_volume(9.99,3,r)
            native=c.tool('sw_validate',document=d,precise=False)
            if index==0:
                s.check('复现原始体积偏差',abs(native['volumeMm3']-expected)>1e-4)
                edges=native_edges(s,d,r,50)
                (s.output/'native-edges.json').write_text(json.dumps(edges,ensure_ascii=False,indent=2),encoding='utf-8')
            before=snapshot(s,d)
            face=s.cylinder(d,9.99)
            token=c.tool('sw_reference_create',document=d,handle=face)['base64']
            refined=s.validate(d,f'R{r} 参数阶段 {index}',expected,[-9.99,-9.99,0,9.99,9.99,100])
            report=refined['volumeRefinement']
            s.check('细分积分收敛且至少三级',report['converged'] and all(len(b['steps'])>=3 for b in report['bodies']),report)
            s.near('保留原始最高精度读数',refined['nativeVolumeMm3'],native['volumeMm3'],1e-8)
            raw=f'case-{index}-raw.step'; precise=f'case-{index}-precise.step'
            c.tool('sw_document_save',document=d,path=str(s.output/raw),precise=False)
            saved=c.tool('sw_document_save',document=d,path=str(s.output/precise))
            s.check('STEP 使用收敛临时副本',saved['precision']['applied'] and
                all(b['converged'] for b in saved['precision']['bodies']),saved['precision'])
            s.check('源特征尺寸面数及文档集合保持',before==snapshot(s,d))
            s.check('原持久面引用仍有效',bool(c.tool('sw_reference_resolve',document=d,base64=token)['entity']))
            s.check('导出后原文档仍活动',saved['document']['active'])
            rows.append({'radiusMm':r,'zMm':50,'expectedMm3':expected,'nativeVolumeMm3':native['volumeMm3'],
                'refinedVolumeMm3':refined['volumeMm3'],'native':raw,'precise':precise,'refinement':report})
        s.near('参数恢复后精细体积可重复',rows[0]['refinedVolumeMm3'],rows[-1]['refinedVolumeMm3'],1e-8)
        c.tool('sw_document_save',document=d,path=str(s.output/'交叉孔参数回归.SLDPRT'))
        before=snapshot(s,d); native_path=s.output/'交叉孔参数回归.SLDPRT'
        digest=hashlib.sha256(native_path.read_bytes()).hexdigest()
        c.tool('sw_document_save',document=d,path=str(s.output/'saved-source.step'))
        s.check('已保存源文件及 dirty 标志保持',before==snapshot(s,d) and digest==hashlib.sha256(native_path.read_bytes()).hexdigest())
        (s.output/'cases.json').write_text(json.dumps(rows,ensure_ascii=False,indent=2),encoding='utf-8')


if __name__=='__main__':main()
