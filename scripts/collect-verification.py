"""从实际 MCP 记录生成覆盖及哈希摘要，不把已知精度失败计为通过。"""
import argparse
import datetime
import hashlib
import json
from pathlib import Path


def digest(path):return hashlib.sha256(path.read_bytes()).hexdigest()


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
    blocked=[e for e in monitor if e['status'].get('potentiallyBlocked')]
    target=json.loads((binary.parent/'sw-target.json').read_text(encoding='utf-8-sig'))
    report={'target':target,'version':'1.0.0','generatedAt':datetime.datetime.now().astimezone().isoformat(),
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
        'sessionObservation':{'samples':len(monitor),'unexpectedDialogObservations':len(blocked),'dialogs':blocked,'note':'等待三秒后才开始轮询，不是连续 UI 录制。'},
        'binarySha256':digest(binary),'suites':summaries,'precisionObservations':observations,'geometryObservations':geometry_observations,
        'independentStepVerification':occt,
        'independentFreeformVerification':freeform,
        'artifactSha256':{f.relative_to(args.results).as_posix():digest(f) for f in sorted(args.results.rglob('*'))
            if f.is_file() and f.suffix.lower() in ['.sldprt','.sldasm','.step','.png','.bmp','.json']
            and f.name not in ['summary.json','release-audit.json']},
        'sourceSha256':{'docs/tool-schema.json':digest(root/'docs/tool-schema.json'), **{f.relative_to(root).as_posix():digest(f)
            for directory in ['src','tests','scripts'] for f in sorted((root/directory).rglob('*'))
            if f.is_file() and f.suffix in ['.cs','.csproj','.py','.ps1','.txt','.json']
            and not {'bin','obj','__pycache__'}.intersection(f.relative_to(root).parts)}}}
    args.output.parent.mkdir(parents=True,exist_ok=True)
    args.output.write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps({k:report[k] for k in ['functionalSuccess','fullAcceptancePassed','directSuccessfulToolCount','checksPassed','toolCalls','expectedErrorCalls']},ensure_ascii=False))
    if not functional:raise SystemExit(1)
    if occt and freeform and not report['fullAcceptancePassed']:raise SystemExit(2)


if __name__=='__main__':main()
