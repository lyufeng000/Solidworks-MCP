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


def main():
    root = Path(__file__).resolve().parents[1]
    test_countdown(root)
    # Inert source snippets only. Never execute the rejected examples.
    import runpy
    scan = runpy.run_path(str(root / "scripts/verification_evidence.py"))["check_automation_sources"]
    with tempfile.TemporaryDirectory() as td:
        sample = Path(td) / "src" / "dummy.cs"
        sample.parent.mkdir()
        sample.write_text("\n".join((
            "Create" + "DesktopW()", "Switch" + "Desktop()", "SetThread" + "Desktop()",
            "app." + "Visible = false", "sw." + "DocumentVisible(false, 2)",
            "frame." + "KeepInvisible = true", "SetLayered" + "WindowAttributes()",
            "bool ok = app.Visible", "component.Visible = false", "GetThreadDesktop(1)"
        )), encoding="utf8")
        assert [x.rsplit(":", 1)[1] for x in scan(Path(td))] == [str(i) for i in range(1, 8)]
    print("PASS hidden-instance and alternate-desktop source audit")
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
                raise AssertionError(cp.stderr or cp.stdout[-2000:] or f"{script} exited with {cp.returncode}")

        target = json.loads((binary.parent / 'sw-target.json').read_text(encoding='utf-8-sig'))
        native = json.loads((root / 'scripts/native-suites.json').read_text(encoding='utf8'))
        required = json.loads((root / 'scripts/required-observations.json').read_text(encoding='utf8'))
        save("tool-schema.json", schema)
        closed = dict(closed=True, processReleased=True, remainingDocuments=0, releasedProcessId=123)
        control = dict(processId=123, binarySha256=sha, success=True, owned=True, released=True,
                       exitObserved=True, closeResult=closed)
        save('controller.json', control)
        sys.path.insert(0, str(root / 'scripts'))
        from verification_evidence import ACTION_SCOPE, SAFETY_CHECKS, WALL_SKIP, WALL_FALLBACK, E2E_STEPS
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
            if suite.startswith('native-') and suite[7:] in ACTION_SCOPE:
                tool, allowed, denied = ACTION_SCOPE[suite[7:]]
                for op in sorted(allowed):
                    entry = call(tool, op)
                    if tool == 'sw_tolanalyst_study' and op == 'map':
                        entry['response']['data'].update(engine='dimxpert_assembly_projection',nativeSolved=False,
                            nativeStudyCreated=False,fromMm=1,toMm=3,signedDistanceMm=2,
                            features=[dict(faces=[dict(reference='synthetic')])])
                    if tool == 'sw_tolanalyst_study' and op == 'solve':
                        seq = ['base','other']
                        entry['arguments'].update(confirm=True,sequence=seq)
                        percent = [dict(component=name,feature='plane',percent=50) for name in seq]
                        entry['response']['data'].update(engine='tolanalyst_minmax',nativeSolved=True,
                            scope='serial_plane_dimensions',assembly='toleranceanalysisminmax',engineVersion='synthetic',
                            includesGeometricTolerances=False,includesFloat=False,nativeStudyCreated=False,
                            fromMm=0,toMm=4,sequence=seq,dimensions=[dict(component=name,annotation='size',
                                lowerMm=1.5,nominalMm=2,upperMm=2.5,entry=dict(positionMm=i*2),
                                exit=dict(positionMm=i*2+2)) for i,name in enumerate(seq)],
                            result=dict(status='Successful',minimumMm=3,maximumMm=5,nominalMm=4,
                                        rssMinimumMm=4-.5*2**.5,rssMaximumMm=4+.5*2**.5,
                                        contributorsMinimum=percent,contributorsMaximum=percent))
                    if tool == 'sw_dfmxpress' and op == 'drill':
                        entry['response']['data'].update(engine='brep_drilling_rules',analysisVerified=False,
                            nativeExecuted=False,checkedSegments=1,holes=[dict(diameterMm=2,depthMm=20,ratio=10)])
                    if tool == 'sw_featureworks' and op == 'reconstruct':
                        entry['arguments'].update(confirm=True, document='input')
                        entry['response']['data'].update(engine='brep_extrusion', verified=True, document='output',
                            nativeFeatureWorks=False, features=['synthetic'], before=dict(volumeMm3=12),
                            after=dict(volumeMm3=12), overlapMm3=12, boxDeltaMm=0)
                    if tool == 'sw_scanto3d' and op == 'surface':
                        entry['arguments'].update(confirm=True, output='surface', toleranceMm=.02)
                        entry['response']['data'].update(output='surface', verified=True, rebuild=True, error=0,
                            feature='synthetic', engine='scan_bicubic_bspline', samples=96, areaMm2=1200,
                            maxNativeDistanceMm=.001, fit=dict(meshErrorBoundMm=.01))
                    calls.append(entry)
                calls.extend(dict(tool=tool, isError=True, arguments=dict(action=op, confirm=True),
                                  response=dict(ok=False, errorCode='FEATURE_NOT_IMPLEMENTED',
                                                sideEffects=False, tool=tool, action=op)) for op in sorted(denied))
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
        for name in ("skills/solidworks/references/3d-print.md", "skills/solidworks/scripts/setup.ps1",
                     "skills/solidworks/scripts/update.ps1"):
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

        raw = 'native-plastics/result.json'
        original = read(raw)
        reject({raw: dict(original, calls=original["calls"][:-1])})
        fake = read(raw)
        fake["calls"][-1] = call("sw_plastics_study", "run")
        reject({raw: fake})
        fake = read(raw)
        fake["calls"][-1]["response"]["sideEffects"] = True
        reject({raw: fake})
        raw = 'native-featureworks/result.json'
        fake = read(raw)
        rebuild = next(row for row in fake['calls'] if row['arguments'].get('action') == 'reconstruct')
        rebuild['response']['data']['overlapMm3'] = 10
        reject({raw: fake})
        print("PASS unequal reconstructed geometry rejected")
        for case,action,key in (('tolerance','map','nativeSolved'), ('dfm','drill','nativeExecuted')):
            raw = 'native-'+case+'/result.json'
            fake = read(raw)
            operation = next(row for row in fake['calls'] if row['arguments'].get('action')==action)
            operation['response']['data'][key] = True
            reject({raw:fake})
        print("PASS independent measurements mislabeled as plugin execution rejected")
        raw = 'native-tolerance/result.json'
        for target in ('minimumMm','contributorsMaximum','rssMaximumMm'):
            fake = read(raw)
            op = next(row for row in fake['calls'] if row['arguments'].get('action')=='solve')
            op['response']['data']['result'][target] = {'contributorsMaximum': [], 'minimumMm': 2.9, 'rssMaximumMm': 4.6}[target]
            reject({raw: fake})
        print("PASS invalid native tolerance bounds, RSS and contributors rejected")
        raw = 'native-scanto3d/result.json'
        for preview in (True, False):
            fake = read(raw)
            surface = next(row for row in fake['calls'] if row['arguments'].get('action') == 'surface')
            if preview:
                surface['arguments']['output'] = 'report'
            else:
                surface['response']['data']['fit']['meshErrorBoundMm'] = .5
            reject({raw: fake})
        print("PASS preview-only or out-of-tolerance scan surfaces rejected")
        print("PASS missing rejections, unintended actions and side effects rejected")
        smoke = read('smoke/result.json')
        reject({'smoke/result.json': dict(smoke, calls=smoke["calls"] + [call("sw_plastics_study", " RUN ")])})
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
