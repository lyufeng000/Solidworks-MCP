using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_geometry_analysis", ReadOnly = true), Description("几何缺陷与制造隐患分析（SOLIDWORKS Utilities IGeometryAnalysis + 原生 B-rep 拓扑扫描）：按最短边长 shortEdgeMm（mm）、最小面面积 smallFaceMm2（mm²）、狭长银面宽度 sliverFaceMm（mm）、刀刃边/尖角顶点阈值 knifeAngleDeg（deg）及内核 Check3 拓扑故障检测零件中的问题面、边、顶点句柄与数量统计。")]
    public Task<CallToolResult> GeometryAnalysis(
        string document,
        double shortEdgeMm = 0.5,
        double smallFaceMm2 = 1.0,
        double sliverFaceMm = 0.5,
        double knifeAngleDeg = 5.0,
        string? reportPath = null,
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(w => w.GeometryAnalysis(
            document,
            shortEdgeMm,
            smallFaceMm2,
            sliverFaceMm,
            knifeAngleDeg,
            reportPath,
            requireAddIn), ct, quietEvents: true);

    [McpServerTool(Name = "sw_thickness_analysis", ReadOnly = true), Description("零件壁厚与薄壁/厚壁风险分析（SOLIDWORKS Utilities IThicknessAnalysis + 面内向法线射线投射 RayIntersections）：支持 mode=thin/thick/both、目标壁厚阈值 targetThicknessMm（mm）、厚壁上限 thickLimitMm（mm，默认 1.5×targetThicknessMm）与采样分辨率 resolution=low/medium/high，返回最小/最大/面积加权平均壁厚（mm）、厚度分布区间、薄壁/厚壁风险面句柄及关联特征名。顶层数值来自射线分析。原生状态见 nativeStatus，mode=both 时分别检查 utilitiesReport.thin 和 utilitiesReport.thick。reportPath 指定报告目录，reportEntry 是实际入口。原生检查遇到 12015 或数据异常时，每种模式最多调用 8 次（含首次），达到上限仍失败时返回错误和 retryExhausted=true。requireAddIn=true 时未核验通过会报错。")]
    public Task<CallToolResult> ThicknessAnalysis(
        string document,
        double targetThicknessMm = 2.0,
        string mode = "thin",
        double? thickLimitMm = null,
        string resolution = "medium",
        string? bodyHandle = null,
        string? reportPath = null,
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(w => w.ThicknessAnalysis(
            document,
            targetThicknessMm,
            mode,
            thickLimitMm,
            resolution,
            bodyHandle,
            reportPath,
            requireAddIn), ct, quietEvents: true);

    [McpServerTool(Name = "sw_compare_documents", ReadOnly = true), Description("双零件特征与三维几何体积对比（SOLIDWORKS Utilities ICompareFeature/ICompareGeometry + 特征树参数对比与 Parasolid 实体布尔交差）：对比两个已打开零件文档 document1 与 document2，返回新增/删除/修改特征及驱动尺寸变化（mm/deg），以及公共体积、新增体积、切除体积（mm³）和表面积差异（mm²）。原生对比需要两个已保存的零件。报告文件入口见 utilitiesReport.featureReportPath 和 geometryReportPath。requireAddIn=true 时不接受跳过或失败的原生检查。")]
    public Task<CallToolResult> CompareDocuments(
        string document1,
        string document2,
        string? reportDir = null,
        double toleranceMm3 = 1e-3,
        bool requireAddIn = false,
        CancellationToken ct = default) =>
        Do(w => w.CompareDocuments(
            document1,
            document2,
            reportDir,
            toleranceMm3,
            requireAddIn), ct, quietEvents: true);

    [McpServerTool(Name = "sw_draft_analysis", ReadOnly = true), Description("拔模与开模方向分析：输入脱模方向参考实体 directionEntity（基准面/平面面/直边/基准轴句柄，或显式方向向量 pullDirection=[x,y,z]）、翻转开关 flipDirection 与要求最小拔模角 draftAngleDeg（deg，默认 1.0°），对零件所有实体面结合解析曲面与表面法向采样计算真实最小/最大拔模角，严格分类为 positive（正拔模）、negative（负拔模）、requiresDraft（需拔模竖直壁/拔模不足）和 straddle（正负跨立面/潜在底切），返回每类面数量、总面积（mm²）及面句柄列表。")]
    public Task<CallToolResult> DraftAnalysis(
        string document,
        string? directionEntity = null,
        double draftAngleDeg = 1.0,
        bool flipDirection = false,
        double[]? pullDirection = null,
        CancellationToken ct = default) =>
        Do(w => w.DraftAnalysis(
            document,
            directionEntity,
            draftAngleDeg,
            flipDirection,
            pullDirection), ct, quietEvents: true);

    [McpServerTool(Name = "sw_hole_alignment", ReadOnly = true), Description("装配体孔对齐与同轴偏心检查：自动提取装配体各零件中的圆柱孔/圆锥孔/沉头孔内腔轴线并转换至装配根坐标系，按最大允许中心偏心阈值 maxDeviationMm（mm，默认 0.1）与最大轴线夹角阈值 maxAngleDeg（deg，默认 0.5）匹配跨组件对应孔对，返回未对齐孔对、中心偏心距 deviationMm（mm）、轴线夹角 axisAngleDeg（deg）及装配上下文面句柄与组件句柄。")]
    public Task<CallToolResult> HoleAlignment(
        string document,
        double maxDeviationMm = 0.1,
        double maxAngleDeg = 0.5,
        double? searchRadiusMm = null,
        double maxAxialGapMm = 100.0,
        CancellationToken ct = default) =>
        Do(w => w.HoleAlignment(
            document,
            maxDeviationMm,
            maxAngleDeg,
            searchRadiusMm,
            maxAxialGapMm), ct, quietEvents: true);

    [McpServerTool(Name = "sw_curvature_check", ReadOnly = true), Description("曲面主曲率与最小加工圆角半径检查：对零件全部面或指定 faceHandles 结合 ISurface.EvaluateAtPoint 与 FindMinimumRadius 计算主曲率 k1/k2（1/mm）、最小曲率半径 minRadiusMm（mm）、高斯曲率（1/mm²）与平均曲率（1/mm）极值，识别小于刀具/工艺最小半径阈值 minAllowedRadiusMm（mm，默认 1.0；concaveOnly=true 仅检查内凹圆角/凹槽）的过急弯曲面并返回面句柄与极值点坐标。")]
    public Task<CallToolResult> CurvatureCheck(
        string document,
        double minAllowedRadiusMm = 1.0,
        string[]? faceHandles = null,
        int samplesPerFace = 32,
        bool concaveOnly = false,
        CancellationToken ct = default) =>
        Do(w => w.CurvatureCheck(
            document,
            minAllowedRadiusMm,
            faceHandles,
            samplesPerFace,
            concaveOnly), ct, quietEvents: true);
}
