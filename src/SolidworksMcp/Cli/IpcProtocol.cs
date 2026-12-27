using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SolidworksMcp.Cli;

internal sealed class IpcRequest
{
    public string Type { get; set; } = "invoke";
    public string? Cmd { get; set; }
    public JsonObject? Args { get; set; }
    public JsonNode? Batch { get; set; }
    public string? Cwd { get; set; }
    // Local named pipes only. The client and daemon share a monotonic boot clock.
    public long? DeadlineTick { get; set; }
}

internal sealed class IpcResponse
{
    public bool Ok { get; set; }
    public int ExitCode { get; set; }
    public JsonNode? Payload { get; set; }
    public string? Error { get; set; }
}

internal static class IpcProtocol
{
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    public const int DefaultIdleMinutes = 30;
    public const int AutoStartTimeoutMs = 15000;

    public static string SanitizeUser(string? user)
    {
        if (string.IsNullOrWhiteSpace(user)) return "default";
        var sb = new StringBuilder(user.Length);
        foreach (char c in user)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                sb.Append(char.ToLowerInvariant(c));
            else
                sb.Append('_');
        }
        var s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? "default" : s;
    }

    public static string GetPipeName(string? overridePipe = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePipe)) return overridePipe.Trim();
        var env = Environment.GetEnvironmentVariable("SW_CLI_PIPE");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        return "solidworks-cli-" + SanitizeUser(Environment.UserName);
    }

    public static string GetMutexName(string pipeName) => @"Local\SolidworksCli.Daemon." + pipeName;

    public static async Task<IpcResponse?> TrySendOnceAsync(string pipeName, IpcRequest req, int connectTimeoutMs, CancellationToken ct = default)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(connectTimeoutMs, ct);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        int timeoutMs = req.Type is "invoke" or "batch" ? ExecutionTimeoutMs() : 5000;
        req.DeadlineTick = Environment.TickCount64 + timeoutMs;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        using var reader = new StreamReader(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
        try
        {
            byte[] frame = Utf8NoBom.GetBytes(JsonSerializer.Serialize(req, CliJson.Compact) + "\n");
            await client.WriteAsync(frame, deadline.Token);
            string? line = await reader.ReadLineAsync(deadline.Token);
            if (string.IsNullOrWhiteSpace(line))
                throw new IOException("守护进程关闭了管道连接且未返回响应。");
            return JsonSerializer.Deserialize<IpcResponse>(line, CliJson.Compact)
                ?? throw new IOException("守护进程返回了无效响应。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"等待守护进程响应超过 {timeoutMs / 1000} 秒。正在执行的 COM 调用可能仍会完成。");
        }
        catch (JsonException ex)
        {
            throw new IOException("守护进程响应格式无效。", ex);
        }
    }

    static int ExecutionTimeoutMs()
    {
        string? value = Environment.GetEnvironmentVariable("SW_CLI_TIMEOUT_SECONDS");
        if (string.IsNullOrWhiteSpace(value)) return 600_000;
        if (!int.TryParse(value, out int seconds) || seconds is < 1 or > 86400)
            throw new ArgumentException("SW_CLI_TIMEOUT_SECONDS 必须是 1 至 86400 的整数。");
        return seconds * 1000;
    }

    public static async Task<IpcResponse> SendWithAutoStartAsync(string pipeName, IpcRequest req, int idleMinutes = DefaultIdleMinutes, CancellationToken ct = default)
    {
        // Fast path: daemon already hot
        var direct = await TrySendOnceAsync(pipeName, req, 250, ct);
        if (direct != null) return direct;

        int spawnedPid = SpawnDetachedDaemon(pipeName, idleMinutes);
        return await SendAfterStartupAsync(pipeName, req, spawnedPid, ct);
    }

    internal static async Task<IpcResponse> SendAfterStartupAsync(string pipeName, IpcRequest req, int spawnedPid, CancellationToken ct)
    {
        // Only a failed connection returns null. Once connected, never replay the request,
        // including when the daemon completed a write but lost its reply.
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < AutoStartTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var response = await TrySendOnceAsync(pipeName, req, 250, ct);
            if (response != null) return response;
            await Task.Delay(40, ct);
        }
        throw new TimeoutException($"自动拉起守护进程（PID={spawnedPid}，管道={pipeName}）在 {AutoStartTimeoutMs / 1000}s 内未就绪。");
    }

    public static async Task<IpcResponse> EnsureStartedAsync(string pipeName, int idleMinutes = DefaultIdleMinutes, CancellationToken ct = default)
    {
        var existing = await TrySendOnceAsync(pipeName, new IpcRequest { Type = "status" }, 250, ct);
        if (existing is { Ok: true })
        {
            if (existing.Payload is JsonObject root && root["data"] is JsonObject data)
            {
                data["started"] = false;
                data["alreadyRunning"] = true;
            }
            return existing;
        }

        int spawnedPid = SpawnDetachedDaemon(pipeName, idleMinutes);
        var sw = Stopwatch.StartNew();
        int delayMs = 40;
        while (sw.ElapsedMilliseconds < AutoStartTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var status = await TrySendOnceAsync(pipeName, new IpcRequest { Type = "status" }, 250, ct);
                if (status is { Ok: true })
                {
                    if (status.Payload is JsonObject root && root["data"] is JsonObject data)
                    {
                        data["started"] = true;
                        data["alreadyRunning"] = false;
                    }
                    return status;
                }
            }
            catch { }
            await Task.Delay(delayMs, ct);
            delayMs = Math.Min(delayMs + 30, 200);
        }

        throw new TimeoutException($"守护进程（PID={spawnedPid}）启动超时（{AutoStartTimeoutMs / 1000}s）。");
    }

    public static int SpawnDetachedDaemon(string pipeName, int idleMinutes)
    {
        var baseDir = AppContext.BaseDirectory;
        var appHostExe = Path.Combine(baseDir, "SolidworksMcp.exe");
        var currentProcess = Environment.ProcessPath;
        bool launchedViaDotnet = !string.IsNullOrEmpty(currentProcess)
            && Path.GetFileName(currentProcess).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);
        string exePath;
        string cmdLine;
        string daemonArgs = $"daemon serve --pipe {QuoteArg(pipeName)} --idle-minutes {idleMinutes}";

        if (!launchedViaDotnet && File.Exists(appHostExe))
        {
            exePath = appHostExe;
            cmdLine = $"{QuoteArg(exePath)} {daemonArgs}";
        }
        else
        {
            exePath = currentProcess ?? "dotnet";
            var dllPath = Path.Combine(baseDir, "SolidworksMcp.dll");
            cmdLine = $"{QuoteArg(exePath)} {QuoteArg(dllPath)} {daemonArgs}";
        }

        // Use Win32 CreateProcessW with bInheritHandles=false + DETACHED_PROCESS | CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP
        // so the background daemon NEVER inherits parent stdout/stderr pipes (preventing subprocess.run hangs!).
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        const uint CREATE_NO_WINDOW = 0x08000000;
        const uint DETACHED_PROCESS = 0x00000008;
        const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
        uint flags = CREATE_NO_WINDOW | DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP;

        var cmdBuf = new StringBuilder(cmdLine);
        bool ok = CreateProcessW(
            lpApplicationName: null,
            lpCommandLine: cmdBuf,
            lpProcessAttributes: IntPtr.Zero,
            lpThreadAttributes: IntPtr.Zero,
            bInheritHandles: false,
            dwCreationFlags: flags,
            lpEnvironment: IntPtr.Zero,
            lpCurrentDirectory: baseDir,
            lpStartupInfo: ref si,
            lpProcessInformation: out var pi);

        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"无法启动后台守护进程（Win32 Error {err}）：{cmdLine}");
        }

        try
        {
            return unchecked((int)pi.dwProcessId);
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
        }
    }

    static string QuoteArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
}
