"""Offline checks of the release gate. Temporary synthetic data is never release evidence."""
import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path


def test_countdown(root):
    import copy
    import runpy
    detect = runpy.run_path(str(root / "scripts/collect-verification.py"))["flow_startup_countdown"]
    main = dict(title="SOLIDWORKS Design Premium 2026", enabled=False, windowClass="Afx:1")
    base = dict(processId=8, connected=True, processAlive=True, isHung=False, textTruncated=False,
                comOperationRunning=True, blockingDialogCount=1, dialogCount=1, potentiallyBlocked=True)
    calls = [dict(tool="sw_flow_project", requestId=5, arguments={}, response={"ok":True}, isError=False, elapsedMs=14500),
             dict(tool="sw_session_status", isError=False, response=dict(data=dict(base, potentiallyBlocked=False,
                  blockingDialogCount=0, dialogCount=0, windows=[dict(main, enabled=True)])))]
    events = [dict(requestId=5, waitingFor="sw_flow_project", status=dict(base, blockingDialogCount=0, dialogCount=0, windows=[main]))]
    for n in [6,3,0]:
        dlg = dict(title=f"Flow Simulation 2026 （{n} 秒后自动离开）", windowClass="#32770", text=["确定"], enabled=True,
                   handle="0x12", dialog=True, blockedOwner=True)
        events.append(dict(requestId=5, waitingFor="sw_flow_project", status=dict(base, windows=[main,dlg])))
    assert detect(events, calls) == {0,1,2,3}
    assert not detect(events, calls[:1]) and not detect(events[:2], calls)
    for changed in [dict(title="Flow Simulation 未知警告"),dict(text=["确定","取消"]),dict(handle="0x13")]:
        altered = copy.deepcopy(events)
        altered[2]["status"]["windows"][1].update(changed)
        assert not detect(altered, calls)
    for changed in [dict(isHung=True),dict(processId=7),dict(potentiallyBlocked=True)]:
        altered = copy.deepcopy(calls)
        altered[1]["response"]["data"].update(changed)
        assert not detect(events, altered)
    assert not detect(events, [dict(calls[0], isError=True), calls[1]])
    print("PASS Flow countdown requires matching recovery and rejects unknown dialogs")


def test_plastics_dialogs(root):
    import copy
    import runpy
    detect = runpy.run_path(str(root / "scripts/collect-verification.py"))["plastics_dialogs"]
    main = dict(title="SOLIDWORKS Design Premium 2026 - [Sample.SLDPRT *]",windowClass="Afx:3",handle="0x42",enabled=False)
    status = dict(processId=8, connected=True, processAlive=True, isHung=False, textTruncated=False,
                  comOperationRunning=True, blockingDialogCount=0, dialogCount=0, potentiallyBlocked=True, windows=[main])
    actions = ["new","simulation","polymer","gate","cooling","water","mold","steel","inlet","verified"]
    transitions = [dict(step=s,elapsedMs=1200*i) for i,s in enumerate(actions)]
    dialogs = [dict(step=s,title=t,handle=h,verified=True) for s,t,h in
               [("polymer","聚合物","0x72"),("water","冷却剂","0x82"),("steel","模具","0x92")]]
    data = dict(action="prepare",document="d",stages="cfpw",processId=8,frame="0x42",transitions=transitions,dialogs=dialogs)
    calls = [dict(tool="sw_plastics_study",requestId=9,elapsedMs=11000,isError=False,
                  arguments=dict(document="d",action="prepare",gate="g",channel="ch",confirm=True),response=dict(ok=True,data=data)),
             dict(tool="sw_session_status",isError=False,response=dict(ok=True,data=dict(status,
                  potentiallyBlocked=False,windows=[dict(main,enabled=True)])))]
    dialog = dict(windowClass="#32770",title="冷却剂",handle="0x82",blockedOwner=True,dialog=True)
    events = [dict(requestId=9, waitingFor="sw_plastics_study",status=dict(status,operationElapsedMs=3000)),
              dict(requestId=9, waitingFor="sw_plastics_study",status=dict(status,operationElapsedMs=6050,
                   windows=[main,dialog],blockingDialogCount=1,dialogCount=1))]
    assert detect(events,calls)=={0,1}
    for change in [dict(title="警告"),dict(handle="0xc1"),dict(blockedOwner=False)]:
        changed=copy.deepcopy(events)
        changed[1]["status"]["windows"][1].update(change)
        assert not detect(changed,calls)
    for change in [dict(operationElapsedMs=4200),dict(textTruncated=True),dict(isHung=True),dict(processId=7)]:
        changed=copy.deepcopy(events)
        changed[0]["status"].update(change)
        assert not detect(changed,calls)
    assert not detect(events, calls[:1])
    assert not detect(events, [dict(calls[0],isError=True),calls[1]])
    assert not detect(events, [calls[0],dict(calls[1],response=dict(data=status))])
    dialogs[0]["verified"]=False
    assert not detect(events,calls)
    print("PASS native Plastics monitor requires identified UI actions and recovery")


def main():
    root = Path(__file__).resolve().parents[1]
    test_countdown(root)
    test_plastics_dialogs(root)
    binary = root / "artifacts/server/SolidworksMcp.dll"
    sha = hashlib.sha256(binary.read_bytes()).hexdigest()
    schema = json.loads((root / "docs/tool-schema.json").read_text(encoding="utf8"))
    suites = json.loads((root / "scripts/suites.json").read_text(encoding="utf8"))
    with tempfile.TemporaryDirectory() as directory:
        base = Path(directory)

        def save(name, data):
            path = base / name
            path.parent.mkdir(exist_ok=True, parents=True)
            path.write_text(json.dumps(data), encoding="utf8")

        def run(script, expected, *args):
            cp = subprocess.run([sys.executable, str(root / "scripts" / script), "--results", str(base), *args],
                                capture_output=True, text=True, encoding="utf8", errors="replace")
            if cp.returncode != expected:
                raise AssertionError(cp.stderr)

        save("tool-schema.json", schema)
        for idx, suite in enumerate(suites):
            calls = [{"tool":t["name"], "isError":False} for t in schema["tools"][idx::len(suites)]]
            save(f"{suite}/result.json", dict(binarySha256=sha, calls=calls, success=True, checks=[dict(passed=True)]))
        cases = lambda n: [dict(passed=True)] * n
        save("occt-precision.json", dict(strictVolumePassed=True, geometryChecksPassed=True,
             advancedCases=cases(5), guidedCases=cases(7), analyticVariants=cases(9)))
        save("occt-freeform.json", dict(passed=True, cases=cases(14)))
        run("collect-verification.py", 0, "--output", str(base/"summary.json"))
        run("audit-release.py", 0)
        report = json.loads((base/"summary.json").read_text(encoding="utf8"))
        print("PASS synthetic release gate", len(schema["tools"]), len(suites))
        save("summary.json", dict(report, version="0.0.0"))
        run("audit-release.py", 1)
        print("PASS inconsistent product version rejected")
        save("summary.json", dict(report, launcherSha256="0"*64))
        run("audit-release.py", 1)
        print("PASS mismatched launcher sw.exe hash rejected")
        save("summary.json", dict(report, bridgeAddinSha256="0"*64))
        run("audit-release.py", 1)
        print("PASS mismatched BridgeAddin hash rejected")
        save("summary.json", report)
        for name in ("skills/solidworks/references/3d-print.md", "skills/solidworks/scripts/setup.ps1"):
            actual = report["sourceSha256"].pop(name)
            save("summary.json", report)
            run("audit-release.py", 1)
            report["sourceSha256"][name] = "0"*64
            save("summary.json", report)
            run("audit-release.py", 1)
            report["sourceSha256"][name] = actual
        print("PASS missing or modified Skill rejected")
        for key in ["directSuccessfulTools", "suites"]:
            original = report[key][0]
            report[key][0] = report[key][-1]
            save("summary.json",report)
            run("audit-release.py", 1)
            report[key][0] = original
            print("PASS duplicate rejected",key)
        save("summary.json",report)
        # The native suites form one set on SW 2026. All three bridge DLLs must exist; partial or mismatched evidence cannot pass.
        bridge = binary.with_name("SolidworksMcp.InspectionBridge.dll")
        scan_bridge = binary.with_name("SolidworksMcp.NativeBridge.dll")
        unified_bridge = binary.with_name("SolidworksMcp.BridgeAddin.dll")
        assert bridge.is_file(), f"Missing required bridge DLL: {bridge}"
        assert scan_bridge.is_file(), f"Missing required bridge DLL: {scan_bridge}"
        assert unified_bridge.is_file(), f"Missing required bridge DLL: {unified_bridge}"
        native = json.loads((root / "scripts/native-suites.json").read_text(encoding="utf8"))
        actual = hashlib.sha256(bridge.read_bytes()).hexdigest()
        scan_sha = hashlib.sha256(scan_bridge.read_bytes()).hexdigest()
        for index, case in enumerate(native):
            row = dict(case=case, actual={"synthetic": True}, binarySha256=sha, bridgeSha256=actual, nativeBridgeSha256=scan_sha,
                       calls=[], success=True, checks=[dict(passed=True)])
            save(f"native-{case}/result.json", row)
            if index == 0:
                run("collect-verification.py", 1, "--output", str(base/"incomplete.json"))
                print("PASS incomplete native evidence rejected")
        run("collect-verification.py", 0, "--output", str(base/"summary.json"))
        run("audit-release.py", 0)
        extended = json.loads((base/"summary.json").read_text(encoding="utf8"))
        assert len(extended["suites"]) == len(native) + len(suites)
        print("PASS extended native suite collection")
        save("summary.json", dict(extended, nativeBridgeSha256="0"*64))
        run("audit-release.py", 1)
        print("PASS mismatched ScanTo3D component rejected")
        save("summary.json", dict(extended, inspectionBridgeSha256="0"*64))
        run("audit-release.py", 1)
        save("summary.json", extended)
        print("PASS mismatched Inspection component rejected")
        save(suites[0]+"/result.json",{})
        run("audit-release.py",1)
        print("PASS modified artifact rejected")

    # Standalone repo audit mode + broken #anchor rejection test
    cp_repo = subprocess.run([sys.executable, str(root / "scripts" / "audit-release.py")],
                             capture_output=True, text=True, encoding="utf8", errors="replace")
    assert cp_repo.returncode == 0, cp_repo.stderr
    print("PASS standalone repo audit-release.py passed")

    import runpy
    audit_mod = runpy.run_path(str(root / "scripts/audit-release.py"))
    with tempfile.TemporaryDirectory() as td:
        tmp_root = Path(td)
        (tmp_root / "docs").mkdir()
        (tmp_root / "skills/solidworks").mkdir(parents=True)
        (tmp_root / "CHANGELOG.md").write_text("# Changelog\n", encoding="utf8")
        (tmp_root / "README.md").write_text("# 标题\n\n[ok](#标题)\n[bad](#不存在的锚点)\n", encoding="utf8")
        failed_anchor = False
        try:
            def _chk(name, ok):
                if not ok:
                    raise AssertionError(name)
            audit_mod["audit_markdown_links"](tmp_root, tmp_root / "skills/solidworks", _chk)
        except AssertionError as ex:
            failed_anchor = "#不存在的锚点" in str(ex)
        assert failed_anchor, "Broken #anchor must be rejected by audit_markdown_links"
    print("PASS broken markdown #anchor rejected")


if __name__ == "__main__":
    main()
