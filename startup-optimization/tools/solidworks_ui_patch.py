"""针对已核验 SOLIDWORKS 2025 SP5 DLL 的局部优化补丁，可验证和逆向恢复。"""
import argparse
import contextlib
import ctypes
import hashlib
import json
import msvcrt
import os
from pathlib import Path
import subprocess
import sys

sys.stdout.reconfigure(encoding="utf-8")

MANIFEST = Path(__file__).with_name("solidworks_ui_patch.json")

def digest(data):
    return hashlib.sha256(data).hexdigest()

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("status", "apply", "revert"))
    parser.add_argument("--files", nargs="+", choices=("slduiu.dll", "sldappu.dll"))
    parser.add_argument("--sw-install-dir", type=Path, required=True, help="目标电脑 SW 安装根目录；必须显式指定")
    args = parser.parse_args()
    root = args.sw_install_dir.resolve(strict=True)
    records = json.loads(MANIFEST.read_text(encoding="utf-8"))
    if args.files:
        records = [item for item in records if item["name"] in args.files]
    if args.action == "status":
        for item in records:
            current = digest((root / item["name"]).read_bytes())
            state = "原版" if current == item["original_sha256"] else "已优化" if current == item["patched_sha256"] else "版本或内容不匹配"
            print(f'{item["name"]}: {state} ({current})')
        return
    running = subprocess.check_output(["tasklist", "/FI", "IMAGENAME eq SLDWORKS.exe", "/FO", "CSV", "/NH"])
    if b"sldworks.exe" in running.lower():
        raise RuntimeError("请先正常退出所有 SOLIDWORKS 实例。")
    forward = args.action == "apply"
    source_key, target_key = ("original_sha256", "patched_sha256") if forward else ("patched_sha256", "original_sha256")
    before_key, after_key = ("before", "after") if forward else ("after", "before")
    create_file = ctypes.WinDLL("kernel32", use_last_error=True).CreateFileW
    create_file.argtypes = (ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p)
    create_file.restype = ctypes.c_void_p
    pending = []
    with contextlib.ExitStack() as stack:
        # 先独占打开全部文件并核对完整哈希，再修改任何字节。
        for item in records:
            path = root / item["name"]
            handle = create_file(str(path), 0xC0000000, 0, None, 3, 0x80, None)
            if handle == ctypes.c_void_p(-1).value:
                raise ctypes.WinError(ctypes.get_last_error())
            fd = msvcrt.open_osfhandle(handle, os.O_RDWR | os.O_BINARY)
            stream = stack.enter_context(os.fdopen(fd, "r+b", buffering=0))
            original = stream.read()
            actual = digest(original)
            if actual == item[target_key]:
                print(f'{item["name"]}: 已处于目标状态')
                continue
            if actual != item[source_key]:
                raise RuntimeError(f'{item["name"]}: 完整哈希不匹配，未写入。')
            updated = bytearray(original)
            for change in item["changes"]:
                offset = change["offset"]
                before, after = bytes.fromhex(change[before_key]), bytes.fromhex(change[after_key])
                if len(before) != len(after) or original[offset:offset + len(before)] != before:
                    raise RuntimeError(f'{item["name"]}: 补丁范围校验失败。')
                updated[offset:offset + len(after)] = after
            if digest(updated) != item[target_key]:
                raise RuntimeError(f'{item["name"]}: 目标哈希校验失败。')
            pending.append((item, stream, original))
        try:
            for item, stream, original in pending:
                for change in item["changes"]:
                    stream.seek(change["offset"])
                    stream.write(bytes.fromhex(change[after_key]))
                os.fsync(stream.fileno())
                stream.seek(0)
                if digest(stream.read()) != item[target_key]:
                    raise RuntimeError(f'{item["name"]}: 写入后校验失败。')
        except BaseException:
            # 只从本次进程内存撤销改动，不创建软件副本或备份文件。
            for item, stream, original in pending:
                for change in item["changes"]:
                    offset = change["offset"]
                    stream.seek(offset)
                    stream.write(original[offset:offset + len(bytes.fromhex(change[before_key]))])
                os.fsync(stream.fileno())
            raise
    for item, _, _ in pending:
        print(f'{item["name"]}: {"优化已应用" if forward else "已恢复原版"}，完整 SHA-256 校验通过')

if __name__ == "__main__":
    main()
