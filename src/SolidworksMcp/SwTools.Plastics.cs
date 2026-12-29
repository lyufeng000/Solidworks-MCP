using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_plastics_study"), Description("原厂 SOLIDWORKS Plastics。已保存零件用 load 加载插件，read 查看当前配置对应的算例、网格与材料，results 读取已有文件（stages=fp/fpw/cfpw）。preflight 预检已绑定算例的 PG3 体网格、材料、工艺字段和边界记录，返回 inputSha256，可传同名参数复核，不提交求解。read/results/preflight 可用本地 .sldprt 绝对路径 path 和配置名 configuration 替代 document 离线读取，需 .sync 绑定，文件不会被修改。检查 bound 和 completed，verifiedThisRun 始终为 false。batch 传入 jobs 数组（1..32 项，每项 path、configuration，可选 stages 和 inputSha256）预检多工况。传回批次 inputSha256、新 outputDirectory 和 confirm=true 可生成独立 BatchSW 任务与输入文件，不修改全局队列或执行求解。prepare、mesh、run、finish 未实现，返回 FEATURE_NOT_IMPLEMENTED。独立工程估算请用 sw_plastics。")]
    public Task<CallToolResult> PlasticsStudy(string document = "", string action = "read", string stages = "cfpw",
        string? gate = null, string? channel = null, string polymer = "ABS / Generic ABS", string mold = "Steel - P20",
        bool reverse = false, string? inputSha256 = null, bool confirm = false, string? path = null,
        string? configuration = null,
        [Description("仅 batch。JSON 数组，每项需要 path 和 configuration，可选 stages=fp/fpw/cfpw 与单项 inputSha256。")]
        System.Text.Json.JsonElement? jobs = null,
        [Description("仅 batch。已有本地父目录下的新目录，需批次 inputSha256 和 confirm=true。省略时只做预检。")]
        string? outputDirectory = null,
        CancellationToken ct = default)
    {
        if (action == "batch" || jobs.HasValue || outputDirectory != null)
        {
            if (ActionSupport.Rejection("sw_plastics_study", action) is { } denied)
                return Reject(denied, nameof(PlasticsStudy));
            return Do(_ => SwWorker.PlasticsBatch(document, action, path, configuration, stages, jobs,
                inputSha256, outputDirectory, confirm), ct, outsideComQueue: true);
        }
        if (path != null || configuration != null)
        {
            if (ActionSupport.Rejection("sw_plastics_study", action) is { } rejected)
                return Reject(rejected, nameof(PlasticsStudy));
            return Do(_ => SwWorker.PlasticsFileStudy(document, action, stages, path, configuration, inputSha256), ct, outsideComQueue: true);
        }
        return DoAction("sw_plastics_study", action, w => w.PlasticsStudy(document, action, stages, inputSha256), ct, quietEvents: action == "load");
    }

    [McpServerTool(Name = "sw_plastics"), Description("SOLIDWORKS Plastics 注塑成型仿真与聚合物材料物性工具：支持探测本机安装/COM/求解器与加载项状态（action=probe）、检索并读取 Standard\\File.MAL / MB 材料库并精确将 CGS 单位换算为 SI 单位（action=materials），以及执行注塑填充/保压/冷却/翘曲全流程或单阶段分析（action=analyze/fill/pack/cool/warp）。使用 Cross-WLF / Hele-Shaw 等方法进行内置工程估算。无法核验原生材料、浇口和工艺参数时拒绝 requireAddIn=true，已有原厂结果请用 sw_plastics_study 读取。")]
    public Task<CallToolResult> Plastics(
        [Description("目标文档句柄（action=probe 或 materials 时可传空或 'session'；analyze/fill/pack/cool/warp 时传 IModelDoc2 句柄，省略则尝试当前活动文档）。")] string? document = null,
        [Description("操作类型：analyze（默认，执行指定注塑阶段）、fill（仅填充）、pack（仅保压）、cool（仅冷却）、warp（仅翘曲）、materials（检索并读取 File.MAL 与聚合物库 SI 物性）、probe（探测本机 SOLIDWORKS Plastics 安装、COM、求解器与加载项状态）。")] string action = "analyze",
        [Description("分析阶段列表（逗号分隔，支持 fill/pack/cool/warp/all，默认 'fill,pack,cool,warp'；当 action 为单个阶段名时自动锁定该阶段）。")] string? stages = null,
        [Description("材料搜索关键字（用于 action=materials，如 'ABS'、'Asahi'、'PP'、'PA66'、'PC'、'Water'、'420SS'；为空返回全部匹配列表）。")] string? materialQuery = null,
        [Description("材料类别过滤（仅 action=materials 生效）：all（默认）、polymer、mold、coolant。")] string materialCategory = "all",
        [Description("可选自定义 .MAL 材料文件绝对路径；提供时优先读取并按 CGS->SI 规则换算其中的材料数据。")] string? malPath = null,
        [Description("注塑聚合物牌号或族名（默认优先匹配 Standard\\File.MAL 中的 'ABS' / Generic ABS，也支持内置工程塑料库）。")] string? materialName = null,
        [Description("熔体温度（°C）；省略时采用材料推荐 Melt_Temp。")] double? meltTempC = null,
        [Description("模具/模壁温度（°C）；省略时采用材料推荐 Mold_Temp。")] double? moldTempC = null,
        [Description("顶出温度（°C）；省略时采用材料推荐 Eject_Temp。")] double? ejectTempC = null,
        [Description("冷却液温度（°C，默认 25 °C）。")] double? coolantTempC = null,
        [Description("充填时间（s）；省略时由腔体体积、实测壁厚与剪切窗口自动计算。")] double? fillTimeSec = null,
        [Description("保压时间（s）；省略时根据壁厚冻结时间自动估算。")] double? packTimeSec = null,
        [Description("保压压力（MPa）；省略时默认取充填峰值注射压力的 80%。")] double? packPressureMPa = null,
        [Description("注塑机最大允许注射压力（MPa，默认 180 MPa）。")] double maxInjectionPressureMPa = 180.0,
        [Description("浇口坐标 [x, y, z]（mm，模型坐标系）；省略时自动取最大壁面质心附近作为建议浇口。")] double[]? gateLocationMm = null,
        [Description("开模/合模方向向量 [dx, dy, dz]；省略时自动取包围盒最短跨度主轴方向。")] double[]? moldOpeningDirection = null,
        [Description("手动覆盖名义壁厚（mm）；省略时通过 B-rep 双向射线法（RayIntersections）实测名义/最小/最大壁厚。")] double? wallThicknessMm = null,
        [Description("流道总长度（mm，默认 0 表示直接浇口）。")] double runnerLengthMm = 0.0,
        [Description("流道等效直径（mm，默认 6.0 mm；仅 runnerLengthMm > 0 时计入压降）。")] double runnerDiameterMm = 6.0,
        [Description("指定多实体零件中参与分析的目标实体句柄（可选）。")] string? bodyHandle = null,
        [Description("materials 查询最大返回条数（默认 20）。")] int limit = 20,
        [Description("是否强制要求原生 SOLIDWORKS Plastics (SimpoePlastics / SimpoeWrapper) 求解；默认 false。")] bool requireAddIn = false,
        [Description("仅原生工艺文件操作。prc_read 传 {source}，prc_sync 传 {source,output,sha256,section,changes:{编号:{expected,value}}}。绝对 .PRC 路径、从 0 开始的工艺段、原始单位。仅创建新副本并回读，不加载算例。")] System.Text.Json.JsonElement? nativeParameters = null,
        CancellationToken ct = default)
    {
        var op = action.Trim().ToLowerInvariant();
        if (op is "prc_read" or "prc_sync" || nativeParameters.HasValue)
            return Do(_ => PlasticsProcessFile.Execute(op, nativeParameters, requireAddIn), ct, outsideComQueue: true);
        bool quiet = !action.Equals("probe", StringComparison.OrdinalIgnoreCase)
                  && !action.Equals("materials", StringComparison.OrdinalIgnoreCase);
        return Do(
            w => w.PlasticsRun(
                document,
                action,
                stages,
                materialQuery,
                materialCategory,
                malPath,
                materialName,
                meltTempC,
                moldTempC,
                ejectTempC,
                coolantTempC,
                fillTimeSec,
                packTimeSec,
                packPressureMPa,
                maxInjectionPressureMPa,
                gateLocationMm,
                moldOpeningDirection,
                wallThicknessMm,
                runnerLengthMm,
                runnerDiameterMm,
                bodyHandle,
                limit,
                requireAddIn),
            ct,
            quietEvents: quiet);
    }
}
