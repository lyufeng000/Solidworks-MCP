namespace SolidworksMcp;

// Descriptive only. Revisit these lists when a new SW 2026 verification run is accepted.
// Tool coverage does not imply that all of a tool's actions have been verified.
internal static class ExperimentalFeatures
{
    const string EvidenceCommit = "64b6c79f390d8b01ed7e53eddef23042d009c66b";

    static readonly string[] ExperimentalTools = ["sw_sustainability"];

    static readonly Dictionary<string, string[]> PendingActions = new()
    {
        ["sw_addins"] = ["cam", "simulation", "pause_cam"],
        ["sw_drawing"] = ["auto_probe", "auto_generate"],
        ["sw_inspection_project"] = ["add"],
        ["sw_motion_setup"] = ["create", "configure", "activate", "delete", "delete_feature"],
        ["sw_routing"] = ["extend"],
        ["sw_scanto3d"] = ["surface"],
        ["sw_featureworks"] = ["reconstruct"],
        ["sw_tolanalyst_study"] = ActionSupport.Actions["sw_tolanalyst_study"].Implemented
            .Where(a=>a is "map" or "solve").ToArray(),
        ["sw_dfmxpress"] = ["drill"],
        ["sw_plastics_study"] = ["preflight", "batch"],
    };

    static readonly Dictionary<string, string> PendingScenarios = new()
    {
        ["sw_plastics_study"] = "results 读取已完成的原厂算例文件"
    };

    internal static object Catalog { get; } = new
    {
        evidenceCommit = EvidenceCommit,
        tools = ExperimentalTools,
        pendingTools = Array.Empty<string>(), // Preserve the field for existing clients.
        pendingActions = PendingActions,
        pendingScenarios = PendingScenarios,
        notImplementedActions = ActionSupport.Actions.Where(x => x.Value.NotImplemented.Length > 0).ToDictionary(x => x.Key, x => x.Value.NotImplemented)
    };

    // Descriptions are portable. Current Document Manager readiness comes from the process environment.
    internal static string StatusLabel(string name)
    {
        if (name == "sw_docmgr") return "【缺少独立 API 许可时不可用】";
        return ExperimentalTools.Contains(name) ? "【实验性】" : "";
    }

    internal static string Label(string name)
    {
        var notes = new List<string>();
        if (PendingActions.TryGetValue(name, out var actions))
            notes.Add(string.Join("/", actions) + " 待复验");
        if (PendingScenarios.TryGetValue(name, out var scenario))
            notes.Add(scenario + "待复验");
        if (ActionSupport.Actions.TryGetValue(name, out var scope) && scope.NotImplemented.Length > 0)
            notes.Add(string.Join("/", scope.NotImplemented) + " 未实现");
        return notes.Count == 0 ? StatusLabel(name) : "【实验性范围 · " + string.Join("，", notes) + "】";
    }
}
