"""CLI 写入保护回归。只连接 SW_TEST_PROCESS_ID 指定的空白测试实例。"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import time
import uuid


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default="sw")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    pid = int(os.environ["SW_TEST_PROCESS_ID"])
    args.output.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, SW_CLI_PIPE="sw-safety-" + uuid.uuid4().hex)

    def call(name, payload=None, *, error=False):
        cmd = [args.exe, *name.split()]
        if payload is not None:
            cmd.append("--stdin")
        result = subprocess.run(cmd, env=env, input=json.dumps(payload) if payload is not None else None,
                                timeout=100, capture_output=True, text=True, encoding="utf-8")
        body = json.loads(result.stdout)
        if bool(result.returncode) != error or body.get("ok") != (not error):
            raise AssertionError((name, body, result.stderr))
        return body if error else body.get("data", body)

    def connect():
        data = call("doc connect", {"launch": False, "processId": pid})
        assert data["processId"] == pid and not data["documents"] and not data["runningCommand"]
        print(f"SESSION {data['processId']}", flush=True)
        assert not call("doc status")["potentiallyBlocked"]

    def close(doc):
        call("doc close", {"document": doc, "discardChanges": True})

    def step(name, /, **kwargs):
        return {"cmd": name, "args": kwargs}

    attached = False
    try:
        connect()
        attached = True
        old = call("doc new", {"kind": "assembly"})["document"]
        close(old)
        call("daemon stop")
        time.sleep(.5)
        connect()
        part = call("doc new", {"kind": "part"})["document"]
        assert old != part
        call("doc close", {"document": old, "discardChanges": True}, error=True)
        assert [d["document"] for d in call("doc list")] == [part]
        print("PASS stale handle rejected after daemon restart", flush=True)

        steps = [step("sketch begin", document=part, planeIndex=1),
                 step("sketch entities", document=part, entities=[
                     dict(kind="rectangle", start=[0, 0], end=[60, 40])]),
                 step("sketch fully-define", document=part), step("sketch end", document=part),
                 step("feature extrude", document=part, sketch="$prev.feature.ref", depthMm=20, name="SafetyPlate")]
        steps[2]["require"] = {"constrainedStatus": 3}
        steps[3]["require"] = {"constrainedStatus": 3}
        steps[4]["require"] = {"validation.rebuild": True, "validation.featureIssues": [],
                               "validation.solidBodies": 1, "validation.sketches[0].role": "driving",
                               "validation.volumeMm3": {"value": 48000, "absTol": .001}}
        r = call("batch", steps)
        assert r["completed"] == 5
        assert abs(r["results"][-1]["data"]["validation"]["volumeMm3"] - 48000) < 1e-4
        validate = step("view validate", document=part, expectations={"solidBodies": 1})
        gate = dict(validate, require={"acceptance.status": "pass"})
        assert call("batch", [gate])["completed"] == 1
        for guard in [{"solidBodies": 2}, {"volumeMm3": {"value": 0, "absTol": .01}}, {"notPresent": None}]:
            blocked = call("batch", {"steps": [dict(validate, require=guard), step("doc close", document=part,
                           discardChanges=True)], "stopOnError": False}, error=True)
            row, = blocked["results"]
            assert blocked["completed"] == 0 and row["type"] == "RequirementFailed"
            assert row["executed"] and row["data"]["solidBodies"] == 1
            assert [d["document"] for d in call("doc list")] == [part]
        print("PASS postconditions preserve readings and stop subsequent writes", flush=True)
        if call("inspect geometry-analysis", dict(document=part))["utilitiesAddInLoaded"]:
            folder = args.output.resolve() / "combined"
            stale = folder / "thin" / "gtReportIndex.htm"
            stale.parent.mkdir(parents=True)
            stale.write_text("keep")
            wall = dict(document=part, mode="both", targetThicknessMm=25, thickLimitMm=45,
                        requireAddIn=True, reportPath=str(folder))
            result = call("inspect thickness", wall)
            assert result["engine"] == "utilities_addin" and result["nativeStatus"] in ("verified", "recovered")
            reports = result["utilitiesReport"]
            for mode, area in (("thin", 4800), ("thick", 2400)):
                report = reports[mode]
                assert report["passed"] and report["runStatus"] == 0 and report["mode"] == mode
                assert 1 <= len(report["attempts"]) <= 8 and not report["retryExhausted"]
                assert all(not a["passed"] and a["closeStatus"] == 0 for a in report["attempts"][:-1])
                assert report["attempts"][-1]["passed"] and report["attempts"][-1]["dataError"] is None
                assert abs(report["criticalSurfaceAreaMm2"] - area) < 0.01, report
                assert Path(report["reportEntry"]).is_file() and Path(report["reportEntry"]) != stale
            assert reports["thin"]["reportEntry"] != reports["thick"]["reportEntry"]
            assert stale.read_text() == "keep"
            blocked = folder / "blocked"
            blocked.write_text("not a directory")
            failure = call("inspect thickness", dict(wall, reportPath=str(blocked)), error=True)
            assert failure["type"] == "UtilitiesException" and not failure["utilitiesReport"]["passed"]
            assert "壁厚检查失败" in failure["error"] and not failure["utilitiesReport"]["retryExhausted"]
            assert all(len(failure["utilitiesReport"][m]["attempts"]) == 1 for m in ("thin", "thick"))
            assert blocked.read_text() == "not a directory"
            print("PASS independent native wall reports, stale output isolation and strict failure", flush=True)
        else:
            wall = dict(document=part, mode="thin", targetThicknessMm=25)
            fallback = call("inspect thickness", wall)
            assert fallback["engine"] == "brep_native" and fallback["nativeStatus"] == "unavailable"
            assert fallback["utilitiesDiagnostic"] and not fallback["utilitiesReport"]
            assert fallback["thinWallRisk"]["hasRisk"] and 0 < fallback["minThicknessMm"] < 25
            failure = call("inspect thickness", dict(wall, requireAddIn=True), error=True)
            assert failure["error"] and "Utilities" in failure["error"]
            print("SKIP native wall checks: Utilities add-in not loaded", flush=True)
            print("PASS B-rep thickness and strict rejection without Utilities", flush=True)
        capture = dict(document=part, width=640, height=480)
        valid = args.output / "plate.png"
        call("view capture", {**capture, "out": str(valid)})
        assert valid.read_bytes().startswith(b"\x89PNG\r\n\x1a\n")
        existing = args.output / "sentinel.SLDPRT"
        existing.write_bytes(b"keep this file")
        for file in (existing, valid):
            before = file.read_bytes()
            call("view capture", {**capture, "out": str(file)}, error=True)
            assert file.read_bytes() == before
        invalid = args.output / "new.SLDASM"
        call("view capture", {**capture, "out": str(invalid)}, error=True)
        assert not invalid.exists()
        print("PASS capture refuses existing targets and non-PNG extensions", flush=True)

        faces = call("view geometry", {"document": part, "kind": "faces"})["items"]
        first, second = [face["handle"] for face in faces[:2]]
        call("select select", {"document": part, "entities": [first], "mark": 4})
        for bad in (old, part):
            for append in (True, False):
                call("select select", {"document": part, "entities": [second, bad], "append": append}, error=True)
                sel = call("select select", {"document": part, "readOnly": True})
                assert sel["count"] == 1 and sel["items"][0]["mark"] == 4
                assert sel["items"][0]["entity"]["ref"] == first
        print("PASS invalid mixed selections preserve entities and marks", flush=True)
        close(part)

        start = dict(step("doc new", kind="part"), id="part")
        for bad in [dict(start), dict(start, id="PART"), dict(start, id="prev"), dict(start, id="0"),
                    {"id": "missing"}, "broken", {"cmd": "doc list", "args": []},
                    dict(step("doc list"), require={}), dict(step("doc list"), require={"items[-1]": 0}),
                    dict(step("doc list"), require={"body": {"value": 1, "absTol": -1}}),
                    dict(step("doc list"), require={"items": {"value": 1}}),
                    step("doc nonexistent"), step("doc close"), step("doc new", badKey=1),
                    step("sketch begin", document="$part.document", planeIndex="xx"),
                    step("doc save", document="$future.document"), step("doc close", document="$2.document")]:
            failure = call("batch", {"steps": [start, bad], "stopOnError": False}, error=True)
            assert failure["phase"] == "preflight" and failure["completed"] == 0 and failure["results"] == []
            assert not call("doc list")
        print("PASS duplicate, reserved, malformed and forward references cause zero writes", flush=True)

        failed = call("batch", [start, step("doc close", document="$part.unknownField")], error=True)
        assert failed["completed"] == 1 and failed["failedStep"] == "step2"
        assert len(failed["results"]) == 2
        close(failed["results"][0]["data"]["document"])
        success = call("batch", [start, step("doc close", document="$0.document", discardChanges=True)])
        assert success["completed"] == 2 and not call("doc list")
        print("PASS runtime failure preserves completed steps and numeric index references work", flush=True)

        d = call("doc new", {"kind": "part"})["document"]
        shapes = [dict(kind="rectangle", start=[x, -5], end=[x+30, 5]) for x in [-160, 130]]
        guarded = [step("sketch begin", document=d, planeIndex=0),
                   step("sketch entities", document=d, entities=shapes),
                   dict(step("sketch fully-define", document=d), require={"constrainedStatus": 3}),
                   step("sketch end", document=d),
                   step("feature extrude", document=d, sketch="$prev.feature.ref", depthMm=10)]
        blocked = call("batch", {"steps": guarded, "stopOnError": False}, error=True)
        row = blocked["results"][-1]
        assert len(blocked["results"]) == 3 and row["type"] == "RequirementFailed"
        assert row["data"]["constrainedStatus"] == 2
        call("sketch end", {"document": d})
        assert not call("view validate", {"document": d})["solidBodies"]
        close(d)
        print("PASS real under-constrained sketch stops before extrusion", flush=True)

        # The default view can cause CreateCornerRectangle to return null on SW 2026.
        # Check the actual sketch too: retrying a partial write must not duplicate edges.
        for half_width in (2, 3):
            small = call("doc new", {"kind": "part"})["document"]
            call("sketch begin", {"document": small, "planeIndex": 0})
            created = call("sketch entities", {"document": small, "entities": [
                dict(kind="rectangle", start=[-half_width, -1], end=[half_width, 1])]})
            assert len(created["entities"][0]["objects"]) == 4
            doc = next(d for d in call("doc list") if d["document"] == small)
            assert doc["activeSketch"]["segmentCount"] == 4
            call("sketch end", {"document": small})
            close(small)
        print("PASS small centered rectangles have exactly four edges", flush=True)
    finally:
        try:
            if attached:
                for doc in reversed(call("doc list")):
                    if doc["createdBySession"] and not doc["path"]:
                        close(doc["document"])
                assert not call("doc list")
        finally:
            call("daemon stop")


if __name__ == "__main__":
    main()
