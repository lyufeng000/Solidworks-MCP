"""只在 SW_TEST_PROCESS_ID 指定的空白测试实例运行。用 --expect-progress 对照旧版。"""
import argparse
import ctypes as ct
import os
import threading
from ctypes import wintypes as wt

from engineering import plate
from real_helpers import Scenario

PROGRESS = 850  # swEnableInterfDetProgressDlg
MULTITHREAD = 854  # swEnableInterfDetMultiThread


class DialogSamples:
    """被动记录测试进程的可见顶层窗口。不向窗口发送命令，不操作控件。"""

    def __init__(self, pid, title):
        self.pid, self.title = pid, title.casefold()
        self.samples = 0
        self.seen = set()
        self.stop = threading.Event()
        self.ready = threading.Event()
        self.thread = threading.Thread(target=self.observe, daemon=True)
        self.error = None

    def observe(self):
        try:
            user = ct.WinDLL("user32", use_last_error=True)
            proc = ct.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
            user.EnumWindows.argtypes = [proc, wt.LPARAM]
            user.GetWindowThreadProcessId.argtypes = [wt.HWND, ct.POINTER(wt.DWORD)]
            user.IsWindowVisible.argtypes = [wt.HWND]
            user.GetWindowTextW.argtypes = [wt.HWND, wt.LPWSTR, ct.c_int]
            pid = wt.DWORD()
            title = ct.create_unicode_buffer(512)

            @proc
            def visit(hwnd, unused):
                user.GetWindowThreadProcessId(hwnd, ct.byref(pid))
                if pid.value == self.pid and user.IsWindowVisible(hwnd):
                    if user.GetWindowTextW(hwnd, title, len(title)) and self.title in title.value.casefold():
                        self.seen.add(hwnd)
                return True

            while not self.stop.is_set():
                if not user.EnumWindows(visit, 0):
                    raise ct.WinError(ct.get_last_error())
                self.samples += 1
                self.ready.set()
                self.stop.wait(0.001)
        except Exception as exc:
            self.error = exc
            self.ready.set()

    def __enter__(self):
        self.thread.start()
        if not self.ready.wait(5) or self.error:
            self.stop.set()
            raise RuntimeError("无法采样测试实例窗口") from self.error
        return self

    def __exit__(self, *args):
        self.stop.set()
        self.thread.join(5)
        if self.error or self.thread.is_alive() or not self.samples:
            raise RuntimeError("窗口采样未完成") from self.error


def run(s, args):
    tool = s.c.tool
    pid = s.connection["processId"]
    s.check("独立空白测试实例", pid == int(os.environ["SW_TEST_PROCESS_ID"]) and not s.before, pid)
    app = s.connection["application"]["ref"]

    def preference(key):
        return s.api(app, "ISldWorks", "GetUserPreferenceToggle", "session", UserPreferenceToggle=key)

    def progress(value):
        if preference(PROGRESS) != value:
            s.api(app, "ISldWorks", "SetUserPreferenceToggle", "session", UserPreferenceValue=PROGRESS, OnFlag=value)
        s.check("进度偏好写入后回读", preference(PROGRESS) == value, value)

    original, threads = preference(PROGRESS), preference(MULTITHREAD)
    try:
        d = plate(s, 10, 10, 10)
        path = str(s.output / "interference.SLDPRT")
        tool("sw_document_save", document=d, path=path)
        a = s.new("assembly")
        first, moving = [tool("sw_component_add", document=a, path=path, fixedComponent=x == 0,
                              translationMm=[x, 0, 0])["component"]["ref"] for x in (0, 9)]

        def check(label, x, enabled, invalid=False):
            progress(enabled)
            tool("sw_component_transform", document=a, component=moving, translationMm=[x, 0, 0])
            tool("sw_select", document=a, entities=[first], mark=4)
            spec = dict(active=["duplicate", "duplicate"]) if invalid else dict(
                pairs=[dict(first=first, second=moving, minMm=1)])
            with DialogSamples(pid, args.title) as watch:
                report = tool("sw_interference", document=a, expectations=spec, expect_error=invalid)
            s.check(label + " 窗口采样", bool(watch.seen) == (args.expect_progress and enabled),
                    dict(samples=watch.samples, progressWindows=len(watch.seen)))
            s.check(label + " 进度和多线程偏好", preference(PROGRESS) == enabled and preference(MULTITHREAD) == threads)
            selected = tool("sw_select", document=a, readOnly=True)
            s.check(label + " 选择和标记恢复", selected["count"] == 1 and selected["items"][0]["mark"] == 4
                    and selected["items"][0]["entity"]["ref"] == first)
            if invalid:
                s.check("计算后触发清单校验异常", "唯一的非空实例名" in str(report))
                return
            overlap = x < 10
            s.check(label + " 完整性、干涉数和间隙判定", report["complete"] and report["count"] == int(overlap)
                    and report["acceptance"]["status"] == ("fail" if overlap else "pass"))
            s.near(label + " 干涉体积 mm³", report["totalVolumeMm3"], max(0, 10 - x) * 100, 1e-4)

        check("重叠", 8, True)
        if not args.expect_progress:
            check("分离", 12, True)
            check("重复调用", 9, True)
            check("异常", 7, True, invalid=True)
            check("原本关闭", 6, False)
    finally:
        progress(original)
        s.check("最终恢复原设置", preference(PROGRESS) == original and preference(MULTITHREAD) == threads)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--dll", required=True)
    p.add_argument("--output", required=True)
    p.add_argument("--title", default="计算干涉检查", help="本机 SOLIDWORKS 干涉进度窗口标题")
    p.add_argument("--expect-progress", action="store_true", help="只用旧版确认采样能捕获进度窗口")
    args = p.parse_args()
    if not __debug__ or not os.environ.get("SW_TEST_PROCESS_ID") or not args.title.strip():
        p.error("需启用断言，指定独立测试实例的 SW_TEST_PROCESS_ID 及非空窗口标题")
    with Scenario(args.dll, args.output) as scenario:
        run(scenario, args)
