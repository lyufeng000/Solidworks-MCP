using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SolidworksMcp.Cli;

internal static class CliApp
{
    internal static string ProductVersion { get; } = typeof(CliApp).Assembly.GetName().Version!.ToString(3);

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                CliHelp.PrintTopLevel();
                return CliExitCodes.Ok;
            }

            if (args.Contains("--catalog-stats", StringComparer.Ordinal))
            {
                return SwMcpRunner.PrintCatalogStats();
            }

            string first = args[0];

            if (first is "--help" or "-h")
            {
                CliHelp.PrintTopLevel();
                return CliExitCodes.Ok;
            }

            if (first is "--version" or "-v")
            {
                var ver = ProductVersion;
                CliJson.WriteStdout(new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = "sw",
                    ["version"] = ver,
                    ["targetYear"] = SwCompatibility.Profile.Year,
                    ["support"] = SwCompatibility.Profile.Support,
                    ["groups"] = ToolRegistry.Groups.Length,
                    ["pipe"] = IpcProtocol.GetPipeName()
                });
                return CliExitCodes.Ok;
            }

            if (first.Equals("doctor", StringComparison.OrdinalIgnoreCase))
            {
                return await CliDoctor.HandleCommandAsync(args[1..]);
            }

            if (first.Equals("skill", StringComparison.OrdinalIgnoreCase))
            {
                return CliSkillManager.HandleCommand(args[1..]);
            }

            if (first.Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                return HandleHelpCommand(args[1..]);
            }

            if (first.Equals("mcp", StringComparison.OrdinalIgnoreCase))
            {
                return await SwMcpRunner.RunMcpServerAsync(args[1..]);
            }

            if (first.Equals("daemon", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleDaemonCommandAsync(args[1..]);
            }

            if (first.Equals("schema", StringComparison.OrdinalIgnoreCase))
            {
                return HandleSchemaCommand(args[1..]);
            }

            if (first.Equals("search", StringComparison.OrdinalIgnoreCase))
            {
                return HandleSearchCommand(args[1..]);
            }

            if (first.Equals("batch", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleBatchCommandAsync(args[1..]);
            }

            if (first.Equals("call", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleCallCommandAsync(args[1..]);
            }

            // Group command: sw <group> <action> [args...]
            var group = ToolRegistry.GetGroup(first);
            if (group == null)
            {
                string hint = first.StartsWith("sw_", StringComparison.OrdinalIgnoreCase)
                    ? $"检测到旧工具名，请改用: sw call {first} ... 或运行 sw search {first} 查看对应新命令。"
                    : "运行 sw --help 查看全部 10 个命令组。";
                CliJson.WriteErrorJson($"未知命令组 \"{first}\"。", CliExitCodes.ArgumentError, "unknown_group", hint);
                return CliExitCodes.ArgumentError;
            }

            if (args.Length == 1 || args[1] is "--help" or "-h")
            {
                CliHelp.PrintGroupHelp(group.Name);
                return CliExitCodes.Ok;
            }

            // Shorthand: `sw select --document sw:1 --read-only true` -> `sw select select ...`
            if (group.Name.Equals("select", StringComparison.OrdinalIgnoreCase) && args[1].StartsWith("--", StringComparison.Ordinal))
            {
                var selectTool = ToolRegistry.Resolve("select", "select")!;
                return await InvokeToolAsync(selectTool, args[1..]);
            }

            string action = args[1];
            var tool = ToolRegistry.Resolve(group.Name, action);
            if (tool == null)
            {
                CliJson.WriteErrorJson(
                    $"命令组 \"{group.Name}\" 下不存在子命令 \"{action}\"。",
                    CliExitCodes.ArgumentError,
                    "unknown_action",
                    $"运行 sw {group.Name} --help 查看该组所有子命令。");
                return CliExitCodes.ArgumentError;
            }

            return await InvokeToolAsync(tool, args[2..]);
        }
        catch (CliArgumentException ex)
        {
            CliJson.WriteErrorJson(ex.Message, CliExitCodes.ArgumentError, "argument_error", ex.Hint);
            return CliExitCodes.ArgumentError;
        }
        catch (TimeoutException ex)
        {
            CliJson.WriteErrorJson(ex.Message, CliExitCodes.DaemonError, "daemon_timeout", "请求结果未知，未自动重发。请先用 sw doc status 和 sw doc list 核对状态，勿盲目重试写入。");
            return CliExitCodes.DaemonError;
        }
        catch (IOException ex)
        {
            CliJson.WriteErrorJson($"守护进程管道通信失败: {ex.Message}", CliExitCodes.DaemonError, "daemon_io_error", "请求结果未知，未自动重发。请先用 sw doc status 和 sw doc list 核对状态，勿盲目重试写入。");
            return CliExitCodes.DaemonError;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            CliJson.WriteErrorJson(ex.Message, CliExitCodes.ExecutionError, ex.GetType().Name);
            return CliExitCodes.ExecutionError;
        }
    }

    static int HandleHelpCommand(string[] rest)
    {
        if (rest.Length == 0)
        {
            CliHelp.PrintTopLevel();
            return CliExitCodes.Ok;
        }
        if (rest.Length == 1)
        {
            if (rest[0].Equals("doctor", StringComparison.OrdinalIgnoreCase))
            {
                CliHelp.PrintDoctorHelp();
                return CliExitCodes.Ok;
            }
            if (rest[0].Equals("skill", StringComparison.OrdinalIgnoreCase))
            {
                CliHelp.PrintSkillHelp();
                return CliExitCodes.Ok;
            }
            if (rest[0].Equals("mcp", StringComparison.OrdinalIgnoreCase))
            {
                CliHelp.PrintMcpHelp();
                return CliExitCodes.Ok;
            }
            if (ToolRegistry.GetGroup(rest[0]) != null)
            {
                CliHelp.PrintGroupHelp(rest[0]);
                return CliExitCodes.Ok;
            }
            var legacy = ToolRegistry.ResolveLegacy(rest[0]);
            if (legacy != null)
            {
                CliHelp.PrintActionHelp(legacy);
                return CliExitCodes.Ok;
            }
            CliJson.WriteErrorJson($"未知命令或分组 \"{rest[0]}\"。", CliExitCodes.ArgumentError, "unknown_command", "运行 sw --help 查看帮助。");
            return CliExitCodes.ArgumentError;
        }
        var tool = ToolRegistry.Resolve(rest[0], rest[1]);
        if (tool == null)
        {
            CliJson.WriteErrorJson($"未找到命令 \"{rest[0]} {rest[1]}\"。", CliExitCodes.ArgumentError, "unknown_command", $"运行 sw {rest[0]} --help 查看可用子命令。");
            return CliExitCodes.ArgumentError;
        }
        CliHelp.PrintActionHelp(tool);
        return CliExitCodes.Ok;
    }

    static int HandleSchemaCommand(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
        {
            Console.Out.WriteLine("用法: sw schema <group> <action> [--pretty]");
            Console.Out.WriteLine("      sw schema <legacy_sw_name> [--pretty]");
            Console.Out.WriteLine("示例: sw schema feature extrude");
            return CliExitCodes.Ok;
        }

        bool pretty = false;
        var positional = new List<string>();
        foreach (var tok in rest)
        {
            if (tok == "--pretty") pretty = true;
            else if (tok.StartsWith("--", StringComparison.Ordinal))
                throw new CliArgumentException($"未知选项 \"{tok}\"。", "用法: sw schema <group> <action> [--pretty]");
            else positional.Add(tok);
        }

        ToolDescriptor? tool = positional.Count switch
        {
            1 => ToolRegistry.ResolveCommandString(positional[0]),
            2 => ToolRegistry.Resolve(positional[0], positional[1]),
            _ => throw new CliArgumentException("参数过多。", "用法: sw schema <group> <action> 或 sw schema <legacy_sw_name>")
        };

        if (tool == null)
        {
            CliJson.WriteErrorJson(
                $"未找到命令 \"{string.Join(' ', positional)}\"。",
                CliExitCodes.ArgumentError,
                "unknown_command",
                "运行 sw search <keyword> 查找命令。");
            return CliExitCodes.ArgumentError;
        }

        CliJson.WriteStdout(ToolRegistry.BuildSchemaJson(tool), pretty);
        return CliExitCodes.Ok;
    }

    static int HandleSearchCommand(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
        {
            Console.Out.WriteLine("用法: sw search <keyword...> [--pretty]");
            Console.Out.WriteLine("示例: sw search fillet  |  sw search simulation  |  sw search 倒扣");
            return CliExitCodes.Ok;
        }

        bool pretty = false;
        var terms = new List<string>();
        foreach (var tok in rest)
        {
            if (tok == "--pretty") pretty = true;
            else if (tok.StartsWith("--", StringComparison.Ordinal))
                throw new CliArgumentException($"未知选项 \"{tok}\"。", "用法: sw search <keyword...> [--pretty]");
            else terms.Add(tok);
        }

        CliHelp.PrintSearchJson(string.Join(' ', terms), pretty);
        return CliExitCodes.Ok;
    }

    static async Task<int> HandleDaemonCommandAsync(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
        {
            CliHelp.PrintDaemonHelp();
            return CliExitCodes.Ok;
        }

        string sub = rest[0].ToLowerInvariant();
        int idleMinutes = IpcProtocol.DefaultIdleMinutes;
        string? pipeOverride = null;
        bool pretty = false;

        for (int i = 1; i < rest.Length; i++)
        {
            var tok = rest[i];
            if (tok is "--help" or "-h")
            {
                CliHelp.PrintDaemonHelp();
                return CliExitCodes.Ok;
            }
            if (tok == "--pretty") { pretty = true; continue; }
            if (tok == "--idle-minutes")
            {
                if (i + 1 >= rest.Length || !int.TryParse(rest[++i], out idleMinutes) || idleMinutes < 0)
                    throw new CliArgumentException("--idle-minutes 需要非负整数（0 表示禁用自动空闲退出）。");
                continue;
            }
            if (tok.StartsWith("--idle-minutes=", StringComparison.Ordinal))
            {
                var v = tok["--idle-minutes=".Length..];
                if (!int.TryParse(v, out idleMinutes) || idleMinutes < 0)
                    throw new CliArgumentException("--idle-minutes 需要非负整数。");
                continue;
            }
            if (tok == "--pipe")
            {
                if (i + 1 >= rest.Length) throw new CliArgumentException("--pipe 缺少管道名称。");
                pipeOverride = rest[++i];
                continue;
            }
            if (tok.StartsWith("--pipe=", StringComparison.Ordinal))
            {
                pipeOverride = tok["--pipe=".Length..];
                continue;
            }
            throw new CliArgumentException($"未知参数 \"{tok}\"。", "运行 sw daemon --help 查看用法。");
        }

        string pipeName = IpcProtocol.GetPipeName(pipeOverride);

        switch (sub)
        {
            case "serve":
                return await SwDaemonServer.RunAsync(pipeName, idleMinutes);

            case "status":
            {
                var resp = await IpcProtocol.TrySendOnceAsync(pipeName, new IpcRequest { Type = "status" }, 300);
                if (resp?.Payload != null)
                {
                    CliJson.WriteStdout(resp.Payload, pretty);
                    return resp.ExitCode;
                }
                CliJson.WriteStdout(new JsonObject
                {
                    ["ok"] = true,
                    ["data"] = new JsonObject
                    {
                        ["running"] = false,
                        ["pipe"] = pipeName
                    }
                }, pretty);
                return CliExitCodes.Ok;
            }

            case "start":
            {
                var resp = await IpcProtocol.EnsureStartedAsync(pipeName, idleMinutes);
                CliJson.WriteStdout(resp.Payload ?? new JsonObject { ["ok"] = resp.Ok }, pretty);
                return resp.ExitCode;
            }

            case "stop":
            {
                var (stopOk, stopRes) = await StopDaemonAsync(pipeName);
                CliJson.WriteStdout(stopRes, pretty);
                return stopOk ? CliExitCodes.Ok : CliExitCodes.DaemonError;
            }

            case "restart":
            {
                var (stopOk, stopRes) = await StopDaemonAsync(pipeName);
                if (!stopOk)
                {
                    CliJson.WriteStdout(stopRes, pretty);
                    return CliExitCodes.DaemonError;
                }
                await Task.Delay(120);
                var resp = await IpcProtocol.EnsureStartedAsync(pipeName, idleMinutes);
                if (resp.Payload is JsonObject root && root["data"] is JsonObject data)
                    data["restarted"] = true;
                CliJson.WriteStdout(resp.Payload ?? new JsonObject { ["ok"] = resp.Ok }, pretty);
                return resp.ExitCode;
            }

            default:
                CliJson.WriteErrorJson($"未知 daemon 子命令 \"{sub}\"。", CliExitCodes.ArgumentError, "unknown_action", "可用子命令: status / start / stop / restart / serve");
                return CliExitCodes.ArgumentError;
        }
    }

    static async Task<(bool Ok, JsonObject Payload)> StopDaemonAsync(string pipeName)
    {
        var resp = await IpcProtocol.TrySendOnceAsync(pipeName, new IpcRequest { Type = "shutdown" }, 300);
        if (resp == null)
        {
            return (true, new JsonObject
            {
                ["ok"] = true,
                ["data"] = new JsonObject
                {
                    ["stopped"] = false,
                    ["wasRunning"] = false,
                    ["pipe"] = pipeName
                }
            });
        }

        int? pid = resp.Payload?["data"]?["pid"]?.GetValue<int>();
        bool exited = false;
        if (pid is > 0)
        {
            try
            {
                using var proc = Process.GetProcessById(pid.Value);
                exited = proc.WaitForExit(5000);
            }
            catch (ArgumentException) { exited = true; }
            catch (InvalidOperationException) { exited = true; }
        }
        else
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(100);
                if (await IpcProtocol.TrySendOnceAsync(pipeName, new IpcRequest { Type = "ping" }, 150) == null)
                {
                    exited = true;
                    break;
                }
            }
        }

        if (!exited)
        {
            return (false, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"守护进程（PID={pid?.ToString() ?? "未知"}，管道={pipeName}）在 5 秒内未退出，已中止后续启动以避免单实例锁冲突。",
                ["code"] = "daemon_stop_timeout",
                ["data"] = new JsonObject
                {
                    ["stopped"] = false,
                    ["timedOut"] = true,
                    ["wasRunning"] = true,
                    ["pid"] = pid,
                    ["pipe"] = pipeName
                }
            });
        }

        return (true, new JsonObject
        {
            ["ok"] = true,
            ["data"] = new JsonObject
            {
                ["stopped"] = true,
                ["wasRunning"] = true,
                ["pid"] = pid,
                ["pipe"] = pipeName
            }
        });
    }

    static async Task<int> HandleBatchCommandAsync(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
        {
            CliHelp.PrintBatchHelp();
            return CliExitCodes.Ok;
        }

        string? filePath = null;
        string? jsonInline = null;
        bool useStdin = false;
        bool pretty = false;

        for (int i = 0; i < rest.Length; i++)
        {
            var tok = rest[i];
            if (tok is "--help" or "-h")
            {
                CliHelp.PrintBatchHelp();
                return CliExitCodes.Ok;
            }
            if (tok == "--pretty") { pretty = true; continue; }
            if (tok == "--stdin") { useStdin = true; continue; }
            if (tok is "--file" or "-f")
            {
                if (i + 1 >= rest.Length) throw new CliArgumentException("缺少 --file 路径。");
                filePath = rest[++i];
                continue;
            }
            if (tok.StartsWith("--file=", StringComparison.Ordinal))
            {
                filePath = tok["--file=".Length..];
                continue;
            }
            if (tok == "--json")
            {
                if (i + 1 >= rest.Length) throw new CliArgumentException("缺少 --json 内容。");
                jsonInline = rest[++i];
                continue;
            }
            if (tok.StartsWith("--json=", StringComparison.Ordinal))
            {
                jsonInline = tok["--json=".Length..];
                continue;
            }
            throw new CliArgumentException($"未知参数 \"{tok}\"。", "用法: sw batch --file <path> | --stdin | --json '<json>'");
        }

        int sources = (filePath != null ? 1 : 0) + (jsonInline != null ? 1 : 0) + (useStdin ? 1 : 0);
        if (sources == 0)
            throw new CliArgumentException("请指定批处理输入源：--file <path>、--stdin 或 --json '<json>'。", "运行 sw batch --help 查看示例。");
        if (sources > 1)
            throw new CliArgumentException("--file、--stdin 与 --json 只能指定其一。");

        string rawJson;
        if (filePath != null)
        {
            var full = Path.GetFullPath(filePath);
            if (!File.Exists(full))
                throw new CliArgumentException($"找不到批处理文件: {full}");
            rawJson = await File.ReadAllTextAsync(full);
        }
        else if (useStdin)
        {
            rawJson = await Console.In.ReadToEndAsync();
        }
        else
        {
            rawJson = jsonInline!;
        }

        JsonNode? batchNode;
        try
        {
            batchNode = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            throw new CliArgumentException($"批处理 JSON 解析失败: {ex.Message}");
        }

        if (batchNode is not JsonArray && !(batchNode is JsonObject obj && obj["steps"] is JsonArray))
            throw new CliArgumentException("批处理输入必须是 JSON 数组 [...] 或包含 \"steps\" 数组的 JSON 对象。", "运行 sw batch --help 查看示例。");

        var pipeName = IpcProtocol.GetPipeName();
        var req = new IpcRequest
        {
            Type = "batch",
            Batch = batchNode,
            Cwd = Environment.CurrentDirectory
        };

        var resp = await IpcProtocol.SendWithAutoStartAsync(pipeName, req);
        CliJson.WriteStdout(resp.Payload ?? new JsonObject { ["ok"] = resp.Ok, ["error"] = resp.Error }, pretty);
        return resp.ExitCode;
    }

    static async Task<int> HandleCallCommandAsync(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
        {
            Console.Out.WriteLine("用法: sw call <legacy_sw_name> [flags | --json '{...}' | --json-file <path> | --stdin]");
            Console.Out.WriteLine("示例: sw call sw_document_new --kind part");
            return CliExitCodes.Ok;
        }

        string name = rest[0];
        var tool = ToolRegistry.ResolveCommandString(name);
        if (tool == null)
        {
            CliJson.WriteErrorJson($"未找到工具 \"{name}\"。", CliExitCodes.ArgumentError, "unknown_tool", "运行 sw search <keyword> 查看所有可用工具。");
            return CliExitCodes.ArgumentError;
        }

        return await InvokeToolAsync(tool, rest[1..]);
    }

    static async Task<int> InvokeToolAsync(ToolDescriptor tool, string[] rest)
    {
        if (CliArgParser.HasHelpFlag(tool, rest))
        {
            CliHelp.PrintActionHelp(tool);
            return CliExitCodes.Ok;
        }

        var parsed = CliArgParser.ParseForTool(tool, rest);
        var pipeName = IpcProtocol.GetPipeName();
        var req = new IpcRequest
        {
            Type = "invoke",
            Cmd = tool.FullCommand,
            Args = parsed.Args,
            Cwd = Environment.CurrentDirectory
        };

        var resp = await IpcProtocol.SendWithAutoStartAsync(pipeName, req);
        CliJson.WriteStdout(resp.Payload ?? new JsonObject { ["ok"] = resp.Ok, ["error"] = resp.Error }, parsed.Pretty);
        return resp.ExitCode;
    }
}
