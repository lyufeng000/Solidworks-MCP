"""切除、尺寸、圆角、倒角、旋转、通用 API 类型编组的实机验收。"""
import argparse
import json
import math
from pathlib import Path
from mcp_client import Client


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--dll", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    args = p.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    c = Client(args.dll, args.output / "server.log")
    owned, checks = [], []
    failure, original = None, None
    def check(name, ok, data=None):
        row = {"name": name, "passed": bool(ok), "details": data}
        checks.append(row)
        print(json.dumps(row, ensure_ascii=False), flush=True)
        assert ok, name
    def api(handle, interface, member, document, **arguments):
        c.tool("sw_api_describe", type=interface, member=member)
        return c.tool("sw_api_invoke", handle=handle, interfaceName=interface, member=member,
            arguments=arguments, expectedDocument=document)["value"]
    try:
        conn = c.tool("sw_connect", launch=True)
        original = next((d["document"] for d in conn["documents"] if d["active"]), None)
        d = c.tool("sw_document_new", kind="part")["document"]
        owned.append(d)
        c.tool("sw_sketch_begin", document=d)
        c.tool("sw_sketch_entities", document=d, entities=[{"kind": "rectangle", "start": [0,0], "end": [100,60]}])
        c.tool("sw_sketch_fully_define", document=d)
        sk = c.tool("sw_sketch_end", document=d)["feature"]["ref"]
        c.tool("sw_extrude", document=d, sketch=sk, depthMm=20)
        c.tool("sw_sketch_begin", document=d)
        circles = c.tool("sw_sketch_entities", document=d, entities=[{"kind":"circle", "center": [x,y], "radiusMm":4} for x,y in [(20,15),(80,15),(20,45),(80,45)]])
        circle = circles["entities"][0]["objects"]["ref"]
        dimension = c.tool("sw_dimension_add", document=d, entities=[circle], positionMm=[10,8,0], value=8, dimensionType=6)
        check("孔径驱动尺寸 8 mm", dimension["displayType"] == 6 and abs(dimension["systemValue"]-0.008)<1e-10, dimension)
        tree = c.tool("sw_features", document=d)
        origin_feature = next(f["handle"] for f in tree if f["type"] == "OriginProfileFeature")
        origin_sketch = api(origin_feature, "IFeature", "GetSpecificFeature2", d)["ref"]
        origin = api(origin_sketch, "ISketch", "GetSketchPoints2", d)[0]["ref"]
        center = api(circle, "ISketchArc", "GetCenterPoint2", d)["ref"]
        c.tool("sw_dimension_add", document=d, entities=[origin,center], positionMm=[10,-8,0], value=20, dimensionType=11)
        c.tool("sw_dimension_add", document=d, entities=[origin,center], positionMm=[-8,8,0], value=15, dimensionType=12)
        fully = c.tool("sw_sketch_fully_define", document=d, relationMask=7)
        if fully["constrainedStatus"] != 3:
            print(json.dumps(c.tool("sw_features", document=d), ensure_ascii=False), flush=True)
        check("孔草图完全约束", fully["constrainedStatus"]==3, fully)
        sk = c.tool("sw_sketch_end", document=d)["feature"]["ref"]
        cut = c.tool("sw_extrude", document=d, sketch=sk, depthMm=20, cut=True, endCondition="through_all", reverse=True, name="四孔切除")
        expected = 120000 - 4*math.pi*4*4*20
        check("四个通孔体积", abs(cut["validation"]["volumeMm3"]-expected)<1e-4, cut["validation"])
        edges = c.tool("sw_geometry", document=d, kind="edges")["items"]
        edge = next(e for e in edges if e["startMm"] and e["endMm"] and
            abs(e["startMm"][0])<1e-8 and abs(e["endMm"][0])<1e-8 and
            abs(e["startMm"][1])<1e-8 and abs(e["endMm"][1])<1e-8)
        fillet = c.tool("sw_fillet", document=d, edges=[edge["handle"]], radiusMm=2, name="外角圆角")
        fillet_expected = expected - (4-math.pi)*20
        check("R2 竖边圆角体积", abs(fillet["validation"]["volumeMm3"]-fillet_expected)<1e-4, fillet["validation"])
        edges = c.tool("sw_geometry", document=d, kind="edges")["items"]
        edge = next(e for e in edges if e["startMm"] and e["endMm"] and
            abs(e["startMm"][0]-100)<1e-8 and abs(e["endMm"][0]-100)<1e-8 and
            abs(e["startMm"][2]-20)<1e-8 and abs(e["endMm"][2]-20)<1e-8)
        chamfer = c.tool("sw_chamfer", document=d, edges=[edge["handle"]], widthMm=1)
        check("1×45° 倒角体积", abs(chamfer["validation"]["volumeMm3"]-(fillet_expected-30))<1e-4, chamfer["validation"])
        c.tool("sw_document_save", document=d, path=str(args.output / "四孔安装板.SLDPRT"))
        # 在同一零件重开后验证持久引用；不只测同一会话内的对象别名。
        face = c.tool("sw_geometry", document=d, kind="faces")["items"][0]["handle"]
        pref = c.tool("sw_reference_create", document=d, handle=face)
        c.tool("sw_document_close", document=d)
        owned.remove(d)
        cam = c.tool("sw_addins")["cam"]
        opened = c.tool("sw_document_open", path=str(args.output / "四孔安装板.SLDPRT"), readOnly=False)
        d = opened["document"]["document"]
        owned.append(d)
        if cam["attached"]:
            check("CAM 暂停期间重开文档", opened["camPausedForOpen"] and not c.tool("sw_addins")["cam"]["attached"])
            c.tool("sw_addins", action="restore_cam", expect_error=True)
        restored = c.tool("sw_reference_resolve", document=d, base64=pref["base64"])
        check("关闭重开后持久引用", restored["error"]==0)
        shaft = c.tool("sw_document_new", kind="part")["document"]
        owned.append(shaft)
        c.tool("sw_sketch_begin", document=shaft)
        e = c.tool("sw_sketch_entities", document=shaft, entities=[
            {"kind":"rectangle", "start":[0,0], "end":[10,40]},
            {"kind":"centerline", "start":[0,-5], "end":[0,45]}])
        axis = e["entities"][1]["objects"]["ref"]
        c.tool("sw_sketch_fully_define", document=shaft)
        sk = c.tool("sw_sketch_end", document=shaft)["feature"]["ref"]
        revolve = c.tool("sw_revolve", document=shaft, sketch=sk, axis=axis, name="旋转轴")
        check("旋转轴体积", abs(revolve["validation"]["volumeMm3"]-math.pi*100*40)<1e-4, revolve["validation"])
        app = conn["application"]["ref"]
        mathutil = api(app, "ISldWorks", "GetMathUtility", "session")["ref"]
        vector = api(mathutil, "IMathUtility", "CreateVector", "session", ArrayDataIn={"$array":"Double","items":[1,2,3]})
        check("通用 API SAFEARRAY", "ref" in vector)
        c.tool("sw_api_describe", type="IMathVector", member="ArrayData")
        c.tool("sw_api_invoke", handle=vector["ref"], interfaceName="IMathVector", member="ArrayData", operation="set", arguments={"value":{"$array":"Double","items":[4,5,6]}}, expectedDocument="session")
        readback = c.tool("sw_api_invoke", handle=vector["ref"], interfaceName="IMathVector", member="ArrayData", operation="get", arguments={})["value"]
        check("通用 API 属性写入读回", readback == [4,5,6], readback)
        bodies = api(shaft, "IPartDoc", "GetBodies2", shaft, BodyType={"$enum":"swBodyType_e.swSolidBody"}, BVisibleOnly=False)
        check("通用 API 枚举参数", len(bodies)==1)
        c.tool("sw_api_invoke", handle=shaft, interfaceName="IModelDoc2", member="IFirstFeature", arguments={}, expectedDocument=shaft, expect_error=True)
        c.tool("sw_document_save", document=shaft, path=str(args.output / "旋转轴.SLDPRT"))
        if cam["attached"]:
            first = c.tool("sw_document_close", document=shaft, discardChanges=True)
            owned.remove(shaft)
            check("仍有打开文档时不重载 CAM", first["camPausedForOpen"] and not c.tool("sw_addins")["cam"]["attached"])
            last = c.tool("sw_document_close", document=d, discardChanges=True)
            owned.remove(d)
            check("最后文档关闭后恢复 CAM", not last["camPausedForOpen"] and last["camRestoreWarning"] is None
                  and c.tool("sw_addins")["cam"]["attached"])
    except BaseException as error:
        failure = repr(error)
        print("失败：", failure, flush=True)
    finally:
        for doc in reversed(owned):
            try:
                c.tool("sw_document_close", document=doc, discardChanges=True)
            except Exception as error:
                checks.append({"name":"清理测试文档", "passed":False, "details":str(error)})
        if original:
            try:
                c.tool("sw_document_activate", document=original)
            except Exception as error:
                checks.append({"name":"恢复文档", "passed":False, "details":str(error)})
        c.stop()
        (args.output / "result.json").write_text(json.dumps({"success":failure is None and all(x["passed"] for x in checks), "binarySha256":c.binary_sha256,"failure":failure, "checks":checks, "calls":c.calls}, ensure_ascii=False, indent=2),encoding="utf-8")
    if failure or not all(x["passed"] for x in checks):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
