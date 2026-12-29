"""Isolated desktop checks for native workflows. Run one case per new directory."""
import argparse
import sys
import csv
import hashlib
import json
import math
import os
import time
from pathlib import Path
import shutil
import struct
import winreg
import xml.etree.ElementTree as ET

from flow_native import (close_test_sw, copy_samples, launch_normal_sw, list_sw_pids,
                         resolve_examples_dir, resolve_pwsh, resolve_sw_exe)
from mcp_client import Client


def dimensioned_plate_sketch(c, doc, width, height, radius=None):
    # The SW 2026 fully defined status alone cannot prove a rectangle kept
    # its intended size. Drive both sides and the optional bore explicitly.
    shapes = [dict(kind="rectangle", start=[0, 0], end=[width, height])]
    if radius is not None:
        shapes.append(dict(kind="circle", center=[35, 20], radiusMm=radius))
    c.tool("sw_sketch_begin", document=doc)
    drawn = c.tool("sw_sketch_entities", document=doc, entities=shapes, inferRelations=False)["entities"]

    def call(handle, interface, member):
        c.tool("sw_api_describe", type=interface, member=member)
        return c.tool("sw_api_invoke", handle=handle, interfaceName=interface,
                      member=member, expectedDocument=doc, arguments={})["value"]

    def drive(refs, position, value, kind):
        dim = c.tool("sw_dimension_add", document=doc, entities=refs, positionMm=position,
                     value=value, dimensionType=kind)
        assert math.isclose(dim["systemValue"] * 1000, value, abs_tol=1e-6), dim

    sides = drawn[0]["objects"]
    corner = call(sides[0]["ref"], "ISketchLine", "GetStartPoint2")["ref"]
    origin = next(f["handle"] for f in c.tool("sw_features", document=doc)
                  if f["type"] == "OriginProfileFeature")
    datum = call(origin, "IFeature", "GetSpecificFeature2")["ref"]
    point = call(datum, "ISketch", "GetSketchPoints2")[0]["ref"]
    c.tool("sw_sketch_relation", document=doc, entities=[corner, point], relation="sgCOINCIDENT")
    drive([sides[0]["ref"]], [width / 2, -10, 0], width, 11)
    drive([sides[1]["ref"]], [width + 10, height / 2, 0], height, 12)
    if radius is not None:
        circle = drawn[1]["objects"]["ref"]
        drive([circle], [55, 38, 0], radius * 2, 6)
        center = call(circle, "ISketchArc", "GetCenterPoint2")["ref"]
        drive([point, center], [17.5, -18, 0], 35, 11)
        drive([point, center], [-10, 10, 0], 20, 12)
    sketch = c.tool("sw_sketch_end", document=doc)
    assert sketch["constrainedStatus"] == 3, sketch
    return sketch["feature"]["ref"]


def plate(c, folder, owned, cam, hole=False, radius=6, filename="Plate"):
    doc = c.tool("sw_document_new", kind="part", keepCam=cam)["document"]
    owned.append(doc)
    c.tool("sw_events", action="start", document=doc)
    sketch = dimensioned_plate_sketch(c, doc, 100, 60, radius if cam or hole else None)
    result = c.tool("sw_extrude", document=doc, sketch=sketch, depthMm=20, name="Plate")
    assert result["validation"]["rebuild"]
    expected = (6000 - (radius**2 * math.pi if cam or hole else 0)) * 20
    assert math.isclose(result["validation"]["volumeMm3"], expected, rel_tol=1e-7)
    assert result["validation"]["allSketchesFullyConstrained"]
    assert math.dist(result["validation"]["combinedBoxMm"], [0, 0, 0, 100, 60, 20]) < 1e-6
    c.tool("sw_document_save", document=doc, path=str(folder / (filename + ".SLDPRT")))
    return doc


def drafting(c, folder, owned, template):
    opts = {"template": str(template.resolve())} if template else {}
    part = plate(c, folder, owned, False, hole=True)
    drawing = c.tool("sw_document_new", kind="drawing", **opts)["document"]
    owned.append(drawing)

    def draw(action="read", **kw):
        return c.tool("sw_drawing", document=drawing, action=action, **kw)

    def ann(action="read", **kw):
        return c.tool("sw_drawing_annotation", document=drawing, action=action, **kw)

    def finish(name):
        nonlocal drawing
        file = folder / (name + ".SLDDRW")
        pdf = folder / (name + ".pdf")
        for target in (file, pdf):
            c.tool("sw_document_save", document=drawing, path=str(target))
        assert pdf.read_bytes().startswith(b"%PDF-")
        # PDF export may mark the native drawing dirty again on SW 2026.
        c.tool("sw_document_save", document=drawing, path="", overwrite=True)
        c.tool("sw_document_close", document=drawing, discardChanges=False)
        owned.remove(drawing)
        drawing = c.tool("sw_document_open", path=str(file), readOnly=False)["document"]["document"]
        owned.append(drawing)

    for view, x, y in [("*Front", 95, 198), ("*Top", 95, 90), ("*Right", 250, 198)]:
        state = draw("view", model=part, viewName=view, xMm=x, yMm=y)
    draw("move", parentView=state["views"][2]["view"], xMm=234, yMm=198)
    draw("layout", marginsMm=[212, 78, 212, 32], expect_error=True)
    state = draw("layout", gapMm=35, marginsMm=[32, 68, 160, 22])
    assert all(v["outlineMm"][0] >= 32-1e-7 for v in state["views"])
    front = state["views"][0]
    parent = front["view"]
    assert draw("dimensions")["dimensionCount"] >= 4
    dim = next(d for d in ann()["dimensions"] if round(d["valueSI"]*1000) == 100)
    tol = dict(display=dim["display"], model=part, toleranceType="bilateral", lowerMm=-0.1, upperMm=0.2)
    ann("tolerance", **tol, expect_error=True)
    ann("tolerance", **tol, confirm=True)
    c.tool("sw_document_activate", document=part)
    c.tool("sw_document_save", document=part, path="", overwrite=True)
    c.tool("sw_document_activate", document=drawing)
    note = dict(xMm=42, yMm=54, text="技术要求\n1. 去除毛刺，锐边倒钝。\n2. 未注尺寸单位为 mm。")
    ann("note", **note)
    ann("note", **note, expect_error=True)
    x, y = front["positionMm"]
    cx, cy = x - 15, y - 10
    draw("section", parentView=parent, xMm=330, yMm=205, label="A", sectionLineMm=[cx,y-44,cx,y+44])
    draw("detail", parentView=parent, xMm=330, yMm=102, label="B", centerMm=[cx,cy], radiusMm=13, scale=2)
    draw("layout", expect_error=True)
    finish("Views")
    views = draw()["views"]
    assert len(views) == 5 and all(v["parent"] == front["name"] for v in views[3:])
    assert [(v["type"], v["scale"]) for v in views[3:]] == [(2,1),(3,2)]
    notes = ann()
    assert len(notes["notes"]) == 1 and notes["notes"][0]["text"].splitlines() == note["text"].splitlines()
    dim = next(d for d in notes["dimensions"] if round(d["valueSI"]*1000) == 100)
    assert dim["toleranceType"] == 2 and math.isclose(dim["lowerSI"],-0.0001) and math.isclose(dim["upperSI"],0.0002)
    c.tool("sw_document_close", document=drawing, discardChanges=True)
    owned.remove(drawing)
    asm = c.tool("sw_document_new", kind="assembly")["document"]
    owned.append(asm)
    for z in (0,30):
        c.tool("sw_component_add", document=asm, path=str(folder/"Plate.SLDPRT"),
               translationMm=[0,0,z], fixedComponent=True)
    c.tool("sw_document_save", document=asm, path=str(folder/"Pair.SLDASM"))
    drawing = c.tool("sw_document_new", kind="drawing", **opts)["document"]
    owned.append(drawing)
    iso = draw("view", model=asm, viewName="*Isometric", xMm=100, yMm=155)["views"][0]
    ann("bom", view=iso["view"], xMm=198, yMm=225)
    ann("bom", view=iso["view"], xMm=198, yMm=225, expect_error=True)
    finish("Assembly")
    bom = ann()["tables"][0]
    assert bom["rows"] == 2 and "2" in bom["cells"][-1] and any("Plate" in cell for cell in bom["cells"][-1])
    return {"views":views,"tolerance":dim,"notes":notes["notes"],"bom":bom}


def drawing(c, folder, owned, template):
    part = plate(c, folder, owned, False)
    kwargs = {"template": str(template.resolve())} if template else {}
    doc = c.tool("sw_document_new", kind="drawing", **kwargs)["document"]
    owned.append(doc)
    for view, x, y in [("*Front", 105, 190), ("*Top", 105, 90), ("*Right", 245, 190)]:
        c.tool("sw_drawing", document=doc, action="view", model=part, viewName=view, xMm=x, yMm=y)
    dims = c.tool("sw_drawing", document=doc, action="dimensions")
    assert dims["dimensionCount"] == 3
    c.tool("sw_drawing", document=doc, action="mark")
    file = folder / "Plate.SLDDRW"
    pdf = folder / "Plate.pdf"
    for target in (file, pdf):
        c.tool("sw_document_save", document=doc, path=str(target))
    assert pdf.read_bytes().startswith(b"%PDF-")
    c.tool("sw_document_close", document=doc, discardChanges=True)
    owned.remove(doc)
    doc = c.tool("sw_document_open", path=str(file), readOnly=False)["document"]["document"]
    owned.append(doc)
    actual = c.tool("sw_drawing", document=doc)
    views = actual["views"]
    assert len(views) == 3 and all(v["scale"] == 1 for v in views)
    assert all(Path(v["source"]).resolve() == folder / "Plate.SLDPRT" for v in views)
    assert sorted(round(d["valueSI"] * 1000, 6) for v in views for d in v["dimensions"]) == [20, 60, 100]
    assert sorted(m["text"] for m in actual["marks"] if m["balloon"]) == ["1", "2", "3"]
    c.tool("sw_drawing", document=doc, action="mark", expect_error=True)
    events = c.tool("sw_events", limit=512)
    observed = {item["name"] for item in events["items"]}
    assert {"new", "opened", "RegenPostNotify", "saved", "NewSelectionNotify"} <= observed
    assert not c.tool("sw_events", after=events["latest"])["dropped"]
    return {"views": 3, "dimensions": 3, "balloons": 3, "events": sorted(observed)}


def cam(c, folder, owned):
    c.tool("sw_addins", action="restore_cam")
    doc = plate(c, folder, owned, True)
    machines = c.tool("sw_cam")
    assert machines["available"] and any(g["count"] for g in machines["machines"])

    def invoke(action, **kw):
        return c.tool("sw_cam", action=action, document=doc, **kw)

    try:
        invoke("features", expect_error=True)
        tools = invoke("tools")
        assert tools["tools"] and tools["stations"] >= 1
        library = invoke("library")
        assert any(x["name"] == tools["name"] for x in library["cribs"])
        assert next(x for x in library["categories"] if x["dbType"] == 3)["count"] >= 2
        assert invoke("library", dbType=3, offset=1, limit=1)["tools"][0]["flutes"] > 0
        invoke("library", dbType=-2, expect_error=True)
        mills = invoke("library", dbType=3, diameterMm=8, query="CRB")
        assert any(t["diameterMm"] == 8 and t["overallLengthMm"] > t["cuttingLengthMm"] > 0
                   for t in mills["tools"])
        original = invoke("stock")
        assert all(math.isclose(x, y, abs_tol=1e-6) for x, y in zip(original["sizeMm"], [100,60,20]))
        offsets = [1,2,3,4,5,6]
        invoke("set-stock", offsetsMm=offsets, expect_error=True)
        invoke("set-stock", offsetsMm=[0,-1,0,0,0,0], confirm=True, expect_error=True)
        stock = invoke("set-stock", offsetsMm=offsets, confirm=True)
        assert stock["offsetsMm"] == offsets and invoke("stock")["offsetsMm"] == offsets
        assert all(math.isclose(x, y, abs_tol=1e-6) for x, y in zip(stock["boundsMm"], [-4,-5,-6,101,62,23]))
        for step in ("features", "plan"):
            invoke(step, confirm=True)
        invoke("set-stock", offsetsMm=offsets, confirm=True, expect_error=True)
        assert not invoke("verify")["verified"]
        invoke("toolpath", confirm=True)
        state = invoke("read")
        assert sum(group["items"] for group in state["features"]) >= 1
        assert sum(group["items"] for group in state["operations"]) >= 1
        assert state["toolpathTime"] > 0
        paths = invoke("operations")
        assert paths["verified"] and paths["controller"] == tools["controller"]
        def select(row, category, diameter):
            tools = invoke("tools")
            free = next(k for k in range(1, tools["stations"] + 1)
                        if all(t["station"] != k for t in tools["tools"]))
            candidate = next(t for t in invoke("library", dbType=category, diameterMm=diameter)["tools"]
                             if t["type"] == row["tool"]["type"])
            query = dict(techDbId=candidate["techDbId"], station=free, toolId=candidate["id"])
            invoke("add-tool", dbType=category, **query, expect_error=True)
            loaded = invoke("add-tool", dbType=category, **query, confirm=True)
            assert loaded["added"]["station"] == free and loaded["added"]["diameterMm"] == diameter
            assert loaded["documentOnly"] and loaded["count"] == len(tools["tools"]) + 1
            invoke("add-tool", dbType=category, **query, confirm=True, expect_error=True)
            ref = {k: row[k] for k in ("setup", "operation", "operationName")}
            changed = invoke("set-tool", **ref, **query, confirm=True)
            assert changed["after"]["station"] == free and changed["segments"] > 0
            assert any(t["station"] == free for t in invoke("tools")["used"])
            return changed

        center = next(x for x in paths["ops"] if x["cutting"] and x["tool"]["type"] == 6)
        changed = select(center, 10, 20)
        target = next(x for x in paths["ops"] if x["cutting"] and math.isclose(x["tool"]["diameterMm"],12.0))
        cut = dict(setup=target["setup"], operation=target["operation"], spindleRpm=1987, feedZMmMin=110, feedXYMmMin=100)
        invoke("set-cut", **cut, operationName="wrong", confirm=True, expect_error=True)
        change = invoke("set-cut", **cut, operationName=target["operationName"], confirm=True)
        assert math.isclose(change["after"]["spindleRpm"],1987)
        assert math.isclose(change["after"]["feedZ"],110) and not change["after"]["zIsPercent"]
        assert invoke("verify")["verified"]
        tools = invoke("tools")
        assert tools["used"] and all(t["diameterMm"] > 0 for t in tools["used"])
        invoke("simulate", expect_error=True)
        simulation = invoke("simulate", outputDirectory=str(folder / "sim"), confirm=True)
        mesh = simulation["machined"]
        data = Path(mesh["path"]).read_bytes()
        assert simulation["difference"]["gouges"] == 0 and simulation["difference"]["undercuts"] > 0
        assert len(data) == mesh["bytes"] and hashlib.sha256(data).hexdigest() == mesh["sha256"]
        assert mesh["mesh"]["facets"] > 100 and mesh["mesh"]["closedOriented"]
        assert 75000 < mesh["volumeDeltaMm3"] < 87000
        marker = folder / "Plate.stl"
        with marker.open("xb") as f:
            f.write(b"keep")
        invoke("simulate", outputDirectory=str(folder / "existing"), confirm=True, expect_error=True)
        assert marker.read_bytes() == b"keep" and not (folder / "existing").exists()
        output = folder / "post"
        args = dict(outputDirectory=str(output), controller=tools["controller"])
        invoke("post", **args, expect_error=True)
        invoke("post", outputDirectory=str(output), controller="wrong", confirm=True, expect_error=True)
        assert not output.exists()
        post = invoke("post", **args, confirm=True)
        nc = Path(post["path"])
        assert nc.resolve().is_relative_to(output) and nc.suffix == ".nc"
        data = nc.read_bytes()
        assert b"S1987 " in data and b"F110." in data and b"M30" in data
        assert len(data) == post["bytes"] and hashlib.sha256(data).hexdigest() == post["sha256"]
        invoke("post", **args, confirm=True, expect_error=True)
        assert nc.read_bytes() == data
        assert post["difference"] == simulation["difference"]
        # Negative control on the disposable plate. No NC output for an oversized drill.
        swapped = select(target, 2, 15.5)
        overcut = invoke("simulate", confirm=True)
        assert overcut["difference"]["gouges"] > 0
        guarded = folder / "blocked"
        rejection = invoke("post", outputDirectory=str(guarded), controller=tools["controller"], confirm=True, expect_error=True)
        if (rejection.get("errorCode") != "CAM_GOUGE_BLOCKED" or
                rejection.get("gouges") != overcut["difference"]["gouges"] or
                rejection.get("undercuts") != overcut["difference"]["undercuts"]):
            raise AssertionError(f"CAM 未按过切规则拦截 {rejection!r}")
        assert not guarded.exists() and marker.read_bytes() == b"keep"
        restore = {k: target[k] for k in ("setup", "operation", "operationName")}
        saved = target["tool"]
        invoke("set-tool", **restore, station=int(saved["station"]), techDbId=saved["techDbId"], toolId=saved["id"], confirm=True)
        assert invoke("simulate", confirm=True)["difference"] == simulation["difference"]
        # Save only after confirmed tool restoration and a successful second comparison.
        state_before_save = c.tool("sw_session_status")
        if not state_before_save.get("processAlive") or any(state_before_save.get(k) for k in
                ("potentiallyBlocked", "isHung", "blockingDialogCount", "comOperationRunning")):
            raise RuntimeError(f"CAM 文档保存条件不满足 {state_before_save!r}")
        c.tool("sw_document_save", document=doc, path="", overwrite=True)
        return dict(state, stock=stock, tools=tools, change=change, post=post, library=library,
                    toolChange=changed, simulation=simulation, oversized=swapped, overcut=overcut, rejection=rejection)
    except BaseException as failure:
        (folder / "cam-error.txt").write_text(repr(failure), encoding="utf-8")
        raise


def unavailable(c, tool, doc, actions, **kwargs):
    denied = []
    for action in actions:
        response = c.tool(tool, action=action, document=doc, confirm=True, expect_error=True, **kwargs)
        assert response["errorCode"] == "FEATURE_NOT_IMPLEMENTED" and response["sideEffects"] is False, response
        assert response["tool"] == tool and response["action"] == action and "未实现" in response["error"]
        denied.append(action)
    return denied


def tolerance(c, folder, owned):
    source = Path(os.environ["PUBLIC"]) / "Documents/SOLIDWORKS/SOLIDWORKS 2026/samples/tutorial/tolanalyst/introduction"
    working = folder / "gear"
    shutil.copytree(source, working)
    path = working / "gear box.sldasm"
    doc = c.tool("sw_document_open", path=str(path), readOnly=False)["document"]["document"]
    owned.append(doc)

    def study(action="read", **params):
        return c.tool("sw_tolanalyst_study", document=doc, action=action, **params)

    assert study("load")["loaded"]
    before = study()
    assert before["studyEnumerationImplemented"] is False and before["components"] and before["loaded"]
    assert all(Path(item["path"]).is_relative_to(working) for item in before["components"])
    sequence = ["housing-1", "round cover plate-1", "worm gear shaft-1", "round cover plate-2"]
    constraints = [
        ["Plane1@round cover plate-1", "Plane4@housing-1"],
        ["Hole Pattern1@round cover plate-1", "Hole Pattern8@housing-1"],
        ["Boss1@worm gear shaft-1", "Simple Hole1@round cover plate-1"],
        ["Plane1@worm gear shaft-1", "Plane2@round cover plate-1"],
        ["Plane1@round cover plate-2", "Plane6@housing-1"],
        ["Hole Pattern1@round cover plate-2", "Hole Pattern10@housing-1"],
    ]
    params = dict(fromFeature="Boss2@worm gear shaft-1", toFeature="Simple Hole1@round cover plate-2",
                  axis="x", sequence=sequence, constraints=constraints)
    features = {f["feature"] for item in before["components"] for f in item["features"] if f["faces"] > 0}
    assert {params["fromFeature"], params["toFeature"]} <= features
    assert {name for pair in constraints for name in pair} <= features
    # The four-component example contains holes and secondary constraints. Its
    # nominal projection is useful, but it is outside the planar solve contract.
    study("solve",confirm=True,expect_error=True,**params)
    assert study()==before
    mapped = study("map",**params)
    assert mapped["engine"] == "dimxpert_assembly_projection"
    assert not mapped["nativeSolved"] and not mapped["nativeStudyCreated"]
    assert mapped["sequence"] == sequence and mapped["constraints"] == constraints
    assert len(mapped["features"])==14 and mapped["faces"]==26
    assert all(f["faces"] and all(face["reference"] and face["minMm"]<=face["maxMm"]+1e-7
        for face in f["faces"]) for f in mapped["features"])
    assert math.isclose(mapped["fromMm"],6.25,abs_tol=1e-6)
    assert math.isclose(mapped["toMm"],8.05,abs_tol=1e-6)
    assert math.isclose(mapped["signedDistanceMm"],1.80,abs_tol=1e-6)
    for invalid in (dict(sequence=sequence[::-1]),dict(sequence=sequence+[sequence[-1]]),
                    dict(constraints=constraints[:2]),dict(toFeature="missing@housing-1"),dict(axis="xy")):
        study("map",expect_error=True,**{**params,**invalid})
    left, housing, right = sequence[1], sequence[0], sequence[3]
    by_name = {item["name"]:item for item in before["components"]}
    for part, length in ((left,28),(right,28),(housing,50)):
        assert any(d["axis"]=="z" and math.isclose(d["nominalMm"],length) and
                   d["origin"].endswith("@"+part) and d["target"].endswith("@"+part)
                   for d in by_name[part]["planeDimensions"])
    contact = [["Plane4@"+housing,"Plane1@"+left],["Plane1@"+right,"Plane6@"+housing]]
    planar = dict(sequence=[left,housing,right],constraints=contact,fromFeature="Plane2@"+left,
                  toFeature="Plane2@"+right,axis="z")
    for invalid in (dict(confirm=False), dict(axis="x"), dict(fromFeature="Plane1@"+left),
                    dict(constraints=[["Plane6@"+housing, "Plane1@"+left],contact[1]]),
                    dict(fromFeature="Simple Hole1@"+left)):
        study("solve",expect_error=True,**{**planar,"confirm":True,**invalid})

    def solve(chain, expected, direction):
        data = study("solve",confirm=True,**chain)
        assert data["nativeSolved"] and data["engine"] == "tolanalyst_minmax"
        assert data["assembly"] == "toleranceanalysisminmax" and data["engineVersion"]
        assert not data["nativeStudyCreated"] and not data["includesGeometricTolerances"] and not data["includesFloat"]
        assert data["sequence"] == chain["sequence"] and data["direction"] == direction
        lengths = data["dimensions"]
        assert [d["component"] for d in lengths] == chain["sequence"]
        assert all(d["annotation"] and math.isclose(d["lowerMm"],d["nominalMm"]-.5) and
                   math.isclose(d["upperMm"],d["nominalMm"]+.5) for d in lengths)
        n = len(lengths)
        result = data["result"]
        assert result["status"] == "Successful"
        for key,value in (("nominalMm",expected), ("minimumMm",expected-.5*n), ("maximumMm",expected+.5*n),
                          ("rssMinimumMm",expected-.5*math.sqrt(n)), ("rssMaximumMm",expected+.5*math.sqrt(n))):
            assert math.isclose(result[key],value,rel_tol=0,abs_tol=1e-7), (result,value)
        for key in ("contributorsMinimum","contributorsMaximum"):
            assert sorted(x["component"] for x in result[key])==sorted(chain["sequence"])
            assert all(math.isclose(x["percent"],100/n) for x in result[key])
        return data

    solves = [solve(planar,106,1),
              solve(dict(planar,sequence=[housing,left,right],constraints=[contact[0][::-1],contact[1]]),106,1),
              solve(dict(sequence=planar["sequence"][::-1],constraints=[c[::-1] for c in contact[::-1]],
                         fromFeature=planar["toFeature"],toFeature=planar["fromFeature"],axis="z"),106,-1),
              solve(dict(sequence=[housing,right],constraints=[contact[1]],fromFeature="Plane4@"+housing,
                         toFeature=planar["toFeature"],axis="z"),78,1)]
    assert study()==before
    return dict(components=before["components"],featureCount=len(features),mapped=mapped,solves=solves,notImplemented=[])


def routing(c, folder, owned):
    source = Path(os.environ["PUBLIC"]) / "Documents/SOLIDWORKS/SOLIDWORKS 2026/samples/tutorial/api"
    work = folder / "routes"
    work.mkdir()
    for name in ("startroute.sldasm", "slip on weld flange.sldprt", "addtoroute.sldasm",
                 "straight cross inch.sldprt", "reducing outlet cross inch.sldprt",
                 "AutoRouteThroughSketchEntities.sldasm", "Harness_1-AutoRouteThroughSketchEntities.sldasm",
                 "RoutingAssem1.SLDASM", "db9 male.sldprt", "db15-e.sldprt", "plug-5pindin.sldprt"):
        shutil.copy2(source / name, work / name)

    def open_file(name):
        d = c.tool("sw_document_open", path=str(work / name), readOnly=False)["document"]["document"]
        owned.append(d)
        return d

    def close_doc():
        c.tool("sw_document_close", document=doc, discardChanges=True)
        owned.remove(doc)

    def run(action="read", **params):
        return c.tool("sw_routing", document=doc, action=action, **params)

    doc = open_file("startroute.sldasm")
    assert run("load")["loaded"]
    flange = run()["connections"][0]["name"]
    run("start", connections=[flange], expect_error=True)
    started = run("start", connections=[flange], stepsMm=[[240, 0, 0]], confirm=True, saveNewRoute=True)
    pipe = started["after"]
    assert started["savedNewRoute"] and not pipe["electrical"] and pipe["partCount"] == 3
    pcf = run("export-pcf", route=pipe["name"], outputDirectory=str(folder / "new-pipe"))
    assert pcf["pipes"] == 2 and pcf["elbows"] == 1
    assert hashlib.sha256(Path(pcf["path"]).read_bytes()).hexdigest() == pcf["sha256"]
    run("export-pcf", route=pipe["name"], outputDirectory=str(folder / "new-pipe"), expect_error=True)
    c.tool("sw_document_save", document=doc, path="", overwrite=True)
    close_doc()
    doc = open_file("startroute.sldasm")
    assert run()["routes"][0]["partCount"] == 3
    close_doc()

    doc = open_file("addtoroute.sldasm")
    assembly = run()
    route = assembly["routes"][0]["name"]
    ports = [p["name"] for p in assembly["connections"] if p["component"].endswith("/straight cross inch-1")
             and p["name"].split("@")[0] in {"CPoint1", "CPoint3"}]
    assert len(ports) == 2
    add = run("add", route=route, connections=ports, confirm=True)
    assert len(add["after"]["segmentIds"]) == 3
    cross = run("add", route=route, component="reducing outlet cross inch-1", confirm=True)
    assert len(cross["after"]["segmentIds"]) == 7
    branch = run("export-pcf", route=route, outputDirectory=str(folder / "branch"))
    assert branch["pipes"] >= 7
    close_doc()

    doc = open_file("AutoRouteThroughSketchEntities.sldasm")
    harness = run()["routes"][0]
    assert harness["electrical"] and len(harness["segmentIds"]) == 2
    joined = run("connect", route=harness["name"], pointIds=[2, 6], confirm=True)["after"]
    assert len(joined["segmentIds"]) == 1 and math.isclose(joined["lengthMm"], 185.538352, abs_tol=.01)
    close_doc()

    doc = open_file("RoutingAssem1.SLDASM")
    wires = run()["routes"][0]
    assert wires["cableCount"] == 1 and len(wires["wires"]) == 3
    wire = dict(route=wires["name"], wire="W11", confirm=True)
    bad = run("set-wire", **wire, segmentIds=[3, 1], expect_error=True)
    assert "已还原" in bad["error"], bad
    assert run()["routes"][0]["wires"][0]["segmentIds"] == [3, 2]
    run("set-wire", **wire, segmentIds=[3, 2])
    wired = run("route-wires", route=wires["name"], confirm=True)["after"]["wires"]
    assert all(not w["errors"] and w["cuttingLengthMm"] > 0 for w in wired)
    close_doc()

    part = open_file("db9 male.sldprt")
    doc = c.tool("sw_document_new", kind="assembly")["document"]
    owned.append(doc)
    for pos in ([0, 0, 0], [128, 45, 12]):
        c.tool("sw_component_add", document=doc, path=str(work / "db9 male.sldprt"),
               translationMm=pos, fixedComponent=True)
    c.tool("sw_document_save", document=doc, path=str(work / "CableTest.SLDASM"))
    connections = sorted(p["name"] for p in run()["connections"])
    assert len(connections) == 2
    new = run("start", connections=connections, confirm=True, saveNewRoute=True)
    assert new["savedNewRoute"] and new["after"]["electrical"]
    c.tool("sw_document_save", document=doc, path="", overwrite=True)
    close_doc()
    doc = open_file("CableTest.SLDASM")
    cable = run()["routes"][0]
    assert len(cable["segmentIds"]) == 1 and len(cable["geometry"]) == 7
    assert math.isclose(cable["lengthMm"], 198.56194, abs_tol=.01)
    return dict(pipe=pipe, pcf=pcf, branch=branch, joined=joined, cable=cable, wires=wired)


def toolbox(c, folder, owned):
    def tb(action="search", **kwargs):
        return c.tool("sw_toolbox", action=action, **kwargs)

    summary = tb(limit=1)
    assert summary["total"] > 300 and len(summary["standards"]) >= 5

    def size(standard, query, value="M8", length=None, **extra):
        family = tb(standard=standard, query=query)
        item = next(row for row in family["items"] if query in row["title"])
        details = tb("options", item=item["id"], size=value)
        assert value in details["sizes"]
        variant = "-detail" if extra.get("display") == "Detailed" else ""
        filename = folder / f"{standard}-{query}{variant}.SLDPRT"
        spec = dict(item=item["id"], size=value, **extra)
        if length:
            spec.update(lengthMm=length)
        if query == "70.1-2000":
            tb("resolve", item=item["id"], size=value, lengthMm=25.1234, expect_error=True)
            tb("configure", path=str(filename), **spec, expect_error=True)
            assert not filename.exists()
        plan = tb("resolve", **spec)
        digest = hashlib.sha256(Path(plan["source"]).read_bytes()).hexdigest()
        result = tb("configure", path=str(filename), confirm=True, **spec)
        owned.append(result["document"])
        assert result["toolboxPartType"] == 2 and plan["dimensions"]
        assert hashlib.sha256(Path(plan["source"]).read_bytes()).hexdigest() == digest
        for requested, actual in zip(plan["dimensions"], result["actual"], strict=True):
            assert requested["name"] == actual["name"]
            assert math.isclose(requested["value"], actual["value"], abs_tol=.00001)
        return result

    bolt = size("GB", "70.1-2000", length=25)
    nut = size("GB", "6170-2000")
    washer = size("GB", "97.1-1985", "8")
    iso = size("ISO", "4762", length=25)
    for result in (bolt, iso):
        assert math.isclose(result["boxMm"][3] - result["boxMm"][0], 33., abs_tol=.0001)
    assert math.isclose(washer["boxMm"][5] - washer["boxMm"][2], 1.6, abs_tol=.0001)
    assert math.isclose(nut["boxMm"][5] - nut["boxMm"][2], 6.8, abs_tol=.0001)
    hexbolt = size("GB", "5783-2000", length=25, display="Cosmetic", choices=["Production Grade=A"])
    din = size("DIN", "DIN 912", length=25, display="Cosmetic")
    bar = size("GB", "702-86", "8", length=65.5, choices=["Type=Round Steel"])
    bearing = size("GB", "276-1994", "608")
    simple = size("ISO", "Radial Ball Bearing", "108")
    detailed = size("ISO", "Radial Ball Bearing", "108", display="Detailed", choices=["Cage=Add cage"])
    assert hexbolt["plan"]["selected"]["Production Grade"] == "A"
    assert hexbolt["plan"]["display"] == din["plan"]["display"] == "Cosmetic"
    assert bearing["plan"]["selected"]["Train"] == "10"
    assert simple["plan"]["selected"]["Cage"] == "No cage" and detailed["plan"]["selected"]["Number of Balls"] == "8"
    assert simple["totalBodyVolumeMm3"] > 0 and abs(simple["totalBodyVolumeMm3"]-detailed["totalBodyVolumeMm3"]) > 1
    for result, sizes in ((bar,[8,8,65.5]), (bearing,[7,22,22]), (simple,[7,22,22]), (detailed,[7,22,22])):
        box = result["boxMm"]
        assert math.dist(sorted(b-a for a,b in zip(box,box[3:])), sizes) < .0001
    # Use identifiers from the supplied ANSI table to distinguish nominal sizes with multiple pitches.
    inch = tb("options", item="AI_TYPE_BS:12", size="#10-24")
    assert "#10-32" in inch["sizes"] and 12.7 in inch["lengthOptionsMm"]
    tb("resolve", item="AI_TYPE_BS:12", size="#10", lengthMm=12.7, expect_error=True)
    screw = tb("resolve", item="AI_TYPE_BS:12", size="#10-24", lengthMm=12.7)
    assert any(d["name"] == "Length@BodySke" and math.isclose(d["value"],12.7) for d in screw["dimensions"])
    fraction = tb("options", item="PMI_TYPE_NUTS_AND_FASTENERS:20", size="#4-40")
    assert math.isclose(min(fraction["lengthOptionsMm"]),3/16*25.4)
    tb("resolve", item="GB_TYPE_BEARINGS:1", size="608", choices=["Train=02"], expect_error=True)
    tb("resolve", item="ISO_TYPE_BEARINGS:16", size="108", choices=["Cage=Add cage"], expect_error=True)

    def flush(mode, source, ring, expected):
        assembly = c.tool("sw_document_new", kind="assembly")["document"]
        owned.append(assembly)
        shaft = mode == "inner"
        component = c.tool("sw_component_add", document=assembly, path=str(source),
                           translationMm=[24, 7, 55], fixedComponent=True)["component"]["ref"]
        host = dict(document=assembly, component=component)
        candidates = tb("holes", **host)["shafts" if shaft else "holes"]
        seat = next(s for s in candidates if math.isclose(s["diameterMm"], expected, abs_tol=1e-5))
        key = "shaft" if shaft else "hole"
        ref = {key:seat[key], "seat":seat["seat"], "part":ring["document"]}
        tb("mount", **host, **ref, mountMode=mode, expect_error=True)
        result = tb("mount", **host, **ref, mountMode=mode, confirm=True)
        assert result["constrainedStatus"] == 3 and math.dist(result["centerMm"], seat["centerMm"]) < 1e-5
        assert math.isclose(result["diameterMm"], expected, abs_tol=1e-5)
        file = folder / (mode + ".SLDASM")
        c.tool("sw_document_save", document=assembly, path=str(file))
        c.tool("sw_document_close", document=assembly, discardChanges=False)
        owned.remove(assembly)
        assembly = c.tool("sw_document_open", path=str(file), readOnly=False)["document"]["document"]
        owned.append(assembly)
        collisions = c.tool("sw_interference", document=assembly)
        assert collisions["complete"] and not collisions["count"], collisions
        components = c.tool("sw_components", document=assembly)
        assert len(components) == 2 and all(x["fixedComponent"] or x["constrainedStatus"] == 3 for x in components)
        return dict(result=result, check=collisions)

    plate(c, folder, owned, False, True, radius=11, filename="Housing")
    outer = flush("outer", folder / "Housing.SLDPRT", bearing, 22)
    inner = flush("inner", folder / "GB-702-86.SLDPRT", detailed, 8)
    host = plate(c, folder, owned, False, True)
    asm = c.tool("sw_document_new", kind="assembly")["document"]
    owned.append(asm)
    component = c.tool("sw_component_add", document=asm, path=str(folder / "Plate.SLDPRT"),
                       translationMm=[25, -40, 8], rotation=[0, 1, 0, 0, 0, 1, 1, 0, 0], fixedComponent=True)
    opts = dict(document=asm, component=component["component"]["ref"])
    holes = tb("holes", **opts)["holes"]
    assert len(holes) == 2, holes
    face = next(h for h in holes if h["normal"][0] > .99)
    assert math.dist(face["centerMm"], [45, -5, 28]) < .001
    mount = tb("mount", **opts, part=bolt["document"], hole=face["hole"], seat=face["seat"], confirm=True)
    assert mount["constrainedStatus"] == 3 and math.isclose(mount["diameterMm"], 8., abs_tol=.001), mount
    assert math.dist(mount["centerMm"], face["centerMm"]) < .001
    file = folder / "Mounted.SLDASM"
    c.tool("sw_document_save", document=asm, path=str(file))
    c.tool("sw_document_close", document=asm, discardChanges=False)
    owned.remove(asm)
    asm = c.tool("sw_document_open", path=str(file), readOnly=False)["document"]["document"]
    owned.append(asm)
    check = c.tool("sw_interference", document=asm)
    members = c.tool("sw_components", document=asm)
    assert check["complete"] and not check["count"] and len(members) == 2, check
    assert any(m["constrainedStatus"] == 3 and not m["fixedComponent"] for m in members)
    return dict(total=summary["total"], standards=summary["standards"], mounted=mount, interference=check,
                bearingOuter=outer, bearingInner=inner,
                parts=[dict(config=v["configuration"], boxMm=v["boxMm"]) for v in (bolt, nut, washer, iso, hexbolt, din, bar, bearing, simple, detailed)])


def same_reconstruction_source(before, after):
    """Keep IDs, topology and feature history exact. Repeated mass-property
    integrals can differ in their final binary digits after reactivation."""
    if before.keys()!=after.keys() or any(before[k]!=after[k] for k in before if k!="solids"):
        return False
    def same_value(x,y):
        return math.isfinite(x) and math.isfinite(y) and abs(x-y)<=max(1e-10,16*max(math.ulp(x),math.ulp(y)))
    if len(before["solids"])!=len(after["solids"]):
        return False
    for a,b in zip(before["solids"],after["solids"]):
        if a.keys()!=b.keys():
            return False
        for key in a:
            if key in ("centerMm","boxMm"):
                if len(a[key])!=len(b[key]) or not all(same_value(x,y) for x,y in zip(a[key],b[key])):
                    return False
            elif key in ("volumeMm3","areaMm2"):
                if not same_value(a[key],b[key]):
                    return False
            elif a[key]!=b[key]:
                return False
    return True


def turning_reconstruction(c, folder, owned):
    """Check two closed meridians and reject a partial revolution."""
    shaft = [(-6,0),(-6,14),(5,14),(5,10),(18,10),(31,6),(31,0)]
    sleeve = [(-10,3),(-10,15),(25,15),(25,8),(20,8),(20,6),(17,3)]
    turned = []
    for axis, profile, offset, angle, nominal in (
        ("y",shaft,0,360,math.pi*(196*11+100*13+13*(100+60+36)/3)),
        ("x",sleeve,4,360,math.pi*(35*225-5*64-3*(36+18+9)/3-27*9)),
        ("y",shaft,0,215,None)):
        stock = c.tool("sw_document_new",kind="part")["document"]
        owned.append(stock)
        support = {}
        if offset:
            front = next(f["handle"] for f in c.tool("sw_features",document=stock) if f["type"]=="RefPlane")
            support["support"] = c.tool("sw_reference_plane",document=stock,reference=front,offsetMm=offset)["feature"]["ref"]
        c.tool("sw_sketch_begin",document=stock,**support)
        def point(z,r):
            return [7+r,z] if axis=="y" else [z,9+r]
        shapes = [dict(kind="line",start=point(*p),end=point(*q)) for p,q in zip(profile,profile[1:]+profile[:1])]
        shapes.append(dict(kind="centerline",start=point(-15,0),end=point(40,0)))
        drawn = c.tool("sw_sketch_entities",document=stock,entities=shapes,inferRelations=False)
        sketch = c.tool("sw_sketch_end",document=stock)["feature"]["ref"]
        c.tool("sw_revolve",document=stock,sketch=sketch,axis=drawn["entities"][-1]["objects"]["ref"],angleDeg=angle)
        args = dict(document=stock)
        if offset:
            export = folder/"Sleeve.x_b"
            c.tool("sw_document_save",document=stock,path=str(export))
            digest = hashlib.sha256(export.read_bytes()).hexdigest()
            args = dict(path=str(export))
        original = c.tool("sw_featureworks",document=stock)
        initial = {d["document"] for d in c.tool("sw_documents")}
        if nominal is None:
            c.tool("sw_featureworks",action="reconstruct",confirm=True,expect_error=True,**args)
        else:
            assert math.isclose(original["solids"][0]["volumeMm3"],nominal,abs_tol=1e-5)
            rebuilt = c.tool("sw_featureworks",action="reconstruct",confirm=True,**args)
            part = rebuilt["document"]
            owned.append(part)
            assert part not in initial and rebuilt["verified"] and not rebuilt["saved"]
            assert rebuilt["engine"]=="brep_revolution" and rebuilt["nativeFeatureWorks"] is False
            assert rebuilt["axis"]==axis and not rebuilt["layers"] and rebuilt["boxDeltaMm"] < 1e-5
            assert len(rebuilt["features"])==1 and rebuilt["features"][0]["type"]=="Revolution"
            turning = rebuilt["revolution"]
            assert turning["hasCone"] and turning["throughBore"]==bool(offset)
            assert math.dist(turning["axisPointMm"],[7,0,0] if axis=="y" else [0,9,offset])<1e-6
            assert len(turning["profileMm"])==len(profile)
            assert all(math.dist(p,q)<1e-6 for p,q in zip(turning["profileMm"],profile))
            assert all(math.isclose(v,nominal,abs_tol=1e-5) for v in
                       (turning["volumeMm3"],rebuilt["overlapMm3"],rebuilt["after"]["volumeMm3"]))
            if offset:
                assert hashlib.sha256(export.read_bytes()).hexdigest()==digest
                saved = folder/"RebuiltSleeve.SLDPRT"
                c.tool("sw_document_save",document=part,path=str(saved))
                c.tool("sw_document_close",document=part,discardChanges=False)
                owned.remove(part)
                part = c.tool("sw_document_open",path=str(saved),readOnly=False)["document"]["document"]
                owned.append(part)
                reopened = c.tool("sw_featureworks",document=part)
                assert not reopened["imported"] and reopened["features"]==rebuilt["features"]
                assert math.isclose(reopened["solids"][0]["volumeMm3"],nominal,abs_tol=1e-5)
            turned.append(rebuilt)
            c.tool("sw_document_close",document=part,discardChanges=True)
            owned.remove(part)
            c.tool("sw_document_activate",document=stock)
        assert {d["document"] for d in c.tool("sw_documents")}==initial
        assert same_reconstruction_source(original,c.tool("sw_featureworks",document=stock))
        c.tool("sw_document_close",document=stock,discardChanges=True)
        owned.remove(stock)
    return turned


def compound_bores(c, folder, owned):
    """A countersunk through hole at both ends and a blind counterbore."""
    stock = plate(c,folder,owned,False,hole=True,radius=3,filename="Compound")
    edges = c.tool("sw_geometry",document=stock,kind="edges")["items"]
    rims = [e["handle"] for e in edges if not e.get("startMm") and not e.get("endMm")]
    assert len(rims)==2
    c.tool("sw_chamfer",document=stock,edges=rims,widthMm=2,angleDeg=45)
    plane = next(f["handle"] for f in c.tool("sw_features",document=stock) if f["type"]=="RefPlane")
    top = c.tool("sw_reference_plane",document=stock,reference=plane,offsetMm=20)["feature"]["ref"]
    for radius, depth in ((3,8),(6,3)):
        c.tool("sw_sketch_begin",document=stock,support=top)
        c.tool("sw_sketch_entities",document=stock,entities=[
            dict(kind="circle",center=[15,35],radiusMm=radius)],inferRelations=False)
        sketch = c.tool("sw_sketch_end",document=stock)["feature"]["ref"]
        c.tool("sw_extrude",document=stock,sketch=sketch,depthMm=depth,cut=True)
    original = c.tool("sw_featureworks",document=stock)
    through = math.pi*(9*16+4*(25+15+9)/3)
    blind = math.pi*(3*36+5*9)
    volume = 120000-through-blind
    assert math.isclose(original["solids"][0]["volumeMm3"],volume,abs_tol=1e-5)
    rebuilt = c.tool("sw_featureworks",action="reconstruct",document=stock,confirm=True)
    part = rebuilt["document"]
    owned.append(part)
    assert rebuilt["verified"] and not rebuilt["nativeFeatureWorks"] and not rebuilt["saved"]
    assert rebuilt["engine"]=="brep_extrusion" and rebuilt["axis"]=="z" and rebuilt["throughProfiles"]==1
    assert len(rebuilt["features"])==3 and sum(f["type"]=="RevCut" for f in rebuilt["features"])==2
    assert math.isclose(rebuilt["overlapMm3"],volume,abs_tol=1e-5)
    cuts = sorted(rebuilt["revolvedCuts"],key=lambda cut: cut["axisPointMm"])
    assert len(cuts)==2
    for cut,center,has_cone,loss in zip(cuts,([15,35,0],[35,20,0]),(False,True),(blind,through)):
        assert math.dist(cut["axisPointMm"],center)<1e-6
        assert cut["hasCone"]==cut["throughBore"]==has_cone
        assert math.isclose(cut["volumeMm3"],loss,abs_tol=1e-5)
    c.tool("sw_document_close",document=part,discardChanges=True)
    owned.remove(part)
    c.tool("sw_document_activate",document=stock)
    assert same_reconstruction_source(original,c.tool("sw_featureworks",document=stock))
    c.tool("sw_document_close",document=stock,discardChanges=True)
    owned.remove(stock)
    return rebuilt


def featureworks(c, folder, owned):
    doc = plate(c, folder, owned, False, hole=True)
    before = c.tool("sw_featureworks", action="read", document=doc)
    expected = (6000 - 36 * math.pi) * 20
    assert not before["imported"] and len(before["solids"]) == 1
    assert before["solids"][0]["faces"] == 7 and before["features"]
    assert math.isclose(before["solids"][0]["volumeMm3"], expected, rel_tol=2e-7)
    denied = unavailable(c, "sw_featureworks", doc, ["recognize"])
    source = Path(os.environ["PUBLIC"]) / "Documents/SOLIDWORKS/SOLIDWORKS 2026/samples/tutorial/featureworks/housing.x_b"
    local = folder / source.name
    shutil.copyfile(source, local)
    path_call = c.tool("sw_featureworks", action="recognize", path=str(local), confirm=True, expect_error=True)
    assert path_call["errorCode"] == "FEATURE_NOT_IMPLEMENTED" and path_call["sideEffects"] is False
    assert same_reconstruction_source(before,c.tool("sw_featureworks",document=doc))
    assert source.read_bytes()==local.read_bytes()
    assert [d["document"] for d in c.tool("sw_documents")] == [doc]
    c.tool("sw_featureworks",action="reconstruct",document=doc,expect_error=True)
    c.tool("sw_featureworks",action="reconstruct",document=doc,path=str(local),confirm=True,expect_error=True)
    c.tool("sw_featureworks",action="reconstruct",path=str(local),confirm=True,expect_error=True)
    assert [d["document"] for d in c.tool("sw_documents")] == [doc]
    exported = folder/"ImportedStock.x_b"
    c.tool("sw_document_save",document=doc,path=str(exported))
    digest = hashlib.sha256(exported.read_bytes()).hexdigest()
    reconstructions = []
    for args in (dict(document=doc),dict(path=str(exported))):
        rebuilt = c.tool("sw_featureworks",action="reconstruct",confirm=True,**args)
        part = rebuilt["document"]
        owned.append(part)
        assert part != doc and rebuilt["verified"] and not rebuilt["saved"]
        assert rebuilt["engine"] == "brep_extrusion" and rebuilt["nativeFeatureWorks"] is False
        assert rebuilt["axis"] == "z" and math.isclose(rebuilt["depthMm"],20,abs_tol=1e-6)
        assert rebuilt["throughProfiles"] == 1 and len(rebuilt["features"]) == 2
        assert math.isclose(rebuilt["overlapMm3"],expected,rel_tol=1e-7)
        assert abs(rebuilt["differenceMm3"]) < 1e-4 and rebuilt["boxDeltaMm"] < 1e-5
        check = c.tool("sw_featureworks",document=part)
        assert not check["imported"] and check["solids"][0]["faces"] == 7
        assert all(f["code"] == 0 for f in check["features"])
        assert math.isclose(check["solids"][0]["volumeMm3"],expected,rel_tol=1e-7)
        if "path" in args:
            saved = folder/"Rebuilt.SLDPRT"
            c.tool("sw_document_save",document=part,path=str(saved))
            c.tool("sw_document_close",document=part,discardChanges=False)
            owned.remove(part)
            part = c.tool("sw_document_open",path=str(saved),readOnly=False)["document"]["document"]
            owned.append(part)
            reopened = c.tool("sw_featureworks",document=part)
            assert len(reopened["features"]) == 2 and not reopened["imported"]
            assert math.isclose(reopened["solids"][0]["volumeMm3"],expected,rel_tol=1e-7)
        c.tool("sw_document_close",document=part,discardChanges=True)
        owned.remove(part)
        c.tool("sw_document_activate",document=doc)
        reconstructions.append(rebuilt)
    assert same_reconstruction_source(before,c.tool("sw_featureworks",document=doc))
    assert source.read_bytes()==local.read_bytes()
    assert hashlib.sha256(exported.read_bytes()).hexdigest() == digest
    assert [d["document"] for d in c.tool("sw_documents")] == [doc]
    # The first non-front plane has the opposite normal to +Y. Offset
    # and reverse extrusion both matter when matching the original coordinates.
    for plane, axis, shapes, area in (
        (1,"y",[dict(kind="circle",center=[2,4],radiusMm=12),
                dict(kind="circle",center=[2,4],radiusMm=5)],math.pi*(144-25)),
        (2,"x",[dict(kind="line",start=[0,-5],end=[20,-5]),
                dict(kind="arc",center=[20,0],start=[20,-5],end=[20,5]),
                dict(kind="line",start=[20,5],end=[0,5]),
                dict(kind="arc",center=[0,0],start=[0,5],end=[0,-5])],200+25*math.pi)):
        stock = c.tool("sw_document_new",kind="part")["document"]
        owned.append(stock)
        planes = [f["handle"] for f in c.tool("sw_features",document=stock) if f["type"] == "RefPlane"]
        support = c.tool("sw_reference_plane",document=stock,reference=planes[plane],
                         offsetMm=13,reverse=plane==1)["feature"]["ref"]
        c.tool("sw_sketch_begin",document=stock,support=support)
        c.tool("sw_sketch_entities",document=stock,entities=shapes,inferRelations=False)
        sketch = c.tool("sw_sketch_end",document=stock)["feature"]["ref"]
        original = c.tool("sw_extrude",document=stock,sketch=sketch,depthMm=7,reverse=plane==1)
        assert math.isclose(original["validation"]["volumeMm3"],7*area,rel_tol=1e-7)
        rebuilt = c.tool("sw_featureworks",action="reconstruct",document=stock,confirm=True)
        part = rebuilt["document"]
        owned.append(part)
        assert rebuilt["axis"] == axis and rebuilt["verified"] and rebuilt["boxDeltaMm"] < 1e-5
        assert math.isclose(rebuilt["overlapMm3"],7*area,rel_tol=1e-7)
        assert rebuilt["throughProfiles"] == len(rebuilt["features"])-1 == (1 if plane==1 else 0)
        reconstructions.append(rebuilt)
        for temp in (part,stock):
            c.tool("sw_document_close",document=temp,discardChanges=True)
            owned.remove(temp)
    c.tool("sw_document_activate",document=doc)
    assert [d["document"] for d in c.tool("sw_documents")] == [doc]
    layered = []
    for test in ("blind","stair","corners"):
        stock = plate(c,folder,owned,False,filename=test)
        def extrude_at(z, entity, depth, cut=False):
            plane = next(f["handle"] for f in c.tool("sw_features",document=stock) if f["type"]=="RefPlane")
            support = c.tool("sw_reference_plane",document=stock,reference=plane,offsetMm=z)["feature"]["ref"]
            c.tool("sw_sketch_begin",document=stock,support=support)
            c.tool("sw_sketch_entities",document=stock,entities=[entity],inferRelations=False)
            sketch = c.tool("sw_sketch_end",document=stock)["feature"]["ref"]
            return c.tool("sw_extrude",document=stock,sketch=sketch,depthMm=depth,cut=cut)["validation"]["volumeMm3"]
        if test == "blind":
            volume = extrude_at(20,dict(kind="circle",center=[27,24],radiusMm=4),7,True)
            assert math.isclose(volume,120000-112*math.pi,abs_tol=1e-4),volume
        elif test == "stair":
            extrude_at(20,dict(kind="rectangle",start=[12,8],end=[88,52]),6)
            volume = extrude_at(26,dict(kind="circle",center=[50,30],radiusMm=12),9)
            assert math.isclose(volume,120000+76*44*6+144*math.pi*9,abs_tol=1e-4)
        else:
            for operation,x,y,kw in (("sw_fillet",0,0,dict(radiusMm=2)),("sw_chamfer",100,60,dict(widthMm=3,angleDeg=45))):
                edges = c.tool("sw_geometry",document=stock,kind="edges")["items"]
                edge = next(e for e in edges if all(e.get(k) and math.dist(e[k][:2],[x,y])<1e-6 for k in ("startMm","endMm")))
                volume = c.tool(operation,document=stock,edges=[edge["handle"]],**kw)["validation"]["volumeMm3"]
        before_stock = c.tool("sw_featureworks",document=stock)
        rebuilt = c.tool("sw_featureworks",action="reconstruct",document=stock,confirm=True)
        part = rebuilt["document"]
        owned.append(part)
        assert rebuilt["verified"] and math.isclose(rebuilt["overlapMm3"],volume,abs_tol=1e-4)
        assert rebuilt["nativeFeatureWorks"] is False and rebuilt["throughProfiles"] == 0
        assert len(rebuilt["features"]) == (2 if test == "blind" else 3),rebuilt
        if test == "blind":
            assert math.isclose(rebuilt["layers"][0]["blindDepthMm"],7,abs_tol=1e-6)
        elif test == "stair":
            assert len(rebuilt["layers"])==3
        else:
            assert {v["kind"] for v in rebuilt["finishes"]}=={"fillet","chamfer"}
            assert {v["type"] for v in rebuilt["features"]}>={"Fillet","Chamfer"}
        layered.append(rebuilt)
        c.tool("sw_document_close",document=part,discardChanges=True)
        owned.remove(part)
        c.tool("sw_document_activate",document=stock)
        assert same_reconstruction_source(before_stock,c.tool("sw_featureworks",document=stock))
        c.tool("sw_document_close",document=stock,discardChanges=True)
        owned.remove(stock)
    c.tool("sw_document_activate",document=doc)
    assert [d["document"] for d in c.tool("sw_documents")] == [doc]
    turned = turning_reconstruction(c,folder,owned)
    compound = compound_bores(c,folder,owned)
    c.tool("sw_document_activate",document=doc)
    assert [d["document"] for d in c.tool("sw_documents")] == [doc]
    return dict(read=before,notImplemented=denied,reconstructions=reconstructions,layered=layered,turned=turned,compound=compound)


def scan_ball(path, n=48, m=24):
    vertices, faces = [(12., 18., 40.)], []
    for i in range(1, m):
        theta = math.pi*i/m
        for j in range(n):
            phi = 2*math.pi*j/n
            vertices.append((12+10*math.sin(theta)*math.cos(phi), 18+10*math.sin(theta)*math.sin(phi), 30+10*math.cos(theta)))
    bottom = len(vertices)
    vertices.append((12., 18., 20.))
    for j in range(n):
        k = (j+1)%n
        faces.append((0, 1+j, 1+k))
        for i in range(m-2):
            p = 1+i*n
            faces.extend(((p+j,p+n+j,p+k), (p+k,p+n+j,p+n+k)))
        faces.append((bottom, bottom-n+k, bottom-n+j))
    header = ["ply", "format binary_little_endian 1.0", "comment length unit = millimeters",
              f"element vertex {len(vertices)}", "property float x", "property float y", "property float z",
              f"element face {len(faces)}", "property list uchar int vertex_indices", "end_header", ""]
    path.write_bytes(("\r\n".join(header)).encode("ascii") +
                     b"".join(struct.pack("<3f", *v) for v in vertices) +
                     b"".join(struct.pack("<B3i", 3, *f) for f in faces))
    return len(vertices), len(faces)


def scan_patch(path, shape):
    points, faces = [], []
    n = 48
    for j in range(3):
        for i in range(n):
            if shape == "plane":
                p = (i, j*4, 2*i + 3*j)
            else:
                a = 2*math.pi*i/n
                r = 8-j*2 if shape == "cone" else 8
                x, y, z = r*math.cos(a),r*math.sin(a),j*10
                p = (x*.8-z*.6+12, y-3, x*.6+z*.8+20)
            points.append(p)
            if j<2 and (i+1<n or shape!="plane"):
                u, v = j*n+i, j*n+(i+1)%n
                faces.extend([(u,v,u+n), (v,v+n,u+n)])
    path.write_text("".join("v %.10g %.10g %.10g\n" % p for p in points) +
                    "".join("f %d %d %d\n" % (i+1,j+1,k+1) for i,j,k in faces),encoding="ascii")


def scanto3d(c, folder, owned):
    def run(action, doc=None, **kwargs):
        if doc:
            kwargs["document"] = doc
        return c.tool("sw_scanto3d", action=action, **kwargs)

    def close(doc):
        c.tool("sw_document_close", document=doc, discardChanges=True)
        owned.remove(doc)

    def load(path, **kw):
        data = run("import", path=str(path), confirm=True, **kw)
        doc = data["document"]
        owned.append(doc)
        assert data["verified"] and data["maxBoxDifferenceMm"] < .001
        return doc, data

    assert run("load")["loaded"]
    official = Path(os.environ["PUBLIC"])/"Documents/SOLIDWORKS/SOLIDWORKS 2026/samples/tutorial/api/Part1.PLY"
    original = run("file", path=str(official))
    assert original["input"]["vertices"] == 29 and original["input"]["unusedVertices"] == 5
    assert [r["geometry"]["facets"] for r in original["regions"]] == [20,20]
    run("import", path=str(official), confirm=True, expect_error=True)
    regions = []
    for idx in (1,2):
        doc, data = load(official, region=idx)
        regions.append(data)
        assert data["native"]["vertices"] == 12 and data["native"]["facets"] == 20
        close(doc)

    ball = folder/"ball.ply"
    size = scan_ball(ball)
    doc, data = load(ball)
    mesh = run("mesh", doc, limit=3)
    assert (mesh["summary"]["vertices"],mesh["summary"]["facets"]) == size
    assert mesh["summary"]["closedOriented"] and math.dist(mesh["verticesMm"][0],[12,18,40]) < .001
    run("mesh",doc,mesh=0,expect_error=True)
    run("fit",doc,shape="sphere",output="solid",confirm=True,toleranceMm=1e-10,expect_error=True)
    run("surface",doc,confirm=True,output="surface",toleranceMm=.02,expect_error=True)
    assert run("mesh", doc, limit=3) == mesh
    exports = {}
    for ext in ("stl", "obj", "xyz", "wrl", "3ds"):
        exported = folder / f"sphere-export.{ext}"
        info = run("export", doc, path=str(exported), confirm=True)
        assert info["engine"] == "scanto3d_mesh" and info["bytes"] == exported.stat().st_size > 0
        raw = exported.read_bytes()
        assert info["sha256"] == hashlib.sha256(raw).hexdigest() and info["vertices"] == size[0]
        assert info["facets"] == (0 if ext == "xyz" else size[1])
        if ext in ("stl", "obj"):
            report = run("file", path=str(exported))["input"]
            assert report["facets"] == size[1] and report["closedOriented"]
            assert math.isclose(report["areaMm2"], mesh["summary"]["areaMm2"], rel_tol=1e-5)
        elif ext == "xyz":
            rows = raw.splitlines()
            assert len(rows) == size[0] and math.dist(list(map(float, rows[0].split())), [12, 18, 40]) < .001
        elif ext == "wrl":
            points, indices = raw.decode("ascii").split("coordIndex [")
            assert points.startswith("#VRML V2.0 utf8") and indices.count(" -1") == size[1]
            assert math.dist(list(map(float, points.splitlines()[2].split())), [.012, .018, .04]) < 1e-6
        else:
            # Independently walk the 3DS chunks. Check lengths, vertex values and first face.
            offset = 0
            for tag in (0x4d4d, 2, 0x3d3d, 0x4000, 0x4100, 0x4110, 0x4120):
                code, length = struct.unpack_from("<HI", raw, offset)
                assert code == tag and 6 <= length <= len(raw) - offset
                if tag in (0x4d4d, 0x3d3d, 0x4000, 0x4100, 0x4120):
                    assert offset + length == len(raw)
                if tag == 0x4110:
                    assert struct.unpack_from("<H", raw, offset+6)[0] == size[0]
                    assert math.dist(struct.unpack_from("<3f", raw, offset+8), [12, 18, 40]) < .001
                if tag == 0x4120:
                    assert struct.unpack_from("<H", raw, offset+6)[0] == size[1]
                    assert list(struct.unpack_from("<3H", raw, offset+8)) == mesh["facets"][0]
                offset += length if tag in (2, 0x4110, 0x4120) else 6
                if tag == 0x4000:
                    offset = raw.index(bytes([0]), offset) + 1
            assert offset == len(raw)
        run("export", doc, path=str(exported), confirm=True, expect_error=True)
        assert info["sha256"] == hashlib.sha256(exported.read_bytes()).hexdigest()
        exports[ext] = info
    path = folder/"Native.SLDPRT"
    c.tool("sw_document_save", document=doc, path=str(path))
    close(doc)
    doc = c.tool("sw_document_open", path=str(path), readOnly=False)["document"]["document"]
    owned.append(doc)
    assert run("read",doc)["meshes"][0]["vertices"] == size[0]
    assert run("mesh",doc,offset=1,limit=2)["facets"] == mesh["facets"][1:3]
    close(doc)

    # A saddle is neither a plane nor a surface of revolution. Reconstruct it
    # from triangle data only, then independently check area and persistence.
    freeform = folder/"saddle.obj"
    nx, ny = 20, 16
    vertices, triangles = [], []
    for j in range(ny+1):
        for i in range(nx+1):
            x, y = (i-nx/2)*2, (j-ny/2)*2
            vertices.append((x+3, y-2, 8+x*y/100))
            if i < nx and j < ny:
                a = j*(nx+1)+i+1
                triangles.extend([(a,a+1,a+nx+1), (a+1,a+nx+2,a+nx+1)])
    freeform.write_text("".join("v %.12g %.12g %.12g\n" % p for p in vertices) +
                        "".join("f %d %d %d\n" % f for f in triangles),encoding="ascii")
    doc, data = load(freeform)
    native = run("mesh", doc, limit=3)
    def nodes():
        return [(f["name"], f["type"]) for f in c.tool("sw_features",document=doc)]
    original_nodes = nodes()
    preview = run("surface", doc)
    assert preview["engine"] == "scan_bicubic_bspline" and preview["output"] == "report"
    fit = preview["fit"]
    assert len(fit["controlsMm"]) == 16 and fit["maxVertexErrorMm"] < 1e-4
    assert .009 < fit["meshErrorBoundMm"] < .011, fit
    for bad in (dict(toleranceMm=.02), dict(confirm=True), dict(confirm=True,toleranceMm=.0001),
                dict(confirm=True,toleranceMm=.02,detail=3), dict(confirm=True,toleranceMm=.02,axis=[0,1,0])):
        run("surface",doc,output="surface",expect_error=True,**bad)
    assert run("mesh",doc,limit=3) == native and nodes() == original_nodes
    saddle = run("surface",doc,output="surface",confirm=True,toleranceMm=.02,axis=[0,0,1])
    assert saddle["verified"] and saddle["rebuild"] and not saddle["error"] and not saddle["saved"]
    assert saddle["maxNativeDistanceMm"] < .001 and saddle["samples"] == 96
    # Midpoint integration of sqrt(1+|grad z|²), lengths in millimetres.
    area = sum(math.sqrt(1+((i*.1-19.95)**2+(j*.1-15.95)**2)/10000)
               for i in range(400) for j in range(320))*.01
    assert math.isclose(saddle["areaMm2"],area,rel_tol=2e-6), (saddle,area)
    assert math.dist(saddle["boxMm"],[-17,-18,4.8,23,14,11.2]) < .002
    save = folder/"saddle.SLDPRT"
    c.tool("sw_document_save",document=doc,path=str(save))
    close(doc)
    doc = c.tool("sw_document_open",path=str(save),readOnly=False)["document"]["document"]
    owned.append(doc)
    assert run("mesh",doc,limit=3)["summary"] == native["summary"]
    assert saddle["feature"] in {name for name, _ in nodes()}
    close(doc)

    # A non-square regular grid with alternating curvature needs more
    # than one bicubic span at this tolerance. Keep the same surface feature.
    wave = folder/"wave.obj"
    nx,ny=32,8
    lines=[]
    for j in range(ny+1):
        for i in range(nx+1):
            z=1.5*math.cos(i*math.pi/16)+.15*math.cos(j*math.pi/4)
            lines.append("v %.10g %.10g %.10g\n"%(i*1.5,j*2,z))
    for j in range(ny):
        for i in range(nx):
            a=j*(nx+1)+i+1
            lines.append("f %d %d %d\nf %d %d %d\n"%(a,a+1,a+nx+1,a+1,a+nx+2,a+nx+1))
    wave.write_text("".join(lines),encoding="ascii")
    doc,_=load(wave)
    initial=run("surface",doc,axis=[0,0,1])
    assert initial["fit"]["meshErrorBoundMm"] > .08
    better=run("surface",doc,axis=[0,0,1],toleranceMm=.08)
    fit=better["fit"]
    assert 1 < fit["patchCount"] <= 256 and fit["meshErrorBoundMm"] <= .08, (fit["patchCount"],fit["meshErrorBoundMm"])
    assert len(fit["controlsMm"]) == fit["uCount"]*fit["vCount"]
    multi=run("surface",doc,output="surface",confirm=True,toleranceMm=.08,axis=[0,0,1])
    assert multi["fit"]==fit and multi["verified"] and multi["maxNativeDistanceMm"] <= .08
    assert 768 < multi["areaMm2"] < 810 and math.dist(multi["boxMm"],[0,0,-1.65,48,16,1.65])<.05
    path=folder/"wave.SLDPRT"
    c.tool("sw_document_save",document=doc,path=str(path))
    close(doc)
    doc=c.tool("sw_document_open",path=str(path),readOnly=False)["document"]["document"]
    owned.append(doc)
    assert multi["feature"] in {f["name"] for f in c.tool("sw_features",document=doc)}
    close(doc)

    fitted = {}
    for shape, expected in (("plane",None),("cone",math.pi*20*(64+32+16)/3),
                            ("cylinder",math.pi*64*20),("sphere",math.pi*4000/3)):
        src = ball
        if shape != "sphere":
            src = folder/(shape+".obj")
            scan_patch(src,shape)
        doc, data = load(src)
        if shape == "plane":
            run("surface",doc,confirm=True,expect_error=True)
            patch = run("fit",doc,facetIndices=list(range(12)))
            assert patch["fit"]["maxErrorMm"] < .001
        surface = run("fit",doc,shape=shape,output="surface",confirm=True,toleranceMm=.001)
        assert surface["verified"] and surface["maxNativeDistanceMm"] < .001
        result = dict(surface=surface)
        if expected is not None:
            solid = run("fit",doc,shape=shape,output="solid",confirm=True,toleranceMm=.001)
            assert solid["verified"] and solid["maxNativeDistanceMm"] < .001
            assert math.isclose(solid["metrics"]["volumeMm3"],expected,rel_tol=2e-6)
            result["solid"] = solid
        fitted[shape] = result
        c.tool("sw_document_save",document=doc,path=str(folder/(shape+".SLDPRT")))
        if shape != "sphere":
            close(doc)
    return dict(regions=regions,mesh=mesh,exported=exports,surface=saddle,adaptive=multi,fitted=fitted)


def legacy_motion(c, folder, owned):
    part = plate(c, folder, owned, False, True)
    c.tool("sw_motion_legacy", document=part, expect_error=True)
    doc = c.tool("sw_document_new", kind="assembly")["document"]
    owned.append(doc)
    base, rotor = [c.tool("sw_component_add", document=doc, path=str(folder / "Plate.SLDPRT"),
                          translationMm=[0, 0, z], fixedComponent=z == 0)["component"]["ref"] for z in (0, 20)]

    def face(component, side=0):
        faces = c.tool("sw_geometry", document=part, kind="faces")["items"]
        item = next(f for f in faces if (abs(f["areaMm2"] - math.pi*240) < 1 if not side
                                        else f["normal"] and abs(f["normal"][2] - side) < 1e-6))
        return c.tool("sw_component_entity", document=doc, component=component,
                      sourceEntity=item["handle"])["entity"]["ref"]

    c.tool("sw_mate_add", document=doc, entities=[face(base), face(rotor)], mateType=1, lockRotation=False)
    c.tool("sw_mate_add", document=doc, entities=[face(base, 1), face(rotor, -1)], mateType=0, alignment=1)
    c.tool("sw_addins", action="load", plugin="visualize")
    visual_view(c, doc)
    for info in c.tool("sw_visualize", document=doc)["lights"]:
        if info["kind"] == "directional":
            c.tool("sw_visualize", document=doc, action="light", confirm=True, settings=dict(id=info["id"], intensity=.03))
    c.tool("sw_visualize", document=doc, action="material", confirm=True,
           settings=dict(file=c.tool("sw_visualize", document=doc, action="library",
                                     settings=dict(kind="material", query="red high gloss plastic.p2m"))["items"][0]["path"],
                         targets=[rotor], color="#D23018", roughness=.36))
    # It must already exist at the first keyframe. A camera added only after
    # a solve can disappear when SetTime evaluates the first instant.
    camera = c.tool("sw_visualize", document=doc, action="camera", confirm=True,
                    settings=dict(positionMm=[208,146,368], targetMm=[35,20,20], locked=True))["actual"]["camera"]
    c.tool("sw_document_save", document=doc, path=str(folder / "Flywheel.SLDASM"))
    first_material = c.tool("sw_visualize", document=doc)["materials"]
    def check_material(materials):
        item = next(m for m in materials if any(t["kind"] == "component" and t["handle"] == rotor
                                                for t in m["targets"]))
        assert item["color"] == "#D23018" and item["pbr"]
        assert abs(item["roughness"]-.36) < 1e-5

    check_material(first_material)
    initial = c.tool("sw_visualize", document=doc, action="project", outputDirectory=str(folder / "initial"))
    assert "red high gloss plastic" in initial["contents"]["materials"]
    assert initial["contents"]["parts"] == 2 and initial["contents"]["meshAssets"] >= 1

    def legacy(op="read"):
        v = c.tool("sw_motion_legacy", document=doc, action=op)
        if v["registered"]:
            s = v["snapshot"]
            assert s["assembly"]["matched"] and Path(s["assembly"]["path"]) == folder / "Flywheel.SLDASM"
        return v

    before = legacy()
    loaded = legacy("load")
    assert loaded["registered"] and loaded["registeredBefore"] == before["registered"]
    assert loaded["snapshot"]["mechanism"]["available"]
    c.tool("sw_motion_setup", document=doc, action="create_or_configure", studyName="Spin",
           studyType="motion_analysis", durationSec=0.5, fps=40,
           motors=[{"kind": "rotary", "entity": face(rotor), "profile": "constant", "speedRpm": 30.0}])
    ready = legacy()
    result = c.tool("sw_motion_run", document=doc, studyName="Spin", solve=True, sampleCount=11)
    solved = legacy()
    assert solved["registeredBefore"] and solved["processId"] == loaded["processId"]
    rotation = result["components"][0]["summary"]["cumulativeRotationDeg"]["final"]
    assert result["solved"] and abs(rotation - 90) < 0.5
    state = c.tool("sw_motion", document=doc, studyName="Spin")["studies"][0]
    assert state["active"]
    check_material(c.tool("sw_visualize", document=doc)["materials"])
    c.tool("sw_visualize", document=doc, action="camera", confirm=True, settings=dict(id=camera["id"]))
    animation = c.tool("sw_visualize", document=doc, action="animation",
                       outputDirectory=str(folder / "motion"), width=320, height=240, passes=6,
                       settings=dict(mode="motion", studyName="Spin", startSec=0, endSec=.5, frames=3, fps=6, cameraId=camera["id"]))
    assert animation["samples"] == [0, .25, .5] and animation["restored"]
    assert len({Path(x).read_bytes() for x in animation["files"]}) == 3
    after_camera = c.tool("sw_visualize", document=doc)["camera"]
    assert after_camera["id"] == camera["id"] == animation["cameraId"]
    assert math.dist(after_camera["positionMm"], camera["positionMm"]) < 1e-5 and after_camera["locked"]
    check = c.tool("sw_motion", document=doc, studyName="Spin")["studies"][0]
    check_material(c.tool("sw_visualize", document=doc)["materials"])
    assert check["active"] and abs(state["currentTimeSec"]-check["currentTimeSec"]) < 1e-6
    return dict(before=before, loaded=loaded, ready=ready, after=solved, rotationDeg=rotation, animation=animation)


def plastics(c,folder,owned):
    doc = c.tool("sw_document_new",kind="part")["document"]
    owned.append(doc)
    sk = dimensioned_plate_sketch(c, doc, 20, 14)
    part = c.tool("sw_extrude",document=doc,sketch=sk,depthMm=2,name="Cavity")
    assert math.isclose(part["validation"]["volumeMm3"],560.,abs_tol=1e-6)
    assert part["validation"]["allSketchesFullyConstrained"]
    assert math.dist(part["validation"]["combinedBoxMm"], [0,0,0,20,14,2]) < 1e-6

    def spatial(element):
        assert c.tool("sw_sketch_begin",document=doc,threeD=True)["threeD"]
        c.tool("sw_sketch_entities",document=doc,entities=[{"kind":"point","position":[0,0]}],expect_error=True)
        e = c.tool("sw_sketch_entities",document=doc,entities=[element],inferRelations=False)
        assert c.tool("sw_sketch_end",document=doc)["threeD"]
        return e["entities"][0]["objects"]["ref"]

    gate = spatial({"kind":"point","position":[10,7,2]})
    channel = spatial({"kind":"line","start":[-60,7,18],"end":[80,7,18]})
    c.tool("sw_document_save",document=doc,path=str(folder/"Sample.SLDPRT"))

    def study(action,**kw):
        return c.tool("sw_plastics_study",document=doc,action=action,**kw)

    assert study("load")["loaded"]
    # Loading SimpoeWorks can attach its own attributes and dirty a saved document.
    c.tool("sw_document_save",document=doc,path="",overwrite=True)
    before = study("read")
    assert before["loaded"] and not before["hasOutput"] and not before["mesh"]
    assert not before["bound"]
    def inventory():
        return {p.relative_to(folder): (p.stat().st_size, p.stat().st_mtime_ns)
                for p in folder.rglob("*") if p.is_file() and p.name != "server.log"}
    files = inventory()
    unbound = study("preflight",expect_error=True)
    assert ".sync" in unbound["error"] and inventory()==files
    denied = unavailable(c, "sw_plastics_study", doc, ["prepare", "mesh", "run", "finish"],
                         gate=gate, channel=channel)
    assert inventory() == files and study("read") == before
    results = {}
    for plan in ("fp", "fpw", "cfpw"):
        result = study("results", stages=plan)
        assert result["source"] == "existingFiles" and result["stages"] == plan
        data = result["results"]
        assert not data["completed"] and not data["verifiedThisRun"] and not data["bound"]
        assert len(data["stages"]) == len(plan) and all(not r["completed"] for r in data["stages"])
        results[plan] = data
    study("results", stages="invalid", expect_error=True)
    return dict(read=before, results=results, notImplemented=denied)


def dfm(c, folder, owned):
    doc = plate(c, folder, owned, False, hole=True)
    initial = c.tool("sw_dfmxpress", action="status")
    assert initial["installed"] and not initial["analysisVerified"]
    denied = unavailable(c, "sw_dfmxpress", doc, ["start", "run", "results", "close"])
    assert c.tool("sw_dfmxpress", action="status") == initial
    loaded = c.tool("sw_dfmxpress", action="load")
    assert loaded["callback"] and not loaded["analysisVerified"]
    assert c.tool("sw_dfmxpress", action="status")["callback"]
    revision = next(i["response"]["data"]["revision"] for i in c.calls
                    if i["tool"] == "sw_connect" and i["response"].get("ok"))
    year = int(str(revision).split(".")[0])+1992
    tables = Path(os.environ["ProgramData"])/"SOLIDWORKS"/f"SOLIDWORKS {year}"/"DFMXpress"

    def check_size(report, hole):
        settings = report["thresholds"]["standardSizes"]
        assert settings["available"] and settings["units"] in ("metric","inch","both")
        enabled = set()
        for unit, scale in (("metric",1),("inch",25.4)):
            if settings["units"] in (unit,"both"):
                lines = (tables/f"{unit}.txt").read_text(encoding="utf-8-sig").splitlines()
                enabled.update(float(row[:-2])*scale for row in lines if row.endswith("-1"))
        assert len(enabled) == settings["enabledCount"] > 0
        diameter, standard = hole["diameterMm"], hole["standard"]
        error = min(abs(diameter-size) for size in enabled)
        assert math.isclose(error,abs(diameter-standard["nearestMm"]),abs_tol=1e-10)
        accepted = error <= settings["toleranceMm"]+1e-8
        assert standard["withinTolerance"] == accepted
        assert ("nonstandard_diameter" in hole["issues"]) != accepted
        if not accepted:
            assert standard["smallerMm"] == max((s for s in enabled if s < diameter),default=None)
            assert standard["largerMm"] == min((s for s in enabled if s > diameter),default=None)

    results=[]
    for radius in (6,1):
        stock = doc if radius == 6 else plate(c,folder,owned,False,hole=True,radius=radius,filename="Drilled1")
        report=c.tool("sw_dfmxpress",action="drill",document=stock)
        assert report["engine"]=="brep_drilling_rules" and report["nativeExecuted"] is False
        assert report["checkedSegments"]==1 and not report["skippedCylinders"], report
        hole=report["holes"][0]
        assert math.isclose(hole["depthMm"],20) and math.isclose(hole["diameterMm"],radius*2)
        assert math.isclose(hole["ratio"],10/radius) and hole["persistent"]
        assert ("diameter_below_3mm" in hole["issues"])==(radius==1)
        assert ("depth_diameter_ratio" in hole["issues"])==(10/radius>report["thresholds"]["maxDepthDiameterRatio"]+1e-9)
        assert report["flaggedSegments"]==int(bool(hole["issues"]))
        assert not hole["partial"] and hole["areaInsidePercent"] == 100
        assert all(e["kind"] == "opening" and e["normalDeviationDeg"] < 1e-6 for e in hole["ends"])
        check_size(report,hole)
        results.append(report)
    c.tool("sw_dfmxpress",action="drill",document=stock,process="injection_mold",expect_error=True)

    def cut(doc, depth, shapes):
        base = next(f["handle"] for f in c.tool("sw_features", document=doc) if f["type"] == "RefPlane")
        support = c.tool("sw_reference_plane", document=doc, reference=base, offsetMm=20)["feature"]["ref"]
        c.tool("sw_sketch_begin", document=doc, support=support)
        c.tool("sw_sketch_entities", document=doc, entities=shapes, inferRelations=False)
        sketch = c.tool("sw_sketch_end", document=doc)["feature"]["ref"]
        return c.tool("sw_extrude", document=doc, sketch=sketch, depthMm=depth, cut=True)["validation"]["volumeMm3"]

    def circle(x, y, r):
        return dict(kind="circle", center=[x,y], radiusMm=r)

    def segment(report, x, y, d):
        return next(h for h in report["holes"] if math.dist(h["endsMm"][0][:2], [x,y]) < 1e-6
                    and math.isclose(h["diameterMm"],d))

    stock = plate(c,folder,owned,False,hole=True,radius=3,filename="DrillEdges")
    volume = cut(stock,7,[circle(35,20,6),circle(65,25,4.025)])
    expected = 120000 - math.pi*(20*9+7*(36-9+4.025**2))
    assert math.isclose(volume,expected,abs_tol=1e-4)
    clips = [(0,20,0),(20,56,4),(102,35,-2)]
    volume = cut(stock,25,[circle(x,y,6) for x,y,_ in clips]+
                 [dict(kind="rectangle",start=[63,41],end=[84,51])])

    def area(distance):
        return 36*math.acos(-distance/6)+distance*math.sqrt(36-distance*distance)

    expected -= 20*(210+sum(area(d) for _,_,d in clips))
    assert math.isclose(volume,expected,abs_tol=1e-4), (volume,expected)
    edges = c.tool("sw_geometry",document=stock,kind="edges")["items"]
    corner = next(e for e in edges if all(e.get(k) and math.dist(e[k][:2],[63,41]) < 1e-6
                                          for k in ("startMm","endMm")))
    c.tool("sw_fillet",document=stock,edges=[corner["handle"]],radiusMm=2)
    mixed = c.tool("sw_dfmxpress",action="drill",document=stock,process="machining")
    assert mixed["checkedSegments"] == 6 and mixed["skippedCylinders"] == 1, mixed
    assert not mixed["nativeExecuted"] and not mixed["analysisVerified"]
    assert mixed["flaggedSegments"] == sum(bool(h["issues"]) for h in mixed["holes"])
    blind = segment(mixed,65,25,8.05)
    assert math.isclose(blind["depthMm"],7) and "flat_bottom" in blind["issues"]
    assert {e["kind"] for e in blind["ends"]} == {"opening","flat_bottom"}
    check_size(mixed,blind)
    shoulder, pilot = segment(mixed,35,20,12), segment(mixed,35,20,6)
    assert math.isclose(shoulder["depthMm"],7) and math.isclose(pilot["depthMm"],13)
    assert all("flat_bottom" not in h["issues"] for h in [shoulder,pilot])
    assert mixed["thresholds"]["partialAreaAvailable"]
    for x,y,d in clips:
        h = segment(mixed,x,y,12)
        percentage = area(d)*100/(36*math.pi)
        assert h["partial"] and math.isclose(h["edgeDistanceMm"],d,abs_tol=1e-6)
        assert math.isclose(h["areaInsidePercent"],percentage,abs_tol=1e-6)
        assert ("axis_on_edge" in h["issues"]) == (d == 0)
        assert ("partial_hole_area" in h["issues"]) == (percentage+1e-8 < mixed["thresholds"]["minAreaInsidePercent"])

    stock = plate(c,folder,owned,False,filename="DrillInclined")
    edges = c.tool("sw_geometry",document=stock,kind="edges")["items"]
    edge = next(e for e in edges if all(e.get(k) and math.dist(e[k][::2],[0,20]) < 1e-6
                                        for k in ("startMm","endMm")))
    c.tool("sw_chamfer",document=stock,edges=[edge["handle"]],widthMm=16,angleDeg=45)
    volume = cut(stock,25,[circle(8,30,4)])
    # SOLIDWORKS labels mass at an elliptical trim as a numerical estimate.
    # Bound the smaller removed volume separately. Check the analytic axis
    # length, diameter, center and both normal angles directly below.
    assert math.isclose(120000-16*16*30-volume,math.pi*16*12,rel_tol=.002),volume
    inclined = c.tool("sw_dfmxpress",action="drill",document=stock)
    assert inclined["checkedSegments"] == 1 and not inclined["skippedCylinders"],inclined
    h = segment(inclined,8,30,8)
    assert math.isclose(h["depthMm"],12) and "oblique_opening" in h["issues"]
    assert math.isclose(h["minDepthMm"],8) and math.isclose(h["maxDepthMm"],16)
    angles = sorted(e["normalDeviationDeg"] for e in h["ends"])
    assert angles[0] < 1e-6 and math.isclose(angles[1],45,abs_tol=1e-6)
    return dict(status=initial, loaded=loaded, drilling=results, mixed=mixed, inclined=inclined, notImplemented=denied)


def visual_view(c, doc):
    for method, args in [("ShowNamedView2", dict(VName="", ViewId=7)), ("ViewZoomtofit2", {})]:
        c.tool("sw_api_invoke", handle=doc, interfaceName="IModelDoc2", member=method,
               operation="call", expectedDocument=doc, arguments=args)


def visual(c, folder, owned):
    import zipfile
    c.tool("sw_addins", action="load", plugin="visualize")
    doc = plate(c, folder, owned, False, True)

    def vis(op="read", settings=None, **kw):
        if settings is not None:
            kw["settings"] = settings
        return c.tool("sw_visualize", document=doc, action=op, **kw)

    def edit(op, **kw):
        return vis(op, kw, confirm=True)["actual"]

    def library(kind, name):
        return next(x["path"] for x in vis("library", dict(kind=kind, query=name))["items"]
                    if Path(x["path"]).name.lower() == name.lower())

    first = vis()
    red = library("material", "red high gloss plastic.p2m")
    room = library("scene", "Office Space.p2s")
    for op, values in [("scene", dict(file=room)), ("material", dict(file=red, metallic=1.1)),
                       ("light", dict(id=400, intensity=0.5)), ("camera", dict(positionMm=[0, 0, 0])),
                       ("material", dict(file=red, unknown=True))]:
        vis(op, values, confirm=True, expect_error=True)
    vis("material", dict(file=red), expect_error=True)
    assert vis() == first
    loaded = edit("scene", file=room, replaceLights=True)
    assert Path(loaded["file"]).name == "Office Space.p2s"
    scene = edit("scene", background="gradient", top="#D4E2F3", bottom="#405E73", rotationDeg=35, floorOffsetMm=1.8)
    assert scene["background"] == "gradient" and abs(scene["rotationDeg"]-35) < 1e-5
    assert abs(scene["floorOffsetMm"]-1.8) < 1e-5 and scene["top"] in ("#D4E2F3", "#D3E2F3")
    mat = edit("material", file=red)
    assert mat["targets"][0]["kind"] == "body" and mat["pbr"]
    blue = edit("material", handle=mat["handle"], color="#2F8FDD", roughness=0.34, metallic=0.25, specular=0.52)
    assert blue["color"] == "#2F8FDD" and abs(blue["roughness"]-0.34) < 1e-6
    initial = vis()
    for light in initial["lights"]:
        if light["kind"] == "directional":
            assert abs(edit("light", id=light["id"], intensity=0.035)["intensity"] - 0.035) < 1e-6
    key = edit("light", name="Main", kind="directional", direction=[.36, .48, .8], color="#FFDFB1", intensity=.25)
    assert key["kind"] == "directional" and key["color"] == "#FFDFB1"
    spot = edit("light", name="Rim", kind="spot", positionMm=[100, 75, 380], targetMm=[35, 22, 9],
                intensity=0.005, coneDeg=32, color="#B0DEFF")
    assert math.dist(spot["targetMm"], [35, 22, 9]) < 1e-6 and abs(spot["coneDeg"]-32) < 1e-6
    point = edit("light", name="Fill", kind="point", positionMm=[20, 60, 500], intensity=0.005, color="#FFFFEE")
    assert point["positionMm"] == [20, 60, 500]
    camera = edit("camera", positionMm=[192, 138, 224], targetMm=[50, 30, 10])
    assert camera["active"] and camera["camera"]["id"] == 0
    changed = edit("camera", id=0, positionMm=[125, 185, 192], targetMm=[50, 30, 10])
    assert math.dist(changed["camera"]["positionMm"], [125, 185, 192]) < 1e-6
    project = vis("project", dict(grouping="part"), outputDirectory=str(folder / "project"))
    assert project["contents"]["meshBytes"] > 0 and project["gradientPlate"]
    with zipfile.ZipFile(project["file"]) as archive:
        xml = ET.fromstring(archive.read("Project.xml"))
        current = ET.fromstring(archive.read("Currents.xml")).findtext("Camera")
        assert archive.testzip() is None
    nodes = xml.findall(".//BaseNode")
    assert any(e.get("Guid") == current and e.get("Name") == project["contents"]["camera"] for e in nodes)
    colors = [tuple(round(float(e.get(k))*255) for k in "RGB") for e in xml.iter("BaseColor")]
    assert (47, 143, 221) in colors, colors
    assert any(abs(float(x.text)-0.25) < 1e-5 for x in xml.iter("PbrMetallic"))
    assert any(abs(float(x.text)-0.25) < 1e-5 for x in xml.iter("DirectionalIntensity"))
    result = vis("render", outputDirectory=str(folder / "render"), width=440, height=300, passes=8)
    data = Path(result["files"][0]).read_bytes()
    assert data.startswith(b"\x89PNG\r\n\x1a\n") and struct.unpack(">II", data[16:24]) == (result["width"], result["height"])
    assert result["height"] == 300 and abs(result["width"]-300*camera["camera"]["aspectRatio"]) < 1
    orbit_spec = dict(mode="orbit", frames=3, axis=[0,1,0], cameraId=0, angleDeg=90)
    vis("animation", orbit_spec, outputDirectory=str(folder / "denied"), expect_error=True)
    assert not (folder / "denied").exists()
    orbital = vis("animation", orbit_spec, outputDirectory=str(folder / "camera-orbit"), confirm=True,
                  width=384, height=264, passes=6)
    assert orbital["samples"] == [0,45,90] and orbital["restored"]
    assert len({Path(f).read_bytes() for f in orbital["files"]}) == 3
    after = vis()["camera"]
    assert after["locked"] == changed["camera"]["locked"] and math.dist(after["positionMm"], [125,185,192]) < 1e-5
    assert not edit("camera", active=False)["active"]
    visual_view(c, doc)
    stable = vis()
    assert stable["scene"] == scene and stable["options"] == first["options"]
    video = any((Path(os.environ[k])/path).is_file() for k, path in (
        ("LOCALAPPDATA", "Microsoft/WinGet/Links/ffmpeg.exe"), ("ProgramFiles", "ffmpeg/bin/ffmpeg.exe")))
    animation = vis("animation", dict(frames=3, angleDeg=120, video=video, fps=6),
                    outputDirectory=str(folder / "orbit"), width=320, height=240, passes=6)
    assert animation["samples"] == [0, 60, 120] and animation["restored"]
    images = [Path(x).read_bytes() for x in animation["files"]]
    assert len(set(images)) == 3 and all(struct.unpack(">II", img[16:24]) == (320, 240) for img in images)
    if video:
        assert Path(animation["video"]).read_bytes()[4:8] == b"ftyp"
    after = vis()
    assert after["scene"] == stable["scene"] and after["options"] == stable["options"] and after["camera"] is None
    c.tool("sw_document_save", document=doc, path="", overwrite=True)
    c.tool("sw_document_close", document=doc, discardChanges=False)
    owned.remove(doc)
    doc = c.tool("sw_document_open", path=str(folder / "Plate.SLDPRT"), readOnly=False)["document"]["document"]
    owned.append(doc)
    final = vis()
    assert final["cameraCount"] == 1 and final["materials"][0]["color"] == "#2F8FDD"
    assert abs(final["scene"]["rotationDeg"]-35) < 1e-5 and final["scene"]["background"] == "gradient"
    assert {"spot", "point", "directional"}.issubset(row["kind"] for row in final["lights"])
    return dict(result, sha256=hashlib.sha256(data).hexdigest(), project=project, animation=animation, cameraOrbit=orbital,
                colors=colors, reopened=final)


def save_flow_fixture(c, doc, folder):
    # Native study callbacks may set a second save flag after the initial Save3 returns.
    for _ in range(3):
        row = next(item for item in c.tool("sw_documents") if item["document"] == doc)
        assert row["active"] and Path(row["path"]).is_relative_to(folder)
        c.tool("sw_document_save", document=doc, path="", overwrite=True)
        time.sleep(0.5)
        state = next(item for item in c.tool("sw_documents") if item["document"] == doc)
        if not state["dirty"]:
            return
    raise AssertionError("Flow study remained dirty after saving the disposable model")


def flow_pipe(c, folder, owned, year):
    template = Path(os.environ["ProgramData"]) / "COSMOS Applications" / ("Flow Simulation " + year) / "template" / "internal_water.fwp"
    assert template.is_file(), template
    digest = hashlib.sha256(template.read_bytes()).hexdigest()
    doc = c.tool("sw_document_new", kind="part")["document"]
    owned.append(doc)
    file = folder / "Tube.SLDPRT"
    c.tool("sw_document_save", document=doc, path=str(file))
    for shape, cut, length in ((dict(kind="rectangle", start=[-20,-20], end=[20,20]), False, 120),
                               (dict(kind="circle", center=[0,0], radiusMm=10), True, 100)):
        c.tool("sw_sketch_begin", document=doc)
        c.tool("sw_sketch_entities", document=doc, entities=[shape])
        sketch = c.tool("sw_sketch_end", document=doc)["feature"]["ref"]
        volume = c.tool("sw_extrude", document=doc, sketch=sketch, depthMm=length, endCondition="mid_plane", cut=cut)
    assert math.isclose(volume["validation"]["volumeMm3"],40*40*120-math.pi*100*100,rel_tol=1e-6)
    c.tool("sw_document_save", document=doc, path="", overwrite=True)
    name = "Tube_water"
    project = c.tool("sw_flow_project", document=doc, action="template", template=str(template), projectName=name)
    assert project["projectName"] == name and not project["features"]
    uid = project["uuid"]
    faces = c.tool("sw_geometry", document=doc, kind="faces")["items"]
    ends = [f for f in faces if math.isclose(f["areaMm2"],math.pi*100,rel_tol=1e-6)]
    a, b = [f["handle"] for f in sorted(ends,key=lambda f:f["approximateBoxMm"][2])]
    for label,face,kind,options in [
        ("Tube_in",a,"inlet-velocity",dict(value=1.0)),
        ("Tube_out",b,"static-pressure",dict(value=101325.0)),
        ("Tube_P_in",a,"goal",dict(goalParameter=3)),
        ("Tube_P_out",b,"goal",dict(goalParameter=3))]:
        project = c.tool("sw_flow_feature", document=doc, uuid=uid, feature=label, kind=kind, faces=[face], confirm=True, **options)
        assert any(f["name"]==label and f["references"] for f in project["features"])
    project = c.tool("sw_flow_project", document=doc, action="rebuild", uuid=uid, confirm=True)
    domain = {x["type"]:x["valueM"] for x in project["domain"]}
    assert domain[5] <= -0.05 and domain[6] >= 0.05
    mesh = project["mesh"]
    if mesh["level"] != 3:
        project = c.tool("sw_flow_project", document=doc, action="set-mesh", uuid=uid, parameter=7,
                         expected=mesh["level"], value=3, confirm=True)
    save_flow_fixture(c, doc, folder)
    data = c.tool("sw_flow_run", document=doc, projectName=name, nativeExistingProject=True,
                  requireAddIn=True, rebuildMesh=True, recalculate=True)
    press = {g["name"]:g["value"] for g in data["goals"]}
    assert data["uuid"] == uid and press["Tube_P_in"] > press["Tube_P_out"] > 0, data
    fld = Path(project["resultFile"])
    assert fld.resolve().is_relative_to(folder)
    fields = c.tool("sw_flow_results", path=str(fld), pointsMm=[[0,0,0]], markers=[0,3,5,8], historyLimit=4,
                    outputPath=str(folder/"Tube.json"))
    assert 0 < fields["samples"][0]["valuesSI"][2] < 10
    # A line and a regular 3D sample of a second, independent load of the solved FLD.
    full = folder / "water.vti"
    request = dict(path=str(fld), gridPath=str(full), includeFieldCatalog=True,
                   boundsMm=[-6,-6,-45,6,6,45],gridCounts=[7,7,3],historyLimit=0)
    grid = c.tool("sw_flow_results", **request)
    assert {0,3,5,6,7,8}.issubset({f["marker"] for f in grid["catalog"]})
    assert grid["grid"]["allFields"] == 147 and not grid["grid"]["empty"]
    assert hashlib.sha256(full.read_bytes()).hexdigest() == grid["grid"]["sha256"]
    docxml = ET.parse(full)
    image = docxml.getroot().find("ImageData")
    assert image.get("WholeExtent") == "0 6 0 6 0 2" and image.get("Spacing") == "2 2 45"
    arrays = {a.get("Name"):list(map(float,a.text.split())) for a in image.findall(".//DataArray")}
    assert len(arrays["velocity_m_s"]) == 3*147 and set(arrays["valid_fields"]) == {6}
    center = 147//2
    velocity = arrays["velocity_m_s"][3*center:3*center+3]
    assert math.dist(velocity,[arrays["marker_"+str(i)][center] for i in (6,7,8)]) < 1e-10
    assert math.isclose(arrays["marker_0"][center],fields["samples"][0]["valuesSI"][0],rel_tol=1e-9)
    assert math.isclose(math.hypot(*velocity),arrays["marker_5"][center],rel_tol=1e-4)
    c.tool("sw_flow_results", **request, expect_error=True)
    assert hashlib.sha256(full.read_bytes()).hexdigest() == grid["grid"]["sha256"]
    axis = folder / "water.csv"
    line = c.tool("sw_flow_results", path=str(fld), gridPath=str(axis), boundsMm=[0,0,-45,0,0,45],
                  gridCounts=[1,1,51],markers=[0,5])
    with axis.open(encoding="utf8") as fh:
        rows = list(csv.DictReader(fh))
    assert len(rows) == 51 and float(rows[0]["marker_0"]) > float(rows[-1]["marker_0"])
    assert float(rows[25]["z_mm"]) == 0 and line["grid"]["finiteSamples"] == [51,51]
    for marker in ("marker_0", "marker_5"):
        assert math.isclose(float(rows[25][marker]),arrays[marker][center],rel_tol=1e-9)
    assert math.isclose(float(rows[25]["marker_0"]),arrays["marker_0"][center],rel_tol=1e-9)
    assert math.isclose(float(rows[25]["marker_5"]),arrays["marker_5"][center],rel_tol=1e-9)
    c.tool("sw_flow_results", path=str(fld), pointsMm=[[0,0,70]], expect_error=True)
    padded = folder / "padded.vti"
    outside = c.tool("sw_flow_results", path=str(fld), gridPath=str(padded), boundsMm=[0,0,-70,0,0,70],
                     gridCounts=[1,1,5], markers=[0,5])
    assert outside["grid"]["empty"] == 2 and outside["grid"]["allFields"] == 3
    padded_values = list(map(float, ET.parse(padded).find(".//DataArray[@Name='marker_0']").text.split()))
    assert math.isnan(padded_values[0]) and math.isnan(padded_values[-1])
    fields["line"] = line["grid"]
    fields["volume"] = grid["grid"]
    assert hashlib.sha256(template.read_bytes()).hexdigest() == digest
    return dict(project=project, data=data, fields=fields, pressureDifferencePa=press["Tube_P_in"]-press["Tube_P_out"])


def flow(c, folder, owned, model):
    doc = c.tool("sw_document_open", path=str(model), readOnly=False)["document"]["document"]
    owned.append(doc)
    project = c.tool("sw_flow_project", document=doc)
    recovered = c.tool("sw_session_status")
    assert not recovered["potentiallyBlocked"] and not recovered["isHung"]
    clone = c.tool("sw_flow_project", document=doc, action="clone", source=project["projectName"], projectName="CLI_trial")
    assert clone["uuid"] != project["uuid"] and clone["projectName"] == "CLI_trial"
    inlet = next(f for f in clone["features"] if f["type"] == 2 and f["name"] == "Inlet Velocity 1")
    assert inlet["references"]
    initial = next(p["value"] for p in inlet["parameters"] if p["type"] == 26)
    args = dict(document=doc, action="set", uuid=clone["uuid"], feature=inlet["name"], parameter=26)
    c.tool("sw_flow_project", **args, expected=initial + 1, value=initial, expect_error=True)
    for old, new in [(initial, initial + 1), (initial + 1, initial)]:
        assert c.tool("sw_flow_project", **args, expected=old, value=new)["updated"] == new
        check = c.tool("sw_flow_project", document=doc, uuid=clone["uuid"])
        assert any(p["value"] == new for f in check["features"] if f["name"] == inlet["name"]
                   for p in f["parameters"] if p["type"] == 26)
    assert model.resolve().is_relative_to(folder)
    uid = clone["uuid"]
    level = clone["mesh"]["level"]
    mesh = dict(document=doc, uuid=uid, action="set-mesh", parameter=7, confirm=True)
    assert level in range(1,8)
    c.tool("sw_flow_project", **mesh, expected=level+1, value=level, expect_error=True)
    for old, new in ((level,4),(4,level)):
        changed = c.tool("sw_flow_project", **mesh, expected=old, value=new)
        assert changed["mesh"]["level"] == new and changed["updated"] == new
    faces = c.tool("sw_geometry", document=doc, kind="faces", limit=200)["items"]
    # The native valve has a planar inner lid at -157.5 mm and a cylindrical throat adjoining it.
    def at_x(x0, x1):
        items = [f for f in faces if abs(f["approximateBoxMm"][0]-x0)<0.1 and abs(f["approximateBoxMm"][3]-x1)<0.1]
        assert len(items) == 1
        return items[0]["handle"]

    lid, throat = at_x(-157.5,-157.5), at_x(-157.5,-83.39)
    def add(kind, name, face, **kw):
        return c.tool("sw_flow_feature", document=doc, uuid=uid, kind=kind, feature=name, faces=[face], **kw)

    add("goal", "CLI_average_pressure", lid, goalParameter=3, expect_error=True)
    add("ideal-wall", "CLI_Wall", throat, confirm=True)
    add("ideal-wall", "CLI_Wall", throat, confirm=True, expect_error=True)
    add("local-mesh", "CLI_Mesh", throat, confirm=True, value=1)
    result = add("goal", "CLI_average_pressure", lid, confirm=True, goalParameter=3)
    features = {f["name"]:f for f in result["features"]}
    assert features["CLI_average_pressure"]["goal"] == {"parameter":3,"aggregation":2}
    assert all(features[f]["references"] for f in ["CLI_Wall","CLI_Mesh","CLI_average_pressure"])
    assert next(p["value"] for p in features["CLI_Wall"]["parameters"] if p["type"] == 41) == 14
    assert next(p["value"] for p in features["CLI_Mesh"]["parameters"] if p["type"] == 69) == 1
    xml = folder / "Parameters.xml"
    export = dict(action="export", document=doc, uuid=uid, outputPath=str(xml))
    response = c.tool("sw_flow_project", **export)
    assert response["elements"] > 10 and response["sha256"] == hashlib.sha256(xml.read_bytes()).hexdigest()
    assert ET.parse(xml).getroot().tag == "settings"
    c.tool("sw_flow_project", **export, expect_error=True)
    save_flow_fixture(c, doc, folder)
    built = c.tool("sw_flow_project", document=doc, uuid=uid, action="build-mesh", confirm=True)
    assert built["mesh"]["buildAccepted"]
    save_flow_fixture(c, doc, folder)
    data = c.tool("sw_flow_run", document=doc, projectName=clone["projectName"], nativeExistingProject=True,
                  requireAddIn=True, rebuildMesh=True, recalculate=True)
    assert data["uuid"] == uid and len(data["goals"]) == 9
    assert data["flow"]["maxStaticPressurePa"] > data["flow"]["minStaticPressurePa"]
    goal = next(g for g in data["goals"] if g["name"] == "CLI_average_pressure")
    assert 50000 < goal["value"] < 200000
    fld = Path(built["resultFile"])
    assert fld.is_file() and fld.resolve().is_relative_to(folder)
    target = folder / "Fields.json"
    results = dict(path=str(fld), pointsMm=[[-120,0,0],[120,0,0]], outputPath=str(target))
    fields = c.tool("sw_flow_results", **results)
    assert fields["cells"] > 100 and fields["iterations"] > 1
    assert fields["solver"]["matched"] and fields["solver"]["finished"]
    saved = json.loads(target.read_text(encoding="utf8"))
    assert fields["samples"] == saved["samples"]
    assert math.isclose(fields["fields"][0]["max"],data["flow"]["maxStaticPressurePa"])
    for point in fields["samples"]:
        pressure, temperature, speed, x, y, z = point["valuesSI"]
        assert 50000 < pressure < 200000 and 285 < temperature < 305 and speed > 0
        assert math.isclose(speed,math.sqrt(x*x+y*y+z*z),rel_tol=0.1)
    series = next(g for g in fields["goals"] if g["name"] == goal["name"])
    assert series["history"] and math.isclose(series["last"], goal["value"])
    c.tool("sw_flow_results", **results, expect_error=True)
    return dict(data, mesh=built["mesh"], newFeatures=[v for k,v in features.items() if k.startswith("CLI_")],
                parameters=response, fields=fields)


def inspection(c, folder, owned, template):
    model = plate(c, folder, owned, False)
    opts = {"template": str(template.resolve())} if template else {}
    doc = c.tool("sw_document_new", kind="drawing", **opts)["document"]
    owned.append(doc)
    for name, x, y in [("*Front", 105, 190), ("*Top", 105, 90), ("*Right", 245, 190)]:
        c.tool("sw_drawing", action="view", document=doc, model=model, viewName=name, xMm=x, yMm=y)
    assert c.tool("sw_drawing", action="dimensions", document=doc)["dimensionCount"] == 3
    file = folder / "Plate.SLDDRW"
    c.tool("sw_document_save", document=doc, path=str(file))
    c.tool("sw_addins", action="bind", plugin="Inspection.ExtSwAddin")
    assert not c.tool("sw_inspection_project", document=doc)["active"]
    project = c.tool("sw_inspection_project", action="create", document=doc)
    assert project["execution"] == "inProcess" and project["count"] == 3, project
    c.tool("sw_inspection_project", action="create", document=doc, expect_error=True)
    assert c.tool("sw_inspection_project", action="balloons", document=doc)["balloonCommandAccepted"]
    c.tool("sw_document_save", document=doc, path="", overwrite=True)
    c.tool("sw_document_save", document=doc, path=str(folder / "Inspection.pdf"))
    c.tool("sw_document_close", document=doc, discardChanges=True)
    owned.remove(doc)
    doc = c.tool("sw_document_open", path=str(file), readOnly=False)["document"]["document"]
    owned.append(doc)
    state = c.tool("sw_inspection_project", document=doc)
    assert state["active"] and state["characteristicIds"] == project["characteristicIds"]
    return state


def startup_value():
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, FLOW_STARTUP) as key:
            return winreg.QueryValueEx(key, "")
    except FileNotFoundError:
        return None


FLOW_STARTUP = r"Software\SolidWorks\AddInsStartup\{85914DF7-BA25-4A2A-808A-769E28ADDA94}"


def restore_flow_startup(previous):
    # SW may persist LoadAddIn at process exit even after the immediate value was restored.
    if startup_value() == (1, winreg.REG_DWORD) and previous in (None, (0, winreg.REG_DWORD)):
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, FLOW_STARTUP, 0, winreg.KEY_SET_VALUE) as key:
            if previous is None:
                winreg.DeleteValue(key, "")
            else:
                winreg.SetValueEx(key, "", 0, winreg.REG_DWORD, 0)
    assert startup_value() == previous, "Flow 启动选项与测试前不一致"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--case", choices=["drawing", "drafting", "inspection", "cam", "dfm", "plastics", "motion", "scanto3d", "featureworks", "toolbox", "routing", "tolerance", "visual", "flow"], required=True)
    parser.add_argument("--template", type=Path, help="A3 landscape drawing template")
    opts = parser.parse_args()
    pwsh = resolve_pwsh()
    if list_sw_pids(pwsh):
        raise RuntimeError("需要独占的空白测试环境。")
    dll = opts.dll.resolve()
    folder = opts.output.resolve()
    folder.mkdir(parents=True)
    c = Client(dll, folder / "server.log")
    owned = []
    proc = None
    report = dict(case=opts.case, binarySha256=c.binary_sha256, success=False)
    if opts.case == "flow":
        original_flow_startup = startup_value()
    if opts.case in ("scanto3d", "motion"):
        report["nativeBridgeSha256"] = hashlib.sha256(dll.with_name("SolidworksMcp.NativeBridge.dll").read_bytes()).hexdigest()
    if opts.case == "inspection":
        report["bridgeSha256"] = hashlib.sha256(dll.with_name("SolidworksMcp.InspectionBridge.dll").read_bytes()).hexdigest()
    try:
        if opts.case in ("flow", "inspection"):
            exe = resolve_sw_exe(None, dll)
            if opts.case == "flow":
                model, _ = copy_samples(resolve_examples_dir(exe, None), folder / "samples")
            conn, proc = launch_normal_sw(pwsh, exe, c)
        else:
            conn = c.tool("sw_connect", launch=True)
        report["revision"] = conn["revision"]
        assert not c.tool("sw_documents")
        report["plugins"] = c.tool("sw_addins", action="probe")
        if opts.case == "flow":
            report["actual"] = flow(c, folder, owned, model)
            year = str(int(str(conn["revision"]).split(".")[0]) + 1992)
            report["actual"]["tube"] = flow_pipe(c, folder, owned, year)
        else:
            c.tool("sw_events", action="start", trackAddIns=True)
            if opts.case == "inspection":
                report["actual"] = inspection(c, folder, owned, opts.template)
            elif opts.case == "drafting":
                report["actual"] = drafting(c, folder, owned, opts.template)
            elif opts.case == "drawing":
                report["actual"] = drawing(c, folder, owned, opts.template)
            elif opts.case == "tolerance":
                report["actual"] = tolerance(c, folder, owned)
            elif opts.case == "routing":
                report["actual"] = routing(c, folder, owned)
            elif opts.case == "toolbox":
                report["actual"] = toolbox(c, folder, owned)
            elif opts.case == "featureworks":
                report["actual"] = featureworks(c, folder, owned)
            elif opts.case == "scanto3d":
                report["actual"] = scanto3d(c, folder, owned)
            elif opts.case == "motion":
                report["actual"] = legacy_motion(c, folder, owned)
            elif opts.case == "plastics":
                report["actual"] = plastics(c, folder, owned)
            elif opts.case == "dfm":
                report["actual"] = dfm(c, folder, owned)
            elif opts.case == "cam":
                report["actual"] = cam(c, folder, owned)
                if any(p["entry"]["title"] == "SOLIDWORKS CAM 2026" and not p["callback"]
                       for p in report["plugins"]["plugins"]):
                    assert "addInCallbackChanged" in {i["name"] for i in c.tool("sw_events")["items"]}
            else:
                report["actual"] = visual(c, folder, owned)
                assert c.tool("sw_dfmxpress", action="load")["callback"]
            assert not c.tool("sw_events", action="stop")["subscriptions"]
        report["coverage"] = c.tool("sw_coverage")
        report["success"] = True
    finally:
        primary = sys.exc_info()[1]
        if primary is not None:
            report["failure"] = repr(primary)
        try:
            if proc:
                close_test_sw(pwsh, c, owned, proc, folder)
            elif opts.case == "cam" and owned and primary is not None:
                # An unresolved CAM WIP transaction may raise a modal prompt even on CloseDoc.
                state = c.tool("sw_session_status")
                report["cleanupBlocked"] = {"reason": "CAM 状态未确认，停止自动保存与关闭",
                                            "pid": state.get("processId"), "state": state}
            else:
                for i, doc in enumerate(reversed(owned)):
                    status = c.tool("sw_document_close", document=doc, discardChanges=True,
                                    releaseProcess=i == len(owned) - 1)
                    assert not status.get("camRestoreWarning") and not status.get("addInWarnings"), status
                if owned:
                    report["release"] = status
                    assert status["processReleased"] and not status["remainingDocuments"], status
        except BaseException as cleanup:
            report["success"] = False
            report["cleanupFailure"] = repr(cleanup)
            if primary is None:
                raise
        finally:
            try:
                if opts.case == "flow":
                    restore_flow_startup(original_flow_startup)
            except Exception as restore:
                report["success"] = False
                report["startupRestoreFailure"] = repr(restore)
            if not c.log.closed:
                c.stop()
            report["checks"] = [dict(name=opts.case, passed=report["success"])]
            report["calls"] = c.calls
            (folder / "result.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf8")
            print(opts.case, report["success"], flush=True)
    if not report["success"]:
        raise RuntimeError(report.get("startupRestoreFailure", "原生专项未完成"))


if __name__ == "__main__":
    main()
