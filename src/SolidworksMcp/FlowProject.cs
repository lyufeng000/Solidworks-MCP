using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

internal static partial class FlowNativeComBridge
{
    static bool FlowDoubleClose(double actual, double expected) =>
        Math.Abs(actual - expected) <= 1e-9 * Math.Max(1.0, Math.Max(Math.Abs(actual), Math.Abs(expected)));

    static Dictionary<int, object> IndexFlowParametersByType(
        IEnumerable<object> parameters,
        Func<object, int?> readType,
        string scopeLabel)
    {
        var map = new Dictionary<int, object>();
        foreach (var p in parameters)
        {
            int type = readType(p) ?? throw new InvalidOperationException($"{scopeLabel} 存在无效参数 Type。");
            if (!map.TryAdd(type, p))
                throw new InvalidOperationException($"{scopeLabel} 存在重复参数类型 {type}，无法唯一映射。");
        }
        return map;
    }

    public static object Project(ISldWorks app, IModelDoc2 doc, string action, string? name, string? source,
        string? template, string? uuid, string? feature, int? parameter, double? expected, double? value,
        FeatureRequest? request = null, string? outputPath = null, bool confirm = false,
        Func<string, string, int>? loadAddIn = null)
    {
        if (doc.GetType() is not (1 or 2)) // swDocPART=1, swDocASSEMBLY=2; reject swDocDRAWING=3
            throw new ArgumentException("Flow Simulation 仅支持零件（part）和装配体（assembly）文档，不支持工程图。");
        var rawFile = doc.GetPathName();
        if (action == "build-mesh")
        {
            CheckFlow(confirm, "生成网格需要 confirm=true，计算结果可能失效。");
            CheckFlow(!doc.GetSaveFlag(), "模型有待保存修改，生成网格前请先保存。");
        }
        int pid = app.GetProcessID();
        string config = doc.ConfigurationManager.ActiveConfiguration.Name;
        if (string.IsNullOrWhiteSpace(rawFile) || !File.Exists(rawFile) || action is not ("read" or "export") && doc.IsOpenedReadOnly())
            throw new ArgumentException("请使用已保存的模型，修改要求可写。");
        string file = Path.GetFullPath(rawFile);
        if (action is not ("read" or "set" or "clone" or "template" or "export" or "add" or "set-mesh" or "build-mesh" or "rebuild"))
            throw new ArgumentException("未知 Flow 工程操作。");
        if (action is "add" or "set-mesh" or "build-mesh" or "rebuild" or "export" && string.IsNullOrWhiteSpace(uuid))
            throw new ArgumentException("操作需要 uuid。");
        if (action is "clone" or "template" && (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("请指定有效的 projectName。");
        if (action == "set" && (string.IsNullOrEmpty(uuid) || string.IsNullOrEmpty(feature) || parameter == null ||
            value == null || expected == null || !double.IsFinite(value.Value) || !double.IsFinite(expected.Value)))
            throw new ArgumentException("set 需指定 uuid、feature、parameter、expected 和 value。");
        var rcws = new List<object>();
        object? nik = null;
        bool loaded = false;
        try
        {
            if (!TryEnsureAndAttachNikBaseApi(app, pid, rcws, out nik, out loaded, out var ia, out var error, loadAddIn) || ia == null)
                throw new InvalidOperationException($"Flow 附加失败。{error}");
            object Get(object obj, string key, params object[] args) => InvokeCom(obj, key, rcws, args)
                ?? throw new InvalidOperationException($"Flow 的 {key} 未返回对象。");
            IEnumerable<object> Members(object? enumerator) => FlowMembers(enumerator, rcws);
            object Current()
            {
                var md = Get(ia, "ActiveDocument");
                if (!Equals(Get(ia, "ProcessID"), pid) || !SwWorker.Same(doc, app.ActiveDoc) ||
                    Get(md, "GetPathName") is not string mdPath || string.IsNullOrWhiteSpace(mdPath) ||
                    !file.Equals(Path.GetFullPath(mdPath), StringComparison.OrdinalIgnoreCase) ||
                    !Equals(Get(Get(md, "ActiveConfiguration"), "Name"), config) ||
                    config != doc.ConfigurationManager.ActiveConfiguration.Name)
                    throw new InvalidOperationException("Flow 进程、文件或配置发生变化。");
                return md;
            }
            var md = Current();
            var configuration = Get(md, "ActiveConfiguration");
            if (action is "clone" or "template")
            {
                var existing = SwWorker.Items(InvokeCom(md, "GetProjectNames", rcws));
                if (existing.Any(n => name!.Equals(n as string, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("同名工程已存在。");
                if (action == "clone")
                {
                    var parent = Get(md, "GetActiveProject");
                    if (string.IsNullOrEmpty(source) || !Equals(Get(parent, "Name"), source)) throw new ArgumentException("source 须匹配活动工程。");
                    Get(Current(), "CloneProject", parent, config, name!, false);
                }
                else
                {
                    if (template == null || !Path.IsPathFullyQualified(template) || !File.Exists(template))
                        throw new ArgumentException("提供已存在的 Flow 模板绝对路径。");
                    string fullTemplate = Path.GetFullPath(template);
                    Get(Current(), "CreateProjectFromTemplate", fullTemplate, name!);
                }
                Get(configuration, "ActivateProject", name!, false);
            }
            var project = Get(Current(), "GetActiveProject");
            var actual = (string)Get(project, "Name");
            var identity = (string)Get(project, "UUID");
            if (string.IsNullOrEmpty(identity) || (name != null && actual != name) || (uuid != null && uuid != identity))
                throw new InvalidOperationException("Flow 活动工程名称或 UUID 不匹配。");
            var features = Members(InvokeCom(project, "EnumFeatures", rcws)).ToArray();
            object? Find(object f, string type) => TryInvoke(f, "GetInterface", rcws, type);
            IEnumerable<object> ParametersOf(object f)
            {
                var p = Find(f, "IParametrizedFeature");
                return p != null && InvokeCom(p, "EnumParameters", rcws) is { } e ? Members(e) : [];
            }
            void CheckIdentity() => CheckFlow(Equals(Get(Get(Current(), "GetActiveProject"), "UUID"), identity), "工程已变更。");
            if (action == "export") return FlowExport(project, outputPath, actual, identity, rcws);
            if (action == "add")
            {
                CheckFlow(!string.IsNullOrWhiteSpace(feature) && feature.Length <= 100 &&
                    feature.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                    !features.Any(f => string.Equals(Get(f, "Name") as string, feature, StringComparison.OrdinalIgnoreCase)),
                    "请指定唯一且有效的特征名。");
                AddSurfaceFeature(project, feature!, request!, value, rcws, ParametersOf, CheckIdentity);
                features = Members(InvokeCom(project, "EnumFeatures", rcws)).ToArray();
            }
            if (action == "rebuild")
            {
                CheckFlow(confirm, "重置计算域和网格需 confirm=true。");
                CheckIdentity();
                // Reset for a changed geometry, without changing the engineering database.
                if (Get(Current(), "Rebuild", true, true, true, false, false) is not true)
                    throw new InvalidOperationException("Flow 工程重建失败。" + TryInvoke(project, "GetLastRebuildError", rcws));
                CheckIdentity();
                features = Members(InvokeCom(project, "EnumFeatures", rcws)).ToArray();
            }
            if (action == "build-mesh")
            {
                CheckIdentity();
                if (Get(project, "CreateMesh2", true, false) is not true)
                    throw new InvalidOperationException("Flow 未确认生成网格。" + TryInvoke(project, "GetLastRebuildError", rcws));
                CheckIdentity();
            }
            var mesh = IndexFlowParametersByType(
                ParametersOf(Get(project, "GlobalMeshSettings")),
                p => TryToInt32(Get(p, "Type")),
                "Flow 全局网格设置");
            double? updated = null;
            if (action == "set-mesh")
            {
                CheckFlow(confirm && parameter is 7 or 8 && expected.HasValue && double.IsFinite(expected.Value) &&
                    value > 0 && double.IsFinite(value.Value), "需要 confirm=true、parameter=7 或 8、原值 expected 和正的 value。");
                bool level = parameter == 7;
                if (level) CheckFlow(value <= 7 && value == Math.Truncate(value!.Value), "全局网格等级须为 1..7 的整数。");
                if (!mesh.TryGetValue(parameter!.Value, out var p))
                    throw new InvalidOperationException($"Flow 全局网格设置缺少参数类型 {parameter.Value}。");
                double? ReadMeshParameter()
                {
                    if (level) return TryToInt32(Get(p, "LongValue"));
                    var read = TryReadConstant(p);
                    return read.Success ? read.Value : null;
                }
                var priorMeshVal = ReadMeshParameter();
                if (priorMeshVal is not double priorVal || !(level ? priorVal == expected.Value : FlowDoubleClose(priorVal, expected.Value)))
                    throw new InvalidOperationException("网格参数原值已变化。");
                CheckIdentity();
                var status = level ? Get(p, "SetLongValue", (int)value!.Value) : Get(p, "SetValue", value!.Value);
                updated = ReadMeshParameter();
                bool meshOk = TryToInt32(status) == 0 && updated.HasValue
                    && (level ? updated.Value == value!.Value : FlowDoubleClose(updated.Value, value!.Value));
                if (!meshOk)
                {
                    string rollbackNote = "未尝试回滚";
                    try
                    {
                        var rbStatus = level ? Get(p, "SetLongValue", (int)priorVal) : Get(p, "SetValue", priorVal);
                        var rbRead = ReadMeshParameter();
                        bool rbOk = TryToInt32(rbStatus) == 0 && rbRead.HasValue
                            && (level ? rbRead.Value == priorVal : FlowDoubleClose(rbRead.Value, priorVal));
                        rollbackNote = rbOk ? "已恢复原值" : $"回滚未确认（status={rbStatus}, readback={rbRead}）";
                    }
                    catch (Exception rbEx)
                    {
                        rollbackNote = $"回滚异常：{rbEx.Message}";
                    }
                    throw new InvalidOperationException($"Flow 网格参数写入未确认，状态 {status}，回读 {updated}（{rollbackNote}）。");
                }
            }
            if (action == "set")
            {
                var matchedFeatures = features.Where(f => Equals(Get(f, "Name"), feature)).ToArray();
                CheckFlow(matchedFeatures.Length == 1,
                    matchedFeatures.Length == 0
                        ? $"未在 Flow 工程 \"{actual}\" 中找到特征 \"{feature}\"。"
                        : $"Flow 工程 \"{actual}\" 中存在 {matchedFeatures.Length} 个同名特征 \"{feature}\"，无法唯一写入。");
                var target = matchedFeatures[0];
                if (TryToInt32(Get(target, "Type")) != 2) throw new ArgumentException("仅允许写入边界条件常量。");
                var matchedParams = ParametersOf(target).Where(p => TryToInt32(Get(p, "Type")) == parameter).ToArray();
                CheckFlow(matchedParams.Length == 1,
                    matchedParams.Length == 0
                        ? $"边界条件 \"{feature}\" 不包含参数类型 {parameter}。"
                        : $"边界条件 \"{feature}\" 包含 {matchedParams.Length} 个重复参数类型 {parameter}，无法唯一写入。");
                var param = matchedParams[0];
                var old = TryReadConstant(param);
                if (!old.Success || !FlowDoubleClose(old.Value, expected!.Value) || TryToInt32(Get(param, "DependencyType")) != 1 ||
                    !Equals(Get(Get(Current(), "GetActiveProject"), "UUID"), uuid))
                    throw new InvalidOperationException("边界条件、工程或原值已变化，未写入。");
                var status = Get(param, "SetValue", value!.Value);
                var statusCode = TryToInt32(status);
                var check = statusCode == 0 ? TryReadConstant(param) : default;
                if (statusCode != 0 || !check.Success || !FlowDoubleClose(check.Value, value!.Value))
                {
                    string rollbackNote = "未尝试回滚";
                    try
                    {
                        var rbStatus = Get(param, "SetValue", old.Value);
                        var rbRead = TryReadConstant(param);
                        bool rbOk = TryToInt32(rbStatus) == 0 && rbRead.Success && FlowDoubleClose(rbRead.Value, old.Value);
                        rollbackNote = rbOk ? "已恢复原值" : $"回滚未确认（status={rbStatus}）";
                    }
                    catch (Exception rbEx)
                    {
                        rollbackNote = $"回滚异常：{rbEx.Message}";
                    }
                    if (statusCode != 0)
                        throw new InvalidOperationException($"Flow SetValue 返回 {status}（{rollbackNote}）。");
                    throw new InvalidOperationException($"边界条件写入后未通过回读（期望 {value.Value}，实读 {(check.Success ? check.Value.ToString() : "失败")}，{rollbackNote}）。");
                }
                updated = check.Value;
            }
            var result = features.Select(f => {
                var goal = TryToInt32(Get(f, "Type")) is 12 or 13 ? Find(f, "IParameterGoal") : null;
                return new {
                    name = Get(f, "Name"), type = Get(f, "Type"),
                    references = Find(f, "ITopologyBasedFeature") is { } topology
                        ? SwWorker.Items(TryInvoke(topology, "GetReferencesNames", rcws)) : null,
                    goal = goal == null ? null : new { parameter = Get(goal, "Parameter"), aggregation = Get(goal, "ValueToCalculate") },
                    parameters = ParametersOf(f).Select(p => {
                        int type = Convert.ToInt32(Get(p, "Type"));
                        var dependency = TryToInt32(Get(p, "DependencyType"));
                        bool integer = type is 41 or 67 or 68 or 69;
                        var read = dependency == 1 && !integer ? TryReadConstant(p) : default;
                        double? scalar = integer && dependency == 1 ? TryToInt32(TryInvoke(p, "LongValue", rcws))
                            : read.Success ? read.Value : null;
                        return new { type, dependency, value = scalar, read.Status, read.Reason };
                    }).ToArray()
                };
            }).ToArray();
            var files = TryInvoke(project, "ProjectFiles", rcws);
            var fld = files == null ? null : TryInvoke(files, "FLDFile", rcws) as string;
            var domain = ParametersOf(Get(project, "ComputationalDomainSettings")).Select(p => {
                var v = TryReadConstant(p);
                return new { type = Get(p, "Type"), valueM = v.Success ? (double?)v.Value : null };
            }).ToArray();
            var gap = mesh.TryGetValue(8, out var gp) ? TryReadConstant(gp) : default;
            CheckIdentity();
            return new { action, engine = "solidworks_flow_simulation", projectName = actual, uuid = identity, configuration = config,
                mesh = new { level = mesh.TryGetValue(7, out var levelParam) ? TryToInt32(TryInvoke(levelParam, "LongValue", rcws)) : null,
                    gapM = gap.Success ? (double?)gap.Value : null, buildAccepted = action == "build-mesh" },
                domain, resultFile = fld, resultFileExists = File.Exists(fld), features = result, updated, saved = false, solved = false };
        }
        finally { CleanupNativeSession(null, false, null, false, nik, loaded, rcws); }
    }
}
