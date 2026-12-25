"""真实 MCP→COM→SOLIDWORKS 零件与装配验收；仅关闭本次新建文档。"""
import argparse
import json
import math
from pathlib import Path
from mcp_client import Client


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    c = Client(args.dll, args.output / "server.log")
    owned = []
    checks = []
    original = None
    failed = None
    def check(name, ok, details=None):
        checks.append({"name": name, "passed": bool(ok), "details": details})
        print(json.dumps(checks[-1], ensure_ascii=False), flush=True)
        assert ok, name
    try:
        tools = c.request("tools/list", {})["tools"]
        check("MCP 工具发现", len(tools) >= 30, len(tools))
        cap = c.tool("sw_capabilities")
        check("本机 API 元数据", cap["api"]["interfaces"] > 100, cap["api"])
        connected = c.tool("sw_connect", launch=True)
        status = c.tool("sw_session_status")
        check("独立窗口状态连接到同一进程", status["processAlive"] and status["processId"] == connected["processId"] and not status["potentiallyBlocked"], status)
        docs = connected["documents"]
        original = next((d["document"] for d in docs if d["active"]), None)
        part = c.tool("sw_document_new", kind="part")["document"]
        owned.append(part)
        sketch = c.tool("sw_sketch_begin", document=part)
        rect = c.tool("sw_sketch_entities", document=part, entities=[{
            "kind": "rectangle", "start": [0, 0], "end": [100, 60]}])
        check("矩形包含四条边", len(rect["entities"][0]["objects"]) == 4)
        defined = c.tool("sw_sketch_fully_define", document=part)
        check("基板草图完全约束", defined["constrainedStatus"] == 3, defined)
        end = c.tool("sw_sketch_end", document=part)
        ext = c.tool("sw_extrude", document=part, sketch=end["feature"]["ref"], depthMm=20, name="基板")
        validation = ext["validation"]
        check("基板体积 120000 mm³", math.isclose(validation["volumeMm3"], 120000, abs_tol=1e-5), validation)
        check("基板精确包围盒", all(abs(a-b) < 1e-7 for a,b in zip(validation["exactBoxesMm"][0], [0,0,0,100,60,20])))
        check("基板重建无错误", not validation["featureIssues"])
        faces = c.tool("sw_geometry", document=part, kind="faces")["items"]
        check("基板六个面", len(faces) == 6)
        top = next(f for f in faces if abs(f["normal"][2] - 1) < 1e-8)
        persistent = c.tool("sw_reference_create", document=part, handle=top["handle"])
        restored = c.tool("sw_reference_resolve", document=part, base64=persistent["base64"])
        check("面持久引用回读", restored["error"] == 0)
        # 使用官方原生 API 的 get / call 和 by-ref 返回实际测试通用入口。
        c.tool("sw_document_activate", document=part)
        c.tool("sw_api_describe", type="IModelDoc2", member="Extension")
        extension = c.tool("sw_api_invoke", handle=part, interfaceName="IModelDoc2", member="Extension", operation="get", arguments={})["value"]["ref"]
        c.tool("sw_api_describe", type="IModelDocExtension", member="GetMassProperties2")
        mass = c.tool("sw_api_invoke", handle=extension, interfaceName="IModelDocExtension", member="GetMassProperties2", arguments={"Accuracy": 1, "UseSelected": False}, expectedDocument=part)
        check("通用 API 返回 out 参数", "Status" in mass["outParameters"], mass["outParameters"])
        tree = c.tool("sw_features", document=part)
        dim = next(f["dimensions"][0] for f in tree if f["name"] == "基板" and f["dimensions"])
        edit = c.tool("sw_dimension_set", document=part, name=dim["name"], value=25)
        check("驱动尺寸修改后体积", math.isclose(edit["validation"]["volumeMm3"], 150000, abs_tol=1e-5))
        c.tool("sw_dimension_set", document=part, name=dim["name"], value=20)
        c.tool("sw_dimension_set", document=part, name=dim["name"], value=20, unit="deg", expect_error=True)
        fixture = args.output / "基板.SLDPRT"
        c.tool("sw_document_save", document=part, path=str(fixture))
        c.tool("sw_document_save", document=part, path=str(args.output / "基板.step"))
        c.tool("sw_document_save", document=part, path=str(fixture), expect_error=True)
        asm = c.tool("sw_document_new", kind="assembly")["document"]
        owned.append(asm)
        c.tool("sw_sketch_begin", document=part, expect_error=True)
        c.tool("sw_document_activate", document=asm)
        a = c.tool("sw_component_add", document=asm, path=str(fixture), translationMm=[0,0,0], fixedComponent=True)
        b = c.tool("sw_component_add", document=asm, path=str(fixture), translationMm=[0,0,10])
        comps = c.tool("sw_components", document=asm)
        check("装配两组件", len(comps) == 2)
        overlap = c.tool("sw_interference", document=asm)
        check("重叠体积 60000 mm³", overlap["count"] == 1 and math.isclose(overlap["totalVolumeMm3"], 60000, abs_tol=1e-4), overlap)
        c.tool("sw_component_transform", document=asm, component=b["component"]["ref"], translationMm=[0,0,25])
        separated = c.tool("sw_interference", document=asm)
        check("分离后无干涉", separated["count"] == 0, separated)
        faces = c.tool("sw_geometry", document=part, kind="faces")["items"]
        top = next(f for f in faces if abs(f["normal"][2] - 1) < 1e-8)
        bottom = next(f for f in faces if abs(f["normal"][2] + 1) < 1e-8)
        a_top = c.tool("sw_component_entity", document=asm, component=a["component"]["ref"], sourceEntity=top["handle"])["entity"]["ref"]
        b_bottom = c.tool("sw_component_entity", document=asm, component=b["component"]["ref"], sourceEntity=bottom["handle"])["entity"]["ref"]
        mate = c.tool("sw_mate_add", document=asm, entities=[a_top, b_bottom], mateType=0, alignment=1)
        check("装配面重合配合无错误", mate["error"] == 1 and not mate["validation"]["featureIssues"], mate)
        comps = c.tool("sw_components", document=asm)
        moved = next(x for x in comps if x["handle"] == b["component"]["ref"])
        check("配合解算后精确位置", abs(moved["transform"][11] - 0.02) < 1e-8, moved["transform"])
        capture = c.request("tools/call", {"name": "sw_view_capture", "arguments": {"document": asm, "path": str(args.output / "装配视图.bmp")}})
        images = [x for x in capture["content"] if x["type"] == "image"]
        check("MCP 返回模型视图", len(images) == 1 and not capture.get("isError"))
        if images:
            import base64
            (args.output / "装配视图.png").write_bytes(base64.b64decode(images[0]["data"]))
        c.tool("sw_document_save", document=asm, path=str(args.output / "双基板.SLDASM"))
        check("原生文件和 STEP 已生成", all((args.output / n).stat().st_size > 0 for n in ["基板.SLDPRT", "基板.step", "双基板.SLDASM"]))
    except BaseException as error:
        failed = repr(error)
        print("失败：", failed, flush=True)
    finally:
        for doc in reversed(owned):
            try:
                c.tool("sw_document_close", document=doc, discardChanges=True)
            except Exception as error:
                checks.append({"name": "关闭测试文档", "passed": False, "details": str(error)})
        if original:
            try:
                c.tool("sw_document_activate", document=original)
            except Exception as error:
                checks.append({"name": "恢复原活动文档", "passed": False, "details": str(error)})
        c.stop()
        (args.output / "result.json").write_text(json.dumps({"success": failed is None and all(x["passed"] for x in checks), "binarySha256":c.binary_sha256, "failure": failed, "checks": checks, "calls": c.calls}, ensure_ascii=False, indent=2), encoding="utf-8")
    if failed or not all(x["passed"] for x in checks):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
