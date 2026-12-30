using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SolidworksMcp.Cli;

internal static class CliHelp
{
    public static void PrintTopLevel()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw — SOLIDWORKS 极速 CLI + 热驻留守护进程 + 批处理引擎");
        sb.AppendLine();
        sb.AppendLine("用法: sw <group> <action> [flags | --json '{...}' | --json-file <path> | --stdin]");
        sb.AppendLine();
        sb.AppendLine("命令分组 (10):");
        foreach (var g in ToolRegistry.Groups)
        {
            sb.AppendLine($"  {g.Name,-10} {g.Description}");
        }
        sb.AppendLine();
        sb.AppendLine("发现、运维与兼容:");
        sb.AppendLine("  schema     输出指定命令的完整参数 Schema JSON（sw schema <group> <action>）");
        sb.AppendLine($"  search     本地关键词检索全部 {ToolRegistry.AllTools.Count} 项建模/分析/仿真能力（sw search <keyword>）");
        sb.AppendLine("  update     检查版本、安全升级或回滚（sw update --help，需 PowerShell 7）");
        sb.AppendLine("  doctor     只读检查本机 SOLIDWORKS、Interop、运行时与 Skill 同步状态（不启动 SW）");
        sb.AppendLine("  skill      管理多宿主 Agent 全局 Skill（sw skill status|install|sync|dedupe|uninstall）");
        sb.AppendLine("  call       按旧 sw_* 工具名直通调用（sw call <sw_name> [flags | --json ...]）");
        sb.AppendLine();
        sb.AppendLine("全局选项: --json <str> | --json-file <path> | --stdin | --pretty | --help (-h) | --version (-v)");
        sb.AppendLine("退出码:   0 成功 | 1 执行错误 | 2 参数错误 | 3 守护进程/连接错误");
        sb.AppendLine("示例:     sw doctor  |  sw skill status  |  sw doc --help  |  sw search fillet");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintGroupHelp(string group)
    {
        var info = ToolRegistry.GetGroup(group);
        if (info == null)
        {
            CliJson.WriteErrorJson($"未知命令组 \"{group}\"。", CliExitCodes.ArgumentError, "unknown_group", "运行 sw --help 查看全部 10 个命令组。");
            return;
        }

        if (group.Equals("daemon", StringComparison.OrdinalIgnoreCase))
        {
            PrintDaemonHelp();
            return;
        }
        if (group.Equals("batch", StringComparison.OrdinalIgnoreCase))
        {
            PrintBatchHelp();
            return;
        }

        var tools = ToolRegistry.GetToolsInGroup(group);
        var sb = new StringBuilder();
        sb.AppendLine($"sw {info.Name} — {info.Title}（共 {tools.Length} 项命令）");
        sb.AppendLine(info.Description);
        sb.AppendLine();
        sb.AppendLine("子命令:");
        foreach (var t in tools)
        {
            string tag = t.ReadOnly ? "[RO]" : "[RW]";
            sb.AppendLine($"  {t.Action,-18} {tag} {t.ShortSummary}  ({t.LegacyName})");
        }
        sb.AppendLine();
        if (group.Equals("select", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("快捷写法: sw select --document <doc> --read-only true  等同于 sw select select ...");
        sb.AppendLine($"详细参数: sw {info.Name} <action> --help  或  sw schema {info.Name} <action>");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintUpdateHelp()
    {
        Console.WriteLine("""
            sw update — 独立更新 CLI、MCP 和受管 Skill（Windows x64，PowerShell 7）
              sw update status | history | rollback | cleanup
              sw update check [--if-due] | plan | apply | repair
              sw update policy [--policy manual|notify|auto] [--channel stable|beta|nightly]
              sw update agent  按本机策略检查，默认只提示。仅 auto 授权空闲时安装
            选项
              --version vX.Y.Z           指定版本。回退请用 rollback
              --mode auto|lite|standalone   优先复用本机 .NET 10 Desktop x64
              --from-zip <path> [--expected-sha256 <hex>]   离线包须有可信摘要
              --bin-dir <dir> [--skill-target <dir> | --skip-skill]
              --migrate  明确允许迁移已识别的旧版入口，原目录保留
            输出为 JSON。切换后请重新连接使用 sw.exe mcp 的客户端。
            """);
    }

    public static void PrintDoctorHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw doctor — 只读环境自检（绝不启动 Daemon 或 SOLIDWORKS）");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw doctor [--sw-install-dir <dir>] [--pretty]");
        sb.AppendLine();
        sb.AppendLine("检查项:");
        sb.AppendLine("  - CLI 目标 SW 年份、运行时路径（私有运行时/系统 .NET 10）与默认截图目录");
        sb.AppendLine("  - 本机 SOLIDWORKS 安装目录、COM 注册及 9 个 SolidWorks.Interop.* 版本匹配情况");
        sb.AppendLine("  - 命名管道 Daemon 状态（只读探测，不自动拉起）");
        sb.AppendLine("  - 内置 Skill 源与各 Agent 宿主全局 Skill 目录的同步一致性");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintSkillHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw skill — 管理多宿主 Agent 的 solidworks 全局 Skill");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw skill status    [--source <dir>] [--pretty]");
        sb.AppendLine("  sw skill install   [--target <spec>] [--source <dir>] [--adopt] [--pretty]");
        sb.AppendLine("  sw skill sync      [--target <spec>] [--source <dir>] [--adopt] [--pretty]");
        sb.AppendLine("  sw skill dedupe    [--pretty]  仅移除与 .agents/插件相同且受管的冗余 .codex 或 Antigravity 松散副本");
        sb.AppendLine("  sw skill uninstall [--target <spec>] [--pretty]");
        sb.AppendLine();
        sb.AppendLine("目标宿主 (--target，支持逗号分隔):");
        sb.AppendLine("  auto         优先 .agents，复用已有的单份 .codex，另检测其他宿主（默认）");
        sb.AppendLine("  all          全部已知宿主（antigravity / claude / codex / agents / cursor）");
        sb.AppendLine("  antigravity  ~/.gemini/config/skills/solidworks");
        sb.AppendLine("  claude       ~/.claude/skills/solidworks");
        sb.AppendLine("  codex        ~/.codex/skills/solidworks");
        sb.AppendLine("  agents       ~/.agents/skills/solidworks");
        sb.AppendLine("  cursor       ~/.cursor/skills/solidworks");
        sb.AppendLine("  <path>       自定义目标目录路径");
        sb.AppendLine("仅自动更新或卸载未修改的 managed 副本。外部目录、链接、本地修改或更高版本会保留。");
        sb.AppendLine("--adopt 仅接管与源完全一致的旧副本，须指定目标。例: sw skill sync --target agents --adopt");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintDaemonHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw daemon — 命名管道热守护进程管理");
        sb.AppendLine($"当前用户管道: \\\\.\\pipe\\{IpcProtocol.GetPipeName()}");
        sb.AppendLine();
        sb.AppendLine("子命令:");
        sb.AppendLine("  status                          查询守护进程运行状态、PID、空闲时长与 SW 会话（不自动启动）");
        sb.AppendLine("  orphans [--pretty]              只读核对进程归属和退出状态，不启动守护进程、不连接或结束 SW");
        sb.AppendLine("  start   [--idle-minutes <N>]    启动后台常驻守护进程（默认空闲 30 分钟自动优雅退出）");
        sb.AppendLine("  stop                            优雅停止守护进程（不强杀已打开的 SOLIDWORKS 进程）");
        sb.AppendLine("  restart [--idle-minutes <N>]    重启守护进程");
        sb.AppendLine("  serve   [--idle-minutes <N>]    前台运行守护进程（供自动拉起或调试使用）");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintSchemaHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw schema — 输出指定命令的完整参数 Schema JSON");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw schema <group> <action> [--pretty]");
        sb.AppendLine("  sw schema <legacy_sw_name> [--pretty]");
        sb.AppendLine();
        sb.AppendLine("示例:");
        sb.AppendLine("  sw schema feature extrude");
        sb.AppendLine("  sw schema sw_extrude --pretty");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintSearchHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw search — 本地关键词检索全部建模、分析与仿真命令");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw search <keyword...> [--pretty]");
        sb.AppendLine();
        sb.AppendLine("示例:");
        sb.AppendLine("  sw search fillet");
        sb.AppendLine("  sw search simulation --pretty");
        sb.AppendLine("  sw search 倒扣");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintCallHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw call — 按兼容旧 sw_* 工具名直通调用命令");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw call <legacy_sw_name> [flags | --json '{...}' | --json-file <path> | --stdin]");
        sb.AppendLine();
        sb.AppendLine("示例:");
        sb.AppendLine("  sw call sw_document_new --kind part");
        sb.AppendLine("  sw call sw_extrude --json '{\"document\":\"sw:1\",\"sketch\":\"sw:2\",\"depthMm\":10}'");
        Console.Out.Write(sb.ToString());
    }

    public static int HandleHelpCommand(string[] rest)
    {
        if (rest.Length == 0)
        {
            PrintTopLevel();
            return CliExitCodes.Ok;
        }
        if (rest.Length == 1)
        {
            switch (rest[0].Trim().ToLowerInvariant())
            {
                case "update":
                    PrintUpdateHelp();
                    return CliExitCodes.Ok;
                case "doctor":
                    PrintDoctorHelp();
                    return CliExitCodes.Ok;
                case "skill":
                    PrintSkillHelp();
                    return CliExitCodes.Ok;
                case "mcp":
                    PrintMcpHelp();
                    return CliExitCodes.Ok;
                case "daemon":
                    PrintDaemonHelp();
                    return CliExitCodes.Ok;
                case "batch":
                    PrintBatchHelp();
                    return CliExitCodes.Ok;
                case "schema":
                    PrintSchemaHelp();
                    return CliExitCodes.Ok;
                case "search":
                    PrintSearchHelp();
                    return CliExitCodes.Ok;
                case "call":
                    PrintCallHelp();
                    return CliExitCodes.Ok;
            }
            if (ToolRegistry.GetGroup(rest[0]) != null)
            {
                PrintGroupHelp(rest[0]);
                return CliExitCodes.Ok;
            }
            var legacy = ToolRegistry.ResolveLegacy(rest[0]);
            if (legacy != null)
            {
                PrintActionHelp(legacy);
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
        PrintActionHelp(tool);
        return CliExitCodes.Ok;
    }

    public static void PrintMcpHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw mcp — 以标准 stdio JSON-RPC 模式启动 MCP 兼容服务器");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw mcp [--help | -h]");
        sb.AppendLine();
        sb.AppendLine("说明:");
        sb.AppendLine("  - 直接在 stdin/stdout 上运行 Model Context Protocol (MCP) 服务端，供兼容 MCP 客户端挂载。");
        sb.AppendLine("  - 在本地 Agent/CLI 场景下，建议优先使用 sw <group> <action> 与热守护进程（sw daemon）。");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintBatchHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("sw batch — 声明式批处理引擎（单次管道往返连续执行多步操作）");
        sb.AppendLine();
        sb.AppendLine("用法:");
        sb.AppendLine("  sw batch --file <steps.json> [--pretty]");
        sb.AppendLine("  sw batch --stdin [--pretty]");
        sb.AppendLine("  sw batch --json '<json>' [--pretty]");
        sb.AppendLine();
        sb.AppendLine("输入格式（支持纯数组 [...] 或对象）:");
        sb.AppendLine("""
  {
    "stopOnError": true,
    "atomicUndo": false,
    "steps": [
      { "id": "doc",  "cmd": "doc new",             "args": { "kind": "part" } },
      { "id": "sk",   "cmd": "sketch begin",        "args": { "document": "$doc.document", "planeIndex": 1 } },
      { "id": "rect", "cmd": "sketch entities",     "args": { "document": "$doc.document", "entities": [{"kind":"rectangle","start":[-20,-15],"end":[20,15]}] } },
      { "id": "def",  "cmd": "sketch fully-define", "require": {"constrainedStatus":3}, "args": { "document": "$doc.document" } },
      { "id": "end",  "cmd": "sketch end",          "args": { "document": "$doc.document" } },
      { "id": "boss", "cmd": "feature extrude",     "args": { "document": "$doc.document", "sketch": "$prev.feature.ref", "depthMm": 10 } }
    ]
  }
""");
        sb.AppendLine("可选顶层 atomicUndo=true 在首个建模步骤自动开启 StartRecordingUndoObject，并在结束或异常时安全封口为单一撤销项（不自动回滚）。");
        sb.AppendLine("每步可选 require，按 data 的字段路径精确匹配，数值可用 {value,absTol}。");
        sb.AppendLine("带 require 的步骤失败始终停止。RequirementFailed 保留已执行步骤的 data，不回滚。");
        sb.AppendLine("插值语法:");
        sb.AppendLine("  \"$s1.document\"             整值引用前面步骤的 data 字段（保留原始数字/布尔/对象/数组类型）");
        sb.AppendLine("  id 不区分大小写，必须唯一。prev 和数字索引为保留名称。");
        sb.AppendLine("  预检失败不会执行步骤。运行时失败请检查 results，已执行的步骤不会自动回滚。");
        sb.AppendLine("  \"$prev.feature.ref\"        引用上一步返回结果；支持数组下标如 \"$rect.entities[0].objects[0].ref\"");
        sb.AppendLine("  \"D:\\out\\${doc.title}.sldprt\" 字符串模板内嵌插值");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintActionHelp(ToolDescriptor tool)
    {
        var schema = ToolRegistry.BuildSchemaJson(tool);
        var sb = new StringBuilder();
        string mode = tool.ReadOnly ? "只读" : "读写";
        sb.AppendLine($"sw {tool.FullCommand}  (兼容别名: {tool.LegacyName})  [{mode}]");
        sb.AppendLine();
        sb.AppendLine(tool.Description);
        sb.AppendLine();
        if (tool.Parameters.Length == 0)
        {
            sb.AppendLine("参数: 无");
        }
        else
        {
            sb.AppendLine("参数:");
            foreach (var p in tool.Parameters)
            {
                string req = p.Required ? "必填" : $"默认={FormatDefault(p.DefaultValue)}";
                string aliasInfo = p.Aliases.Length > 0 ? $" (别名: {string.Join(", ", p.Aliases)})" : "";
                sb.AppendLine($"  {p.Flag,-28} {p.TypeDisplay,-12} [{req}]  JSON键: {p.Name}{aliasInfo}");
                if (!string.IsNullOrWhiteSpace(p.Description))
                    sb.AppendLine($"      {p.Description}");
            }
        }
        sb.AppendLine();
        sb.AppendLine($"CLI 示例:  {schema["cliExample"]?.GetValue<string>()}");
        sb.AppendLine($"JSON 示例: sw {tool.FullCommand} --json '{schema["jsonExample"]?.ToJsonString(CliJson.Compact)}'");
        sb.AppendLine($"完整 Schema: sw schema {tool.FullCommand}");
        Console.Out.Write(sb.ToString());
    }

    public static void PrintSearchJson(string keyword, bool pretty)
    {
        var matches = ToolRegistry.Search(keyword);
        var arr = new JsonArray();
        foreach (var t in matches)
        {
            arr.Add(new JsonObject
            {
                ["cmd"] = t.FullCommand,
                ["group"] = t.Group,
                ["action"] = t.Action,
                ["legacy"] = t.LegacyName,
                ["summary"] = t.ShortSummary,
                ["readOnly"] = t.ReadOnly,
                ["destructive"] = t.Destructive
            });
        }
        var root = new JsonObject
        {
            ["ok"] = true,
            ["query"] = keyword,
            ["count"] = matches.Count,
            ["matches"] = arr
        };
        CliJson.WriteStdout(root, pretty);
    }

    static string FormatDefault(object? val)
    {
        if (val == null) return "null";
        if (val is bool b) return b ? "true" : "false";
        if (val is string s) return $"\"{s}\"";
        if (val is JsonNode n) return n.ToJsonString(CliJson.Compact);
        return Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }
}
