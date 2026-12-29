"""真实 MCP→COM→SOLIDWORKS 七大分析与工艺检查插件端到端验收；核验物理/几何解析真值与异常拦截。"""
import argparse
import math
from pathlib import Path
import xml.etree.ElementTree as ET
from advanced import positioned_circle
from real_helpers import Scenario


def check_native_costing(s, templates):
    # The stock metric template lists 6061, not 1060. A block alone has no machining cost.
    template = next(x["path"] for x in templates if x["fileName"].lower() == "machiningtemplate_default(metric).sldctm")
    part = s.new("part")
    t = s.c.tool
    t("sw_sketch_begin", document=part)
    t("sw_sketch_entities", document=part, entities=[{"kind": "rectangle", "start": [0, 0], "end": [60, 40]}])
    t("sw_extrude", document=part, sketch=s.full(part), depthMm=20, name="Stock")
    t("sw_sketch_begin", document=part)
    positioned_circle(s, part, 5, (30, 20))
    t("sw_extrude", document=part, sketch=s.full(part), depthMm=25, cut=True, reverse=True, name="Drill")
    s.validate(part, "通孔成本件", volume=48000 - 500 * math.pi)
    t("sw_document_save", document=part, path=str(s.output / "CostingBlock.SLDPRT"))
    result = t("sw_costing", document=part, action="analyze", method="machining", templatePath=template,
               materialClass="Aluminum Alloys", materialName="6061 Alloy", requireAddIn=True)
    status = t("sw_costing", document=part, action="status", requireAddIn=True)
    s.check("Costing 原生机加工与报价回读",
            result["engine"] == status["engine"] == "costing_addin" and status["hasAnalysis"]
            and result["specificAnalysis"]["materialName"] == "6061 Alloy"
            and result["totalCostPerPart"] > result["materialCost"] > 0 and result["manufacturingCost"] > 0
            and math.isclose(status["totalCostPerPart"], result["totalCostPerPart"], abs_tol=1e-6),
            result["costBreakdown"])
    s.close(part)


def check_native_standards(s, part):
    for standard in ("iso", "gb"):
        directory = s.output / ("dc-" + standard)
        directory.mkdir()
        # A shared report folder may contain unrelated, older checks.
        (directory / "other.xml").write_text('<Standard><Check Status="2" Name="Other"/></Standard>', encoding="utf8")
        result = s.c.tool("sw_design_checker", document=part, action="check", standardFile=standard,
                          reportDir=str(directory), reportFormat="xml", requireAddIn=True)
        report, = [Path(f) for f in result["reportFiles"]]
        root = ET.parse(report).getroot()
        expected = [x.get("Name") for x in root.findall("./Check[@Status='2']")]
        s.check(f"Design Checker 原生 {standard} 报告、摘要与失败项一致",
                result["engine"] == "design_checker_addin" and result["errorCode"] == 0
                and result["standardName"].lower() == standard and report.is_relative_to(directory)
                and root.tag == "Standard" and len(root.findall("./Check")) > 0
                and result["failedCheckCount"] == result["summary"]["totalFailures"] == len(expected)
                and result["passed"] == (not expected)
                and [item["name"] for item in result["failedItems"]] == expected, result)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--dll", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    args = p.parse_args()

    out_dir = args.output.resolve()
    with Scenario(args.dll, out_dir) as s:
        # =========================================================================
        # 1. Costing / Design Checker / Sustainability 环境与模板/标准/材料库探针
        # =========================================================================
        cost_tpl = s.c.tool("sw_costing", action="templates")
        s.check(
            "Costing 模板与 Interop 探针",
            cost_tpl["interopLoaded"] is True and isinstance(cost_tpl["templates"], list),
            {"interopLoaded": cost_tpl["interopLoaded"], "runtimeInstalled": cost_tpl["runtimeInstalled"], "templateCount": cost_tpl["templateCount"]},
        )

        dc_std = s.c.tool("sw_design_checker", document="session", action="standards")
        s.check(
            "Design Checker 标准与 Interop 探针",
            dc_std["interopLoaded"] is True and isinstance(dc_std["standards"], list),
            {"interopLoaded": dc_std["interopLoaded"], "addInInstalled": dc_std["addInInstalled"], "standardCount": dc_std["standardCount"]},
        )

        sus_probe = s.c.tool("sw_sustainability", document="session", action="probe", materialName="1060 Alloy")
        s.check(
            "Sustainability 环境与 GaBi 材料库预检",
            sus_probe["environment"]["interopLoaded"] is True
            and sus_probe["environment"]["gabiEngineInstalled"] is True
            and sus_probe["environment"]["gabiDatabaseInstalled"] is True
            and sus_probe["resolvedMaterial"]["hasEnvironmentalData"] is True,
            {"environment": sus_probe["environment"], "resolvedMaterial": sus_probe["resolvedMaterial"]},
        )

        # =========================================================================
        # 2. Utilities 与内置几何/工艺检查（几何缺陷、壁厚、主曲率、双文档对比）
        # =========================================================================
        p_base = s.new("part")
        s.c.tool("sw_sketch_begin", document=p_base)
        s.c.tool("sw_sketch_entities", document=p_base, entities=[{"kind": "rectangle", "start": [0, 0], "end": [60, 40]}])
        sk_base = s.full(p_base)
        s.c.tool("sw_extrude", document=p_base, sketch=sk_base, depthMm=20, name="基座")
        s.validate(p_base, "对比基准块", volume=48000.0, box=[0, 0, 0, 60, 40, 20])

        # Costing & Design Checker 双模式验证：requireAddIn=true 严格拦截 vs requireAddIn=false 原生引擎实算
        if cost_tpl.get("runtimeInstalled") and cost_tpl.get("templateCount", 0) > 0:
            check_native_costing(s, cost_tpl["templates"])
            s.active(p_base)
        else:
            cost_err = s.c.tool("sw_costing", document=p_base, action="analyze", method="machining", requireAddIn=True, expect_error=True)
            s.check("Costing 未安装组件明确诊断拦截 (requireAddIn=true)", "Costing" in cost_err.get("error", ""), cost_err)

            s.c.tool("sw_costing", document=p_base, action="analyze", templatePath=str(out_dir / "bad_template.txt"), expect_error=True)
            cost_native = s.c.tool(
                "sw_costing",
                document=p_base,
                action="analyze",
                method="machining",
                materialClass="Aluminum Alloys",
                materialName="1060 Alloy",
                lotSize=10,
                totalQuantity=100,
                stockType="block",
                markupPercent=15.0,
                requireAddIn=False,
            )
            cost_status = s.c.tool("sw_costing", document=p_base, action="status", requireAddIn=False)
            cost_3dp = s.c.tool(
                "sw_costing",
                document=p_base,
                action="analyze",
                method="3d_print",
                materialName="ABS",
                lotSize=2,
                totalQuantity=2,
                percentInfill=40.0,
                requireAddIn=False,
            )
            s.check(
                "Costing 原生 B-rep 引擎核算真值 (requireAddIn=false)",
                cost_native["engine"] == "brep_costing"
                and cost_native["totalCostPerPart"] > cost_native["materialCost"] > 0
                and cost_native["manufacturingCost"] > 0
                and cost_native["setupCost"] > 0
                and abs(cost_native["geometrySummary"]["partVolumeMm3"] - 48000.0) < 1e-2
                and abs(cost_native["geometrySummary"]["partMassKg"] - 0.1296) < 1e-3
                and cost_native["featureCount"] >= 1
                and cost_status["hasAnalysis"] is True
                and cost_status["engine"] == "brep_costing"
                and abs(cost_status["totalCostPerPart"] - cost_native["totalCostPerPart"]) < 1e-4
                and cost_3dp["engine"] == "brep_costing"
                and cost_3dp["totalCostPerPart"] > 0,
                {"machining": cost_native["costBreakdown"], "geometry": cost_native["geometrySummary"], "print3dTotal": cost_3dp["totalCostPerPart"]},
            )

            depth = next(dim["name"] for f in s.c.tool("sw_features", document=p_base)
                         if f["name"] == "基座" for dim in f["dimensions"])
            edited = s.c.tool("sw_dimension_set", document=p_base, name=depth, value=40)
            invalid = s.c.tool("sw_costing", document=p_base, action="status")
            s.check("修改尺寸后旧成本失效且不再返回原报价",
                    abs(edited["validation"]["volumeMm3"] - 96000) < 1e-4 and invalid["stale"]
                    and not invalid["hasAnalysis"] and "totalCostPerPart" not in invalid)
            fresh = s.c.tool("sw_costing", document=p_base, action="analyze", method="3d_print",
                             materialName="ABS", lotSize=2, totalQuantity=2, percentInfill=40.0)
            s.check("重新核算使用最新实体体积", fresh["geometrySummary"]["partVolumeMm3"] == 96000
                    and fresh["totalCostPerPart"] != cost_3dp["totalCostPerPart"])
            s.c.tool("sw_dimension_set", document=p_base, name=depth, value=20)

        if dc_std.get("addInInstalled") and any(x.get("source") == "swstd" for x in dc_std.get("standards", [])):
            check_native_standards(s, p_base)
        else:
            dc_err = s.c.tool("sw_design_checker", document=p_base, action="check", requireAddIn=True, expect_error=True)
            s.check("Design Checker 未安装组件明确诊断拦截 (requireAddIn=true)", "Design Checker" in dc_err.get("error", ""), dc_err)

            dc_report_dir = out_dir / "dc-report"
            dc_native = s.c.tool(
                "sw_design_checker",
                document=p_base,
                action="check",
                standardFile="iso",
                reportDir=str(dc_report_dir),
                autoCorrect=False,
                reportFormat="json",
                requireAddIn=False,
            )
            s.check(
                "Design Checker 原生标准引擎核查与报告输出 (requireAddIn=false)",
                dc_native["engine"] == "native_standards"
                and "failedCheckCount" in dc_native
                and "failedItemCount" in dc_native
                and dc_native["standardName"] == "iso"
                and dc_native["totalChecks"] >= 5
                and len(dc_native.get("reportFiles", [])) >= 1
                and Path(dc_native["reportFiles"][0]).exists(),
                {"summary": dc_native["summary"], "totalChecks": dc_native["totalChecks"], "reportFiles": dc_native.get("reportFiles")},
            )

        # Sustainability 状态与评估/许可双模式验证（保存基准件后测试）
        eco_path = out_dir / "EcoBase.SLDPRT"
        s.active(p_base)
        s.c.tool("sw_document_save", document=p_base, path=str(eco_path))
        sus_st0 = s.c.tool("sw_sustainability", document=p_base, action="status")
        s.check(
            "Sustainability 活动零件只读状态与表面积真值 (8800 mm²)",
            sus_st0["environment"]["interopLoaded"] is True
            and sus_st0.get("nativeEngineReady") is True
            and isinstance(sus_st0.get("swgAppAvailable"), bool)
            and sus_st0.get("wakeTrace") == ["ReadOnlyStatus"]
            and abs(sus_st0["surfaceAreaMm2"] - 8800.0) < 1.0,
            sus_st0,
        )
        prior_material = sus_st0["material"]
        original_bytes = eco_path.read_bytes()
        existing = out_dir / "reserved.docx"
        existing.write_bytes(b"unchanged")
        for bad_output in (existing, eco_path, out_dir / "missing" / "bad.json", out_dir / "bad.xls"):
            s.c.tool("sw_sustainability", document=p_base, action="analyze", reportPath=str(bad_output),
                     materialName="1060 Alloy", requireAddIn=False, expect_error=True)
        unchanged = s.c.tool("sw_sustainability", document=p_base, action="status")["material"]
        s.check("无效报告目标在赋材前拒绝", existing.read_bytes() == b"unchanged" and not (out_dir / "missing").exists()
                and eco_path.read_bytes() == original_bytes and all(unchanged.get(k) == prior_material.get(k)
                for k in ("partMaterial", "library", "massKg")), unchanged)
        sus_res = None
        sus_err = None
        try:
            sus_res = s.c.tool(
                "sw_sustainability",
                document=p_base,
                action="analyze",
                materialName="1060 Alloy",
                manufacturingRegion="asia",
                manufacturingProcess="milled",
                useRegion="asia",
                requireAddIn=True,
            )
        except RuntimeError:
            sus_err = s.c.calls[-1]["response"]

        if sus_res is not None:
            s.check(
                "Sustainability 碳足迹与能耗评估 (requireAddIn=true)",
                sus_res["engine"] == "sustainability_addin"
                and sus_res["impacts"]["carbonFootprintKgCo2e"]["total"] > 0
                and sus_res["impacts"]["totalEnergyMj"]["total"] > 0,
                sus_res,
            )
        else:
            sus_st1 = s.c.tool("sw_sustainability", document=p_base, action="status")
            after_material = sus_st1["material"]
            s.check(
                "Sustainability 强制插件失败时保留原材料与质量",
                "Sustainability" in (sus_err or {}).get("error", "")
                and all(after_material.get(k) == prior_material.get(k) for k in ("partMaterial", "library"))
                and abs(after_material["massKg"] - prior_material["massKg"]) < 1e-8,
                {"analyzeDiagnostic": sus_err, "updatedStatus": sus_st1["material"]},
            )

            sus_report = out_dir / "reserved.json"
            sus_native = s.c.tool(
                "sw_sustainability",
                document=p_base,
                action="analyze",
                materialName="1060 Alloy",
                manufacturingRegion="asia",
                manufacturingProcess="milled",
                useRegion="asia",
                durationOfUse=5.0,
                durationUnit="year",
                transportation={"truckKm": 500.0, "boatKm": 1200.0},
                endOfLife={"recycledPercent": 75.0, "incineratedPercent": 10.0, "landfillPercent": 15.0},
                reportPath=str(sus_report),
                requireAddIn=False,
            )
            cf = sus_native["impacts"]["carbonFootprintKgCo2e"]
            en = sus_native["impacts"]["totalEnergyMj"]
            air = sus_native["impacts"]["airAcidificationKgSo2e"]
            water = sus_native["impacts"]["waterEutrophicationKgPo4e"]
            s.check(
                "Sustainability 内置 LCA 引擎四项指标与报告输出 (requireAddIn=false)",
                existing.read_bytes() == b"unchanged" and sus_native["engine"] == "lca_native"
                and sus_native["ready"] is True
                and abs(sus_native["material"]["massKg"] - 0.1296) < 1e-3
                and abs(sus_native["manufacturing"]["surfaceAreaMm2"] - 8800.0) < 1.0
                and cf["total"] > 0
                and en["total"] > 0
                and air["total"] > 0
                and water["total"] > 0
                and abs(sus_native["carbonFootprintTotalKgCo2e"] - cf["total"]) < 1e-5
                and len(sus_native.get("alternativeMaterials", [])) >= 1
                and sus_report.exists(),
                {
                    "engine": sus_native["engine"],
                    "carbonKgCo2e": cf["total"],
                    "energyMj": en["total"],
                    "airKgSo2e": air["total"],
                    "waterKgPo4e": water["total"],
                    "altCount": len(sus_native.get("alternativeMaterials", [])),
                },
            )

        # 构造薄壁+微倒角+双圆角检测件 p_insp：60x40x20 挖腔 54x34x17（3mm 壁厚），外角 R1.5 / R5.0，微倒角 0.3x45°
        p_insp = s.new("part")
        s.c.tool("sw_sketch_begin", document=p_insp)
        s.c.tool("sw_sketch_entities", document=p_insp, entities=[{"kind": "rectangle", "start": [0, 0], "end": [60, 40]}])
        sk_i0 = s.full(p_insp)
        s.c.tool("sw_extrude", document=p_insp, sketch=sk_i0, depthMm=20, name="基座")
        top_insp = s.planar(p_insp, 20, normal=1)
        s.c.tool("sw_sketch_begin", document=p_insp, support=top_insp)
        s.c.tool("sw_sketch_entities", document=p_insp, entities=[{"kind": "rectangle", "start": [3, 3], "end": [57, 37]}])
        sk_icut = s.full(p_insp)
        s.c.tool("sw_extrude", document=p_insp, sketch=sk_icut, depthMm=17, cut=True, reverse=False, name="薄壁腔")

        edges = s.c.tool("sw_geometry", document=p_insp, kind="edges", limit=100)["items"]
        e_r15 = next(
            e["handle"] for e in edges
            if e["startMm"] and e["endMm"]
            and abs(e["startMm"][0]) < 1e-5 and abs(e["endMm"][0]) < 1e-5
            and abs(e["startMm"][1]) < 1e-5 and abs(e["endMm"][1]) < 1e-5
        )
        s.c.tool("sw_fillet", document=p_insp, edges=[e_r15], radiusMm=1.5, name="圆角R1.5")

        edges = s.c.tool("sw_geometry", document=p_insp, kind="edges", limit=100)["items"]
        e_r5 = next(
            e["handle"] for e in edges
            if e["startMm"] and e["endMm"]
            and abs(e["startMm"][0] - 60.0) < 1e-5 and abs(e["endMm"][0] - 60.0) < 1e-5
            and abs(e["startMm"][1]) < 1e-5 and abs(e["endMm"][1]) < 1e-5
        )
        s.c.tool("sw_fillet", document=p_insp, edges=[e_r5], radiusMm=5.0, name="圆角R5")

        edges = s.c.tool("sw_geometry", document=p_insp, kind="edges", limit=100)["items"]
        e_ch = next(
            e["handle"] for e in edges
            if e["startMm"] and e["endMm"]
            and abs(e["startMm"][1] - 40.0) < 1e-5 and abs(e["endMm"][1] - 40.0) < 1e-5
            and abs(e["startMm"][2]) < 1e-5 and abs(e["endMm"][2]) < 1e-5
        )
        s.c.tool("sw_chamfer", document=p_insp, edges=[e_ch], widthMm=0.3, angleDeg=45, name="微倒角")

        ga = s.c.tool("sw_geometry_analysis", document=p_insp, shortEdgeMm=0.6, smallFaceMm2=35.0, sliverFaceMm=0.6)
        expected_ch_w = 0.3 * math.sqrt(2.0)  # 0.424264 mm
        expected_ch_area = 60.0 * expected_ch_w  # 25.455844 mm²
        s.check(
            "几何缺陷分析检出微倒角短边/小面/狭长面真值",
            ga["utilitiesInteropLoaded"] is True
            and ga["hasDefects"] is True
            and ga["counts"]["shortEdges"] == 2
            and abs(ga["shortEdges"][0]["lengthMm"] - expected_ch_w) < 1e-3
            and ga["counts"]["smallFaces"] == 1
            and abs(ga["smallFaces"][0]["areaMm2"] - expected_ch_area) < 0.05
            and ga["counts"]["sliverFaces"] == 1,
            {"counts": ga["counts"], "shortEdge0": ga["shortEdges"][0], "smallFace0": ga["smallFaces"][0]},
        )

        ta = s.c.tool("sw_thickness_analysis", document=p_insp, targetThicknessMm=4.0, mode="thin", resolution="medium")
        s.check(
            "壁厚分析检出 3.0 mm 薄壁腔风险面",
            ta["utilitiesInteropLoaded"] is True
            and 2.0 < ta["minThicknessMm"] <= 3.1
            and ta["thinWallRisk"]["hasRisk"] is True
            and ta["criticalFaceCount"] >= 4,
            {"minThicknessMm": ta["minThicknessMm"], "criticalFaceCount": ta["criticalFaceCount"], "thinWallRisk": ta["thinWallRisk"]},
        )

        cc = s.c.tool("sw_curvature_check", document=p_insp, minAllowedRadiusMm=2.5)
        s.check(
            "曲率检查精准识别 R1.5 违例圆角并放行 R5.0 圆角",
            cc["hasSharpCurvatureViolation"] is True
            and cc["violatingFaceCount"] == 1
            and abs(cc["globalMinRadiusMm"] - 1.5) < 0.02,
            {"violatingFaceCount": cc["violatingFaceCount"], "globalMinRadiusMm": cc["globalMinRadiusMm"]},
        )

        cmp_res = s.c.tool("sw_compare_documents", document1=p_base, document2=p_insp)
        if ga["utilitiesAddInLoaded"]:
            s.check("未保存的对比文档不标记为原生完成",
                    cmp_res["engine"] == "brep_native" and cmp_res["utilitiesReport"]["skippedFileCompare"])
            s.c.tool("sw_compare_documents", document1=p_base, document2=p_insp,
                     requireAddIn=True, expect_error=True)
            s.c.tool("sw_document_save", document=p_insp, path=str(out_dir / "Inspection.SLDPRT"))
            compared = s.c.tool("sw_compare_documents", document1=p_base, document2=p_insp,
                                reportDir=str(out_dir / "compare"), requireAddIn=True)
            native = compared["utilitiesReport"]
            paths = {Path(native[key]) for key in ("featureReportPath", "geometryReportPath")}
            s.check("原生特征与几何对比各返回本次报告入口",
                    compared["engine"] == "utilities_addin" and len(paths) == 2
                    and all(p.is_file() and p.stat().st_size > 0 for p in paths), native)
        s.check(
            "双零件对比特征差异与布尔体积差真值",
            cmp_res["utilitiesInteropLoaded"] is True
            and cmp_res["identicalFeatures"] is False
            and cmp_res["identicalGeometry"] is False
            and cmp_res["features"]["addedCount"] == 5
            and abs(cmp_res["geometry"]["volume1Mm3"] - 48000.0) < 1e-3
            and cmp_res["geometry"]["removedVolumeMm3"] > 31000.0,
            {"features": cmp_res["features"], "geometry": cmp_res["geometry"]},
        )

        # =========================================================================
        # 3. 拔模分析（sw_draft_analysis）：竖直圆柱壁 + 5.7106° 圆台锥面 + 底面负拔模
        # =========================================================================
        p_draft = s.new("part")
        s.c.tool("sw_sketch_begin", document=p_draft)
        ent_dr = s.c.tool(
            "sw_sketch_entities",
            document=p_draft,
            entities=[
                {"kind": "line", "start": [0, 0], "end": [20, 0]},
                {"kind": "line", "start": [20, 0], "end": [20, 10]},
                {"kind": "line", "start": [20, 10], "end": [15, 10]},
                {"kind": "line", "start": [15, 10], "end": [13, 30]},
                {"kind": "line", "start": [13, 30], "end": [0, 30]},
                {"kind": "line", "start": [0, 30], "end": [0, 0]},
                {"kind": "centerline", "start": [0, -5], "end": [0, 35]},
            ],
        )
        axis_dr = ent_dr["entities"][6]["objects"]["ref"]
        sk_dr = s.full(p_draft)
        s.c.tool("sw_revolve", document=p_draft, sketch=sk_dr, axis=axis_dr, name="拔模回转体")

        da = s.c.tool("sw_draft_analysis", document=p_draft, pullDirection=[0, 1, 0], draftAngleDeg=3.0)
        cone_face = next((f for f in da["positive"]["faces"] if f["surfaceType"] == "cone"), None)
        cyl_face = da["requiresDraft"]["faces"][0] if da["requiresDraft"]["faces"] else None
        expected_cone_deg = math.degrees(math.atan(2.0 / 20.0))  # 5.710593°
        expected_cyl_area = 2.0 * math.pi * 20.0 * 10.0  # 1256.637 mm²
        s.check(
            "拔模分析四分类计数与锥角/竖直壁面积真值",
            da["summaryCounts"] == {"positive": 3, "negative": 1, "requiresDraft": 1, "straddle": 0}
            and cone_face is not None
            and abs(cone_face["minDraftAngleDeg"] - expected_cone_deg) < 1e-3
            and cyl_face is not None
            and abs(cyl_face["minDraftAngleDeg"]) < 1e-4
            and abs(cyl_face["areaMm2"] - expected_cyl_area) < 0.1,
            {"summaryCounts": da["summaryCounts"], "coneFace": cone_face, "cylFace": cyl_face},
        )

        # =========================================================================
        # 4. 装配跨组件孔同轴检查（sw_hole_alignment）：1 对同心 + 1 对偏心 1.500 mm
        # =========================================================================
        def make_plate(name: str, hole2_x: float) -> Path:
            pd = s.new("part")
            s.c.tool("sw_sketch_begin", document=pd)
            s.c.tool(
                "sw_sketch_entities",
                document=pd,
                entities=[
                    {"kind": "rectangle", "start": [0, 0], "end": [80, 40]},
                    {"kind": "circle", "center": [20, 20], "radiusMm": 5},
                    {"kind": "circle", "center": [hole2_x, 20], "radiusMm": 5},
                ],
            )
            skp = s.full(pd)
            s.c.tool("sw_extrude", document=pd, sketch=skp, depthMm=10, name=name)
            pth = out_dir / f"{name}.SLDPRT"
            s.active(pd)
            s.c.tool("sw_document_save", document=pd, path=str(pth))
            return pth

        pa_path = make_plate("PlateA", 60.0)
        pb_path = make_plate("PlateB", 61.5)
        asm_h = s.new("assembly")
        s.c.tool("sw_component_add", document=asm_h, path=str(pa_path), translationMm=[0, 0, 0], fixedComponent=True)
        s.c.tool("sw_component_add", document=asm_h, path=str(pb_path), translationMm=[0, 0, 10], fixedComponent=True)

        ha = s.c.tool("sw_hole_alignment", document=asm_h, maxDeviationMm=0.2)
        s.check(
            "孔对齐检查检出同轴孔对与 1.500 mm 偏心孔对",
            ha["totalHolesDetected"] == 4
            and ha["checkedPairCount"] == 2
            and ha["alignedPairCount"] == 1
            and ha["misalignedPairCount"] == 1
            and abs(ha["maxObservedDeviationMm"] - 1.5) < 1e-3,
            {"checkedPairCount": ha["checkedPairCount"], "maxObservedDeviationMm": ha["maxObservedDeviationMm"], "misalignedPairs": ha["misalignedPairs"]},
        )

        # =========================================================================
        # 5. Motion 机构动力学（sw_motion / sw_motion_setup / sw_motion_run）
        #    30 RPM 恒速旋转马达 + -Y 引力运行 0.5 s => 精确转过 90.0°、角速度 180°/s
        # =========================================================================
        p_stator = s.new("part")
        s.c.tool("sw_sketch_begin", document=p_stator)
        s.c.tool(
            "sw_sketch_entities",
            document=p_stator,
            entities=[
                {"kind": "rectangle", "start": [0, 0], "end": [40, 40]},
                {"kind": "circle", "center": [20, 20], "radiusMm": 5},
            ],
        )
        sk_st = s.full(p_stator)
        s.c.tool("sw_extrude", document=p_stator, sketch=sk_st, depthMm=10, name="定子")
        stator_path = out_dir / "Stator.SLDPRT"
        s.active(p_stator)
        s.c.tool("sw_document_save", document=p_stator, path=str(stator_path))

        p_rotor = s.new("part")
        s.c.tool("sw_sketch_begin", document=p_rotor)
        s.c.tool(
            "sw_sketch_entities",
            document=p_rotor,
            entities=[
                {"kind": "rectangle", "start": [0, 0], "end": [80, 20]},
                {"kind": "circle", "center": [10, 10], "radiusMm": 5},
            ],
        )
        sk_ro = s.full(p_rotor)
        s.c.tool("sw_extrude", document=p_rotor, sketch=sk_ro, depthMm=10, name="转子")
        rotor_path = out_dir / "Rotor.SLDPRT"
        s.active(p_rotor)
        s.c.tool("sw_document_save", document=p_rotor, path=str(rotor_path))

        asm_m = s.new("assembly")
        comp_s = s.c.tool("sw_component_add", document=asm_m, path=str(stator_path), translationMm=[0, 0, 0], fixedComponent=True)["component"]["ref"]
        comp_r = s.c.tool("sw_component_add", document=asm_m, path=str(rotor_path), translationMm=[10, 10, 10], fixedComponent=False)["component"]["ref"]

        s_faces1 = s.c.tool("sw_geometry", document=p_stator, kind="faces")["items"]
        r_faces1 = s.c.tool("sw_geometry", document=p_rotor, kind="faces")["items"]
        s_cyl = next(f["handle"] for f in s_faces1 if abs(f["areaMm2"] - math.pi * 100.0) < 1.0)
        r_cyl = next(f["handle"] for f in r_faces1 if abs(f["areaMm2"] - math.pi * 100.0) < 1.0)
        s_cyl_a = s.c.tool("sw_component_entity", document=asm_m, component=comp_s, sourceEntity=s_cyl)["entity"]["ref"]
        r_cyl_a = s.c.tool("sw_component_entity", document=asm_m, component=comp_r, sourceEntity=r_cyl)["entity"]["ref"]
        s.c.tool("sw_mate_add", document=asm_m, entities=[s_cyl_a, r_cyl_a], mateType=1, lockRotation=False)

        s_faces2 = s.c.tool("sw_geometry", document=p_stator, kind="faces")["items"]
        r_faces2 = s.c.tool("sw_geometry", document=p_rotor, kind="faces")["items"]
        s_top = next(f["handle"] for f in s_faces2 if f["normal"] and abs(f["normal"][2] - 1.0) < 1e-6)
        r_bot = next(f["handle"] for f in r_faces2 if f["normal"] and abs(f["normal"][2] + 1.0) < 1e-6)
        s_top_a = s.c.tool("sw_component_entity", document=asm_m, component=comp_s, sourceEntity=s_top)["entity"]["ref"]
        r_bot_a = s.c.tool("sw_component_entity", document=asm_m, component=comp_r, sourceEntity=r_bot)["entity"]["ref"]
        s.c.tool("sw_mate_add", document=asm_m, entities=[s_top_a, r_bot_a], mateType=0, alignment=1)

        r_faces3 = s.c.tool("sw_geometry", document=p_rotor, kind="faces")["items"]
        r_cyl3 = next(f["handle"] for f in r_faces3 if abs(f["areaMm2"] - math.pi * 100.0) < 1.0)
        r_cyl_motor = s.c.tool("sw_component_entity", document=asm_m, component=comp_r, sourceEntity=r_cyl3)["entity"]["ref"]

        m_info = s.c.tool("sw_motion", document=asm_m)
        s.check("Motion 算例管理器与动力学可用性", m_info["motionAnalysisAvailable"] is True and m_info["studyCount"] >= 1, m_info)
        mgr_names = s.api(m_info["motionStudyManager"]["ref"], "IMotionStudyManager", "GetMotionStudyNames", asm_m)
        s.check("IMotionStudyManager 通用 COM 读取算例列表", isinstance(mgr_names, list) and len(mgr_names) >= 1, mgr_names)

        m_setup = s.c.tool(
            "sw_motion_setup",
            document=asm_m,
            action="create_or_configure",
            studyName="转子动力学",
            studyType="motion_analysis",
            durationSec=0.5,
            fps=40,
            motors=[{"kind": "rotary", "entity": r_cyl_motor, "profile": "constant", "speedRpm": 30.0}],
            gravity={"axis": "Y", "reverse": True, "strengthMS2": 9.81},
        )
        s.check("Motion 动力学算例创建与马达/引力挂载", len(m_setup["addedMotors"]) == 1 and m_setup["addedGravity"] is not None, m_setup)

        m_run = s.c.tool("sw_motion_run", document=asm_m, studyName="转子动力学", solve=True, sampleCount=11)
        comp_sum = m_run["components"][0]["summary"]
        rot_deg = comp_sum["cumulativeRotationDeg"]["final"]
        rpm_max = comp_sum["angularSpeedRpm"]["max"]
        dps_max = comp_sum["angularSpeedDegPerSec"]["max"]
        s.check(
            "Motion 动力学求解物理真值 (30 RPM × 0.5 s = 90.0°)",
            m_run["solved"] is True
            and abs(rot_deg - 90.0) < 0.5
            and abs(rpm_max - 30.0) < 0.1
            and abs(dps_max - 180.0) < 0.5
            and m_run["motors"][0]["torqueNm"]["available"] is True
            and m_run["mateReactions"][0]["available"] is True,
            {"rotDeg": rot_deg, "rpmMax": rpm_max, "dpsMax": dps_max, "motorTorque": m_run["motors"][0]["torqueNm"]},
        )

        # SW 2025 SP5 在长会话中曾于高级求解后关闭 Motion 装配时退出。
        # 先按依赖逆序释放前面各组的夹具，验证文档集合，再创建独立的 Simulation 算例。
        for doc in reversed(s.owned.copy()):
            s.close(doc)
        remaining = s.c.tool("sw_documents")
        def identities(docs):
            return sorted((d["document"], d["title"], d["path"], d["dirty"]) for d in docs)
        s.check("进入高级 Simulation 前 Motion 及其他测试夹具已关闭且原文档保持",
                identities(remaining) == identities(s.before), {"before": s.before, "after": remaining})

        # =========================================================================
        # 6. Simulation 高级算例（sw_simulation_advanced 全部 7 大模式全覆盖）
        # =========================================================================
        p_sim = s.new("part")
        s.c.tool("sw_sketch_begin", document=p_sim)
        s.c.tool("sw_sketch_entities", document=p_sim, entities=[{"kind": "rectangle", "start": [0, 0], "end": [20, 10]}])
        sk_sim = s.full(p_sim)
        s.c.tool("sw_extrude", document=p_sim, sketch=sk_sim, depthMm=80, name="悬臂梁")
        s.validate(p_sim, "高级仿真悬臂梁", volume=16000.0, box=[0, 0, 0, 20, 10, 80])

        z0_s = s.planar(p_sim, 0, normal=-1)
        z80_s = s.planar(p_sim, 80, normal=1)
        top_s = next(f["handle"] for f in s.faces(p_sim) if f["normal"] and abs(f["normal"][1] - 1.0) < 1e-8)
        dim_h = next(
            d["localName"]
            for f in s.c.tool("sw_features", document=p_sim)
            for d in f["dimensions"]
            if abs(d["systemValue"] - 0.010) < 1e-6
        )

        # 基础静力算例 1（轴向拉伸 20,000 N => 100 MPa）与静力算例 2（横向弯曲 1,000 N => ~240 MPa）
        s.c.tool(
            "sw_simulation_setup",
            document=p_sim,
            studyName="Static_Axial",
            action="create",
            analysisType="static",
            material={"name": "AISI 304"},
            restraints=[{"kind": "fixed", "entities": [z0_s]}],
            loads=[{"kind": "force", "entities": [z80_s], "valueN": 20000, "reverse": True}],
        )
        s.c.tool("sw_simulation_run", document=p_sim, studyName="Static_Axial", elementSizeMm=6.5)

        s.c.tool(
            "sw_simulation_setup",
            document=p_sim,
            studyName="Static_Bend",
            action="create",
            analysisType="static",
            material={"name": "AISI 304"},
            restraints=[{"kind": "fixed", "entities": [z0_s]}],
            loads=[{"kind": "force", "entities": [z80_s], "direction": top_s, "componentsN": [0, 0, -1000]}],
        )
        s.c.tool("sw_simulation_run", document=p_sim, studyName="Static_Bend", elementSizeMm=6.5)

        # 6.1 疲劳分析（Fatigue）
        res_fat = s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="fatigue",
            studyName="Adv_Fatigue",
            action="setup_and_run",
            options={
                "events": [{"sourceStudy": "Static_Bend", "cycles": 100000, "loadRatio": -1.0, "scaleFactor": 1.0}],
                "snCurve": {"source": "elastic_modulus"},
            },
        )
        adv_fat = res_fat["results"]["advanced"]
        s.check(
            "Simulation 高级算例 1/7：疲劳 S-N 寿命与损伤率",
            res_fat["run"]["solved"] is True
            and adv_fat["minLifeCycles"] > 1000.0
            and 0.0 < adv_fat["maxDamagePercent"] < 1000.0
            and adv_fat["minLoadFactorOfSafety"] > 0.0,
            adv_fat,
        )

        for invalid in ({"events": []}, {"events": [{"sourceStudy": "Static_Bend", "loadingType": "zero_based", "loadRatio": -1}]},
                        {"snCurve": {"source": "invalid"}}, {"snCurve": {"source": "elastic_modulus", "points": [[1, 2], [2, 1]]}},
                        {"snCurve": {"source": "custom"}}, {"snCurve": {"source": "custom", "points": [[1, 100]]}},
                        {"events": [{"sourceStudy": "Static_Bend"}, {"sourceStudy": "DoesNotExist"}]}):
            s.c.tool("sw_simulation_advanced", action="configure", document=p_sim, mode="fatigue",
                     studyName="Adv_Fatigue", options=invalid, expect_error=True)
        observed = s.c.tool("sw_simulation", document=p_sim, studyName="Adv_Fatigue")
        def fatigue_events(value):
            if isinstance(value, dict):
                if "eventCount" in value and "events" in value:
                    yield from value["events"]
                else:
                    for child in value.values():
                        yield from fatigue_events(child)
            elif isinstance(value, list):
                for child in value:
                    yield from fatigue_events(child)
        events = list(fatigue_events(observed))
        s.check("疲劳非法曲线与无效引用不破坏原事件",
                len(events) == 1 and events[0]["cycles"] == 100000 and events[0]["loadRatio"] == -1, events)

        # 6.2 压力容器线性组合设计（Pressure Vessel）
        res_pv = s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="pressure_vessel",
            studyName="Adv_PV",
            action="setup_and_run",
            elementSizeMm=6.5,
            options={
                "combinationType": "linear",
                "combinations": [{"studyName": "Static_Axial", "factor": 1.0}, {"studyName": "Static_Bend", "factor": 1.0}],
            },
        )
        adv_pv = res_pv["results"]["advanced"]
        s.check(
            "Simulation 高级算例 2/7：压力容器组合应力叠加 (>280 MPa)",
            res_pv["run"]["solved"] is True
            and adv_pv["vonMisesStressMpa"]["available"] is True
            and adv_pv["vonMisesStressMpa"]["max"] > 280.0
            and adv_pv["stressIntensityMpa"]["available"] is True,
            {"vonMisesMax": adv_pv["vonMisesStressMpa"]["max"], "intensityMax": adv_pv["stressIntensityMpa"]["max"]},
        )

        # 6.3 非线性分析（Nonlinear）：分步验证 setup -> run -> results，2000 N / 200 mm² = 10.0 MPa
        s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="nonlinear",
            studyName="Adv_Nonlinear",
            action="setup",
            material={"name": "AISI 304"},
            restraints=[{"kind": "fixed", "entities": [z0_s]}],
            loads=[{"kind": "force", "entities": [z80_s], "valueN": 2000, "reverse": True}],
            options={"subType": "static", "endTime": 1.0, "steppingMode": "fixed", "fixedTimeIncrement": 1.0, "largeDisplacement": True, "solver": "ffeplus"},
        )
        nl_run = s.c.tool("sw_simulation_advanced", document=p_sim, mode="nonlinear", studyName="Adv_Nonlinear", action="run", elementSizeMm=8.0)
        nl_res = s.c.tool("sw_simulation_advanced", document=p_sim, mode="nonlinear", studyName="Adv_Nonlinear", action="results", step=1)
        adv_nl = nl_res["advanced"]
        s.check(
            "Simulation 高级算例 3/7：非线性大变形求解与轴向应力真值 (~10 MPa)",
            nl_run["solved"] is True and abs(adv_nl["peakAcrossSteps"]["maxStressMpa"] - 10.0) < 1.5,
            adv_nl["peakAcrossSteps"],
        )

        # 6.4 线性动力学谐波响应（Linear Dynamic - Harmonic）
        res_dyn = s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="dynamic",
            studyName="Adv_Dynamic",
            action="setup_and_run",
            material={"name": "AISI 304"},
            restraints=[{"kind": "fixed", "entities": [z0_s]}],
            loads=[{"kind": "force", "entities": [z80_s], "direction": top_s, "componentsN": [0, 0, -100]}],
            elementSizeMm=6.5,
            options={"subType": "harmonic", "modeCount": 3, "lowerFrequencyHz": 100, "upperFrequencyHz": 1500, "frequencyPoints": 5, "dampingRatio": 0.02},
        )
        adv_dyn = res_dyn["results"]["advanced"]
        s.check(
            "Simulation 高级算例 4/7：线性动力学谐波模态基与峰值响应",
            res_dyn["run"]["solved"] is True
            and adv_dyn["modalBasis"]["modeCount"] == 3
            and adv_dyn["peakAcrossSteps"]["maxStressMpa"] > 0.0,
            {"modalBasis": adv_dyn["modalBasis"], "peak": adv_dyn["peakAcrossSteps"]},
        )

        # 6.5 跌落测试冲击动力学（Drop Test）
        res_drop = s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="droptest",
            studyName="Adv_DropTest",
            action="setup_and_run",
            material={"name": "AISI 304"},
            elementSizeMm=7.5,
            options={
                "dropType": "velocity",
                "impactVelocityMS": 5.0,
                "gravityReference": z0_s,
                "targetOrientation": "normal_to_gravity",
                "solutionTimeAfterImpactMicrosec": 40,
            },
        )
        adv_drop = res_drop["results"]["advanced"]
        s.check(
            "Simulation 高级算例 5/7：跌落冲击 5 m/s 瞬态应力波包络",
            res_drop["run"]["solved"] is True and adv_drop["peakAcrossSteps"]["maxStressMpa"] > 50.0,
            adv_drop["peakAcrossSteps"],
        )

        # 6.6 拓扑优化（Topology Optimization）
        res_topo = s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="topology",
            studyName="Adv_Topology",
            action="setup_and_run",
            material={"name": "AISI 304"},
            restraints=[{"kind": "fixed", "entities": [z0_s]}],
            loads=[{"kind": "force", "entities": [z80_s], "direction": top_s, "componentsN": [0, 0, -200]}],
            elementSizeMm=7.5,
            options={"goal": "best_stiffness_to_weight", "reduceMassPercentage": 30, "maxIterations": 6},
        )
        adv_topo = (res_topo.get("results") or {}).get("advanced")
        if not adv_topo:
            raise AssertionError(f"拓扑优化未返回可读结果，run={res_topo.get('run')}")
        s.check(
            "Simulation 高级算例 6/7：拓扑优化 30% 减重目标、质量云图与位移",
            res_topo["run"]["solved"] is True
            and adv_topo["converged"] is True
            and adv_topo["materialMassPlots"] and not adv_topo["solverConvergenceVerified"]
            and adv_topo["reduceMassPercentage"] == 30
            and adv_topo["displacementMm"]["max"] > 0.0,
            {"converged": adv_topo["converged"], "targetReducedMassKg": adv_topo["targetReducedMassKg"], "displacementMm": adv_topo["displacementMm"]},
        )

        # 6.7 参数化设计优化（Design Optimization）：梁厚 10 mm -> 14 mm 最小化挠度
        res_opt = s.c.tool(
            "sw_simulation_advanced",
            document=p_sim,
            mode="optimization",
            studyName="Adv_Opt",
            action="setup_and_run",
            elementSizeMm=6.5,
            options={
                "baseStudyName": "Static_Bend",
                "variables": [{"name": dim_h, "minMm": 10.0, "maxMm": 14.0, "values": [10.0, 14.0]}],
                "constraints": [{"metric": "von_mises_stress", "comparator": "<=", "limit": 300.0}],
                "objective": {"metric": "displacement", "goal": "minimize"},
            },
        )
        opt_r = res_opt["results"]
        s.check(
            "Simulation 高级算例 7/7：设计优化迭代寻优显著降低悬臂挠度",
            opt_r["converged"] is True
            and opt_r["totalIterations"] == 2
            and abs(opt_r["optimal"]["variables"][dim_h] - 14.0) < 1e-4
            and opt_r["optimal"]["maxDisplacementMm"] < opt_r["initial"]["maxDisplacementMm"] * 0.5,
            {"initial": opt_r["initial"], "optimal": opt_r["optimal"]},
        )

        s.capture(p_sim, "analysis-plugins-sim-adv")

        # =========================================================================
        # 7. 非法参数与跨文档类型防御拦截检查
        # =========================================================================
        s.c.tool("sw_simulation_advanced", document=p_sim, mode="invalid_mode", studyName="Bad", expect_error=True)
        s.c.tool("sw_motion", document=p_sim, expect_error=True)
        s.c.tool("sw_hole_alignment", document=p_sim, expect_error=True)
        s.check("非法模式与跨文档类型异常拦截完成", True)


if __name__ == "__main__":
    main()
