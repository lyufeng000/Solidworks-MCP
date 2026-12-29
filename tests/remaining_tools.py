"""补齐六个 MCP 工具的直接实机调用，并验证关系求解与大数组完整性。"""
import argparse
import math
from real_helpers import Scenario


def bridge_and_docmgr(s):
    t = s.c.tool
    status = t("sw_docmgr", action="status")
    s.check("Document Manager 能力与缺许可诊断", status.get("available") is True or
            (status.get("available") is False and status.get("reason") == "missing_or_invalid_dm_license_key"
             and status.get("licenseKeyConfigured") is False), status)
    blank = s.new()
    bridge = t("sw_bridge", action="status", load=True)
    s.check("桥接握手与加载版本", bridge["loaded"] and not bridge["staleInProcess"] and
            bridge["processId"] == s.connection["processId"], bridge)
    undo = t("sw_bridge", document=blank, action="undo_step", steps=20, confirm=True)
    s.check("撤销命令与结果分离", undo["commandSubmitted"] and undo["requestedSteps"] == 20 and
            undo["verified"] is False and not undo.get("undone"), undo)
    s.close(blank)
    doc = s.new()
    t("sw_sketch_begin", document=doc)
    t("sw_sketch_entities", document=doc, entities=[dict(kind="rectangle", start=[0,0], end=[60,40])])
    t("sw_extrude", document=doc, sketch=s.full(doc), depthMm=20, name="BridgeFixture")

    def bridge_call(action, **kw):
        return t("sw_bridge", document=doc, action=action, **kw)

    summary = bridge_call("brep_summary")["summary"]
    s.check("Box B-rep", (summary["bodyCount"], summary["totalFaces"], summary["totalEdges"]) == (1,6,12)
            and math.isclose(summary["totalAreaMm2"], 8800, abs_tol=1e-5), summary)
    face = s.faces(doc)[0]["handle"]
    tag = 319
    bridge_call("track_set", entity=face, trackingId=tag)
    s.check("跟踪编号读回", tag in bridge_call("track_get", entity=face)["trackingIds"])
    s.check("跟踪查找", bridge_call("track_find", trackingId=tag, topoType="face")["count"] == 1)
    s.check("跟踪移除", bridge_call("track_remove", entity=face)["removed"])
    marker = bridge_call("undo_marker", name="BridgeFixture", confirm=True)["marker"]
    s.check("撤销标记与分页", marker["markerId"] > 0 and
            isinstance(bridge_call("undo_events", limit=1, clear=True)["data"]["events"], list))
    probe = t("sw_drawing", document="session", action="auto_probe")
    s.check("自动出图插件探测", isinstance(probe["probe"].get("addInRegistered"), bool), probe)
    path = str(s.output.resolve() / "BridgeFixture.SLDPRT")
    t("sw_document_save", document=doc, path=path)
    t("sw_document_open", path=path, readOnly=True, expect_error=True)
    s.check("拒绝复用可写文档为只读", any(x["document"] == doc for x in t("sw_documents")))
    s.close(doc)
    reopened = t("sw_document_open", path=path, readOnly=True)["document"]
    ro_handle = reopened["document"]
    s.owned.append(ro_handle)
    same = t("sw_document_open", path=path, readOnly=True)
    s.check("只读复用返回原句柄", same.get("reused") and same["document"]["document"] == ro_handle)
    t("sw_document_open", path=path, readOnly=False, expect_error=True)
    s.check("拒绝复用只读文档为可写", any(x["document"] == ro_handle and x["readOnly"] for x in t("sw_documents")))
    s.close(ro_handle)
    if status["available"]:
        prop = "BridgeAcceptance"
        t("sw_docmgr", action="set_property", path=path, propertyName=prop, propertyValue="checked", confirm=True)
        read = t("sw_docmgr", action="read", path=path)
        s.check("Document Manager 读写", read["available"] and any(
            item["name"] == prop and item["value"] == "checked" for item in read["customProperties"]))
        t("sw_docmgr", action="delete_property", path=path, propertyName=prop, confirm=True)
        s.check("Document Manager 删除", all(item["name"] != prop for item in
            t("sw_docmgr", action="read", path=path)["customProperties"]))
    import stat
    from pathlib import Path
    fixture = Path(path)
    fixture.chmod(stat.S_IREAD)
    try:
        t("sw_document_open", path=path, readOnly=False, expect_error=True)
        s.check("文件只读降级后无遗留文档", all(x.get("path") != path for x in t("sw_documents")))
    finally:
        fixture.chmod(stat.S_IWRITE | stat.S_IREAD)


def main():
    p=argparse.ArgumentParser(); p.add_argument('--dll',required=True); p.add_argument('--output',required=True)
    args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        c=s.c
        app = s.connection["application"]["ref"]
        for method in ("LoadAddIn", "CopyDocument", "SendMsgToUser", "RecordLineCSharp"):
            denied = c.tool("sw_api_invoke", handle=app, interfaceName="ISldWorks", member=method,
                            operation="call", arguments={}, expectedDocument="session", expect_error=True)
            s.check("低层调用受限 " + method,
                    denied.get("ok") is False and denied.get("errorCode") == "API_MEMBER_BLOCKED"
                    and denied.get("tool") == "sw_api_invoke" and denied.get("interfaceName") == "ISldWorks"
                    and denied.get("member") == method and denied.get("sideEffects") is False, denied)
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
        s.check('批量线段引用保留草图接口',len(expected)==257 and all('ISketchSegment' in x['objects']['interfaces'] for x in segments['entities']))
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
        bridge_and_docmgr(s)


if __name__=='__main__': main()
