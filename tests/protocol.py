"""不启动 SW 的 MCP 工具发现、元数据检索、分页和签名验收。"""
import argparse
import json
from pathlib import Path
from mcp_client import Client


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
        assert value, name
    try:
        tools = c.request("tools/list", {})["tools"]
        check("工具名唯一", len(tools)==len({t["name"] for t in tools})==48)
        check("工具输入 Schema", all(t["inputSchema"]["type"]=="object" for t in tools))
        cap = c.tool("sw_capabilities")
        check("Simulation 接口库加载", cap["api"]["simulationInteropLoaded"] is True and cap["api"]["interfaces"] > 550)
        sim_search = c.tool("sw_api_search", query="ICWStudy", limit=10)
        check("Simulation API 检索", any(x["name"] == "ICWStudy" for x in sim_search["items"]))
        sim_enum = c.tool("sw_api_describe", type="swsAnalysisStudyType_e")
        check("Simulation 枚举描述", sim_enum["values"]["swsAnalysisStudyTypeStatic"] == 0)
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
        (args.output / "result.json").write_text(json.dumps({"success":failure is None and len(checks)==8 and all(x["passed"] for x in checks),"binarySha256":c.binary_sha256,"failure":failure,"checks":checks,"calls":c.calls},ensure_ascii=False,indent=2),encoding="utf-8")


if __name__ == "__main__":
    main()
