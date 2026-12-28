"""Exercise the actual MCP server against a selected SW process using only a new fixture."""
import argparse
import os
import uuid
from pathlib import Path
from real_helpers import Scenario


def main():
    cli = argparse.ArgumentParser()
    cli.add_argument("--dll", required=True, type=Path)
    cli.add_argument("--output", required=True, type=Path)
    args = cli.parse_args()
    if not os.getenv("SW_TEST_PROCESS_ID"):
        cli.error("set SW_TEST_PROCESS_ID to a dedicated test instance")
    with Scenario(args.dll, args.output.resolve()) as s:
        tool = s.c.tool
        major = int(s.connection["revision"].split(".")[0])
        cap = tool("sw_capabilities")["compatibility"]
        s.check("实际主版本与编译目标一致", cap["interopMajor"] == major and cap["targetYear"] == major + 1992, cap)
        plastics = tool("sw_plastics", action="probe")
        s.check("Plastics 使用目标版本 ProgID", all(
            plastics[k]["progId"].endswith(f".{major}") for k in ("simpoeWorks","simpoeWrapper")))
        plugins = tool("sw_addins")
        if major == 34 and plugins["simulation"]["enabledCommands"]:
            app = s.connection["application"]["ref"]
            for edition, command_id in plugins["simulation"]["enabledCommands"].items():
                enabled = s.api(app, "ISldWorks", "IsCommandEnabled", "session", CommandID=command_id)
                s.check("Simulation 可用命令 " + edition, enabled)
        cam = plugins["cam"]["attached"]
        if cam and not s.before:
            version = tool("sw_addins", action="cam")
            s.check("CAM 原生自动化对象返回版本", bool(version["version"]), version)
        doc = s.new()
        if cam and not s.before:
            s.check("空实例新建时临时停用 CAM", tool("sw_addins")["cam"]["pausedForOpen"])
        # Verify named, indexed and out parameters against the active document.
        ext = s.api(doc, "IModelDoc2", "Extension", operation="get")["ref"]
        props = s.api(ext, "IModelDocExtension", "CustomPropertyManager", operation="get", ConfigName="")["ref"]
        prop = "CLI-Validation"
        code = s.api(props, "ICustomPropertyManager", "Add3", doc, FieldName=prop, FieldValue="工艺校验",
                     FieldType={"$enum": "swCustomInfoType_e.swCustomInfoText"},
                     OverwriteExisting={"$enum": "swCustomPropertyAddOption_e.swCustomPropertyOnlyIfNew"})
        s.check("通过原生接口添加自定义属性", code == 0)
        tool("sw_sketch_begin", document=doc)
        tool("sw_sketch_entities", document=doc, entities=[{"kind":"rectangle","start":[0,0],"end":[40,40]},
             {"kind":"circle","center":[20,20],"radiusMm":10}])
        sk = s.full(doc)
        tool("sw_extrude", document=doc, sketch=sk, depthMm=200)
        flow = dict(document=doc, projectName="local")
        tool("sw_flow", **flow, action="create", fluid="Water")
        file = s.output / ("flow-" + uuid.uuid4().hex + ".SLDPRT")
        tool("sw_document_save", document=doc, path=str(file))
        s.check("首次保存后会话配置保留", tool("sw_flow_setup", **flow, action="list")["project"] == "local")
        tool("sw_flow_setup", **flow, action="add_bc", itemType="inlet_mass_flow", value=.1)
        rejected = tool("sw_flow_setup", **flow, action="add_bc", itemType="outlet_mass_flow", value=.2,
                        requireAddIn=True, expect_error=True)
        s.check("严格模式失败没有追加边界", rejected["type"] == "NotSupportedException" and len(tool("sw_flow_setup", **flow, action="list")["boundaryConditions"]) == 1)
        result = tool("sw_flow_run", **flow)
        s.check("内置工程估算有标识与收敛依据", result["resultKind"]=="engineering_estimate" and
                result["converged"] and result["bulkTempResidualK"] < result["toleranceK"])
        tool("sw_flow_setup", **flow, action="add_bc", itemType="outlet_mass_flow", value=.2)
        error = tool("sw_flow_run", **flow, recalculate=False, expect_error=True)
        s.check("流量矛盾不能用旧结果掩盖", "质量流量冲突" in error["error"])
        conflict = tool("sw_flow_run", **flow, requireAddIn=True, nativeExistingProject=True, expect_error=True)
        s.check("同名估算工程与原生工程隔离", "同名" in conflict["error"])
        closed = tool("sw_document_close", document=doc, releaseProcess=True)
        s.owned.remove(doc)
        s.check("保留非本服务启动的进程", not closed["processReleased"] and tool("sw_session_status")["processAlive"])
        if cam and not s.before:
            s.check("保存关闭后 CAM 恢复", tool("sw_addins")["cam"]["attached"])
        opened = tool("sw_document_open", path=str(file))
        if opened.get("reused"):
            raise RuntimeError("unexpected external reuse")
        reopened = opened["document"]["document"]
        s.owned.append(reopened)
        ext = s.api(reopened, "IModelDoc2", "Extension", operation="get")["ref"]
        manager = s.api(ext, "IModelDocExtension", "CustomPropertyManager", operation="get", ConfigName="")["ref"]
        tool("sw_api_describe", type="ICustomPropertyManager", member="Get6")
        readback = tool("sw_api_invoke", handle=manager, interfaceName="ICustomPropertyManager", member="Get6",
                        expectedDocument=reopened, arguments={"FieldName": prop, "UseCached": False})
        s.check("只读重开后中文自定义属性保留", readback["outParameters"]["ResolvedValOut"] == "工艺校验")
        s.check("同路径重开未继承旧状态", tool("sw_flow", document=reopened, action="list")["projectCount"] == 0)


if __name__ == "__main__":
    main()
