using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_costing"), Description("SOLIDWORKS Costing 制造与加工成本分析：支持探测本机可用成本模板与插件状态（action=templates）、执行成本核算（action=analyze）及读取已有核算结果（action=status）。支持 auto/machining/machined_plate/sheet_metal/plastic/casting/printing_3d/3d_print/structural/weldment 制造工艺、模板路径 templatePath、材料类别与牌号（materialClass/materialName）、批量与生产总数（lotSize/totalQuantity）、毛坯/坯料类型（block/plate/cylinder/custom/bounding_box/flat_pattern/custom_size/custom_area）、费率 shopRate、模具费 moldCost、周期 cycleTimeSec、3D打印填充率 percentInfill 及加价比例 markupPercent/markupType。优先调用原生 ICostManager 插件；当本机未安装 Costing 插件且 requireAddIn=false（默认）时自动启用内置 B-rep 几何与材料数据库成本计算引擎（engine=\"brep_costing\"），传 requireAddIn=true 可强制要求原生插件。")]
    public Task<CallToolResult> Costing(
        string? document = null,
        string action = "analyze",
        string method = "auto",
        string? templatePath = null,
        string? materialClass = null,
        string? materialName = null,
        int? lotSize = null,
        int? totalQuantity = null,
        string? stockType = null,
        string? bodyName = null,
        double? customCostOverride = null,
        double? markupPercent = null,
        string markupType = "total",
        double? shopRate = null,
        double? moldCost = null,
        double? cycleTimeSec = null,
        double? percentInfill = null,
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(
            w => w.Costing(
                document,
                action,
                method,
                templatePath,
                materialClass,
                materialName,
                lotSize,
                totalQuantity,
                stockType,
                bodyName,
                customCostOverride,
                markupPercent,
                markupType,
                shopRate,
                moldCost,
                cycleTimeSec,
                percentInfill,
                requireAddIn),
            ct,
            quietEvents: string.Equals(action?.Trim(), "analyze", StringComparison.OrdinalIgnoreCase));
}
