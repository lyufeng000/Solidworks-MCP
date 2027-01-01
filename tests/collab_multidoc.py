"""多文档协同（文档级边界 + 只读放行 + 不抢焦点 + 句柄失效 + 共享脏零件保护）实机回归。

严格遵守可见默认桌面规范：不使用隐藏实例、独立桌面或任何界面模拟，仅在无其他
SOLIDWORKS 进程时启动单个可见测试实例，测试结束后关闭全部临时文档并正常退出。
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid
import winreg


def find_solidworks_exe() -> Path:
    env_dir = os.environ.get("SW_INSTALL_DIR")
    if env_dir:
        candidate = Path(env_dir) / "SLDWORKS.exe"
        if candidate.is_file():
            return candidate
    for key_path in (r"SldWorks.Application.34\CLSID", r"SldWorks.Application\CLSID"):
        try:
            with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, key_path) as k:
                clsid, _ = winreg.QueryValueEx(k, "")
            with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, rf"CLSID\{clsid}\LocalServer32") as k:
                cmd, _ = winreg.QueryValueEx(k, "")
            exe = cmd.strip().strip('"').split('"')[0].split(" /")[0].split(" -")[0].strip()
            p = Path(exe)
            if p.is_file():
                return p
        except OSError:
            pass
    default = Path(r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe")
    if default.is_file():
        return default
    raise FileNotFoundError("未找到本机 SLDWORKS.exe，请设置 SW_INSTALL_DIR。")


def list_sw_pids() -> list[int]:
    ps = "Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }"
    res = subprocess.run(["pwsh", "-NoProfile", "-Command", ps], capture_output=True, text=True, timeout=15)
    return [int(x.strip()) for x in res.stdout.splitlines() if x.strip().isdigit()]


def exit_owned_test_sw(pid: int, proc: subprocess.Popen) -> None:
    """仅当目标测试实例确认已清空所有文档后，按精确 PID 发送正常 ExitApp 并以原句柄确认退出。"""
    if proc.poll() is not None:
        return
    script = f"""
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class RotExit {{
    [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int r, out IRunningObjectTable rot);
    [DllImport("ole32.dll")] static extern int CreateBindCtx(int r, out IBindCtx bc);
    public static int TryExitEmpty(int pid) {{
        IRunningObjectTable rot = null; IBindCtx bc = null; IEnumMoniker en = null;
        try {{
            if (CreateBindCtx(0, out bc) != 0 || GetRunningObjectTable(0, out rot) != 0) return -1;
            rot.EnumRunning(out en);
            var arr = new IMoniker[1];
            string want = "SolidWorks_PID_" + pid;
            while (en.Next(1, arr, IntPtr.Zero) == 0) {{
                string name;
                arr[0].GetDisplayName(bc, null, out name);
                if (name != null && name.TrimStart('!').Equals(want, StringComparison.OrdinalIgnoreCase)) {{
                    object raw;
                    if (rot.GetObject(arr[0], out raw) == 0 && raw != null) {{
                        var t = raw.GetType();
                        int count = Convert.ToInt32(t.InvokeMember("GetDocumentCount", BindingFlags.InvokeMethod, null, raw, null));
                        if (count != 0) return -2;
                        t.InvokeMember("ExitApp", BindingFlags.InvokeMethod, null, raw, null);
                        return 0;
                    }}
                }}
            }}
            return -3;
        }} finally {{
            if (en != null) Marshal.ReleaseComObject(en);
            if (rot != null) Marshal.ReleaseComObject(rot);
            if (bc != null) Marshal.ReleaseComObject(bc);
        }}
    }}
}}
'@
$rc = [RotExit]::TryExitEmpty({pid})
Write-Output "EXIT_RC=$rc"
if ($rc -ne 0) {{ exit 1 }}
"""
    res = subprocess.run(["pwsh", "-NoProfile", "-Command", script], capture_output=True, text=True, timeout=30)
    if res.returncode != 0:
        raise RuntimeError(f"未能向测试实例 PID={pid} 发送空实例退出请求（rc={res.returncode}, stdout={res.stdout.strip()}, stderr={res.stderr.strip()}），已保留进程供核查。")
    try:
        proc.wait(timeout=25)
    except subprocess.TimeoutExpired:
        raise RuntimeError(f"测试实例 PID={pid} 在正常退出请求后 25 秒内未退出，已保留进程供核查（不强杀）。")


class CliSession:
    def __init__(self, exe: str, name: str):
        self.exe = exe
        self.name = name
        self.pipe = f"sw-collab-{name}-{uuid.uuid4().hex[:12]}"
        self.env = dict(os.environ, SW_CLI_PIPE=self.pipe)

    def call(self, cmd_path: str, payload=None, *, expect_error: bool = False):
        cmd = [self.exe, *cmd_path.split()]
        if payload is not None:
            cmd.append("--stdin")
        res = subprocess.run(
            cmd,
            env=self.env,
            input=json.dumps(payload, ensure_ascii=False) if payload is not None else None,
            timeout=120,
            capture_output=True,
            text=True,
            encoding="utf-8",
        )
        stdout = res.stdout.strip()
        try:
            body = json.loads(stdout)
        except json.JSONDecodeError as e:
            raise AssertionError(f"[{self.name}] {cmd_path} 非 JSON 输出: rc={res.returncode}, stdout={stdout!r}, stderr={res.stderr!r}") from e
        if bool(res.returncode) != expect_error or body.get("ok") != (not expect_error):
            raise AssertionError(f"[{self.name}] {cmd_path} 状态不符 (expect_error={expect_error}): rc={res.returncode}, body={body}, stderr={res.stderr}")
        return body if expect_error else body.get("data", body)

    def stop(self):
        try:
            self.call("daemon stop")
        except Exception:
            pass


def make_box_part(cli: CliSession, path: Path, w: float, h: float, d: float):
    doc = cli.call("doc new", {"kind": "part"})["document"]
    steps = [
        {"cmd": "sketch begin", "args": {"document": doc, "planeIndex": 0}},
        {"cmd": "sketch entities", "args": {"document": doc, "entities": [
            {"kind": "rectangle", "start": [0, 0], "end": [w, h]}
        ]}},
        {"cmd": "sketch fully-define", "args": {"document": doc}, "require": {"constrainedStatus": 3}},
        {"cmd": "sketch end", "args": {"document": doc}, "require": {"constrainedStatus": 3}},
        {"cmd": "feature extrude", "args": {"document": doc, "sketch": "$prev.feature.ref", "depthMm": d}},
    ]
    r = cli.call("batch", steps)
    assert r["completed"] == 5, r
    cli.call("doc save", {"document": doc, "path": str(path), "overwrite": True})
    cli.call("doc close", {"document": doc, "discardChanges": True})


def close_all_docs(cli: CliSession, prefer_first: str | None = None):
    """按工程图→装配体→零件顺序逐个关闭可见顶层文档，避免子文档被父装配引用导致关闭失败。"""
    if prefer_first:
        try:
            cli.call("doc close", {"document": prefer_first, "discardChanges": True})
        except Exception:
            pass
    for _ in range(12):
        docs = [d for d in cli.call("doc list") if d.get("visible", True)]
        if not docs:
            return
        # Type: 3=drawing, 2=assembly, 1=part
        docs.sort(key=lambda d: (0 if d.get("type") == 3 else 1 if d.get("type") == 2 else 2))
        closed_any = False
        for item in docs:
            try:
                cli.call("doc close", {"document": item["document"], "discardChanges": True})
                closed_any = True
                break
            except Exception:
                continue
        if not closed_any:
            break


def make_assembly(cli: CliSession, path: Path, parts: list[tuple[Path, list[float], bool]]):
    doc = cli.call("doc new", {"kind": "assembly"})["document"]
    for part_path, pos, fixed in parts:
        cli.call("asm add", {
            "document": doc,
            "path": str(part_path),
            "translationMm": pos,
            "fixedComponent": fixed,
        })
    cli.call("doc save", {"document": doc, "path": str(path), "overwrite": True})
    close_all_docs(cli, prefer_first=doc)


def read_mass_and_com_via_api(cli: CliSession, doc_handle: str):
    ext = cli.call("select api-invoke", {
        "handle": doc_handle,
        "interfaceName": "IModelDoc2",
        "member": "Extension",
        "operation": "get",
        "arguments": {},
    })["value"]["ref"]
    mp = cli.call("select api-invoke", {
        "handle": ext,
        "interfaceName": "IModelDocExtension",
        "member": "CreateMassProperty2",
        "operation": "call",
        "expectedDocument": doc_handle,
        "arguments": {},
    })["value"]["ref"]
    mass = cli.call("select api-invoke", {
        "handle": mp,
        "interfaceName": "IMassProperty2",
        "member": "Mass",
        "operation": "get",
        "arguments": {},
    })["value"]
    com = cli.call("select api-invoke", {
        "handle": mp,
        "interfaceName": "IMassProperty2",
        "member": "CenterOfMass",
        "operation": "get",
        "arguments": {},
    })["value"]
    return mass, com


def wait_for_sw_ready(cli: CliSession, pid: int, timeout_sec: float = 60.0):
    deadline = time.time() + timeout_sec
    last_err = None
    while time.time() < deadline:
        try:
            data = cli.call("doc connect", {"launch": False, "processId": pid})
            assert data["processId"] == pid and data["visible"]
            return data
        except Exception as e:
            last_err = e
            time.sleep(0.8)
    raise RuntimeError(f"等待测试 SOLIDWORKS PID={pid} 就绪超时：{last_err}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default="sw")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()

    if list_sw_pids():
        raise RuntimeError("检测到已有运行中的 SOLIDWORKS 进程；为保护用户窗口，本实机测试仅在空闲桌面执行。")

    out_dir = args.output.resolve()
    out_dir.mkdir(parents=True, exist_ok=False)
    fixtures = out_dir / "fixtures"
    alt_dir = fixtures / "alt"
    fixtures.mkdir(parents=True)
    alt_dir.mkdir(parents=True)

    sw_exe = find_solidworks_exe()
    sw_proc = subprocess.Popen([str(sw_exe)], cwd=str(sw_exe.parent))
    pid = sw_proc.pid
    print(f"LAUNCHED visible test SOLIDWORKS PID={pid}", flush=True)

    setup_cli = CliSession(args.exe, "setup")
    agent_cli = CliSession(args.exe, "agent")
    user_cli = CliSession(args.exe, "user")

    try:
        # 0. Build clean test fixtures inside --output
        wait_for_sw_ready(setup_cli, pid)
        part_a = fixtures / "PartA.SLDPRT"
        part_b = fixtures / "PartB.SLDPRT"
        sub_asm_a = fixtures / "SubAsmA.SLDASM"
        asm_a = fixtures / "AsmA.SLDASM"
        asm_b = fixtures / "AsmB.SLDASM"
        alt_asm_a = alt_dir / "AsmA.SLDASM"

        make_box_part(setup_cli, part_a, 40, 30, 20)
        make_box_part(setup_cli, part_b, 50, 25, 15)
        make_assembly(setup_cli, sub_asm_a, [(part_a, [10, 0, 0], True)])
        make_assembly(setup_cli, asm_a, [(sub_asm_a, [0, 0, 0], True)])
        make_assembly(setup_cli, asm_b, [(part_b, [0, 0, 0], False), (part_a, [80, 0, 0], True)])
        make_assembly(setup_cli, alt_asm_a, [(part_b, [5, 5, 0], True)])
        assert not setup_cli.call("doc list"), "Fixture 清理后文档列表应为空"
        setup_cli.stop()
        print("PASS fixtures generated and closed cleanly", flush=True)

        # =====================================================================
        # 用例 1：A 只读打开，外部用户在同实例打开未保存 B 并保持焦点在 B：
        #  - sw doc status 明示 documentOwnershipChecked=false
        #  - sw doc list / sw asm list / 子装配体质量与重心读取 / sw feature list 全部成功
        #  - B 的活动窗口、选择集、未保存状态纹丝不动
        #  - 焦点在 B 时，对 A 的激活/重建变更返回 SW_SESSION_PAUSED；对 B 的操作拒绝
        #  - 用户切回 A 后，无需重新 connect 直接恢复对 A 的变更/验证操作
        #  - 关闭 A(--release-process true) 时保留进程（processReleased=false）
        # =====================================================================
        agent_cli.call("doc connect", {"launch": False, "processId": pid})
        opened_a = agent_cli.call("doc open", {"path": str(asm_a), "readOnly": True})
        doc_a = opened_a["document"]["document"]
        assert opened_a["document"]["readOnly"] is True
        assert opened_a["document"]["authorized"] is True
        assert opened_a["document"]["external"] is False

        # 外部用户会话打开参考装配体 B，产生未保存修改并选中 B 中组件
        user_cli.call("doc connect", {"launch": False, "processId": pid})
        opened_b = user_cli.call("doc open", {"path": str(asm_b), "readOnly": False})
        doc_b_user = opened_b["document"]["document"]
        comps_b = user_cli.call("asm list", {"document": doc_b_user})
        part_b_comp = next(c for c in comps_b if "PartB" in c["name"])
        user_cli.call("asm transform", {
            "document": doc_b_user,
            "component": part_b_comp["handle"],
            "translationMm": [12, 5, 0],
        })
        user_cli.call("select select", {
            "document": doc_b_user,
            "entities": [part_b_comp["handle"]],
        })
        b_state_before = next(d for d in user_cli.call("doc list") if d["document"] == doc_b_user)
        assert b_state_before["active"] is True and b_state_before["dirty"] is True and b_state_before["selectionCount"] == 1

        # 1a. status 在 COM 核验前显式标明 documentOwnershipChecked=false
        st_before = agent_cli.call("doc status")
        assert st_before["documentOwnershipChecked"] is False

        # 1b. 焦点在 B 时，Agent 仍可无阻断执行 doc list 诊断
        agent_docs = agent_cli.call("doc list")
        row_a = next(d for d in agent_docs if d["document"] == doc_a)
        row_b = next(d for d in agent_docs if Path(d["path"]).resolve() == asm_b.resolve())
        assert row_a["authorized"] is True and row_a["external"] is False and row_a["active"] is False
        assert row_b["authorized"] is False and row_b["external"] is True and row_b["active"] is True and row_b["dirty"] is True

        # status 现在应透出上次 COM 核验快照
        st_after = agent_cli.call("doc status")
        assert st_after["documentOwnershipChecked"] is False
        assert st_after["externalDocumentObserved"] is True
        assert st_after["automationPaused"] is True
        assert st_after["pauseReason"]
        assert len(st_after["unexpectedDocuments"]) >= 1
        assert len(st_after["authorizedDocuments"]) >= 1

        # 1c. 焦点在 B 时，Agent 对 A 执行 asm list、feature list 及子装配体质量与重心读取
        comps_a = agent_cli.call("asm list", {"document": doc_a})
        sub_comp = next(c for c in comps_a if "SubAsmA" in c["name"])
        sub_model_ref = sub_comp["model"]["ref"]
        feats_a = agent_cli.call("feature list", {"document": doc_a})
        assert len(feats_a) > 0

        mass_sub, com_sub = read_mass_and_com_via_api(agent_cli, sub_model_ref)
        assert isinstance(mass_sub, (int, float)) and mass_sub > 0, f"质量无效: {mass_sub}"
        assert isinstance(com_sub, list) and len(com_sub) == 3, f"重心无效: {com_sub}"
        mass_a, com_a = read_mass_and_com_via_api(agent_cli, doc_a)
        assert isinstance(mass_a, (int, float)) and mass_a > 0, f"总装质量无效: {mass_a}"

        # 验证 B 焦点、脏状态与选择集完全未被干扰
        b_state_mid = next(d for d in user_cli.call("doc list") if d["document"] == doc_b_user)
        assert b_state_mid["active"] is True, "读取 A 时抢走了 B 的活动焦点"
        assert b_state_mid["dirty"] is True, "读取 A 时改变了 B 的未保存状态"
        assert b_state_mid["selectionCount"] == 1, "读取 A 时破坏了 B 的选择集"
        print("PASS Case 1a-c: read-only diagnosis, asm list and sub-assembly mass/CoM succeed while B stays untouched", flush=True)

        # 1d. 焦点在 B 时，对 A 的激活/重建变更必须暂停（不抢 B 焦点），对 B 的只读/写也必须拒绝
        err_act = agent_cli.call("doc activate", {"document": doc_a}, expect_error=True)
        assert err_act.get("errorCode") == "SW_SESSION_PAUSED", err_act
        err_val = agent_cli.call("view validate", {"document": doc_a}, expect_error=True)
        assert err_val.get("errorCode") == "SW_SESSION_PAUSED", err_val
        err_b_ro = agent_cli.call("feature list", {"document": row_b["document"]}, expect_error=True)
        assert err_b_ro.get("errorCode") == "SW_SESSION_PAUSED", err_b_ro
        err_b_close = agent_cli.call("doc close", {"document": row_b["document"], "discardChanges": True}, expect_error=True)
        assert err_b_close.get("errorCode") == "SW_SESSION_PAUSED", err_b_close

        b_state_still = next(d for d in user_cli.call("doc list") if d["document"] == doc_b_user)
        assert b_state_still["active"] is True and b_state_still["dirty"] is True and b_state_still["selectionCount"] == 1
        print("PASS Case 1d: mutating/activating on A pauses while B is active; foreign doc B is strictly blocked", flush=True)

        # 1e. 用户把活动窗口切回 A（B 仍未保存打开）：无需重新 connect，Agent 自动恢复对 A 的验证操作
        user_doc_a = next(d["document"] for d in user_cli.call("doc list") if Path(d["path"]).resolve() == asm_a.resolve())
        user_cli.call("doc activate", {"document": user_doc_a})

        val_a = agent_cli.call("view validate", {"document": doc_a})
        assert val_a["assembly"]["activeComponents"] >= 1
        st_resumed = agent_cli.call("doc status")
        assert st_resumed["automationPaused"] is False, "切回 A 后 automationPaused 应自动清除"
        assert st_resumed["externalDocumentObserved"] is True, "曾观测到任务外文档的标记必须保留"
        print("PASS Case 1e: returning focus to A resumes validation without reconnect", flush=True)

        # 1f. 关闭 A 并请求释放进程时，必须保留共享进程和 B（只读装配体经 ForceRebuild3 后 SW 可能置位 saveFlag，需显式 discardChanges=True）
        close_a = agent_cli.call("doc close", {"document": doc_a, "discardChanges": True, "releaseProcess": True})
        assert close_a["closed"] is True and close_a["processReleased"] is False
        assert sw_proc.poll() is None, "共享 SOLIDWORKS 进程不得被关闭"
        print("PASS Case 1f: closing A preserves shared process and foreign document B", flush=True)

        # 清理 B，为用例 2 准备
        user_cli.call("doc close", {"document": doc_b_user, "discardChanges": True})
        assert not user_cli.call("doc list")

        # =====================================================================
        # 用例 2：A 被外部关闭并重新打开原路径，或换成同名不同路径 alt/AsmA.SLDASM，旧句柄失效
        # =====================================================================
        opened_a2 = agent_cli.call("doc open", {"path": str(asm_a), "readOnly": True})
        old_handle_a = opened_a2["document"]["document"]
        assert len(agent_cli.call("asm list", {"document": old_handle_a})) >= 1

        # 外部会话显式绑定 AsmA 后关闭并重开（同步验证增量 targetDocument 授权）
        user_cli.call("doc connect", {"launch": False, "processId": pid, "targetDocument": str(asm_a)})
        user_doc_a2 = next(d["document"] for d in user_cli.call("doc list") if Path(d["path"]).resolve() == asm_a.resolve())
        user_cli.call("doc close", {"document": user_doc_a2, "discardChanges": True})
        reopened_same = user_cli.call("doc open", {"path": str(asm_a), "readOnly": True})["document"]["document"]
        err_stale_same = agent_cli.call("asm list", {"document": old_handle_a}, expect_error=True)
        assert "句柄失效" in err_stale_same["error"] or "不存在" in err_stale_same["error"], err_stale_same

        user_cli.call("doc close", {"document": reopened_same, "discardChanges": True})
        reopened_alt = user_cli.call("doc open", {"path": str(alt_asm_a), "readOnly": True})["document"]["document"]
        err_stale_alt = agent_cli.call("asm list", {"document": old_handle_a}, expect_error=True)
        assert "句柄失效" in err_stale_alt["error"] or "不存在" in err_stale_alt["error"], err_stale_alt
        user_cli.call("doc close", {"document": reopened_alt, "discardChanges": True})
        print("PASS Case 2: closing and reopening same-path or same-name assembly invalidates stale handle", flush=True)

        # =====================================================================
        # 用例 3：共享未保存脏零件保存保护 + 活动草图写保护
        # =====================================================================
        # 外部用户先打开共享零件 PartA 并做未保存修改，再打开引用 PartA 的参考装配体 AsmB；
        # 随后 Agent 连接并显式打开/授权 AsmA（引用同一 PartA），尝试保存 AsmA -> 必须拦截！
        agent_cli.stop()
        opened_part_a_user = user_cli.call("doc open", {"path": str(part_a), "readOnly": False})
        doc_part_a_user = opened_part_a_user["document"]["document"]
        user_cli.call("sketch begin", {"document": doc_part_a_user, "planeIndex": 0})
        user_cli.call("sketch entities", {"document": doc_part_a_user, "entities": [
            {"kind": "circle", "center": [20, 15], "radiusMm": 2}
        ]})
        user_cli.call("sketch end", {"document": doc_part_a_user})
        opened_b2 = user_cli.call("doc open", {"path": str(asm_b), "readOnly": False})
        doc_b2 = opened_b2["document"]["document"]

        # 外部先打开可写 AsmA 并激活，Agent 仅通过 --target-document AsmA 显式授权 AsmA（不含 PartA 和 AsmB）
        opened_a_rw_user = user_cli.call("doc open", {"path": str(asm_a), "readOnly": False})
        doc_a_rw_user = opened_a_rw_user["document"]["document"]
        user_cli.call("doc activate", {"document": doc_a_rw_user})

        conn_a = agent_cli.call("doc connect", {"launch": False, "processId": pid, "targetDocument": str(asm_a)})
        doc_a_rw = next(d["document"] for d in conn_a["documents"] if Path(d["path"]).resolve() == asm_a.resolve())
        # 验证显式 targetDocument 只授权 AsmA，未将 PartA 和 AsmB 纳入授权
        assert next(d for d in conn_a["documents"] if d["document"] == doc_a_rw)["authorized"] is True
        assert next(d for d in conn_a["documents"] if Path(d["path"]).resolve() == asm_b.resolve())["external"] is True
        assert next(d for d in conn_a["documents"] if Path(d["path"]).resolve() == part_a.resolve())["external"] is True

        err_shared_save = agent_cli.call("doc save", {"document": doc_a_rw, "path": "", "overwrite": True}, expect_error=True)
        assert err_shared_save.get("errorCode") == "SW_SESSION_PAUSED" and "共享未保存" in err_shared_save["error"], err_shared_save
        print("PASS Case 3a: explicit targetDocument isolates foreign docs and blocks saving assembly with shared dirty part", flush=True)

        # 关闭上述共享测试文档
        agent_cli.call("doc close", {"document": doc_a_rw, "discardChanges": True})
        user_cli.call("doc close", {"document": doc_b2, "discardChanges": True})
        user_cli.call("doc close", {"document": doc_part_a_user, "discardChanges": True})

        # 用例 3b：授权零件进入草图编辑态时，冲突写操作报错保留现场，只读仍可用
        part_sketch = agent_cli.call("doc new", {"kind": "part"})["document"]
        agent_cli.call("sketch begin", {"document": part_sketch, "planeIndex": 0})
        docs_sk = agent_cli.call("doc list")
        sk_row = next(d for d in docs_sk if d["document"] == part_sketch)
        assert sk_row["activeSketch"] is not None
        # 草图编辑中再次 begin 必须报错并保留草图现场
        err_nested_sk = agent_cli.call("sketch begin", {"document": part_sketch, "planeIndex": 1}, expect_error=True)
        assert "草图" in err_nested_sk["error"]
        assert len(agent_cli.call("feature list", {"document": part_sketch})) > 0
        agent_cli.call("sketch end", {"document": part_sketch})
        agent_cli.call("doc close", {"document": part_sketch, "discardChanges": True})
        print("PASS Case 3b: active sketch conflict rejected while read-only inspection remains available", flush=True)

        # 确认实例文档已清空
        assert not user_cli.call("doc list")
        print("ALL COLLAB MULTIDOC CHECKS PASSED", flush=True)
    finally:
        # 先尽量清空测试创建的未保存临时文档，再停掉所有测试 daemon，最后退出测试启动的空 SW 实例
        try:
            cleanup_cli = CliSession(args.exe, "cleanup")
            try:
                cleanup_cli.call("doc connect", {"launch": False, "processId": pid})
                close_all_docs(cleanup_cli)
            finally:
                cleanup_cli.stop()
        except Exception:
            pass
        setup_cli.stop()
        agent_cli.stop()
        user_cli.stop()
        exit_owned_test_sw(pid, sw_proc)


if __name__ == "__main__":
    main()
