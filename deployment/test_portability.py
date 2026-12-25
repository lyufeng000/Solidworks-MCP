"""部署层集成测试；运行在分发机，仅使用独立目录及原有实机冒烟脚本。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--bundle', type=Path, required=True)
    p.add_argument('--work', type=Path, required=True)
    p.add_argument('--pwsh', type=Path, required=True)
    args = p.parse_args()
    root = Path(__file__).resolve().parent.parent
    bundle = args.bundle.resolve()
    work = args.work.resolve()
    work.mkdir(parents=True, exist_ok=False)
    checks, commands = [], []
    failed = None
    digest = lambda path: hashlib.sha256(path.read_bytes()).hexdigest()

    def check(name, passed, details=None):
        checks.append(dict(name=name, passed=bool(passed), details=details))
        print(json.dumps(checks[-1], ensure_ascii=False), flush=True)
        assert passed, name

    clean = os.environ.copy()
    clean.pop('SW_INSTALL_DIR', None)
    clean['PATH'] = str(Path(os.environ['SystemRoot']) / 'System32')
    clean['DOTNET_ROOT'] = str(work / '不存在的全局运行时')
    clean['DOTNET_ROOT_X64'] = clean['DOTNET_ROOT']
    clean['PYTHONIOENCODING'] = 'utf-8'

    def run(script, *params, env=None, expected=0):
        cp = subprocess.run([str(args.pwsh), '-NoProfile', '-File', str(script), *map(str, params)],
                            cwd=os.environ['SystemRoot'], env=env or clean,
                            capture_output=True, text=True, encoding='utf-8', timeout=120)
        commands.append(dict(script=str(script), arguments=list(map(str, params)), exitCode=cp.returncode,
                             stdout=cp.stdout, stderr=cp.stderr))
        assert (cp.returncode == 0) == (expected == 0), commands[-1]
        return json.loads(cp.stdout) if cp.stdout.strip().startswith('{') else cp.stdout

    try:
        manifest = json.loads((bundle/'distribution-manifest.json').read_text(encoding='utf-8-sig'))
        server = root/'artifacts/server/SolidworksMcp.dll'
        check('当前构建与分发 DLL 一致', digest(server) == manifest['binarySha256'])
        doctor = run(bundle/'deployment/doctor.ps1')
        check('不依赖系统 dotnet PATH 或 DOTNET_ROOT', doctor['passed'] and doctor['runtime']['privateRuntime'], doctor)
        check('SW 文件和 Interop 主版本与目标一致', all(
            int(doctor['solidworks'][field].split('.')[0])+1992 == manifest['targetYear']
            for field in ['interopVersion', 'fileVersion']))
        run(bundle/'deployment/probe.ps1')
        check('迁移目录中文、空格、& 且工作目录无关时协议成功', True, str(bundle))
        config = run(bundle/'deployment/configure.ps1')['mcpServers']['solidworks']
        check('配置直接指向迁移后本地文件', Path(config['command']) == bundle/'runtime/dotnet.exe' and Path(config['args'][0]) == bundle/'server/SolidworksMcp.dll', config)
        check('配置不包含原项目 F 盘路径', str(root).lower() not in json.dumps(config, ensure_ascii=False).lower())
        invalid = work/'空安装目录'
        invalid.mkdir()
        bad = run(bundle/'deployment/doctor.ps1', '-SwInstallDir', invalid, expected=1)
        check('错误 SW 路径返回明确失败', bad['passed'] is False and 'SLDWORKS.exe' in bad['error'])
        conflicting = clean | {'SW_INSTALL_DIR': str(invalid)}
        overridden = run(bundle/'deployment/doctor.ps1', '-SwInstallDir', doctor['solidworks']['directory'], env=conflicting)
        check('显式 SW 参数优先于错误环境变量', overridden['passed'])
        damaged = bundle/'server/SolidworksMcp.dll'
        original_bytes = damaged.read_bytes()
        try:
            damaged.write_bytes(original_bytes + b'portability-test')
            bad = run(bundle/'deployment/doctor.ps1', expected=1)
            check('损坏 DLL 在启动前被哈希拒绝', bad['passed'] is False and 'SolidworksMcp.dll' in bad['error'])
        finally:
            damaged.write_bytes(original_bytes)
        extra = bundle/'server/未列入清单.dll'
        try:
            extra.write_bytes(b'not-a-library')
            bad = run(bundle/'deployment/doctor.ps1', expected=1)
            check('运行目录多余文件被拒绝', bad['passed'] is False and '清单以外' in bad['error'])
        finally:
            assert extra.resolve().is_relative_to(bundle)
            extra.unlink()
        exported = work/'配置.json'
        run(bundle/'deployment/configure.ps1', '-OutputPath', exported)
        before = digest(exported)
        run(bundle/'deployment/configure.ps1', '-OutputPath', exported, expected=1)
        check('拒绝覆盖已有客户端配置', digest(exported) == before)
        # 私有运行时只带 NETCore 的诊断夹具，验证 WindowsDesktop 缺失能被单独识别。
        core_only = work/'缺少 Desktop 的运行时'
        core_only.mkdir()
        shutil.copy2(bundle/'runtime/dotnet.exe', core_only/'dotnet.exe')
        shutil.copytree(bundle/'runtime/host', core_only/'host')
        shutil.copytree(bundle/'runtime/shared/Microsoft.NETCore.App', core_only/'shared/Microsoft.NETCore.App')
        bad = run(bundle/'deployment/doctor.ps1', '-DotnetPath', core_only/'dotnet.exe', expected=1)
        check('仅 NETCore 不足以部署，明确拒绝', bad['passed'] is False and 'WindowsDesktop' in bad['error'])
        # 移动仅限此次独立工作目录；不移动源码、SW 安装或用户文档。
        moved = bundle.parent/'再次迁移 (终点)'
        allowed = Path(args.work).resolve().parent
        assert bundle.is_relative_to(allowed) and moved.resolve().is_relative_to(allowed)
        assert not moved.exists()
        bundle.rename(moved)
        check('旧绝对路径失效，未偷偷回退原项目', not Path(config['command']).exists())
        bundle = moved
        updated = run(bundle/'deployment/configure.ps1')['mcpServers']['solidworks']
        run(bundle/'deployment/doctor.ps1')
        run(bundle/'deployment/probe.ps1')
        check('再次移动后重新生成配置即可连接', Path(updated['command']).is_file() and str(bundle) in updated['args'][0])
        framework = work/'framework dependent'
        run(root/'deployment/export.ps1', '-Mode', 'framework-dependent', '-OutputDirectory', framework, env=os.environ.copy())
        installed_dotnet = Path(shutil.which('dotnet'))
        d = run(framework/'deployment/doctor.ps1', '-DotnetPath', installed_dotnet)
        run(framework/'deployment/probe.ps1', '-DotnetPath', installed_dotnet)
        check('精简模式使用显式 x64 Desktop Runtime 成功', d['passed'] and not d['runtime']['privateRuntime'])
        # 原实机脚本完整复用；只把其 dotnet 解析指向迁移目录的私有运行时。
        model_env = clean | updated['env']
        model_env['PATH'] = str(bundle/'runtime') + os.pathsep + clean['PATH']
        cp = subprocess.run([sys.executable, str(root/'tests/smoke.py'), '--dll', updated['args'][0], '--output', str(work/'model-smoke')],
                            cwd=os.environ['SystemRoot'], env=model_env, capture_output=True,
                            text=True, encoding='utf-8', timeout=300)
        (work/'model-smoke.log').write_text(cp.stdout+'\n'+cp.stderr, encoding='utf-8')
        assert cp.returncode == 0, cp.stdout[-5000:] + cp.stderr[-3000:]
        model = json.loads((work/'model-smoke/result.json').read_text(encoding='utf-8'))
        check('迁移服务的零件、配合、干涉、STEP 实机冒烟', model['success'], dict(checks=len(model['checks']), binarySha256=model['binarySha256']))
        part = next(c['details'] for c in model['checks'] if c['name'] == '基板体积 120000 mm³')
        check('追加绝对体积与包围盒阈值检查', abs(part['volumeMm3']-120000) <= 1e-4 and all(abs(a-b) <= 1e-7 for a,b in zip(part['exactBoxesMm'][0],[0,0,0,100,60,20])))
        interference = next(c['details'] for c in model['checks'] if c['name'] == '重叠体积 60000 mm³')
        check('追加干涉绝对体积阈值 1e-5 mm³', abs(interference['totalVolumeMm3']-60000) <= 1e-5)
        pin = ['-ProcessId', os.environ['SW_TEST_PROCESS_ID']] if os.getenv('SW_TEST_PROCESS_ID') else []
        connected = run(bundle/'deployment/probe.ps1', '-Connect', *pin)
        check('只读探测已运行 SW 会话', connected['passed'])
        check('迁移后服务与原构建仍一致', digest(server) == digest(bundle/'server/SolidworksMcp.dll') == manifest['binarySha256'])
    except BaseException as error:
        failed = repr(error)
    finally:
        report=dict(passed=failed is None and all(c['passed'] for c in checks), failure=failed,
                    checks=checks, commands=commands, actualBundlePath=str(bundle),
                    scope='同一 Windows/SW 安装上的跨盘符、路径及私有运行时迁移；未替代另一台实体电脑或其他 SW 版本验收。')
        (work/'result.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print(json.dumps({k:report[k] for k in ['passed','failure','actualBundlePath']}, ensure_ascii=False), flush=True)
    if failed:
        raise SystemExit(1)


if __name__ == '__main__':
    main()
