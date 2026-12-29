using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_dimxpert"), Description("DimXpert 智能公差与基准管理（需 SolidWorks.Interop.swdimxpert.dll）：action 支持 inspect/list（检视方案、特征、基准、尺寸公差、几何公差、块公差，默认）、auto_scheme（自动生成 DimXpert 公差方案，partType=prismatic|turned、toleranceType=geometric|plus_minus、patternType=linear|polar）、insert_datum（创建基准特征）、insert_size（创建尺寸公差）、insert_location（创建定位尺寸）、insert_basic（创建基本尺寸）、insert_angle（创建角度尺寸）、insert_pattern（创建阵列公差）、insert_gtol（创建形位公差，gtolType=position|perpendicularity|parallelism|flatness|straightness|circularity|cylindricity|surface_profile|line_profile|angularity|symmetry|concentricity|circular_runout|total_runout）、delete_all/clear（清理当前配置全部 DimXpert 公差）、show_tolerance_status（显示/隐藏公差状态着色）、import_scheme（导入公差方案）、configure_schema（设置方案名称/描述/树显示方式）。长度参数以 mm 为单位，内部自动换算 SOLIDWORKS SI（m/rad）。")]
    public Task<CallToolResult> DimXpert(
        string document = "active",
        string action = "inspect",
        string? configuration = null,
        bool? createSchema = null,
        string[]? entities = null,
        string[]? datumEntities = null,
        string? partType = null,
        string? toleranceType = null,
        string? patternType = null,
        int? polarPatternHoleCount = null,
        bool scopeAllFeature = true,
        string[]? featureFilters = null,
        string[]? featureSelector = null,
        string? dimensionPosition = null,
        string? dimensionPosition2 = null,
        double? datumLengthMm = null,
        double[]? textPositionMm = null,
        string? datumIdentifier = null,
        string? gtolType = null,
        double? toleranceMm = null,
        bool? diameterZone = null,
        string? materialCondition = null,
        string[]? datums = null,
        bool findAll = true,
        bool? showToleranceStatus = null,
        string? importFilename = null,
        string? importConfiguration = null,
        string? schemaName = null,
        string? schemaDescription = null,
        string? schemaComment = null,
        string? treeDisplay = null,
        CancellationToken ct = default) =>
        Do(w => w.DimXpertRun(
            document,
            action,
            configuration,
            createSchema,
            entities,
            datumEntities,
            partType,
            toleranceType,
            patternType,
            polarPatternHoleCount,
            scopeAllFeature,
            featureFilters,
            featureSelector,
            dimensionPosition,
            dimensionPosition2,
            datumLengthMm,
            textPositionMm,
            datumIdentifier,
            gtolType,
            toleranceMm,
            diameterZone,
            materialCondition,
            datums,
            findAll,
            showToleranceStatus,
            importFilename,
            importConfiguration,
            schemaName,
            schemaDescription,
            schemaComment,
            treeDisplay), ct, quietEvents: NormalizeReadQuiet(action));

    [McpServerTool(Name = "sw_tolanalyst"), Description("TolAnalyst 公差叠加分析（1D/3D Worst-Case 最坏情况、RSS 统计法、Modified RSS、Cp/Cpk/DPMO 设计推算与良率方法 yieldMethod，三维超过 16 个独立变化项仅提供包络上界、各尺寸公差灵敏度与方差贡献占比）：action 支持 analyze/stackup/solve（默认）、extract/inspect_chain（从模型 DimXpert/驱动尺寸/装配体配合提取候选公差链）、probe/status（探测 TolAnalyst 插件与模型公差源）。探测原生 TolAnalyst 插件。原厂串联平面尺寸链求解请用 sw_tolanalyst_study 的 solve。此工具使用内置公差链模型（engine=\"tolerance_chain_native\"），可从模型自动读取，或通过 chain 传入显式公差链（含 name、nominal、plusTol/minusTol/plusMinus/upperLimit/lowerLimit、sign/sensitivity、direction[3]、geoTol、bonusTol、distribution=normal|uniform|triangular、sigmaLevel、cpk），默认长度单位 mm（可选 unit=mm|m|um|deg|rad）并在结果中附带 SI 换算值；requireAddIn=true 且原生插件不可用时抛出明确诊断异常。")]
    public Task<CallToolResult> TolAnalyst(
        string document = "session",
        string action = "analyze",
        string mode = "1d",
        JsonElement? chain = null,
        double[]? analysisDirection = null,
        double? specMin = null,
        double? specMax = null,
        double? targetNominal = null,
        double? targetTolerance = null,
        double sigmaLevel = 3.0,
        double benderFactor = 1.5,
        string unit = "mm",
        string? configuration = null,
        bool includeModelDimensions = true,
        bool includeMates = true,
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(w => w.TolAnalystRun(
            document,
            action,
            mode,
            chain,
            analysisDirection,
            specMin,
            specMax,
            targetNominal,
            targetTolerance,
            sigmaLevel,
            benderFactor,
            unit,
            configuration,
            includeModelDimensions,
            includeMates,
            requireAddIn), ct, quietEvents: false);

    static bool NormalizeReadQuiet(string action)
    {
        string raw = (action ?? "inspect").Trim().ToLowerInvariant();
        return raw is not ("inspect" or "list" or "status" or "get");
    }
}
