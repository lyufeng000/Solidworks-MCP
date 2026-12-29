"""从实际 MCP 记录生成覆盖及哈希摘要，不把已知精度失败计为通过。"""
import argparse
import datetime
import sys
import json
import re
import xml.etree.ElementTree as ET
from pathlib import Path


sys.path.insert(0, str(Path(__file__).resolve().parent))
from verification_evidence import check_build, check_occt, digest, load, observations_ok, plugin_evidence, cli_log_ok


def _is_dialog_window(window):
    return bool(window.get('dialog') or window.get('blockedOwner') or window.get('windowClass')=='#32770')


def _is_disabled_main_window(window):
    return (not _is_dialog_window(window)) and window.get('enabled') is False and bool((window.get('title') or '').strip())


def _positive_int(value):
    return isinstance(value,int) and not isinstance(value,bool) and value>0


def classify_monitor_event(event):
    """区分真正阻塞主窗口/所属窗口的模态弹窗（blocking）与非阻塞信息/介绍窗（non_blocking）。"""
    status=event.get('status') or {}
    windows=status.get('windows')
    window_list=[w for w in windows if isinstance(w,dict)] if isinstance(windows,list) else []
    dialog_windows=[w for w in window_list if _is_dialog_window(w)]
    has_blocked_owner=any(bool(w.get('blockedOwner')) for w in window_list)
    has_explicit_blocking=any(bool(w.get('blocking')) for w in window_list)
    has_disabled_main=any(_is_disabled_main_window(w) for w in window_list)
    has_disabled_non_dialog=any((not _is_dialog_window(w)) and w.get('enabled') is False for w in window_list)
    has_blocking_count=_positive_int(status.get('blockingDialogCount'))
    potentially_blocked=bool(status.get('potentiallyBlocked'))

    if (has_blocked_owner or has_explicit_blocking or has_blocking_count
            or (dialog_windows and has_disabled_non_dialog) or has_disabled_main):
        return 'blocking'

    # 兼容旧版样本：若报告 potentiallyBlocked=True，仅当窗口清单完整证明仅存在
    # blockedOwner=False 的非模态对话窗且无禁用窗口时降级为 non_blocking；否则按 fail-closed 视为 blocking。
    if potentially_blocked:
        if dialog_windows and all(w.get('blockedOwner') is False for w in dialog_windows):
            return 'non_blocking'
        return 'blocking'

    if (dialog_windows
            or _positive_int(status.get('nonBlockingDialogCount'))
            or _positive_int(status.get('dialogCount'))):
        return 'non_blocking'
    return 'none'


def flow_startup_countdown(events, calls):
    """仅标注可复核的 Flow 首次载入倒计时。保留模态属性、原始样本和恢复记录。"""
    first = next((i for i, c in enumerate(calls) if c.get('tool') == 'sw_flow_project'), None)
    if first is None or first + 1 >= len(calls):
        return set()
    call, follow = calls[first:first+2]
    request = call.get('requestId')
    if (not _positive_int(request) or call.get('arguments', {}).get('action', 'read') != 'read'
            or call.get('isError') is not False or call.get('response', {}).get('ok') is not True
            or not 0 < call.get('elapsedMs', 0) <= 30000
            or follow.get('tool') != 'sw_session_status' or follow.get('isError') is not False):
        return set()
    recovered = follow.get('response', {}).get('data') or {}
    pid = recovered.get('processId')
    if (not _positive_int(pid) or recovered.get('processAlive') is not True or recovered.get('connected') is not True
            or recovered.get('isHung') is not False or recovered.get('potentiallyBlocked') is not False
            or recovered.get('blockingDialogCount') != 0 or classify_monitor_event({'status':recovered}) == 'blocking'
            or not any(w.get('enabled') and w.get('windowClass','').startswith('Afx:') for w in recovered.get('windows', []))):
        return set()
    matched, countdown, handle = set(), [], None
    placeholders = set()
    fingerprinted = set()
    for index, event in enumerate(events):
        if event.get('requestId') != request or event.get('waitingFor') != 'sw_flow_project':
            continue
        status = event.get('status') or {}
        if (status.get('processId') != pid or status.get('isHung') is not False
                or status.get('processAlive') is not True or status.get('textTruncated') is not False
                or status.get('comOperationRunning') is not True):
            return set()
        if classify_monitor_event(event) != 'blocking':
            continue
        windows = status.get('windows', [])
        dialogs = [w for w in windows if _is_dialog_window(w)]
        disabled = [w for w in windows if w.get('enabled') is False and not _is_dialog_window(w)]
        if (len(disabled) != 1 or not disabled[0].get('windowClass','').startswith('Afx:')
                or not disabled[0].get('title','').startswith('SOLIDWORKS ')
                or len(dialogs) != status.get('dialogCount')):
            return set()
        # SW may show one disabled, untitled add-in placeholder under the countdown.
        # On SW 2026 the pre-countdown frame can disable the main window before the
        # placeholder flips blockedOwner=True; require exact HWND fingerprint later.
        shells = [w for w in dialogs if w.get('enabled') is False]
        active_dialogs = [w for w in dialogs if w.get('enabled') is not False]
        if len(shells) > 1:
            return set()
        pre_countdown_shell = (not active_dialogs and not countdown and not matched and len(shells) == 1)
        expected_blocking = sum(1 for w in dialogs if w.get('blockedOwner') is True)
        if pre_countdown_shell:
            if status.get('blockingDialogCount') != expected_blocking:
                return set()
        elif len(dialogs) != status.get('blockingDialogCount'):
            return set()
        for w in shells:
            allowed_owner = (w.get('blockedOwner') in (True, False)) if pre_countdown_shell else (w.get('blockedOwner') is True)
            allowed_text = (w.get('text') == []) if (pre_countdown_shell and not w.get('blockedOwner')) else (
                w.get('text') in ([], ['标题', '描述', 'Button1']))
            if (not w.get('handle') or w.get('windowClass') != '#32770' or w.get('title') != ''
                    or not allowed_owner or not allowed_text):
                return set()
            placeholders.add(w['handle'])
            if w['text']:
                fingerprinted.add(w['handle'])
        dialogs = active_dialogs
        if not dialogs:
            if countdown or matched:
                return set()
        elif len(dialogs) == 1:
            w = dialogs[0]
            m = re.fullmatch(r'Flow Simulation 202[56] （(10|[0-9]) 秒后自动离开）', w.get('title',''))
            if (not m or not w.get('handle') or w.get('windowClass') != '#32770'
                    or w.get('text') != ['确定'] or w.get('blockedOwner') is not True or w.get('enabled') is not True
                    or (handle and handle != w['handle'])):
                return set()
            handle = w['handle']
            countdown.append(int(m[1]))
        else:
            return set()
        matched.add(index)
    # Sometimes only the first disabled pre-splash shell is observed, before it
    # acquires any children. It must disappear for the entire countdown.
    vanished = len(matched) == len(countdown) + 1 and all(
        not any(w.get('handle') in placeholders for w in events[i]['status']['windows'])
        for i in sorted(matched)[1:])
    if len(placeholders) > 1 or (placeholders != fingerprinted and not vanished):
        return set()
    if len(countdown) < 2 or countdown[-1] > 3 or any(a <= b for a,b in zip(countdown, countdown[1:])):
        return set()
    return matched


def _empty_plastics_helper(w):
    # SOLIDWORKS can leave a non-modal balloon or browser host beside the material picker.
    # Both helper classes must be empty, enabled, non-dialog windows with no blocking flags.
    return (w.get('windowClass') in ('swBalloonTip', 'Internet Explorer_Hidden')
            and w.get('title') == '' and w.get('text') == [] and w.get('enabled') is True
            and w.get('dialog') is False and w.get('blocking') is False and w.get('blockedOwner') is False)


def _confirmed_polymer_wait(dialog, start, elapsed, end):
    # Selection and post-dialog frame recovery are verified in the native process.
    wait, ready, restored = (dialog.get(k) for k in ('waitStartMs', 'readyMs', 'restoredMs'))
    return (all(type(t) is int for t in (wait, ready, restored))
            and start <= wait < elapsed < ready <= restored <= end
            and ready - wait <= 20_000)


def plastics_dialogs(events, calls):
    """Match the native dialogs actually handled during the dedicated CFPW fixture."""
    prepared = [i for i,c in enumerate(calls) if c.get("tool")=="sw_plastics_study" and
                c.get("arguments",{}).get("action")=="prepare" and c.get("isError") is False]
    if len(prepared)!=1 or prepared[0]+1>=len(calls):
        return set()
    call, follow = calls[prepared[0]:prepared[0]+2]
    data = call.get("response",{}).get("data") or {}
    pid, frame = data.get("processId"), data.get("frame")
    request = call.get("requestId")
    args = call.get("arguments",{})
    if (not _positive_int(pid) or not _positive_int(request) or not frame or call["response"].get("ok") is not True
            or args.get("confirm") is not True or not args.get("channel") or not args.get("gate")
            or data.get("action")!="prepare" or data.get("stages")!="cfpw" or not data.get("document")
            or data["document"]!=args.get("document") or not 0<call.get("elapsedMs",0)<90000):
        return set()
    steps = data.get("transitions",[])
    if [s.get("step") for s in steps] != ["new","simulation-start","simulation","polymer","gate","cooling","water","mold","steel","inlet","verified"]:
        return set()
    times = [s.get("elapsedMs") for s in steps]
    if (not all(type(t) is int and t>=0 for t in times) or times[-1]>call["elapsedMs"]+20
            or any(a>b for a,b in zip(times,times[1:]))):
        return set()
    dialogs = {d["step"]:d for d in data.get("dialogs",[]) if d.get("verified") is True and d.get("handle")}
    names = {"simulation":"SOLIDWORKS Plastics","polymer":"聚合物","water":"冷却剂","steel":"模具"}
    if not all(k in dialogs and dialogs[k].get("title")==names[k] for k in ("polymer","water","steel")):
        return set()
    recovery = follow.get("response",{}).get("data") or {}
    if (follow.get("tool")!="sw_session_status" or follow.get("isError") is not False
            or recovery.get("processId")!=pid or recovery.get("processAlive") is not True
            or recovery.get("connected") is not True or recovery.get("isHung") is not False
            or recovery.get("potentiallyBlocked") is not False or recovery.get("blockingDialogCount")!=0
            or classify_monitor_event({"status":recovery})=="blocking"
            or not any(w.get("handle")==frame and w.get("enabled") is True for w in recovery.get("windows",[]))):
        return set()
    matched=set()
    for i,event in enumerate(events):
        if event.get("requestId")!=request or event.get("waitingFor")!="sw_plastics_study":
            continue
        if classify_monitor_event(event)!="blocking":
            continue
        s = event.get("status",{})
        elapsed = s.get("operationElapsedMs")
        if (not _positive_int(elapsed) or s.get("processId")!=pid or s.get("connected") is not True or
                s.get("processAlive") is not True or s.get("comOperationRunning") is not True or s.get("textTruncated") is not False):
            return set()
        step = next((steps[j]["step"] for j in range(len(times)-1) if times[j]<=elapsed<times[j+1]),None)
        if step not in dialogs or step not in names:
            return set()
        windows = s.get("windows",[])
        mains = [w for w in windows if w.get("handle")==frame and w.get("windowClass","").startswith("Afx:")
                 and "Sample.SLDPRT" in w.get("title","") and not _is_dialog_window(w)]
        handles = [w.get("handle") for w in windows]
        if not all(handles) or len(set(handles)) != len(handles):
            return set()
        visible = [w for w in windows if w not in mains and not _empty_plastics_helper(w)]
        if (len(mains)!=1 or len(visible)>1 or len(visible)!=s.get("dialogCount")
                or len(visible)!=s.get("blockingDialogCount") or (not visible and mains[0].get("enabled") is not False)):
            return set()
        # Only attribute a Windows busy flag to loading the *polymer database* when
        # this exact frame is disabled, no dialog is visible, the picker later opened,
        # and both the picker and the whole operation verifiably recovered.
        if s.get("isHung") is not False:
            if (s.get("isHung") is not True or s.get("potentiallyBlocked") is not True or visible
                    or step != "polymer" or mains[0].get("enabled") is not False
                    or not _confirmed_polymer_wait(dialogs[step], times[3], elapsed, times[4])):
                return set()
        # The frame is disabled while the add-in constructs or closes its material dialog.
        # Any surviving window must have the same handle and title verified by the CLI.
        if visible and not (visible[0].get("handle")==dialogs[step]["handle"] and
                            visible[0].get("title")==names[step] and visible[0].get("windowClass")=="#32770"
                            and visible[0].get("blockedOwner") is True):
            return set()
        matched.add(i)
    return matched


def collect(results, basic=False):
    results = results.resolve()
    root = Path(__file__).resolve().parents[1]
    manifest = check_build(root)
    target = manifest['target']
    suites = load(root / 'scripts/suites.json')
    native = ['native-' + case for case in load(root / 'scripts/native-suites.json')]
    if len(set(suites + native)) != 28 or len(suites) != 14 or len(native) != 14:
        raise ValueError('验收清单不完整或套件名称重复')
    required = load(root / 'scripts/required-observations.json')
    expected = load(root / 'docs/tool-schema.json')['tools']
    discovered = {t['name'] for t in expected}
    if len(discovered) != 91 or len(expected) != 91:
        raise ValueError('工具清单不完整或存在重名')
    skipped, failures, summaries, used = [], [], [], set()
    def evidence(name, relative):
        path = results / relative
        if not path.is_file():
            skipped.append(dict(suite=name, reason='缺少 ' + relative))
            return None
        return load(path)

    schema = evidence('protocol', 'tool-schema.json')
    schema_ok = bool(schema and len(schema['tools']) == len(expected)
                     and {t['name']: t for t in schema['tools']} == {t['name']: t for t in expected})
    if not schema_ok:
        failures.append('协议清单与发布 Schema 不一致或缺失')
    control = evidence('controller', 'controller.json') or {}
    pid = control.get('processId')
    close = control.get('closeResult')
    released = (control.get('released') is True and control.get('exitObserved') is True
                and isinstance(close, dict) and close.get('closed') is True and close.get('remainingDocuments') == 0
                and close.get('processReleased') is True and close.get('releasedProcessId') == pid
                and not any(close.get(k) for k in ('camRestoreWarning', 'addInWarnings', 'releaseWarning')))
    controller_ok = (_positive_int(pid) and control.get('success') is True
                     and control.get('binarySha256') == target['binarySha256']
                     and (released if control.get('owned') is True else basic and control.get('owned') is False))
    if not controller_ok:
        failures.append('受控进程身份或清理记录不完整')
    monitor, countdown, handled = [], [], []
    plugins = plugin_evidence([])
    precision, geometry = [], []
    volume_ok = geometry_ok = True
    for name in suites + native:
        relative = name + '/result.json'
        row = evidence(name, relative)
        if row is None:
            if name in required:
                volume_ok &= 'precisionObservations' not in required[name]
                geometry_ok &= 'geometryObservations' not in required[name]
            continue
        calls, checks = row.get('calls', []), row.get('checks', [])
        passed = sum(c.get('passed') is True for c in checks)
        valid = (row.get('success') is True and row.get('functionalSuccess', True) is True
                 and not row.get('failure') and row.get('binarySha256') == target['binarySha256']
                 and passed == len(checks) > 0 and bool(calls))
        for call in calls:
            if call['tool'] not in discovered or type(call.get('isError')) is not bool:
                valid = False
            if call.get('isError') is False and not call.get('backgroundObservation'):
                if call.get('response', {}).get('ok') is not True:
                    valid = False
                elif call['tool'] in discovered:
                    used.add(call['tool'])
        if name == 'remaining':
            plugins = plugin_evidence(calls)
            valid &= plugins['bridge'] and plugins['documentManager'] != 'incomplete'
        if name in native:
            valid &= row.get('case') == name[7:] and bool(row.get('actual')) and not any(
                row.get(key) for key in ('cleanupBlocked', 'cleanupFailure', 'startupRestoreFailure'))
            if name == 'native-inspection':
                valid &= row.get('bridgeSha256') == target['inspectionBridgeSha256']
            if name in ('native-scanto3d', 'native-motion'):
                valid &= row.get('nativeBridgeSha256') == target['nativeBridgeSha256']
        if name != 'protocol':
            events = evidence(name, name + '/session-monitor.json') or []
            connections = {(c.get('requestId'), c['response']['data'].get('processId')) for c in calls
                           if c['tool'] == 'sw_connect' and c.get('isError') is False and not c.get('backgroundObservation')}
            samples = {(e.get('requestId'), e['status'].get('processId')) for e in events
                       if e.get('phase') == 'connected' and e.get('waitingFor') == 'sw_connect'
                       and e.get('status', {}).get('processAlive') is True and e['status'].get('connected') is True}
            valid &= bool(connections) and connections == samples and all(
                _positive_int(req) and _positive_int(process) and (name in native or process == pid)
                for req, process in connections)
            expected_events = set()
            if name == 'native-flow':
                expected_events = flow_startup_countdown(events, calls)
            if name == 'native-plastics':
                expected_events = plastics_dialogs(events, calls)
            for i, event in enumerate(events):
                known = handled if name == 'native-plastics' else countdown
                (known if i in expected_events else monitor).append(dict(suite=name, **event))
        names = required.get(name, {})
        volumes, shapes = row.get('precisionObservations', []), row.get('geometryObservations', [])
        volume_ok &= observations_ok(volumes, names.get('precisionObservations', [])) and row.get('strictVolumePassed', True) is True
        geometry_ok &= observations_ok(shapes, names.get('geometryObservations', [])) and row.get('strictGeometryPassed', True) is True
        precision.extend(volumes)
        geometry.extend(shapes)
        if not valid:
            failures.append(name)
        summaries.append(dict(suite=name, result=relative, sha256=digest(results / relative),
                              binarySha256=row.get('binarySha256'), success=row.get('success'), functionalSuccess=valid,
                              checksPassed=passed, checksTotal=len(checks), calls=len(calls),
                              expectedErrorCalls=sum(c.get('isError') is True for c in calls), checks=checks))
    blocked = [e for e in monitor if classify_monitor_event(e) == 'blocking']
    if blocked:
        failures.append('存在未确认恢复的窗口阻塞记录 ' + ', '.join(sorted({e['suite'] for e in blocked})))
    non_blocking = [e for e in monitor if classify_monitor_event(e) == 'non_blocking']
    present = {x['suite'] for x in summaries}
    cli = {}
    for name in ('cli-safety', 'cli-e2e'):
        row = evidence(name, name + '/result.json')
        if row is None:
            continue
        cli[name] = row
        if not (row.get('processId') == pid and type(row.get('exitCode')) is int and row['exitCode'] == 0
                and row.get('success') is True and row.get('checks') and all(x.get('passed') is True for x in row['checks'])
                and all(row.get(key) == target[key] for key in ('binarySha256', 'launcherSha256', 'appHostSha256'))
                and row.get('logSha256') == digest(results / name / 'run.log')
                and cli_log_ok(name, results / name / 'run.log', row['checks'], pid)):
            failures.append(name)
    occt = evidence('occt-precision', 'occt-precision.json')
    freeform = evidence('occt-freeform', 'occt-freeform.json')
    independent = check_occt(results, occt, freeform)
    if (occt is not None or freeform is not None) and not independent:
        failures.append('OCCT 独立 STEP 复核未通过或不完整')
    functional = (not failures and set(suites) <= present and len(cli) == 2 and not blocked and bool(monitor))
    strict_volume = bool(precision) and volume_ok
    strict_geometry = bool(geometry) and geometry_ok
    basic_passed = functional and strict_volume and strict_geometry
    full = (not basic and basic_passed and not skipped and set(native) <= present and independent
            and used == discovered and target['year'] == 2026 and control.get('owned') is True)
    version = ET.parse(root / 'src/SolidworksMcp/SolidworksMcp.csproj').findtext('PropertyGroup/Version')
    report = {'target': target, 'version': version, 'mode': 'basic' if basic else 'full',
        'generatedAt': datetime.datetime.now().astimezone().isoformat(),
        'basicPassed': basic_passed, 'fullAcceptancePassed': full, 'functionalSuccess': functional,
        'strictVolumePassed': strict_volume, 'strictGeometryPassed': strict_geometry,
        'skipped': skipped, 'failures': failures, 'pluginCoverage': plugins, 'cli': cli, 'controller': control,
        'independentChecksPassed': independent, 'independentStepVerification': occt,
        'independentFreeformVerification': freeform, 'suites': summaries,
        'precisionObservations': precision, 'geometryObservations': geometry,
        'discoveredToolCount': len(discovered), 'directSuccessfulToolCount': len(used),
        'directSuccessfulTools': sorted(used), 'missingDirectTools': sorted(discovered-used),
        'checksPassed': sum(x['checksPassed'] for x in summaries), 'checksTotal': sum(x['checksTotal'] for x in summaries),
        'toolCalls': sum(x['calls'] for x in summaries), 'expectedErrorCalls': sum(x['expectedErrorCalls'] for x in summaries),
        'sessionObservation': {'samples': len(monitor)+len(countdown)+len(handled),
            'plasticsDialogObservations': len(handled), 'plasticsDialogs': handled,
            'plasticsPolymerBusySamples': sum(e['status']['isHung'] is True for e in handled),
            'flowStartupCountdownObservations': len(countdown), 'flowStartupCountdown': countdown,
            'unexpectedDialogObservations': len(blocked), 'dialogs': blocked,
            'nonBlockingDialogObservations': len(non_blocking), 'nonBlockingDialogs': non_blocking},
        'buildManifestSha256': digest(root / 'artifacts/build-manifest.json'),
        'sourceSha256': manifest['sourceSha256'], **{k:v for k,v in target.items() if k.endswith('Sha256')},
        'artifactSha256': {f.relative_to(results).as_posix(): digest(f) for f in sorted(results.rglob('*'))
                           if f.is_file() and f.relative_to(results).as_posix() not in ('summary.json', 'release-audit.json')}}
    return report


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--results', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True)
    p.add_argument('--basic', action='store_true', help='仅判定基础验收，不授予完整验收通过')
    args = p.parse_args()
    if args.output.resolve().is_relative_to(args.results.resolve()) and args.output.resolve() != (args.results / 'summary.json').resolve():
        p.error('结果目录内只允许写入 summary.json')
    try:
        report = collect(args.results, args.basic)
    except Exception as exc:
        report = dict(basicPassed=False, fullAcceptancePassed=False, failures=[repr(exc)])
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    keys = ['basicPassed', 'fullAcceptancePassed', 'directSuccessfulToolCount', 'checksPassed', 'missingDirectTools', 'skipped', 'failures']
    print(json.dumps({key: report.get(key) for key in keys}, ensure_ascii=False))
    if not report['basicPassed']:
        raise SystemExit(1)
    if not args.basic and not report['fullAcceptancePassed']:
        raise SystemExit(2)


if __name__ == '__main__':
    main()
