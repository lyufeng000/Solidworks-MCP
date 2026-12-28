"""SOLIDWORKS 全建模功能单会话快速自验收脚本（面向 sw CLI）。

定位：
- 在单个 SOLIDWORKS 实例 + 单个热 Daemon 内串行跑完全部核心建模能力，目标 1~3 分钟出确定性 PASS/FAIL。
- 全部数值、几何、拓扑、装配干涉、弹窗状态与截图完整性均由脚本硬断言，不依赖人工或 Agent 复核。
- 默认通过后自动清理临时文件并释放本脚本拉起的 SW 进程；失败时或传入 --keep-artifacts 时保留现场产物与 PNG 截图。
- 适用于开发期快速回归、发版前冒烟及跨版本（如 SW 2026）迁移初验；正式发版全量验收仍以 scripts/verify.ps1 为准。

覆盖能力组（全部走真实 sw CLI）：
  doc / sketch / feature / asm / view / select / batch / daemon
  - 基础零件：sw batch、草图完全定义、驱动尺寸新增/修改/恢复、拉伸凸台与切除、2D 线性阵列、圆周阵列、圆角、倒角、关闭重开持久引用
  - 高阶特征：旋转成型、偏置参考基准面、两截面锥体放样、90° 空心弯管扫描（轮廓凸台 + 圆孔切除）、三次 B-spline 样条导引放样 + curve-check
  - 装配体：组件插入、列表位姿矩阵、上下文实体映射、刻意重叠精确干涉体积、平移变换、面重合配合与零干涉复核
  - 交付与底层：.SLDPRT/.SLDASM/.step/.stl 导出、view capture 精简 JSON 与 PNG 像素方差防废图校验、原生 COM api-search/describe/invoke、可选 OCCT STEP 独立内核复核
"""
from __future__ import annotations

import argparse
import json
import math
import os
import pathlib
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import zlib
from typing import Any

PI = math.pi
VOL_TOL = 1e-4
BOX_TOL = 1e-7
CURVE_TOL = 1e-6
SPLINE_READBACK_TOL = 1e-7
INTERF_TOL = 1e-5
POS_TOL = 1e-6


def dismiss_utf8_startup_dialog(pid: int) -> bool:
    """仅关闭本机开启 Windows Beta UTF-8 区域设置时 SOLIDWORKS 弹出的已知启动提示，绝不触碰任何未知弹窗。"""
    shell = shutil.which("pwsh") or shutil.which("powershell")
    if not shell or pid <= 0:
        return False
    ps = f"""
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root = [System.Windows.Automation.AutomationElement]::RootElement
$pidCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, {pid})
$dlgCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ClassNameProperty, "#32770")
$candidates = [System.Collections.Generic.List[System.Windows.Automation.AutomationElement]]::new()
foreach ($w in $root.FindAll([System.Windows.Automation.TreeScope]::Children, $pidCond)) {{
    if ($w.Current.ClassName -eq "#32770") {{ $candidates.Add($w) }}
    foreach ($d in $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $dlgCond)) {{
        $candidates.Add($d)
    }}
}}
foreach ($d in $candidates) {{
    $all = $d.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $isUtf8 = $false; $okBtn = $null
    foreach ($el in $all) {{
        $nm = $el.Current.Name
        if ($nm -like "*Unicode UTF-8*" -or $nm -like "*UTF-8*") {{ $isUtf8 = $true }}
        if ($el.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and ($nm -eq "确定" -or $nm -eq "OK")) {{ $okBtn = $el }}
    }}
    if ($isUtf8 -and $okBtn) {{
        $okBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output "DISMISSED"
        break
    }}
}}
"""
    try:
        cp = subprocess.run([shell, "-NoProfile", "-Command", ps], capture_output=True, text=True, encoding="utf-8", timeout=15)
        return "DISMISSED" in cp.stdout
    except Exception:
        return False


class QuickAcceptError(RuntimeError):
    """单步验收断言或命令执行失败。"""


def parse_and_verify_png(path: pathlib.Path, expected_w: int, expected_h: int) -> dict[str, Any]:
    """纯标准库解码 8-bit RGB/RGBA PNG，校验文件头、尺寸及非纯色像素方差（拦截黑屏/白屏废图）。"""
    data = path.read_bytes()
    if len(data) < 64 or data[:8] != b"\x89PNG\r\n\x1a\n":
        raise QuickAcceptError(f"PNG 魔数无效: {path}")

    pos = 8
    width = height = bit_depth = color_type = 0
    idat_chunks: list[bytes] = []
    while pos + 8 <= len(data):
        length, chunk_type = struct.unpack(">I4s", data[pos : pos + 8])
        pos += 8
        chunk_data = data[pos : pos + length]
        pos += length + 4  # skip CRC
        if chunk_type == b"IHDR":
            width, height, bit_depth, color_type, _comp, _filt, interlace = struct.unpack(">IIBBBBB", chunk_data)
            if interlace != 0:
                raise QuickAcceptError(f"不支持隔行 PNG 校验: {path}")
        elif chunk_type == b"IDAT":
            idat_chunks.append(chunk_data)
        elif chunk_type == b"IEND":
            break

    if width != expected_w or height != expected_h:
        raise QuickAcceptError(f"PNG 尺寸不符: 期望 {expected_w}x{expected_h}，实际 {width}x{height}")

    # 8-bit RGB (color_type=2) or RGBA (color_type=6) pixel non-blank check
    distinct_samples: set[tuple[int, int, int]] = set()
    min_luma = 255
    max_luma = 0
    if bit_depth == 8 and color_type in (2, 6):
        bpp = 3 if color_type == 2 else 4
        raw = zlib.decompress(b"".join(idat_chunks))
        stride = width * bpp
        prev = bytearray(stride)
        step_y = max(1, height // 60)
        step_x = max(1, width // 80)
        offset = 0
        for y in range(height):
            filt = raw[offset]
            offset += 1
            row = bytearray(raw[offset : offset + stride])
            offset += stride
            if filt == 1:  # Sub
                for i in range(bpp, stride):
                    row[i] = (row[i] + row[i - bpp]) & 0xFF
            elif filt == 2:  # Up
                for i in range(stride):
                    row[i] = (row[i] + prev[i]) & 0xFF
            elif filt == 3:  # Average
                for i in range(stride):
                    left = row[i - bpp] if i >= bpp else 0
                    row[i] = (row[i] + ((left + prev[i]) >> 1)) & 0xFF
            elif filt == 4:  # Paeth
                for i in range(stride):
                    a = row[i - bpp] if i >= bpp else 0
                    b = prev[i]
                    c = prev[i - bpp] if i >= bpp else 0
                    p = a + b - c
                    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                    pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                    row[i] = (row[i] + pr) & 0xFF
            elif filt != 0:
                raise QuickAcceptError(f"未知 PNG 滤波类型 {filt}: {path}")
            if y % step_y == 0:
                for x in range(0, width, step_x):
                    idx = x * bpp
                    r, g, b_ch = row[idx], row[idx + 1], row[idx + 2]
                    distinct_samples.add((r >> 2, g >> 2, b_ch >> 2))
                    luma = (r * 299 + g * 587 + b_ch * 114) // 1000
                    if luma < min_luma:
                        min_luma = luma
                    if luma > max_luma:
                        max_luma = luma
            prev = row

    luma_span = max_luma - min_luma
    return {
        "width": width,
        "height": height,
        "bytes": len(data),
        "distinctColorBuckets": len(distinct_samples),
        "lumaSpan": luma_span,
        "nonBlank": len(distinct_samples) >= 4 and luma_span >= 12,
    }


class SwCliRunner:
    """在独立命名管道上驱动 sw CLI，并统一记录耗时、断言与待清理文档句柄。"""

    def __init__(self, sw_exe: str, work_dir: pathlib.Path, pipe_name: str, quiet: bool = False) -> None:
        self.sw_exe = sw_exe
        self.work_dir = work_dir
        self.pipe_name = pipe_name
        self.quiet = quiet
        self.env = os.environ.copy()
        self.env["SW_CLI_PIPE"] = pipe_name
        self.env["PYTHONIOENCODING"] = "utf-8"

        self.checks: list[dict[str, Any]] = []
        self.case_timings: list[dict[str, Any]] = []
        self.owned_docs: list[str] = []
        self.step_expectations: list[dict[str, Any]] = []
        self.captures: list[str] = []
        self.app_ref: str | None = None
        self.math_util_ref: str | None = None
        self.conn_info: dict[str, Any] = {}
        self.launched_by_test = False
        self.original_active: str | None = None
        self.before_docs: list[dict[str, Any]] = []
        self.described_apis: set[tuple[str, str]] = set()
        self.calls = 0
        self.successful_commands: set[str] = set()

    def run_raw(self, args: list[str], *, stdin_text: str | None = None, timeout: int = 120) -> tuple[int, str, str, float]:
        t0 = time.perf_counter()
        proc = subprocess.run(
            [self.sw_exe, *args],
            input=stdin_text,
            text=True,
            capture_output=True,
            cwd=str(self.work_dir),
            env=self.env,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
        )
        ms = (time.perf_counter() - t0) * 1000.0
        self.calls += 1
        return proc.returncode, proc.stdout, proc.stderr, ms

    def cmd(self, args: list[str], *, payload: dict[str, Any] | None = None, timeout: int = 120, expect_error: bool = False) -> dict[str, Any]:
        full_args = list(args)
        stdin_text = None
        if payload is not None:
            full_args.append("--stdin")
            stdin_text = json.dumps(payload, ensure_ascii=False)
        rc, out, err, _ms = self.run_raw(full_args, stdin_text=stdin_text, timeout=timeout)
        try:
            body = json.loads(out)
        except Exception as exc:
            raise QuickAcceptError(
                f"sw {' '.join(args)} 未输出合法 JSON (rc={rc}): stdout={out[:400]!r} stderr={err[:400]!r}"
            ) from exc
        if expect_error:
            if rc == 0 and body.get("ok") is True:
                raise QuickAcceptError(f"预期失败但实际成功: sw {' '.join(args)} -> {body}")
            return body
        if rc != 0 or body.get("ok") is not True:
            raise QuickAcceptError(f"sw {' '.join(args)} 失败 (rc={rc}): {body} | stderr={err[:400]}")
        self.successful_commands.add(" ".join(args[:2]))
        return body["data"] if "data" in body else body

    def batch(self, steps: list[dict[str, Any]], *, stop_on_error: bool = True, timeout: int = 120) -> dict[str, dict[str, Any]]:
        req = {"stopOnError": stop_on_error, "steps": steps}
        rc, out, err, _ms = self.run_raw(["batch", "--stdin"], stdin_text=json.dumps(req, ensure_ascii=False), timeout=timeout)
        try:
            body = json.loads(out)
        except Exception as exc:
            raise QuickAcceptError(f"sw batch 未输出合法 JSON (rc={rc}): {out[:400]!r} | {err[:400]!r}") from exc
        data = body.get("data", body)
        if rc != 0 or body.get("ok") is not True or data.get("ok") is not True:
            raise QuickAcceptError(f"sw batch 失败 (rc={rc}): {body} | stderr={err[:400]}")
        if data.get("completed") == len(steps):
            self.successful_commands.update(step["cmd"] for step in steps)
        return {row["id"]: row["data"] for row in data["results"]}

    def check(self, name: str, ok: bool, details: Any = None) -> None:
        row = {"name": name, "passed": bool(ok), "details": details}
        self.checks.append(row)
        if not self.quiet:
            print(json.dumps(row, ensure_ascii=False), flush=True)
        if not ok:
            raise QuickAcceptError(f"断言失败: {name} | {details}")

    def near(self, name: str, actual: float, expected: float, tol: float) -> None:
        err = abs(actual - expected) if math.isfinite(actual) else float("inf")
        self.check(
            name,
            math.isfinite(actual) and err <= tol,
            {"actual": round(actual, 7), "expected": round(expected, 7), "error": round(err, 8), "tolerance": tol},
        )

    def api(self, handle: str, interface: str, member: str, document: str | None = None, operation: str = "call", **arguments: Any) -> Any:
        key = (interface, member)
        if key not in self.described_apis:
            self.cmd(["select", "api-describe"], payload={"type": interface, "member": member})
            self.described_apis.add(key)
        req: dict[str, Any] = {
            "handle": handle,
            "interfaceName": interface,
            "member": member,
            "operation": operation,
            "arguments": arguments,
        }
        if document is not None:
            req["expectedDocument"] = document
        return self.cmd(["select", "api-invoke"], payload=req)["value"]

    def new_doc(self, kind: str = "part") -> str:
        d = self.cmd(["doc", "new"], payload={"kind": kind})["document"]
        self.owned_docs.append(d)
        return d

    def close_doc(self, doc: str, *, release_process: bool = False) -> None:
        self.cmd(
            ["doc", "close"],
            payload={"document": doc, "discardChanges": True, "releaseProcess": release_process},
        )
        if doc in self.owned_docs:
            self.owned_docs.remove(doc)

    def all_faces(self, doc: str) -> list[dict[str, Any]]:
        items: list[dict[str, Any]] = []
        offset = 0
        while True:
            page = self.cmd(["view", "geometry"], payload={"document": doc, "kind": "faces", "offset": offset, "limit": 100})
            items.extend(page["items"])
            offset += len(page["items"])
            if offset >= page["total"]:
                return items

    def all_edges(self, doc: str) -> list[dict[str, Any]]:
        items: list[dict[str, Any]] = []
        offset = 0
        while True:
            page = self.cmd(["view", "geometry"], payload={"document": doc, "kind": "edges", "offset": offset, "limit": 200})
            items.extend(page["items"])
            offset += len(page["items"])
            if offset >= page["total"]:
                return items

    def origin_point(self, doc: str) -> str:
        tree = self.cmd(["feature", "list"], payload={"document": doc})
        feat = next(f for f in tree if f["type"] == "OriginProfileFeature")
        sk = self.api(feat["handle"], "IFeature", "GetSpecificFeature2", doc)["ref"]
        return self.api(sk, "ISketch", "GetSketchPoints2", doc)[0]["ref"]

    def sketch_point_mm(self, point_handle: str, doc: str) -> list[float]:
        return [self.api(point_handle, "ISketchPoint", axis, doc, operation="get") * 1000.0 for axis in ("X", "Y", "Z")]

    def anchor_point(self, doc: str, point_handle: str, xy_mm: list[float]) -> None:
        origin = self.origin_point(doc)
        if abs(xy_mm[0]) > 1e-8:
            self.cmd(
                ["sketch", "dim-add"],
                payload={"document": doc, "entities": [origin, point_handle], "positionMm": [xy_mm[0] / 2.0, -15.0, 0.0], "value": abs(xy_mm[0]), "dimensionType": 11},
            )
        if abs(xy_mm[1]) > 1e-8:
            self.cmd(
                ["sketch", "dim-add"],
                payload={"document": doc, "entities": [origin, point_handle], "positionMm": [-15.0, xy_mm[1] / 2.0, 0.0], "value": abs(xy_mm[1]), "dimensionType": 12},
            )

    def world_to_sketch(self, doc: str, sketch_ref: str, points_mm: list[list[float]]) -> list[list[float]]:
        assert self.app_ref is not None
        xform = self.api(sketch_ref, "ISketch", "ModelToSketchTransform", doc, operation="get")["ref"]
        if self.math_util_ref is None:
            self.math_util_ref = self.api(self.app_ref, "ISldWorks", "GetMathUtility", "session")["ref"]
        for iface, member in (("IMathUtility", "CreatePoint"), ("IMathPoint", "MultiplyTransform"), ("IMathPoint", "ArrayData")):
            if (iface, member) not in self.described_apis:
                self.cmd(["select", "api-describe"], payload={"type": iface, "member": member})
                self.described_apis.add((iface, member))

        steps: list[dict[str, Any]] = []
        for idx, xyz in enumerate(points_mm):
            steps.append({
                "id": f"p{idx}",
                "cmd": "select api-invoke",
                "args": {
                    "handle": self.math_util_ref,
                    "interfaceName": "IMathUtility",
                    "member": "CreatePoint",
                    "operation": "call",
                    "expectedDocument": "session",
                    "arguments": {"ArrayDataIn": {"$array": "Double", "items": [v / 1000.0 for v in xyz]}},
                },
            })
            steps.append({
                "id": f"q{idx}",
                "cmd": "select api-invoke",
                "args": {
                    "handle": f"$p{idx}.value.ref",
                    "interfaceName": "IMathPoint",
                    "member": "MultiplyTransform",
                    "operation": "call",
                    "expectedDocument": "session",
                    "arguments": {"TransformObjIn": {"$ref": xform}},
                },
            })
            steps.append({
                "id": f"a{idx}",
                "cmd": "select api-invoke",
                "args": {
                    "handle": f"$q{idx}.value.ref",
                    "interfaceName": "IMathPoint",
                    "member": "ArrayData",
                    "operation": "get",
                    "arguments": {},
                },
            })
        res = self.batch(steps)
        return [[v * 1000.0 for v in res[f"a{idx}"]["value"]] for idx in range(len(points_mm))]

    def ref_plane(self, doc: str, index: int, offset_mm: float = 0.0) -> str:
        planes = [f["handle"] for f in self.cmd(["feature", "list"], payload={"document": doc}) if f["type"] == "RefPlane"]
        base = planes[index]
        if abs(offset_mm) < 1e-12:
            return base
        return self.cmd(
            ["feature", "plane"],
            payload={"document": doc, "reference": base, "offsetMm": abs(offset_mm), "reverse": offset_mm < 0},
        )["feature"]["ref"]

    def fully_define_and_end(self, doc: str, label: str, relation_mask: int = 0) -> str:
        fd = self.cmd(["sketch", "fully-define"], payload={"document": doc, "relationMask": relation_mask})
        self.check(f"{label}: 草图完全定义 (status=3)", fd["constrainedStatus"] == 3, fd)
        return self.cmd(["sketch", "end"], payload={"document": doc})["feature"]["ref"]

    def validate_solid(self, doc: str, label: str, expected_vol: float, expected_box: list[float] | None = None, check_sketches: bool = True) -> dict[str, Any]:
        v = self.cmd(["view", "validate"], payload={"document": doc, "precise": True})
        self.check(f"{label}: 重建无错误", v["rebuild"] is True and not v["featureIssues"], v["featureIssues"])
        if check_sketches:
            self.check(f"{label}: 全部草图完全约束", v["allSketchesFullyConstrained"] is True, v.get("sketches"))
        self.check(f"{label}: 单实体", v["solidBodies"] == 1, v["solidBodies"])
        self.near(f"{label}: 精确体积 mm³", v["volumeMm3"], expected_vol, VOL_TOL)
        if expected_box is not None:
            actual_box = v["exactBoxesMm"][0]
            max_diff = max(abs(a - b) for a, b in zip(actual_box, expected_box))
            self.check(
                f"{label}: 精确包围盒 mm",
                len(actual_box) == 6 and max_diff <= BOX_TOL,
                {"actual": actual_box, "expected": expected_box, "maxError": round(max_diff, 9), "tolerance": BOX_TOL},
            )
        return v

    def capture_and_verify(self, doc: str, stem: str, width: int = 800, height: int = 600) -> pathlib.Path:
        out_png = self.work_dir / f"{stem}.png"
        rc, raw_out, err, _ms = self.run_raw(
            ["view", "capture", "--document", doc, "--out", str(out_png), "--view", "7", "--width", str(width), "--height", str(height)]
        )
        if rc != 0:
            raise QuickAcceptError(f"view capture 失败 (rc={rc}): {raw_out[:300]} | {err[:300]}")
        body = json.loads(raw_out)
        data = body["data"]
        saved = pathlib.Path(data["path"])
        info = parse_and_verify_png(saved, width, height)
        self.captures.append(str(saved))
        self.check(
            f"{stem}: 截图精简 JSON 且 PNG 非空白有效",
            len(raw_out) < 1024
            and "base64" not in raw_out.lower()
            and "ivbor" not in raw_out.lower()
            and saved.exists()
            and info["nonBlank"],
            {"path": str(saved), "stdoutLen": len(raw_out), **info},
        )
        return saved

    def export_part_and_step(self, doc: str, stem: str, expected_vol: float, expected_box: list[float]) -> pathlib.Path:
        part_path = self.work_dir / f"{stem}.SLDPRT"
        step_path = self.work_dir / f"{stem}.step"
        self.cmd(["doc", "save"], payload={"document": doc, "path": str(part_path), "overwrite": True})
        self.cmd(["doc", "save"], payload={"document": doc, "path": str(step_path), "overwrite": True})
        self.check(
            f"{stem}: .SLDPRT 与 .step 导出非空",
            part_path.exists() and part_path.stat().st_size > 1024 and step_path.exists() and step_path.stat().st_size > 512,
            {"partBytes": part_path.stat().st_size, "stepBytes": step_path.stat().st_size},
        )
        self.step_expectations.append({"name": stem, "step": step_path, "expectedMm3": expected_vol, "boxMm": expected_box})
        return part_path

    def check_no_blocking_dialogs(self, label: str, settle_seconds: float = 0.0) -> None:
        deadline = time.monotonic() + settle_seconds
        while True:
            st = self.cmd(["doc", "status"])
            blocking = st.get("blockingDialogCount")
            ok = st.get("processAlive") is True and (blocking == 0 if blocking is not None else not st.get("potentiallyBlocked"))
            if ok or time.monotonic() >= deadline:
                break
            time.sleep(0.3)
        self.check(
            f"{label}: 会话存活且无阻塞模态弹窗",
            ok,
            {
                "processId": st.get("processId"),
                "blockingDialogCount": blocking,
                "nonBlockingDialogCount": st.get("nonBlockingDialogCount"),
                "potentiallyBlocked": st.get("potentiallyBlocked"),
                "windows": st.get("windows"),
            },
        )


def case_0_session_and_cli(r: SwCliRunner) -> dict[str, Any]:
    t0 = time.perf_counter()
    rc, ver_out, _, _ = r.run_raw(["--version"])
    ver_json = json.loads(ver_out)
    r.check("0.1 sw --version 正常", rc == 0 and ver_json.get("ok") is True, ver_json)

    cap = r.cmd(["doc", "capabilities"])
    compat = cap.get("compatibility") or {}
    r.check(
        "0.2 doc capabilities 元数据完整",
        cap.get("api", {}).get("interfaces", 0) > 100 and compat.get("targetYear") in (2025, 2026),
        {"targetYear": compat.get("targetYear"), "interopMajor": compat.get("interopMajor"), "interfaces": cap.get("api", {}).get("interfaces")},
    )

    # 先尝试无启动探测；若已有 SW 会话则复用且不强杀，否则由本脚本启动并在结束时释放
    rc_probe, probe_out, _, _ = r.run_raw(["doc", "connect", "--launch", "false"])
    probe_body = json.loads(probe_out) if probe_out.strip().startswith("{") else {}
    if rc_probe == 0 and probe_body.get("ok") is True:
        conn = probe_body["data"]
        r.launched_by_test = False
    else:
        conn = r.cmd(["doc", "connect"], payload={"launch": True}, timeout=120)
        r.launched_by_test = True

    r.app_ref = conn["application"]["ref"]
    r.conn_info = conn
    utf8_dismissed = False
    if r.launched_by_test and conn.get("processId", 0) > 0:
        # Windows 启用 Beta UTF-8 时 SW 冷启动会弹出已知提示框；仅精确匹配 *UTF-8* 文本后关闭，不屏蔽未知弹窗
        for _ in range(3):
            if dismiss_utf8_startup_dialog(int(conn["processId"])):
                utf8_dismissed = True
                time.sleep(0.3)
                break
            st_pre = r.cmd(["doc", "status"])
            if st_pre.get("blockingDialogCount", 0) == 0:
                break
            time.sleep(0.4)
    r.before_docs = r.cmd(["doc", "list"])
    r.original_active = next((d["document"] for d in r.before_docs if d.get("active")), None)
    r.check(
        "0.3 SOLIDWORKS 连接成功",
        conn.get("processId", 0) > 0 and bool(conn.get("revision")),
        {"processId": conn.get("processId"), "revision": conn.get("revision"), "launchedByTest": r.launched_by_test, "utf8StartupDialogDismissed": utf8_dismissed},
    )
    r.check_no_blocking_dialogs("0.4 初始会话", settle_seconds=3.0 if r.launched_by_test else 0.0)
    r.case_timings.append({"case": "0_session_cli", "seconds": round(time.perf_counter() - t0, 2)})
    return conn


def case_1_plate_features_and_patterns(r: SwCliRunner) -> pathlib.Path:
    """Case 1: batch + 草图 + 尺寸改值 + 拉伸切除 + 2D线性阵列 + 圆周阵列 + 圆角 + 倒角 + 持久引用重开。"""
    t0 = time.perf_counter()
    # 1.1 用 sw batch 一口气建 100x60x20 基板（[0,0,0,100,60,20]）
    res = r.batch(
        [
            {"id": "doc", "cmd": "doc new", "args": {"kind": "part"}},
            {"id": "sk", "cmd": "sketch begin", "args": {"document": "$doc.document", "planeIndex": 0}},
            {"id": "rect", "cmd": "sketch entities", "args": {"document": "$doc.document", "entities": [{"kind": "rectangle", "start": [0, 0], "end": [100, 60]}]}},
            {"id": "fd", "cmd": "sketch fully-define", "args": {"document": "$doc.document"}},
            {"id": "end", "cmd": "sketch end", "args": {"document": "$doc.document"}},
            {"id": "boss", "cmd": "feature extrude", "args": {"document": "$doc.document", "sketch": "$end.feature.ref", "depthMm": 20, "name": "BasePlate"}},
        ]
    )
    d = res["doc"]["document"]
    r.owned_docs.append(d)
    r.check("1.1 batch 基板草图完全约束", res["fd"]["constrainedStatus"] == 3, res["fd"])
    r.validate_solid(d, "1.1 初始基板", 120000.0, [0.0, 0.0, 0.0, 100.0, 60.0, 20.0])

    # 1.2 驱动尺寸修改与恢复验证（20 -> 25 -> 20 mm）
    tree = r.cmd(["feature", "list"], payload={"document": d})
    depth_dim = next(f["dimensions"][0]["name"] for f in tree if f["name"] == "BasePlate" and f.get("dimensions"))
    edit25 = r.cmd(["sketch", "dim-set"], payload={"document": d, "name": depth_dim, "value": 25.0})
    r.near("1.2 驱动尺寸改 25mm 后体积", edit25["validation"]["volumeMm3"], 150000.0, VOL_TOL)
    edit20 = r.cmd(["sketch", "dim-set"], payload={"document": d, "name": depth_dim, "value": 20.0})
    r.near("1.2 驱动尺寸恢复 20mm 后体积", edit20["validation"]["volumeMm3"], 120000.0, VOL_TOL)

    # 1.3 中心 Ø20 通孔（圆心 (50,30)，dim-add + extrude cut through_all）
    r.cmd(["sketch", "begin"], payload={"document": d, "planeIndex": 0})
    c_center = r.cmd(["sketch", "entities"], payload={"document": d, "entities": [{"kind": "circle", "center": [50, 30], "radiusMm": 10.0}]})["entities"][0]["objects"]["ref"]
    dim_c = r.cmd(["sketch", "dim-add"], payload={"document": d, "entities": [c_center], "positionMm": [66, 42, 0], "value": 20.0, "dimensionType": 6})
    r.check("1.3 中心孔驱动直径 20mm 读回", dim_c["displayType"] == 6 and abs(dim_c["systemValue"] - 0.020) < 1e-10, dim_c)
    cp_center = r.api(c_center, "ISketchArc", "GetCenterPoint2", d)["ref"]
    r.anchor_point(d, cp_center, [50.0, 30.0])
    sk_center = r.fully_define_and_end(d, "1.3 中心孔草图")
    r.cmd(["feature", "extrude"], payload={"document": d, "sketch": sk_center, "depthMm": 20.0, "cut": True, "endCondition": "through_all", "reverse": True, "name": "CenterBore"})

    # 1.4 2x2 线性阵列（Ø6 通孔，种子 (15,10)，间距 X=70 / Y=40 -> (15,10),(85,10),(15,50),(85,50)）
    r.cmd(["sketch", "begin"], payload={"document": d, "planeIndex": 0})
    c_lin = r.cmd(["sketch", "entities"], payload={"document": d, "entities": [{"kind": "circle", "center": [15, 10], "radiusMm": 3.0}]})["entities"][0]["objects"]["ref"]
    r.cmd(["sketch", "dim-add"], payload={"document": d, "entities": [c_lin], "positionMm": [6, 4, 0], "value": 6.0, "dimensionType": 6})
    cp_lin = r.api(c_lin, "ISketchArc", "GetCenterPoint2", d)["ref"]
    r.anchor_point(d, cp_lin, [15.0, 10.0])
    sk_lin = r.fully_define_and_end(d, "1.4 线性阵列种子孔草图")
    seed_lin = r.cmd(["feature", "extrude"], payload={"document": d, "sketch": sk_lin, "depthMm": 20.0, "cut": True, "reverse": True, "name": "MountSeedHole"})["feature"]["ref"]

    edges = r.all_edges(d)
    x_edge = next(
        e for e in edges
        if e.get("startMm") and e.get("endMm")
        and abs(abs(e["endMm"][0] - e["startMm"][0]) - 100.0) < 1e-5
        and abs(e["endMm"][1] - e["startMm"][1]) < 1e-5
        and abs(e["startMm"][2]) < 1e-5
    )
    y_edge = next(
        e for e in edges
        if e.get("startMm") and e.get("endMm")
        and abs(abs(e["endMm"][1] - e["startMm"][1]) - 60.0) < 1e-5
        and abs(e["endMm"][0] - e["startMm"][0]) < 1e-5
        and abs(e["startMm"][2]) < 1e-5
    )
    rev_x = x_edge["endMm"][0] < x_edge["startMm"][0]
    rev_y = y_edge["endMm"][1] < y_edge["startMm"][1]
    r.cmd(
        ["feature", "linear-pattern"],
        payload={
            "document": d,
            "features": [seed_lin],
            "direction": x_edge["handle"],
            "count": 2,
            "spacingMm": 70.0,
            "reverse": rev_x,
            "direction2": y_edge["handle"],
            "count2": 2,
            "spacing2Mm": 40.0,
            "reverse2": rev_y,
            "name": "MountHole2x2",
        },
    )

    # 1.5 6 孔圆周阵列（Ø4 通孔，种子 (70,30)，绕中心 R=10 圆柱面 (50,30) 节圆 R=20mm）
    r.cmd(["sketch", "begin"], payload={"document": d, "planeIndex": 0})
    c_rad = r.cmd(["sketch", "entities"], payload={"document": d, "entities": [{"kind": "circle", "center": [70, 30], "radiusMm": 2.0}]})["entities"][0]["objects"]["ref"]
    r.cmd(["sketch", "dim-add"], payload={"document": d, "entities": [c_rad], "positionMm": [74, 36, 0], "value": 4.0, "dimensionType": 6})
    cp_rad = r.api(c_rad, "ISketchArc", "GetCenterPoint2", d)["ref"]
    r.anchor_point(d, cp_rad, [70.0, 30.0])
    sk_rad = r.fully_define_and_end(d, "1.5 圆周阵列种子孔草图")
    seed_rad = r.cmd(["feature", "extrude"], payload={"document": d, "sketch": sk_rad, "depthMm": 20.0, "cut": True, "reverse": True, "name": "BoltSeedHole"})["feature"]["ref"]

    # 找中心 R=10 圆柱面作为圆周阵列轴（平面法向模长为 1，柱面法向为 [0,0,0]；按面积降序优先命中最大圆柱面）
    bore_face = None
    all_plate_faces = r.all_faces(d)
    candidates = sorted(
        (f for f in all_plate_faces if sum(v * v for v in (f.get("normal") or [])) < 0.5),
        key=lambda x: x.get("areaMm2", 0.0),
        reverse=True,
    ) or all_plate_faces
    for f in candidates:
        sf = f["surface"]["ref"]
        if r.api(sf, "ISurface", "IsCylinder", d):
            params = r.api(sf, "ISurface", "CylinderParams", d, operation="get")
            if abs(params[6] * 1000.0 - 10.0) < 1e-5:
                bore_face = f["handle"]
                break
    r.check("1.5 找到中心孔圆柱面作为圆周阵列轴", bore_face is not None)
    r.cmd(
        ["feature", "circular-pattern"],
        payload={"document": d, "features": [seed_rad], "axis": bore_face, "count": 6, "equalSpacing": True, "name": "BoltRing6"},
    )

    # 1.6 竖边 R2 圆角（(0,0, z∈[0,20])）与顶边 1x45° 倒角（x=100, z=20, 长 60mm）
    edges_pre_fillet = r.all_edges(d)
    v_edge = next(
        e for e in edges_pre_fillet
        if e.get("startMm") and e.get("endMm")
        and abs(e["startMm"][0]) < 1e-5 and abs(e["endMm"][0]) < 1e-5
        and abs(e["startMm"][1]) < 1e-5 and abs(e["endMm"][1]) < 1e-5
    )
    r.cmd(["feature", "fillet"], payload={"document": d, "edges": [v_edge["handle"]], "radiusMm": 2.0, "name": "CornerFilletR2"})

    edges_pre_chamfer = r.all_edges(d)
    c_edge = next(
        e for e in edges_pre_chamfer
        if e.get("startMm") and e.get("endMm")
        and abs(e["startMm"][0] - 100.0) < 1e-5 and abs(e["endMm"][0] - 100.0) < 1e-5
        and abs(e["startMm"][2] - 20.0) < 1e-5 and abs(e["endMm"][2] - 20.0) < 1e-5
    )
    r.cmd(["feature", "chamfer"], payload={"document": d, "edges": [c_edge["handle"]], "widthMm": 1.0, "angleDeg": 45.0, "name": "TopChamfer1x45"})

    expected_plate_vol = 120000.0 - PI * (10.0**2 + 4 * 3.0**2 + 6 * 2.0**2) * 20.0 - (4.0 - PI) * 20.0 - 30.0
    expected_plate_box = [0.0, 0.0, 0.0, 100.0, 60.0, 20.0]
    r.validate_solid(d, "1.6 综合安装板终验", expected_plate_vol, expected_plate_box)

    # 1.7 保存、持久引用跨关闭/重开回读、等轴测截图
    part_path = r.export_part_and_step(d, "01_plate", expected_plate_vol, expected_plate_box)
    top_face = next(f for f in r.all_faces(d) if f.get("normal") and abs(f["normal"][2] - 1.0) < 1e-7)
    pref = r.cmd(["select", "ref-create"], payload={"document": d, "handle": top_face["handle"]})
    r.capture_and_verify(d, "01_plate")

    r.close_doc(d)
    reopened = r.cmd(["doc", "open"], payload={"path": str(part_path), "readOnly": False})["document"]["document"]
    r.owned_docs.append(reopened)
    resolved = r.cmd(["select", "ref-resolve"], payload={"document": reopened, "base64": pref["base64"]})
    r.check("1.7 持久引用跨关闭重开恢复成功", resolved.get("error") == 0 and bool(resolved.get("entity", {}).get("ref")), resolved)
    r.close_doc(reopened)

    r.case_timings.append({"case": "1_plate_patterns_fillet_chamfer", "seconds": round(time.perf_counter() - t0, 2)})
    return part_path


def case_2_revolve_plane_loft(r: SwCliRunner) -> None:
    """Case 2: 旋转轴 + 偏置参考基准面 + 两截面锥体放样 + STEP/STL 导出。"""
    t0 = time.perf_counter()
    d = r.new_doc("part")

    # 2.1 旋转成型（R=12, H=20 沿 +Y 轴）
    r.cmd(["sketch", "begin"], payload={"document": d, "planeIndex": 0})
    ents = r.cmd(
        ["sketch", "entities"],
        payload={
            "document": d,
            "entities": [
                {"kind": "rectangle", "start": [0, 0], "end": [12, 20]},
                {"kind": "centerline", "start": [0, -5], "end": [0, 25]},
            ],
        },
    )
    axis_ref = ents["entities"][1]["objects"]["ref"]
    sk_rev = r.fully_define_and_end(d, "2.1 旋转草图")
    r.cmd(["feature", "revolve"], payload={"document": d, "sketch": sk_rev, "axis": axis_ref, "angleDeg": 360.0, "name": "RevolvedBase"})
    r.validate_solid(d, "2.1 旋转基础轴", PI * 12.0**2 * 20.0, [-12.0, 0.0, -12.0, 12.0, 20.0, 12.0])

    # 2.2 在 y=20 顶面建立偏置 +15mm 基准面，完成 R=10 -> R=6 锥体放样
    top_end = next(
        f for f in r.all_faces(d)
        if f.get("normal") and abs(f["normal"][1] - 1.0) < 1e-7 and abs(f["areaMm2"] - PI * 12.0**2) < 1.0
    )["handle"]

    # 下截面（直接在 y=20 端面草图）
    sk1_open = r.cmd(["sketch", "begin"], payload={"document": d, "support": top_end})["sketch"]["ref"]
    p1 = r.world_to_sketch(d, sk1_open, [[0.0, 20.0, 0.0]])[0]
    c1 = r.cmd(["sketch", "entities"], payload={"document": d, "entities": [{"kind": "circle", "center": p1[:2], "radiusMm": 10.0}]})["entities"][0]["objects"]["ref"]
    r.cmd(["sketch", "dim-add"], payload={"document": d, "entities": [c1], "positionMm": [p1[0] + 14.0, p1[1] + 5.0, 0.0], "value": 20.0, "dimensionType": 6})
    cp1 = r.api(c1, "ISketchArc", "GetCenterPoint2", d)["ref"]
    if abs(p1[0]) + abs(p1[1]) <= 1e-8:
        r.cmd(["sketch", "relation"], payload={"document": d, "entities": [r.origin_point(d), cp1], "relation": "sgCOINCIDENT"})
    else:
        r.anchor_point(d, cp1, p1[:2])
    prof1 = r.fully_define_and_end(d, "2.2 放样下截面")

    # 偏置基准面（y=20 -> y=35）
    loft_plane = r.cmd(
        ["feature", "plane"],
        payload={"document": d, "reference": top_end, "offsetMm": 15.0, "reverse": False, "name": "LoftTopPlane"},
    )["feature"]["ref"]
    sk2_open = r.cmd(["sketch", "begin"], payload={"document": d, "support": loft_plane})["sketch"]["ref"]
    p2 = r.world_to_sketch(d, sk2_open, [[0.0, 35.0, 0.0]])[0]
    r.check("2.2 偏置参考面精确落于 y=35", abs(p2[2]) < 1e-7, p2)
    c2 = r.cmd(["sketch", "entities"], payload={"document": d, "entities": [{"kind": "circle", "center": p2[:2], "radiusMm": 6.0}]})["entities"][0]["objects"]["ref"]
    r.cmd(["sketch", "dim-add"], payload={"document": d, "entities": [c2], "positionMm": [p2[0] + 10.0, p2[1] + 4.0, 0.0], "value": 12.0, "dimensionType": 6})
    cp2 = r.api(c2, "ISketchArc", "GetCenterPoint2", d)["ref"]
    if abs(p2[0]) + abs(p2[1]) <= 1e-8:
        r.cmd(["sketch", "relation"], payload={"document": d, "entities": [r.origin_point(d), cp2], "relation": "sgCOINCIDENT"})
    else:
        r.anchor_point(d, cp2, p2[:2])
    prof2 = r.fully_define_and_end(d, "2.2 放样上截面")

    r.cmd(["feature", "loft"], payload={"document": d, "profiles": [prof1, prof2], "mode": "sectionwise", "name": "TaperLoft"})

    expected_vol = PI * (12.0**2 * 20.0 + (15.0 / 3.0) * (10.0**2 + 10.0 * 6.0 + 6.0**2))
    expected_box = [-12.0, 0.0, -12.0, 12.0, 35.0, 12.0]
    r.validate_solid(d, "2.2 旋转+放样锥轴终验", expected_vol, expected_box)

    r.export_part_and_step(d, "02_shaft_loft", expected_vol, expected_box)
    stl_path = r.work_dir / "02_shaft_loft.stl"
    r.cmd(["doc", "save"], payload={"document": d, "path": str(stl_path), "overwrite": True})
    r.check("2.3 .stl 网格导出非空", stl_path.exists() and stl_path.stat().st_size > 512, {"stlBytes": stl_path.stat().st_size})
    r.capture_and_verify(d, "02_shaft_loft")
    r.close_doc(d)

    r.case_timings.append({"case": "2_revolve_plane_loft", "seconds": round(time.perf_counter() - t0, 2)})


def case_3_sweep_and_spline_guide(r: SwCliRunner) -> None:
    """Case 3: 90° 空心弯管扫描（几何关系 + 轮廓凸台 + 圆孔切除）与三次 B-spline 样条导引放样 + curve-check。"""
    t0 = time.perf_counter()

    # --- 3A: 90° 空心弯管扫描 ---
    d1 = r.new_doc("part")
    sk_path = r.cmd(["sketch", "begin"], payload={"document": d1, "planeIndex": 0})["sketch"]["ref"]
    arc_ref = r.cmd(["sketch", "entities"], payload={"document": d1, "entities": [{"kind": "arc", "center": [0, 0], "start": [30, 0], "end": [0, 30]}]})["entities"][0]["objects"]["ref"]
    origin = r.origin_point(d1)
    arc_c = r.api(arc_ref, "ISketchArc", "GetCenterPoint2", d1)["ref"]
    arc_s = r.api(arc_ref, "ISketchArc", "GetStartPoint2", d1)["ref"]
    arc_e = r.api(arc_ref, "ISketchArc", "GetEndPoint2", d1)["ref"]
    for a, b, rel in [(origin, arc_c, "sgCOINCIDENT"), (origin, arc_s, "sgHORIZONTALPOINTS2D"), (origin, arc_e, "sgVERTPOINTS2D")]:
        r.cmd(["sketch", "relation"], payload={"document": d1, "entities": [a, b], "relation": rel})
    r.cmd(["sketch", "dim-add"], payload={"document": d1, "entities": [arc_ref], "positionMm": [38, 38, 0], "value": 30.0, "dimensionType": 5})

    l1 = r.cmd(["sketch", "entities"], payload={"document": d1, "entities": [{"kind": "line", "start": [30, -10], "end": [30, 0]}]})["entities"][0]["objects"]["ref"]
    l2 = r.cmd(["sketch", "entities"], payload={"document": d1, "entities": [{"kind": "line", "start": [0, 30], "end": [-10, 30]}]})["entities"][0]["objects"]["ref"]
    for line_ref, rel in [(l1, "sgVERTICAL2D"), (l2, "sgHORIZONTAL2D")]:
        r.cmd(["sketch", "relation"], payload={"document": d1, "entities": [line_ref], "relation": rel})
        r.cmd(["sketch", "dim-add"], payload={"document": d1, "entities": [line_ref], "positionMm": [40, -18, 0], "value": 10.0})
    for line_ref, member, pt in [(l1, "GetEndPoint2", arc_s), (l2, "GetStartPoint2", arc_e)]:
        lp = r.api(line_ref, "ISketchLine", member, d1)["ref"]
        r.cmd(["sketch", "relation"], payload={"document": d1, "entities": [lp, pt], "relation": "sgCOINCIDENT"})

    r.check("3A.1 扫描路径草图靠显式关系已完全约束", r.api(sk_path, "ISketch", "GetConstrainedStatus", d1) == 3)
    path_feat = r.fully_define_and_end(d1, "3A.1 弯管扫描路径")

    # 在 y=-10 处建立垂直于入口直段的截面基准面（相对 Top 面偏置 10mm，reverse=True）
    top_plane = [f["handle"] for f in r.cmd(["feature", "list"], payload={"document": d1}) if f["type"] == "RefPlane"][1]
    inlet_plane = r.cmd(
        ["feature", "plane"],
        payload={"document": d1, "reference": top_plane, "offsetMm": 10.0, "reverse": True, "name": "ElbowInletPlane"},
    )["feature"]["ref"]
    sk_prof = r.cmd(["sketch", "begin"], payload={"document": d1, "support": inlet_plane})["sketch"]["ref"]
    pt_in = r.world_to_sketch(d1, sk_prof, [[30.0, -10.0, 0.0]])[0]
    r.check("3A.2 扫描轮廓面通过路径起点", abs(pt_in[2]) < 1e-7, pt_in)
    c_prof = r.cmd(["sketch", "entities"], payload={"document": d1, "entities": [{"kind": "circle", "center": pt_in[:2], "radiusMm": 8.0}]})["entities"][0]["objects"]["ref"]
    r.cmd(["sketch", "dim-add"], payload={"document": d1, "entities": [c_prof], "positionMm": [pt_in[0] + 12.0, pt_in[1] + 5.0, 0.0], "value": 16.0, "dimensionType": 6})
    cp_prof = r.api(c_prof, "ISketchArc", "GetCenterPoint2", d1)["ref"]
    r.anchor_point(d1, cp_prof, pt_in[:2])
    if abs(pt_in[1]) < 1e-8:
        r.cmd(["sketch", "relation"], payload={"document": d1, "entities": [r.origin_point(d1), cp_prof], "relation": "sgHORIZONTALPOINTS2D"})
    prof_feat = r.fully_define_and_end(d1, "3A.2 弯管外轮廓截面")

    r.cmd(["feature", "sweep"], payload={"document": d1, "path": path_feat, "profile": prof_feat, "name": "ElbowOuterSweep"})
    r.cmd(["feature", "sweep"], payload={"document": d1, "path": path_feat, "diameterMm": 10.0, "cut": True, "name": "ElbowInnerCutSweep"})

    expected_elbow_vol = PI * (8.0**2 - 5.0**2) * (20.0 + 30.0 * PI / 2.0)
    expected_elbow_box = [-10.0, -10.0, -8.0, 38.0, 38.0, 8.0]
    r.validate_solid(d1, "3A.3 空心 90° 弯管扫描终验", expected_elbow_vol, expected_elbow_box)
    r.export_part_and_step(d1, "03a_elbow_sweep", expected_elbow_vol, expected_elbow_box)
    r.capture_and_verify(d1, "03a_elbow_sweep")
    r.close_doc(d1)

    # --- 3B: 三次 B-spline 样条导引放样 + view curve-check ---
    d2 = r.new_doc("part")
    a_half, b_half, length, width = 5.0, 9.0, 12.0, 6.0

    def rect_section(support: str, x_half: float, z_val: float, label: str) -> str:
        sk = r.cmd(["sketch", "begin"], payload={"document": d2, "support": support})["sketch"]["ref"]
        pts = r.world_to_sketch(d2, sk, [[-x_half, -width / 2.0, z_val], [x_half, width / 2.0, z_val]])
        r.check(f"{label}: 截面落于基准面", all(abs(p[2]) < 1e-7 for p in pts), pts)
        lines = r.cmd(["sketch", "entities"], payload={"document": d2, "entities": [{"kind": "rectangle", "start": pts[0][:2], "end": pts[1][:2]}]})["entities"][0]["objects"]
        p0 = r.api(lines[0]["ref"], "ISketchLine", "GetStartPoint2", d2)["ref"]
        r.anchor_point(d2, p0, r.sketch_point_mm(p0, d2)[:2])
        return r.fully_define_and_end(d2, label)

    sections = [
        rect_section(r.ref_plane(d2, 0, 0.0), a_half, 0.0, "3B.1 样条下截面"),
        rect_section(r.ref_plane(d2, 0, length), b_half, length, "3B.1 样条上截面"),
    ]
    guides: list[str] = []
    for y_val in (-width / 2.0, width / 2.0):
        support = r.ref_plane(d2, 1, y_val)
        for sign in (-1.0, 1.0):
            sk = r.cmd(["sketch", "begin"], payload={"document": d2, "support": support})["sketch"]["ref"]
            ctrl_world = [[sign * x, y_val, z] for x, z in [(a_half, 0.0), (a_half, length / 3.0), (b_half, 2.0 * length / 3.0), (b_half, length)]]
            ctrl_local = r.world_to_sketch(d2, sk, ctrl_world)
            sp = r.cmd(["sketch", "spline"], payload={"document": d2, "controlPointsMm": [p[:2] for p in ctrl_local], "fixedShape": True})
            r.check(
                "3B.2 三次样条控制点回读精度与完全约束",
                sp["maximumReadbackDeviationMm"] <= SPLINE_READBACK_TOL and sp["constrainedStatus"] == 3,
                {"maxReadbackDevMm": sp["maximumReadbackDeviationMm"], "constrainedStatus": sp["constrainedStatus"]},
            )
            guides.append(r.cmd(["sketch", "end"], payload={"document": d2})["feature"]["ref"])

    loft_res = r.cmd(
        ["feature", "loft"],
        payload={"document": d2, "profiles": sections, "guides": guides, "guideInfluence": 3, "name": "CubicSplineGuideLoft"},
    )
    r.check("3B.3 样条导引放样定义读回", loft_res["parameters"]["definitionVerified"] is True and loft_res["parameters"]["guideInfluence"] == 3, loft_res["parameters"])

    cc = r.cmd(
        ["view", "curve-check"],
        payload={"document": d2, "sketches": guides, "toleranceMm": CURVE_TOL, "samplesPerSegment": 33, "target": "edges"},
    )
    r.check(
        "3B.4 view curve-check 四条样条导引边偏差 <= 1e-6 mm",
        cc["sampledDeviationWithinTolerance"] is True and cc["maximumDistanceMm"] <= CURVE_TOL and cc["segmentCount"] == 4,
        {"withinTolerance": cc["sampledDeviationWithinTolerance"], "maxDistanceMm": cc["maximumDistanceMm"], "segmentCount": cc["segmentCount"]},
    )

    expected_spline_vol = width * (a_half + b_half) * length
    expected_spline_box = [-b_half, -width / 2.0, 0.0, b_half, width / 2.0, length]
    r.validate_solid(d2, "3B.5 三次样条导引块终验", expected_spline_vol, expected_spline_box)
    r.export_part_and_step(d2, "03b_spline_block", expected_spline_vol, expected_spline_box)
    r.capture_and_verify(d2, "03b_spline_block")
    r.close_doc(d2)

    r.case_timings.append({"case": "3_sweep_and_spline_guide", "seconds": round(time.perf_counter() - t0, 2)})


def case_4_assembly_and_api_escape(r: SwCliRunner) -> None:
    """Case 4: 标准装配体（插入、精确干涉、平移分离、上下文映射、面重合配合）与底层 COM 逃生舱。"""
    t0 = time.perf_counter()

    # 4.1 建 40x30x10 标准配合块（体积 12000 mm³）
    b_res = r.batch(
        [
            {"id": "doc", "cmd": "doc new", "args": {"kind": "part"}},
            {"id": "sk", "cmd": "sketch begin", "args": {"document": "$doc.document", "planeIndex": 0}},
            {"id": "rect", "cmd": "sketch entities", "args": {"document": "$doc.document", "entities": [{"kind": "rectangle", "start": [0, 0], "end": [40, 30]}]}},
            {"id": "fd", "cmd": "sketch fully-define", "args": {"document": "$doc.document"}},
            {"id": "end", "cmd": "sketch end", "args": {"document": "$doc.document"}},
            {"id": "boss", "cmd": "feature extrude", "args": {"document": "$doc.document", "sketch": "$end.feature.ref", "depthMm": 10, "name": "MateBlock"}},
        ]
    )
    blk = b_res["doc"]["document"]
    r.owned_docs.append(blk)
    r.validate_solid(blk, "4.1 标准配合块", 12000.0, [0.0, 0.0, 0.0, 40.0, 30.0, 10.0])
    blk_path = r.export_part_and_step(blk, "04_mate_block", 12000.0, [0.0, 0.0, 0.0, 40.0, 30.0, 10.0])

    faces_blk = r.all_faces(blk)
    top_f = next(f for f in faces_blk if f.get("normal") and abs(f["normal"][2] - 1.0) < 1e-7)["handle"]
    bot_f = next(f for f in faces_blk if f.get("normal") and abs(f["normal"][2] + 1.0) < 1e-7)["handle"]

    # 4.2 装配插入：固定件 A 在 [0,0,0]，浮动件 B 刻意重叠于 [0,0,5]（重叠体积 = 40x30x5 = 6000 mm³）
    asm = r.new_doc("assembly")
    comp_a = r.cmd(["asm", "add"], payload={"document": asm, "path": str(blk_path), "translationMm": [0, 0, 0], "fixedComponent": True})["component"]["ref"]
    comp_b = r.cmd(["asm", "add"], payload={"document": asm, "path": str(blk_path), "translationMm": [0, 0, 5], "fixedComponent": False})["component"]["ref"]

    comps = r.cmd(["asm", "list"], payload={"document": asm})
    by_handle = {c["handle"]: c for c in comps}
    r.check(
        "4.2 装配体含两组件且固定标志正确",
        len(comps) == 2
        and comp_a in by_handle
        and comp_b in by_handle
        and by_handle[comp_a]["fixedComponent"] is True
        and by_handle[comp_b]["fixedComponent"] is False,
        [{"name": c["name"], "handle": c["handle"], "fixedComponent": c["fixedComponent"]} for c in comps],
    )

    interf_overlap = r.cmd(["asm", "interference"], payload={"document": asm, "coincidence": False})
    r.check(
        "4.3 刻意重叠干涉检查完整且体积 = 6000 mm³",
        interf_overlap["complete"] is True and interf_overlap["count"] == 1 and abs(interf_overlap["totalVolumeMm3"] - 6000.0) <= INTERF_TOL,
        interf_overlap,
    )

    # 4.4 变换分离至 z=15 并校验变换矩阵平移量与零干涉
    r.cmd(["asm", "transform"], payload={"document": asm, "component": comp_b, "translationMm": [0, 0, 15]})
    comps_sep = r.cmd(["asm", "list"], payload={"document": asm})
    b_entry = next(c for c in comps_sep if not c["fixedComponent"])
    b_t_mm = [v * 1000.0 for v in b_entry["transform"][9:12]]
    r.check(
        "4.4 组件平移变换读回 [0, 0, 15] mm",
        all(abs(a - b) <= POS_TOL for a, b in zip(b_t_mm, [0.0, 0.0, 15.0])),
        {"translationMm": b_t_mm},
    )
    interf_sep = r.cmd(["asm", "interference"], payload={"document": asm, "coincidence": False})
    r.check("4.4 分离后零干涉且检查完整", interf_sep["complete"] is True and interf_sep["count"] == 0, interf_sep)

    # 4.5 组件上下文实体映射 + 面重合配合（A 顶面 z=10 对齐 B 底面 z=0 -> B 落于 z=10）
    a_top = r.cmd(["asm", "entity"], payload={"document": asm, "component": comp_a, "sourceEntity": top_f})["entity"]["ref"]
    b_bot = r.cmd(["asm", "entity"], payload={"document": asm, "component": comp_b, "sourceEntity": bot_f})["entity"]["ref"]
    mate = r.cmd(["asm", "mate"], payload={"document": asm, "entities": [a_top, b_bot], "mateType": 0, "alignment": 1})
    r.check("4.5 面重合配合无错误 (error=1) 且无特征异常", mate["error"] == 1 and not mate["validation"]["featureIssues"], mate)

    comps_mated = r.cmd(["asm", "list"], payload={"document": asm})
    b_mated = next(c for c in comps_mated if not c["fixedComponent"])
    b_z_mm = b_mated["transform"][11] * 1000.0
    r.near("4.5 配合后浮动件 Z 位置 = 10 mm", b_z_mm, 10.0, POS_TOL)
    interf_mated = r.cmd(["asm", "interference"], payload={"document": asm, "coincidence": False})
    r.check("4.5 配合后接触零正体积干涉且完整", interf_mated["complete"] is True and interf_mated["count"] == 0, interf_mated)

    # 保存装配体、STEP 及截图
    asm_path = r.work_dir / "04_quick_asm.SLDASM"
    asm_step = r.work_dir / "04_quick_asm.step"
    r.cmd(["doc", "save"], payload={"document": asm, "path": str(asm_path), "overwrite": True})
    r.cmd(["doc", "save"], payload={"document": asm, "path": str(asm_step), "overwrite": True})
    r.check("4.6 装配体 .SLDASM 与 .step 导出非空", asm_path.exists() and asm_path.stat().st_size > 1024 and asm_step.exists() and asm_step.stat().st_size > 512)
    r.capture_and_verify(asm, "04_quick_asm")

    # 4.7 只读选集 + 底层 COM API 检索/描述/调用逃生舱
    sel = r.cmd(["select", "select"], payload={"document": asm, "readOnly": True})
    r.check("4.7 sw select 只读探测成功", sel.get("readOnly") is True and "count" in sel and "items" in sel, sel)
    search_res = r.cmd(["select", "api-search"], payload={"query": "CreateVector", "limit": 5})
    r.check("4.7 api-search 检索 CreateVector 命中", len(search_res.get("items", [])) >= 1, {"count": len(search_res.get("items", []))})

    assert r.app_ref is not None
    mu = r.api(r.app_ref, "ISldWorks", "GetMathUtility", "session")["ref"]
    vec = r.api(mu, "IMathUtility", "CreateVector", "session", ArrayDataIn={"$array": "Double", "items": [1.0, 2.0, 3.0]})["ref"]
    r.api(vec, "IMathVector", "ArrayData", "session", operation="set", value={"$array": "Double", "items": [4.0, 5.0, 6.0]})
    vec_val = r.api(vec, "IMathVector", "ArrayData", "session", operation="get")
    r.check("4.7 api-invoke 原生 COM 向量属性写入回读", vec_val == [4.0, 5.0, 6.0], vec_val)

    r.close_doc(asm)
    # 保留 blk 至 finally 统一关闭（若本脚本拉起 SW 则在此顺带 --release-process true，省去额外建临时件）
    r.case_timings.append({"case": "4_assembly_and_api_escape", "seconds": round(time.perf_counter() - t0, 2)})


def case_5_occt_independent_check(r: SwCliRunner, occt_mode: str) -> dict[str, Any]:
    """Case 5 (可选/自动): 使用独立 Open CASCADE 内核复核全部导出 STEP 的 B-Rep 合法性与体积。"""
    t0 = time.perf_counter()
    if occt_mode == "off":
        return {"mode": "off", "ran": False, "skipped": True}

    tests_dir = str(pathlib.Path(__file__).resolve().parent)
    if tests_dir not in sys.path:
        sys.path.insert(0, tests_dir)
    try:
        import occt_precision  # type: ignore
    except Exception as exc:
        if occt_mode == "on":
            raise QuickAcceptError(f"--occt on 但当前 Python 无法导入 OCP/occt_precision: {exc}") from exc
        r.check("5.1 OCCT 独立内核复核（未安装 OCP，auto 模式跳过）", True, {"skipped": True, "reason": str(exc)})
        return {"mode": "auto", "ran": False, "skipped": True, "reason": str(exc)}

    dist_name, dist_ver = occt_precision.detect_ocp_distribution()
    rows = []
    for item in r.step_expectations:
        res = occt_precision.inspect(item["step"], item["expectedMm3"])
        if res.get("boxMethod") == "analytic_boundary":
            box_ok = occt_precision.box_matches(res, item["boxMm"])
        else:
            # 含锥面/圆环面/样条面时，BRepBndLib.AddOptimal 给出保守外包盒；对样条块改用精确多项式极值盒
            exact_poly = None
            if item["name"] == "03b_spline_block":
                import occt_freeform  # type: ignore
                reader = occt_precision.STEPControl_Reader()
                reader.ReadFile(str(item["step"]))
                reader.TransferRoots()
                exact_poly = occt_freeform.polynomial_box(reader.OneShape())
            if exact_poly is not None:
                box_ok = all(abs(a - b) <= BOX_TOL for a, b in zip(exact_poly, item["boxMm"]))
                res["boxMethod"] = "polynomial_exact"
                res["boxMm"] = exact_poly
            else:
                b_act, b_exp = res["boxMm"], item["boxMm"]
                box_ok = (
                    all(b_act[i] <= b_exp[i] + 1e-6 and b_act[i] >= b_exp[i] - 0.1 for i in range(3))
                    and all(b_act[i] >= b_exp[i] - 1e-6 and b_act[i] <= b_exp[i] + 0.1 for i in range(3, 6))
                )
        passed = bool(res["strictVolumePassed"] and res["geometryChecksPassed"] and box_ok)
        row = {
            "name": item["name"],
            "expectedMm3": round(item["expectedMm3"], 6),
            "occtVolumeMm3": round(res["gaussKronrodMm3"], 6),
            "absErrorMm3": res["absoluteErrorMm3"],
            "valid": res["valid"],
            "solids": res["solids"],
            "boxMethod": res.get("boxMethod"),
            "boxPassed": box_ok,
            "passed": passed,
        }
        rows.append(row)
        r.check(f"5. OCCT 独立 STEP 复核 [{item['name']}]", passed, row)

    r.case_timings.append({"case": "5_occt_step_cross_check", "seconds": round(time.perf_counter() - t0, 2)})
    return {"mode": occt_mode, "ran": True, "distribution": dist_name, "version": dist_ver, "cases": rows}


def main() -> int:
    parser = argparse.ArgumentParser(description="SOLIDWORKS 全建模功能单会话快速自验收脚本（sw CLI）")
    parser.add_argument("--sw", default="sw", help="sw 可执行文件名或绝对路径（默认从 PATH 查找 sw）")
    parser.add_argument("--output", type=pathlib.Path, default=None, help="指定输出目录（指定后会自动保留产物与 result.json）")
    parser.add_argument("--keep-artifacts", action="store_true", help="全部通过后仍保留临时模型、STEP 与 PNG 截图")
    parser.add_argument("--occt", choices=["auto", "on", "off"], default="auto", help="是否顺带用独立 OCCT 内核复核导出 STEP（默认 auto）")
    parser.add_argument("--quiet", action="store_true", help="仅在末尾输出汇总 JSON，不逐条打印检查项")
    args = parser.parse_args()

    started = time.perf_counter()
    auto_temp = args.output is None
    if args.output is not None:
        work_dir = args.output.resolve()
        work_dir.mkdir(parents=True, exist_ok=True)
    else:
        work_dir = pathlib.Path(tempfile.mkdtemp(prefix="sw-modeling-quick-"))

    pipe_name = f"solidworks-cli-quick-{os.getpid()}"
    runner = SwCliRunner(args.sw, work_dir, pipe_name, quiet=args.quiet)
    failure: str | None = None
    occt_summary: dict[str, Any] = {"mode": args.occt, "ran": False}
    conn_info: dict[str, Any] = {}

    try:
        conn_info = case_0_session_and_cli(runner)
        case_1_plate_features_and_patterns(runner)
        case_2_revolve_plane_loft(runner)
        case_3_sweep_and_spline_guide(runner)
        case_4_assembly_and_api_escape(runner)
        runner.check_no_blocking_dialogs("4.8 全部建模结束")
        occt_summary = case_5_occt_independent_check(runner, args.occt)
    except BaseException as exc:
        failure = f"{type(exc).__name__}: {exc}"
        if not args.quiet:
            print(json.dumps({"name": "FAILURE", "passed": False, "details": failure}, ensure_ascii=False), flush=True)
    finally:
        # 1. 仅关闭本脚本新建的残留文档；仅当本脚本拉起 SW 时在最后一个文档释放进程
        remaining = list(reversed(runner.owned_docs))
        for idx, doc in enumerate(remaining):
            is_last = idx == len(remaining) - 1
            release = is_last and runner.launched_by_test
            try:
                close_res = runner.cmd(
                    ["doc", "close"],
                    payload={"document": doc, "discardChanges": True, "releaseProcess": release},
                )
                if doc in runner.owned_docs:
                    runner.owned_docs.remove(doc)
                if release and failure is None:
                    runner.check(
                        "收尾优雅释放本脚本拉起的 SOLIDWORKS 进程",
                        close_res.get("processReleased") is True,
                        {"processReleased": close_res.get("processReleased"), "releaseWarning": close_res.get("releaseWarning")},
                    )
            except Exception as exc:
                runner.checks.append({"name": "收尾关闭残留文档", "passed": False, "details": str(exc)})

        if runner.launched_by_test and not remaining and runner.app_ref is not None:
            try:
                docs_now = runner.cmd(["doc", "list"])
                if not docs_now:
                    tmp_doc = runner.cmd(["doc", "new"], payload={"kind": "part"})["document"]
                    runner.cmd(["doc", "close"], payload={"document": tmp_doc, "discardChanges": True, "releaseProcess": True})
            except Exception:
                pass
        elif runner.original_active and not runner.launched_by_test:
            try:
                runner.cmd(["doc", "activate"], payload={"document": runner.original_active})
            except Exception:
                pass

        # 2. 停止本脚本专属命名管道守护进程
        try:
            runner.run_raw(["daemon", "stop"], timeout=20)
        except Exception:
            pass

    elapsed_s = round(time.perf_counter() - started, 2)
    passed_count = sum(1 for c in runner.checks if c["passed"])
    total_count = len(runner.checks)
    all_passed = failure is None and total_count > 0 and passed_count == total_count

    keep_dir = (not all_passed) or args.keep_artifacts or (not auto_temp)
    summary = {
        "passed": all_passed,
        "elapsedSeconds": elapsed_s,
        "checksPassed": passed_count,
        "checksTotal": total_count,
        "cliCalls": runner.calls,
        "successfulCommands": sorted(runner.successful_commands),
        "solidworks": {
            "revision": runner.conn_info.get("revision"),
            "processId": runner.conn_info.get("processId"),
            "launchedByTest": runner.launched_by_test,
        },
        "caseTimings": runner.case_timings,
        "occt": occt_summary,
        "artifactsPreserved": keep_dir,
        "artifactsDir": str(work_dir) if keep_dir else None,
        "captures": runner.captures if keep_dir else [],
        "failure": failure,
    }

    if keep_dir:
        (work_dir / "result.json").write_text(
            json.dumps({**summary, "checks": runner.checks}, ensure_ascii=False, indent=2),
            encoding="utf-8",
        )
    else:
        shutil.rmtree(work_dir, ignore_errors=True)

    print(json.dumps(summary, ensure_ascii=False, indent=2), flush=True)
    return 0 if all_passed else 1


if __name__ == "__main__":
    sys.exit(main())
