"""不启动 SW 的 MCP 工具发现、元数据检索、分页和签名验收。"""
import argparse
import json
from pathlib import Path
from mcp_client import Client


EXPECTED_NEW_TOOLS = {
    "sw_costing",
    "sw_sustainability",
    "sw_design_checker",
    "sw_geometry_analysis",
    "sw_thickness_analysis",
    "sw_compare_documents",
    "sw_draft_analysis",
    "sw_hole_alignment",
    "sw_curvature_check",
    "sw_motion",
    "sw_motion_setup",
    "sw_motion_run",
    "sw_simulation_advanced",
}

EXPECTED_PHASE2_TOOLS = {
    "sw_dimxpert",
    "sw_tolanalyst",
    "sw_flow",
    "sw_flow_setup",
    "sw_flow_run",
    "sw_plastics",
    "sw_dfm_check",
    "sw_undercut_check",
    "sw_symmetry_check",
}

EXPECTED_REQUIRE_ADDIN_TOOLS = {
    "sw_costing",
    "sw_sustainability",
    "sw_design_checker",
    "sw_geometry_analysis",
    "sw_thickness_analysis",
    "sw_compare_documents",
    "sw_tolanalyst",
    "sw_flow",
    "sw_flow_setup",
    "sw_flow_run",
    "sw_plastics",
}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--dll", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--schema", type=Path)
    args = p.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    c = Client(args.dll, args.output / "server.log")
    checks = []
    failure = None
    def check(name, value):
        checks.append({"name":name,"passed":bool(value)})
        if not value:
            raise AssertionError(name)
    try:
        tools = c.request("tools/list", {})["tools"]
        tool_names = {t["name"] for t in tools}
        tools_by_name = {t["name"]: t for t in tools}
        reference = json.loads((Path(__file__).resolve().parents[1]/"docs/tool-schema.json").read_text(encoding="utf8"))["tools"]
        expected = {t["name"] for t in reference}
        check("工具名唯一且匹配完整清单", len(tools)==len(tool_names)==len(reference) and tool_names==expected and EXPECTED_NEW_TOOLS <= tool_names and EXPECTED_PHASE2_TOOLS <= tool_names)
        check("工具输入 Schema", all(t["inputSchema"]["type"]=="object" for t in tools))
        check("发布 Schema 与运行时一致", tools_by_name == {t["name"]:t for t in reference})
        require_addin_ok = all(
            (prop := tools_by_name[name]["inputSchema"]["properties"].get("requireAddIn")) is not None
            and prop.get("type") == "boolean"
            and prop.get("default") is False
            and "requireAddIn" not in tools_by_name[name]["inputSchema"].get("required", [])
            for name in EXPECTED_REQUIRE_ADDIN_TOOLS
        )
        check("新增及回退工具 requireAddIn 可选参数校验", require_addin_ok)
        cap = c.tool("sw_capabilities")
        api = cap["api"]
        check("Simulation 接口库加载", api["simulationInteropLoaded"] is True and api["interfaces"] >= 690)
        check("新增 6 个分析插件 Interop 加载", all(api.get(k) is True for k in [
            "motionInteropLoaded",
            "utilitiesInteropLoaded",
            "costingInteropLoaded",
            "sustainabilityInteropLoaded",
            "designCheckerInteropLoaded",
            "dimXpertInteropLoaded",
        ]))
        sim_search = c.tool("sw_api_search", query="ICWStudy", limit=10)
        check("Simulation API 检索", any(x["name"] == "ICWStudy" for x in sim_search["items"]))
        sim_enum = c.tool("sw_api_describe", type="swsAnalysisStudyType_e")
        check("Simulation 枚举描述", sim_enum["values"]["swsAnalysisStudyTypeStatic"] == 0)

        motion_desc = c.tool("sw_api_describe", type="IMotionStudy", member="Calculate")
        motion_search = c.tool("sw_api_search", query="IMotionStudy", limit=10)
        check("Motion API 检索与签名", any(x["name"] == "IMotionStudy" for x in motion_search["items"])
              and motion_desc["methods"][0]["returns"] == "Boolean"
              and "swmotionapi" in motion_desc["methods"][0]["help"])

        util_desc = c.tool("sw_api_describe", type="IThicknessAnalysis", member="Init")
        util_search = c.tool("sw_api_search", query="IThicknessAnalysis", limit=10)
        check("Utilities API 检索与签名", any(x["name"] == "IThicknessAnalysis" for x in util_search["items"])
              and util_desc["methods"][0]["returns"] == "Int32"
              and "swutilitiesapi" in util_desc["methods"][0]["help"])

        cost_desc = c.tool("sw_api_describe", type="ICostManager", member="GetTemplatePathnames")
        cost_search = c.tool("sw_api_search", query="ICostManager", limit=10)
        check("Costing API 检索与签名", any(x["name"] == "ICostManager" for x in cost_search["items"])
              and len(cost_desc["methods"]) >= 1
              and "swcostingapi" in cost_desc["methods"][0]["help"])

        sust_desc = c.tool("sw_api_describe", type="ISustainabilityApp", member="GetSustainabilityMaterial")
        sust_search = c.tool("sw_api_search", query="ISustainabilityApp", limit=10)
        check("Sustainability API 检索与签名", any(x["name"] == "ISustainabilityApp" for x in sust_search["items"])
              and len(sust_desc["methods"]) >= 1
              and "swsustainabilityapi" in sust_desc["methods"][0]["help"])

        dsgn_desc = c.tool("sw_api_describe", type="ISWDesignCheck", member="RunDesignCheck5")
        dsgn_search = c.tool("sw_api_search", query="ISWDesignCheck", limit=10)
        check("Design Checker API 检索与签名", any(x["name"] == "ISWDesignCheck" for x in dsgn_search["items"])
              and dsgn_desc["methods"][0]["returns"] == "Int32"
              and "swdesigncheckerapi" in dsgn_desc["methods"][0]["help"])

        dx_desc = c.tool("sw_api_describe", type="IDimXpertPart", member="GetAnnotationCount")
        dx_search = c.tool("sw_api_search", query="IDimXpertPart", limit=10)
        dx_enum = c.tool("sw_api_describe", type="swDimXpertAutoDimSchemePartType_e")
        check("DimXpert API 检索与签名", any(x["name"] == "IDimXpertPart" for x in dx_search["items"])
              and dx_desc["methods"][0]["returns"] == "Int32"
              and "swdimxpertapi" in dx_desc["methods"][0]["help"]
              and dx_enum["values"]["swDimXpertAutoDimSchemePartType_Prismatic"] == 0)

        page1 = c.tool("sw_api_search", query="Sketch", limit=7)
        page2 = c.tool("sw_api_search", query="Sketch", offset=7, limit=7)
        check("API 检索分页", page1["nextOffset"]==7 and len(page1["items"])==7 and page1["items"]!=page2["items"])
        enum = c.tool("sw_api_describe", type="swAddMateError_e")
        check("真实枚举成功值", enum["values"]["swAddMateError_NoError"]==1)
        prop = c.tool("sw_api_describe", type="IMathVector", member="ArrayData")["properties"][0]
        check("属性赋值参数签名", prop["setParameters"][-1]["name"]=="value" and prop["setParameters"][-1]["comName"])
        c.tool("sw_api_search", query="Sketch", offset=-1, expect_error=True)
        c.tool("sw_api_describe", type="INotARealInterface", expect_error=True)
        if args.schema:
            args.schema.write_text(json.dumps({"tools":tools},ensure_ascii=False,indent=2),encoding="utf-8")
        print(json.dumps(checks,ensure_ascii=False),flush=True)
    except BaseException as error:
        failure = repr(error)
        raise
    finally:
        c.stop()
        (args.output / "result.json").write_text(json.dumps({"success":failure is None and len(checks)==17 and all(x["passed"] for x in checks),"binarySha256":c.binary_sha256,"failure":failure,"checks":checks,"calls":c.calls},ensure_ascii=False,indent=2),encoding="utf-8")


if __name__ == "__main__":
    main()
