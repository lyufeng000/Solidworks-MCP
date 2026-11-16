using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_design_checker"), Description("SOLIDWORKS Design Checker 标准合规检查：action=\"standards\" 返回内置工程检查标准清单（ISO/GB/ANSI/可制造性检查）并探测本机 Design Checker 插件及 .swstd 标准文件（document 可传 \"session\"）；action=\"check\" 当原生 Design Checker 插件可用时调用 dsgnchku.dll 执行 RunDesignCheck5（engine=\"design_checker_addin\"），否则当 requireAddIn=false 时自动启用内置 B-rep/文档/工程图规范引擎（engine=\"native_standards\"）对活动零件/装配体/工程图逐项核查（单位制、材料与质量属性、草图约束、特征错误/压缩、自定义属性、B-rep 几何 Check3、装配体欠定义/报错组件、工程图视图/比例/尺寸/投影角），支持输出 xml/json 检查报告（reportDir/reportFormat）及安全 autoCorrect，返回 Critical/High/Medium/Low 统计、failedCheckCount/failedItemCount 与修复建议；requireAddIn=true 时强制要求原生插件。")]
    public Task<CallToolResult> DesignChecker(
        string document = "session",
        string action = "check",
        string? standardFile = null,
        string? reportDir = null,
        bool autoCorrect = false,
        bool addToDesignBinder = false,
        bool overwriteReport = true,
        string reportFormat = "xml",
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(w => w.DesignCheckerRun(
            document,
            action,
            standardFile,
            reportDir,
            autoCorrect,
            addToDesignBinder,
            overwriteReport,
            reportFormat,
            requireAddIn), ct, quietEvents: action != "standards");
}
