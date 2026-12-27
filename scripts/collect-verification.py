"""从实际 MCP 记录生成覆盖及哈希摘要，不把已知精度失败计为通过。"""
import argparse
import datetime
import hashlib
import json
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


def main():
    p=argparse.ArgumentParser();p.add_argument('--results',type=Path,required=True)
    p.add_argument('--output',type=Path,required=True);args=p.parse_args()
    root=Path(__file__).resolve().parent.parent
    schema=json.loads((args.results/'tool-schema.json').read_text(encoding='utf-8'))
    discovered={t['name'] for t in schema['tools']}
    summaries=[];used=set();hashes=set();observations=[];geometry_observations=[]
    suites=json.loads((root/'scripts/suites.json').read_text(encoding='utf8'))
    expected=json.loads((root/'docs/tool-schema.json').read_text(encoding='utf8'))['tools']
    if (len(discovered)!=len(schema['tools']) or len(discovered)!=len(expected)
            or {t['name']:t for t in schema['tools']}!={t['name']:t for t in expected}):
        raise ValueError("运行工具与版本清单不同，请核对 docs/tool-schema.json")
    for name in suites:
        path=args.results/name/'result.json'
        result=json.loads(path.read_text(encoding='utf-8'))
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
    if hashes!={digest(binary)}:raise ValueError('各套验收必须使用同一发布二进制')
    if not used<=discovered:raise ValueError('调用集合超出 Schema')
    occt_path=args.results/'occt-precision.json'
    occt=json.loads(occt_path.read_text(encoding='utf-8')) if occt_path.exists() else None
    freeform_path=args.results/'occt-freeform.json'
    freeform=json.loads(freeform_path.read_text(encoding='utf-8')) if freeform_path.exists() else None
    functional=all(x['functionalSuccess'] for x in summaries)
    monitor=[]
    for path in sorted(args.results.glob('*/session-monitor.json')):
        monitor.extend(dict(suite=path.parent.name,**e) for e in json.loads(path.read_text(encoding='utf-8')))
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
        'sessionObservation':{'samples':len(monitor),'unexpectedDialogObservations':len(blocked),'dialogs':blocked,
            'nonBlockingDialogObservations':len(non_blocking),'nonBlockingDialogs':non_blocking,
            'note':'等待三秒后才开始轮询，不是连续 UI 录制；仅将阻塞主窗口或所属窗口的模态弹窗计入 unexpectedDialogObservations，非模态提示/介绍窗另行记录于 nonBlockingDialogs。'},
        'binarySha256':digest(binary),'suites':summaries,'precisionObservations':observations,'geometryObservations':geometry_observations,
        'independentStepVerification':occt,
        'independentFreeformVerification':freeform,
        'artifactSha256':{f.relative_to(args.results).as_posix():digest(f) for f in sorted(args.results.rglob('*'))
            if f.is_file() and f.suffix.lower() in ['.sldprt','.sldasm','.step','.png','.bmp','.json']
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
