"""在独立空实例中运行常规与 CLI 套件。仅释放本轮启动的 SOLIDWORKS。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import uuid

from flow_native import list_sw_pids, resolve_pwsh, wait_pid_exit
from mcp_client import Client

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / 'scripts'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def save(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding='utf8')


def cli_stage(name, dll, output, pid, env):
    folder = output / name
    folder.mkdir()
    launcher = ROOT / 'artifacts/launcher/sw.exe'
    apphost = dll.with_suffix('.exe')
    row = dict(processId=pid, binarySha256=sha(dll), appHostSha256=sha(apphost), launcherSha256=sha(launcher),
               success=False, exitCode=None, checks=[])
    log = folder / 'run.log'
    try:
        with tempfile.TemporaryDirectory(prefix='sw-candidate-') as tmp:
            base = Path(tmp)
            exe = base / 'sw.exe'
            shutil.copy2(launcher, exe)
            if sha(exe) != row['launcherSha256']:
                raise RuntimeError('暂存的启动器不一致')
            cfg_lines = [
                f'APP_DIR={ROOT}',
                f'SERVER_DIR={dll.parent}',
                f'TARGET_DLL={dll}',
                f'TARGET_EXE={apphost}',
            ]
            if env.get('SW_INSTALL_DIR'):
                cfg_lines.append(f'SW_INSTALL_DIR={env["SW_INSTALL_DIR"]}')
            (base / 'sw.cfg').write_text('\n'.join(cfg_lines) + '\n', encoding='utf8')
            child = dict(env, SW_TEST_CLI=str(exe), SW_TEST_SKILL=str(base / 'solidworks'),
                         SW_CLI_PIPE='sw-test-' + uuid.uuid4().hex)
            args = [sys.executable, str(ROOT / 'tests' / (name.replace('-', '_') + '.py'))]
            if name == 'cli-safety':
                args += ['--exe', str(exe), '--output', str(folder / 'files')]
            else:
                args += ['--temp-dir', str(base / 'models')]
            with log.open('wb') as stream:
                done = subprocess.run(args, env=child, cwd=base, stdout=stream, stderr=subprocess.STDOUT)
            row['exitCode'] = done.returncode
            row['logSha256'] = sha(log)
            for line in log.read_text(encoding='utf8', errors='replace').splitlines():
                if name == 'cli-safety' and line.startswith('PASS '):
                    row['checks'].append(dict(name=line[5:], passed=True))
                elif name == 'cli-e2e' and line.startswith('{'):
                    item = json.loads(line)
                    if 'passed' in item:
                        row['checks'].append(item)
            if done.returncode or not row['checks'] or any(c['passed'] is not True for c in row['checks']):
                raise RuntimeError(f'{name} 未通过，查看 {log}')
        row['success'] = True
    finally:
        save(folder / 'result.json', row)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--dll', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    dll, output = args.dll.resolve(), args.output.resolve()
    pwsh = resolve_pwsh()
    external = os.getenv('SW_TEST_PROCESS_ID')
    if not __debug__ or (not external and list_sw_pids(pwsh)):
        raise RuntimeError('需要启用 Python 断言，关闭其他 SOLIDWORKS 实例或指定空白测试实例')
    client = Client(dll, output / 'controller/server.log')
    report = dict(binarySha256=client.binary_sha256, success=False, owned=False, released=False)

    def require_empty():
        state = client.tool('sw_session_status')
        if (state.get('processId') != report['processId'] or not state.get('processAlive')
                or state.get('potentiallyBlocked') or state.get('isHung') or client.tool('sw_documents')):
            raise RuntimeError('测试实例身份变化、仍有文档或被阻塞，保留现场')

    try:
        conn = client.tool('sw_connect', launch=not external, closeEmptyInstances=False)
        pid = report['processId'] = conn['processId']
        report['owned'] = not external and conn.get('launchedBySession') is True
        if not external and not report['owned']:
            raise RuntimeError('实例不属于本次验收')
        require_empty()
        env = dict(os.environ, SW_TEST_PROCESS_ID=str(pid), PYTHONIOENCODING='utf-8')
        tests = json.loads((SCRIPTS / 'suites.json').read_text(encoding='utf8'))
        filenames = {'remaining': 'remaining_tools', 'guided': 'guided_acceptance'}
        for name in tests:
            if name == 'protocol':
                continue
            if (output / 'stop-requested').exists():
                raise RuntimeError('收到验收停止请求')
            script = filenames.get(name, name.replace('-', '_')) + '.py'
            command = [sys.executable, str(ROOT / 'tests' / script), '--dll', str(dll), '--output', str(output / name)]
            if name == 'analytic':
                command += ['--guided', str(output / 'guided')]
            subprocess.run(command, check=True, env=env)
            require_empty()
        for name in ('cli-safety', 'cli-e2e'):
            cli_stage(name, dll, output, pid, env)
            require_empty()
        report['success'] = True
    except BaseException as error:
        report['failure'] = repr(error)
        raise
    finally:
        try:
            if report['owned']:
                require_empty()
                blank = client.tool('sw_document_new', kind='part')['document']
                status = client.tool('sw_document_close', document=blank, discardChanges=True, releaseProcess=True)
                report['closeResult'] = status
                report['exitObserved'] = wait_pid_exit(pwsh, report['processId'])
                report['released'] = (status.get('closed') is True and status.get('remainingDocuments') == 0
                                      and status.get('processReleased') is True and report['exitObserved']
                                      and status.get('releasedProcessId') == report['processId']
                                      and not status.get('releaseWarning'))
                if not report['released'] or status.get('camRestoreWarning') or status.get('addInWarnings'):
                    raise RuntimeError(f'实例清理未确认 {status}')
        except BaseException as error:
            report.update(success=False, cleanupFailure=repr(error))
            if 'failure' not in report:
                raise
        finally:
            try:
                client.stop()
            finally:
                save(output / 'controller.json', report)


if __name__ == '__main__':
    main()
