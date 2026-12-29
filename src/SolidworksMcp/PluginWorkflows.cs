using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    static object? Dispatch(object? target, string member, params object[] values)
    {
        if (target == null)
            throw new InvalidOperationException($"调用成员 {member} 失败：目标 COM 对象为空。");
        try
        {
            return target.GetType().InvokeMember(member, BindingFlags.InvokeMethod | BindingFlags.GetProperty, null,
                target, values, CultureInfo.InvariantCulture);
        }
        catch (MissingMemberException ex)
        {
            throw new InvalidOperationException($"目标对象 {target.GetType().Name} 缺少成员 {member}。", ex);
        }
    }

    static object ReadMember(object? target, string member, params object[] values) =>
        Dispatch(target, member, values) ?? throw new InvalidOperationException($"{member} 未返回对象。");

    static void Assign(object? target, string name, object value)
    {
        if (target == null)
            throw new InvalidOperationException($"写入属性 {name} 失败：目标 COM 对象为空。");
        try
        {
            target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, [value], CultureInfo.InvariantCulture);
        }
        catch (MissingMemberException ex)
        {
            throw new InvalidOperationException($"目标对象 {target.GetType().Name} 缺少可写属性 {name}。", ex);
        }
    }

    internal object Cam(string action, string? document, bool confirm, CamOptions args)
    {
        var callback = CamObject() ?? throw new InvalidOperationException("CAM 未加载或已暂停。请使用保留 CAM 的独立零件实例。");
        var cw = ReadMember(callback, "GetCWApp");
        if (action == "machines")
        {
            var groups = new[] { 1, 3, 4, 5 }.Select(type => {
                try { return new { type, count = (int?)Convert.ToInt32(ReadMember(cw, "GetNumMachineOfType", type)), error = (string?)null }; }
                catch (Exception ex) when (ex is COMException or TargetInvocationException)
                { return new { type, count = (int?)null, error = (string?)ex.GetBaseException().Message }; }
            }).ToArray();
            return new { version = ReadMember(cw, "GetVersion"), machines = groups, available = groups.Any(g => g.count != null) };
        }
        var part = Document(document ?? throw new ArgumentException("须指定 document。"));
        Need(part is IPartDoc && Items(App.GetDocuments()).Length == 1, "仅支持单个活动零件。");
        var active = ReadMember(cw, "IGetActiveDoc");
        var machine = ReadMember(active, "IGetMachine");
        if (action is "library" or "add-tool" or "set-tool" or "simulate" or
            "tools" or "stock" or "set-stock" or "operations" or "set-cut" or "verify" or "post")
            return CamExtended(document, part, cw, active, machine, action, confirm, args);
        if (action != "read")
        {
            Need(confirm && !part.IsOpenedReadOnly(), "CAM 写入需 confirm=true 和可写零件。");
            var silent = ReadMember(cw, "SilentMode");
            try
            {
                Assign(cw, "SilentMode", true);
                switch (action)
                {
                    case "features": Dispatch(cw, "ActiveDocEMF"); break;
                    case "plan": Dispatch(cw, "ActiveDocGOP", 1); break;
                    case "toolpath": Dispatch(cw, "ActiveDocGTP"); break;
                    default: throw new ArgumentException("未知 CAM 动作，参阅工具参数说明。");
                }
            }
            finally { Assign(cw, "SilentMode", silent); }
            machine = ReadMember(ReadMember(cw, "IGetActiveDoc"), "IGetMachine");
        }
        object[] Setups(string method, string child)
        {
            var group = Dispatch(machine, method);
            if (group == null) return [];
            int count = Convert.ToInt32(ReadMember(group, "Count"));
            Need(count is >= 0 and <= 4096, "装夹计数异常。");
            var result = new List<object>();
            for (int i = 0; i < count; i++)
            {
                var setup = ReadMember(group, "Item", i);
                var list = Dispatch(setup, child);
                int items = list == null ? 0 : Convert.ToInt32(ReadMember(list, "Count"));
                result.Add(new { index = i, items });
            }
            return result.ToArray();
        }
        var features = Setups("IGetEnumSetups", "IGetEnumFeatures");
        var operations = Setups("IGetEnumOpSetups", "IGetEnumOperations");
        return new { action, document, machineType = ReadMember(machine, "MachType"),
            setups = features.Length, operationSetups = operations.Length, features, operations,
            toolpathTime = ReadMember(machine, "ToolpathTime"), totalTime = ReadMember(machine, "ToolpathTotalTime"),
            backgroundToolpathOver = ReadMember(cw, "IsBackgroundProcessForGTPOver") };
    }

    public object DfmXpress(string action, string? document, string process, bool confirm)
    {
        const string id = "{55AD5940-7906-458D-897F-5508B2891DC5}";
        var file = Path.Combine(SwCompatibility.InstallDir, "DFMXpress", "dfmaddinu.dll");
        Need(action is "status" or "load" or "start" or "run" or "results" or "close", "支持 status/load/start/run/results/close。");
        if (action == "run") Need(confirm && Document(document ?? "") is IPartDoc, "原生检查需 confirm=true 和活动零件。");
        int? code = null;
        var engine = App.GetAddInObject(id);
        if (action is "load" or "run" && engine == null)
        {
            Need(File.Exists(file), "DFMXpress 未安装。");
            code = LoadOptionalAddIn(id, file);
            engine = App.GetAddInObject(id);
        }
        if (action is "run" or "results" or "close")
            return RunDfm(document ?? throw new ArgumentException("需要 document。"),
                engine ?? throw new InvalidOperationException("请先加载 DFMXpress。"), action, process, confirm);
        if (action == "start")
        {
            Need(Document(document ?? throw new ArgumentException("须指定 document。")) is IPartDoc, "请激活零件。");
            Dispatch(engine ?? throw new InvalidOperationException("未取得 DFMXpress 引擎。"), "StartDFMExpress");
        }
        return new { action, installed = File.Exists(file), loadCode = code, callback = engine != null,
            interactive = action == "start", analysisVerified = false };
    }
}
