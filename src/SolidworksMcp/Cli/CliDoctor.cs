using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
#if !OFFLINE_TESTS
using Microsoft.Win32;
#endif

namespace SolidworksMcp.Cli;

internal static class CliDoctor
{
    internal static readonly string[] CoreInterops =
    [
        "SolidWorks.Interop.sldworks.dll",
        "SolidWorks.Interop.swconst.dll",
        "SolidWorks.Interop.cosworks.dll",
        "SolidWorks.Interop.swmotionstudy.dll",
        "SolidWorks.Interop.gtswutilities.dll",
        "SolidWorks.Interop.sldcostingapi.dll",
        "SolidWorks.Interop.sustainability.dll",
        "SolidWorks.Interop.dsgnchk.dll",
        "SolidWorks.Interop.swdimxpert.dll"
    ];

    internal static readonly string[] OptionalInterops =
    [
        "SolidWorks.Interop.fworks.dll",
        "SolidWorks.Interop.sldtoolboxconfigureaddin.dll",
        "SolidWorks.Interop.sw3dprinter.dll",
        "SolidWorks.Interop.swbrowser.dll",
        "SolidWorks.Interop.swcommands.dll",
        "SolidWorks.Interop.swdocumentmgr.dll",
        "SolidWorks.Interop.swpublished.dll",
        "SolidWorks.Interop.SWRoutingLib.dll",
        "SolidWorks.Interop.swinspectionAddIn.dll"
    ];

    internal static readonly string[] BridgeDlls =
    [
        "SolidworksMcp.InspectionBridge.dll",
        "SolidworksMcp.NativeBridge.dll",
        "SolidworksMcp.BridgeAddin.dll"
    ];

    internal sealed record InteropProbe(string Name, bool Required, string Path, bool Exists, string? Version, bool MajorMatches);
    internal sealed record BridgeProbe(string Name, string Path, bool Exists);

    internal sealed record DoctorProbeInput(
        bool IsWinX64,
        int TargetYear,
        int TargetMajor,
        string ResolvedSwDir,
        string SwExePath,
        bool SwExeExists,
        string? SwFileVersion,
        int? SwFileMajor,
        string? ClsidTarget,
        string? ClsidDefault,
        string? Clsid2025,
        string? Clsid2026,
        string? ComLocalServerRaw,
        string? ComLocalServerPath,
        bool ComLocalServerExists,
        bool ComLocalServerMatchesInstallDir,
        string? ComInprocServerPath,
        bool ComInprocServerMismatch,
        InteropProbe[] Interops,
        BridgeProbe[] Bridges);

    internal sealed record DoctorEvaluation(
        bool Passed,
        bool CoreInteropsPassed,
        bool BridgesPassed,
        bool FileMajorMatches,
        int OptionalMissingCount,
        int OptionalMismatchCount,
        List<string> Errors,
        List<string> Warnings,
        List<string> Hints);

    internal static DoctorEvaluation Evaluate(DoctorProbeInput input)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var hints = new List<string>();

        if (!input.IsWinX64)
            errors.Add("需要 Windows x64 64 位运行时环境。");

        bool fileMajorMatches = input.SwExeExists && input.SwFileMajor == input.TargetMajor;
        if (!input.SwExeExists)
        {
            errors.Add($"未找到 SOLIDWORKS 主程序：{input.SwExePath}");
            hints.Add("若 SOLIDWORKS 安装在自定义路径，请设置环境变量 SW_INSTALL_DIR 或通过 --sw-install-dir 指定。");
        }
        else if (!fileMajorMatches)
        {
            errors.Add($"SLDWORKS.exe 文件版本不匹配：实际 {input.SwFileVersion ?? "未知"}（主版本 {input.SwFileMajor?.ToString() ?? "未知"}），当前 CLI 目标为 SW {input.TargetYear}（主版本 {input.TargetMajor}）。");
            hints.Add($"请确认 SW_INSTALL_DIR 或 --sw-install-dir 指向 SOLIDWORKS {input.TargetYear} 安装目录。");
        }

        if (input.ClsidTarget == null)
        {
            if (input.TargetYear == 2025 && input.Clsid2026 != null)
            {
                errors.Add("本机未注册 SW 2025 (SldWorks.Application.33)，但检测到 SW 2026 (SldWorks.Application.34)。");
                hints.Add("请改用 sw2026 发行包，或在 SW 2026 环境下重新构建。");
            }
            else if (input.TargetYear == 2026 && input.Clsid2025 != null)
            {
                errors.Add("本机未注册 SW 2026 (SldWorks.Application.34)，但检测到 SW 2025 (SldWorks.Application.33)。");
                hints.Add("当前主干仅支持 SOLIDWORKS 2026；SOLIDWORKS 2025 请改用历史归档版本 v1.1.1。");
            }
            else
            {
                errors.Add($"未在 COM 注册表找到有效的 SldWorks.Application.{input.TargetMajor}（默认 SldWorks.Application={(input.ClsidDefault != null ? "已注册" : "未注册")}）。");
                hints.Add($"请确认本机已正确安装并注册 SOLIDWORKS {input.TargetYear} COM 组件。");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(input.ComLocalServerPath))
            {
                errors.Add($"COM 注册项 CLSID\\{input.ClsidTarget}\\LocalServer32 缺失或路径无法解析（原始值: {input.ComLocalServerRaw ?? "<null>"}）。");
            }
            else if (!input.ComLocalServerExists)
            {
                errors.Add($"COM 注册项 LocalServer32 指向不存在的程序：{input.ComLocalServerPath}");
                hints.Add("可能存在旧版/卸载残留注册表键，请修复 SOLIDWORKS 安装或重新注册 COM。");
            }
            else if (!input.ComLocalServerMatchesInstallDir)
            {
                errors.Add($"COM 注册项 LocalServer32 ({input.ComLocalServerPath}) 未指向当前 SW 安装目录 ({input.ResolvedSwDir})。");
                hints.Add("SW_INSTALL_DIR 与 COM 注册指向不一致（可能存在 2025/2026 残留键或自定义目录不匹配），请校准安装目录或修复注册表。");
            }

            if (input.ComInprocServerMismatch && !string.IsNullOrWhiteSpace(input.ComInprocServerPath))
            {
                errors.Add($"COM 注册项 InprocServer32 ({input.ComInprocServerPath}) 未指向当前 SW 安装目录 ({input.ResolvedSwDir})。");
            }
        }

        int coreCount = 0;
        int coreOk = 0;
        int optionalMissing = 0;
        int optionalMismatch = 0;

        foreach (var item in input.Interops)
        {
            if (item.Required)
            {
                coreCount++;
                if (!item.Exists)
                    errors.Add($"缺少核心接口库：{item.Path}");
                else if (!item.MajorMatches)
                    errors.Add($"核心接口库版本不匹配：{item.Name} 实际 {item.Version ?? "未知"}，当前 CLI 目标为 SW {input.TargetYear} (主版本 {input.TargetMajor})。");
                else
                    coreOk++;
            }
            else
            {
                if (!item.Exists)
                {
                    optionalMissing++;
                }
                else if (!item.MajorMatches)
                {
                    optionalMismatch++;
                    errors.Add($"检测到跨版本混装的可选接口库：{item.Name} 实际 {item.Version ?? "未知"}，当前 CLI 目标为 SW {input.TargetYear} (主版本 {input.TargetMajor})。");
                }
            }
        }

        if (optionalMissing > 0)
            warnings.Add($"有 {optionalMissing} 个可选插件接口库缺失（不影响核心建模与基础功能，仅影响对应可选模块）。");

        int bridgesOk = 0;
        foreach (var bridge in input.Bridges)
        {
            if (bridge.Exists) bridgesOk++;
            else errors.Add($"缺少进程内桥接组件：{bridge.Path}");
        }

        bool corePassed = coreCount > 0 && coreOk == coreCount;
        bool bridgesPassed = input.Bridges.Length > 0 && bridgesOk == input.Bridges.Length;
        bool passed = errors.Count == 0;
        return new DoctorEvaluation(passed, corePassed, bridgesPassed, fileMajorMatches,
            optionalMissing, optionalMismatch, errors, warnings, hints);
    }

    internal static string? ExtractExecutablePathFromRegistryValue(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return null;
        string expanded = Environment.ExpandEnvironmentVariables(rawValue).Trim();
        if (expanded.Length == 0) return null;

        string candidate;
        if (expanded.StartsWith('"'))
        {
            int close = expanded.IndexOf('"', 1);
            candidate = close > 1 ? expanded[1..close] : expanded.Trim('"');
        }
        else
        {
            int exeIdx = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            int dllIdx = expanded.IndexOf(".dll", StringComparison.OrdinalIgnoreCase);
            int endIdx = exeIdx >= 0 ? exeIdx + 4 : (dllIdx >= 0 ? dllIdx + 4 : -1);
            candidate = endIdx > 0 ? expanded[..endIdx] : expanded.Split(' ', '\t')[0];
        }

        candidate = candidate.Trim();
        if (candidate.Length == 0) return null;
        try { return NativeApiCatalog.ExpandLongPath(Path.GetFullPath(candidate)); }
        catch { return candidate; }
    }

    internal static bool PathLocatedUnderDir(string? filePath, string dirPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(dirPath)) return false;
        try
        {
            string normFileDir = NativeApiCatalog.ExpandLongPath(Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? "");
            string normDir = NativeApiCatalog.ExpandLongPath(Path.GetFullPath(dirPath));
            if (string.Equals(normFileDir, normDir, StringComparison.OrdinalIgnoreCase)) return true;
            string prefix = normDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return normFileDir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

#if !OFFLINE_TESTS
    static (string? Raw, string? NormalizedPath) ReadComServerSubKey(string clsid, string subKeyName)
    {
        try
        {
            using var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
            using var key = classes.OpenSubKey($@"CLSID\{clsid}\{subKeyName}");
            if (key?.GetValue("") is not string raw || string.IsNullOrWhiteSpace(raw))
                return (null, null);
            return (raw, ExtractExecutablePathFromRegistryValue(raw));
        }
        catch { return (null, null); }
    }

    static string ResolveOptionalInteropPath(string resolvedSwDir, string dll)
    {
        if (dll.Equals("SolidWorks.Interop.swinspectionAddIn.dll", StringComparison.OrdinalIgnoreCase))
        {
            string inspPath = Path.GetFullPath(Path.Combine(resolvedSwDir, "..", "SOLIDWORKS Inspection", "SWAddin", dll));
            if (File.Exists(inspPath)) return inspPath;
        }
        string redistPath = Path.Combine(resolvedSwDir, "api", "redist", dll);
        if (File.Exists(redistPath)) return redistPath;
        if (dll.Equals("SolidWorks.Interop.swdocumentmgr.dll", StringComparison.OrdinalIgnoreCase))
        {
            string shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "SOLIDWORKS Shared", dll);
            if (File.Exists(shared)) return shared;
        }
        return dll.Equals("SolidWorks.Interop.swinspectionAddIn.dll", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(Path.Combine(resolvedSwDir, "..", "SOLIDWORKS Inspection", "SWAddin", dll))
            : redistPath;
    }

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

        var profile = SwCompatibility.Profile;
        var version = CliApp.ProductVersion;
        var appDir = Environment.GetEnvironmentVariable("SW_CLI_APP_DIR")
            ?? Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.FullName
            ?? AppContext.BaseDirectory;

        // 1. Platform & .NET Runtime
        bool isWinX64 = OperatingSystem.IsWindows() && Environment.Is64BitProcess && RuntimeInformation.OSArchitecture == Architecture.X64;

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        bool privateRuntime = !string.IsNullOrWhiteSpace(dotnetRoot)
            && Path.GetFullPath(dotnetRoot).StartsWith(Path.GetFullPath(appDir), StringComparison.OrdinalIgnoreCase);

        // 2. SOLIDWORKS installation & COM registration (read-only, never launches SW)
        string resolvedSwDir = NativeApiCatalog.ExpandLongPath(
            !string.IsNullOrWhiteSpace(swInstallOverride)
                ? Path.GetFullPath(swInstallOverride)
                : SwCompatibility.InstallDir);
        string swExePath = Path.Combine(resolvedSwDir, "SLDWORKS.exe");
        bool swExeExists = File.Exists(swExePath);
        string? swFileVersion = null;
        int? swFileMajor = null;
        if (swExeExists)
        {
            var fvi = FileVersionInfo.GetVersionInfo(swExePath);
            swFileVersion = fvi.FileVersion;
            if (fvi.FileMajorPart > 0)
                swFileMajor = fvi.FileMajorPart;
            else if (!string.IsNullOrWhiteSpace(fvi.FileVersion)
                     && int.TryParse(fvi.FileVersion.Split('.')[0], out int parsedMajor))
                swFileMajor = parsedMajor;
        }

        string? clsidTarget = SwCompatibility.RegisteredClass($"SldWorks.Application.{profile.Major}");
        string? clsidDefault = SwCompatibility.RegisteredClass("SldWorks.Application");
        string? clsid2025 = SwCompatibility.RegisteredClass("SldWorks.Application.33");
        string? clsid2026 = SwCompatibility.RegisteredClass("SldWorks.Application.34");

        string? localServerRaw = null, localServerPath = null, inprocServerPath = null;
        bool localServerExists = false, localServerMatchesDir = false, inprocMismatch = false;
        if (clsidTarget != null)
        {
            (localServerRaw, localServerPath) = ReadComServerSubKey(clsidTarget, "LocalServer32");
            localServerExists = !string.IsNullOrWhiteSpace(localServerPath) && File.Exists(localServerPath);
            localServerMatchesDir = localServerExists && PathLocatedUnderDir(localServerPath, resolvedSwDir);

            (_, inprocServerPath) = ReadComServerSubKey(clsidTarget, "InprocServer32");
            if (!string.IsNullOrWhiteSpace(inprocServerPath))
                inprocMismatch = !File.Exists(inprocServerPath) || !PathLocatedUnderDir(inprocServerPath, resolvedSwDir);
        }

        // 3. Interop DLLs inspection (9 core + 9 optional, metadata only, does not load SW)
        var interopProbes = new List<InteropProbe>(CoreInterops.Length + OptionalInterops.Length);
        var interopJson = new JsonArray();
        foreach (var (dll, isCore) in CoreInterops.Select(d => (d, true)).Concat(OptionalInterops.Select(d => (d, false))))
        {
            string dllPath = isCore
                ? Path.Combine(resolvedSwDir, "api", "redist", dll)
                : ResolveOptionalInteropPath(resolvedSwDir, dll);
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

            interopProbes.Add(new InteropProbe(dll, isCore, dllPath, exists, asmVer, majorMatches));
            interopJson.Add(new JsonObject
            {
                ["name"] = dll,
                ["required"] = isCore,
                ["exists"] = exists,
                ["version"] = asmVer,
                ["majorMatches"] = majorMatches
            });
        }

        // 4. Dual Bridge DLLs in server base directory
        var bridgeProbes = new List<BridgeProbe>(BridgeDlls.Length);
        var bridgesJson = new JsonArray();
        foreach (var bridgeName in BridgeDlls)
        {
            string bridgePath = Path.Combine(AppContext.BaseDirectory, bridgeName);
            bool exists = File.Exists(bridgePath);
            bridgeProbes.Add(new BridgeProbe(bridgeName, bridgePath, exists));
            bridgesJson.Add(new JsonObject
            {
                ["name"] = bridgeName,
                ["exists"] = exists,
                ["path"] = bridgePath
            });
        }

        var eval = Evaluate(new DoctorProbeInput(
            IsWinX64: isWinX64,
            TargetYear: profile.Year,
            TargetMajor: profile.Major,
            ResolvedSwDir: resolvedSwDir,
            SwExePath: swExePath,
            SwExeExists: swExeExists,
            SwFileVersion: swFileVersion,
            SwFileMajor: swFileMajor,
            ClsidTarget: clsidTarget,
            ClsidDefault: clsidDefault,
            Clsid2025: clsid2025,
            Clsid2026: clsid2026,
            ComLocalServerRaw: localServerRaw,
            ComLocalServerPath: localServerPath,
            ComLocalServerExists: localServerExists,
            ComLocalServerMatchesInstallDir: localServerMatchesDir,
            ComInprocServerPath: inprocServerPath,
            ComInprocServerMismatch: inprocMismatch,
            Interops: interopProbes.ToArray(),
            Bridges: bridgeProbes.ToArray()));

        var errors = eval.Errors;
        var warnings = eval.Warnings;
        var hints = eval.Hints;

        // 5. Non-intrusive Daemon probe (never auto-starts)
        string pipeName = IpcProtocol.GetPipeName();
        var daemonResp = await IpcProtocol.TrySendOnceAsync(pipeName, new IpcRequest { Type = "status" }, 250);
        bool daemonRunning = daemonResp is { Ok: true };

        // 6. Skill status across Agent hosts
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

        // 7. Add-in registration summary (read-only)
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
                ["fileMajor"] = swFileMajor,
                ["fileMajorMatches"] = eval.FileMajorMatches,
                ["targetProgIdRegistered"] = clsidTarget != null,
                ["defaultProgIdRegistered"] = clsidDefault != null,
                ["comLocalServerPath"] = localServerPath,
                ["comInprocServerPath"] = inprocServerPath,
                ["comServerMatchesInstallDir"] = localServerMatchesDir && !inprocMismatch,
                ["detectedYears"] = new JsonArray(
                    (clsid2025 != null ? [2025] : Array.Empty<int>())
                    .Concat(clsid2026 != null ? [2026] : Array.Empty<int>())
                    .Select(y => (JsonNode)JsonValue.Create(y)!)
                    .ToArray()),
                ["coreInteropsPassed"] = eval.CoreInteropsPassed,
                ["optionalInteropsMissing"] = eval.OptionalMissingCount,
                ["optionalInteropsMismatched"] = eval.OptionalMismatchCount,
                ["interops"] = interopJson,
                ["bridgesPassed"] = eval.BridgesPassed,
                ["bridges"] = bridgesJson,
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
#endif
}
