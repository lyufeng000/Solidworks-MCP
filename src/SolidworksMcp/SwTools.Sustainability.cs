using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_sustainability"), Description("SOLIDWORKS Sustainability 生命周期环保影响评估（LCA）：action=\"probe\" 探测 Sustainability（swGreenU.dll / GaBi LCA 引擎）与本地 materials process.dat 环境数据库状态；action=\"status\" 读取活动文档表面积、质量、材料及 Sustainability 插件就绪状态（Xpress 态保持 ready=false 但指明 nativeEngineReady=true）；action=\"analyze\" 当完整 Sustainability 插件许可可用时调用原生 GaBi API（engine=\"sustainability_addin\"），否则当 requireAddIn=false 时自动启用基于真实 B-rep 质量/表面积、.sldmat 材质（含 matid 中英文映射）与 SOLIDWORKS materials process.dat 工艺清单的内置 LCA 引擎（engine=\"lca_native\"），结合制造区域/工艺、涂装、运输里程（trainKm/truckKm/boatKm/planeKm）、使用寿命与报废回收比例，计算四大指标（carbonFootprintKgCo2e、totalEnergyMj、airAcidificationKgSo2e、waterEutrophicationKgPo4e）分阶段拆解、等体积替代材料减排对比及报告导出。reportPath 必须位于已有目录且文件不能存在。内置引擎支持 json/csv/xlsx/xml/gabi/docx/md。requireAddIn=true 仅支持原生 docx/xlsx/gabi。")]
    public Task<CallToolResult> Sustainability(
        string document = "session",
        string action = "analyze",
        string? materialName = null,
        string? materialClass = null,
        string? materialLibrary = null,
        double? recycledContentPercent = null,
        string[]? components = null,
        string? manufacturingRegion = null,
        string? manufacturingProcess = null,
        string? paint = null,
        string? useRegion = null,
        double? durationOfUse = null,
        string? durationUnit = null,
        JsonElement? transportation = null,
        JsonElement? endOfLife = null,
        string? reportPath = null,
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(w => w.SustainabilityAnalyze(
            document,
            action,
            materialName,
            materialClass,
            materialLibrary,
            recycledContentPercent,
            components,
            manufacturingRegion,
            manufacturingProcess,
            paint,
            useRegion,
            durationOfUse,
            durationUnit,
            transportation ?? default,
            endOfLife ?? default,
            reportPath,
            requireAddIn), ct, quietEvents: string.Equals(action?.Trim(), "analyze", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(action));
}
