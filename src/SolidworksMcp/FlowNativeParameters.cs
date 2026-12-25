using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

internal static partial class FlowNativeComBridge
{
    // nikParametersTypes_e, restricted to GlobalInitialConditions. These IDs are
    // not the fwFPAR codes used to query a result field.
    private static readonly Dictionary<int, string> InitialFields = new()
    {
        [9] = "referencePressurePa", [10] = "referenceTemperatureK",
        [11] = "velocityX", [12] = "velocityY", [13] = "velocityZ", [94] = "solidTemperatureK"
    };

    private static double ReadConstant(object parameter)
    {
        var args = new object[] { double.NaN };
        var modifier = new ParameterModifier(1);
        modifier[0] = true;
        var status = parameter.GetType().InvokeMember("GetValue", BindingFlags.InvokeMethod,
            null, parameter, args, [modifier], CultureInfo.InvariantCulture, null);
        if (status is not 0 || args[0] is not double value || !double.IsFinite(value))
            throw new InvalidOperationException($"Flow GetValue 失败，状态 {status}。");
        return value;
    }

    internal static object Parameters(ISldWorks app, IModelDoc2 doc, string? name, JsonElement? request)
    {
        var path = doc.GetPathName();
        if (string.IsNullOrWhiteSpace(path) || !SwWorker.Same(app.ActiveDoc, doc))
            throw new InvalidOperationException("需要已保存的活动文档。");
        int pid = app.GetProcessID();
        string configuration = doc.ConfigurationManager.ActiveConfiguration.Name;
        var rcws = new List<object>();
        object? nik = null;
        bool loaded = false;
        try
        {
            if (!TryAttachNikBaseApi(app, pid, rcws, out nik, out loaded, out var ia, out var error) || ia == null)
                throw new InvalidOperationException($"Flow Simulation 附加失败。{error}");
            object Get(object target, string member, params object[] args) =>
                TryInvoke(target, member, rcws, args) ?? throw new InvalidOperationException($"无法读取 Flow {member}。");
            object ActiveProject()
            {
                if (!Equals(Get(ia, "ProcessID"), pid) || !SwWorker.Same(app.ActiveDoc, doc) ||
                    doc.ConfigurationManager.ActiveConfiguration.Name != configuration ||
                    !string.Equals(doc.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("SOLIDWORKS 进程、活动文档或配置已变化。");
                var md = Get(ia, "ActiveDocument");
                if (Get(md, "GetPathName") is not string full ||
                    !string.Equals(Path.GetFullPath(full), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                    !Equals(Get(Get(md, "ActiveConfiguration"), "Name"), configuration))
                    throw new InvalidOperationException("Flow 文档或配置不匹配。");
                return Get(md, "GetActiveProject");
            }
            var project = ActiveProject();
            var projectName = (string)Get(project, "Name");
            var uuid = (string)Get(project, "UUID");
            if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(projectName) ||
                ((name != null || request.HasValue) && name != projectName))
                throw new InvalidOperationException("Flow 工程名或 UUID 不匹配。");
            void CheckTarget()
            {
                var active = ActiveProject();
                if (!Equals(Get(active, "Name"), projectName) || !Equals(Get(active, "UUID"), uuid))
                    throw new InvalidOperationException("活动 Flow 工程已变化。");
            }

            var settings = new Dictionary<string, NativeSettings.Setting>();
            void Flag(string key, string property)
            {
                settings.Add(key, new(() => (bool)Get(project, property), value =>
                    project.GetType().InvokeMember(property, BindingFlags.SetProperty, null,
                        project, [value], CultureInfo.InvariantCulture)));
            }
            Flag("heatConduction", "EnableHeatTransferInSolids");
            Flag("radiation", "EnableRadiation");
            Flag("gravity", "EnableGravitation");

            var initial = Get(project, "GlobalInitialConditions");
            var feature = Get(initial, "GetInterface", "IParametrizedFeature");
            var items = Get(feature, "EnumParameters");
            var seen = new HashSet<int>();
            for (int i = 0; ; i++)
            {
                if (i >= 512) throw new InvalidOperationException("Flow 初始条件枚举未终止。");
                var parameter = items.GetType().InvokeMember("Next", BindingFlags.InvokeMethod, null, items, null);
                if (parameter == null) break;
                if (Marshal.IsComObject(parameter)) rcws.Add(parameter);
                int type = (int)Get(parameter, "Type");
                if (!InitialFields.TryGetValue(type, out var key)) continue;
                if (!seen.Add(type)) { settings.Remove(key); continue; }
                if (Get(parameter, "DependencyType") is not 1) continue; // nikParameterDependencyTypes_Constant
                settings.Add(key, new(() =>
                {
                    if (Get(parameter, "DependencyType") is not 1 || !Equals(Get(parameter, "Type"), type))
                        throw new InvalidOperationException($"{key} 不再是同一常量。");
                    return ReadConstant(parameter);
                }, value =>
                {
                    var status = parameter.GetType().InvokeMember("SetValue", BindingFlags.InvokeMethod, null,
                        parameter, [value], CultureInfo.InvariantCulture);
                    if (status is not 0)
                        throw new InvalidOperationException($"Flow SetValue({key}) 失败，状态 {status}。");
                }));
            }

            Dictionary<string, object> values;
            if (request is JsonElement patch)
            {
                var args = NativeSettings.Fields(patch, "uuid", "configuration", "changes");
                if (args["uuid"].GetString() != uuid || args["configuration"].GetString() != configuration)
                    throw new InvalidOperationException("工程 UUID 或配置与读取时不符。");
                values = NativeSettings.Apply(settings, args["changes"], CheckTarget);
            }
            else
            {
                values = settings.ToDictionary(p => p.Key, p => p.Value.Read());
                CheckTarget();
            }
            return new { pid, path, configuration, projectName, uuid, values, verified = true,
                synchronized = request.HasValue, saved = false, solved = false };
        }
        finally { CleanupNativeSession(null, false, null, false, null, nik, loaded, rcws); }
    }
}
