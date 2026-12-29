"""SOLIDWORKS Flow Simulation 原生路径专项实机回归（COM -Embedding 防崩溃守卫 + 三项冷启动）。

覆盖场景（始终在隔离临时副本上执行，绝不修改官方示例目录）：
1. COM `-Embedding` 模式防崩溃守卫：验证 `sw_connect(launch=true)` 拉起的嵌入式实例在打开文档后
   调用 `sw_flow(status/native_read, requireAddIn=true)` 与 `sw_flow_run(nativeExistingProject=true)`
   均在 `LoadAddIn(FW03.dll)` 前安全拦截且进程保持存活，同时 `requireAddIn=false` 本地路径不受影响。
2. 常规启动 `SLDWORKS.exe` 三项独立冷启动（每轮启动前临时置 `AddInsStartup=0` 确保插件未预加载，
   `try/finally` 保证注册表必恢复且仅退出本脚本拉起的测试 SW 进程）：
   - ColdA：冷启动直调 `sw_flow(action="native_read", requireAddIn=true)` 测 `valve.sldprt`（`HT=false`）
     与 `A2 - Conjugate HT/Ready/assembly.sldasm`（`HT=true`），核验可读字段与 `unavailableParameters`
     对 `solidTemperatureK`（`type=94, status=4`）的披露。
   - ColdB：冷启动直调 `sw_flow(action="native_sync", requireAddIn=true)` 修改 `gravity` 与
     `referencePressurePa`、独立回读并恢复原值，并验证显式写入 `solidTemperatureK` 时原子报错拒绝且零部分写入。
   - ColdC：冷启动直调 `sw_flow_run(..., projectName="Project 1", nativeExistingProject=true, requireAddIn=true)`
     求解副本 `valve.sldprt`，核验 `Solve2` 与 `LoadLastResults` 成功返回全部 8 项 Goals 与压力/温度/速度极值，
     以及清理后同会话再次 `native_read` 正常。
"""
from __future__ import annotations

import argparse
import ctypes
from ctypes import wintypes
import hashlib
import json
import math
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import winreg
from uuid import UUID
from pathlib import Path

from mcp_client import Client

REPO_ROOT = Path(__file__).resolve().parents[1]
VALVE_REL = Path("b1 - hydraulic loss") / "Ready" / "valve.sldprt"
A2_REL = Path("A2 - Conjugate HT") / "Ready" / "assembly.sldasm"


def resolve_pwsh() -> str:
    found = shutil.which("pwsh")
    if not found:
        raise RuntimeError("未找到 PowerShell 7 (pwsh)，请安装 pwsh 7 后再运行本脚本。")
    return found


def resolve_sw_exe(explicit: Path | None, dll: Path) -> Path:
    if explicit is not None:
        if not explicit.is_file():
            raise FileNotFoundError(f"未找到指定的 sldworks.exe：{explicit}")
        return explicit.resolve()

    env_dir = os.getenv("SW_INSTALL_DIR")
    if env_dir:
        cand = Path(env_dir) / "sldworks.exe"
        if cand.is_file():
            return cand.resolve()

    target = dll.with_name("sw-target.json")
    if target.is_file():
        year = int(json.loads(target.read_text(encoding="utf-8-sig"))["year"])
        prog_ids = (f"SldWorks.Application.{year - 1992}",)
    else:
        prog_ids = ("SldWorks.Application", "SldWorks.Application.34", "SldWorks.Application.33")
    for prog_id in prog_ids:
        try:
            with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, rf"{prog_id}\CLSID") as k:
                clsid, _ = winreg.QueryValueEx(k, "")
            with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, rf"CLSID\{clsid}\LocalServer32") as k:
                raw, _ = winreg.QueryValueEx(k, "")
            m = re.match(r'^"?(.+?\.exe)"?(?:\s|$)', raw.strip(), flags=re.IGNORECASE)
            if m:
                cand = Path(m.group(1))
                if cand.is_file():
                    return cand.resolve()
        except OSError:
            continue

    raise FileNotFoundError("未能自动定位 sldworks.exe，请通过 --sw-exe 或 SW_INSTALL_DIR 指定。")


def resolve_examples_dir(sw_exe: Path, explicit: Path | None) -> Path:
    if explicit is not None:
        if not explicit.is_dir():
            raise FileNotFoundError(f"未找到指定的 Flow Simulation 示例目录：{explicit}")
        return explicit.resolve()

    corp_dir = sw_exe.parent.parent
    cand = corp_dir / "SOLIDWORKS Flow Simulation" / "Examples"
    if cand.is_dir():
        return cand.resolve()
    raise FileNotFoundError(f"未找到 Flow Simulation 示例目录：{cand}，请通过 --examples-dir 指定。")


def resolve_flow_clsid(sw_exe: Path) -> str:
    # FloWorks.App has different CLSIDs across releases. Do not touch another
    # installation's startup preference when versions coexist.
    with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, r"FloWorks.App\CLSID") as key:
        clsid = "{" + str(UUID(winreg.QueryValueEx(key, "")[0])).upper() + "}"
    with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, rf"CLSID\{clsid}\InprocServer32") as key:
        module = Path(os.path.expandvars(winreg.QueryValueEx(key, "")[0].strip('"')))
    expected = sw_exe.parent.parent / "SOLIDWORKS Flow Simulation" / "binCFW" / "FW03.dll"
    if not module.samefile(expected):
        raise RuntimeError(f"FloWorks.App 注册路径与目标安装不匹配：{module} / {expected}")
    return clsid


def read_flow_startup_reg(reg_path: str) -> tuple[bool, object | None, int | None]:
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, reg_path, 0, winreg.KEY_READ) as k:
            val, typ = winreg.QueryValueEx(k, "")
            return True, val, typ
    except FileNotFoundError:
        return False, None, None


def write_flow_startup_reg(reg_path: str, val: object, typ: int) -> None:
    with winreg.CreateKey(winreg.HKEY_CURRENT_USER, reg_path) as k:
        winreg.SetValueEx(k, "", 0, typ, val)


def delete_flow_startup_reg(reg_path: str) -> None:
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, reg_path, 0, winreg.KEY_SET_VALUE) as key:
            winreg.DeleteValue(key, "")
    except FileNotFoundError:
        pass


def make_writable_tree(path: Path) -> None:
    if path.is_file():
        os.chmod(path, stat.S_IWRITE | stat.S_IREAD)
    elif path.is_dir():
        for item in path.rglob("*"):
            if item.is_file():
                os.chmod(item, stat.S_IWRITE | stat.S_IREAD)


def list_sw_pids(pwsh: str) -> list[int]:
    cp = subprocess.run(
        [pwsh, "-NoProfile", "-Command", "$ErrorActionPreference='Stop'; @([Diagnostics.Process]::GetProcessesByName('SLDWORKS') | Select-Object -ExpandProperty Id) -join ','"],
        capture_output=True, text=True, encoding="utf-8", timeout=15, check=True,
    )
    raw = cp.stdout.strip()
    if not raw:
        return []
    if not all(x.isdecimal() for x in raw.split(",")):
        raise RuntimeError(f"无法解析进程列表 {raw!r}")
    return [int(x) for x in raw.split(",")]


def wait_pid_exit(pwsh: str, pid: int, timeout_s: float = 25.0) -> bool:
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        if pid not in list_sw_pids(pwsh):
            return True
        time.sleep(0.5)
    return pid not in list_sw_pids(pwsh)


def get_process_cmdline(pwsh: str, pid: int) -> str:
    cp = subprocess.run(
        [pwsh, "-NoProfile", "-Command", f"(Get-CimInstance Win32_Process -Filter 'ProcessId = {pid}').CommandLine"],
        capture_output=True, text=True, encoding="utf-8", timeout=15,
    )
    return cp.stdout.strip()


def startup_candidates(pid: int) -> list[int]:
    """Restrict UIA to visible SW dialogs, including nested dialogs."""
    win = ctypes.WinDLL("user32", use_last_error=True)
    callback = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    win.EnumWindows.argtypes = [callback, wintypes.LPARAM]
    win.EnumChildWindows.argtypes = [wintypes.HWND, callback, wintypes.LPARAM]
    win.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    win.IsWindowVisible.argtypes = [wintypes.HWND]
    win.GetClassNameW.argtypes = win.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    candidates = []

    @callback
    def visit(hwnd, nested):
        owner = wintypes.DWORD()
        win.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value != pid or not win.IsWindowVisible(hwnd):
            return True
        cls = ctypes.create_unicode_buffer(128)
        win.GetClassNameW(hwnd, cls, len(cls))
        if cls.value == "#32770":
            title = ctypes.create_unicode_buffer(256)
            win.GetWindowTextW(hwnd, title, len(title))
            if title.value == "SOLIDWORKS":
                candidates.append(hwnd)
        if not nested:
            win.EnumChildWindows(hwnd, visit, 1)
        return True

    win.EnumWindows(visit, 0)
    return candidates


def dismiss_utf8_startup_dialog(pwsh: str, pid: int) -> bool:
    """仅点击 Windows UTF-8 Beta 区域设置提示弹窗的“确定”按钮，不勾选“不要再显示”。"""
    candidates = startup_candidates(pid)
    if not candidates:
        return False
    handles = ",".join(str(h) for h in candidates)
    ps = f"""
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public class StartupDialog {{ [DllImport("user32.dll")] public static extern bool IsChild(IntPtr parent, IntPtr child); [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l); }}'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
foreach ($handle in @({handles})) {{
    $w = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$handle)
    foreach ($d in @($w)) {{
        if ($d.Current.ProcessId -ne {pid} -or $d.Current.Name -ne "SOLIDWORKS") {{ continue }}
        $all = $d.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $isUtf8 = $false; $okBtn = $null
        foreach ($el in $all) {{
            $v = $el.Current
            if ($v.ProcessId -ne {pid}) {{ continue }}
            if ($v.Name -like "*Unicode UTF-8*" -and $v.Name -like "*Beta*" -and $v.Name -match '操作系统设置|operating system') {{ $isUtf8 = $true }}
            if ($v.IsEnabled -and $v.Name -in @("确定","OK") -and
                ($v.ControlType -eq [System.Windows.Automation.ControlType]::Button -or
                ($v.ClassName -eq 'CCPushButton' -and $v.AutomationId -eq 'CommandButton_1'))) {{
                if ($okBtn) {{ return }}
                $okBtn = $el
            }}
        }}
        if ($isUtf8 -and $okBtn) {{
            $action = $null
            if ($okBtn.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$action)) {{
                $action.Invoke()
            }} else {{
                $child = [IntPtr]$okBtn.Current.NativeWindowHandle
                if ($okBtn.Current.ClassName -ne 'CCPushButton' -or $okBtn.Current.AutomationId -ne 'CommandButton_1' -or
                    ![StartupDialog]::IsChild([IntPtr]$d.Current.NativeWindowHandle, $child)) {{ continue }}
                # SOLIDWORKS 2025 SP5 maps the confirm control to a Pane without InvokePattern.
                if (![StartupDialog]::PostMessage($child,513,[IntPtr]1,[IntPtr]655370) -or
                    ![StartupDialog]::PostMessage($child,514,[IntPtr]0,[IntPtr]655370)) {{ continue }}
            }}
            Write-Output "DISMISSED"
        }}
    }}
}}
"""
    cp = subprocess.run([pwsh, "-NoProfile", "-Command", ps], capture_output=True, text=True, encoding="utf-8", timeout=15)
    return "DISMISSED" in cp.stdout


def probe_flow_addin_loaded(client: Client, app_ref: str, clsid: str) -> bool:
    res = client.tool(
        "sw_api_invoke",
        handle=app_ref,
        interfaceName="ISldWorks",
        member="GetAddInObject",
        operation="call",
        arguments={"Clsid": clsid},
        expectedDocument="session",
    )
    return res.get("value") is not None


def launch_normal_sw(pwsh: str, sw_exe: Path, client: Client) -> tuple[dict, subprocess.Popen]:
    existing = list_sw_pids(pwsh)
    if existing:
        raise RuntimeError(f"检测到已有 SLDWORKS.exe 进程 {existing}，为避免干扰用户会话已中止冷启动测试。")
    proc = subprocess.Popen([str(sw_exe)])
    pid = proc.pid
    try:
        conn = None
        for _ in range(45):
            if proc.poll() is not None:
                raise RuntimeError(f"测试进程已退出：{pid}")
            dismiss_utf8_startup_dialog(pwsh, pid)
            try:
                conn = client.tool("sw_connect", launch=False, processId=pid)
                break
            except Exception:
                time.sleep(1.0)
        if conn is None or conn["processId"] != pid:
            raise RuntimeError(f"无法验证新启动的 SW 会话 PID={pid}。")
        time.sleep(2.5)
        dismiss_utf8_startup_dialog(pwsh, pid)
        return conn, proc
    except BaseException as original:
        try:
            if proc.poll() is None:
                state = client.tool("sw_session_status")
                if state.get("processId") != pid:
                    client.tool("sw_connect", launch=False, processId=pid)
                    state = client.tool("sw_session_status")
                if state.get("processId") != pid or state.get("potentiallyBlocked") or client.tool("sw_documents"):
                    raise RuntimeError("实例身份、空文档或窗口条件不满足")
                if proc.poll() is None:
                    subprocess.run([pwsh, "-NoProfile", "-Command",
                                    f"$p=Get-Process -Id {pid} -ErrorAction Stop; "
                                    "if ($p.ProcessName -ne 'SLDWORKS' -or !$p.CloseMainWindow()) { exit 1 }"],
                                   check=True, timeout=10)
                    proc.wait(timeout=30)
        except Exception as cleanup:
            raise RuntimeError(f"启动失败 {original!r}，未确认已清理 PID={pid}，{cleanup!r}") from original
        raise


def close_test_sw(pwsh: str, client: Client, primary_docs: list[str],
                  proc: subprocess.Popen | None, samples: Path) -> None:
    """只关闭样本目录内的文档。断开 MCP 后请求本次启动的空窗口正常退出。"""
    try:
        if proc is None or proc.poll() is not None:
            return
        state = client.tool("sw_session_status")
        if state["processId"] != proc.pid or state["potentiallyBlocked"]:
            raise RuntimeError("实例已变化或被弹窗阻塞，保留窗口。")
        docs = client.tool("sw_documents")
        if any(not d["path"] or not Path(d["path"]).resolve().is_relative_to(samples.resolve()) for d in docs):
            raise RuntimeError("检测到非测试文档，保留窗口和文档。")
        ordered = dict.fromkeys([*reversed(primary_docs), *(d["document"] for d in docs)])
        for doc_id in ordered:
            if any(d["document"] == doc_id for d in client.tool("sw_documents")):
                client.tool("sw_document_close", document=doc_id, discardChanges=True)
        if client.tool("sw_documents"):
            raise RuntimeError("文档未清空，取消退出。")
    finally:
        client.stop()
    if proc.poll() is not None:
        return
    command = (f"$p=Get-Process -Id {proc.pid} -ErrorAction Stop; "
               "if ($p.ProcessName -ne 'SLDWORKS' -or !$p.CloseMainWindow()) { exit 1 }")
    subprocess.run([pwsh, "-NoProfile", "-Command", command], check=True, timeout=10)
    proc.wait(timeout=30)


def copy_samples(examples_dir: Path, samples_root: Path) -> tuple[Path, Path]:
    src_valve_dir = examples_dir / "b1 - hydraulic loss"
    src_a2_dir = examples_dir / "A2 - Conjugate HT"
    if not (src_valve_dir / "Ready" / "valve.sldprt").is_file():
        raise FileNotFoundError(f"缺少官方示例：{src_valve_dir / 'Ready' / 'valve.sldprt'}")
    if not (src_a2_dir / "Ready" / "assembly.sldasm").is_file():
        raise FileNotFoundError(f"缺少官方示例：{src_a2_dir / 'Ready' / 'assembly.sldasm'}")

    if samples_root.exists():
        make_writable_tree(samples_root)
        shutil.rmtree(samples_root)
    samples_root.mkdir(parents=True, exist_ok=True)

    dst_valve_dir = samples_root / "b1 - hydraulic loss"
    dst_a2_dir = samples_root / "A2 - Conjugate HT"
    shutil.copytree(src_valve_dir, dst_valve_dir)
    shutil.copytree(src_a2_dir, dst_a2_dir)
    make_writable_tree(dst_valve_dir)
    make_writable_tree(dst_a2_dir)
    return samples_root / VALVE_REL, samples_root / A2_REL


def run_suite(dll: Path, sw_exe: Path, examples_dir: Path, out_dir: Path) -> dict:
    pwsh = resolve_pwsh()
    if os.getenv("SW_TEST_PROCESS_ID"):
        raise RuntimeError("冷启动测试不能绑定已有实例，请移除 SW_TEST_PROCESS_ID。")
    existing = list_sw_pids(pwsh)
    if existing:
        raise RuntimeError(f"测试开始前存在未退出的 SLDWORKS.exe 进程 {existing}，请先关闭后再运行。")

    out_dir.mkdir(parents=True, exist_ok=True)
    clsid = resolve_flow_clsid(sw_exe)
    reg_path = rf"Software\SolidWorks\AddInsStartup\{clsid}"
    valve_path, a2_path = copy_samples(examples_dir, out_dir / "samples")

    report: dict = {
        "binarySha256": hashlib.sha256(dll.read_bytes()).hexdigest(),
        "swExe": str(sw_exe),
        "flowClsid": clsid,
        "examplesDir": str(examples_dir),
        "checks": [],
        "captures": {},
        "success": False,
    }

    def check(name: str, ok: bool, details=None) -> None:
        row = {"name": name, "passed": bool(ok), "details": details}
        report["checks"].append(row)
        print(json.dumps(row, ensure_ascii=False), flush=True)
        if not ok:
            raise AssertionError(f"检查失败：{name} | {details}")

    # =========================================================================
    # 1. COM -Embedding 防崩溃守卫（含打开文档后 PEB 原地改写为 `  Embedding` 场景）
    # =========================================================================
    client = Client(dll, out_dir / "embedding-guard.log")
    v_doc = None
    emb_pid = 0
    try:
        conn = client.tool("sw_connect", launch=True)
        if not conn["launchedBySession"] or conn["documents"]:
            raise RuntimeError("非本测试启动的空实例，停止操作。")
        emb_pid = conn["processId"]
        status = client.tool("sw_session_status")
        check("COM 冷启动无需手工处理 UTF-8 提示", not status["potentiallyBlocked"], status)

        cmdline = get_process_cmdline(pwsh, emb_pid)
        check("Emb.1 sw_connect(launch=true) 启动真实 -Embedding 进程", "-Embedding" in cmdline, {"pid": emb_pid, "cmdline": cmdline})

        v_doc = client.tool("sw_document_open", path=str(valve_path), readOnly=False)["document"]["document"]

        st_local = client.tool("sw_flow", document=v_doc, action="status", requireAddIn=False)
        check("Emb.2 requireAddIn=false 本地状态查询不受影响", not st_local["nativeFlow"]["attempted"], st_local["nativeFlow"])

        err_st = client.tool("sw_flow", document=v_doc, action="status", requireAddIn=True, expect_error=True)
        check(
            "Emb.3 -Embedding 下 status(requireAddIn=true) 安全拦截并给出诊断",
            "-Embedding" in err_st.get("error", "") and "FW03.dll" in err_st.get("error", ""),
            err_st,
        )

        err_nr = client.tool("sw_flow", document=v_doc, action="native_read", requireAddIn=True, expect_error=True)
        check(
            "Emb.4 -Embedding 下 native_read 安全拦截并给出诊断",
            "-Embedding" in err_nr.get("error", "") and "FW03.dll" in err_nr.get("error", ""),
            err_nr,
        )

        err_run = client.tool(
            "sw_flow_run",
            document=v_doc,
            projectName="Project 1",
            requireAddIn=True,
            nativeExistingProject=True,
            expect_error=True,
        )
        check(
            "Emb.5 -Embedding 下 sw_flow_run(nativeExistingProject=true) 安全拦截",
            "-Embedding" in err_run.get("error", "") and "FW03.dll" in err_run.get("error", ""),
            err_run,
        )

        sess = client.tool("sw_session_status")
        docs = client.tool("sw_documents")
        check(
            "Emb.6 拦截后 SOLIDWORKS 进程保持存活无崩溃",
            sess["processAlive"] is True and sess["blockingDialogCount"] == 0 and len(docs) == 1,
            {"processAlive": sess["processAlive"], "blockingDialogCount": sess["blockingDialogCount"], "docCount": len(docs)},
        )
    finally:
        try:
            if v_doc:
                client.tool("sw_document_close", document=v_doc, discardChanges=True, releaseProcess=True)
        finally:
            client.stop()
        if emb_pid > 0 and not wait_pid_exit(pwsh, emb_pid, 30.0):
            raise RuntimeError(f"测试进程 PID={emb_pid} 未正常退出，未强制终止。")

    check("Emb.7 测试 SW 进程已干净退出", emb_pid == 0 or emb_pid not in list_sw_pids(pwsh))

    # =========================================================================
    # 2. 常规启动 SW 三项冷启动 Flow 原生验证
    # =========================================================================
    had_reg, orig_val, orig_typ = read_flow_startup_reg(reg_path)
    reg_type = orig_typ if orig_typ is not None else winreg.REG_DWORD
    try:
        # ---------------------------------------------------------------------
        # ColdA: 直接 native_read（valve.sldprt HT=false 与 A2 assembly.sldasm HT=true）
        # ---------------------------------------------------------------------
        write_flow_startup_reg(reg_path, 0, reg_type)
        client = Client(dll, out_dir / "cold-a-native-read.log")
        opened: list[str] = []
        pid = 0
        proc = None
        try:
            conn, proc = launch_normal_sw(pwsh, sw_exe, client)
            pid = proc.pid
            app_ref = conn["application"]["ref"]
            loaded_before = probe_flow_addin_loaded(client, app_ref, clsid)
            check("ColdA.1 常规启动 SW 且 Flow 插件未预加载", not loaded_before, {"pid": pid, "loadedBefore": loaded_before})

            v_doc = client.tool("sw_document_open", path=str(valve_path), readOnly=False)["document"]["document"]
            opened.append(v_doc)

            v_read = client.tool("sw_flow", document=v_doc, action="native_read", requireAddIn=True)
            report["captures"]["valve_native_read"] = v_read
            v_unavail = {u["name"]: u for u in v_read.get("unavailableParameters", [])}
            v_vals = v_read["values"]
            check(
                "ColdA.2 valve.sldprt (HT=false) 冷启动直调 native_read 成功并披露 solidTemperatureK 不可用",
                v_read["verified"] is True
                and v_read["synchronized"] is False
                and v_read["saved"] is False
                and v_read["solved"] is False
                and v_vals.get("heatConduction") is False
                and "gravity" in v_vals
                and "referencePressurePa" in v_vals
                and math.isfinite(v_vals["referencePressurePa"])
                and "solidTemperatureK" not in v_vals
                and "solidTemperatureK" in v_unavail
                and v_unavail["solidTemperatureK"]["type"] == 94
                and v_unavail["solidTemperatureK"]["status"] == 4,
                {"projectName": v_read["projectName"], "uuid": v_read["uuid"], "values": v_vals, "unavailable": v_unavail},
            )

            # Only upgrade the isolated example. After a cold add-in load, delayed changes
            # can set GetSaveFlag again even though Save3 returned a clean document.
            def valve_state():
                state = next(d for d in client.tool("sw_documents") if d["document"] == v_doc)
                if not state["active"] or Path(state["path"]).resolve() != valve_path.resolve():
                    raise RuntimeError("Flow 测试副本已切换，停止保存。")
                return state

            if not valve_path.resolve().is_relative_to((out_dir / "samples").resolve()):
                raise RuntimeError("拒绝修改样本目录外的模型。")
            time.sleep(3.0)
            valve_state()
            rebuilt = client.tool("sw_validate", document=v_doc)
            check("ColdA.2a 保存前重建阀门副本并检查特征",
                  rebuilt["rebuild"] and not rebuilt["featureIssues"], rebuilt["featureIssues"])
            valve_state()
            saved = client.tool("sw_document_save", document=v_doc, overwrite=True)
            observations = [saved["document"]["dirty"], valve_state()["dirty"]]
            for _ in range(4):
                time.sleep(0.5)
                observations.append(valve_state()["dirty"])
            check("ColdA.3 valve.sldprt 副本原地保存后持续无脏标志",
                  saved["inPlace"] and saved["errors"] == 0 and not any(observations),
                  {"dirtySamples": observations, "warnings": saved["warnings"], "bytes": saved["bytes"]})

            a_doc = client.tool("sw_document_open", path=str(a2_path), readOnly=False)["document"]["document"]
            opened.append(a_doc)
            client.tool("sw_document_activate", document=a_doc)

            a_read = client.tool("sw_flow", document=a_doc, action="native_read", requireAddIn=True)
            report["captures"]["a2_native_read"] = a_read
            a_unavail = {u["name"]: u for u in a_read.get("unavailableParameters", [])}
            a_vals = a_read["values"]
            check(
                "ColdA.4 A2-Conjugate HT (HT=true) native_read 成功并披露 solidTemperatureK 不可用",
                a_read["verified"] is True
                and a_vals.get("heatConduction") is True
                and "gravity" in a_vals
                and "referencePressurePa" in a_vals
                and math.isfinite(a_vals["referencePressurePa"])
                and "solidTemperatureK" not in a_vals
                and "solidTemperatureK" in a_unavail
                and a_unavail["solidTemperatureK"]["type"] == 94
                and a_unavail["solidTemperatureK"]["status"] == 4,
                {"projectName": a_read["projectName"], "uuid": a_read["uuid"], "values": a_vals, "unavailable": a_unavail},
            )
        finally:
            close_test_sw(pwsh, client, opened, proc, out_dir / "samples")
        check("ColdA.5 测试 SW 进程已干净退出", pid == 0 or pid not in list_sw_pids(pwsh))

        # ---------------------------------------------------------------------
        # ColdB: 冷启动直调 native_sync（改写 + 回读 + 恢复 + 原子拒绝 solidTemperatureK）
        # ---------------------------------------------------------------------
        v_meta = report["captures"]["valve_native_read"]
        a_meta = report["captures"]["a2_native_read"]
        write_flow_startup_reg(reg_path, 0, reg_type)
        client = Client(dll, out_dir / "cold-b-native-sync.log")
        opened = []
        pid = 0
        proc = None
        try:
            conn, proc = launch_normal_sw(pwsh, sw_exe, client)
            pid = proc.pid
            app_ref = conn["application"]["ref"]
            loaded_before = probe_flow_addin_loaded(client, app_ref, clsid)
            check("ColdB.1 常规启动 SW 且 Flow 插件未预加载", not loaded_before, {"pid": pid, "loadedBefore": loaded_before})

            v_doc = client.tool("sw_document_open", path=str(valve_path), readOnly=False)["document"]["document"]
            opened.append(v_doc)

            orig_g = v_meta["values"]["gravity"]
            orig_p = v_meta["values"]["referencePressurePa"]
            new_g = not orig_g
            new_p = orig_p + 500.0

            sync_res = client.tool(
                "sw_flow",
                document=v_doc,
                action="native_sync",
                projectName=v_meta["projectName"],
                requireAddIn=True,
                nativeParameters={
                    "uuid": v_meta["uuid"],
                    "configuration": v_meta["configuration"],
                    "changes": {
                        "gravity": {"expected": orig_g, "value": new_g},
                        "referencePressurePa": {"expected": orig_p, "value": new_p},
                    },
                },
            )
            rb_after = client.tool("sw_flow", document=v_doc, action="native_read", projectName=v_meta["projectName"], requireAddIn=True)
            check(
                "ColdB.2 valve.sldprt 冷启动直调 native_sync 修改 gravity/referencePressurePa 并回读生效",
                sync_res["synchronized"] is True
                and sync_res["verified"] is True
                and sync_res["saved"] is False
                and sync_res["solved"] is False
                and rb_after["values"]["gravity"] == new_g
                and abs(rb_after["values"]["referencePressurePa"] - new_p) < 1e-6,
                {"sync": sync_res["values"], "readback": rb_after["values"]},
            )

            rest_res = client.tool(
                "sw_flow",
                document=v_doc,
                action="native_sync",
                projectName=v_meta["projectName"],
                requireAddIn=True,
                nativeParameters={
                    "uuid": v_meta["uuid"],
                    "configuration": v_meta["configuration"],
                    "changes": {
                        "gravity": {"expected": new_g, "value": orig_g},
                        "referencePressurePa": {"expected": new_p, "value": orig_p},
                    },
                },
            )
            rb_rest = client.tool("sw_flow", document=v_doc, action="native_read", projectName=v_meta["projectName"], requireAddIn=True)
            check(
                "ColdB.3 valve.sldprt 原值恢复并独立回读一致",
                rest_res["synchronized"] is True
                and rb_rest["values"]["gravity"] == orig_g
                and abs(rb_rest["values"]["referencePressurePa"] - orig_p) < 1e-6,
                {"restored": rb_rest["values"]},
            )

            err_solid = client.tool(
                "sw_flow",
                document=v_doc,
                action="native_sync",
                projectName=v_meta["projectName"],
                requireAddIn=True,
                nativeParameters={
                    "uuid": v_meta["uuid"],
                    "configuration": v_meta["configuration"],
                    "changes": {
                        "gravity": {"expected": orig_g, "value": new_g},
                        "solidTemperatureK": {"expected": 293.2, "value": 310.0},
                    },
                },
                expect_error=True,
            )
            rb_after_err = client.tool("sw_flow", document=v_doc, action="native_read", projectName=v_meta["projectName"], requireAddIn=True)
            err_msg = err_solid.get("error", "")
            check(
                "ColdB.4 valve.sldprt 显式写入 solidTemperatureK 被原子拒绝且零部分写入",
                "solidTemperatureK" in err_msg and "94" in err_msg and "4" in err_msg and rb_after_err["values"]["gravity"] == orig_g,
                {"error": err_msg, "gravityAfter": rb_after_err["values"]["gravity"]},
            )

            a_doc = client.tool("sw_document_open", path=str(a2_path), readOnly=False)["document"]["document"]
            opened.append(a_doc)
            client.tool("sw_document_activate", document=a_doc)
            a_orig_g = a_meta["values"]["gravity"]
            a_orig_p = a_meta["values"]["referencePressurePa"]
            a_sync = client.tool(
                "sw_flow",
                document=a_doc,
                action="native_sync",
                projectName=a_meta["projectName"],
                requireAddIn=True,
                nativeParameters={
                    "uuid": a_meta["uuid"],
                    "configuration": a_meta["configuration"],
                    "changes": {
                        "gravity": {"expected": a_orig_g, "value": not a_orig_g},
                        "referencePressurePa": {"expected": a_orig_p, "value": a_orig_p + 250.0},
                    },
                },
            )
            a_rb = client.tool("sw_flow", document=a_doc, action="native_read", projectName=a_meta["projectName"], requireAddIn=True)
            a_rest = client.tool(
                "sw_flow",
                document=a_doc,
                action="native_sync",
                projectName=a_meta["projectName"],
                requireAddIn=True,
                nativeParameters={
                    "uuid": a_meta["uuid"],
                    "configuration": a_meta["configuration"],
                    "changes": {
                        "gravity": {"expected": not a_orig_g, "value": a_orig_g},
                        "referencePressurePa": {"expected": a_orig_p + 250.0, "value": a_orig_p},
                    },
                },
            )
            a_err_solid = client.tool(
                "sw_flow",
                document=a_doc,
                action="native_sync",
                projectName=a_meta["projectName"],
                requireAddIn=True,
                nativeParameters={
                    "uuid": a_meta["uuid"],
                    "configuration": a_meta["configuration"],
                    "changes": {"solidTemperatureK": {"expected": 293.2, "value": 305.0}},
                },
                expect_error=True,
            )
            check(
                "ColdB.5 A2-Conjugate HT native_sync 修改/恢复与 solidTemperatureK 拒绝全通过",
                a_sync["synchronized"] is True
                and a_rb["values"]["gravity"] == (not a_orig_g)
                and abs(a_rb["values"]["referencePressurePa"] - (a_orig_p + 250.0)) < 1e-6
                and a_rest["values"]["gravity"] == a_orig_g
                and abs(a_rest["values"]["referencePressurePa"] - a_orig_p) < 1e-6
                and "solidTemperatureK" in a_err_solid.get("error", "")
                and "4" in a_err_solid.get("error", ""),
                {"a2Error": a_err_solid.get("error"), "restored": a_rest["values"]},
            )
        finally:
            close_test_sw(pwsh, client, opened, proc, out_dir / "samples")
        check("ColdB.6 测试 SW 进程已干净退出", pid == 0 or pid not in list_sw_pids(pwsh))

        # ---------------------------------------------------------------------
        # ColdC: 冷启动直调 sw_flow_run(..., nativeExistingProject=true)
        # ---------------------------------------------------------------------
        write_flow_startup_reg(reg_path, 0, reg_type)
        client = Client(dll, out_dir / "cold-c-native-run.log")
        opened = []
        pid = 0
        proc = None
        try:
            conn, proc = launch_normal_sw(pwsh, sw_exe, client)
            pid = proc.pid
            app_ref = conn["application"]["ref"]
            loaded_before = probe_flow_addin_loaded(client, app_ref, clsid)
            check("ColdC.1 常规启动 SW 且 Flow 插件未预加载", not loaded_before, {"pid": pid, "loadedBefore": loaded_before})

            v_doc = client.tool("sw_document_open", path=str(valve_path), readOnly=False)["document"]["document"]
            opened.append(v_doc)
            v_info = next(d for d in client.tool("sw_documents") if d["document"] == v_doc)
            check("ColdC.2 打开已升级的 valve.sldprt 副本且无脏标志", not v_info["dirty"], v_info)

            raw_run = client.request(
                "tools/call",
                {
                    "name": "sw_flow_run",
                    "arguments": {
                        "document": v_doc,
                        "projectName": "Project 1",
                        "requireAddIn": True,
                        "nativeExistingProject": True,
                        "rebuildMesh": True,
                        "recalculate": True,
                    },
                },
                timeout=300,
            )
            run_body = raw_run.get("structuredContent") or json.loads(raw_run["content"][0]["text"])
            report["captures"]["valve_native_run"] = run_body
            ok_run = (not raw_run.get("isError")) and bool(run_body.get("ok"))
            run_data = run_body.get("data", {}) if ok_run else {}
            goals = run_data.get("goals", [])
            flow_f = run_data.get("flow", {})
            therm_f = run_data.get("thermal", {})

            def valid_minmax(lo, hi) -> bool:
                return (
                    isinstance(lo, (int, float))
                    and isinstance(hi, (int, float))
                    and math.isfinite(lo)
                    and math.isfinite(hi)
                    and lo <= hi
                )

            check(
                "ColdC.3 valve.sldprt 冷启动直调 sw_flow_run(nativeExistingProject=true) 返回 8 Goals 与压力/温度/速度极值",
                ok_run
                and run_data.get("engine") == "solidworks_flow_simulation"
                and run_data.get("resultKind") == "existing_native_project"
                and len(goals) == 8
                and all(isinstance(g.get("value"), (int, float)) and math.isfinite(g["value"]) for g in goals)
                and valid_minmax(flow_f.get("minStaticPressurePa"), flow_f.get("maxStaticPressurePa"))
                and valid_minmax(flow_f.get("minVelocityMS"), flow_f.get("maxVelocityMS"))
                and valid_minmax(therm_f.get("minTemperatureK"), therm_f.get("maxTemperatureK"))
                and flow_f["maxStaticPressurePa"] > flow_f["minStaticPressurePa"]
                and flow_f["maxVelocityMS"] > 0.0,
                {"goalsCount": len(goals), "goals": goals, "flow": flow_f, "thermal": therm_f, "rawError": None if ok_run else run_body},
            )

            post_read = client.tool("sw_flow", document=v_doc, action="native_read", projectName="Project 1", requireAddIn=True)
            check(
                "ColdC.4 求解清理后同会话再次 native_read 正常",
                post_read["verified"] is True and "referencePressurePa" in post_read["values"],
                post_read["values"],
            )
        finally:
            close_test_sw(pwsh, client, opened, proc, out_dir / "samples")
        check("ColdC.5 测试 SW 进程已干净退出", pid == 0 or pid not in list_sw_pids(pwsh))
    finally:
        if had_reg:
            write_flow_startup_reg(reg_path, orig_val, reg_type)
        else:
            delete_flow_startup_reg(reg_path)

    report["success"] = all(c["passed"] for c in report["checks"])
    (out_dir / "result.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    return report


def main() -> int:
    parser = argparse.ArgumentParser(description="SOLIDWORKS Flow Simulation 原生路径专项实机回归")
    parser.add_argument("--dll", type=Path, default=REPO_ROOT / "artifacts" / "server" / "SolidworksMcp.dll")
    parser.add_argument("--output", type=Path, default=None, help="可选输出目录；未指定时使用隔离临时目录并在结束后清理")
    parser.add_argument("--sw-exe", type=Path, default=None, help="可选显式指定 sldworks.exe 路径")
    parser.add_argument("--examples-dir", type=Path, default=None, help="可选显式指定 Flow Simulation Examples 目录")
    args = parser.parse_args()

    dll = args.dll.resolve()
    if not dll.is_file():
        raise FileNotFoundError(f"未找到服务端 DLL：{dll}，请先运行 scripts/build.ps1。")
    sw_exe = resolve_sw_exe(args.sw_exe, dll)
    examples_dir = resolve_examples_dir(sw_exe, args.examples_dir)

    if args.output is not None:
        out_dir = args.output.resolve()
        if out_dir.exists():
            raise FileExistsError(f"请选择不存在的输出目录，避免覆盖：{out_dir}")
        report = run_suite(dll, sw_exe, examples_dir, out_dir)
    else:
        with tempfile.TemporaryDirectory(prefix="sw-flow-native-") as tmp:
            report = run_suite(dll, sw_exe, examples_dir, Path(tmp))

    passed = sum(1 for c in report["checks"] if c["passed"])
    print(f"PASS flow_native: {passed}/{len(report['checks'])}", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
