using Microsoft.Win32;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    readonly Dictionary<string, (int? Startup, bool Existed)> companionStartup = new(StringComparer.OrdinalIgnoreCase);

    Dictionary<string, (int? Startup, bool Existed)> CaptureStartupBeforeExit(List<string> warnings)
    {
        var unchanged = new Dictionary<string, (int? Startup, bool Existed)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, entry) in companionStartup)
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\SolidWorks\AddInsStartup\{id}");
            if (Equals(key?.GetValue(""), entry.Startup) && entry.Existed == (key != null))
                unchanged.Add(id, entry);
            else warnings.Add($"{id} 的启动项已被其他操作修改，保留现状。");
        }
        return unchanged;
    }

    static void RestoreStartupAfterExit(Dictionary<string, (int? Startup, bool Existed)> unchanged, List<string> warnings)
    {
        if (unchanged.Count == 0) return;
        if (OtherSwProcesses(0))
        {
            warnings.Add("还有其他 SOLIDWORKS 实例，跳过进程退出后的共享启动项清理。");
            return;
        }
        foreach (var (id, entry) in unchanged)
        {
            try
            {
                string path = $@"Software\SolidWorks\AddInsStartup\{id}";
                using (var key = Registry.CurrentUser.OpenSubKey(path, true))
                {
                    if (key == null) continue;
                    var current = key.GetValue("");
                    if (!Equals(current, entry.Startup))
                    {
                        // Only the disabled value created when a temporary module is unloaded is ours.
                        if (current is not 0) { warnings.Add($"{id} 启动状态已改变，保留现状。"); continue; }
                        if (entry.Startup is int value) key.SetValue("", value, RegistryValueKind.DWord);
                        else key.DeleteValue("", false);
                    }
                    if (entry.Existed || key.SubKeyCount != 0 || key.ValueCount != 0) continue;
                }
                Registry.CurrentUser.DeleteSubKey(path, false);
            }
            catch (Exception ex) { warnings.Add($"{id} 未恢复启动项。{ex.Message}"); }
        }
    }

    // Only the versioned companion from this build may be loaded. Never accept
    // a class, assembly path or executable code from a request.
    void RunInspection(string action, string drawing, string template = "")
    {
        Need(!string.IsNullOrWhiteSpace(drawing) && File.Exists(drawing), "请先保存活动工程图。");
        if (HasUnifiedBridgeDll())
        {
            InvokeBridgeJson("inspection", new { action, path = drawing, template });
            return;
        }
        RunCompanion(inspection: true, 262144, writer => {
            writer.Write(action);
            writer.Write(drawing);
            writer.Write(template);
        });
    }

    // No general-purpose assembly loader. These two protocols are owned and built here.
    void RunCompanion(bool inspection, int capacity, Action<BinaryWriter> request, Action<BinaryReader>? response = null)
    {
        string role = inspection ? "Inspection" : "Native";
        string clsid = inspection ? "{BE1DB7AF-0F44-494B-ACF8-6B77062CC0FE}" : "{6754E979-C843-4C92-81F1-214DF2103362}";
        string progId = "SolidworksMcp." + role + ".Bridge";
        string classPath = @"Software\Classes\CLSID\" + clsid;
        string progPath = @"Software\Classes\" + progId;
        string startup = @"Software\SolidWorks\AddInsStartup\" + clsid;
        var name = $"SolidworksMcp.{role}Bridge";
        var file = Path.Combine(AppContext.BaseDirectory, name+".dll");
        Need(File.Exists(file), $"未构建 {name} 桥接组件。请检查安装和部署。");
        var assembly = AssemblyName.GetAssemblyName(file);
        var assemblyVersion = assembly.Version
            ?? throw new InvalidOperationException($"{name} 桥接程序集缺少版本号。");
        Need(assembly.Name == name && assemblyVersion == new Version(1, 0, 0, 0), $"{name} 桥接版本不匹配。");
        int pid = App.GetProcessID();
        using var map = MemoryMappedFile.CreateNew($@"Local\SolidworksMcp.{role}.{pid}", capacity);
        using var stream = map.CreateViewStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(role+"/1");
        request(writer);
        writer.Flush();

        // The STA worker already holds the system-wide SW operation mutex.
        string expectedCodeBase = new Uri(file).ToString();
        bool hasPreviousClass, hasPreviousProg;
        using (var previousClass = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid))
            hasPreviousClass = previousClass != null;
        using (var previousProg = Registry.ClassesRoot.OpenSubKey(progId))
            hasPreviousProg = previousProg != null;

        // Only reclaim a stale HKCU companion entry proven to belong to this build when no other SW runs.
        if ((hasPreviousClass || hasPreviousProg) && !OtherSwProcesses(pid))
        {
            bool hklmClear;
            using (var hklmClass = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\CLSID\" + clsid))
            using (var hklmProg = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\" + progId))
                hklmClear = hklmClass == null && hklmProg == null;
            bool ownedStale = false;
            if (hklmClear)
            {
                using var hkcuClass = Registry.CurrentUser.OpenSubKey(classPath);
                using var hkcuProg = Registry.CurrentUser.OpenSubKey(progPath);
                ownedStale = BridgeRegistrationPolicy.MatchesLayout(hkcuClass, hkcuProg, clsid, progId,
                    progId, "Both", assembly.FullName!, expectedCodeBase);
            }
            if (ownedStale)
            {
                Registry.CurrentUser.DeleteSubKeyTree(progPath, false);
                Registry.CurrentUser.DeleteSubKeyTree(classPath, false);
                using (var recheckClass = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid))
                    hasPreviousClass = recheckClass != null;
                using (var recheckProg = Registry.ClassesRoot.OpenSubKey(progId))
                    hasPreviousProg = recheckProg != null;
            }
        }

        int? originalStartup;
        bool startupExisted;
        using (var previousStartup = Registry.CurrentUser.OpenSubKey(startup))
        {
            startupExisted = previousStartup != null;
            var rawStartup = previousStartup?.GetValue("");
            Need(!hasPreviousClass && !hasPreviousProg && (previousStartup == null || rawStartup is null or 0),
                $"{role} 桥接标识已存在，未覆盖已有注册。");
            originalStartup = rawStartup as int?;
        }

        bool classCreated = false, progCreated = false, loaded = false;
        string owner = Guid.NewGuid().ToString("N");
        bool unloaded = false;
        void RemoveRegistration(string path)
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            if (key?.GetValue("SolidworksMcpOwner") as string == owner)
                Registry.CurrentUser.DeleteSubKeyTree(path, false);
        }
        Exception? primaryError = null;
        try
        {
            using (var cls = Registry.CurrentUser.CreateSubKey(classPath)
                ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{classPath}。"))
            {
                cls.SetValue("SolidworksMcpOwner", owner);
                classCreated = true;
                cls.SetValue("", progId);
                using var server = cls.CreateSubKey("InprocServer32")
                    ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{classPath}\\InprocServer32。");
                server.SetValue("", "mscoree.dll");
                server.SetValue("ThreadingModel", "Both");
                using var version = server.CreateSubKey(assemblyVersion.ToString())
                    ?? throw new InvalidOperationException($"无法创建桥接版本注册表项 {assemblyVersion}。");
                foreach (var subKey in new[] { server, version })
                {
                    subKey.SetValue("Class", progId);
                    subKey.SetValue("Assembly", assembly.FullName);
                    subKey.SetValue("RuntimeVersion", "v4.0.30319");
                    subKey.SetValue("CodeBase", expectedCodeBase);
                }
                using var category = cls.CreateSubKey(@"Implemented Categories\{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}")
                    ?? throw new InvalidOperationException("无法创建 COM 分类注册表项。");
                using var progKey = cls.CreateSubKey("ProgId")
                    ?? throw new InvalidOperationException("无法创建 COM ProgId 注册表项。");
                progKey.SetValue("", progId);
            }
            using (var prog = Registry.CurrentUser.CreateSubKey(progPath)
                ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{progPath}。"))
            {
                prog.SetValue("SolidworksMcpOwner", owner);
                progCreated = true;
                prog.SetValue("", progId);
                using var id = prog.CreateSubKey("CLSID")
                    ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{progPath}\\CLSID。");
                id.SetValue("", clsid);
            }
            int status = LoadForSession(App, clsid, file);
            loaded = status == 0;
            Need(loaded, $"{role} 桥接加载失败，返回码 {status}。");
            stream.Position = 0;
            using var reader = new BinaryReader(stream, Encoding.UTF8, true);
            Need(reader.ReadString() == role+"/complete", $"{role} 未确认执行。请先检查当前工程，勿重复写入。");
            string error = reader.ReadString();
            Need(error.Length == 0, error);
            response?.Invoke(reader);
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            try
            {
                if (loaded)
                {
                    unloaded = WithStartupPreserved(clsid, () => App.UnloadAddIn(file), 0) == 0;
                    Need(unloaded, $"请核对 {role} 操作结果。临时桥接组件未确认卸载。");
                    if (launchedBySession) companionStartup.TryAdd(clsid, (originalStartup, startupExisted));
                }
            }
            catch (Exception unloadEx) when (primaryError != null)
            {
                throw new AggregateException("操作失败且临时桥接卸载未确认。", primaryError, unloadEx);
            }
            finally
            {
                if ((!loaded || unloaded) && !OtherSwProcesses(pid))
                {
                    if (progCreated) RemoveRegistration(progPath);
                    if (classCreated) RemoveRegistration(classPath);
                }
                else Console.Error.WriteLine($"保留 {role} 桥接注册，仍存在其他实例或卸载未确认。");
            }
        }
    }
}
