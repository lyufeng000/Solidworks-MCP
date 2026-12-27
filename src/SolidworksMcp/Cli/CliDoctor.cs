using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SolidworksMcp.Cli;

internal static class CliDoctor
{
    static readonly string[] CoreInterops =
    [
        "SolidWorks.Interop.sldworks.dll",
        "SolidWorks.Interop.swconst.dll"
    ];

    static readonly string[] OptionalInterops =
    [
        "SolidWorks.Interop.cosworks.dll",
        "SolidWorks.Interop.swmotionstudy.dll",
        "SolidWorks.Interop.gtswutilities.dll",
        "SolidWorks.Interop.sldcostingapi.dll",
        "SolidWorks.Interop.sustainability.dll",
        "SolidWorks.Interop.dsgnchk.dll",
        "SolidWorks.Interop.swdimxpert.dll"
    ];

    public static async Task<int> HandleCommandAsync(string[] rest)
    {
        bool pretty = false;
        string? swInstallOverride = null;

        for (int i = 0; i < rest.Length; i++)
        {
            var tok = rest[i];
            if (tok is "--help" or "-h")
            {
                CliHelp.PrintDoctorHelp();
                return CliExitCodes.Ok;
            }
            if (tok == "--pretty") { pretty = true; continue; }
            if (tok == "--sw-install-dir")
            {
                if (i + 1 >= rest.Length) throw new CliArgumentException("--sw-install-dir 缺少目录路径。");
                swInstallOverride = rest[++i];
                continue;
            }
            if (tok.StartsWith("--sw-install-dir=", StringComparison.Ordinal))
            {
                swInstallOverride = tok["--sw-install-dir=".Length..];
                continue;
            }
            throw new CliArgumentException($"未知参数 \"{tok}\"。", "用法: sw doctor [--sw-install-dir <dir>] [--pretty]");
        }

        var errors = new List<string>();
        var warnings = new List<string>();
        var hints = new List<string>();

        var profile = SwCompatibility.Profile;
        var version = CliApp.ProductVersion;
        var appDir = Environment.GetEnvironmentVariable("SW_CLI_APP_DIR")
            ?? Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName
            ?? AppContext.BaseDirectory;

        // 1. Platform & .NET Runtime
        bool isWinX64 = OperatingSystem.IsWindows() && Environment.Is64BitProcess && RuntimeInformation.OSArchitecture == Architecture.X64;
        if (!isWinX64)
            errors.Add("需要 Windows x64 64 位运行时环境。");

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        bool privateRuntime = !string.IsNullOrWhiteSpace(dotnetRoot)
            && Path.GetFullPath(dotnetRoot).StartsWith(Path.GetFullPath(appDir), StringComparison.OrdinalIgnoreCase);

        // 2. SOLIDWORKS installation & COM registration (read-only, never launches SW)
        string resolvedSwDir = !string.IsNullOrWhiteSpace(swInstallOverride)
            ? Path.GetFullPath(swInstallOverride)
            : SwCompatibility.InstallDir;
        string swExePath = Path.Combine(resolvedSwDir, "SLDWORKS.exe");
        bool swExeExists = File.Exists(swExePath);
        string? swFileVersion = swExeExists ? FileVersionInfo.GetVersionInfo(swExePath).FileVersion : null;

        string? clsidTarget = SwCompatibility.RegisteredClass($"SldWorks.Application.{profile.Major}");
        string? clsidDefault = SwCompatibility.RegisteredClass("SldWorks.Application");
        string? clsid2025 = SwCompatibility.RegisteredClass("SldWorks.Application.33");
        string? clsid2026 = SwCompatibility.RegisteredClass("SldWorks.Application.34");

        if (!swExeExists)
        {
            errors.Add($"未找到 SOLIDWORKS 主程序：{swExePath}");
            hints.Add("若 SOLIDWORKS 安装在自定义路径，请设置环境变量 SW_INSTALL_DIR 或通过 --sw-install-dir 指定。");
        }
        if (clsidTarget == null)
        {
            if (profile.Year == 2025 && clsid2026 != null)
            {
                errors.Add("本机未注册 SW 2025 (SldWorks.Application.33)，但检测到 SW 2026 (SldWorks.Application.34)。");
                hints.Add("请改用 sw2026 发行包，或在 SW 2026 环境下重新构建。");
            }
            else if (profile.Year == 2026 && clsid2025 != null)
            {
                errors.Add("本机未注册 SW 2026 (SldWorks.Application.34)，但检测到 SW 2025 (SldWorks.Application.33)。");
                hints.Add("请改用 sw2025 发行包。");
            }
            else
            {
                warnings.Add($"未在 COM 注册表找到 SldWorks.Application.{profile.Major}（默认 SldWorks.Application={(clsidDefault != null ? "已注册" : "未注册")}）。");
            }
        }

        // 3. Interop DLLs inspection (metadata only, does not load SW)
        var interopJson = new JsonArray();
        int coreOk = 0;
        int optionalMissing = 0;
        foreach (var dll in CoreInterops.Concat(OptionalInterops))
        {
            bool isCore = CoreInterops.Contains(dll);
            string dllPath = Path.Combine(resolvedSwDir, "api", "redist", dll);
            bool exists = File.Exists(dllPath);
            string? asmVer = null;
            bool majorMatches = false;
            if (exists)
            {
                try
                {
                    var v = AssemblyName.GetAssemblyName(dllPath).Version;
                    asmVer = v?.ToString();
                    majorMatches = v != null && v.Major == profile.Major;
                }
                catch { }
            }

            if (isCore)
            {
                if (!exists)
                    errors.Add($"缺少核心接口库：{dllPath}");
                else if (!majorMatches)
                    errors.Add($"核心接口库版本不匹配：{dll} 实际 {asmVer ?? "未知"}，当前 CLI 目标为 SW {profile.Year} (主版本 {profile.Major})。");
                else
                    coreOk++;
            }
            else if (!exists || !majorMatches)
            {
                optionalMissing++;
            }

            interopJson.Add(new JsonObject
            {
                ["name"] = dll,
                ["required"] = isCore,
                ["exists"] = exists,
                ["version"] = asmVer,
                ["majorMatches"] = majorMatches
            });
        }

        if (optionalMissing > 0)
            warnings.Add($"有 {optionalMissing} 个可选分析插件接口库缺失或版本不一致（不影响基础建模，仅影响对应分析/仿真模块）。");

        // 4. Non-intrusive Daemon probe (never auto-starts)
        string pipeName = IpcProtocol.GetPipeName();
        var daemonResp = await IpcProtocol.TrySendOnceAsync(pipeName, new IpcRequest { Type = "status" }, 250);
        bool daemonRunning = daemonResp is { Ok: true };

        // 5. Skill status across Agent hosts
        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? bundledSkill = CliSkillManager.ResolveBundledSkillSource();
        var skillStatus = CliSkillManager.BuildStatusJson(userHome, bundledSkill);
        int installedHosts = skillStatus["installedHostCount"]?.GetValue<int>() ?? 0;
        int outOfSyncHosts = skillStatus["outOfSyncHostCount"]?.GetValue<int>() ?? 0;
        if (bundledSkill == null)
        {
            warnings.Add("未在当前安装目录发现内置 skills/solidworks 目录。");
        }
        else if (installedHosts == 0)
        {
            warnings.Add("尚未将 solidworks Skill 安装到任何 Agent 宿主目录。");
            hints.Add("需要全局 Skill 时运行 sw skill install --target auto。项目级 Skill 不在全局检查范围内。");
        }
        else if (outOfSyncHosts > 0)
        {
            warnings.Add($"检测到 {outOfSyncHosts} 个 Agent 宿主目录中的 solidworks Skill 与当前 CLI 版本不一致。");
            hints.Add("用 sw skill status 查看 ownership。仅 managed 可自动同步，外部 Skill 请通过原安装工具更新。");
        }
        if (skillStatus["codexDuplicate"]?.GetValue<bool>() == true)
        {
            warnings.Add("Codex 同时发现 .agents 和 .codex 下的 solidworks。核对来源后保留一份，避免重复加载。");
        }
        if (skillStatus["antigravityDuplicate"]?.GetValue<bool>() == true)
        {
            warnings.Add("Antigravity 同时发现多个独立的 solidworks Skill 副本（如 .gemini/config/skills、.agents 或插件目录），高优先级副本会遮蔽更新，核对来源后保留一份。");
        }

        // 6. Add-in registration summary (read-only)
        bool flowRegistered = SwCompatibility.RegisteredClass("NIKCommonApi2.BaseApiObject") != null;
        bool plasticsRegistered = SwCompatibility.RegisteredClass(profile.PlasticsProgId) != null;

        bool passed = errors.Count == 0;
        var data = new JsonObject
        {
            ["passed"] = passed,
            ["startsSolidworks"] = false,
            ["cli"] = new JsonObject
            {
                ["name"] = "sw",
                ["version"] = version,
                ["targetYear"] = profile.Year,
                ["targetMajor"] = profile.Major,
                ["supportLevel"] = profile.Support,
                ["toolCount"] = ToolRegistry.AllTools.Count,
                ["groupCount"] = ToolRegistry.Groups.Length,
                ["appDir"] = appDir,
                ["baseDir"] = AppContext.BaseDirectory,
                ["processPath"] = Environment.ProcessPath,
                ["dotnetVersion"] = Environment.Version.ToString(),
                ["dotnetRoot"] = dotnetRoot,
                ["privateRuntime"] = privateRuntime,
                ["defaultCaptureDir"] = SwDaemonServer.ResolveDefaultCaptureDirPath()
            },
            ["solidworks"] = new JsonObject
            {
                ["installDir"] = resolvedSwDir,
                ["exeExists"] = swExeExists,
                ["fileVersion"] = swFileVersion,
                ["targetProgIdRegistered"] = clsidTarget != null,
                ["defaultProgIdRegistered"] = clsidDefault != null,
                ["detectedYears"] = new JsonArray(
                    (clsid2025 != null ? [2025] : Array.Empty<int>())
                    .Concat(clsid2026 != null ? [2026] : Array.Empty<int>())
                    .Select(y => (JsonNode)JsonValue.Create(y)!)
                    .ToArray()),
                ["coreInteropsPassed"] = coreOk == CoreInterops.Length,
                ["interops"] = interopJson,
                ["addIns"] = new JsonObject
                {
                    ["flowNativeApiRegistered"] = flowRegistered,
                    ["plasticsRegistered"] = plasticsRegistered
                }
            },
            ["daemon"] = new JsonObject
            {
                ["running"] = daemonRunning,
                ["pipe"] = pipeName
            },
            ["skill"] = skillStatus,
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
            ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
            ["hints"] = new JsonArray(hints.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray())
        };

        CliJson.WriteStdout(new JsonObject
        {
            ["ok"] = passed,
            ["data"] = data
        }, pretty);

        return passed ? CliExitCodes.Ok : CliExitCodes.ExecutionError;
    }
}
