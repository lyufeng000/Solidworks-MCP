"""工程验收的正反例。所有数值均为本套件独立夹具的输入，不是设备默认值。"""
import argparse
import math
from pathlib import Path
from real_helpers import Scenario
from mechanical import anchor


def item(report, name):
    return next(row for row in report["checks"] if row["id"] == name)


def plate(s, width, height, thickness):
    d = s.new()
    s.c.tool("sw_sketch_begin", document=d, planeIndex=0)
    s.c.tool("sw_sketch_entities", document=d, entities=[dict(kind="rectangle", start=[0, 0], end=[width, height])])
    s.c.tool("sw_extrude", document=d, sketch=s.full(d), depthMm=thickness)
    return d


def hole_dimensions(s, d, x, y, diameter, support=None):
    tool = s.c.tool
    tool("sw_sketch_begin", document=d, **(dict(support=support) if support else dict(planeIndex=0)))
    circle = s.circle(d, diameter/2, (x, y))
    s.diameter(d, circle, diameter, (40, 14, 0))
    origin = s.origin(d)
    center = s.api(circle, "ISketchArc", "GetCenterPoint2", d)["ref"]

    def locate(kind, value, pos):
        return tool("sw_dimension_add", document=d, entities=[origin, center], positionMm=pos,
                    value=value, dimensionType=kind)["localName"]
    dx = locate(11, x, [10, -8, 0])
    dy = locate(12, y, [-8, 8, 0])
    end = tool("sw_sketch_end", document=d)
    s.check("基准驱动孔定位", end["constrainedStatus"] == 3, [dx, dy])
    tool("sw_extrude", document=d, sketch=end["feature"]["ref"], depthMm=25,
         cut=True, endCondition="through_all", reverse=False)
    return dx, dy


def sheet(s):
    tool = s.c.tool
    d = s.new()
    empty = tool("sw_validate", document=d)
    s.check("空白零件无驱动草图，不能误报完全定义", empty["sketchStatus"] == "notApplicable"
            and not empty["allSketchesFullyConstrained"] and empty["solidBodies"] == 0)
    tool("sw_sketch_begin", document=d, planeIndex=0)
    tool("sw_sketch_entities", document=d, entities=[dict(kind="rectangle", start=[0, 0], end=[100, 60])])
    sk = s.full(d)
    fm = s.api(d, "IModelDoc2", "FeatureManager", d, operation="get")["ref"]
    tool("sw_select", document=d, entities=[sk])
    s.api(fm, "IFeatureManager", "InsertSheetMetalBaseFlange2", d, Thickness=.002, ThickenDir=False,
          Radius=.002, ExtrudeDist1=.02, ExtrudeDist2=.01, FlipExtruDir=False, EndCondition1=0,
          EndCondition2=0, DirToUse=1, PCBA=None, UseDefaultRelief=False, ReliefType=0, ReliefWidth=.0001,
          ReliefDepth=.0001, ReliefRatio=.5, UseReliefRatio=True, Merge=False, UseFeatScope=True, UseAutoSelect=True)
    dx, dy = hole_dimensions(s, d, 25, 4, 6)
    v = tool("sw_validate", document=d)
    s.check("系统平展草图保留明细且不误伤有效驱动草图", v["sketchStatus"] == "pass" and
            any(k["role"] in ("systemDerived", "suppressed") for k in v["sketches"]), v["sketches"])
    x, y = 25, 4
    for u, w in [(25, 4), (50, 4), (50, 7), (50, 3.04), (25, 4)]:
        for dim, prev, curr in [(dx, x, u), (dy, y, w)]:
            if prev != curr:
                tool("sw_dimension_set", document=d, name=dim, value=curr)
        x, y = u, w
        result = tool("sw_dfm_check", document=d, mode="sheet_metal", minHoleEdgeDistanceRatio=2)
        row = item(result, "sheet_metal_features")
        metrics = row["metrics"]
        expected = "fail" if y < 7 else "pass"
        s.check(f"2 mm 板 Ø6 孔 ({x},{y}) 边距判定", row["status"] == expected and
                len(metrics["holeEdgeMeasurements"]) == 1 and not metrics["unmeasuredHoles"], metrics)
        measure = metrics["holeEdgeMeasurements"][0]
        s.near("孔边到真实板边", measure["minEdgeClearanceMm"], y-3, 1e-7)
        s.near("孔边距比", measure["ratio"], (y-3)/2, 1e-7)
    tool("sw_dimension_set", document=d, name=dy, value=7)
    hole_dimensions(s, d, 33, 7, 6)
    two = item(tool("sw_dfm_check", document=d, mode="sheet_metal"), "sheet_metal_features")
    gaps = two["metrics"]["holeEdgeMeasurements"]
    s.check("同面相邻孔的圆弧净距", len(gaps) == 2 and all(g["boundary"] == "cutout" and
            abs(g["minEdgeClearanceMm"] - 2) < 1e-7 for g in gaps), gaps)
    s.close(d)


def part_and_rib(s):
    tool = s.c.tool
    d = plate(s, 100, 60, 20)
    dx, _ = hole_dimensions(s, d, 20, 24, 8, s.planar(d, 20, normal=1))
    v = tool("sw_validate", document=d)
    spec = dict(configuration=v["activeConfiguration"], solidBodies=1,
                volumeMm3=(6000-16*math.pi)*20, volumeToleranceMm3=.001,
                boxMm=[0, 0, 0, 100, 60, 20], boxToleranceMm=.001, holeCount=1,
                holes=[dict(centerMm=[20, 24, 10], axis=[0, 0, -1], angularToleranceDeg=.01,
                            diameterMm=8, depthMm=20, toleranceMm=.001)],
                dimensions=[dict(name=dx, value=20, unit="mm", tolerance=.001)])
    for index, x in enumerate((20, 21, 20)):
        if index:
            tool("sw_dimension_set", document=d, name=dx, value=x)
        v = tool("sw_validate", document=d, expectations=spec)
        a = v["acceptance"]
        failed = {r["item"] for r in a["checks"] if r["status"] != "pass"}
        s.check(f"同体积同包络孔位 X={x} 独立核验", v["documentUnitSystem"] and v["allSketchesFullyConstrained"]
                and failed == ({"dimension", "cylindricalHole"} if x == 21 else set())
                and a["status"] == ("fail" if x == 21 else "pass"), a)
    for bad in [{}, {"solidBodes": 1}, {"boxMm": [1]}, {"dimensions": [{"name": dx}]}]:
        tool("sw_validate", document=d, expectations=bad, expect_error=True)
    other = tool("sw_validate", document=d, expectations=dict(configuration="__missing__", solidBodies=2))
    s.check("错误配置和实体数不能通过", all(r["status"] == "fail" for r in other["acceptance"]["checks"]))
    s.close(d)

    d = plate(s, 100, 60, 10)

    def cnc():
        report = tool("sw_dfm_check", document=d, mode="cnc", pullDirection=[0, 0, 1])
        return item(report, "thin_ribs_and_bosses")
    stock = cnc()
    s.check("普通板不误判成高筋", stock["metrics"]["detectedWallPairCount"] == 0, stock)
    tool("sw_sketch_begin", document=d, support=s.planar(d, 10, normal=1))
    tool("sw_sketch_entities", document=d, entities=[dict(kind="rectangle", start=[25, 10], end=[26, 40])])
    tool("sw_extrude", document=d, sketch=s.full(d), depthMm=10)
    rib = cnc()
    overhang = item(tool("sw_dfm_check", document=d, mode="fdm", pullDirection=[1, 0, 0]), "overhang")
    s.check("侧向成形辨识悬垂，排除底板接触面", overhang["metrics"]["riskyFaces"] == 1 and
            overhang["status"] == "warning", overhang)
    s.check("真实薄筋 H/T=10 必须检出", rib["metrics"]["riskyThinWallCount"] >= 1 and
            any(abs(w["heightToThicknessRatio"]-10) < 1e-6 for w in rib["metrics"]["thinWalls"]), rib)
    s.close(d)


def printing(s):
    tool = s.c.tool
    d = plate(s, 300, 20, 10)

    def inspect(**profile):
        return tool("sw_dfm_check", document=d, mode="fdm", fdmProfile=profile, minWallThicknessMm=1)
    none = inspect()
    missing = item(none, "build_envelope")
    s.check("未提供打印尺寸，不推测设备或拆件", missing["status"] == "unknown" and
            none["manufacturable"] is None and all(x["fits"] is None for x in missing["metrics"]["candidates"]), missing)
    fit = dict(maleNominalMm=10, femaleNominalMm=10.3, minGapMm=.1, maxGapMm=.5)
    data = dict(buildVolumeMm=[250, 250, 50], rotationsDeg=[0, 45, 90], fit=fit)
    result = inspect(**data)
    choices = item(result, "build_envelope")["metrics"]["candidates"]
    s.check("旋转投影与未校准配合", [c["fits"] for c in choices] == [False, True, False] and
            item(result, "printed_fit")["status"] == "unknown", choices)
    s.near("45° 真实跨度", choices[1]["sizeMm"][0], 320 / math.sqrt(2))
    fit.update(maleMeasuredMm=[9.98, 10.05], femaleMeasuredMm=[10.24, 10.35])
    measured = inspect(**data)
    s.check("实测试片间隙区间", item(measured, "printed_fit")["status"] == "pass" and
            measured["manufacturable"] is True, measured["checks"])
    fit.update(maleMeasuredMm=[10, 10.3])
    failed = inspect(**data, marginMm=[30, 0, 0])
    s.check("边距和最差配合不通过", failed["manufacturable"] is False and
            all(item(failed, name)["status"] == "fail" for name in ["build_envelope", "printed_fit"]))
    for invalid in [dict(buildVolumeMm=[1, 0, 3]), dict(bedXAxis=[0, 0, 1]), dict(lineWidth=2)]:
        tool("sw_dfm_check", document=d, mode="fdm", fdmProfile=invalid, expect_error=True)
    s.validate(d, "只读打印筛查保留实体", volume=60000, box=[0, 0, 0, 300, 20, 10])
    side = tool("sw_dfm_check", document=d, mode="fdm", pullDirection=[1, 0, 0],
                fdmProfile=dict(lineWidthMm=.45, minPerimeters=3))
    s.near("自选成形方向", item(side, "build_envelope")["metrics"]["candidates"][0]["sizeMm"][2], 300)
    s.near("参考道宽", item(side, "wall_thickness")["metrics"]["perimeterWidthMm"], 1.35)
    s.close(d)

    d = plate(s, 30, 10, 5)
    tool("sw_sketch_begin", document=d, planeIndex=0)
    lines = tool("sw_sketch_entities", document=d, entities=[dict(kind="rectangle", start=[290, 20],
                 end=[320, 30])])["entities"][0]["objects"]
    corner = s.api(lines[0]["ref"], "ISketchLine", "GetStartPoint2", d)["ref"]
    anchor(s, d, corner, s.point(corner, d)[:2])
    tool("sw_extrude", document=d, sketch=s.full(d), depthMm=5)
    overall = inspect(buildVolumeMm=[180, 180, 20])
    check = tool("sw_validate", document=d, expectations=dict(solidBodies=2,
                 boxMm=[0, 0, 0, 320, 30, 5], boxToleranceMm=.0001))
    s.check("多实体保持原位评估整体包络", check["acceptance"]["status"] == "pass" and
            item(overall, "build_envelope")["status"] == "fail", check["combinedBoxMm"])
    s.close(d)


def assembly(s):
    tool = s.c.tool
    d = plate(s, 10, 10, 10)
    path = str(s.output / "clearance.SLDPRT")
    tool("sw_document_save", document=d, path=path)
    a = s.new("assembly")
    base, moving = [tool("sw_component_add", document=a, path=path, fixedComponent=x == 0,
                        translationMm=[x, 0, 0])["component"]["ref"] for x in [0, 12]]
    names = [row["name"] for row in tool("sw_components", document=a)]
    spec = dict(active=names, suppressed=[], pairs=[dict(first=base, second=moving, minMm=1)])
    for x in [12, 10.5, 9, 12]:
        tool("sw_component_transform", document=a, component=moving, translationMm=[x, 0, 0])
        tool("sw_select", document=a, entities=[base], mark=4)
        report = tool("sw_interference", document=a, expectations=spec)
        check = report["acceptance"]
        s.check(f"位姿 {x} 干涉及间隙分开判定", report["complete"] and report["count"] == int(x < 10)
                and check["status"] == ("pass" if x >= 11 else "fail"), check)
        if x >= 10:
            s.near("组件间隙读回", check["checks"][-1]["actual"]["clearanceMm"], x-10)
        saved = tool("sw_select", document=a, readOnly=True)
        s.check("干涉检查恢复选择", saved["count"] == 1 and saved["items"][0]["mark"] == 4
                and saved["items"][0]["entity"]["ref"] == base, saved)
    wrong = tool("sw_interference", document=a, expectations=dict(active=names[:1]))
    s.check("零干涉也能检出组件清单不符", wrong["count"] == 0 and wrong["acceptance"]["status"] == "fail")
    missing = tool("sw_interference", document=a, expectations=dict(
        pairs=[dict(first=base, second="absent", minMm=0)]))
    s.check("组件缺失不误报零间隙", missing["acceptance"]["status"] == "unknown")
    s.close(a)
    s.close(d)


def tolerance(s):
    def analyze(chain, **kwargs):
        return s.c.tool("sw_tolanalyst", document="session", action="analyze", chain=chain,
                        unit="mm", requireAddIn=False, **kwargs)
    for dist, expected in [("uniform", 50), ("triangular", 75)]:
        cap = analyze([dict(nominal=10, plusMinus=1, distribution=dist)], mode="1d",
                      specMin=9.5, specMax=10.5)["capability"]
        s.check("单项有界分布 " + dist, cap["yieldMethod"] == "exact_" + dist and
                cap["yieldPercent"] == expected, cap)
    distributions = [dict(nominal=10, plusMinus=1, distribution=d) for d in ("uniform", "triangular")]
    mixed = analyze(distributions, mode="1d", specMin=19, specMax=21)["capability"]
    whole = analyze(distributions, mode="1d", specMin=18, specMax=22)["capability"]
    s.check("统计估算和完整有界区间标记", mixed["yieldMethod"] == "normal_approximation" and
            not mixed["measuredProcess"] and whole["yieldMethod"] == "bounded_support" and whole["yieldPercent"] == 100)
    links = [dict(nominal=10, plusMinus=1, direction=[1, i, 0]) for i in (1, -1)]
    vector = analyze(links, mode="3d")["vector3D"]
    s.near("共享符号的最坏合成偏差", vector["worstCaseResultantPlusMinus"], math.sqrt(2))
    s.near("保守上界单列", vector["worstCaseResultantUpperBound"], 2)
    bound = analyze(links*9, mode="3d")["vector3D"]
    s.check("大链只报告上界", bound["worstCaseResultantPlusMinus"] is None and
            bound["worstCaseResultantMethod"] == "upper_bound_only")


def run_engineering(s):
    for test in (sheet, part_and_rib, printing, assembly, tolerance):
        test(s)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    with Scenario(args.dll, args.output.resolve()) as scenario:
        run_engineering(scenario)
