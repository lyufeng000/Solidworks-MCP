using Microsoft.Win32;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const string CamProgId = "CAMWorksAddin.MWAddin";
    const string FallbackCamId = "{CCAC6208-0E19-6455-2022-2026CEB541FA}";
    bool camPausedForOpen;
    string? requestedSimulationEdition;

    static string ResolveCamId() =>
        SwCompatibility.RegisteredClass(CamProgId)?.ToUpperInvariant() ?? FallbackCamId;
    static string CamDll => Path.GetFullPath(Path.Combine(SwCompatibility.InstallDir, "..", "SOLIDWORKS CAM", "cwaddinu.dll"));
    object? CamObject() => SwCompatibility.BuildMajor == 34
        ? (App.GetAddInObject(ResolveCamId()) ?? App.GetAddInObject(CamProgId))
        : null;
    bool CamAttached() => CamObject() != null;

    object ReadCam()
    {
        var cam = CamObject() ?? throw new InvalidOperationException("当前实例没有可用的 CAM 回调。");
        var cw = cam.GetType().InvokeMember("GetCWApp", BindingFlags.InvokeMethod, null, cam, null)
            ?? throw new InvalidOperationException("CAM 未提供自动化对象。");
        var version = cw.GetType().InvokeMember("GetVersion", BindingFlags.InvokeMethod, null, cw, null) as string;
        Need(!string.IsNullOrWhiteSpace(version), "CAM 未返回版本信息。");
        return new { action = "cam", version };
    }

    // The command availability is not proof that the server granted a seat.
    // Never pass arbitrary IDs from the client to RunCommand.
    static readonly Dictionary<string, SwKnownCommand> SimulationCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["standard"] = SwKnownCommand.SimulationStd,
        ["professional"] = SwKnownCommand.SimulationPro,
        ["premium"] = SwKnownCommand.SimulationPremium,
        ["designer"] = SwKnownCommand.SimulationDesigner
    };

    Dictionary<string, int> EnabledSimulationCommands()
    {
        var enabled = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (edition, command) in SimulationCommands)
        {
            if (!TryResolveKnownCommandId(command, out int id)) continue;
            if (App.IsCommandEnabled(id)) enabled.Add(edition, id);
        }
        return enabled;
    }

    object RequestSimulationEdition(string edition, SwKnownCommand command)
    {
        Need(RunKnownCommand(null, command, allowActiveCommand: false, requireEnabled: true),
            $"SOLIDWORKS 未接受 Simulation {edition} 命令，请检查原生插件菜单及许可。");
        requestedSimulationEdition = edition;
        return TryGetSimulationAddIn() ?? throw new InvalidOperationException(
            $"已发送 Simulation {edition} 命令，但插件尚未就绪。请核对窗口和许可状态，未提交求解。");
    }

    object? TrySelectSimulationOnLoad()
    {
        if (SwCompatibility.BuildMajor != 34) return null;
        Dictionary<string, int> enabled;
        try { enabled = EnabledSimulationCommands(); }
        catch (COMException) { return null; }
        // If several seats are possible, respect the administrator's default order.
        if (enabled.Count != 1 || enabled.ContainsKey("designer")) return null;
        var choice = enabled.Single();
        return RequestSimulationEdition(choice.Key, SimulationCommands[choice.Key]);
    }

    sealed record Registration(string Clsid, string? Title, string? ProgId, bool? UserStartup, string Category, bool ServerExists);

    static bool CheckComServerExists(string clsid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var inproc = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
            if (inproc != null && InprocServerExists(inproc)) return true;
        }
        catch { }
        try
        {
            using var local = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\LocalServer32");
            if (local != null && LocalServerExists(local)) return true;
        }
        catch { }
        return false;
    }

    static bool InprocServerExists(RegistryKey inproc)
    {
        var raw = (inproc.GetValue("") as string)?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(raw)) return false;

        if (string.Equals(Path.GetFileName(raw), "mscoree.dll", StringComparison.OrdinalIgnoreCase))
        {
            if (TryCheckManagedServer(inproc, out bool exists)) return exists;
            foreach (var subName in inproc.GetSubKeyNames())
            {
                using var sub = inproc.OpenSubKey(subName);
                if (sub != null && TryCheckManagedServer(sub, out bool subExists)) return subExists;
            }
            return false;
        }

        string resolved = ResolveComPath(raw);
        return !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved);
    }

    static bool TryCheckManagedServer(RegistryKey key, out bool exists)
    {
        var codeBase = (key.GetValue("CodeBase") as string)?.Trim();
        if (!string.IsNullOrWhiteSpace(codeBase))
        {
            if (Uri.TryCreate(codeBase, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                exists = File.Exists(uri.LocalPath);
                return true;
            }
            string resolved = ResolveComPath(codeBase);
            exists = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved);
            return true;
        }
        var assembly = (key.GetValue("Assembly") as string)?.Trim();
        if (!string.IsNullOrWhiteSpace(assembly))
        {
            exists = true;
            return true;
        }
        exists = false;
        return false;
    }

    static bool LocalServerExists(RegistryKey local)
    {
        var raw = (local.GetValue("") as string)?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string expanded = Environment.ExpandEnvironmentVariables(raw);
        string candidate;
        if (expanded.StartsWith('"'))
        {
            int endQuote = expanded.IndexOf('"', 1);
            candidate = endQuote > 1 ? expanded[1..endQuote] : expanded.Trim('"');
        }
        else
        {
            int exeIdx = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0)
            {
                candidate = expanded[..(exeIdx + 4)];
            }
            else
            {
                int spaceIdx = expanded.IndexOf(' ');
                candidate = spaceIdx > 0 ? expanded[..spaceIdx] : expanded;
            }
        }
        string resolved = ResolveComPath(candidate);
        return !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved);
    }

    static string ResolveComPath(string rawPath)
    {
        string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(expanded)) return "";
        try
        {
            return Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(SwCompatibility.InstallDir, expanded));
        }
        catch
        {
            return "";
        }
    }

    static Registration[] RegisteredAddIns()
    {
        var registrations = new Dictionary<string, Registration>(StringComparer.OrdinalIgnoreCase);
        void Upsert(string clsid, string? title, string category)
        {
            using var startup = Registry.CurrentUser.OpenSubKey($@"Software\SolidWorks\AddInsStartup\{clsid}");
            using var progIdKey = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\ProgID");
            using var versionIndepKey = progIdKey == null
                ? Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\VersionIndependentProgID")
                : null;
            string? progId = (progIdKey?.GetValue("") as string) ?? (versionIndepKey?.GetValue("") as string);
            bool? userStartup = startup?.GetValue("") is int v ? v != 0 : null;
            bool serverExists = CheckComServerExists(clsid);
            var candidate = new Registration(clsid, title, progId, userStartup, category, serverExists);
            if (!registrations.TryGetValue(clsid, out var existing))
            {
                registrations[clsid] = candidate;
                return;
            }
            if (existing.ServerExists && !candidate.ServerExists) return;
            registrations[clsid] = candidate with
            {
                Title = string.IsNullOrWhiteSpace(candidate.Title) ? existing.Title : candidate.Title,
                ProgId = string.IsNullOrWhiteSpace(candidate.ProgId) ? existing.ProgId : candidate.ProgId
            };
        }

        foreach (string branch in new[] { @"SOFTWARE\SolidWorks\Addins", $@"SOFTWARE\SolidWorks\{SwCompatibility.Profile.DataFolder}\Addins" })
        {
            using var root = Registry.LocalMachine.OpenSubKey(branch);
            if (root == null) continue;
            foreach (var key in root.GetSubKeyNames())
            {
                if (!Guid.TryParse(key, out var guid)) continue;
                using var registration = root.OpenSubKey(key);
                Upsert(guid.ToString("B"), registration?.GetValue("Title") as string, "addin");
            }
        }

        foreach (string branch in new[] { @"SOFTWARE\SolidWorks\Applications", $@"SOFTWARE\SolidWorks\{SwCompatibility.Profile.DataFolder}\Applications" })
        {
            using var root = Registry.LocalMachine.OpenSubKey(branch);
            if (root == null) continue;
            foreach (var appName in root.GetSubKeyNames())
            {
                using var registration = root.OpenSubKey(appName);
                string? rawClsid = registration?.GetValue("CLSID") as string;
                if (!Guid.TryParse(rawClsid, out var guid))
                {
                    rawClsid = registration?.GetValue("") as string;
                    if (!Guid.TryParse(rawClsid, out guid)) continue;
                }
                string? title = registration?.GetValue("Title") as string;
                Upsert(guid.ToString("B"), string.IsNullOrWhiteSpace(title) ? appName : title, "application");
            }
        }

        return registrations.Values.ToArray();
    }

    // Record the original preference and the exact process only after a new load.
    readonly Dictionary<string, (string File, int ProcessId)> temporaryAddIns = new(StringComparer.OrdinalIgnoreCase);
    internal int LoadOptionalAddIn(string clsid, string file)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"Software\SolidWorks\AddInsStartup\{clsid}");
        int? startup = key?.GetValue("") as int?;
        int pid = App.GetProcessID();
        int result = LoadForSession(App, clsid, file);
        if (result == 0)
        {
            temporaryAddIns.TryAdd(clsid, (file, pid));
            if (launchedBySession) companionStartup.TryAdd(clsid, (startup, key != null));
        }
        return result;
    }

    void UnloadTemporaryAddIns(List<string> warnings)
    {
        foreach (var (id, entry) in temporaryAddIns.Reverse())
        {
            try
            {
                if (App.GetProcessID() != entry.ProcessId || Items(App.GetDocuments()).Length > 0)
                {
                    warnings.Add($"实例已改变或仍有文档，保留本次加载的插件 {id}。");
                    continue;
                }
                int rc = id.StartsWith("native:", StringComparison.Ordinal) ? App.UnloadAddIn(entry.File)
                    : WithStartupPreserved(id, () => App.UnloadAddIn(entry.File), 0);
                if (rc != 0) warnings.Add($"{id} 卸载返回 {rc}。");
            }
            catch (Exception ex) { warnings.Add($"{id} 卸载失败。{ex.Message}"); }
        }
    }

    internal static int LoadForSession(SolidWorks.Interop.sldworks.ISldWorks sw, string clsid, string file) =>
        WithStartupPreserved(clsid, () => sw.LoadAddIn(file), 1);

    static int WithStartupPreserved(string clsid, Func<int> operation, int autoValue)
    {
        // LoadAddIn and UnloadAddIn may change the next SW launch.
        string path = $@"Software\SolidWorks\AddInsStartup\{clsid}";
        using var before = Registry.CurrentUser.OpenSubKey(path);
        var value = before?.GetValue("");
        if (value is not (null or 0 or 1)) throw new InvalidOperationException($"插件 {clsid} 启动项类型或值异常。");
        try { return operation(); }
        finally
        {
            using var after = Registry.CurrentUser.OpenSubKey(path, true);
            if (after?.GetValue("") is int changed && changed == autoValue && !Equals(changed, value))
            {
                if (value is int previous) after.SetValue("", previous, RegistryValueKind.DWord);
                else if (value == null) after.DeleteValue("", false);
            }
            if (after != null && before == null && after.SubKeyCount == 0 && after.ValueCount == 0)
            {
                after.Dispose();
                Registry.CurrentUser.DeleteSubKey(path, false);
            }
        }
    }

    public object AddIns(string action, string? license, string? plugin)
    {
        string op = action.Trim().ToLowerInvariant();
        Need(plugin == null || op is "bind" or "load", "仅 action=bind/load 使用 plugin。");
        if (op == "load")
        {
            string key = plugin?.Trim().ToLowerInvariant() ?? "";
            var (clsid, relative) = key switch
            {
                "inspection" => ("{D984E7C5-3AD6-4335-9942-FED5F5976560}", @"..\SOLIDWORKS Inspection\SWAddin\SolidWorksInspection.dll"),
                "visualize" => ("{8FC35696-5C94-4093-AB24-77641F0F507F}", @"..\SOLIDWORKS Visualize\SolidWorks.Visualize.Implementation.dll"),
                _ => throw new ArgumentException("load 仅支持 inspection/visualize。")
            };
            string path = Path.GetFullPath(Path.Combine(SwCompatibility.InstallDir, relative));
            Need(File.Exists(path), "未找到插件安装文件。");
            int? result = null;
            var obj = App.GetAddInObject(clsid);
            if (obj == null)
            {
                result = LoadOptionalAddIn(clsid, path);
                obj = App.GetAddInObject(clsid);
            }
            Need(obj != null, $"插件未提供自动化对象，LoadAddIn 返回 {result}。");
            return new { action = op, plugin = key, loadResult = result, callback = true, handle = Pack(obj) };
        }
        if (op == "probe")
            return new { action = op, plugins = RegisteredAddIns().Select(entry => {
                try
                {
                    var obj = App.GetAddInObject(entry.Clsid.ToUpperInvariant())
                        ?? (entry.ProgId == null ? null : App.GetAddInObject(entry.ProgId));
                    return new { entry, callback = obj != null, error = (string?)null };
                }
                catch (COMException ex) { return new { entry, callback = false, error = (string?)ex.Message }; }
            }).ToArray() };
        if (op == "simulation")
        {
            string edition = (license ?? "").Trim().ToLowerInvariant();
            Need(SimulationCommands.TryGetValue(edition, out var knownCommand), "license 必须是 standard/professional/premium/designer。");
            var available = EnabledSimulationCommands();
            Need(available.TryGetValue(edition, out int command), $"Simulation {edition} 命令未启用。请核对原生插件菜单及许可。");
            RequestSimulationEdition(edition, knownCommand);
            return new { action = op, requestedEdition = edition, command, callbackAvailable = true,
                note = "命令已接受。许可是否满足当前算例须由实际求解确认，不自动重算。" };
        }
        Need(license == null, "仅 action=simulation 使用 license。");
        if (op == "bind")
        {
            Need(!string.IsNullOrWhiteSpace(plugin), "请指定已注册插件的 CLSID、ProgID 或 Title。");
            string id = Guid.TryParse(plugin, out var guid) ? guid.ToString("B") : plugin!.Trim();
            var matches = RegisteredAddIns().Where(r =>
                id.Equals(r.Clsid, StringComparison.OrdinalIgnoreCase)
                || id.Equals(r.ProgId, StringComparison.OrdinalIgnoreCase)
                || id.Equals(r.Title, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
            {
                var valid = matches.Where(r => r.ServerExists).ToArray();
                if (valid.Length > 0) matches = valid;
            }
            if (matches.Length == 0)
                throw new ArgumentException("插件未列入本机注册清单。");
            if (matches.Length > 1)
                throw new ArgumentException($"插件标识 \"{plugin}\" 匹配到多个已注册项，请改用精确 CLSID 或 ProgID。");
            var entry = matches[0];
            var obj = App.GetAddInObject(entry.Clsid.ToUpperInvariant())
                ?? (entry.ProgId == null ? null : App.GetAddInObject(entry.ProgId));
            Need(obj != null, "插件未加载或未通过 GetAddInObject 提供自动化对象。");
            return new { action = op, entry, handle = Pack(obj) };
        }
        if (op == "cam") return ReadCam();
        if (op == "pause_cam")
        {
            Need(SwCompatibility.BuildMajor == 34 && CamAttached(), "仅支持已加载 CAM 的 SOLIDWORKS 2026 实例。");
            PauseCamBeforeOpen();
            return new { action = op, camPausedForOpen };
        }
        if (op == "restore_cam")
        {
            Need(SwCompatibility.BuildMajor == 34 && File.Exists(CamDll), "仅支持安装了 CAM 的 SOLIDWORKS 2026 实例。");
            Need(App.GetDocumentCount() == 0, "请先关闭所有文档，以免 CAM 加载时修改文档。");
            // Explicit recovery is also available after the daemon has restarted.
            camPausedForOpen = true;
            string? warning = RestoreCamIfEmpty();
            Need(warning == null, warning ?? "");
            return new { action = op, restored = true };
        }
        Need(op == "list", "action 支持 list、probe、load、bind、simulation、cam、pause_cam、restore_cam。");
        bool connected = app != null;
        return new
        {
            connected, revision = CurrentRevision, registered = RegisteredAddIns(),
            simulation = new
            {
                callbackAvailable = connected ? TryGetSimulationAddIn() != null : (bool?)null,
                enabledCommands = connected ? EnabledSimulationCommands() : null,
                requestedEdition = requestedSimulationEdition
            },
            cam = new { pausedForOpen = camPausedForOpen, attached = connected && SwCompatibility.BuildMajor == 34 ? CamAttached() : (bool?)null },
            note = "注册、启动偏好和可用命令都不能证明许可或实际求解成功。连接后再查询当前实例。"
        };
    }

    // On SW 2026 (major 34, verified on 34.5.2) both OpenDoc6 and assembly creation
    // have crashed during automation with CAM loaded. Do not unload an add-in under existing docs.
    object WithCamGuard(Func<object> create, bool keepCam = false, bool allowExisting = false)
    {
        try
        {
            if (!keepCam && SwCompatibility.BuildMajor == 34 && (!allowExisting || App.GetDocumentCount() == 0))
                PauseCamBeforeOpen();
            return create();
        }
        catch (Exception error)
        {
            var restore = RestoreCamIfEmpty();
            if (restore != null) throw new InvalidOperationException($"{error.Message} {restore}", error);
            throw;
        }
    }

    void PauseCamBeforeOpen()
    {
        if (SwCompatibility.BuildMajor != 34 || !CamAttached()) return;
        Need(App.GetDocumentCount() == 0, "该 SOLIDWORKS 2026 实例加载了 CAM 且已有文档。为避免打开或新建时发生原生异常，请使用未加载 CAM 的空实例。");
        Need(File.Exists(CamDll), "未定位到当前 CAM 插件库，未打开文件。请在空实例中先停用 CAM。");
        int rc = WithStartupPreserved(ResolveCamId(), () => App.UnloadAddIn(CamDll), 0);
        Need(rc == 0, $"无法临时停用 CAM（{rc}），未打开文件。");
        camPausedForOpen = true;
        Need(!CamAttached(), "CAM 仍在运行，未打开文件。");
    }

    string? RestoreCamIfEmpty()
    {
        if (!camPausedForOpen || app == null) return null;
        try
        {
            if (app.GetDocumentCount() != 0) return null;
            if (!CamAttached())
            {
                int rc = LoadForSession(app, ResolveCamId(), CamDll);
                if (!CamAttached()) return $"CAM 暂未恢复（{rc}），请在空实例中执行 sw doc addins --action restore_cam。";
            }
            camPausedForOpen = false;
            return null;
        }
        catch (Exception ex) { return "恢复 CAM 失败，请检查插件状态：" + ex.Message; }
    }
}
