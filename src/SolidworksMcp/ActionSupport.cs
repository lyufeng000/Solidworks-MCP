using System.Text.Json.Nodes;

namespace SolidworksMcp;

// Check before entering the COM queue, changing sound preferences or starting a batch undo group.
internal static class ActionSupport
{
    internal const string ErrorCode = "FEATURE_NOT_IMPLEMENTED";

    internal sealed record Scope(string[] Implemented, string[] NotImplemented, string Detail);
    internal static readonly IReadOnlyDictionary<string, Scope> Actions =
        new Dictionary<string, Scope>(StringComparer.OrdinalIgnoreCase)
        {
            ["sw_plastics_study"] = new(["load", "read", "results", "preflight"], ["prepare", "mesh", "run", "finish"],
                "加载插件、读取和预检已有算例，不提交求解。sw_plastics 提供独立估算。"),
            ["sw_tolanalyst_study"] = new(["load", "read", "map"], ["solve"],
                "可映射 DimXpert 特征及装配投影，不能枚举或求解原厂研究。sw_tolanalyst 提供独立公差链计算。"),
            ["sw_dfmxpress"] = new(["status", "load", "drill"], ["start", "run", "results", "close"],
                "可加载插件，drill 独立核查孔径与本机深径比规则。sw_dfm_check 提供独立规则检查。"),
            ["sw_featureworks"] = new(["read", "reconstruct"], ["recognize"],
                "read 读取现有特征，reconstruct 独立重建轴向拉伸、台阶、盲孔及矩形截面边缘特征。没有执行 FeatureWorks 自动识别。"),
            ["sw_scanto3d"] = new(["load", "file", "import", "read", "export", "mesh", "fit", "surface"], [],
                "fit 拟合规则几何，surface 以 SOLIDWORKS 建模接口创建矩形双三次 B 样条曲面，支持规则采样网格自动分区，不执行交互向导。")
        };

    internal static JsonObject? Rejection(string tool, string? action)
    {
        if (!Actions.TryGetValue(tool, out var scope) || action == null) return null;
        var name = action.Trim().ToLowerInvariant();
        if (!scope.NotImplemented.Contains(name)) return null;
        return new JsonObject
        {
            ["ok"] = false, ["errorCode"] = ErrorCode, ["tool"] = tool, ["action"] = name,
            ["error"] = $"{tool}.{name} 未实现。{scope.Detail}", ["sideEffects"] = false
        };
    }

    internal static JsonObject? ApiRejection(string? interfaceName, string? member)
    {
        if (interfaceName == null || member == null || !ApiInvocationPolicy.Blocked(interfaceName, member))
            return null;
        return new JsonObject
        {
            ["ok"] = false, ["errorCode"] = "API_MEMBER_BLOCKED", ["tool"] = "sw_api_invoke",
            ["interfaceName"] = interfaceName, ["member"] = member, ["error"] = ApiInvocationPolicy.Reason,
            ["sideEffects"] = false
        };
    }

    internal static JsonObject? CheckArguments(string tool, JsonObject args)
    {
        string? Read(string key)
        {
            foreach (var pair in args)
                if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    pair.Value is JsonValue v && v.TryGetValue<string>(out var value))
                    return value;
            return null;
        }
        if (tool.Equals("sw_api_invoke", StringComparison.OrdinalIgnoreCase))
            return ApiRejection(Read("interfaceName"), Read("member"));
        return Actions.ContainsKey(tool) ? Rejection(tool, Read("action")) : null;
    }
}
