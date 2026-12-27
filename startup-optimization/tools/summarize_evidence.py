"""只读复算启动优化历史证据；可选核对本机 DLL，不启动或修改 SOLIDWORKS。"""
import argparse
import datetime
import hashlib
import json
from pathlib import Path
import statistics


def sha(data):
    return hashlib.sha256(data).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--sw-install-dir', type=Path)
    parser.add_argument('--output', type=Path)
    args = parser.parse_args()
    root = Path(__file__).resolve().parent.parent
    evidence = root/'evidence'

    def read(name):
        return json.loads((evidence/name).read_text(encoding='utf-8-sig'))

    def event(name, event_name):
        rows = read(name)['normalized_result']['messages']
        return next(row['payload'] for row in rows if row.get('payload', {}).get('event') == event_name)

    origin = read('origin-manifest.json')
    source_checks = {x['file']: sha((root/x['file']).read_bytes()) == x['sha256'] for x in origin['files']}
    groups = {}
    modules = []
    for group, count in [('original', 2), ('optimized', 3)]:
        rows = [read(f'clean-{group}-{i}.json') for i in range(1, count+1)]
        values = [row['main_window_ms'] for row in rows]
        modules.extend(row['final_modules'] for row in rows)
        groups[group] = dict(samplesMs=values, count=len(values), medianMs=statistics.median(values),
                             meanMs=statistics.mean(values), minMs=min(values), maxMs=max(values))
    toolbar = event('toolbar-baseline-1.json', 'toolbar_snapshot')['items']
    final_toolbar = event('two-patches-validation.json', 'toolbar_snapshot')['items']
    original_pixels = event('verify-baseline-1.json', 'pixel_verification')['items']
    final_pixels = event('two-patches-validation.json', 'pixel_verification')['items']
    rejected = {}
    for name in ['installed-validation-evidence.json', 'installed-validation-late.json', 'installed-validation-v2.json']:
        candidate = event(name, 'toolbar_snapshot')['items']
        assert len(candidate) == len(toolbar)
        differences = []
        for ti, (a, b) in enumerate(zip(toolbar, candidate)):
            assert len(a['buttons']) == len(b['buttons'])
            for bi, (x, y) in enumerate(zip(a['buttons'], b['buttons'])):
                for key in set(x) | set(y):
                    if x.get(key) != y.get(key):
                        differences.append(dict(toolbar=ti, button=bi, field=key, before=x.get(key), after=y.get(key)))
        rejected[name] = dict(fieldDifferences=len(differences), allDifferencesAreRectangles=all(x['field']=='rect' for x in differences), examples=differences[:2])
    installed = []
    if args.sw_install_dir:
        records = json.loads((root/'tools/solidworks_ui_patch.json').read_text(encoding='utf-8'))
        for record in records:
            current = (args.sw_install_dir/record['name']).read_bytes()
            digest = sha(current)
            state = 'original' if digest == record['original_sha256'] else 'patched' if digest == record['patched_sha256'] else 'unknown'
            original = bytearray(current)
            if state == 'patched':
                for change in record['changes']:
                    offset = change['offset']; before = bytes.fromhex(change['before']); after = bytes.fromhex(change['after'])
                    assert len(before) == len(after) and current[offset:offset+len(after)] == after
                    original[offset:offset+len(before)] = before
            updated = bytearray(original)
            if state != 'unknown':
                for change in record['changes']:
                    offset = change['offset']; before = bytes.fromhex(change['before']); after = bytes.fromhex(change['after'])
                    assert original[offset:offset+len(before)] == before
                    updated[offset:offset+len(after)] = after
            installed.append(dict(file=record['name'], sha256=digest, state=state,
                                  inMemoryRoundTripPassed=state!='unknown' and sha(original)==record['original_sha256'] and sha(updated)==record['patched_sha256']))
        xt = sha((args.sw_install_dir/'sldxtkitu.dll').read_bytes())
        installed.append(dict(file='sldxtkitu.dll', sha256=xt, withdrawnPatchAbsent=xt=='e004a0a3febd0593f456964b9d490e1eae4eb143dcd0ab039d3f1adbadd445f8'))
    checks = {
        'archivedFilesUnchanged': all(source_checks.values()),
        'moduleListsEqual': all(x == modules[0] for x in modules),
        'moduleCount473': all(len(x) == 473 for x in modules),
        'toolbarSnapshotsEqual': toolbar == final_toolbar,
        'pixelRecordsEqual': original_pixels == final_pixels,
        'pixelDrawFailuresZero': all(x['failures'] == 0 for x in final_pixels),
        'withdrawnNativeExperimentsDiffer': all(x['fieldDifferences']==217 and x['allDifferencesAreRectangles'] for x in rejected.values()),
        'optionalInstalledFilesMatchKnownStates': all(x.get('inMemoryRoundTripPassed', x.get('withdrawnPatchAbsent', False)) for x in installed),
    }
    report = dict(passed=all(checks.values()), generatedAt=datetime.datetime.now(datetime.timezone(datetime.timedelta(hours=8))).isoformat(),
                  scope='仅复算历史证据和可选只读文件哈希，不是新的启动计时或写盘测试。',
                  twoSecondStartupAchieved=False, timingEndpoint='进程创建至主窗口标题/句柄首次可见；不是全部功能就绪。',
                  checks=checks, cleanTiming=groups,
                  medianReductionPercent=100*(groups['original']['medianMs']-groups['optimized']['medianMs'])/groups['original']['medianMs'],
                  modules=dict(count=len(modules[0]), namesSha256=sha('\n'.join(modules[0]).encode())),
                  ui=dict(toolbars=len(toolbar),buttons=sum(x['n'] for x in toolbar),icons=sum(x['count'] for x in final_pixels)),
                  rejectedExperiments=rejected, installedReadOnly=installed, archivedFileChecks=source_checks)
    text = json.dumps(report, ensure_ascii=False, indent=2)
    if args.output:
        with args.output.open('x', encoding='utf-8') as f:
            f.write(text)
    print(text)
    if not report['passed']:
        raise SystemExit(1)


if __name__ == '__main__':
    main()
