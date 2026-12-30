"""不启动 SW 的 MCP 工具发现、元数据检索、分页和签名验收。"""
import argparse
import json
import struct
from pathlib import Path
from mcp_client import Client


EXPECTED_NEW_TOOLS = {
    "sw_addins",
    "sw_drawing",
    "sw_events",
    "sw_docmgr",
    "sw_bridge",
    "sw_coverage",
    "sw_inspection_project",
    "sw_cam",
    "sw_visualize",
    "sw_dfmxpress",
    "sw_flow_project",
    "sw_drawing_annotation",
    "sw_flow_feature",
    "sw_flow_results",
    "sw_plastics_study",
    "sw_tolanalyst_study",
    "sw_toolbox",
    "sw_routing",
    "sw_motion_legacy",
    "sw_featureworks",
    "sw_scanto3d",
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
    root = Path(__file__).resolve().parents[1]
    config = json.loads((root / "config/mcp.json").read_text(encoding="utf8"))["mcpServers"]["solidworks"]
    if config != {"command": "dotnet", "args": [r"<PATH_TO_REPO>\artifacts\server\SolidworksMcp.dll", "mcp"]}:
        raise ValueError("MCP 示例必须使用可替换的仓库路径和显式 mcp 子命令")
    command = [config["command"], *(arg.replace("<PATH_TO_REPO>", str(root)) for arg in config["args"])]
    if Path(command[1]).resolve() != args.dll.resolve():
        raise ValueError("协议验收要求示例配置和 --dll 指向同一构建")
    c = Client(args.dll, args.output / "server.log", command=command)
    checks = []
    failure = None
    expected_checks = 31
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
        unsupported = {
            "sw_plastics_study": ["prepare", "mesh", "run", "finish"],
            "sw_dfmxpress": ["start", "run", "results", "close"],
            "sw_featureworks": ["recognize"],
        }
        exp = cap["experimental"]
        coverage = c.tool("sw_coverage")
        assert exp == coverage["experimental"]
        assert exp["notImplementedActions"] == unsupported
        partial = set(exp["pendingActions"]) | set(exp["pendingScenarios"]) | set(unsupported)
        assert partial == {"sw_addins", "sw_drawing", "sw_inspection_project", "sw_motion_setup",
                           "sw_routing", "sw_scanto3d", "sw_featureworks", "sw_tolanalyst_study",
                           "sw_dfmxpress", "sw_plastics_study"}
        assert partial <= tool_names
        check("整项待复验清单为空，常规工具不带实验性标记",
              exp["pendingTools"] == []
              and all("待复验" not in tools_by_name[n]["description"]
                      and not tools_by_name[n]["description"].startswith("【实验性")
                      for n in tool_names - partial - {"sw_sustainability"}))
        dm = c.tool("sw_docmgr", action="status")
        status = cap["availability"]["sw_docmgr"]
        check("Document Manager 可用性与许可诊断一致",
              status == coverage["availability"]["sw_docmgr"]
              and status == {k: dm[k] for k in ("available", "licenseKeyConfigured", "reason") if k in dm}
              and (dm["licenseKeyConfigured"] or dm["available"] is False)
              and tools_by_name["sw_docmgr"]["description"].startswith("【缺少独立 API 许可时不可用】"))
        check("Sustainability 独立标为实验性",
              exp["tools"] == ["sw_sustainability"]
              and {n for n, t in tools_by_name.items() if t["description"].startswith("【实验性】")} == {"sw_sustainability"})
        for name,op in (("sw_plastics_study","preflight"),("sw_plastics_study","batch"),
                        ("sw_tolanalyst_study","map"),("sw_tolanalyst_study","solve"),("sw_dfmxpress","drill")):
            assert op in cap["actionSupport"][name]["implemented"] and op in exp["pendingActions"][name]
        assert "reconstruct" in cap["actionSupport"]["sw_featureworks"]["implemented"]
        assert "surface" in exp["pendingActions"]["sw_scanto3d"]
        assert "surface" in cap["actionSupport"]["sw_scanto3d"]["implemented"]
        assert set(exp["pendingActions"]["sw_drawing"]) == {"auto_probe", "auto_generate"}
        assert c.request("tools/list", {})["tools"] == tools
        for name, tool in tools_by_name.items():
            desc = tool["description"]
            assert desc.startswith("【实验性范围 · ") == (name in partial)
        check("实验性范围、动作状态和工具说明一致", True)
        for name, actions in unsupported.items():
            assert "未实现" in tools_by_name[name]["description"]
            assert cap["actionSupport"][name]["notImplemented"] == actions
            for action in actions:
                # No connection, document or plugin is available here. The guard must still win.
                ret = c.tool(name, action=action, confirm=True, expect_error=True)
                assert ret["errorCode"] == "FEATURE_NOT_IMPLEMENTED" and ret["sideEffects"] is False
                assert ret["action"] == action and ret["tool"] == name
        check("未实现的动作不进入 SOLIDWORKS 会话", c.tool("sw_addins")["connected"] is False)
        # A minimal test fixture verifies the file route with no SW connection.
        # This is a parser check, never evidence that a solver actually ran.
        model = args.output.resolve() / "fixture.sldprt"
        study = model.with_suffix("") / "Sample"
        study.mkdir(parents=True)
        model.write_bytes(b"parser fixture")
        query = dict(path=str(model), configuration="Sample")
        def read_study(action="read", **opts):
            return c.tool("sw_plastics_study", action=action, **query, **opts)
        read_study(expect_error=True)
        record = study / "Sample.sync"
        def bind(path):
            raw = str(path).encode("utf-16-le")
            record.write_bytes(bytes(40)+struct.pack("<ii",6,len(raw))+raw)
        bind(model.with_name("wrong.sldprt"))
        read_study(expect_error=True)
        bind(model)
        for jobs in ([],[query],[dict(**query,invalid=True)]):
            c.tool("sw_plastics_study",action="batch",jobs=jobs,expect_error=True)
        read_study("batch",jobs=[query],expect_error=True)
        assert not c.tool("sw_addins")["connected"]
        read_study(document="invalid", expect_error=True)
        read_study("load", expect_error=True)
        for action in unsupported["sw_plastics_study"]:
            blocked = read_study(action, confirm=True, expect_error=True)
            assert blocked["errorCode"] == "FEATURE_NOT_IMPLEMENTED" and blocked["sideEffects"] is False
        header = read_study()
        assert header["bound"] and header["loaded"] is None and header["document"] is None
        assert not read_study("results", stages="fp")["results"]["completed"]
        for ext in ("FR3","PR3"):
            (study / ("Sample."+ext)).write_bytes(b"test")
        (study/"Sample.KD3").write_text("Filling stage results summary\nFilling stage has completed\n"
            "Post-filling stage has completed\n### Solid FILL-PACK V2026 Analysis has Completed ###\n"
            "Filling end time = 1.25\n", encoding="ascii")
        (study/"Sample.WD3").write_text("Fatal error\n25204 : Total deformation = 12.3",encoding="ascii")
        info = read_study("results", stages="fp")["results"]
        assert info["completed"] and info["bound"] and not info["verifiedThisRun"] and not info["errors"]
        assert info["metrics"]["fillTimeSec"] == 1.25 and info["metrics"]["totalDeformationMm"] is None
        assert not read_study("results", stages="fpw")["results"]["completed"]
        check("Plastics 文件读取校验路径绑定、阶段隔离及历史来源", c.tool("sw_addins")["connected"] is False)
        # A one-cell fixture verifies the parser and digest gate, never a native solve.
        def put(ext,text):
            (study/("Sample."+ext)).write_text(text,encoding="ascii")
        put("MAL","   Product_Name = Fixture ABS | test\n")
        put("PRC","[Flpk_ProcessData]\n"+"".join(
            f"Strc= {31000+i} Matd= 0 Valu= 2.0 Sr1= {50001 if i==1 else 0} Sr2= {2 if i==1 else 0} | edit\n"
            for i in range(1,5))+"[EOF]\n")
        put("BC3","[Node_Elem_Info]\n4\n1\n[EOF]\n[Gate_Info]\n1 2\n[EOF]\n")
        cell="1 5 1 2 3 4 -1 0 f"
        geometry=("/* 200301 Simpoe Full 3D Geometry Data-PRMC-N-XYZ */\n1 0 0 0 4 1 1 1 1\n"+cell+
                  "\n1 0 0 0 -1\n2 1 0 0 -1\n3 0 1 0 -1\n4 0 0 1 -1\n[Surface_Data_3]\n")
        put("PG3",geometry)
        def audit(**kw):
            return read_study("preflight",stages="fp",**kw)
        preview=audit()
        assert preview["geometry"]["tetrahedra"]==1 and not preview["nativeSubmitted"] and not preview["verifiedThisRun"]
        assert abs(preview["geometry"]["cavityVolumeFileUnits3"]-1/6)<1e-12
        assert audit(inputSha256=preview["inputSha256"])==preview
        read_study("preflight",stages="cfpw",expect_error=True)
        for invalid in (cell.replace("3 4","3 3"),cell.replace("3 4","3 5"),cell.replace("3 4","4 3"),
                        cell.replace("1 5","1 9")):
            put("PG3",geometry.replace(cell,invalid))
            audit(expect_error=True)
        put("PG3",geometry.replace("0 0 1 -1","0 0 0 -1"))
        audit(expect_error=True)
        put("PG3",geometry.replace("0 0 1 -1","0 0 2 -1"))
        assert "inputSha256" in audit(inputSha256=preview["inputSha256"],expect_error=True)["error"]
        check("Plastics 预检拒绝退化、反向、越界、重复节点及已变更的网格", c.tool("sw_addins")["connected"] is False)
        hidden = c.tool("sw_connect", visible=False, processId=-1, expect_error=True)
        check("禁止隐藏连接且未产生副作用", hidden.get("errorCode") == "SW_INTERACTIVE_SESSION_REQUIRED"
              and hidden.get("sideEffects") is False and c.tool("sw_addins")["connected"] is False)
        for interface, member, operation in (
            ("ISldWorks", "Visible", "set"), ("ISldWorks", "DocumentVisible", "call"),
            ("ISldWorks", "UserControlBackground", "set"), ("IFrame", "KeepInvisible", "set"),
            ("IModelDoc2", "Visible", "set"), ("ISldWorks", "OpenDoc6", "call"),
        ):
            blocked = c.tool("sw_api_invoke", interfaceName=interface, member=member, operation=operation,
                             handle="invalid", arguments={}, expectedDocument="session", expect_error=True)
            assert blocked.get("errorCode") == "API_MEMBER_BLOCKED" and blocked["sideEffects"] is False, blocked
        check("原始接口拒绝窗口隐藏和绕过文档检查", c.tool("sw_addins")["connected"] is False)
        # Use an invalid handle without a connection. The policy must reject before any dispatch.
        for interface, member in (("ISldWorks", "JournalManager"), ("IJournalManager", "ClickDialogControl"),
                                  ("IModelView", "GetMouse"), ("IMouse", "MoveXYZ"),
                                  ("IPropertyManagerPageButton", "Caption"), ("ISldWorks", "RunAttachedMacro")):
            blocked = c.tool("sw_api_invoke", interfaceName=interface, member=member, operation="call",
                             handle="invalid", arguments={}, expectedDocument="session", expect_error=True)
            assert blocked.get("errorCode") == "API_MEMBER_BLOCKED" and blocked["sideEffects"] is False, blocked
        check("原始接口拒绝模拟输入、控件和宏", c.tool("sw_addins")["connected"] is False)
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
        addins = c.tool("sw_addins")
        check("离线插件清单不连接 SW", addins["connected"] is False and
              len({r["clsid"] for r in addins["registered"]}) == len(addins["registered"])
              and addins["simulation"]["callbackAvailable"] is None)
        for invalid in [dict(action="other"), dict(action="list", license="premium"),
                        dict(action="simulation", license="other"), dict(action="bind", plugin="not-registered")]:
            c.tool("sw_addins", **invalid, expect_error=True)
        libraries = {row["name"].split(".")[-1]: row for row in api["libraries"]}
        check("接口库统计与目录一致", sum(r["interfaces"] for r in libraries.values()) == api["interfaces"]
              and sum(r["enums"] for r in libraries.values()) == api["enums"])
        optional = {"fworks": "IFeatureWorksApp", "sldtoolboxconfigureaddin": "IToolboxConfiguratorAddin",
                    "sw3dprinter": "ISw3DPrinter", "swbrowser": "IPDMDocManager",
                    "swcommands": "swCommands_e", "swdocumentmgr": "ISwDMDocument",
                    "swpublished": "IPropertyManagerPageHandler", "SWRoutingLib": "IRouteManager",
                    "swinspectionAddIn": "IInspectionAddinMgr"}
        for lib, name in optional.items():
            if lib not in libraries:
                continue
            page = c.tool("sw_api_search", query=name, library=lib)
            assert page["metadataOnly"] == (lib in {"swdocumentmgr", "swpublished"})
            assert any(x["name"] == name for x in page["items"]), lib
            assert c.tool("sw_api_describe", type=name, member="__none__")["library"] == libraries[lib]["name"]
        check("可选接口库按库检索隔离", not c.tool("sw_api_search", query="ICWStudy", library="sldworks")["items"])
        raw = api["nativeTypeLibraries"]
        assert len({lib["name"].casefold() for lib in raw}) == len(raw)
        for lib in raw:
            assert lib["source"] and (lib["libId"] or lib["error"])
            if lib["error"]:
                continue
            page = c.tool("sw_api_search", query="", library=lib["name"], limit=2)
            assert page["metadataOnly"] and page["complete"] == (not page["errors"])
            assert (page["total"] > 0 and 0 < len(page["items"]) <= 2) or page["errors"]
            supplemental = page.get("localDeclarations", [])
            assert all(x["index"] in {e["index"] for e in page["errors"]} for x in supplemental)
            if (str(lib.get("libId")).lower()=="de752da2-6634-4a5b-8c5f-2321f288f0ea"
                    and lib["typeCount"] == 14 and len(page["errors"]) == 6):
                expected_checks += 3
                counts = {x["name"]:x["directFunctions"] for x in supplemental}
                check("Visualize 未解析引用保留错误和直接声明",
                      not page["complete"] and len(counts)==6 and sum(counts.values())==47
                      and counts.get("CldDeviationAnalysis")==38 and counts.get("CldGeom")==0)
                entries = c.tool("sw_api_search", query="CldImportOperator SetAxisSystem", library=lib["name"])
                member, = entries["items"]
                p0, = member["parameters"]
                check("使用本地签名，外部引用以库名和 IID 标识",
                      member["declaredOnly"] and member["signatureKind"]=="vtable"
                      and member["dispId"]==1610940419 and p0["name"]=="iAxisSystem"
                      and "MecModTypeLib.tlb#6e1073c2-d7cb-11d3-85a0-00108301432b" in p0["signature"])
                pages = [c.tool("sw_api_search", query="CldDeviationAnalysis Threshold", library=lib["name"],
                                offset=j,limit=1)["items"][0] for j in range(2)]
                check("同名属性按读写分开分页", {x["invokeKind"] for x in pages} ==
                      {"INVOKE_PROPERTYGET","INVOKE_PROPERTYPUT"} and pages[0]["dispId"]==pages[1]["dispId"])
        current = {r["name"] for r in raw}
        if "camworks" in current:
            cam = c.tool("sw_api_search", library="camworks", query="ICWApp5 GetMachines")
            p = next(x for x in cam["items"] if x["name"] == "GetMachines")["parameters"][0]
            assert p["nameKnown"] and p["isIn"] and not p["isOut"] and p["signature"] == "VT_I4"
        if "nikcommonapi2" in current:
            assert c.tool("sw_api_search", library="nikcommonapi2", query="IModelDoc CloneProject")["total"] > 0
        coverage = c.tool("sw_coverage")["tools"]
        assert {t["tool"] for t in coverage} == tool_names
        assert next(t for t in coverage if t["tool"] == "sw_addins")["failed"] >= 4
        error = c.tool("sw_api_search", query="", library="../unknown.tlb", expect_error=True)
        check("只读类型库拒绝任意路径", error["type"] == "ArgumentException")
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
        if len(checks) != expected_checks:
            raise AssertionError(f"Expected {expected_checks} protocol checks, got {len(checks)}")
        if args.schema:
            args.schema.write_text(json.dumps({"tools":tools},ensure_ascii=False,indent=2),encoding="utf-8")
        print(json.dumps(checks,ensure_ascii=False),flush=True)
    except BaseException as error:
        failure = repr(error)
        raise
    finally:
        c.stop()
        (args.output / "result.json").write_text(json.dumps({"success":failure is None and len(checks)==expected_checks and all(x["passed"] for x in checks),"binarySha256":c.binary_sha256,"failure":failure,"checks":checks,"calls":c.calls},ensure_ascii=False,indent=2),encoding="utf-8")


if __name__ == "__main__":
    main()
