"""发布审计：绑定当前二进制、启动器、源码、实机证据、历史文件和文档链接（含页内与跨文件 #anchor）。"""
import argparse,hashlib,json,re,runpy,sys,xml.etree.ElementTree as ET
from pathlib import Path
from urllib.parse import unquote


def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()


def _strip_inline_markdown(text: str) -> str:
    text = re.sub(r'!\[([^\]]*)\]\([^)]*\)', r'\1', text)
    text = re.sub(r'\[([^\]]+)\]\([^)]*\)', r'\1', text)
    text = re.sub(r'<[^>]+>', '', text)
    text = text.replace('`', '')
    return text.strip()


def gfm_slugify(heading: str) -> str:
    """GitHub-Flavored Markdown 锚点生成规则（兼容中英文、数字与连字符）。"""
    cleaned = _strip_inline_markdown(heading).lower()
    out = []
    for ch in cleaned:
        if ch == ' ' or ch == '-':
            out.append('-')
        elif ch == '_' or ch.isalnum():
            out.append(ch)
    return ''.join(out)


def extract_markdown_anchors(path: Path) -> set[str]:
    """提取 Markdown 文档全部有效标题锚点及显式 HTML id/name 锚点（跳过代码块）。"""
    anchors: set[str] = set()
    counts: dict[str, int] = {}
    fence: tuple[str, int] | None = None
    text = path.read_text(encoding='utf8')
    for raw_line in text.splitlines():
        stripped = raw_line.lstrip()
        m_fence = re.match(r'^(`{3,}|~{3,})', stripped)
        if m_fence:
            ch = m_fence.group(1)[0]
            length = len(m_fence.group(1))
            if fence is None:
                fence = (ch, length)
            elif fence[0] == ch and length >= fence[1] and stripped[length:].strip() == '':
                fence = None
            continue
        if fence is not None:
            continue
        m_head = re.match(r'^#{1,6}\s+(.+?)\s*#*\s*$', raw_line)
        if m_head:
            base = gfm_slugify(m_head.group(1))
            if base:
                idx = counts.get(base, 0)
                counts[base] = idx + 1
                anchors.add(base if idx == 0 else f'{base}-{idx}')
        for m_id in re.finditer(r'<a\s+[^>]*(?:id|name)=["\']([^"\']+)["\']', raw_line, re.I):
            anchors.add(m_id.group(1).strip().lower())
    return anchors


def iter_markdown_links(path: Path):
    """提取 Markdown 与 HTML 链接目标（跳过代码块与行内代码）。"""
    fence: tuple[str, int] | None = None
    text = path.read_text(encoding='utf8')
    for raw_line in text.splitlines():
        stripped = raw_line.lstrip()
        m_fence = re.match(r'^(`{3,}|~{3,})', stripped)
        if m_fence:
            ch = m_fence.group(1)[0]
            length = len(m_fence.group(1))
            if fence is None:
                fence = (ch, length)
            elif fence[0] == ch and length >= fence[1] and stripped[length:].strip() == '':
                fence = None
            continue
        if fence is not None:
            continue
        no_inline_code = re.sub(r'`[^`]*`', '', raw_line)
        for m in re.finditer(r'\]\(([^)]+)\)', no_inline_code):
            raw = m.group(1).strip()
            # 去掉可选 title（如 path "title"）
            if raw.startswith('<') and '>' in raw:
                target = raw[1:raw.index('>')]
            else:
                target = raw.split()[0] if raw else ''
            if target:
                yield target
        for m in re.finditer(r'<a\s+[^>]*href=["\']([^"\']+)["\']', no_inline_code, re.I):
            target = m.group(1).strip()
            if target:
                yield target


def audit_markdown_links(root: Path, skill: Path, check) -> tuple[int, int]:
    """校验所有 Markdown 文档的相对路径链接以及页内/跨文件 #anchor。"""
    md_files = [root/'README.md', root/'CHANGELOG.md', *(root/'docs').glob('*.md'), *skill.rglob('*.md')]
    anchor_cache: dict[Path, set[str]] = {}

    def anchors_for(file_path: Path) -> set[str]:
        resolved = file_path.resolve()
        if resolved not in anchor_cache:
            anchor_cache[resolved] = extract_markdown_anchors(resolved)
        return anchor_cache[resolved]

    links = 0
    anchor_links = 0
    for path in md_files:
        rel_src = path.relative_to(root).as_posix()
        for target in iter_markdown_links(path):
            if target.startswith(('http:', 'https:', 'mailto:')):
                continue
            if target.startswith('#'):
                frag = unquote(target[1:]).strip().lower()
                check(f'文档页内锚点 {rel_src} -> {target}', bool(frag) and frag in anchors_for(path))
                anchor_links += 1
                continue
            file_part, _, frag_raw = target.partition('#')
            dest = (path.parent / unquote(file_part)).resolve()
            check(f'文档链接 {rel_src} -> {file_part}', dest.exists())
            links += 1
            if frag_raw:
                frag = unquote(frag_raw).strip().lower()
                if dest.is_file() and dest.suffix.lower() == '.md':
                    check(f'文档跨页锚点 {rel_src} -> {target}', bool(frag) and frag in anchors_for(dest))
                    anchor_links += 1
    return links, anchor_links


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--results', type=Path, help='可选实机验收结果目录（含 summary.json）；省略时执行仓库静态与产物完整性审计')
    p.add_argument('--history-root', type=Path, help='可选历史验证归档目录，包含 v0.5.0 与 v0.6.0')
    args = p.parse_args()
    root = Path(__file__).resolve().parent.parent
    skill = root / 'skills/solidworks'
    server_dll = root / 'artifacts/server/SolidworksMcp.dll'
    launcher_exe = root / 'artifacts/launcher/sw.exe'
    bridge_addin_dll = root / 'artifacts/server/SolidworksMcp.BridgeAddin.dll'
    inspection_bridge_dll = root / 'artifacts/server/SolidworksMcp.InspectionBridge.dll'
    native_bridge_dll = root / 'artifacts/server/SolidworksMcp.NativeBridge.dll'
    checks = []

    def check(name, passed, details=None):
        checks.append(dict(name=name, passed=bool(passed), details=details))
        if not passed:
            raise AssertionError(name)

    sys.path.insert(0, str(root / 'scripts'))
    from verification_evidence import check_build, check_automation_sources, load
    forbidden = check_automation_sources(root)
    check("业务与验收代码未命中禁用的界面自动化调用" + ", ".join(forbidden), not forbidden)
    build = check_build(root)
    check('候选产物为 SW 2026', build['target']['year'] == 2026)
    plugin = load(root / '.antigravity-plugin/plugin.json')
    check('插件清单名称与版本匹配', plugin.get('name') == 'solidworks' and
          plugin.get('version') == ET.parse(root / 'src/SolidworksMcp/SolidworksMcp.csproj').findtext('PropertyGroup/Version'))
    config = load(root / 'config/mcp.json')
    check('stdio 示例使用可移植路径和显式 mcp 子命令',
          config == {'mcpServers': {'solidworks': {'command': 'dotnet',
                     'args': [r'<PATH_TO_REPO>\artifacts\server\SolidworksMcp.dll', 'mcp']}}})
    for name in ('README.md', 'AGENT_DEPLOYMENT.md', 'deployment/README.md', 'docs/production-readiness.md'):
        current = (root / name).read_text(encoding='utf-8-sig').split('## 历史', 1)[0]
        check('当前基线 ' + name, 'SOLIDWORKS 2026' in current and '91 项工具' in current
              and not re.search(r'(?:当前|本次仅分发|本目录为)[^\n]{0,80}(?:70 (?:项|个)|仅分发 SOLIDWORKS 2025)', current))
    if args.results is None:
        # 独立离线审计模式：校验构建产物（含 sw.exe 启动器与三桥接 DLL）、版本与脚本哈希绑定、Schema 唯一性及全部 Markdown 链接与 #anchor
        check('发布服务端产物存在', server_dll.is_file() and server_dll.stat().st_size > 0)
        check('原生启动器产物 artifacts/launcher/sw.exe 存在', launcher_exe.is_file() and launcher_exe.stat().st_size > 0)
        check('统一常驻桥接产物 SolidworksMcp.BridgeAddin.dll 存在', bridge_addin_dll.is_file() and bridge_addin_dll.stat().st_size > 0)
        check('Inspection 桥接产物 SolidworksMcp.InspectionBridge.dll 存在', inspection_bridge_dll.is_file() and inspection_bridge_dll.stat().st_size > 0)
        check('ScanTo3D/Motion 桥接产物 SolidworksMcp.NativeBridge.dll 存在', native_bridge_dll.is_file() and native_bridge_dll.stat().st_size > 0)
        schema = json.loads((root / 'docs/tool-schema.json').read_text(encoding='utf8'))['tools']
        tools = {t['name'] for t in schema}
        check('工具 Schema 完整且唯一', len(tools) == len(schema) == 91)
        version_match = re.search(r'^  version: "([0-9]+\.[0-9]+\.[0-9]+)"$', (skill / 'SKILL.md').read_text(encoding='utf8'), re.M)
        csproj_ver = ET.parse(root / 'src/SolidworksMcp/SolidworksMcp.csproj').findtext('PropertyGroup/Version')
        deps = json.loads((root / 'artifacts/server/SolidworksMcp.deps.json').read_text(encoding='utf8'))
        check('源码、构建与 Skill 版本一致', version_match and csproj_ver == version_match[1] and f'SolidworksMcp/{csproj_ver}' in deps['libraries'])
        check('安装脚本哈希绑定', sha(skill / 'scripts/setup.ps1') in (root / 'scripts/install-remote.ps1').read_text(encoding='utf8').lower())
        links, anchor_links = audit_markdown_links(root, skill, check)
        report = dict(
            passed=True,
            mode='repo',
            version=csproj_ver,
            binarySha256=sha(server_dll),
            launcherSha256=sha(launcher_exe),
            bridgeAddinSha256=sha(bridge_addin_dll),
            inspectionBridgeSha256=sha(inspection_bridge_dll),
            nativeBridgeSha256=sha(native_bridge_dll),
            tools=len(tools),
            documentLinks=links,
            anchorLinks=anchor_links,
            checksCount=len(checks),
        )
        print(json.dumps(report, ensure_ascii=False))
        return

    results = args.results.resolve()
    report = None
    try:
        s = load(results / 'summary.json')
        collect = runpy.run_path(str(root / 'scripts/collect-verification.py'))['collect']
        rebuilt = collect(results)
        check('原始验收记录复算通过', rebuilt['fullAcceptancePassed'] is True)
        def comparable(value):
            return json.dumps({k: v for k,v in value.items() if k != 'generatedAt'}, sort_keys=True, allow_nan=False)
        check('汇总完整匹配原始记录、输入和产物', comparable(s) == comparable(rebuilt))
        check('全部准入条件满足', s['fullAcceptancePassed'] is True)
        schema = json.loads((root / 'docs/tool-schema.json').read_text(encoding='utf8'))['tools']
        tools = {t['name'] for t in schema}
        suites = json.loads((root / 'scripts/suites.json').read_text(encoding='utf8'))
        native = json.loads((root / 'scripts/native-suites.json').read_text(encoding='utf8'))
        suites.extend('native-' + case for case in native)
        check('ScanTo3D/Motion 桥接组件匹配', s.get('nativeBridgeSha256') == sha(root / 'artifacts/server/SolidworksMcp.NativeBridge.dll'))
        check('Inspection 桥接组件匹配', s.get('inspectionBridgeSha256') == sha(root / 'artifacts/server/SolidworksMcp.InspectionBridge.dll'))
        check('工具完整且唯一', len(tools) == len(schema) == s['directSuccessfulToolCount'] == s['discoveredToolCount']
              and sorted(tools) == sorted(s['directSuccessfulTools']))
        check('全部套件与版本清单一致', sorted(x['suite'] for x in s['suites']) == sorted(suites) and len(set(suites)) == len(suites))
        check('目标版本匹配', s['target'] == json.loads((root / 'artifacts/server/sw-target.json').read_text(encoding='utf-8-sig')))
        check('版本清单已绑定', {'docs/tool-schema.json', 'scripts/suites.json', 'scripts/native-suites.json'} <= s['sourceSha256'].keys())
        for entry in s['suites']:
            name = entry['suite'] + '/result.json'
            check('套件证据 ' + name, entry['functionalSuccess'] and entry['binarySha256'] == s['binarySha256']
                  and s['artifactSha256'][name] == entry['sha256'])
        check('发布二进制匹配', sha(server_dll) == s['binarySha256'])
        check('原生启动器 artifacts/launcher/sw.exe 匹配', launcher_exe.is_file() and s.get('launcherSha256') == sha(launcher_exe))
        check('统一常驻桥接 SolidworksMcp.BridgeAddin.dll 匹配', bridge_addin_dll.is_file() and s.get('bridgeAddinSha256') == sha(bridge_addin_dll))
        version = re.search(r'^  version: "([0-9]+\.[0-9]+\.[0-9]+)"$', (skill / 'SKILL.md').read_text(encoding='utf8'), re.M)
        deps = json.loads((root / 'artifacts/server/SolidworksMcp.deps.json').read_text(encoding='utf8'))
        check('验收、发布构建与 Skill 版本一致', version and s['version'] == version[1] and 'SolidworksMcp/' + s['version'] in deps['libraries'])
        paths = {p.relative_to(root).as_posix() for p in skill.rglob('*') if p.is_file() and p.suffix in ('.md', '.yaml', '.ps1')}
        check('安装脚本哈希绑定', sha(skill / 'scripts/setup.ps1') in (root / 'scripts/install-remote.ps1').read_text(encoding='utf8').lower())
        check('Skill 文件清单与验证记录一致', 'skills/solidworks/SKILL.md' in paths and
              paths == {p for p in s['sourceSha256'] if p.startswith('skills/solidworks/')})
        for name, digest in s['sourceSha256'].items():
            check('源码 ' + name, sha(root / name) == digest)
        for name, digest in s['artifactSha256'].items():
            check('实测产物 ' + name, sha(results / name) == digest)
        for hist_version in (['v0.5.0', 'v0.6.0'] if args.history_root else []):
            older = args.history_root / hist_version
            hist_report = json.loads((older / 'summary.json').read_text(encoding='utf8'))
            for name, digest in hist_report['artifactSha256'].items():
                check('历史产物保持 ' + hist_version + '/' + name, sha(older / name) == digest)
        links, anchor_links = audit_markdown_links(root, skill, check)
        check('独立新场景原始及默认 STEP 全通过', len(s['independentFreeformVerification']['cases']) == 14 and all(x['passed'] for x in s['independentFreeformVerification']['cases']))
        report = dict(
            passed=True,
            historyChecked=bool(args.history_root),
            cleanCommit=bool(s['target'].get('gitCommit') and s['target'].get('gitDirty') is False),
            pluginCoverage=s['pluginCoverage'],
            binarySha256=s['binarySha256'],
            launcherSha256=s['launcherSha256'],
            bridgeAddinSha256=s['bridgeAddinSha256'],
            sourceFiles=len(s['sourceSha256']),
            artifacts=len(s['artifactSha256']),
            documentLinks=links,
            anchorLinks=anchor_links,
            checks=checks,
        )
    except Exception as e:
        report = dict(passed=False, error=str(e), checks=checks)
        raise
    finally:
        (results / 'release-audit.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf8')
    print(json.dumps({k: v for k, v in report.items() if k != 'checks'}, ensure_ascii=False))


if __name__ == '__main__':
    main()
