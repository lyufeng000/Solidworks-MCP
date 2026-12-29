"""SOLIDWORKS CLI (sw) + 热守护进程 + 批处理 + 真机建模端到端验收测试。

覆盖范围：
1. MCP 配置彻底拆除核验（mcp_config.json 无 solidworks、合法 JSON）
2. 全局 CLI 可达性与三层渐进式披露核验（全部已声明工具的覆盖 + 错误退出码）
3. 热 Daemon 生命周期、并发冷启动单实例保护、热延迟 (<200ms) 与优雅退出
4. SOLIDWORKS 真机端到端：只读探测、sw batch 多步建模（上视基准面矩形→完全定义→拉伸→倒角/圆角）、
   view validate / view geometry 几何与体积精度核验、view capture 无 base64 PNG 落盘校验、
   .sldprt 保存与无锁清理（若本测试拉起 SW 则 --release-process true 释放进程，绝不触碰用户已有文档）
5. 全局 Skill 与文档命令/参数一致性核验
"""
from __future__ import annotations

import argparse
import concurrent.futures
import hashlib
import json
import math
import os
import pathlib
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
from typing import Any

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
USER_HOME = pathlib.Path.home()
MCP_CONFIG_PATH = USER_HOME / ".gemini" / "config" / "mcp_config.json"
GLOBAL_SKILL_DIR = USER_HOME / ".agents" / "skills" / "solidworks"
if not GLOBAL_SKILL_DIR.is_dir():
    GLOBAL_SKILL_DIR = USER_HOME / ".codex" / "skills" / "solidworks"
CANDIDATE = os.getenv("SW_TEST_CLI")
if CANDIDATE:
    GLOBAL_SKILL_DIR = pathlib.Path(os.environ["SW_TEST_SKILL"])
REPO_SKILL_DIR = REPO_ROOT / "skills" / "solidworks"
DEFAULT_TEMP_DIR = pathlib.Path(tempfile.gettempdir()) / "sw-cli-test"
NON_PROJECT_CWD = USER_HOME


class CheckRunner:
    def __init__(self) -> None:
        self.results: list[dict[str, Any]] = []

    def check(self, name: str, ok: bool, details: Any = None) -> None:
        row = {"name": name, "passed": bool(ok), "details": details}
        self.results.append(row)
        print(json.dumps(row, ensure_ascii=False), flush=True)
        if not ok:
            raise AssertionError(f"Check failed: {name} | details={details}")


def run_sw(
    args: list[str],
    *,
    stdin_text: str | None = None,
    cwd: pathlib.Path = NON_PROJECT_CWD,
    timeout: int = 120,
) -> tuple[int, str, str, float]:
    t0 = time.perf_counter()
    proc = subprocess.run(
        [CANDIDATE or "sw", *args],
        input=stdin_text,
        text=True,
        capture_output=True,
        cwd=str(cwd),
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
    )
    elapsed_ms = (time.perf_counter() - t0) * 1000.0
    return proc.returncode, proc.stdout, proc.stderr, elapsed_ms


def sw_json(
    args: list[str],
    *,
    stdin_text: str | None = None,
    cwd: pathlib.Path = NON_PROJECT_CWD,
    timeout: int = 120,
    expect_ok: bool = True,
) -> tuple[dict[str, Any], float, str]:
    rc, out, err, ms = run_sw(args, stdin_text=stdin_text, cwd=cwd, timeout=timeout)
    try:
        payload = json.loads(out)
    except Exception as exc:
        raise AssertionError(
            f"sw {' '.join(args)} stdout is not valid JSON (rc={rc}): stdout={out[:400]!r} stderr={err[:400]!r}"
        ) from exc
    if expect_ok:
        if rc != 0 or not payload.get("ok"):
            raise AssertionError(
                f"sw {' '.join(args)} failed (rc={rc}): payload={payload} stderr={err[:400]!r}"
            )
    return payload, ms, out


def list_daemon_processes() -> list[dict[str, Any]]:
    ps = subprocess.run(
        [
            "pwsh",
            "-NoProfile",
            "-Command",
            (
                "Get-CimInstance Win32_Process | Where-Object { "
                "($_.Name -eq 'SolidworksMcp.exe' -or $_.Name -eq 'dotnet.exe') "
                "-and $_.CommandLine -like '*SolidworksMcp*' -and $_.CommandLine -like '*serve*' "
                "-and (!$env:SW_CLI_PIPE -or $_.CommandLine.Contains($env:SW_CLI_PIPE)) "
                "} | Select-Object ProcessId,Name | ConvertTo-Json"
            ),
        ],
        text=True,
        capture_output=True,
        encoding="utf-8",
        errors="replace",
        timeout=15,
    )
    raw = ps.stdout.strip()
    if not raw:
        return []
    data = json.loads(raw)
    return data if isinstance(data, list) else [data]


def parse_png_header(png_path: pathlib.Path) -> tuple[int, int, int]:
    raw = png_path.read_bytes()
    if len(raw) < 24 or raw[:8] != b"\x89PNG\r\n\x1a\n":
        raise AssertionError(f"Invalid PNG header for {png_path}: first 16 bytes={raw[:16]!r}")
    if raw[12:16] != b"IHDR":
        raise AssertionError(f"Missing IHDR chunk in {png_path}: {raw[12:16]!r}")
    width, height = struct.unpack(">II", raw[16:24])
    return width, height, len(raw)


def verify_mcp_removed(runner: CheckRunner) -> None:
    if not MCP_CONFIG_PATH.exists():
        runner.check(
            "1.1 MCP配置状态检查（无旧MCP配置文件）",
            True,
            {"path": str(MCP_CONFIG_PATH), "exists": False},
        )
        return
    raw = MCP_CONFIG_PATH.read_text(encoding="utf-8")
    data = json.loads(raw)
    servers = list(data.get("mcpServers", {}).keys())
    runner.check(
        "1.1 MCP配置未重复注册solidworks且JSON有效",
        "solidworks" not in servers,
        {"mcpServers": servers},
    )


def verify_cli_progressive_disclosure(runner: CheckRunner) -> dict[str, set[str]]:
    rc, out, err, ms = run_sw(["--help"])
    raw_lines = out.splitlines()
    runner.check(
        "2.1 非项目目录 sw --help 紧凑输出",
        rc == 0 and 10 <= len(raw_lines) <= 35 and "sw_extrude" not in out,
        {"rc": rc, "lines": len(raw_lines), "ms": round(ms, 1)},
    )

    groups = ["daemon", "doc", "sketch", "feature", "asm", "view", "select", "inspect", "sim", "batch"]
    group_stats: dict[str, int] = {}
    for g in groups:
        rc_g, out_g, err_g, _ = run_sw([g, "--help"])
        if rc_g != 0 or not out_g.strip():
            runner.check(f"2.2 分组 {g} --help", False, {"rc": rc_g, "stderr": err_g})
        group_stats[g] = len(out_g.splitlines())
    runner.check("2.2 全部10个一级分组 --help 可达", len(group_stats) == 10, group_stats)

    # Read all legacy tool names from source
    src_dir = REPO_ROOT / "src" / "SolidworksMcp"
    legacy_tools: set[str] = set()
    for cs in src_dir.glob("SwTools*.cs"):
        txt = cs.read_text(encoding="utf-8", errors="replace")
        for m in re.finditer(r'Name\s*=\s*"(sw_[^"]+)"', txt):
            legacy_tools.add(m.group(1))

    search_payload, _, _ = sw_json(["search", "sw_"])
    matches = search_payload.get("matches", [])
    mapped: dict[str, str] = {m["legacy"]: m["cmd"] for m in matches if m.get("legacy") and m.get("cmd")}
    missing = sorted(legacy_tools - set(mapped.keys()))
    extra = sorted(set(mapped.keys()) - legacy_tools)
    runner.check(
        f"2.3 sw search 覆盖全部 {len(legacy_tools)} 个底层能力零遗漏",
        "sw_addins" in legacy_tools and len(mapped) == len(legacy_tools) and not missing and not extra,
        {"sourceCount": len(legacy_tools), "mappedCount": len(mapped), "missing": missing, "extra": extra},
    )

    valid_cmds: dict[str, set[str]] = {}
    t0 = time.perf_counter()
    for legacy, cmd in sorted(mapped.items()):
        parts = cmd.split()
        rc_h, out_h, err_h, _ = run_sw([*parts, "--help"])
        if rc_h != 0 or not out_h.strip():
            runner.check(f"2.4 子命令帮助 {cmd}", False, {"rc": rc_h, "stderr": err_h})
        sch, _, _ = sw_json(["schema", *parts])
        flags = {"--json", "--json-file", "--stdin", "--pretty", "--help", "-h"}
        for par in sch.get("parameters", []):
            if par.get("flag"):
                flags.add(par["flag"])
                if par.get("type") in ("bool", "boolean"):
                    flags.add("--no-" + par["flag"].lstrip("-"))
            if par.get("name"):
                flags.add("--" + par["name"])
            for alias in par.get("aliases") or []:
                flags.add(alias if alias.startswith("-") else "--" + alias)
        valid_cmds[cmd] = flags
    elapsed_s = time.perf_counter() - t0
    runner.check(
        f"2.4 全部 {len(legacy_tools)} 项 <group> <action> --help 与 sw schema 校验通过",
        len(valid_cmds) == len(legacy_tools),
        {"count": len(valid_cmds), "elapsedSeconds": round(elapsed_s, 2)},
    )

    # Legacy schema lookup
    legacy_sch, _, _ = sw_json(["schema", "sw_extrude"])
    runner.check("2.5 sw schema <legacy_sw_name> 兼容", legacy_sch.get("command") == "feature extrude", legacy_sch.get("command"))

    # Parameter error exit code checks
    err_cases = [
        (["no-such-group"], 2),
        (["doc", "no-such-action"], 2),
        (["feature", "extrude", "--bogus-flag", "1"], 2),
        (["feature", "extrude", "--depth-mm", "NaNValue"], 2),
    ]
    err_summary = []
    for argv, expected_rc in err_cases:
        rc_e, out_e, err_e, _ = run_sw(argv)
        parsed = json.loads(out_e) if out_e.strip().startswith("{") else None
        ok_case = rc_e == expected_rc and parsed is not None and parsed.get("ok") is False and bool(parsed.get("error"))
        err_summary.append({"argv": argv, "rc": rc_e, "code": parsed.get("code") if parsed else None})
        if not ok_case:
            runner.check("2.6 参数错误退出码与提示", False, {"argv": argv, "rc": rc_e, "stdout": out_e, "stderr": err_e})
    runner.check("2.6 参数错误退出码(2)与可读JSON错误提示", True, err_summary)

    # Built-in doctor & skill status (zero daemon, zero SW start)
    doc_payload, doc_ms, _ = sw_json(["doctor"])
    doc_data = doc_payload.get("data", {})
    runner.check(
        "2.7 sw doctor 只读自检通过且不启动SW",
        doc_data.get("passed") is True
        and doc_data.get("startsSolidworks") is False
        and doc_data.get("cli", {}).get("toolCount") == len(legacy_tools)
        and doc_data.get("solidworks", {}).get("coreInteropsPassed") is True,
        {"ms": round(doc_ms, 1), "targetYear": doc_data.get("cli", {}).get("targetYear")},
    )

    sk_payload, sk_ms, _ = sw_json(["skill", "status"])
    sk_data = sk_payload.get("data", {})
    sk_hosts = sk_data.get("hosts", [])
    managed_hosts = [h for h in sk_hosts if h.get("installed") and h.get("ownership") == "managed"]
    managed_out_of_sync = [h.get("host") for h in managed_hosts if not h.get("inSync")]
    plugin_out_of_sync = [
        h.get("host") for h in sk_hosts if h.get("installed") and h.get("ownership") == "plugin" and not h.get("inSync")
    ]
    runner.check(
        "2.8 检查内置 Skill 与目标目录",
        sk_data.get("bundledAvailable") is True and (
            (GLOBAL_SKILL_DIR / "SKILL.md").is_file() if CANDIDATE else
            sk_data.get("installedHostCount", 0) >= 1 and not managed_out_of_sync),
        {
            "ms": round(sk_ms, 1),
            "installedHostCount": sk_data.get("installedHostCount"),
            "managedOutOfSync": managed_out_of_sync,
            "pluginOutOfSync": plugin_out_of_sync,
        },
    )
    return valid_cmds


def verify_daemon_lifecycle(runner: CheckRunner) -> None:
    # Ensure clean stopped state first
    sw_json(["daemon", "stop"])
    time.sleep(0.4)

    # Cold auto-start via doc capabilities
    cap_payload, cold_ms, _ = sw_json(["doc", "capabilities"])
    api_info = cap_payload.get("data", {}).get("api", {})
    runner.check(
        "3.1 首次业务命令自动冷拉起Daemon成功",
        api_info.get("interfaces", 0) > 100,
        {"coldMs": round(cold_ms, 1), "api": api_info},
    )

    # 3 consecutive hot queries
    hot_cap_ms: list[float] = []
    for _ in range(3):
        _, ms, _ = sw_json(["doc", "capabilities"])
        hot_cap_ms.append(round(ms, 1))
    hot_status_ms: list[float] = []
    status_pids: set[int] = set()
    for _ in range(3):
        st, ms, _ = sw_json(["daemon", "status"])
        hot_status_ms.append(round(ms, 1))
        status_pids.add(st["data"]["pid"])
    runner.check(
        "3.2 连续3次热查询单次延迟 < 200ms",
        max(hot_cap_ms) < 200.0 and max(hot_status_ms) < 200.0 and len(status_pids) == 1,
        {"docCapabilitiesMs": hot_cap_ms, "daemonStatusMs": hot_status_ms, "daemonPid": next(iter(status_pids))},
    )

    # Concurrent cold start protection (single instance lock)
    sw_json(["daemon", "stop"])
    time.sleep(0.5)
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as ex:
        futs = [ex.submit(sw_json, ["doc", "capabilities"]) for _ in range(4)]
        conc_results = [f.result() for f in futs]
    conc_ms = [round(r[1], 1) for r in conc_results]
    procs_after_conc = list_daemon_processes()
    st_conc, _, _ = sw_json(["daemon", "status"])
    runner.check(
        "3.3 并发冷启动单实例锁保护",
        len(procs_after_conc) == 1 and st_conc["data"]["running"] is True,
        {"concurrentMs": conc_ms, "daemonProcs": procs_after_conc, "requestsHandled": st_conc["data"]["requestsHandled"]},
    )

    # Graceful stop
    stop_res, stop_ms, _ = sw_json(["daemon", "stop"])
    time.sleep(0.4)
    st_after, _, _ = sw_json(["daemon", "status"])
    procs_after_stop = list_daemon_processes()
    runner.check(
        "3.4 daemon stop 优雅退出且无残留进程",
        stop_res["data"]["stopped"] is True and st_after["data"]["running"] is False and len(procs_after_stop) == 0,
        {"stopMs": round(stop_ms, 1), "runningAfter": st_after["data"]["running"], "procsAfter": procs_after_stop},
    )


def verify_solidworks_e2e(runner: CheckRunner, temp_dir: pathlib.Path, keep_temp: bool) -> None:
    temp_dir.mkdir(parents=True, exist_ok=False)

    launched_by_test = False
    created_doc: str | None = None
    original_active: str | None = None
    before_docs: list[dict[str, Any]] = []
    extra_cleanup_files: list[pathlib.Path] = []

    try:
        # 4.1 Read-only probe first
        status_res, _, _ = sw_json(["doc", "status"])
        sw_status = status_res["data"]
        all_procs = sw_status.get("allProcesses") or []
        runner.check("4.1 sw doc status 无阻塞只读探测", True, {"processAlive": sw_status.get("processAlive"), "allProcessesCount": len(all_procs)})

        expected_pid = os.getenv("SW_TEST_PROCESS_ID")
        if expected_pid:
            result, _, _ = sw_json(["doc", "connect", "--stdin"], stdin_text=json.dumps(
                {"launch": False, "processId": int(expected_pid), "closeEmptyInstances": False}))
            conn_data = result["data"]
            before_docs = conn_data["documents"]
            runner.check("4.2 连接指定的空白测试实例", conn_data["processId"] == int(expected_pid)
                         and not before_docs and not conn_data["runningCommand"], {"processId": conn_data["processId"]})
        else:
            rc_probe, out_probe, _, _ = run_sw(["doc", "connect", "--launch", "false"])
            probe_json = json.loads(out_probe) if out_probe.strip().startswith("{") else {"ok": False}
            if rc_probe == 0 and probe_json.get("ok"):
                conn_data = probe_json["data"]
            else:
                conn_res, launch_ms, _ = sw_json(["doc", "connect", "--launch", "true"], timeout=180)
                conn_data = conn_res["data"]
                launched_by_test = conn_data.get("launchedBySession") is True
            before_docs = conn_data.get("documents", [])
            original_active = next((d["document"] for d in before_docs if d.get("active")), None)
            runner.check(
                "4.2 连接 SOLIDWORKS 实例成功",
                conn_data.get("processId", 0) > 0,
                {"processId": conn_data.get("processId")},
            )

        # 4.3 Multi-step sw batch modeling on Top Plane:
        # Step 1: doc new (part)
        # Step 2: feature list (verify planeIndex=1 is Top Plane / 上视基准面)
        # Step 3: sketch begin on planeIndex=1 (Top Plane)
        # Step 4: sketch entities: centered rectangle [-40, -25] to [40, 25] (80 x 50 mm)
        # Step 5: sketch fully-define
        # Step 6: sketch end
        # Step 7: feature extrude depthMm=20 -> exact volume = 80*50*20 = 80000 mm^3
        # Step 8: view validate (precise=true) -> verify base block before chamfer/fillet
        # Step 9: view geometry (kind=edges) -> retrieve edges
        batch_plan = {
            "stopOnError": True,
            "steps": [
                {"id": "doc", "cmd": "doc new", "args": {"kind": "part"}},
                {"id": "tree", "cmd": "feature list", "args": {"document": "$doc.document"}},
                {"id": "sk", "cmd": "sketch begin", "args": {"document": "$doc.document", "planeIndex": 1}},
                {
                    "id": "rect",
                    "cmd": "sketch entities",
                    "args": {
                        "document": "$doc.document",
                        "entities": [{"kind": "rectangle", "start": [0, 0], "end": [80, 50]}],
                    },
                },
                {"id": "fd", "cmd": "sketch fully-define", "args": {"document": "$doc.document"}},
                {"id": "sk_end", "cmd": "sketch end", "args": {"document": "$doc.document"}},
                {
                    "id": "boss",
                    "cmd": "feature extrude",
                    "args": {
                        "document": "$doc.document",
                        "sketch": "$prev.feature.ref",
                        "depthMm": 20,
                        "name": "CliE2EBoss",
                    },
                },
                {"id": "val_base", "cmd": "view validate", "args": {"document": "$doc.document", "precise": True}},
                {"id": "edges", "cmd": "view geometry", "args": {"document": "$doc.document", "kind": "edges", "limit": 100}},
            ],
        }
        batch_res, batch_ms, _ = sw_json(["batch", "--stdin"], stdin_text=json.dumps(batch_plan, ensure_ascii=False), timeout=180)
        batch_data = batch_res.get("data", batch_res)
        step_map = {r["id"]: r for r in batch_data["results"]}
        created_doc = step_map["doc"]["data"]["document"]

        # Verify Top Plane was planeIndex=1
        planes = [f["name"] for f in step_map["tree"]["data"] if f.get("type") == "RefPlane"]
        top_plane_name = planes[1] if len(planes) > 1 else ""
        is_top_plane = ("上视" in top_plane_name) or ("Top" in top_plane_name)

        fd_status = step_map["fd"]["data"].get("constrainedStatus")
        val_base = step_map["val_base"]["data"]
        base_vol = val_base["volumeMm3"]
        base_box = val_base["exactBoxesMm"][0]
        base_spans = sorted([base_box[3] - base_box[0], base_box[4] - base_box[1], base_box[5] - base_box[2]])
        edges_items = step_map["edges"]["data"]["items"]

        runner.check(
            "4.3 sw batch 单次多步建模板块（上视基准面→矩形→完全定义→拉伸→核验→读边）",
            batch_data["ok"] is True
            and batch_data["completed"] == 9
            and is_top_plane
            and fd_status == 3
            and not val_base["featureIssues"]
            and val_base["allSketchesFullyConstrained"] is True
            and math.isclose(base_vol, 80000.0, abs_tol=1e-4)
            and all(math.isclose(a, b, abs_tol=1e-6) for a, b in zip(base_spans, [20.0, 50.0, 80.0]))
            and len(edges_items) == 12,
            {
                "batchMs": round(batch_ms, 1),
                "completed": batch_data["completed"],
                "topPlaneName": top_plane_name,
                "constrainedStatus": fd_status,
                "baseVolumeMm3": base_vol,
                "baseBoxMm": base_box,
                "edgeCount": len(edges_items),
            },
        )

        # 4.4 Add Fillet (R=3mm) on one 80mm edge and Chamfer (2mm x 45deg) on an opposite 80mm edge
        # Pick two 80mm edges that do not share any vertex (distance between midpoints > 20mm)
        def edge_length(e: dict[str, Any]) -> float:
            s, t = e.get("startMm"), e.get("endMm")
            if s and t and len(s) == 3 and len(t) == 3:
                return math.sqrt(sum((a - b) ** 2 for a, b in zip(s, t)))
            return 0.0

        def edge_center(e: dict[str, Any]) -> tuple[float, float, float]:
            s, t = e.get("startMm") or [0, 0, 0], e.get("endMm") or [0, 0, 0]
            return ((s[0] + t[0]) / 2.0, (s[1] + t[1]) / 2.0, (s[2] + t[2]) / 2.0)

        long_edges = [e for e in edges_items if abs(edge_length(e) - 80.0) < 0.5]
        # Find two diagonally opposite 80mm edges (furthest apart in center distance)
        best_pair = None
        best_dist = -1.0
        for i in range(len(long_edges)):
            for j in range(i + 1, len(long_edges)):
                c1, c2 = edge_center(long_edges[i]), edge_center(long_edges[j])
                d = math.sqrt(sum((a - b) ** 2 for a, b in zip(c1, c2)))
                if d > best_dist:
                    best_dist = d
                    best_pair = (long_edges[i], long_edges[j])
        assert best_pair is not None, f"Could not find opposite 80mm edges from {edges_items}"

        fillet_edge, chamfer_edge_orig = best_pair
        fillet_center = edge_center(fillet_edge)
        fillet_r = 3.0
        chamfer_w = 2.0

        # Apply fillet first (B-rep rebuild invalidates previous COM IEdge handles)
        fillet_res, fillet_ms, _ = sw_json(
            [
                "feature",
                "fillet",
                "--document",
                created_doc,
                "--edges",
                fillet_edge["handle"],
                "--radius-mm",
                str(fillet_r),
                "--name",
                "CliE2EFillet",
            ]
        )
        # Re-query fresh edges after fillet rebuild and pick the diagonally opposite 80mm straight edge
        edges2_res, _, _ = sw_json(["view", "geometry", "--document", created_doc, "--kind", "edges", "--limit", "100"])
        edges2 = edges2_res["data"]["items"]
        long_edges2 = [e for e in edges2 if abs(edge_length(e) - 80.0) < 0.5]
        chamfer_edge = max(
            long_edges2,
            key=lambda e: math.sqrt(sum((a - b) ** 2 for a, b in zip(edge_center(e), fillet_center))),
        )

        finish_batch = {
            "stopOnError": True,
            "steps": [
                {
                    "id": "chamfer",
                    "cmd": "feature chamfer",
                    "args": {
                        "document": created_doc,
                        "edges": [chamfer_edge["handle"]],
                        "widthMm": chamfer_w,
                        "angleDeg": 45,
                        "name": "CliE2EChamfer",
                    },
                },
                {"id": "val_final", "cmd": "view validate", "args": {"document": created_doc, "precise": True}},
                {"id": "faces", "cmd": "view geometry", "args": {"document": created_doc, "kind": "faces", "limit": 100}},
            ],
        }
        fin_res, fin_ms, _ = sw_json(["batch", "--stdin"], stdin_text=json.dumps(finish_batch, ensure_ascii=False), timeout=120)
        fin_data = fin_res.get("data", fin_res)
        fin_map = {r["id"]: r for r in fin_data["results"]}
        val_final = fin_map["val_final"]["data"]
        faces_after = fin_map["faces"]["data"]["items"]

        # Exact theoretical volume: 80000 - 80 * R^2 * (1 - pi/4) - 80 * 0.5 * W^2
        expected_vol = 80000.0 - 80.0 * (fillet_r ** 2) * (1.0 - math.pi / 4.0) - 80.0 * 0.5 * (chamfer_w ** 2)
        actual_vol = val_final["volumeMm3"]
        final_box = val_final["exactBoxesMm"][0]
        final_spans = sorted([final_box[3] - final_box[0], final_box[4] - final_box[1], final_box[5] - final_box[2]])

        runner.check(
            "4.4 圆角+倒角特征及 view validate / view geometry 精确体积与包围盒核验",
            fillet_res["ok"] is True
            and fin_data["ok"] is True
            and not val_final["featureIssues"]
            and val_final["solidBodies"] == 1
            and math.isclose(actual_vol, expected_vol, abs_tol=1e-3)
            and all(math.isclose(a, b, abs_tol=1e-6) for a, b in zip(final_spans, [20.0, 50.0, 80.0]))
            and len(faces_after) == 8,
            {
                "filletMs": round(fillet_ms, 1),
                "finishBatchMs": round(fin_ms, 1),
                "expectedVolumeMm3": round(expected_vol, 6),
                "actualVolumeMm3": round(actual_vol, 6),
                "volumeErrorMm3": round(abs(actual_vol - expected_vol), 7),
                "finalBoxMm": final_box,
                "faceCount": len(faces_after),
            },
        )

        # 4.5 Verify CLI shortcut `sw select --document <doc> --read-only true` & legacy `sw call sw_validate`
        sel_res, _, _ = sw_json(["select", "--document", created_doc, "--read-only", "true"])
        call_res, _, _ = sw_json(["call", "sw_validate", "--document", created_doc])
        runner.check(
            "4.5 sw select 快捷写法与 sw call 兼容入口",
            sel_res["ok"] is True and call_res["ok"] is True and call_res["data"]["solidBodies"] == 1,
            {"selectionCount": sel_res["data"].get("selectionCount"), "callSolidBodies": call_res["data"]["solidBodies"]},
        )

        # 4.6 view capture: compact JSON (NO base64!), valid PNG file with exact header & dimensions
        cap_out = temp_dir / "iso_capture.png"
        cap_res, cap_ms, cap_raw_stdout = sw_json(
            ["view", "capture", "--document", created_doc, "--out", str(cap_out), "--view", "7", "--width", "1280", "--height", "960"]
        )
        cap_data = cap_res["data"]
        saved_png = pathlib.Path(cap_data["path"])
        png_w, png_h, png_bytes = parse_png_header(saved_png)
        runner.check(
            "4.6 sw view capture 精简JSON(无base64)且PNG文件头/尺寸有效",
            len(cap_raw_stdout) < 1024
            and "base64" not in cap_raw_stdout.lower()
            and "ivbor" not in cap_raw_stdout.lower()
            and saved_png.exists()
            and png_bytes > 1024
            and png_w == cap_data["width"] == 1280
            and png_h == cap_data["height"] == 960
            and cap_data.get("format", "").lower() == "png",
            {
                "captureMs": round(cap_ms, 1),
                "stdoutLen": len(cap_raw_stdout),
                "path": str(saved_png),
                "pngWidth": png_w,
                "pngHeight": png_h,
                "pngBytes": png_bytes,
            },
        )

        # Also test default --out capture path (without --out)
        cap_def_res, _, cap_def_raw = sw_json(["view", "capture", "--document", created_doc, "--view", "7"])
        def_png = pathlib.Path(cap_def_res["data"]["path"])
        extra_cleanup_files.append(def_png)
        dw, dh, dbytes = parse_png_header(def_png)
        runner.check(
            "4.7 sw view capture 默认落盘目录有效且无base64",
            len(cap_def_raw) < 1024 and def_png.exists() and dbytes > 1024 and dw > 0 and dh > 0,
            {"defaultPath": str(def_png), "width": dw, "height": dh, "bytes": dbytes},
        )

        # 4.8 Save temporary .sldprt to temp_dir
        part_path = temp_dir / "cli_e2e_part.SLDPRT"
        save_res, save_ms, _ = sw_json(
            ["doc", "save", "--document", created_doc, "--path", str(part_path), "--overwrite", "true"]
        )
        runner.check(
            "4.8 保存临时 .sldprt 到临时目录",
            save_res["ok"] is True and part_path.exists() and part_path.stat().st_size > 1024,
            {"saveMs": round(save_ms, 1), "path": str(part_path), "sizeBytes": part_path.stat().st_size},
        )

    finally:
        # Fallback: if exception occurred mid-batch after launching SW, find any created doc
        if created_doc is None and launched_by_test:
            try:
                rc_l, out_l, _, _ = run_sw(["doc", "list"], timeout=15)
                if rc_l == 0:
                    dl = json.loads(out_l).get("data") or []
                    own = [d for d in dl if d.get("createdBySession") and not d.get("path")]
                    if len(own) == 1:
                        created_doc = own[0].get("document")
            except Exception:
                pass
        # Close ONLY the document we created; release SW process ONLY if we launched it!
        if created_doc:
            close_args = [
                "doc",
                "close",
                "--document",
                created_doc,
                "--discard-changes",
                "true",
                "--release-process",
                "true" if launched_by_test else "false",
            ]
            rc_c, out_c, err_c, _ = run_sw(close_args, timeout=60)
            close_ok = rc_c == 0 and json.loads(out_c).get("ok") is True
            runner.check(
                "4.9 关闭测试零件(并按需释放本测试拉起的SW进程)",
                close_ok,
                {"launchedByTest": launched_by_test, "rc": rc_c, "stdout": out_c.strip()[:300], "stderr": err_c.strip()[:200]},
            )
            created_doc = None

        if original_active and not launched_by_test:
            run_sw(["doc", "activate", "--document", original_active], timeout=30)

        if launched_by_test:
            # Verify SW process exited cleanly and no dialogs remain
            time.sleep(1.0)
            st_end, _, _ = sw_json(["doc", "status"])
            d_end = st_end["data"]
            runner.check(
                "4.10 测试结束后无残留SW进程与弹窗",
                d_end.get("processAlive") is False and d_end.get("dialogCount", 0) == 0,
                {"processAlive": d_end.get("processAlive"), "dialogCount": d_end.get("dialogCount"), "allProcesses": d_end.get("allProcesses")},
            )
        else:
            # Verify user's pre-existing documents were untouched
            after_res, _, _ = sw_json(["doc", "list"])
            after_docs = after_res["data"]
            before_set = {(d.get("path"), d.get("title"), d.get("dirty")) for d in before_docs}
            after_set = {(d.get("path"), d.get("title"), d.get("dirty")) for d in after_docs}
            runner.check(
                "4.10 用户原有文档集合与修改状态完全未受影响",
                before_set == after_set,
                {"before": before_docs, "after": after_docs},
            )

        # Clean up default capture file created during test
        for f in extra_cleanup_files:
            if f.exists():
                f.unlink()

        # Verify no file lock on .sldprt and clean up temp dir
        if not keep_temp and temp_dir.exists():
            shutil.rmtree(temp_dir)
            runner.check("4.11 测试临时产物无文件锁并已清理干净", not temp_dir.exists(), {"tempDir": str(temp_dir)})


def verify_skill_consistency(runner: CheckRunner, valid_cmds: dict[str, set[str]]) -> None:
    expected_files = [
        "SKILL.md",
        "agents/openai.yaml",
        "scripts/setup.ps1",
        "scripts/update.ps1",
        "references/installation.md",
        "references/3d-print.md",
        "references/parts-and-batch.md",
        "references/assemblies.md",
        "references/native-workflows.md",
        "references/analysis-and-sim.md",
        "references/api-escape-hatch.md",
    ]
    repo_files = sorted(str(p.relative_to(REPO_SKILL_DIR)).replace("\\", "/") for p in REPO_SKILL_DIR.rglob("*") if p.is_file())
    global_files = sorted(str(p.relative_to(GLOBAL_SKILL_DIR)).replace("\\", "/") for p in GLOBAL_SKILL_DIR.rglob("*") if p.is_file() and p.name != ".sw-managed.sha256")
    hashes_ok = repo_files == global_files and all(f in global_files for f in expected_files)
    if hashes_ok:
        for rel in expected_files:
            h1 = hashlib.sha256((REPO_SKILL_DIR / rel).read_bytes()).hexdigest()
            h2 = hashlib.sha256((GLOBAL_SKILL_DIR / rel).read_bytes()).hexdigest()
            if h1 != h2:
                hashes_ok = False
                break
    runner.check(
        "5.1 全局 Skill 目录文件完整且与仓库一致",
        hashes_ok,
        {"files": global_files},
    )

    builtin_cmds: dict[str, set[str]] = {
        "daemon status": {"--pretty", "--help", "-h"},
        "daemon start": {"--idle-minutes", "--pretty", "--help", "-h"},
        "daemon stop": {"--pretty", "--help", "-h"},
        "daemon restart": {"--idle-minutes", "--pretty", "--help", "-h"},
        "daemon serve": {"--idle-minutes", "--pretty", "--help", "-h"},
        "doctor": {"--sw-install-dir", "--pretty", "--help", "-h"},
        "skill dedupe": {"--pretty", "--help", "-h"},
        "skill status": {"--source", "--pretty", "--help", "-h"},
        "skill install": {"--target", "--source", "--adopt", "--pretty", "--help", "-h"},
        "skill sync": {"--target", "--source", "--adopt", "--pretty", "--help", "-h"},
        "skill uninstall": {"--target", "--pretty", "--help", "-h"},
        "batch": {"--file", "--stdin", "--json", "--pretty", "--help", "-h"},
        "schema": {"--pretty", "--help", "-h"},
        "search": {"--pretty", "--help", "-h"},
        "call": {"--json", "--json-file", "--stdin", "--pretty", "--help", "-h"},
        "select": valid_cmds["select select"],
    }
    for operation in ("agent", "status", "policy", "history", "check", "plan", "apply", "rollback", "cleanup", "repair"):
        builtin_cmds[f"update {operation}"] = {"--if-due", "--mode", "--version", "--from-zip", "--expected-sha256",
                                              "--channel", "--bin-dir", "--policy", "--skill-target", "--skip-skill",
                                              "--migrate", "--help", "--json"}
    docs = [GLOBAL_SKILL_DIR / "SKILL.md", *sorted((GLOBAL_SKILL_DIR / "references").glob("*.md")), REPO_ROOT / "README.md"]
    groups = {"daemon", "doctor", "skill", "update", "doc", "sketch", "feature", "asm", "view", "select", "inspect", "sim", "batch", "schema", "search", "call"}
    issues: list[str] = []
    checked = 0

    for doc in docs:
        text = doc.read_text(encoding="utf-8")
        snippets = re.findall(r"`(sw [^`]+)`", text)
        for line in text.splitlines():
            s = line.strip()
            if s.startswith("sw ") or "| sw " in s:
                m = re.search(r"(sw [a-z0-9_-].*)$", s)
                if m:
                    snippets.append(m.group(1))
        for snip in snippets:
            snip_clean = snip.split("#")[0].strip()
            if " | " in snip_clean:
                continue
            tokens = snip_clean.split()
            if len(tokens) < 2 or tokens[0] != "sw":
                continue
            g = tokens[1]
            if g.startswith("<") or g.startswith("-") or g not in groups:
                continue
            if g == "select" and (len(tokens) == 2 or tokens[2].startswith("-")):
                cmd_key, rest = "select", tokens[2:]
            elif g in ("doctor", "batch", "schema", "search", "call"):
                cmd_key, rest = g, tokens[2:]
            else:
                if len(tokens) < 3 or tokens[2].startswith("<") or tokens[2].startswith("-") or "*" in tokens[2]:
                    continue
                a = tokens[2].rstrip(".,;:)）")
                if "/" in a or "|" in a:
                    continue
                cmd_key, rest = f"{g} {a}", tokens[3:]
            checked += 1
            if cmd_key not in valid_cmds and cmd_key not in builtin_cmds:
                issues.append(f"{doc.name}: unknown cmd `{cmd_key}` in `{snip_clean}`")
                continue
            allowed = valid_cmds.get(cmd_key) or builtin_cmds[cmd_key]
            for tok in rest:
                if tok.startswith("--") and tok not in ("--flag", "--no-flag", "--kebab-case", "--camelCase", "--..."):
                    flag = tok.rstrip(".,;:)）`\"'").split("=", 1)[0]
                    if cmd_key == "call":
                        continue
                    if flag not in allowed:
                        issues.append(f"{doc.name}: unknown flag `{flag}` for `{cmd_key}` in `{snip_clean}`")

    runner.check(
        "5.2 Skill与README全部sw命令及flag与实际CLI 100%匹配",
        len(issues) == 0 and checked >= 50,
        {"checkedReferences": checked, "issues": issues},
    )

    p3d = (GLOBAL_SKILL_DIR / "references" / "3d-print.md").read_text(encoding="utf-8")
    required_3d = [
        ("MMGS", "MMGS"),
        ("按用户设备核实", "用户提供"),
        ("打印包络输入", "buildVolumeMm"),
        ("未核实尺寸", "unknown"),
        ("不自动拆件", "不自动拆件"),
        ("配合校准", "试片"),
        ("成形方向", "pullDirection"),
        ("完全定义", "完全定义"),
        ("双模式交付-协同", "人机实时协同模式"),
        ("双模式交付-离线释放", "--release-process true"),
        ("项目保存路径", "./outputs/<项目名>/"),
    ]
    missing_3d = [label for label, needle in required_3d if needle not in p3d]
    runner.check(
        "5.3 打印尺寸按用户输入、试片校准与交付模式",
        len(missing_3d) == 0 and not re.search(r"\d+\s*[×x]\s*\d+\s*[×x]\s*\d+\s*mm", p3d),
        {"checkedNorms": len(required_3d), "missing": missing_3d},
    )


def main() -> int:
    parser = argparse.ArgumentParser(description="SOLIDWORKS CLI (sw) 全面端到端验收测试")
    parser.add_argument("--temp-dir", type=pathlib.Path, default=DEFAULT_TEMP_DIR)
    parser.add_argument("--keep-temp", action="store_true", help="保留临时产物目录以便人工复查")
    args = parser.parse_args()

    runner = CheckRunner()
    try:
        if CANDIDATE:
            if not os.getenv("SW_TEST_PROCESS_ID") or not os.getenv("SW_CLI_PIPE") or GLOBAL_SKILL_DIR.exists():
                raise ValueError("候选 CLI 验收需要独立管道、空实例和新的 Skill 目录")
            sw_json(["skill", "sync", "--target", str(GLOBAL_SKILL_DIR)])
            runner.check("1.1 隔离安装候选 Skill", (GLOBAL_SKILL_DIR / "SKILL.md").is_file())
        else:
            verify_mcp_removed(runner)
        valid_cmds = verify_cli_progressive_disclosure(runner)
        verify_daemon_lifecycle(runner)
        verify_solidworks_e2e(runner, args.temp_dir, args.keep_temp)
        verify_skill_consistency(runner, valid_cmds)
    finally:
        # Leave daemon cleanly stopped at the very end
        try:
            run_sw(["daemon", "stop"], timeout=15)
        except Exception:
            pass

    passed = sum(1 for r in runner.results if r["passed"])
    print(f"\nALL CHECKS PASSED: {passed}/{len(runner.results)}", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
