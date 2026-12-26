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

        using var writer = new StreamWriter(client, Utf8NoBom, bufferSize: 16384, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);

        string line = JsonSerializer.Serialize(req, CliJson.Compact);
        await writer.WriteLineAsync(line.AsMemory(), ct);
        await writer.FlushAsync(ct);

        string? respLine = await reader.ReadLineAsync(ct);
        if (string.IsNullOrWhiteSpace(respLine))
            throw new IOException("守护进程关闭了管道连接且未返回响应。");

        var resp = JsonSerializer.Deserialize<IpcResponse>(respLine, CliJson.Compact);
        return resp ?? throw new IOException("守护进程返回了无效响应。");
    }

    public static async Task<IpcResponse> SendWithAutoStartAsync(string pipeName, IpcRequest req, int idleMinutes = DefaultIdleMinutes, CancellationToken ct = default)
    {
        // Fast path: daemon already hot
        var direct = await TrySendOnceAsync(pipeName, req, 250, ct);
        if (direct != null) return direct;

        // Cold path: spawn detached daemon and wait up to 15s for pipe readiness
        int spawnedPid = SpawnDetachedDaemon(pipeName, idleMinutes);
        var sw = Stopwatch.StartNew();
        int delayMs = 40;
        Exception? lastErr = null;

        while (sw.ElapsedMilliseconds < AutoStartTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ping = await TrySendOnceAsync(pipeName, new IpcRequest { Type = "ping" }, 200, ct);
                if (ping is { Ok: true })
                {
                    var resp = await TrySendOnceAsync(pipeName, req, 2000, ct);
                    if (resp != null) return resp;
                }
            }
            catch (Exception ex)
            {
                lastErr = ex;
            }
            await Task.Delay(delayMs, ct);
            delayMs = Math.Min(delayMs + 30, 200);
        }

        throw new TimeoutException($"自动拉起守护进程（PID={spawnedPid}，管道={pipeName}）在 {AutoStartTimeoutMs / 1000}s 内未就绪。{(lastErr != null ? "最后错误: " + lastErr.Message : "")}");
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
