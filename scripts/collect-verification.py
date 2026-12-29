"""从实际 MCP 记录生成覆盖及哈希摘要，不把已知精度失败计为通过。"""
import argparse
import datetime
import hashlib
import json
import re
import xml.etree.ElementTree as ET
from pathlib import Path


def digest(path):return hashlib.sha256(path.read_bytes()).hexdigest()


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
                or len(dialogs) != status.get('blockingDialogCount') or len(dialogs) != status.get('dialogCount')):
            return set()
        # SW may show one disabled, untitled add-in placeholder under the countdown.
        # Require the exact placeholder controls on the same HWND in this request.
        shells = [w for w in dialogs if w.get('enabled') is False]
        if len(shells) > 1:
            return set()
        for w in shells:
            if (not w.get('handle') or w.get('windowClass') != '#32770' or w.get('title') != ''
                    or w.get('blockedOwner') is not True or w.get('text') not in ([], ['标题', '描述', 'Button1'])):
                return set()
            placeholders.add(w['handle'])
            if w['text']:
                fingerprinted.add(w['handle'])
        dialogs = [w for w in dialogs if w.get('enabled') is not False]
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
    if [s.get("step") for s in steps] != ["new","simulation","polymer","gate","cooling","water","mold","steel","inlet","verified"]:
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
        if (not _positive_int(elapsed) or s.get("processId")!=pid or s.get("isHung") is not False or
                s.get("processAlive") is not True or s.get("comOperationRunning") is not True or s.get("textTruncated") is not False):
            return set()
        step = next((steps[j]["step"] for j in range(len(times)-1) if times[j]<=elapsed<times[j+1]),None)
        if step not in dialogs or step not in names:
            return set()
        windows = s.get("windows",[])
        mains = [w for w in windows if w.get("handle")==frame and w.get("windowClass","").startswith("Afx:")
                 and "Sample.SLDPRT" in w.get("title","") and not _is_dialog_window(w)]
        visible = [w for w in windows if w not in mains]
        if (len(mains)!=1 or len(visible)>1 or len(visible)!=s.get("dialogCount")
                or len(visible)!=s.get("blockingDialogCount") or (not visible and mains[0].get("enabled") is not False)):
            return set()
        # The frame is disabled while the add-in constructs or closes its material dialog.
        # Any surviving window must have the same handle and title verified by the CLI.
        if visible and not (visible[0].get("handle")==dialogs[step]["handle"] and
                            visible[0].get("title")==names[step] and visible[0].get("windowClass")=="#32770"
                            and visible[0].get("blockedOwner") is True):
            return set()
        matched.add(i)
    return matched


def main():
    p=argparse.ArgumentParser();p.add_argument('--results',type=Path,required=True)
    p.add_argument('--output',type=Path,required=True);args=p.parse_args()
    root=Path(__file__).resolve().parent.parent
    schema=json.loads((args.results/'tool-schema.json').read_text(encoding='utf-8'))
    discovered={t['name'] for t in schema['tools']}
    summaries=[];used=set();hashes=set();observations=[];geometry_observations=[]
    suites=json.loads((root/'scripts/suites.json').read_text(encoding='utf8'))
    native=json.loads((root/'scripts/native-suites.json').read_text(encoding='utf8'))
    if any((args.results/('native-'+case)).exists() for case in native):
        suites.extend('native-'+case for case in native)
    expected=json.loads((root/'docs/tool-schema.json').read_text(encoding='utf8'))['tools']
    if (len(discovered)!=len(schema['tools']) or len(discovered)!=len(expected)
            or {t['name']:t for t in schema['tools']}!={t['name']:t for t in expected}):
        raise ValueError("运行工具与版本清单不同，请核对 docs/tool-schema.json")
    for name in suites:
        path=args.results/name/'result.json'
        result=json.loads(path.read_text(encoding='utf-8'))
        if name.startswith('native-'):
            if result['case'] != name[7:] or not result.get('actual'):
                raise ValueError(f"{name} 缺少实测结果或专项名称不符")
            if result['case']=='inspection' and result['bridgeSha256'] != digest(root/'artifacts/server/SolidworksMcp.InspectionBridge.dll'):
                raise ValueError('Inspection 桥接组件与验收构建不一致')
            if result['case'] in ('scanto3d', 'motion') and result.get('nativeBridgeSha256') != digest(root/'artifacts/server/SolidworksMcp.NativeBridge.dll'):
                raise ValueError('ScanTo3D/Motion 桥接组件与验收构建不一致')
        calls=result['calls'];used.update(c['tool'] for c in calls if not c['isError'] and not c.get('backgroundObservation'))
        sha=result['binarySha256'];hashes.add(sha)
        try:relative=path.resolve().relative_to(root).as_posix()
        except ValueError:relative=str(path.resolve())
        summaries.append({'suite':name,'result':relative,'sha256':digest(path),'binarySha256':sha,
            'success':result['success'],'functionalSuccess':result.get('functionalSuccess',result['success']),
            'checksPassed':sum(c['passed'] for c in result['checks']),'checksTotal':len(result['checks']),
            'calls':len(calls),'expectedErrorCalls':sum(c['isError'] for c in calls),
            'checks':result['checks']})
        observations.extend(result.get('precisionObservations',[]))
        geometry_observations.extend(result.get('geometryObservations',[]))
    binary=root/'artifacts/server/SolidworksMcp.dll'
    launcher=root/'artifacts/launcher/sw.exe'
    bridge_addin=binary.with_name('SolidworksMcp.BridgeAddin.dll')
    if not launcher.is_file():raise FileNotFoundError(f'缺少原生启动器产物：{launcher}')
    if not bridge_addin.is_file():raise FileNotFoundError(f'缺少统一常驻桥接产物：{bridge_addin}')
    if hashes!={digest(binary)}:raise ValueError('各套验收必须使用同一发布二进制')
    if not used<=discovered:raise ValueError('调用集合超出 Schema')
    occt_path=args.results/'occt-precision.json'
    occt=json.loads(occt_path.read_text(encoding='utf-8')) if occt_path.exists() else None
    freeform_path=args.results/'occt-freeform.json'
    freeform=json.loads(freeform_path.read_text(encoding='utf-8')) if freeform_path.exists() else None
    functional=all(x['functionalSuccess'] for x in summaries)
    monitor=[]
    countdown=[]
    handled=[]
    for path in sorted(args.results.glob('*/session-monitor.json')):
        events = json.loads(path.read_text(encoding='utf-8'))
        expected = set()
        if path.parent.name == 'native-flow':
            calls = json.loads((path.parent/'result.json').read_text(encoding='utf-8'))['calls']
            expected = flow_startup_countdown(events, calls)
        if path.parent.name == 'native-plastics':
            calls = json.loads((path.parent/'result.json').read_text(encoding='utf-8'))['calls']
            expected = plastics_dialogs(events, calls)
        for i, event in enumerate(events):
            record = dict(suite=path.parent.name, **event)
            known = handled if path.parent.name=='native-plastics' else countdown
            (known if i in expected else monitor).append(record)
    blocked=[];non_blocking=[]
    for e in monitor:
        kind=classify_monitor_event(e)
        if kind=='blocking':blocked.append(e)
        elif kind=='non_blocking':non_blocking.append(e)
    target=json.loads((binary.parent/'sw-target.json').read_text(encoding='utf-8-sig'))
    version=ET.parse(root/'src/SolidworksMcp/SolidworksMcp.csproj').findtext('PropertyGroup/Version')
    report={'target':target,'version':version,'generatedAt':datetime.datetime.now().astimezone().isoformat(),
        'functionalSuccess':functional,'strictVolumePassed':all(x['passed'] for x in observations),
        'strictGeometryPassed':all(x['passed'] for x in geometry_observations),
        'fullAcceptancePassed':functional and used==discovered and not blocked and all(x['passed'] for x in observations)
            and all(x['passed'] for x in geometry_observations)
            and bool(occt and occt['strictVolumePassed'] and occt['geometryChecksPassed'] and len(occt.get('advancedCases',[]))==5 and len(occt.get('guidedCases',[]))==7 and len(occt.get('analyticVariants',[]))==9)
            and bool(freeform and freeform['passed'] and len(freeform['cases'])==14),
        'discoveredToolCount':len(discovered),'directSuccessfulToolCount':len(used),
        'directSuccessfulTools':sorted(used),'missingDirectTools':sorted(discovered-used),
        'checksPassed':sum(x['checksPassed'] for x in summaries),'checksTotal':sum(x['checksTotal'] for x in summaries),
        'toolCalls':sum(x['calls'] for x in summaries),'expectedErrorCalls':sum(x['expectedErrorCalls'] for x in summaries),
        'sessionObservation':{'samples':len(monitor)+len(countdown)+len(handled),
            'plasticsDialogObservations':len(handled),'plasticsDialogs':handled,'flowStartupCountdownObservations':len(countdown),'flowStartupCountdown':countdown,
            'unexpectedDialogObservations':len(blocked),'dialogs':blocked,
            'nonBlockingDialogObservations':len(non_blocking),'nonBlockingDialogs':non_blocking,
            'note':'每三秒采样。Flow 首次载入出现的倒计时必须连续递减，且同次调用成功、同一进程随后解除阻塞，方可单独计数。Plastics 仅单列已核对的算例类型、材料窗口及其禁用主窗时段，要求同一请求和进程立即恢复。其他阻塞样本均计入 unexpectedDialogObservations。'},
        'bridgeAddinSha256':digest(bridge_addin),
        'nativeBridgeSha256':digest(binary.with_name('SolidworksMcp.NativeBridge.dll')) if 'native-scanto3d' in suites else None,
        'inspectionBridgeSha256':digest(binary.with_name('SolidworksMcp.InspectionBridge.dll')) if 'native-inspection' in suites else None,
        'binarySha256':digest(binary),'launcherSha256':digest(launcher),'suites':summaries,'precisionObservations':observations,'geometryObservations':geometry_observations,
        'independentStepVerification':occt,
        'independentFreeformVerification':freeform,
        'artifactSha256':{f.relative_to(args.results).as_posix():digest(f) for f in sorted(args.results.rglob('*'))
            if f.is_file() and f.suffix.lower() in ['.sldprt','.sldasm','.slddrw','.step','.stl','.obj','.ply','.x_t','.x_b','.png','.bmp','.json','.pdf','.nc','.set','.fld','.xml','.csv','.mp4','.pg3','.mal','.prc','.bc3','.sync','.kd3','.wd3','.cd3','.cr3','.fr3','.pr3','.wr3']
            and f.name not in ['summary.json','release-audit.json']},
        'sourceSha256':{'docs/tool-schema.json':digest(root/'docs/tool-schema.json'), **{f.relative_to(root).as_posix():digest(f)
            for directory in ['src','tests','scripts','deployment','skills/solidworks'] for f in sorted((root/directory).rglob('*'))
            if f.is_file() and f.suffix in ['.cs','.c','.cmd','.csproj','.py','.ps1','.txt','.json','.md','.yaml']
            and not {'bin','obj','__pycache__'}.intersection(f.relative_to(root).parts)}}}
    args.output.parent.mkdir(parents=True,exist_ok=True)
    args.output.write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps({k:report[k] for k in ['functionalSuccess','fullAcceptancePassed','directSuccessfulToolCount','checksPassed','toolCalls','expectedErrorCalls']},ensure_ascii=False))
    if not functional:raise SystemExit(1)
    if occt and freeform and not report['fullAcceptancePassed']:raise SystemExit(2)


if __name__=='__main__':main()
