"""复核构建输入、候选产物、观测数据和独立 STEP 报告。"""
import hashlib
import json
import math
import re
import subprocess
from collections import Counter
from pathlib import Path


# The native suites cover only these actions. A successful load cannot prove a solver ran.
ACTION_SCOPE = {
    'plastics': ('sw_plastics_study', {'load', 'read', 'results'}, {'prepare', 'mesh', 'run', 'finish'}),
    'tolerance': ('sw_tolanalyst_study', {'load', 'read', 'map', 'solve'}, set()),
    'featureworks': ('sw_featureworks', {'read', 'reconstruct'}, {'recognize'}),
    'dfm': ('sw_dfmxpress', {'status', 'load', 'drill'}, {'start', 'run', 'results', 'close'}),
    'scanto3d': ('sw_scanto3d', {'load', 'file', 'import', 'read', 'mesh', 'fit', 'export', 'surface'}, set()),
}


UNAVAILABLE = {tool: actions for tool, _, actions in ACTION_SCOPE.values()}


def rejection_valid(call):
    tool = call.get('tool')
    if tool not in UNAVAILABLE:
        return True
    action = str(call.get('arguments', {}).get('action', '')).strip().lower()
    if action not in UNAVAILABLE[tool]:
        return True
    response = call.get('response', {})
    return (call.get('isError') is True and response.get('ok') is False and
            response.get('errorCode') == 'FEATURE_NOT_IMPLEMENTED' and
            response.get('sideEffects') is False and response.get('tool') == tool and
            response.get('action') == action)


def finite_measurement(value):
    return type(value) in (int, float) and math.isfinite(value)


def verified_tolerance(args, data):
    """A successful plane projection alone does not demonstrate native evaluation."""
    if (not isinstance(data, dict) or args.get('confirm') is not True or
            data.get('nativeSolved') is not True or data.get('nativeStudyCreated') is not False or
            data.get('engine') != 'tolanalyst_minmax' or data.get('assembly') != 'toleranceanalysisminmax' or
            not data.get('engineVersion') or data.get('scope') != 'serial_plane_dimensions' or
            data.get('includesGeometricTolerances') is not False or data.get('includesFloat') is not False):
        return False
    seq, links, result = args.get('sequence'), data.get('dimensions'), data.get('result')
    if (not isinstance(seq,list) or not 2 <= len(seq) <= 32 or seq != data.get('sequence') or
            not all(isinstance(name,str) and name for name in seq) or len(set(seq)) != len(seq) or
            not isinstance(links,list) or len(links) != len(seq) or
            not isinstance(result,dict) or result.get('status') != 'Successful'):
        return False
    keys = ('minimumMm','rssMinimumMm','nominalMm','rssMaximumMm','maximumMm')
    values = [result.get(k) for k in keys]
    if (not all(map(finite_measurement,values)) or not values[0] > 0 or
            not values[0] <= values[1] <= values[3] <= values[4] or
            not all(finite_measurement(data.get(k)) for k in ('fromMm','toMm')) or
            not math.isclose(abs(data['toMm']-data['fromMm']),values[2],abs_tol=1e-5)):
        return False
    lower = upper = nominal = variance = 0
    symmetric = True
    for component, link in zip(seq,links):
        if (not isinstance(link,dict) or link.get('component') != component or not link.get('annotation') or
                not all(isinstance(link.get(k),dict) and finite_measurement(link[k].get('positionMm'))
                        for k in ('entry','exit'))):
            return False
        lo,nom,hi = (link.get(k) for k in ('lowerMm','nominalMm','upperMm'))
        delta = link['exit']['positionMm']-link['entry']['positionMm']
        if (not all(map(finite_measurement,(lo,nom,hi))) or not 0 < lo <= nom <= hi or lo == hi or
                not math.isclose(abs(delta),nom,abs_tol=1e-5)):
            return False
        positive = delta*(data['toMm']-data['fromMm']) > 0
        lower += lo if positive else -hi
        upper += hi if positive else -lo
        nominal += nom if positive else -nom
        symmetric &= abs(hi+lo-2*nom) < 1e-9
        variance += ((hi-lo)/2)**2
    if not all(math.isclose(a,b,abs_tol=1e-5) for a,b in zip((lower,nominal,upper),values[::2])):
        return False
    if symmetric and (abs(values[1]-(nominal-math.sqrt(variance)))>1e-5 or
                      abs(values[3]-(nominal+math.sqrt(variance)))>1e-5):
        return False
    for key in ('contributorsMinimum','contributorsMaximum'):
        items = result.get(key)
        if (not isinstance(items,list) or not items or
                not all(isinstance(c,dict) and c.get('component') in seq and c.get('feature') and
                        finite_measurement(c.get('percent')) and 0 < c['percent'] <= 100.0001 for c in items) or
                not math.isclose(sum(c['percent'] for c in items),100,abs_tol=.0001)):
            return False
    return True


def verified_meridian(profile):
    if not isinstance(profile,dict):
        return False
    points = profile.get('profileMm')
    volume = profile.get('volumeMm3')
    if (not isinstance(points,list) or not 3 <= len(points) <= 258 or
            not all(isinstance(p,list) and len(p)==2 and all(map(finite_measurement,p)) and p[1]>=0 for p in points) or
            not finite_measurement(volume) or volume<=0):
        return False
    integral = sum((y-x)*(r*r+r*s+s*s) for (x,r),(y,s) in zip(points,points[1:]+points[:1]))
    return math.isclose(math.pi*abs(integral)/3,volume,rel_tol=1e-7,abs_tol=1e-6)


def verified_reconstruction(args, data):
    if not isinstance(data, dict) or not all(isinstance(data.get(k), dict) for k in ('before', 'after')):
        return False
    original = data['before'].get('volumeMm3')
    rebuilt = data['after'].get('volumeMm3')
    overlap = data.get('overlapMm3')
    delta = data.get('boxDeltaMm')
    if not all(map(finite_measurement, (original, rebuilt, overlap, delta))):
        return False
    if data.get('engine') == 'brep_revolution':
        features = data.get('features')
        if (not verified_meridian(data.get('revolution')) or not isinstance(features,list) or
                len(features)!=1 or not isinstance(features[0],dict) or features[0].get('type')!='Revolution' or
                not math.isclose(data['revolution']['volumeMm3'],original,rel_tol=1e-7,abs_tol=1e-6)):
            return False
    elif data.get('engine') == 'brep_extrusion':
        cuts = data.get('revolvedCuts',[])
        if not isinstance(cuts,list) or len(cuts)>16 or not all(map(verified_meridian,cuts)):
            return False
    else:
        return False
    return (args.get('confirm') is True and
            data.get('nativeFeatureWorks') is False and data.get('verified') is True and
            bool(data.get('document')) and data['document'] != args.get('document') and bool(data.get('features')) and
            original > 0 and rebuilt > 0 and 0 < overlap <= min(original, rebuilt) and 0 <= delta <= 1e-5 and
            abs(original + rebuilt - 2*overlap) <= max(1e-6, original*1e-7))


def verified_scan_surface(args, data):
    """A preview does not establish that a native sheet was created."""
    if not isinstance(data, dict):
        return False
    finite = finite_measurement
    tol = args.get('toleranceMm')
    distance, area = data.get('maxNativeDistanceMm'), data.get('areaMm2')
    fit = data.get('fit')
    if not isinstance(fit, dict):
        return False
    bound = fit.get('meshErrorBoundMm')
    return (args.get('confirm') is True and args.get('output') == 'surface' and
            data.get('output') == 'surface' and data.get('engine') == 'scan_bicubic_bspline' and
            data.get('verified') is True and data.get('rebuild') is True and data.get('error') == 0 and
            bool(data.get('feature')) and type(data.get('samples')) is int and data['samples'] >= 16 and
            finite(tol) and tol > 0 and finite(bound) and 0 <= bound <= tol and
            finite(distance) and 0 <= distance <= tol and finite(area) and area > 0)


def action_evidence(case, calls):
    tool, required, missing = ACTION_SCOPE[case]
    passed, refused = set(), set()
    for call in calls:
        if call.get('tool') != tool:
            continue
        args = call.get('arguments', {})
        action = str(args.get('action', 'status' if case == 'dfm' else 'read')).strip().lower()
        response = call.get('response', {})
        if action in missing:
            if not rejection_valid(call):
                return None
            if args.get('confirm') is True:
                refused.add(action)
        elif call.get('isError') is False and response.get('ok') is True:
            data = response.get('data') or {}
            if case == 'tolerance' and action == 'solve' and not verified_tolerance(args,data):
                return None
            if case == 'tolerance' and action == 'map':
                if (not isinstance(data, dict) or data.get('nativeSolved') is not False or
                        data.get('nativeStudyCreated') is not False or data.get('engine') != 'dimxpert_assembly_projection' or
                        not all(finite_measurement(data.get(k)) for k in ('fromMm','toMm','signedDistanceMm')) or
                        not math.isclose(data['signedDistanceMm'],data['toMm']-data['fromMm'],abs_tol=1e-7) or
                        not isinstance(data.get('features'),list) or not data['features'] or
                        not all(isinstance(f,dict) and isinstance(f.get('faces'),list) and f['faces'] and
                            all(isinstance(p,dict) and p.get('reference') for p in f['faces']) for f in data['features'])):
                    return None
            if case == 'dfm' and action == 'drill':
                if (not isinstance(data,dict) or data.get('nativeExecuted') is not False or
                        data.get('engine') != 'brep_drilling_rules' or data.get('analysisVerified') is not False or
                        not isinstance(data.get('holes'),list) or not data['holes'] or
                        data.get('checkedSegments') != len(data['holes']) or
                        not all(isinstance(h,dict) and finite_measurement(h.get('diameterMm')) and h['diameterMm']>0
                                and finite_measurement(h.get('depthMm')) and h['depthMm']>0
                                and finite_measurement(h.get('ratio')) and math.isclose(h['depthMm']/h['diameterMm'],h['ratio'])
                                for h in data['holes'])):
                    return None
            if case == 'featureworks' and action == 'reconstruct':
                if not verified_reconstruction(args, response.get('data') or {}):
                    return None
            if case == 'scanto3d' and action == 'surface':
                if args.get('output', 'report') == 'report':
                    continue
                if not verified_scan_surface(args, response.get('data') or {}):
                    return None
            passed.add(action)
    if passed != required or refused != missing:
        return None
    return dict(tool=tool, successful=sorted(passed), notImplemented=sorted(refused))


def check_automation_sources(root):
    # Read-only session diagnostics and our own bridge dispatch are allowed.
    forbidden = re.compile(
        r'\b(?:SetCursorPos|GetCursorPos|SetForegroundWindow|SwitchToThisWindow|BringWindowToTop|'
        r'CreateDesktop(?:Ex)?[AW]?|SwitchDesktop|SetThreadDesktop|SetLayeredWindowAttributes|'
        r'SetWindowPos|ShowWindow(?:Async)?|SW_HIDE|'
        r'SendInput|keybd_event|mouse_event|SendKeys|WindowFromPoint|BitBlt|CopyFromScreen|'
        r'AccessibleObjectFromWindow|IAccessible|UIAutomation\w*|System\.Windows\.Automation|'
        r'WM_SETTEXT|WM_KEYDOWN|WM_KEYUP|WM_LBUTTONUP|WM_RBUTTONUP|SetWindowText[AW]?|PostMessage[AW]?|BM_CLICK|WM_COMMAND|WM_LBUTTONDOWN|WM_RBUTTONDOWN|pyautogui|pywinauto)\b', re.I)
    # Block instance and document hiding in product code, ad hoc helpers and tests.
    hide = re.compile(
        r'\b(?:[a-z_]\w*(?:App|Works)|app|sw|sldworks|doc|model|application)\s*\.\s*Visible\s*=\s*\$?(?:false|0)\b|'
        r'\.\s*(?:KeepInvisible|UserControlBackground)\s*=\s*\$?(?:true|1)\b|'
        r'\.\s*DocumentVisible\s*\(\s*\$?(?:false|0)\s*,|'
        r'\b(?:ProcessWindowStyle\.Hidden|WindowStyle\s+Hidden)\b.*\bSLDWORKS\b|'
        r'\bSLDWORKS(?:\.exe)?\b.*\b(?:ProcessWindowStyle\.Hidden|WindowStyle\s+Hidden)\b', re.I)
    message = re.compile(r'\bSendMessage(?:Timeout)?[AW]?\s*\(', re.I)
    allowed = {
        'src/BridgeAddin/BridgeAddin.cs': ('extern IntPtr SendMessageW(', 'SendMessageW(_dispatchHwnd, WM_BRIDGE_INVOKE,'),
        'src/SolidworksMcp/SessionStatus.cs': ('extern nint SendMessageTimeout(', 'SendMessageTimeout(child, 0x000D,'),
    }
    hits = []
    for folder in ('src', 'tests', 'scripts', 'deployment', 'skills/solidworks'):
        for path in (root / folder).rglob('*'):
            if (path.suffix.lower() not in {'.cs', '.c', '.cpp', '.py', '.ps1', '.psm1'} or
                    set(path.parts) & {'bin', 'obj'} or path.resolve() == Path(__file__).resolve()):
                continue
            for i, line in enumerate(path.read_text(encoding='utf8').splitlines(), 1):
                if forbidden.search(line) or hide.search(line) or (message.search(line) and not any(
                        marker in line for marker in allowed.get(path.relative_to(root).as_posix(), ()))):
                    hits.append(f'{path.relative_to(root)}:{i}')
    return hits


def digest(path):
    with path.open('rb') as stream:
        result = hashlib.sha256()
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            result.update(chunk)
        return result.hexdigest()


def load(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def check_build(root):
    manifest = load(root / 'artifacts/build-manifest.json')
    server = root / 'artifacts/server'
    target = load(server / 'sw-target.json')
    if manifest.get('target') != target or not manifest.get('sdk'):
        raise ValueError('构建清单和目标描述不一致')
    files = {'binarySha256': server / 'SolidworksMcp.dll', 'appHostSha256': server / 'SolidworksMcp.exe',
             'launcherSha256': root / 'artifacts/launcher/sw.exe', **{
                 name[0].lower() + name[1:] + 'Sha256': server / f'SolidworksMcp.{name}.dll'
                 for name in ('BridgeAddin', 'InspectionBridge', 'NativeBridge')}}
    for key, path in files.items():
        if not path.stat().st_size or target.get(key) != digest(path):
            raise ValueError(f'候选产物与构建清单不一致 {path.name}')
    sources = ['global.json', 'docs/tool-schema.json', 'docs/production-readiness.md',
               '.antigravity-plugin/plugin.json', 'config/mcp.json', 'README.md', 'AGENT_DEPLOYMENT.md']
    extensions = set('.cs .c .cmd .csproj .py .ps1 .txt .json .md .yaml .rc .manifest .props .targets'.split())
    for directory in ('src', 'tests', 'scripts', 'deployment', 'skills/solidworks'):
        sources.extend(p.relative_to(root).as_posix() for p in (root / directory).rglob('*')
                       if p.is_file() and p.suffix.lower() in extensions and
                       not {'bin', 'obj', '__pycache__'}.intersection(part.lower() for part in p.relative_to(root).parts))
    actual = {name: digest(root / name) for name in sorted(sources)}
    recorded = manifest['sourceSha256']
    if recorded != actual:
        changed = sorted(name for name in set(actual) | set(recorded) if actual.get(name) != recorded.get(name))
        raise ValueError('构建后输入变化，请重新构建 ' + ', '.join(changed[:10]))
    if (root / '.git').exists():
        head = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=root).decode().strip()
        dirty = bool(subprocess.check_output(['git', 'status', '--porcelain', '--untracked-files=normal'], cwd=root))
        if target.get('gitCommit') != head or target.get('gitDirty') is not dirty:
            raise ValueError('当前提交或工作区状态与构建时不符')
    return manifest


SAFETY_CHECKS = (
    'stale handle rejected after daemon restart',
    'postconditions preserve readings and stop subsequent writes',
    'capture refuses existing targets and non-PNG extensions',
    'invalid mixed selections preserve entities and marks',
    'duplicate, reserved, malformed and forward references cause zero writes',
    'runtime failure preserves completed steps and numeric index references work',
    'real under-constrained sketch stops before extrusion',
    'small centered rectangles have exactly four edges',
)
WALL_CHECK = 'independent native wall reports, stale output isolation and strict failure'
WALL_FALLBACK = 'B-rep thickness and strict rejection without Utilities'
WALL_SKIP = 'SKIP native wall checks: Utilities add-in not loaded'
E2E_STEPS = [f'{group}.{step}' for group, total in enumerate((1, 8, 4, 11, 3), 1) for step in range(1, total+1)]


def cli_log_ok(name, log, checks, pid):
    """Bind parsed assertions to the complete log and the actual SOLIDWORKS session."""
    lines = log.read_text(encoding='utf8').splitlines()
    if name == 'cli-safety':
        sessions = [line for line in lines if line.startswith('SESSION ')]
        raw = [dict(name=line[5:], passed=True) for line in lines if line.startswith('PASS ')]
        required = list(SAFETY_CHECKS)
        required.insert(2, WALL_FALLBACK if WALL_SKIP in lines else WALL_CHECK)
        return (sessions == [f'SESSION {pid}', f'SESSION {pid}'] and raw == checks
                and [row['name'] for row in raw] == required)
    raw = [json.loads(line) for line in lines if line.startswith('{')]
    done = f'ALL CHECKS PASSED: {len(E2E_STEPS)}/{len(E2E_STEPS)}'
    return (raw == checks and [row['name'].split()[0] for row in raw] == E2E_STEPS
            and raw[E2E_STEPS.index('4.2')]['details']['processId'] == pid
            and lines[-1] == done)


def observations_ok(rows, names):
    if Counter(row.get('name') for row in rows) != Counter(names):
        return False
    for row in rows:
        values = [row.get(key) for key in ('actual', 'expected', 'tolerance')]
        if not all(type(x) in (int, float) and math.isfinite(x) for x in values):
            return False
        actual, expected, tolerance = values
        if row.get('passed') is not True or abs(actual - expected) > tolerance:
            return False
    return True


def check_occt(results, precision, freeform):
    if not precision or not freeform or precision.get('independentReference', {}).get('passed') is not True:
        return False

    def accurate(row):
        return row.get('strictVolumePassed') is True and row.get('geometryChecksPassed') is True

    def matches(folder, row):
        name = row.get('file')
        if not name or Path(name).name != name or not name.lower().endswith(('.step', '.stp')):
            return False
        file = results / folder / name
        return file.is_file() and row.get('sha256') == digest(file)

    if not accurate(precision) or freeform.get('passed') is not True:
        return False
    for key, folder, count in [('cases', 'mechanical', 2), ('parameterVariants', 'precision', 4),
                               ('advancedCases', 'advanced', 5), ('guidedCases', 'guided', 7),
                               ('analyticVariants', 'analytic', 9), ('freeform', 'freeform', 14)]:
        rows = freeform.get('cases', []) if key == 'freeform' else precision.get(key, [])
        if len(rows) != count:
            return False
        seen = set()
        for row in rows:
            if key in ('guidedCases', 'parameterVariants'):
                raw = row.get('raw' if key == 'guidedCases' else 'native') or {}
                chosen = row.get('precise') or {}
                if not matches(folder, raw) or raw['file'] in seen:
                    return False
                seen.add(raw['file'])
            else:
                chosen = row
            if not matches(folder, chosen) or chosen['file'] in seen or not accurate(chosen):
                return False
            seen.add(chosen['file'])
            if key == 'guidedCases' and not accurate(row):
                return False
            if key in ('advancedCases', 'analyticVariants') and row.get('exactBoxPassed') is not True:
                return False
            if key == 'analyticVariants' and row.get('designBoundary', {}).get('passed') is not True:
                return False
            if key == 'freeform' and row.get('passed') is not True:
                return False
    return True


def plugin_evidence(calls):
    actions = {'sw_docmgr': set(), 'sw_bridge': set()}
    status = {}
    probe = False
    for call in calls:
        if call.get('isError') is not False or call.get('backgroundObservation') or call.get('response', {}).get('ok') is not True:
            continue
        tool, action = call['tool'], call.get('arguments', {}).get('action')
        if tool in actions:
            actions[tool].add(action)
        if (tool, action) == ('sw_docmgr', 'status'):
            status = call['response']['data']
        if (tool, action) == ('sw_drawing', 'auto_probe'):
            probe = True
    bridge = probe and {'status', 'brep_summary', 'track_set', 'track_get', 'track_find', 'track_remove',
                        'undo_marker', 'undo_events', 'undo_step'} <= actions['sw_bridge']
    dm = 'incomplete'
    if status.get('available') is True and {'read', 'set_property', 'delete_property'} <= actions['sw_docmgr']:
        dm = 'read_write_verified'
    elif (status.get('available') is False and status.get('licenseKeyConfigured') is False
          and status.get('reason') == 'missing_or_invalid_dm_license_key'):
        dm = 'not_tested_missing_license'
    return {'bridge': bridge, 'documentManager': dm}
