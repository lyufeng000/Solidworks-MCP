using Microsoft.Win32;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    readonly Dictionary<string, (int? Startup, bool Existed)> companionStartup = new(StringComparer.OrdinalIgnoreCase);

    static void RestoreCompanionStartup(string id, int? value, bool existed)
    {
        string path = $@"Software\SolidWorks\AddInsStartup\{id}";
        using (var key = Registry.CurrentUser.OpenSubKey(path, true))
        {
            if (key == null || key.GetValue("") is not (0 or 1 or null)) return;
            if (value.HasValue) key.SetValue("", value.Value, RegistryValueKind.DWord);
            else key.DeleteValue("", false);
            if (existed || key.SubKeyCount != 0 || key.ValueCount != 0) return;
        }
        Registry.CurrentUser.DeleteSubKey(path, false);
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

        if (hasPreviousClass || hasPreviousProg)
        {
            bool hklmClear;
            using (var hklmClass = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\CLSID\" + clsid))
            using (var hklmProg = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Classes\" + progId))
                hklmClear = hklmClass == null && hklmProg == null;

            string? existingCodeBase;
            using (var hkcuInproc = Registry.CurrentUser.OpenSubKey(classPath + @"\InprocServer32"))
                existingCodeBase = hkcuInproc?.GetValue("CodeBase") as string;

            if (hklmClear && string.Equals(existingCodeBase, expectedCodeBase, StringComparison.OrdinalIgnoreCase))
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
        Exception? primaryError = null;
        try
        {
            using (var cls = Registry.CurrentUser.CreateSubKey(classPath)
                ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{classPath}。"))
            {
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
                progCreated = true;
                prog.SetValue("", progId);
                using var id = prog.CreateSubKey("CLSID")
                    ?? throw new InvalidOperationException($"无法创建注册表项 HKCU\\{progPath}\\CLSID。");
                id.SetValue("", clsid);
            }
            int status = App.LoadAddIn(file);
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
                if (loaded) Need(App.UnloadAddIn(file) == 0, $"请核对 {role} 操作结果。临时桥接组件未确认卸载。");
            }
            catch (Exception unloadEx) when (primaryError != null)
            {
                throw new AggregateException("操作失败且临时桥接卸载未确认。", primaryError, unloadEx);
            }
            finally
            {
                if (progCreated) Registry.CurrentUser.DeleteSubKeyTree(progPath, false);
                if (classCreated) Registry.CurrentUser.DeleteSubKeyTree(classPath, false);
                // SW can re-create a disabled startup entry on exit. A subsequent call accepts that value.
                if (loaded)
                {
                    bool deleteEmptyStartup = false;
                    using (var pending = Registry.CurrentUser.OpenSubKey(startup, true))
                    {
                        if (pending != null)
                        {
                            if (originalStartup == null)
                            {
                                pending.DeleteValue("", false);
                                deleteEmptyStartup = pending.SubKeyCount == 0 && pending.ValueCount == 0;
                            }
                            else
                            {
                                pending.SetValue("", 0, RegistryValueKind.DWord);
                            }
                        }
                    }
                    if (deleteEmptyStartup) Registry.CurrentUser.DeleteSubKey(startup, false);
                    if (launchedBySession) companionStartup.TryAdd(clsid, (originalStartup, startupExisted && !deleteEmptyStartup));
                }
            }
        }
    }
}
