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
    # Real SW 2026 Flow startup: t=3s disables main window with untitled placeholder (blockedOwner=False)
    # before the same HWND flips to blockedOwner=True with ["标题","描述","Button1"] under the countdown.
    pre_shell = dict(title="", windowClass="#32770", text=[], enabled=False, handle="0x5E0FE0", dialog=True, blockedOwner=False)
    active_shell = dict(pre_shell, blockedOwner=True, text=["标题", "描述", "Button1"])
    sw26_events = [dict(requestId=5, waitingFor="sw_flow_project",
                        status=dict(base, blockingDialogCount=0, dialogCount=1, nonBlockingDialogCount=1, windows=[main, pre_shell]))]
    for n in [7, 4, 1]:
        dlg = dict(title=f"Flow Simulation 2026 （{n} 秒后自动离开）", windowClass="#32770", text=["确定"], enabled=True,
                   handle="0x6A149E", dialog=True, blockedOwner=True)
        sw26_events.append(dict(requestId=5, waitingFor="sw_flow_project",
                                status=dict(base, blockingDialogCount=2, dialogCount=2, windows=[dlg, active_shell, main])))
    assert detect(sw26_events, calls) == {0, 1, 2, 3}
    for change in [dict(handle="0x9999"), dict(text=["未知提示"]), dict(enabled=True), dict(title="警告")]:
        bad = copy.deepcopy(sw26_events)
        bad[0]["status"]["windows"][1].update(change)
        assert not detect(bad, calls)
    bad_mid = copy.deepcopy(sw26_events)
    bad_mid[1]["status"]["windows"][1]["blockedOwner"] = False
    assert not detect(bad_mid, calls)
    print("PASS Flow countdown requires matching recovery and rejects unknown dialogs")


def test_plastics_dialogs(root):
    import copy
    import runpy
    detect = runpy.run_path(str(root / "scripts/collect-verification.py"))["plastics_dialogs"]
    main = dict(title="SOLIDWORKS Design Premium 2026 - [Sample.SLDPRT *]",windowClass="Afx:3",handle="0x42",enabled=False)
    status = dict(processId=8, connected=True, processAlive=True, isHung=False, textTruncated=False,
                  comOperationRunning=True, blockingDialogCount=0, dialogCount=0, potentiallyBlocked=True, windows=[main])
    actions = ["new","simulation-start","simulation","polymer","gate","cooling","water","mold","steel","inlet","verified"]
    transitions = [dict(step=s,elapsedMs=1200*i) for i,s in enumerate(actions)]
    dialogs = [dict(step=s,title=t,handle=h,verified=True) for s,t,h in
               [("polymer","聚合物","0x72"),("water","冷却剂","0x82"),("steel","模具","0x92")]]
    data = dict(action="prepare",document="d",stages="cfpw",processId=8,frame="0x42",transitions=transitions,dialogs=dialogs)
    calls = [dict(tool="sw_plastics_study",requestId=9,elapsedMs=13000,isError=False,
                  arguments=dict(document="d",action="prepare",gate="g",channel="ch",confirm=True),response=dict(ok=True,data=data)),
             dict(tool="sw_session_status",isError=False,response=dict(ok=True,data=dict(status,
                  potentiallyBlocked=False,windows=[dict(main,enabled=True)])))]
    dialog = dict(windowClass="#32770",title="冷却剂",handle="0x82",blockedOwner=True,dialog=True)
    events = [dict(requestId=9, waitingFor="sw_plastics_study",status=dict(status,operationElapsedMs=4200)),
              dict(requestId=9, waitingFor="sw_plastics_study",status=dict(status,operationElapsedMs=7250,
                   windows=[main,dialog],blockingDialogCount=1,dialogCount=1))]
    assert detect(events,calls)=={0,1}
    for change in [dict(title="警告"),dict(handle="0xc1"),dict(blockedOwner=False)]:
        changed=copy.deepcopy(events)
        changed[1]["status"]["windows"][1].update(change)
        assert not detect(changed,calls)
    for change in [dict(operationElapsedMs=5400),dict(textTruncated=True),dict(isHung=True),dict(processId=7)]:
        changed=copy.deepcopy(events)
        changed[0]["status"].update(change)
        assert not detect(changed,calls)
    assert not detect(events, calls[:1])
    assert not detect(events, [dict(calls[0],isError=True),calls[1]])
    assert not detect(events, [calls[0],dict(calls[1],response=dict(data=status))])
    # In SW 2026 an empty non-modal helper can coexist with the verified material window.
    for cls in ("swBalloonTip", "Internet Explorer_Hidden"):
        helper = dict(windowClass=cls, handle="0xabc", title="", text=[], enabled=True,
                      dialog=False, blocking=False, blockedOwner=False)
        changed = copy.deepcopy(events)
        changed[1]["status"]["windows"].append(helper)
        assert detect(changed, calls) == {0, 1}, cls
        for field, value in (("windowClass","unknown"),("title","warning"),("text",["OK"]),
                             ("blockedOwner",True),("dialog",True),("blocking",True),
                             ("enabled",False),("handle","0x82")):
            invalid = copy.deepcopy(changed)
            invalid[1]["status"]["windows"][-1][field] = value
            assert not detect(invalid, calls), field

    # A single delayed Windows response can only be attributed to a measured, completed
    # polymer database load. Missing timings, a real dialog, or a failed recovery must fail.
    loading = copy.deepcopy(events)
    loading[0]["status"]["isHung"] = True
    timed = copy.deepcopy(calls)
    polymer = timed[0]["response"]["data"]["dialogs"][0]
    polymer.update(waitStartMs=3700, readyMs=4400, restoredMs=4700)
    assert detect(loading, timed) == {0, 1}
    for field, value in (("waitStartMs",3500),("waitStartMs",4300),("readyMs",4100),
                         ("restoredMs",4850),("restoredMs",4350),("readyMs",None),("verified",False)):
        bad = copy.deepcopy(timed)
        bad[0]["response"]["data"]["dialogs"][0][field] = value
        assert not detect(loading, bad), field
    for change in (dict(isHung=True),dict(connected=False),dict(processId=9),dict(potentiallyBlocked=True)):
        bad = copy.deepcopy(timed)
        bad[1]["response"]["data"].update(change)
        assert not detect(loading, bad)
    bad = copy.deepcopy(loading)
    bad[0]["status"].update(dialogCount=1, blockingDialogCount=1,
                            windows=[main,dict(dialog,title="聚合物",handle="0x72")])
    assert not detect(bad, timed)
    bad = copy.deepcopy(loading)
    bad[1]["status"]["isHung"] = True
    assert not detect(bad, timed)
    long_wait = copy.deepcopy(timed)
    info = long_wait[0]["response"]["data"]
    for item in info["transitions"][4:]:
        item["elapsedMs"] += 21000
    info["dialogs"][0].update(readyMs=24000, restoredMs=25000)
    long_wait[0]["elapsedMs"] += 21000
    assert not detect(loading[:1], long_wait)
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

        target = json.loads((binary.parent / 'sw-target.json').read_text(encoding='utf-8-sig'))
        native = json.loads((root / 'scripts/native-suites.json').read_text(encoding='utf8'))
        required = json.loads((root / 'scripts/required-observations.json').read_text(encoding='utf8'))
        save("tool-schema.json", schema)
        closed = dict(closed=True, processReleased=True, remainingDocuments=0, releasedProcessId=123)
        control = dict(processId=123, binarySha256=sha, success=True, owned=True, released=True,
                       exitObserved=True, closeResult=closed)
        save('controller.json', control)
        sys.path.insert(0, str(root / 'scripts'))
        from verification_evidence import SAFETY_CHECKS, WALL_SKIP, WALL_FALLBACK, E2E_STEPS
        for cli in ('cli-safety', 'cli-e2e'):
            log = base / cli / 'run.log'
            log.parent.mkdir()
            if cli == 'cli-safety':
                checks = [dict(name=name, passed=True) for name in SAFETY_CHECKS]
                checks.insert(2, dict(name=WALL_FALLBACK, passed=True))
                lines = ['SESSION 123', 'SESSION 123', WALL_SKIP] + ['PASS ' + item['name'] for item in checks]
            else:
                checks = [dict(name=step + ' synthetic', passed=True, details=dict(processId=123)) for step in E2E_STEPS]
                lines = [json.dumps(item) for item in checks] + [f'ALL CHECKS PASSED: {len(checks)}/{len(checks)}']
            log.write_text('\n'.join(lines), encoding='utf8')
            save(cli + '/result.json', dict(processId=123, success=True, exitCode=0,
                 logSha256=hashlib.sha256(log.read_bytes()).hexdigest(), checks=checks,
                 **{k:target[k] for k in ('binarySha256', 'launcherSha256', 'appHostSha256')}))

        def call(tool, action=None, **data):
            return dict(tool=tool, requestId=1, isError=False, arguments=dict(action=action),
                        response=dict(ok=True, data=data))

        for suite in suites + ['native-' + n for n in native]:
            row = dict(binarySha256=sha, success=True, checks=[dict(passed=True) for _ in range(14)])
            calls = [call('sw_capabilities')]
            if suite != 'protocol':
                calls.append(call('sw_connect', processId=123))
                save(suite + '/session-monitor.json', [dict(phase='connected', waitingFor='sw_connect', requestId=1,
                     status=dict(connected=True, processAlive=True, processId=123))])
            if suite == 'remaining':
                calls += [call(t['name']) for t in schema['tools'] if t['name'] not in ('sw_connect', 'sw_docmgr', 'sw_bridge')]
                calls.append(call('sw_docmgr', 'status', available=False, licenseKeyConfigured=False,
                                  reason='missing_or_invalid_dm_license_key'))
                calls.extend(call('sw_bridge', action) for action in ('status', 'brep_summary', 'track_set', 'track_get',
                             'track_find', 'track_remove', 'undo_marker', 'undo_events', 'undo_step'))
                calls.append(call('sw_drawing', 'auto_probe'))
            if suite.startswith('native-'):
                row.update(case=suite[7:], actual=dict(synthetic=True), bridgeSha256=target['inspectionBridgeSha256'],
                           nativeBridgeSha256=target['nativeBridgeSha256'])
            for key, names in required.get(suite, {}).items():
                row[key] = [dict(name=name, actual=0, expected=0, tolerance=0.001, passed=True) for name in names]
            save(suite + '/result.json', dict(row, calls=calls))

        def step(folder, index):
            path = base / folder / f'{index}.step'
            path.write_text('synthetic', encoding='utf8')
            return dict(file=path.name, sha256=hashlib.sha256(path.read_bytes()).hexdigest(), passed=True,
                        geometryChecksPassed=True, strictVolumePassed=True, exactBoxPassed=True, designBoundary=dict(passed=True))

        save("occt-precision.json", dict(strictVolumePassed=True, geometryChecksPassed=True,
             independentReference=dict(passed=True), cases=[step('mechanical', i) for i in range(2)],
             parameterVariants=[dict(native=step('precision', i), precise=step('precision', i+4)) for i in range(4)],
             advancedCases=[step('advanced', i) for i in range(5)],
             guidedCases=[dict(strictVolumePassed=True, geometryChecksPassed=True, raw=step('guided', i),
                               precise=step('guided', i+7)) for i in range(7)],
             analyticVariants=[step('analytic', i) for i in range(9)]))
        save("occt-freeform.json", dict(passed=True, cases=[step('freeform', i) for i in range(14)]))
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
        def read(name):
            return json.loads((base / name).read_text(encoding="utf8"))

        def reject(changes, expected=1):
            original = {name: (base / name).read_bytes() for name in changes}
            try:
                for name, value in changes.items():
                    if value is None:
                        (base / name).unlink()
                    else:
                        save(name, value)
                # First reject a stale "passed" report, then reject a freshly generated failure.
                run("audit-release.py", 1)
                run("collect-verification.py", expected, "--output", str(base/"summary.json"))
                bad = read('summary.json')
                assert bad['fullAcceptancePassed'] is False
                run("audit-release.py", 1)
                save('summary.json', dict(bad, basicPassed=True, fullAcceptancePassed=True, failures=[]))
                run("audit-release.py", 1)
            finally:
                for name, data in original.items():
                    (base / name).write_bytes(data)
                save("summary.json", report)

        smoke = read('smoke/result.json')
        reject({'smoke/result.json': dict(smoke, checks=smoke['checks'][:13] + [dict(passed=False)], functionalSuccess=True)})
        reject({'smoke/result.json': dict(smoke, success=False, functionalSuccess=True)})
        reject({'smoke/result.json': dict(smoke, checks=[])})
        reject({'native-' + case + '/result.json': None for case in native}, 2)
        reject({'native-flow/result.json': None}, 2)
        reject({'guided/result.json': dict(read('guided/result.json'), precisionObservations=[])})
        reject({'freeform/result.json': dict(read('freeform/result.json'), geometryObservations=[])})
        reject({'mechanical/session-monitor.json': []})
        reject({'controller.json': dict(control, exitObserved=False)})
        reject({'controller.json': dict(control, closeResult=dict(closed, releasedProcessId=456))})
        reject({'cli-e2e/result.json': None})
        for stage in ('cli-e2e', 'cli-safety'):
            original = read(stage + '/result.json')
            reject({stage + '/result.json': dict(original, checks=original['checks'][:-1])})
        reject({'occt-freeform.json': None})
        reject({'guided/0.step': None})
        remaining = read('remaining/result.json')
        for omitted, rc in [(('sw_docmgr','sw_bridge'), 1), (('sw_extrude','sw_validate'), 2)]:
            calls = [c for c in remaining['calls'] if c['tool'] not in omitted]
            reject({'remaining/result.json': dict(remaining, calls=calls)}, rc)
        for name, key in [('native-inspection', 'bridgeSha256'), ('native-scanto3d', 'nativeBridgeSha256')]:
            path = name + '/result.json'
            reject({path: {**read(path), key: '0' * 64}})
        run('collect-verification.py', 0, '--output', str(base/'summary.json'), '--basic')
        assert read('summary.json')['fullAcceptancePassed'] is False
        run('audit-release.py', 1)
        save('summary.json', report)
        run('audit-release.py', 0)
        print('PASS missing, inconsistent, failed, stale and forged evidence rejected')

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
