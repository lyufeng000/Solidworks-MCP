using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    [DllImport("oleaut32.dll", EntryPoint = "GetActiveObject")]
    static extern int LegacyActiveObject(ref Guid classId, IntPtr reserved, out IntPtr instance);

    // Only observe the ROT registration outside SOLIDWORKS. Do not invoke
    // IDispatch or marshal a legacy interface across the process boundary.
    static bool MotionRegistered()
    {
        var clsid = new Guid("A5CBFA81-EEA3-43FE-8624-CEA25D868080");
        int hr = LegacyActiveObject(ref clsid, IntPtr.Zero, out var ptr);
        if (ptr != IntPtr.Zero) Marshal.Release(ptr);
        if (hr == unchecked((int)0x800401E3)) return false; // MK_E_UNAVAILABLE
        Marshal.ThrowExceptionForHR(hr);
        return ptr != IntPtr.Zero;
    }

    public object LegacyMotion(string document, string action)
    {
        var op = action.Trim().ToLowerInvariant();
        Need(op is "read" or "load", "旧版 Motion 仅支持 read 或 load。");
        var doc = Document(document);
        Need(SwCompatibility.BuildMajor == 34 && doc is IAssemblyDoc && RunningCommandInfo() == null,
            "旧版 Motion 需要 SOLIDWORKS 2026 中空闲的活动装配体。");
        int pid = App.GetProcessID();
        // The legacy class moniker is global. Never call through a remote instance.
        var processes = Process.GetProcessesByName("SLDWORKS");
        try
        {
            Need(processes.Length == 1 && processes[0].Id == pid, "检测到多个或不匹配的 SW 实例。旧接口需单实例。");
        }
        finally { foreach (var p in processes) p.Dispose(); }
        bool registeredBefore = MotionRegistered();
        if (!registeredBefore && op == "load") MotionLoadAddInDll();
        bool registered = registeredBefore || MotionRegistered();
        if (!registered)
        {
            Need(op == "read", "Motion 已请求加载，但旧版对象没有注册到运行对象表。");
            return new { action = op, document, processId = pid, registeredBefore, registered, revisionWarning = RevisionBaselineWarning() };
        }

        string title = doc.GetTitle(), path = doc.GetPathName() ?? "";
        object? snapshot = null;
        if (HasUnifiedBridgeDll())
        {
            var data = InvokeBridgeJson("legacy_motion", new { title, path });
            Need(data.GetProperty("processId").GetInt32() == pid, "旧版 Motion 进程与当前会话不一致。");
            int productId = data.GetProperty("productId").GetInt32();
            bool active = data.GetProperty("active").GetBoolean();
            bool blockUpdates = data.GetProperty("blockUpdates").GetBoolean();
            bool available = data.GetProperty("available").GetBoolean();
            int elements = data.GetProperty("elementCount").GetInt32();
            int plots = data.GetProperty("plotCount").GetInt32();
            bool simulated = data.GetProperty("simulated").GetBoolean();
            int frames = data.GetProperty("frames").GetInt32();
            double time = data.GetProperty("time").GetDouble();
            double currentFrame = data.GetProperty("currentFrame").GetDouble();
            Need(double.IsFinite(time) && double.IsFinite(currentFrame), "旧版 Motion 返回了无效时间或帧。");
            snapshot = new {
                productId, assembly = new { title, path, matched = true },
                mechanism = new {
                    active, blockUpdates, available,
                    elementCount = elements < 0 ? (int?)null : elements,
                    plotCount = plots < 0 ? (int?)null : plots,
                    simulated = available ? (bool?)simulated : null
                },
                simulation = frames < 0 ? null : new { frames, time, currentFrame }
            };
        }
        else
        {
            RunCompanion(inspection: false, 16384, writer => {
                writer.Write("motion");
                writer.Write(title);
                writer.Write(path);
            }, reader => {
                Need(reader.ReadInt32() == pid, "旧版 Motion 进程与当前会话不一致。");
                int productId = reader.ReadInt32();
                bool active = reader.ReadBoolean(), blockUpdates = reader.ReadBoolean(), available = reader.ReadBoolean();
                int elements = reader.ReadInt32(), plots = reader.ReadInt32();
                bool simulated = reader.ReadBoolean();
                int frames = reader.ReadInt32();
                double time = reader.ReadDouble(), currentFrame = reader.ReadDouble();
                Need(double.IsFinite(time) && double.IsFinite(currentFrame), "旧版 Motion 返回了无效时间或帧。");
                snapshot = new {
                    productId, assembly = new { title, path, matched = true },
                    mechanism = new {
                        active, blockUpdates, available,
                        elementCount = elements < 0 ? (int?)null : elements,
                        plotCount = plots < 0 ? (int?)null : plots,
                        simulated = available ? (bool?)simulated : null
                    },
                    simulation = frames < 0 ? null : new { frames, time, currentFrame }
                };
            });
        }
        return new { action = op, document, processId = pid, registeredBefore, registered,
            source = "cmotionswapi.IDDMAddin", snapshot, revisionWarning = RevisionBaselineWarning() };
    }
}
