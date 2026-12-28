using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace SolidworksMcp.Cli;

internal sealed class SwDaemonServer : IDisposable
{
    readonly string pipeName;
    readonly TimeSpan idleTimeout;
    readonly DateTime startedUtc = DateTime.UtcNow;
    readonly CancellationTokenSource shutdownCts = new();
    readonly Lazy<Task<RuntimeContext>> runtimeTask;

    long lastActivityTick = Environment.TickCount64;
    int activeRequests;
    long requestsHandled;
    string? workerError;

    sealed record RuntimeContext(ApiCatalog Catalog, SwWorker Worker, SwTools Tools);

    SwDaemonServer(string pipeName, int idleMinutes)
    {
        this.pipeName = IpcProtocol.ValidatePipeName(pipeName);
        idleTimeout = idleMinutes > 0 ? TimeSpan.FromMinutes(idleMinutes) : Timeout.InfiniteTimeSpan;
        runtimeTask = new Lazy<Task<RuntimeContext>>(
            () => Task.Run(InitializeRuntimeWithGuard),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    RuntimeContext InitializeRuntimeWithGuard()
    {
        try
        {
            return InitializeRuntime();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref workerError, ex.Message);
            Console.Error.WriteLine($"[sw-daemon] 后台运行时初始化失败，守护进程将自动退出以便下次重建: {ex}");
            RequestShutdown();
            throw;
        }
    }

    static RuntimeContext InitializeRuntime()
    {
        SwCompatibility.VerifyInstalledInterop();
        var catalog = new ApiCatalog();
        var worker = new SwWorker(catalog);
        try
        {
            var tools = new SwTools(worker, catalog);
            return new RuntimeContext(catalog, worker, tools);
        }
        catch
        {
            try { worker.Dispose(); } catch { }
            throw;
        }
    }

    internal const int ReadLineTimeoutMs = 10_000;
    internal const int MaxRequestLineChars = 16 * 1024 * 1024;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Task<int> RunAsync(string pipeName, int idleMinutes)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerThread = new Thread(() =>
        {
            string mutexName = IpcProtocol.GetMutexName(pipeName);
            bool acquired = false;
            using var singleInstanceMutex = new Mutex(initiallyOwned: false, name: mutexName);
            try
            {
                try
                {
                    acquired = singleInstanceMutex.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    Console.Error.WriteLine($"[sw-daemon] 守护进程已在运行（管道: {pipeName}），本次重复启动自动退出。");
                    tcs.TrySetResult(CliExitCodes.Ok);
                    return;
                }

                using var server = new SwDaemonServer(pipeName, idleMinutes);
                ConsoleCancelEventHandler cancelHandler = (_, e) =>
                {
                    e.Cancel = true;
                    server.RequestShutdown();
                };
                Console.CancelKeyPress += cancelHandler;

                try
                {
                    server.ServeLoopAsync().GetAwaiter().GetResult();
                    tcs.TrySetResult(CliExitCodes.Ok);
                }
                finally
                {
                    Console.CancelKeyPress -= cancelHandler;
                }
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                if (acquired)
                {
                    try { singleInstanceMutex.ReleaseMutex(); } catch { }
                }
            }
        })
        {
            Name = "SwDaemonMutexOwner",
            IsBackground = false
        };
        ownerThread.Start();
        return tcs.Task;
    }

    void TouchActivity() => Volatile.Write(ref lastActivityTick, Environment.TickCount64);

    void RequestShutdown()
    {
        try { shutdownCts.Cancel(); } catch { }
    }

    async Task ServeLoopAsync()
    {
        var ct = shutdownCts.Token;

        // Pre-warm ApiCatalog + SwWorker in background after pipe loop starts
        _ = Task.Run(async () =>
        {
            try { await runtimeTask.Value; }
            catch { /* InitializeRuntimeWithGuard 已记录 workerError 并触发优雅退出 */ }
        }, CancellationToken.None);

        // Idle watchdog
        Task? watchdog = null;
        if (idleTimeout != Timeout.InfiniteTimeSpan)
        {
            watchdog = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(5000, ct);
                        if (Volatile.Read(ref activeRequests) == 0)
                        {
                            long elapsedMs = Environment.TickCount64 - Volatile.Read(ref lastActivityTick);
                            if (elapsedMs >= idleTimeout.TotalMilliseconds)
                            {
                                Console.Error.WriteLine($"[sw-daemon] 空闲超过 {idleTimeout.TotalMinutes:F0} 分钟，自动优雅退出。");
                                RequestShutdown();
                                break;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);
        }

        var clientTasks = new List<Task>();
        object listLock = new();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await pipe.WaitForConnectionAsync(ct);
                    var accepted = pipe;
                    pipe = null;

                    var task = Task.Run(() => HandleConnectionAsync(accepted, ct), CancellationToken.None);
                    lock (listLock)
                    {
                        clientTasks.RemoveAll(t => t.IsCompleted);
                        clientTasks.Add(task);
                    }
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    break;
                }
                catch (Exception ex)
                {
                    pipe?.Dispose();
                    Console.Error.WriteLine($"[sw-daemon] 管道接收异常: {ex.Message}");
                    if (!ct.IsCancellationRequested)
                        await Task.Delay(100, ct);
                }
            }
        }
        finally
        {
            Task[] pending;
            lock (listLock) { pending = clientTasks.ToArray(); }
            if (pending.Length > 0)
            {
                try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch { }
            }
            if (watchdog != null)
            {
                try { await watchdog.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
        }
    }

    internal static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        var buffer = new char[4096];
        bool sawAny = false;
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), ct);
            if (read == 0)
                return sawAny ? sb.ToString() : null;
            sawAny = true;
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (c == '\n')
                {
                    if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                if (sb.Length >= maxChars)
                    throw new InvalidDataException($"IPC 请求长度超过上限（{maxChars} 字符）。");
                sb.Append(c);
            }
        }
    }

    async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken serverCt)
    {
        Interlocked.Increment(ref activeRequests);
        TouchActivity();
        try
        {
            await using (pipe)
            {
                using var reader = new StreamReader(pipe, IpcProtocol.Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: true);
                using var writer = new StreamWriter(pipe, IpcProtocol.Utf8NoBom, bufferSize: 16384, leaveOpen: true) { AutoFlush = true };

                string? line;
                using (var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
                {
                    readTimeoutCts.CancelAfter(ReadLineTimeoutMs);
                    try
                    {
                        line = await ReadBoundedLineAsync(reader, MaxRequestLineChars, readTimeoutCts.Token);
                    }
                    catch (InvalidDataException ex)
                    {
                        await WriteResponseAsync(writer, pipe, ErrorResponse(CliExitCodes.ArgumentError, ex.Message));
                        return;
                    }
                    catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                    {
                        await WriteResponseAsync(writer, pipe, ErrorResponse(CliExitCodes.DaemonError, "读取 IPC 请求超时。"));
                        return;
                    }
                }
                if (string.IsNullOrWhiteSpace(line)) return;

                IpcRequest? req;
                try
                {
                    req = JsonSerializer.Deserialize<IpcRequest>(line, CliJson.Compact);
                }
                catch (Exception ex)
                {
                    await WriteResponseAsync(writer, pipe, new IpcResponse
                    {
                        Ok = false,
                        ExitCode = CliExitCodes.ArgumentError,
                        Error = $"IPC 请求 JSON 解析失败: {ex.Message}",
                        Payload = new JsonObject { ["ok"] = false, ["error"] = $"IPC 请求 JSON 解析失败: {ex.Message}" }
                    });
                    return;
                }

                if (req == null) return;
                if (string.IsNullOrWhiteSpace(req.Type))
                {
                    await WriteResponseAsync(writer, pipe, ErrorResponse(CliExitCodes.ArgumentError, "IPC 请求缺少有效的 type 字段。"));
                    return;
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                if (req.DeadlineTick is long end)
                {
                    long remaining = end - Environment.TickCount64;
                    if (remaining <= 0) return; // Expired while waiting for a server thread.
                    deadline.CancelAfter((int)Math.Min(remaining, int.MaxValue));
                }
                bool triggerShutdown = false;
                IpcResponse resp;

                switch (req.Type.Trim().ToLowerInvariant())
                {
                    case "ping":
                        resp = new IpcResponse
                        {
                            Ok = true,
                            ExitCode = CliExitCodes.Ok,
                            Payload = new JsonObject
                            {
                                ["ok"] = true,
                                ["data"] = new JsonObject
                                {
                                    ["pong"] = true,
                                    ["pid"] = Environment.ProcessId,
                                    ["pipe"] = pipeName
                                }
                            }
                        };
                        break;

                    case "status":
                        resp = BuildStatusResponse();
                        break;

                    case "shutdown":
                        triggerShutdown = true;
                        resp = new IpcResponse
                        {
                            Ok = true,
                            ExitCode = CliExitCodes.Ok,
                            Payload = new JsonObject
                            {
                                ["ok"] = true,
                                ["data"] = new JsonObject
                                {
                                    ["stopping"] = true,
                                    ["pid"] = Environment.ProcessId,
                                    ["pipe"] = pipeName
                                }
                            }
                        };
                        break;

                    case "invoke":
                        Interlocked.Increment(ref requestsHandled);
                        resp = await HandleInvokeAsync(req, deadline.Token);
                        break;

                    case "batch":
                        Interlocked.Increment(ref requestsHandled);
                        resp = await HandleBatchAsync(req, deadline.Token);
                        break;

                    default:
                        resp = new IpcResponse
                        {
                            Ok = false,
                            ExitCode = CliExitCodes.ArgumentError,
                            Error = $"未知 IPC 请求类型: {req.Type}",
                            Payload = new JsonObject { ["ok"] = false, ["error"] = $"未知 IPC 请求类型: {req.Type}" }
                        };
                        break;
                }

                await WriteResponseAsync(writer, pipe, resp);
                if (triggerShutdown)
                    RequestShutdown();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[sw-daemon] 请求处理异常: {ex}");
        }
        finally
        {
            TouchActivity();
            Interlocked.Decrement(ref activeRequests);
        }
    }

    static async Task WriteResponseAsync(StreamWriter writer, NamedPipeServerStream pipe, IpcResponse resp)
    {
        string json = JsonSerializer.Serialize(resp, CliJson.Compact);
        try
        {
            await writer.WriteLineAsync(json);
            await writer.FlushAsync();
            if (OperatingSystem.IsWindows() && pipe.IsConnected)
                pipe.WaitForPipeDrain();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Client already disconnected before drain completed.
        }
    }

    IpcResponse BuildStatusResponse()
    {
        double uptimeSec = Math.Round((DateTime.UtcNow - startedUtc).TotalSeconds, 2);
        double idleSec = Math.Round((Environment.TickCount64 - Volatile.Read(ref lastActivityTick)) / 1000.0, 2);
        bool ready = runtimeTask.IsValueCreated && runtimeTask.Value.IsCompletedSuccessfully;
        string? currentWorkerError = Volatile.Read(ref workerError);
        if (currentWorkerError == null && runtimeTask.IsValueCreated && runtimeTask.Value.IsFaulted)
            currentWorkerError = runtimeTask.Value.Exception?.GetBaseException().Message ?? "后台运行时初始化失败。";

        JsonNode? swSession = null;
        if (ready)
        {
            try
            {
                var ctx = runtimeTask.Value.Result;
                swSession = JsonSerializer.SerializeToNode(ctx.Worker.SessionStatus(), CliJson.Compact);
            }
            catch { }
        }

        var data = new JsonObject
        {
            ["running"] = true,
            ["pid"] = Environment.ProcessId,
            ["pipe"] = pipeName,
            ["targetYear"] = SwCompatibility.Profile.Year,
            ["cliVersion"] = CliApp.ProductVersion,
            ["swInstallDir"] = SwCompatibility.InstallDir,
            ["uptimeSeconds"] = uptimeSec,
            ["idleSeconds"] = idleSec,
            ["idleTimeoutMinutes"] = idleTimeout == Timeout.InfiniteTimeSpan ? 0 : (int)idleTimeout.TotalMinutes,
            ["requestsHandled"] = Interlocked.Read(ref requestsHandled),
            ["workerReady"] = ready,
            ["workerError"] = currentWorkerError,
            ["swSession"] = swSession
        };

        return new IpcResponse
        {
            Ok = true,
            ExitCode = CliExitCodes.Ok,
            Payload = new JsonObject { ["ok"] = true, ["data"] = data }
        };
    }

    async Task<IpcResponse> HandleInvokeAsync(IpcRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Cmd))
        {
            return ErrorResponse(CliExitCodes.ArgumentError, "缺少命令名称 cmd。");
        }

        var tool = ToolRegistry.ResolveCommandString(req.Cmd);
        if (tool == null)
        {
            return ErrorResponse(CliExitCodes.ArgumentError, $"未知命令 \"{req.Cmd}\"。");
        }

        try
        {
            var argsObj = req.Args ?? new JsonObject();
            var (ok, data, error, rawEnv) = await ExecuteSingleToolAsync(tool, argsObj, req.Cwd, ct);
            JsonObject payload = rawEnv ?? (ok
                ? new JsonObject { ["ok"] = true, ["data"] = data?.DeepClone() }
                : new JsonObject { ["ok"] = false, ["error"] = error ?? "执行失败。" });

            return new IpcResponse
            {
                Ok = ok,
                ExitCode = ok ? CliExitCodes.Ok : CliExitCodes.ExecutionError,
                Payload = payload,
                Error = error
            };
        }
        catch (CliArgumentException ex)
        {
            return ErrorResponse(CliExitCodes.ArgumentError, ex.Message, ex.Hint);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[sw-daemon] 执行 {tool.FullCommand} 异常: {ex}");
            return ErrorResponse(CliExitCodes.ExecutionError, ex.Message);
        }
    }

    async Task<IpcResponse> HandleBatchAsync(IpcRequest req, CancellationToken ct)
    {
        if (req.Batch == null)
            return ErrorResponse(CliExitCodes.ArgumentError, "缺少 batch 数据。");

        try
        {
            var (allOk, payload) = await BatchEngine.ExecuteAsync(
                req.Batch,
                req.Cwd,
                ExecuteSingleToolAsync,
                ct);

            return new IpcResponse
            {
                Ok = allOk,
                ExitCode = allOk ? CliExitCodes.Ok : CliExitCodes.ExecutionError,
                Payload = payload,
                Error = allOk ? null : $"批处理在步骤 {payload["failedStep"]} 处失败。"
            };
        }
        catch (CliArgumentException ex)
        {
            var response = ErrorResponse(CliExitCodes.ArgumentError, ex.Message, ex.Hint);
            if (response.Payload is JsonObject payload)
            {
                payload["phase"] = "preflight";
                payload["completed"] = 0;
                payload["results"] = new JsonArray();
            }
            return response;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[sw-daemon] 批处理异常: {ex}");
            return ErrorResponse(CliExitCodes.ExecutionError, ex.Message);
        }
    }

    async Task<(bool Ok, JsonNode? Data, string? Error, JsonObject? RawEnvelope)> ExecuteSingleToolAsync(
        ToolDescriptor tool,
        JsonObject argsObj,
        string? cwd,
        CancellationToken ct)
    {
        var ctx = await runtimeTask.Value.WaitAsync(ct);

        if (tool.IsCaptureTool)
            return await ExecuteCaptureCliAsync(ctx.Worker, tool, argsObj, cwd, ct);

        var boundArgs = CliArgParser.BindToMethodArguments(tool, argsObj, ct);
        var invokeResult = tool.Method.Invoke(ctx.Tools, boundArgs);
        if (invokeResult is not Task<CallToolResult> task)
            throw new InvalidOperationException($"工具方法 {tool.Method.Name} 返回类型异常。");

        var callResult = await task;
        string? text = callResult.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        JsonObject? envelope = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { envelope = JsonNode.Parse(text) as JsonObject; }
            catch { }
        }

        bool isError = callResult.IsError == true || (envelope?["ok"]?.GetValue<bool>() == false);
        if (envelope == null)
        {
            envelope = isError
                ? new JsonObject { ["ok"] = false, ["error"] = text ?? "工具调用失败。" }
                : new JsonObject { ["ok"] = true, ["data"] = text };
        }

        if (isError)
        {
            string err = envelope["error"]?.GetValue<string>() ?? "工具调用失败。";
            return (false, null, err, envelope);
        }

        return (true, envelope["data"], null, envelope);
    }

    static async Task<(bool Ok, JsonNode? Data, string? Error, JsonObject? RawEnvelope)> ExecuteCaptureCliAsync(
        SwWorker worker,
        ToolDescriptor tool,
        JsonObject argsObj,
        string? cwd,
        CancellationToken ct)
    {
        CliArgParser.ValidateArgsObject(tool, argsObj);
        var paramMap = tool.Parameters.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        T GetNormalizedArg<T>(string name, T defaultValue) =>
            argsObj.TryGetPropertyValue(name, out var node) && node != null
                ? (T)CliArgParser.ConvertJsonNodeToClr(paramMap[name], node)!
                : defaultValue;

        string document = GetNormalizedArg("document", "");
        string? requestedOut = GetNormalizedArg<string?>("out", null);
        int view = GetNormalizedArg("view", 7);
        int width = GetNormalizedArg("width", 1280);
        int height = GetNormalizedArg("height", 960);

        string outPngPath = ResolveCapturePngPath(requestedOut, cwd, view);
        string tempBmp = Path.Combine(Path.GetTempPath(), $"sw-cap-{Guid.NewGuid():N}.bmp");

        try
        {
            var capture = await worker.Run(w => w.Capture(document, tempBmp, view, width, height), ct, quietEvents: true);
            string? outDir = Path.GetDirectoryName(outPngPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            // CreateNew keeps the no-overwrite guarantee even if another writer wins the race.
            await using (var file = new FileStream(outPngPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous))
                await file.WriteAsync(capture.Png, ct);

            var data = new JsonObject
            {
                ["path"] = outPngPath,
                ["format"] = "png",
                ["width"] = width,
                ["height"] = height,
                ["view"] = view,
                ["bytes"] = capture.Png.Length
            };

            // Copy actual image dimensions from capture.Metadata if available
            var metaNode = JsonSerializer.SerializeToNode(capture.Metadata, CliJson.Compact) as JsonObject;
            if (metaNode != null)
            {
                if (metaNode["width"] != null) data["width"] = metaNode["width"]!.DeepClone();
                if (metaNode["height"] != null) data["height"] = metaNode["height"]!.DeepClone();
            }

            SwTools.RecordAttempt(tool.Method.Name, ok: true);
            var env = new JsonObject { ["ok"] = true, ["data"] = data };
            return (true, data, null, env);
        }
        catch (Exception ex)
        {
            SwTools.RecordAttempt(tool.Method.Name, ok: false, ex.Message);
            Console.Error.WriteLine(ex.ToString());
            var env = new JsonObject
            {
                ["ok"] = false,
                ["error"] = ex.Message,
                ["type"] = ex.GetType().Name,
                ["hresult"] = $"0x{ex.HResult:X8}"
            };
            return (false, null, ex.Message, env);
        }
        finally
        {
            try { if (File.Exists(tempBmp)) File.Delete(tempBmp); } catch { }
        }
    }

    internal static string ResolveCapturePngPath(string? requestedOut, string? cwd, int view)
    {
        string autoName = $"capture-{DateTime.Now:yyyyMMdd-HHmmss-fff}-v{view}-{Guid.NewGuid().ToString("N")[..6]}.png";

        if (string.IsNullOrWhiteSpace(requestedOut))
        {
            string dir = ResolveDefaultCaptureDir();
            return Path.Combine(dir, autoName);
        }

        string trimmed = requestedOut.Trim();
        bool hadTrailingSeparator = trimmed.EndsWith('\\') || trimmed.EndsWith('/');
        string candidate = trimmed;
        if (!Path.IsPathFullyQualified(candidate))
        {
            string baseDir = !string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd)
                ? cwd
                : Environment.CurrentDirectory;
            candidate = Path.Combine(baseDir, candidate);
        }
        candidate = Path.GetFullPath(candidate);

        bool looksLikeDir = hadTrailingSeparator
            || Directory.Exists(candidate)
            || string.IsNullOrEmpty(Path.GetFileName(candidate));
        if (looksLikeDir)
        {
            Directory.CreateDirectory(candidate);
            return Path.Combine(candidate, autoName);
        }

        string ext = Path.GetExtension(candidate);
        if (string.IsNullOrEmpty(ext) || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            candidate = Path.ChangeExtension(candidate, ".png");

        if (!Path.GetExtension(candidate).Equals(".png", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(candidate).Contains(':'))
            throw new CliArgumentException("截图仅可输出到 PNG 文件或目录。");
        if (File.Exists(candidate))
            throw new CliArgumentException("截图目标已存在，拒绝覆盖。请指定新的 PNG 文件或目录。");
        return candidate;
    }

    internal static string ResolveDefaultCaptureDirPath(
        string? captureDirEnv = null,
        string? tempDirEnv = null,
        string? systemTempPath = null)
    {
        string? explicitCapture = captureDirEnv ?? Environment.GetEnvironmentVariable("SW_CAPTURE_DIR");
        if (!string.IsNullOrWhiteSpace(explicitCapture))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitCapture.Trim()));

        string? explicitTemp = tempDirEnv ?? Environment.GetEnvironmentVariable("SW_TEMP_DIR");
        if (!string.IsNullOrWhiteSpace(explicitTemp))
            return Path.Combine(Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitTemp.Trim())), "sw-captures");

        string baseTemp = string.IsNullOrWhiteSpace(systemTempPath) ? Path.GetTempPath() : systemTempPath;
        return Path.Combine(baseTemp, "sw-captures");
    }

    static string ResolveDefaultCaptureDir()
    {
        string dir = ResolveDefaultCaptureDirPath();
        Directory.CreateDirectory(dir);
        return dir;
    }

    static IpcResponse ErrorResponse(int exitCode, string message, string? hint = null)
    {
        var payload = new JsonObject
        {
            ["ok"] = false,
            ["error"] = message,
            ["exitCode"] = exitCode
        };
        if (!string.IsNullOrEmpty(hint)) payload["hint"] = hint;
        return new IpcResponse
        {
            Ok = false,
            ExitCode = exitCode,
            Error = message,
            Payload = payload
        };
    }

    public void Dispose()
    {
        RequestShutdown();
        if (runtimeTask.IsValueCreated)
        {
            var task = runtimeTask.Value;
            if (!task.IsCompleted)
            {
                try { task.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }
            if (task.IsCompletedSuccessfully)
            {
                try { task.Result.Worker.Dispose(); } catch { }
            }
        }
        shutdownCts.Dispose();
    }
}
