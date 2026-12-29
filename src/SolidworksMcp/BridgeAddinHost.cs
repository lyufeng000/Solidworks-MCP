using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
#if !OFFLINE_TESTS
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
#endif

namespace SolidworksMcp;

internal sealed record BridgeShadowCopyResult(
    string SourcePath,
    string ShadowPath,
    string Sha256,
    string Sha8,
    bool Copied,
    string ShadowRoot);

internal sealed record BridgeShadowCleanupResult(
    int RemovedDirectories,
    int SkippedLockedDirectories,
    string[] RemovedPaths,
    string[] SkippedPaths);

internal sealed record BridgeProtocolInfo(
    int ProtocolMajor,
    int ProtocolMinor,
    string Version,
    int ProcessId,
    int TrackingCookie,
    string[] Capabilities, string? ModuleId = null, string? LoadedPath = null);

internal sealed record AutoDrawingSpecResult(
    string SpecJson,
    string ExpectedOutputPath,
    string? NormalizedStandard,
    string? TemplatePath);

internal static class BridgeAddinHost
{
    public const string BridgeDllName = "SolidworksMcp.BridgeAddin.dll";
    public const string BridgeAssemblyName = "SolidworksMcp.BridgeAddin";
    public const string BridgeClsid = "{9F4E2C81-6A73-4D15-B8E4-3C9A1F7D5E26}";
    public const string BridgeProgId = "SolidworksMcp.BridgeAddin.1";
    public const string BridgeClassName = "SolidworksMcp.Bridge.BridgeAddin";
    public const int ExpectedProtocolMajor = 1;
    public const string AutoDrawingsAddInClsid = "{25790E12-81A6-4505-A99A-FDA8B90F9BAB}";
    public const string AutoDrawingsBridgeClsid = "{E8A7B6C5-D4F3-4A2B-9C1D-0E8F7A6B5C4D}";

    static readonly HashSet<string> ValidDrawingStandards = new(StringComparer.OrdinalIgnoreCase)
    {
        "ANSI", "ISO", "DIN", "JIS", "BS", "BSI", "GOST", "GB"
    };

    static readonly HashSet<string> SupportedBridgeActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "brep_summary",
        "assembly_transforms",
        "undo_begin",
        "undo_finish",
        "undo_step",
        "undo_marker",
        "undo_events",
        "track_set",
        "track_get",
        "track_remove",
        "track_find"
    };

    static readonly HashSet<string> BridgeWriteActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "undo_begin",
        "undo_finish",
        "undo_step",
        "undo_marker"
    };

    internal static string GetDefaultShadowRoot() =>
        Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "SolidworksMcp",
            "bridge-shadow");

    internal static string ComputeFileSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    internal static string BuildShadowDllPath(string shadowRoot, string sha8)
    {
        if (string.IsNullOrWhiteSpace(shadowRoot))
            throw new ArgumentException("shadowRoot 不能为空。");
        string cleanHash = (sha8 ?? "").Trim().ToLowerInvariant();
        if (cleanHash.Length != 8 || !cleanHash.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            throw new ArgumentException("sha8 必须是 8 位十六进制摘要。");
        return Path.Combine(Path.GetFullPath(shadowRoot), cleanHash, $"SolidworksMcp.BridgeAddin.{cleanHash}.dll");
    }

    internal static BridgeShadowCopyResult EnsureShadowCopy(string sourceDllPath, string? shadowRoot = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDllPath) || !File.Exists(sourceDllPath))
            throw new FileNotFoundException($"未找到统一桥接程序集：{sourceDllPath}", sourceDllPath);

        string fullSource = Path.GetFullPath(sourceDllPath);
        string root = Path.GetFullPath(string.IsNullOrWhiteSpace(shadowRoot) ? GetDefaultShadowRoot() : shadowRoot);
        string sha256 = ComputeFileSha256Hex(fullSource);
        string sha8 = sha256[..8];
        string shadowPath = BuildShadowDllPath(root, sha8);
        long sourceLength = new FileInfo(fullSource).Length;

        string shadowDir = Path.GetDirectoryName(shadowPath)!;
        Directory.CreateDirectory(root);
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("桥接影子目录不能为重解析点。");
        Directory.CreateDirectory(shadowDir);
        if (File.GetAttributes(shadowDir).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("桥接影子版本目录不能为重解析点。");
        if (File.Exists(shadowPath))
        {
            if (File.GetAttributes(shadowPath).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("桥接影子文件不能为重解析点。");
            var existingInfo = new FileInfo(shadowPath);
            if (existingInfo.Length == sourceLength &&
                string.Equals(ComputeFileSha256Hex(shadowPath), sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new BridgeShadowCopyResult(fullSource, shadowPath, sha256, sha8, Copied: false, root);
            }
            throw new IOException($"桥接影子副本摘要不匹配，已保留冲突文件 {shadowPath}");
        }

        string tempFile = Path.Combine(shadowDir, $".tmp-{Guid.NewGuid():N}.dll");
        try
        {
            File.Copy(fullSource, tempFile, overwrite: false);
            if (ComputeFileSha256Hex(tempFile) != sha256)
                throw new IOException("复制期间桥接程序集已变化。");
            try
            {
                File.Move(tempFile, shadowPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(shadowPath))
            {
                // Another process may already hold the identical shadow copy open; verify hash before accepting.
                if (!string.Equals(ComputeFileSha256Hex(shadowPath), sha256, StringComparison.OrdinalIgnoreCase))
                    throw;
                return new BridgeShadowCopyResult(fullSource, shadowPath, sha256, sha8, Copied: false, root);
            }
            catch (UnauthorizedAccessException) when (File.Exists(shadowPath))
            {
                if (!string.Equals(ComputeFileSha256Hex(shadowPath), sha256, StringComparison.OrdinalIgnoreCase))
                    throw;
                return new BridgeShadowCopyResult(fullSource, shadowPath, sha256, sha8, Copied: false, root);
            }
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }

        return new BridgeShadowCopyResult(fullSource, shadowPath, sha256, sha8, Copied: true, root);
    }

    internal static BridgeShadowCleanupResult CleanupStaleShadowCopies(string shadowRoot, string? activeHash)
    {
        if (string.IsNullOrWhiteSpace(shadowRoot) || !Directory.Exists(shadowRoot))
            return new BridgeShadowCleanupResult(0, 0, [], []);

        string? activeSha8 = null;
        if (!string.IsNullOrWhiteSpace(activeHash))
        {
            string trimmed = activeHash.Trim().ToLowerInvariant();
            activeSha8 = trimmed.Length >= 8 ? trimmed[..8] : trimmed;
        }

        var removed = new List<string>();
        var skipped = new List<string>();

        string[] subDirs;
        try { subDirs = Directory.GetDirectories(shadowRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BridgeShadowCleanupResult(0, 0, [], []);
        }

        foreach (var dir in subDirs)
        {
            string leaf = Path.GetFileName(dir);
            if (!string.IsNullOrEmpty(activeSha8) &&
                string.Equals(leaf, activeSha8, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                removed.Add(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(dir);
            }
        }

        return new BridgeShadowCleanupResult(removed.Count, skipped.Count, removed.ToArray(), skipped.ToArray());
    }

    internal static BridgeProtocolInfo ParseAndValidateProtocolInfo(string protocolJson, int? expectedProcessId = null)
    {
        if (string.IsNullOrWhiteSpace(protocolJson))
            throw new InvalidOperationException("BridgeAddin 未返回协议信息。");

        using var doc = JsonDocument.Parse(protocolJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("BridgeAddin 协议信息不是有效 JSON 对象。");

        if (root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
        {
            string err = root.TryGetProperty("error", out var errProp) ? (errProp.GetString() ?? "未知错误") : "未知错误";
            throw new InvalidOperationException($"BridgeAddin 协议查询失败：{err}");
        }

        if (!root.TryGetProperty("protocolMajor", out var majorProp) || !majorProp.TryGetInt32(out int major))
            throw new InvalidOperationException("BridgeAddin 协议信息缺少 protocolMajor。");

        if (major != ExpectedProtocolMajor)
            throw new InvalidOperationException(
                $"BridgeAddin 协议主版本不兼容：实际 protocolMajor={major}，当前主机要求 {ExpectedProtocolMajor}。");

        int minor = root.TryGetProperty("protocolMinor", out var minorProp) && minorProp.TryGetInt32(out int m) ? m : 0;
        string version = root.TryGetProperty("version", out var verProp) ? (verProp.GetString() ?? "1.0.0.0") : "1.0.0.0";
        int pid = root.TryGetProperty("processId", out var pidProp) && pidProp.TryGetInt32(out int p) ? p : 0;
        if (expectedProcessId.HasValue && pid != expectedProcessId.Value)
            throw new InvalidOperationException(
                $"BridgeAddin 进程不匹配：桥接回报 PID={pid}，当前连接 SW PID={expectedProcessId.Value}。");

        int trackingCookie = root.TryGetProperty("trackingCookie", out var cookieProp) && cookieProp.TryGetInt32(out int tc) ? tc : -1;
        var caps = new List<string>();
        if (root.TryGetProperty("capabilities", out var capsProp) && capsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in capsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    caps.Add(item.GetString()!);
            }
        }

        return new BridgeProtocolInfo(major, minor, version, pid, trackingCookie, caps.ToArray(),
            root.TryGetProperty("moduleId", out var module) ? module.GetString() : null,
            root.TryGetProperty("loadedPath", out var location) ? location.GetString() : null);
    }

    internal static bool IsBridgeWriteAction(string action) =>
        !string.IsNullOrWhiteSpace(action) && BridgeWriteActions.Contains(action.Trim());

    internal static int ValidateUndoSteps(int steps)
    {
        if (steps is < 1 or > 20)
            throw new ArgumentException("undo_step 的 steps 必须在 1..20 范围内。");
        return steps;
    }

    // Values match SolidWorks.Interop.swconst.swTopoEntity_e
    internal const int SwTopoVertex = 1;
    internal const int SwTopoEdge = 2;
    internal const int SwTopoFace = 4;
    internal const int SwTopoBody = 6;

    internal static int[] ResolveTrackingTopoTypes(string? topoType)
    {
        string normalized = (topoType ?? "all").Trim().ToLowerInvariant();
        return normalized switch
        {
            "" or "all" => [SwTopoBody, SwTopoFace, SwTopoEdge, SwTopoVertex],
            "body" => [SwTopoBody],
            "face" => [SwTopoFace],
            "edge" => [SwTopoEdge],
            "vertex" => [SwTopoVertex],
            _ => throw new ArgumentException($"不支持的 topoType \"{topoType}\"；支持 body / face / edge / vertex / all。")
        };
    }

    internal static string ValidateBridgeParameters(
        string action,
        string? document,
        bool confirm,
        int steps,
        string? entity,
        int? trackingId,
        string? topoType,
        int limit)
    {
        string op = (action ?? "").Trim().ToLowerInvariant();
        if (!SupportedBridgeActions.Contains(op))
            throw new ArgumentException(
                "sw_bridge 的 action 支持 status / brep_summary / assembly_transforms / undo_begin / undo_finish / undo_step / undo_marker / undo_events / track_set / track_get / track_remove / track_find。");

        if (IsBridgeWriteAction(op) && !confirm)
            throw new ArgumentException($"sw_bridge 的写操作 action={op} 必须传 confirm=true。");

        if (op != "status" && op != "undo_events" && string.IsNullOrWhiteSpace(document))
            throw new ArgumentException($"sw_bridge 的 action={op} 必须提供 document 句柄。");

        if (op == "undo_step")
            ValidateUndoSteps(steps);

        if (op == "undo_events" && limit is < 1 or > 512)
            throw new ArgumentException("undo_events 的 limit 必须在 1..512 范围内。");

        if (op is "track_set" or "track_get" or "track_remove" && string.IsNullOrWhiteSpace(entity))
            throw new ArgumentException($"sw_bridge 的 action={op} 必须提供 entity 句柄（IBody2/IFace2/IEdge/IVertex）。");

        if (op is "track_set" or "track_find")
        {
            if (!trackingId.HasValue || trackingId.Value <= 0)
                throw new ArgumentException($"sw_bridge 的 action={op} 必须提供正整数 trackingId。");
        }

        if (op == "track_find")
            _ = ResolveTrackingTopoTypes(topoType);

        return op;
    }

    internal static string? NormalizeAutoDrawingStandard(string? drawingStandard)
    {
        if (string.IsNullOrWhiteSpace(drawingStandard))
            return null;
        string trimmed = drawingStandard.Trim().ToUpperInvariant();
        if (!ValidDrawingStandards.Contains(trimmed))
            throw new ArgumentException(
                $"不支持的 drawingStandard \"{drawingStandard}\"；支持 ANSI / ISO / DIN / JIS / BS / GOST / GB。");
        return trimmed == "BSI" ? "BS" : trimmed;
    }

    internal static AutoDrawingSpecResult BuildAutoDrawingSpec(
        string modelPath,
        string? configuration,
        string? saveFolder,
        string? drawingStandard,
        string? template,
        bool confirm)
    {
        if (!confirm)
            throw new ArgumentException("sw_drawing action=auto_generate 属于写入/生成操作，必须传 confirm=true。");

        if (string.IsNullOrWhiteSpace(modelPath) || !Path.IsPathFullyQualified(modelPath))
            throw new ArgumentException("auto_generate 要求源模型已保存且具备绝对路径。");

        string fullModelPath = Path.GetFullPath(modelPath);
        if (!File.Exists(fullModelPath))
            throw new ArgumentException($"源模型文件不存在：{fullModelPath}");

        string ext = Path.GetExtension(fullModelPath).ToLowerInvariant();
        if (ext is not (".sldprt" or ".sldasm"))
            throw new ArgumentException("auto_generate 仅支持已保存的零件 (.sldprt) 或装配体 (.sldasm)。");

        if (string.IsNullOrWhiteSpace(saveFolder) || !Path.IsPathFullyQualified(saveFolder))
            throw new ArgumentException("auto_generate 必须指定已存在的绝对目录路径 saveFolder。");

        string fullSaveFolder = Path.GetFullPath(saveFolder);
        if (!Directory.Exists(fullSaveFolder))
            throw new ArgumentException($"saveFolder 目录不存在，请先创建：{fullSaveFolder}");

        string? normalizedStandard = NormalizeAutoDrawingStandard(drawingStandard);
        string? fullTemplate = null;
        if (!string.IsNullOrWhiteSpace(template))
        {
            if (!Path.IsPathFullyQualified(template))
                throw new ArgumentException("template 必须为绝对路径。");
            fullTemplate = Path.GetFullPath(template);
            if (!fullTemplate.EndsWith(".drwdot", StringComparison.OrdinalIgnoreCase) || !File.Exists(fullTemplate))
                throw new ArgumentException($"找不到指定的 .drwdot 工程图模板：{fullTemplate}");
        }

        string stem = Path.GetFileNameWithoutExtension(fullModelPath);
        if (string.IsNullOrWhiteSpace(stem))
            throw new ArgumentException("无法从模型路径推断工程图文件名。");

        string expectedOutputPath = Path.Combine(fullSaveFolder, stem + ".slddrw");
        if (File.Exists(expectedOutputPath))
            throw new ArgumentException($"目标工程图已存在，auto_generate 拒绝覆盖：{expectedOutputPath}");

        string configName = string.IsNullOrWhiteSpace(configuration) ? "Default" : configuration.Trim();
        bool useCustom = normalizedStandard != null || fullTemplate != null;

        var settingsObj = new JsonObject
        {
            ["use_settings"] = useCustom ? "Custom" : "Default"
        };
        if (normalizedStandard != null)
            settingsObj["drawing_standard"] = normalizedStandard;
        if (fullTemplate != null)
            settingsObj["template_file"] = fullTemplate;

        // Matches SW 2026 SWAutogenerateDrawings.AutoGenDrawingMergedSpec.
        // Note: ProcessAutoGenDrawingComponents appends ".slddrw" to drwFileName automatically.
        var spec = new JsonObject
        {
            ["components"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = stem,
                    ["compRep"] = configName,
                    ["filePath"] = fullModelPath,
                    ["drwFileName"] = stem
                }),
            ["saveFolder"] = fullSaveFolder,
            ["settings"] = settingsObj
        };

        return new AutoDrawingSpecResult(
            spec.ToJsonString(),
            expectedOutputPath,
            normalizedStandard,
            fullTemplate);
    }
}

#if !OFFLINE_TESTS
public sealed partial class SwWorker
{
    object? residentBridgeObject;
    int residentBridgePid;
    string? residentBridgeShadowPath;
    BridgeProtocolInfo? residentBridgeProtocol;
    bool residentBridgeLoadedByWorker;
    bool residentBridgeRegistryOwned;
    readonly string bridgeRegistrationOwner = Guid.NewGuid().ToString("N");

    internal static string UnifiedBridgeSourceDllPath =>
        Path.Combine(AppContext.BaseDirectory, BridgeAddinHost.BridgeDllName);

    internal static bool HasUnifiedBridgeDll() =>
        File.Exists(UnifiedBridgeSourceDllPath);

    void ResetResidentBridgeState()
    {
        residentBridgeObject = null;
        residentBridgePid = 0;
        residentBridgeShadowPath = null;
        residentBridgeProtocol = null;
        residentBridgeLoadedByWorker = false;
        residentBridgeRegistryOwned = false;
    }

    static bool BridgeMatchesBuild(BridgeProtocolInfo info)
    {
        if (!Guid.TryParse(info.ModuleId, out var actual) || !File.Exists(UnifiedBridgeSourceDllPath)) return false;
        using var stream = File.OpenRead(UnifiedBridgeSourceDllPath);
        using var reader = new PEReader(stream);
        var meta = reader.GetMetadataReader();
        return actual == meta.GetGuid(meta.GetModuleDefinition().Mvid);
    }

    static void RequireBridgeBuild(BridgeProtocolInfo info) =>
        Need(BridgeMatchesBuild(info), "进程内桥接版本过旧或无法确认，请保存工作并重启对应 SOLIDWORKS 实例。");

    static bool OtherSwProcesses(int pid)
    {
        var processes = System.Diagnostics.Process.GetProcessesByName("SLDWORKS");
        try { return processes.Any(p => p.Id != pid); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    void CleanupBridgeHkcuRegistration(List<string> warnings)
    {
        if (!residentBridgeRegistryOwned) return;
        if (OtherSwProcesses(residentBridgePid))
        {
            warnings.Add("其他 SOLIDWORKS 进程仍在运行，保留桥接注册。");
            return;
        }
        string cls = @"Software\Classes\CLSID\" + BridgeAddinHost.BridgeClsid;
        string prog = @"Software\Classes\" + BridgeAddinHost.BridgeProgId;
        using (var c = Registry.CurrentUser.OpenSubKey(cls))
        using (var p = Registry.CurrentUser.OpenSubKey(prog))
        using (var server = c?.OpenSubKey("InprocServer32"))
        using (var id = p?.OpenSubKey("CLSID"))
        {
            if (c?.GetValue("SolidworksMcpOwner") as string != bridgeRegistrationOwner ||
                p?.GetValue("SolidworksMcpOwner") as string != bridgeRegistrationOwner ||
                c?.GetValue("SolidworksMcpSource") as string != UnifiedBridgeSourceDllPath ||
                p?.GetValue("SolidworksMcpSource") as string != UnifiedBridgeSourceDllPath ||
                !string.Equals(id?.GetValue("") as string, BridgeAddinHost.BridgeClsid, StringComparison.OrdinalIgnoreCase) ||
                !BridgeRegistrationPolicy.SameCodeBase(server?.GetValue("CodeBase") as string, new Uri(residentBridgeShadowPath!).ToString()) ||
                !BridgeRegistrationPolicy.MatchesLayout(c, p, BridgeAddinHost.BridgeClsid, BridgeAddinHost.BridgeProgId,
                    BridgeAddinHost.BridgeClassName, "Apartment", AssemblyName.GetAssemblyName(UnifiedBridgeSourceDllPath).FullName!,
                    new Uri(residentBridgeShadowPath!).ToString()))
            {
                warnings.Add("桥接注册已变化，保留现有注册。");
                return;
            }
        }
        Registry.CurrentUser.DeleteSubKeyTree(prog, false);
        Registry.CurrentUser.DeleteSubKeyTree(cls, false);
    }

    void UnloadResidentBridgeOnExit(List<string> warnings)
    {
        try
        {
            if (residentBridgeLoadedByWorker && residentBridgeShadowPath != null)
            {
                if (app == null || App.GetProcessID() != residentBridgePid || Items(App.GetDocuments()).Length > 0)
                {
                    warnings.Add("原实例存在活动文档或已失联，保留桥接及其注册。");
                    return;
                }
                int rc = WithStartupPreserved(BridgeAddinHost.BridgeClsid, () => App.UnloadAddIn(residentBridgeShadowPath), 0);
                if (rc != 0) { warnings.Add($"BridgeAddin 卸载返回 {rc}，已保留注册。"); return; }
            }
            CleanupBridgeHkcuRegistration(warnings);
        }
        catch (Exception ex) { warnings.Add($"BridgeAddin 清理失败。{ex.Message}"); }
        finally { ResetResidentBridgeState(); }
    }

    static string InvokeBridgeMethodString(object bridgeObj, string methodName, params object[] args)
    {
        try
        {
            var raw = bridgeObj.GetType().InvokeMember(
                methodName,
                BindingFlags.InvokeMethod,
                null,
                bridgeObj,
                args.Length == 0 ? null : args);
            return raw as string ?? Convert.ToString(raw) ?? "";
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw new InvalidOperationException($"调用 BridgeAddin.{methodName} 失败：{ex.InnerException.Message}", ex.InnerException);
        }
    }

    (object BridgeObj, BridgeProtocolInfo Info) EnsureResidentBridge()
    {
        int pid = App.GetProcessID();

        // 1. Reuse already cached resident bridge for this SW process
        if (residentBridgeObject != null && residentBridgePid == pid)
        {
            string? rawInfo = null;
            try { rawInfo = InvokeBridgeMethodString(residentBridgeObject, "GetProtocolInfo"); }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                ResetResidentBridgeState();
            }
            if (rawInfo != null && residentBridgeObject != null)
            {
                var validated = BridgeAddinHost.ParseAndValidateProtocolInfo(rawInfo, pid);
                RequireBridgeBuild(validated);
                residentBridgeProtocol = validated;
                return (residentBridgeObject, validated);
            }
        }

        // 2. Reuse if already loaded inside this SW instance
        var existing = App.GetAddInObject(BridgeAddinHost.BridgeClsid) ?? App.GetAddInObject(BridgeAddinHost.BridgeProgId);
        if (existing != null)
        {
            string rawInfo = InvokeBridgeMethodString(existing, "GetProtocolInfo");
            var validated = BridgeAddinHost.ParseAndValidateProtocolInfo(rawInfo, pid);
            RequireBridgeBuild(validated);
            residentBridgeObject = existing;
            residentBridgePid = pid;
            residentBridgeProtocol = validated;
            return (existing, validated);
        }

        // 3. Verify source assembly, create Shadow-Copy, clean up stale hashes
        string sourceDll = UnifiedBridgeSourceDllPath;
        Need(File.Exists(sourceDll), $"未构建 {BridgeAddinHost.BridgeDllName} 统一桥接组件。请检查安装和部署。");
        var assembly = AssemblyName.GetAssemblyName(sourceDll);
        var assemblyVersion = assembly.Version
            ?? throw new InvalidOperationException($"{BridgeAddinHost.BridgeDllName} 缺少程序集版本号。");
        Need(assembly.Name == BridgeAddinHost.BridgeAssemblyName && assemblyVersion == new Version(1, 0, 0, 0),
            $"{BridgeAddinHost.BridgeDllName} 版本或程序集名称不匹配。");

        var shadow = BridgeAddinHost.EnsureShadowCopy(sourceDll);
        // Do not remove shadow copies owned by other running instances.

        // 4. Register HKCU-only COM entries pointing CodeBase to the shadow copy
        string classPath = @"Software\Classes\CLSID\" + BridgeAddinHost.BridgeClsid;
        string progPath = @"Software\Classes\" + BridgeAddinHost.BridgeProgId;

        using (var hklmClass = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\CLSID\" + BridgeAddinHost.BridgeClsid))
        using (var hklmProg = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\" + BridgeAddinHost.BridgeProgId))
        {
            Need(hklmClass == null && hklmProg == null,
                "检测到 HKLM 存在冲突的 BridgeAddin COM 注册，拒绝覆盖系统注册表。");
        }

        string shadowCodeBase = new Uri(shadow.ShadowPath).ToString();
        BridgeRegistrationAction regAction;
        string? previousCode;
        using (var existingClass = Registry.CurrentUser.OpenSubKey(classPath))
        using (var existingProg = Registry.CurrentUser.OpenSubKey(progPath))
        using (var existingServer = existingClass?.OpenSubKey("InprocServer32"))
        using (var existingId = existingProg?.OpenSubKey("CLSID"))
        {
            previousCode = existingServer?.GetValue("CodeBase") as string;
            regAction = BridgeRegistrationPolicy.DecideUnifiedRegistration(
                existingClass != null,
                existingProg != null,
                existingServer?.GetValue("Class") as string,
                existingId?.GetValue("") as string,
                previousCode,
                shadowCodeBase,
                shadow.ShadowRoot,
                OtherSwProcesses(pid));
        }
        Need(regAction != BridgeRegistrationAction.Reject,
            "当前用户已有其他桥接注册或存在并行 SOLIDWORKS 实例占用旧版注册，拒绝覆盖。请先关闭占用实例并清理旧版注册。");
        residentBridgePid = pid;
        residentBridgeShadowPath = shadow.ShadowPath;
        if (regAction == BridgeRegistrationAction.MigrateOwnedShadow)
        {
            using var cls = Registry.CurrentUser.OpenSubKey(classPath, true)
                ?? throw new InvalidOperationException("桥接注册已变化。");
            using var prog = Registry.CurrentUser.OpenSubKey(progPath, true)
                ?? throw new InvalidOperationException("桥接 ProgID 已变化。");
            Need(!OtherSwProcesses(pid), "其他 SOLIDWORKS 实例正在运行，保留旧桥接。");
            BridgeRegistrationPolicy.Migrate(cls, prog, previousCode!, shadowCodeBase, assembly.FullName!,
                shadow.ShadowRoot, bridgeRegistrationOwner, sourceDll);
            residentBridgeRegistryOwned = true;
        }
        else if (regAction == BridgeRegistrationAction.CreateNew)
        {
            using (var cls = Registry.CurrentUser.CreateSubKey(classPath)
                ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{classPath}。"))
            {
                cls.SetValue("SolidworksMcpOwner", bridgeRegistrationOwner);
                cls.SetValue("SolidworksMcpSource", sourceDll);
                cls.SetValue("", BridgeAddinHost.BridgeProgId);
                using var server = cls.CreateSubKey("InprocServer32")
                    ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{classPath}\\InprocServer32。");
                server.SetValue("", "mscoree.dll");
                // Must be Apartment so COM creates BridgeAddin in SW's main STA thread and marshals
                // all external ExecuteJson / ExecuteBinaryChannel calls onto SW's main STA thread
                // (required for unregistered in-process dual interfaces like IScanTo3D and UI-bound add-ins like Inspection).
                server.SetValue("ThreadingModel", "Apartment");
                using var versionKey = server.CreateSubKey(assemblyVersion.ToString())
                    ?? throw new InvalidOperationException($"无法创建桥接版本注册表项 {assemblyVersion}。");
                foreach (var subKey in new[] { server, versionKey })
                {
                    subKey.SetValue("Class", BridgeAddinHost.BridgeClassName);
                    subKey.SetValue("Assembly", assembly.FullName);
                    subKey.SetValue("RuntimeVersion", "v4.0.30319");
                    subKey.SetValue("CodeBase", shadowCodeBase);
                }
                using var category = cls.CreateSubKey(@"Implemented Categories\{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}")
                    ?? throw new InvalidOperationException("无法创建 COM 分类注册表项。");
                using var progKey = cls.CreateSubKey("ProgId")
                    ?? throw new InvalidOperationException("无法创建 COM ProgId 注册表项。");
                progKey.SetValue("", BridgeAddinHost.BridgeProgId);
            }
            using (var prog = Registry.CurrentUser.CreateSubKey(progPath)
                ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{progPath}。"))
            {
                prog.SetValue("SolidworksMcpOwner", bridgeRegistrationOwner);
                prog.SetValue("SolidworksMcpSource", sourceDll);
                prog.SetValue("", BridgeAddinHost.BridgeProgId);
                using var id = prog.CreateSubKey("CLSID")
                    ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{progPath}\\CLSID。");
                id.SetValue("", BridgeAddinHost.BridgeClsid);
            }

            residentBridgeRegistryOwned = true;
        }
        using var previousStartup = Registry.CurrentUser.OpenSubKey(@"Software\SolidWorks\AddInsStartup\" + BridgeAddinHost.BridgeClsid);
        int? startup = previousStartup?.GetValue("") as int?;
        int status = LoadForSession(App, BridgeAddinHost.BridgeClsid, shadow.ShadowPath);
        residentBridgeLoadedByWorker = status == 0;
        if (status == 2) residentBridgeRegistryOwned = false;
        if (residentBridgeLoadedByWorker && launchedBySession)
            companionStartup.TryAdd(BridgeAddinHost.BridgeClsid, (startup, previousStartup != null));
        Need(status is 0 or 2, $"BridgeAddin 加载失败，返回码 {status}。");

        var loadedObj = App.GetAddInObject(BridgeAddinHost.BridgeClsid)
            ?? App.GetAddInObject(BridgeAddinHost.BridgeProgId)
            ?? throw new InvalidOperationException("BridgeAddin 已加载，但 App.GetAddInObject 未返回回调对象。");

        string infoJson = InvokeBridgeMethodString(loadedObj, "GetProtocolInfo");
        var protocol = BridgeAddinHost.ParseAndValidateProtocolInfo(infoJson, pid);

        residentBridgeObject = loadedObj;
        residentBridgePid = pid;
        residentBridgeShadowPath = shadow.ShadowPath;
        residentBridgeProtocol = protocol;
        RequireBridgeBuild(protocol);
        return (loadedObj, protocol);
    }

    internal JsonElement InvokeBridgeJson(string op, object payload)
    {
        var (bridgeObj, _) = EnsureResidentBridge();
        string payloadJson = JsonSerializer.Serialize(payload);
        string raw = InvokeBridgeMethodString(bridgeObj, "ExecuteJson", op, payloadJson);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"BridgeAddin.{op} 返回空响应。");

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement.Clone();
        if (root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
        {
            string err = root.TryGetProperty("error", out var errProp) ? (errProp.GetString() ?? "未知错误") : "未知错误";
            throw new InvalidOperationException(err);
        }
        return root;
    }

    internal JsonElement InvokeBridgeJsonRaw(string op, object payload)
    {
        var (bridgeObj, _) = EnsureResidentBridge();
        string payloadJson = JsonSerializer.Serialize(payload);
        string raw = InvokeBridgeMethodString(bridgeObj, "ExecuteJson", op, payloadJson);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"BridgeAddin.{op} 返回空响应。");
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    internal void InvokeBridgeBinary(string op, int capacity, Action<BinaryWriter> request, Action<BinaryReader>? response = null)
    {
        var (bridgeObj, _) = EnsureResidentBridge();
        int pid = App.GetProcessID();
        string mmfName = $@"Local\SolidworksMcp.Bridge.{pid}.{Guid.NewGuid():N}";
        using var map = MemoryMappedFile.CreateNew(mmfName, capacity);
        using var stream = map.CreateViewStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("Bridge/1");
            request(writer);
            writer.Flush();
        }

        string raw = InvokeBridgeMethodString(bridgeObj, "ExecuteBinaryChannel", op, mmfName);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            using var jsonDoc = JsonDocument.Parse(raw);
            if (jsonDoc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
            {
                string err = jsonDoc.RootElement.TryGetProperty("error", out var errProp) ? (errProp.GetString() ?? "未知错误") : "未知错误";
                throw new InvalidOperationException(err);
            }
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        Need(reader.ReadString() == "Bridge/complete", $"BridgeAddin 二进制通道未确认完成（op={op}）。");
        string error = reader.ReadString();
        Need(error.Length == 0, error);
        response?.Invoke(reader);
    }

    internal bool TryBeginBatchUndo(string documentHandle)
    {
        if (app == null || string.IsNullOrWhiteSpace(documentHandle)) return false;
        if (!objects.TryGetValue(documentHandle, out var obj) || obj is not IModelDoc2 doc) return false;
        if (!Items(App.GetDocuments()).Any(o => Same(o, doc))) return false;
        if (doc.IsOpenedReadOnly()) return false;
        doc.Extension.StartRecordingUndoObject();
        return true;
    }

    internal bool TryFinishBatchUndo(string documentHandle, string undoName)
    {
        if (app == null || string.IsNullOrWhiteSpace(documentHandle)) return false;
        if (!objects.TryGetValue(documentHandle, out var obj) || obj is not IModelDoc2 doc) return false;
        if (!Items(App.GetDocuments()).Any(o => Same(o, doc))) return false;
        return doc.Extension.FinishRecordingUndoObject2(
            string.IsNullOrWhiteSpace(undoName) ? "SolidworksMcp.Batch" : undoName.Trim(),
            false);
    }

    object ProbeBridgeStatus(bool load)
    {
        string sourceDll = UnifiedBridgeSourceDllPath;
        bool deployed = File.Exists(sourceDll);
        string? sha256 = null;
        string? sha8 = null;
        string shadowRoot = BridgeAddinHost.GetDefaultShadowRoot();
        string? expectedShadowPath = null;
        bool shadowExists = false;

        if (deployed)
        {
            sha256 = BridgeAddinHost.ComputeFileSha256Hex(sourceDll);
            sha8 = sha256[..8];
            expectedShadowPath = BridgeAddinHost.BuildShadowDllPath(shadowRoot, sha8);
            shadowExists = File.Exists(expectedShadowPath);
        }

        if (load)
        {
            var (_, protocol) = EnsureResidentBridge();
            return new
            {
                action = "status",
                connected = true,
                deployed,
                bridgeDllPath = sourceDll,
                sha8,
                shadowPath = residentBridgeShadowPath ?? expectedShadowPath,
                shadowExists = File.Exists(residentBridgeShadowPath ?? expectedShadowPath ?? ""),
                loaded = true,
                staleInProcess = false,
                protocol.ModuleId, protocol.LoadedPath,
                processId = protocol.ProcessId,
                protocol = new
                {
                    major = protocol.ProtocolMajor,
                    minor = protocol.ProtocolMinor,
                    version = protocol.Version
                },
                trackingCookie = protocol.TrackingCookie,
                capabilities = protocol.Capabilities
            };
        }

        bool connected = app != null;
        bool loaded = false;
        BridgeProtocolInfo? liveProtocol = null;
        if (connected)
        {
            try
            {
                int pid = app!.GetProcessID();
                var liveObj = residentBridgeObject
                    ?? app.GetAddInObject(BridgeAddinHost.BridgeClsid)
                    ?? app.GetAddInObject(BridgeAddinHost.BridgeProgId);
                if (liveObj != null)
                {
                    string rawInfo = InvokeBridgeMethodString(liveObj, "GetProtocolInfo");
                    liveProtocol = BridgeAddinHost.ParseAndValidateProtocolInfo(rawInfo, pid);
                    loaded = true;
                }
            }
            catch
            {
                loaded = false;
                liveProtocol = null;
            }
        }

        return new
        {
            action = "status",
            connected,
            deployed,
            bridgeDllPath = sourceDll,
            sha8,
            shadowPath = residentBridgeShadowPath ?? expectedShadowPath,
            shadowExists,
            loaded,
            staleInProcess = liveProtocol != null && !BridgeMatchesBuild(liveProtocol),
            moduleId = liveProtocol?.ModuleId,
            loadedPath = liveProtocol?.LoadedPath,
            processId = liveProtocol?.ProcessId,
            protocol = liveProtocol == null ? null : new
            {
                major = liveProtocol.ProtocolMajor,
                minor = liveProtocol.ProtocolMinor,
                version = liveProtocol.Version
            },
            trackingCookie = liveProtocol?.TrackingCookie,
            capabilities = liveProtocol?.Capabilities
        };
    }

    object ExecuteTrackingAction(string op, string document, string? entity, int? trackingId, string topoType)
    {
        var doc = Document(document, active: false);
        var (_, protocol) = EnsureResidentBridge();
        int cookie = protocol.TrackingCookie;
        // ISldWorks::RegisterTrackingDefinition returns 0-based valid cookies (>= 0); -1 indicates failure.
        Need(cookie >= 0, "BridgeAddin 未能注册 TrackingDefinition，无法执行拓扑追踪。");

        const string memoryNote = "Tracking ID 仅存于当前 SOLIDWORKS 会话内存态，可在模型重建前的几何操作中追踪拓扑对象；发生模型重建或文件重开后会失效（跨重建请使用持久化引用）。";

        if (op == "track_find")
        {
            int[] typesFilter = BridgeAddinHost.ResolveTrackingTopoTypes(topoType);
            int[] idFilter = [trackingId!.Value];
            var foundList = new List<object>();

            if (doc is IAssemblyDoc asm)
            {
                // SOLIDWORKS FindTrackedObjects with SearchObject=null only scans IPartDoc bodies;
                // for assemblies, explicitly search each component body and deduplicate by COM identity.
                foreach (var comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
                {
                    if (comp.IsSuppressed()) continue;
                    foreach (int bodyType in new[] { 0 /* solid */, 1 /* sheet */ })
                    {
                        object? rawBodies = null;
                        try { rawBodies = comp.GetBodies3(bodyType, out _); } catch { }
                        foreach (var body in Items(rawBodies).OfType<IBody2>())
                        {
                            object? subFound = null;
                            try { subFound = doc.Extension.FindTrackedObjects(cookie, body, typesFilter, idFilter); } catch { }
                            foreach (var item in Items(subFound))
                            {
                                if (!foundList.Any(existing => Same(existing, item)))
                                    foundList.Add(item);
                            }
                        }
                    }
                }
            }
            else
            {
                object? rawFound = doc.Extension.FindTrackedObjects(cookie, null, typesFilter, idFilter);
                foundList.AddRange(Items(rawFound));
            }

            return new
            {
                action = op,
                document,
                trackingCookie = cookie,
                trackingId = trackingId.Value,
                topoType = string.IsNullOrWhiteSpace(topoType) ? "all" : topoType.Trim().ToLowerInvariant(),
                typesFilter,
                count = foundList.Count,
                objects = foundList.Select(o => Pack(o, document)).ToArray(),
                persistence = "memory_only",
                note = memoryNote
            };
        }

        var targetObj = Resolve(entity!);
        if (owners.TryGetValue(entity!, out var ownerDoc) && ownerDoc != null)
            Need(ownerDoc == document, "entity 句柄属于其他文档。");

        string entityType;
        int errorCode;
        int[]? ids = null;

        if (op == "track_set")
        {
            int tid = trackingId!.Value;
            if (targetObj is IBody2 body) { entityType = "IBody2"; errorCode = body.SetTrackingID(cookie, tid); }
            else if (targetObj is IFace2 face) { entityType = "IFace2"; errorCode = face.SetTrackingID(cookie, tid); }
            else if (targetObj is IEdge edge) { entityType = "IEdge"; errorCode = edge.SetTrackingID(cookie, tid); }
            else if (targetObj is IVertex vertex) { entityType = "IVertex"; errorCode = vertex.SetTrackingID(cookie, tid); }
            else throw new ArgumentException("entity 必须是 IBody2 / IFace2 / IEdge / IVertex 句柄。");

            Need(errorCode == 0, $"SetTrackingID 失败，错误码 {errorCode}。");
            return new
            {
                action = op,
                document,
                entity,
                entityType,
                trackingCookie = cookie,
                trackingId = tid,
                errorCode,
                persistence = "memory_only",
                note = memoryNote
            };
        }

        if (op == "track_remove")
        {
            if (targetObj is IBody2 body) { entityType = "IBody2"; errorCode = body.RemoveTrackingID(cookie); }
            else if (targetObj is IFace2 face) { entityType = "IFace2"; errorCode = face.RemoveTrackingID(cookie); }
            else if (targetObj is IEdge edge) { entityType = "IEdge"; errorCode = edge.RemoveTrackingID(cookie); }
            else if (targetObj is IVertex vertex) { entityType = "IVertex"; errorCode = vertex.RemoveTrackingID(cookie); }
            else throw new ArgumentException("entity 必须是 IBody2 / IFace2 / IEdge / IVertex 句柄。");

            Need(errorCode is 0 or 5, $"RemoveTrackingID 失败，错误码 {errorCode}。");
            return new
            {
                action = op,
                document,
                entity,
                entityType,
                trackingCookie = cookie,
                removed = errorCode == 0,
                errorCode,
                persistence = "memory_only",
                note = memoryNote
            };
        }

        // track_get
        // In SW 2026 (slduiu.dll), GetTrackingIDs returns swTrackingIDError_UnknownError (1)
        // when GetTrackingIDsCount(cookie) == 0, so always query the count first.
        int idCount;
        if (targetObj is IBody2 b0) { entityType = "IBody2"; idCount = b0.GetTrackingIDsCount(cookie); }
        else if (targetObj is IFace2 f0) { entityType = "IFace2"; idCount = f0.GetTrackingIDsCount(cookie); }
        else if (targetObj is IEdge e0) { entityType = "IEdge"; idCount = e0.GetTrackingIDsCount(cookie); }
        else if (targetObj is IVertex v0) { entityType = "IVertex"; idCount = v0.GetTrackingIDsCount(cookie); }
        else throw new ArgumentException("entity 必须是 IBody2 / IFace2 / IEdge / IVertex 句柄。");

        if (idCount <= 0)
        {
            errorCode = 0;
            ids = [];
        }
        else
        {
            object? rawIds;
            if (targetObj is IBody2 b) { errorCode = b.GetTrackingIDs(cookie, out rawIds); }
            else if (targetObj is IFace2 f) { errorCode = f.GetTrackingIDs(cookie, out rawIds); }
            else if (targetObj is IEdge e) { errorCode = e.GetTrackingIDs(cookie, out rawIds); }
            else { errorCode = ((IVertex)targetObj).GetTrackingIDs(cookie, out rawIds); }

            if (errorCode == 0 && rawIds is Array arr)
                ids = arr.Cast<object>().Select(Convert.ToInt32).ToArray();
            else if (errorCode is 0 or 5)
                ids = [];
            else
                throw new InvalidOperationException($"GetTrackingIDs 失败，错误码 {errorCode}。");
        }

        return new
        {
            action = op,
            document,
            entity,
            entityType,
            trackingCookie = cookie,
            trackingIds = ids,
            count = ids.Length,
            errorCode,
            persistence = "memory_only",
            note = memoryNote
        };
    }

    public object Bridge(
        string action = "status",
        string? document = null,
        bool load = false,
        string? name = null,
        int steps = 1,
        string? entity = null,
        int? trackingId = null,
        string topoType = "all",
        long after = 0,
        int limit = 100,
        bool clear = false,
        bool confirm = false)
    {
        string op = BridgeAddinHost.ValidateBridgeParameters(action, document, confirm, steps, entity, trackingId, topoType, limit);

        if (op == "status")
            return ProbeBridgeStatus(load);

        if (op == "undo_events")
        {
            if (app == null && !load)
            {
                return new
                {
                    action = op,
                    connected = false,
                    loaded = false,
                    totalRecorded = 0L,
                    retainedCount = 0,
                    events = Array.Empty<object>()
                };
            }
            var liveObj = residentBridgeObject
                ?? app?.GetAddInObject(BridgeAddinHost.BridgeClsid)
                ?? app?.GetAddInObject(BridgeAddinHost.BridgeProgId);
            if (liveObj == null && !load)
            {
                return new
                {
                    action = op,
                    connected = app != null,
                    loaded = false,
                    totalRecorded = 0L,
                    retainedCount = 0,
                    events = Array.Empty<object>()
                };
            }
            var evResult = InvokeBridgeJson("undo_events", new { after, limit, clear });
            return new { action = op, loaded = true, data = evResult };
        }

        if (op == "brep_summary")
        {
            var doc = Document(document!, active: false);
            Need(doc is IPartDoc, "brep_summary 仅支持零件文档 (.sldprt)。");
            using var scope = ActivateScope(doc, document!);
            var summary = InvokeBridgeJson("brep_summary", new { title = doc.GetTitle(), path = doc.GetPathName() ?? "" });
            return new { action = op, document, summary };
        }

        if (op == "assembly_transforms")
        {
            var doc = Document(document!, active: false);
            Need(doc is IAssemblyDoc, "assembly_transforms 仅支持装配体文档 (.sldasm)。");
            using var scope = ActivateScope(doc, document!);
            var result = InvokeBridgeJson("assembly_transforms", new { title = doc.GetTitle(), path = doc.GetPathName() ?? "" });
            return new { action = op, document, result };
        }

        if (op == "undo_begin")
        {
            var doc = Document(document!);
            Need(!doc.IsOpenedReadOnly(), "文档为只读，无法开启撤销事务记录。");
            doc.Extension.StartRecordingUndoObject();
            return new { action = op, document, recording = true };
        }

        if (op == "undo_finish")
        {
            var doc = Document(document!);
            Need(!doc.IsOpenedReadOnly(), "文档为只读，无法结束撤销事务记录。");
            string undoName = string.IsNullOrWhiteSpace(name) ? "SolidworksMcp" : name.Trim();
            bool finished = doc.Extension.FinishRecordingUndoObject2(undoName, false);
            return new { action = op, document, name = undoName, finished };
        }

        if (op == "undo_step")
        {
            var doc = Document(document!);
            Need(!doc.IsOpenedReadOnly(), "文档为只读，无法执行撤销操作。");
            int count = BridgeAddinHost.ValidateUndoSteps(steps);
            doc.EditUndo2(count);
            return new { action = op, document, steps = count, requestedSteps = count, commandSubmitted = true,
                verified = false, note = "EditUndo2 不返回实际撤销步数，请通过 sw_validate 或 undo_events 核对。" };
        }

        if (op == "undo_marker")
        {
            var doc = Document(document!);
            Need(!doc.IsOpenedReadOnly(), "文档为只读，无法挂载撤销标记。");
            string markerName = string.IsNullOrWhiteSpace(name) ? "SolidworksMcp" : name.Trim();
            var markerRes = InvokeBridgeJson("undo_marker", new
            {
                title = doc.GetTitle(),
                path = doc.GetPathName() ?? "",
                name = markerName
            });
            return new { action = op, document, marker = markerRes };
        }

        return ExecuteTrackingAction(op, document!, entity, trackingId, topoType);
    }
}
#endif
