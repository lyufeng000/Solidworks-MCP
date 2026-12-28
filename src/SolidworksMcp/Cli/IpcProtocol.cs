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
    public const int MaxPipeNameLength = 128;

    internal static int TargetYear =>
#if OFFLINE_TESTS
        SwProfile.For(34).Year;
#else
        SwCompatibility.Profile.Year;
#endif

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

    public static string ValidatePipeName(string? pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("管道名称不能为空。", nameof(pipeName));
        string trimmed = pipeName.Trim();
        if (trimmed.Length > MaxPipeNameLength)
            throw new ArgumentException($"管道名称长度不能超过 {MaxPipeNameLength} 个字符。", nameof(pipeName));
        if (trimmed.Contains('\\') || trimmed.Contains('/') || trimmed.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"管道名称不能包含反斜杠、斜杠或 \"..\"：{trimmed}", nameof(pipeName));
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
                throw new ArgumentException("管道名称不能包含控制字符。", nameof(pipeName));
        }
        return trimmed;
    }

    public static string GetPipeName(string? overridePipe = null)
    {
        if (overridePipe != null) return ValidatePipeName(overridePipe);
        var env = Environment.GetEnvironmentVariable("SW_CLI_PIPE");
        if (!string.IsNullOrWhiteSpace(env)) return ValidatePipeName(env);
        return ValidatePipeName($"solidworks-cli-sw{TargetYear}-{SanitizeUser(Environment.UserName)}");
    }

    public static string GetMutexName(string pipeName) => @"Local\SolidworksCli.Daemon." + ValidatePipeName(pipeName);

    public static async Task<IpcResponse?> TrySendOnceAsync(string pipeName, IpcRequest req, int connectTimeoutMs, CancellationToken ct = default)
    {
        pipeName = ValidatePipeName(pipeName);
        using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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

        int timeoutMs = req.Type is "invoke" or "batch" ? ExecutionTimeoutMs(req) : 5000;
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

    // Each Visualize frame starts a separate OfflineRenderer process. A short
    // motion sequence can exceed ten minutes even when no COM call is stalled.
    internal static int DefaultExecutionTimeoutMs(IpcRequest request)
    {
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static long RenderSeconds(string? command, JsonObject? args)
        {
            if (command == null || !string.Equals(Text(args?["action"]), "animation", StringComparison.OrdinalIgnoreCase))
                return 0;
            var cmd = command.Trim();
            if (cmd.StartsWith("sw ", StringComparison.OrdinalIgnoreCase)) cmd = cmd[3..].Trim();
            var words = cmd.Split([' ', '\t', '.', '/', ':'], StringSplitOptions.RemoveEmptyEntries);
            if (!cmd.Equals("sw_visualize", StringComparison.OrdinalIgnoreCase) &&
                !string.Join(" ",words).Equals("view visualize", StringComparison.OrdinalIgnoreCase)) return 0;
            int count = 12;
            if (args?["settings"] is JsonObject settings && settings["frames"] is JsonValue frames &&
                frames.TryGetValue<int>(out var parsed) && parsed is >= 2 and <= 1800) count = parsed;
            return 120L + count * 180L;
        }

        long seconds = RenderSeconds(request.Cmd, request.Args);
        if (request.Batch is { } batch)
        {
            var steps = batch is JsonObject container ? container["steps"] as JsonArray : batch as JsonArray;
            if (steps != null)
                foreach (var step in steps.OfType<JsonObject>())
                    seconds += RenderSeconds(Text(step["cmd"]),step["args"] as JsonObject);
        }
        return (int)Math.Clamp(seconds,600,86400)*1000;
    }

    static int ExecutionTimeoutMs(IpcRequest req)
    {
        string? value = Environment.GetEnvironmentVariable("SW_CLI_TIMEOUT_SECONDS");
        if (string.IsNullOrWhiteSpace(value)) return DefaultExecutionTimeoutMs(req);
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
        pipeName = ValidatePipeName(pipeName);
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
        string? applicationName = !string.IsNullOrEmpty(exePath) && Path.IsPathFullyQualified(exePath) ? exePath : null;
        bool ok = CreateProcessW(
            lpApplicationName: applicationName,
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

    // 标准 Windows MSVCRT CommandLineToArgvW 转义规则：
    // 仅在双引号前或字符串结尾闭合引号前倍增连续反斜杠，绝不对普通路径分隔符加倍。
    internal static string QuoteArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        bool needsQuotes = false;
        foreach (char c in arg)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }
        if (!needsQuotes) return arg;

        var sb = new StringBuilder(arg.Length + 8);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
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
