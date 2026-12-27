"""补齐六个 MCP 工具的直接实机调用，并验证关系求解与大数组完整性。"""
import argparse
import math
from real_helpers import Scenario


def main():
    p=argparse.ArgumentParser(); p.add_argument('--dll',required=True); p.add_argument('--output',required=True)
    args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        c=s.c
        a=s.new(); b=s.new()
        s.check('sw_documents 列出新文档', {a,b}<={d['document'] for d in c.tool('sw_documents')})
        s.active(a)
        s.check('显式激活精确文档', next(d['document'] for d in c.tool('sw_documents') if d['active'])==a)
        sk=c.tool('sw_sketch_begin',document=a)['sketch']['ref']
        result=c.tool('sw_sketch_entities',document=a,entities=[
            {'kind':'line','start':[0,0],'end':[30,10]},
            {'kind':'line','start':[10,20],'end':[37,25]}])
        lines=[x['objects']['ref'] for x in result['entities']]
        selected=c.tool('sw_select',document=a,entities=[lines[0]],mark=4)
        s.check('选择单实体与 mark',selected['count']==1)
        sel=s.api(a,'IModelDoc2','SelectionManager',operation='get')['ref']
        s.near('选择 mark 读回',s.api(sel,'ISelectionMgr','GetSelectedObjectMark',a,AtIndex=1),4,0)
        selected=c.tool('sw_select',document=a,entities=[lines[1]],append=True,mark=4)
        s.check('追加选择保留两实体',selected['count']==2)
        s.check('空选择清空',c.tool('sw_select',document=a,entities=[])['count']==0)
        c.tool('sw_sketch_relation',document=a,entities=lines,relation='sgPARALLEL')
        relation_objects=s.api(lines[0],'ISketchSegment','GetRelations',a)
        relation_types=[s.api(r['ref'],'ISketchRelation','GetRelationType',a) for r in relation_objects]
        s.check('关系对象包含平行约束',7 in relation_types,relation_types)
        vectors=[]
        for line in lines:
            start=s.point(s.api(line,'ISketchLine','GetStartPoint2',a)['ref'],a)
            end=s.point(s.api(line,'ISketchLine','GetEndPoint2',a)['ref'],a)
            vectors.append([y-x for x,y in zip(start,end)])
        cross=vectors[0][0]*vectors[1][1]-vectors[0][1]*vectors[1][0]
        denom=math.hypot(*vectors[0][:2])*math.hypot(*vectors[1][:2])
        s.near('平行关系实际几何残差',cross/denom,0,1e-10)
        c.tool('sw_sketch_relation',document=a,entities=lines,relation='sgNOT_REAL',expect_error=True)
        c.tool('sw_sketch_end',document=a)
        v=c.tool('sw_validate',document=a)
        s.check('欠约束草图不会误报合格',v['rebuild'] and not v['allSketchesFullyConstrained'],v['sketches'])
        s.close(a)
        s.active(b)
        sk=c.tool('sw_sketch_begin',document=b)['sketch']['ref']
        # 257 条不同位置的线迫使真实 COM SAFEARRAY 走分页返回路径。
        segments=c.tool('sw_sketch_entities',document=b,inferRelations=False,entities=[{'kind':'line','start':[i*2,0],'end':[i*2+0.7,1.1]} for i in range(257)])
        expected={x['objects']['ref'] for x in segments['entities']}
        array=s.api(sk,'ISketch','GetSketchSegments',b)
        s.check('真实 COM 数组超过单页上限',array['truncated'] and array['count']==257 and len(array['items'])==200)
        collected=[]
        for offset in range(0,257,61):
            page=c.tool('sw_array_read',handle=array['array'],offset=offset,limit=61)
            s.check(f'分页 {offset} 元数据',page['count']==257 and page['offset']==offset)
            collected.extend(x['ref'] for x in page['items'])
        s.check('分页无丢失无重复',len(collected)==257 and len(set(collected))==257 and set(collected)==expected)
        s.check('页尾返回空数组',c.tool('sw_array_read',handle=array['array'],offset=257,limit=10)['items']==[])
        c.tool('sw_array_read',handle=array['array'],offset=-1,expect_error=True)
        c.tool('sw_array_read',handle=array['array'],limit=501,expect_error=True)
        s.close(b)
        c.tool('sw_array_read',handle=array['array'],expect_error=True)
        c.tool('sw_document_activate',document=b,expect_error=True)


if __name__=='__main__': main()
