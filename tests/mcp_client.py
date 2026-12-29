"""仅使用 Python 标准库的 stdio MCP 验收客户端；不代替服务端官方 SDK。"""
import os
import json
import hashlib
import queue
import subprocess
import threading
import time
import datetime
from pathlib import Path


class Client:
    def __init__(self, dll: Path, log: Path, *, command=None):
        log.parent.mkdir(parents=True, exist_ok=True)
        self.log = log.open("w", encoding="utf-8")
        self.process = subprocess.Popen(command or ["dotnet", str(dll), "mcp"], stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=self.log, text=True, encoding="utf-8", bufsize=1)
        self.responses = queue.Queue()
        self.seq = 0
        self.calls = []
        self.monitor_requests = {}
        self.last_dialog = None
        self.monitor_events = []
        self.binary_sha256 = hashlib.sha256(dll.read_bytes()).hexdigest()
        threading.Thread(target=self._read, daemon=True).start()
        self.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
            "clientInfo": {"name": "solidworks-mcp-verification", "version": "1.0.0"}})
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _read(self):
        try:
            for line in self.process.stdout:
                self.responses.put(json.loads(line))
        except Exception as error:
            self.responses.put({"readerError": str(error)})
        finally:
            self.responses.put({"eof": True})

    def send(self, obj):
        self.process.stdin.write(json.dumps(obj, ensure_ascii=False) + "\n")
        self.process.stdin.flush()

    def request(self, method, params, timeout=90):
        self.seq += 1
        seq = self.seq
        self.send({"jsonrpc": "2.0", "id": seq, "method": method, "params": params})
        deadline = time.monotonic() + timeout
        next_monitor = time.monotonic() + 3
        can_monitor = method == "tools/call" and params.get("name") != "sw_session_status"
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f"MCP 请求 {seq} 超过 {timeout}s；执行结果未知，禁止直接重试写操作")
            try:
                response = self.responses.get(timeout=min(remaining, 1))
            except queue.Empty:
                if can_monitor and time.monotonic() >= next_monitor and not self.monitor_requests:
                    self.seq += 1
                    self.monitor_requests[self.seq] = (params.get("name"), seq)
                    self.send({"jsonrpc":"2.0","id":self.seq,"method":"tools/call","params":{"name":"sw_session_status","arguments":{}}})
                    next_monitor = time.monotonic() + 3
                continue
            if "eof" in response or "readerError" in response:
                raise RuntimeError(f"MCP 进程退出或协议损坏：{response}")
            if response.get("id") in self.monitor_requests:
                observed_call, observed_id = self.monitor_requests.pop(response["id"])
                payload = response.get("result", {})
                state = payload.get("structuredContent", {}).get("data", {})
                if state:
                    self.calls.append({"tool":"sw_session_status","arguments":{},"response":payload["structuredContent"],"isError":payload.get("isError",False),"backgroundObservation":True})
                    event = {"waitingFor":observed_call, "requestId":observed_id, "status":state}
                    self.monitor_events.append(event)
                    if state.get("potentiallyBlocked"):
                        signature = repr(state.get("windows"))
                        if signature != self.last_dialog:
                            print(json.dumps({"modalDetected":event},ensure_ascii=False),flush=True)
                        self.last_dialog = signature
                    else:
                        self.last_dialog = None
                continue
            if response.get("id") != seq:
                continue
            if "error" in response:
                raise RuntimeError(response["error"])
            return response["result"]

    def tool(self, tool_name, expect_error=False, **arguments):
        # Pin every test connection to the disposable instance when explicitly selected.
        pid = os.getenv("SW_TEST_PROCESS_ID")
        if tool_name == "sw_connect" and pid:
            arguments.update(processId=int(pid), launch=False, closeEmptyInstances=False)
        started_at = datetime.datetime.now(datetime.timezone.utc).isoformat()
        started = time.monotonic()
        # B-rep ray tracing can take several minutes. Keep reporting modal dialogs while waiting.
        timeout = 300 if tool_name in {"sw_dfm_check", "sw_undercut_check", "sw_symmetry_check", "sw_dfmxpress"} else 90
        if tool_name == "sw_plastics_study" and arguments.get("action") in {"prepare", "mesh"}:
            timeout = 300
        if tool_name == "sw_flow_results":
            timeout = 600
        if tool_name == "sw_cam" and arguments.get("action") in {"simulate","post"}:
            timeout = 360
        if tool_name == "sw_scanto3d":
            timeout = 360
        if tool_name == "sw_featureworks" and arguments.get("action") == "recognize":
            timeout = int(arguments.get("timeoutSeconds",120)) + 120
        if tool_name == "sw_visualize" and arguments.get("action") == "animation":
            timeout = 120 + int(arguments.get("settings", {}).get("frames", 12))*180
        if tool_name == "sw_visualize" and arguments.get("action") in {"render", "project"}:
            timeout = 360
        if tool_name == "sw_flow_project" and arguments.get("action") == "build-mesh":
            timeout = 900
        if tool_name == "sw_drawing" and arguments.get("action") == "auto_generate":
            timeout = 240
        if tool_name == "sw_flow_run" and arguments.get("nativeExistingProject"):
            timeout = 900
        request_id = self.seq + 1
        result = self.request("tools/call", {"name": tool_name, "arguments": arguments}, timeout=timeout)
        body = result.get("structuredContent")
        if body is None:
            body = json.loads(result["content"][0]["text"])
        self.calls.append({"tool": tool_name, "requestId": request_id, "arguments": arguments, "response": body,
            "isError": result.get("isError", False), "startedAt": started_at,
            "completedAt":datetime.datetime.now(datetime.timezone.utc).isoformat(),"elapsedMs":(time.monotonic()-started)*1000})
        if expect_error:
            assert result.get("isError"), (tool_name, "预期错误但调用成功", body)
            return body
        if result.get("isError") or not body.get("ok"):
            raise RuntimeError(f"{tool_name}: {body}")
        if tool_name == "sw_connect" and pid and body["data"]["processId"] != int(pid):
            raise RuntimeError("SOLIDWORKS 测试进程不匹配")
        if tool_name == "sw_connect":
            sample = self.tool("sw_session_status")
            if not sample.get("processAlive") or sample.get("processId") != body["data"]["processId"]:
                raise RuntimeError("连接后会话采样 PID 不一致")
            self.calls[-1]["backgroundObservation"] = True
            self.monitor_events.append({"waitingFor": "sw_connect", "requestId": request_id,
                                        "phase": "connected", "status": sample})
        return body["data"]

    def stop(self):
        if self.process.poll() is None:
            self.process.stdin.close()
            try:
                self.process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                self.process.terminate()
                self.process.wait(timeout=5)
        self.log.close()
        self.log_path_monitor().write_text(json.dumps(self.monitor_events,ensure_ascii=False,indent=2),encoding="utf-8")

    def log_path_monitor(self):
        return Path(self.log.name).with_name("session-monitor.json")
