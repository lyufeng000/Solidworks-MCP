using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_dfm_check", ReadOnly = true), Description("纯原生 SOLIDWORKS B-rep 几何与射线可制造性（DFM）全面检查：支持 mode=all/cnc/injection_mold/sheet_metal/fdm 工艺模式与自适应/自定义阈值，基于面内向法线射线投射评估真实壁厚分布（minWallThicknessMm/maxWallThicknessMm）、CNC 内圆角半径与深窄型腔深径比（minInternalRadiusMm/maxPocketDepthRatio）、小孔径与孔长径比（minHoleDiameterMm/maxHoleDepthDiameterRatio）、薄筋/薄立壁/细长凸台高厚比、尖角/零厚度边/狭长面与内核 Check3 拓扑缺陷、拔模角不足（minDraftAngleDeg）、脱模倒扣与钣金折弯半径比（minBendRadiusRatio）及孔边距（minHoleEdgeDistanceRatio），all 仅作跨工艺提示，manufacturable=null。fdm 用 pullDirection 指定成形方向，fdmProfile 可含用户提供的 buildVolumeMm、marginMm、rotationsDeg、lineWidthMm、minPerimeters、maxOverhangDeg、fit，未给打印尺寸时包络 unknown，不自动拆件。返回 pass/warning/fail/unknown/notApplicable 检查项、涉事面/边句柄及可执行改进建议。")]
    public Task<CallToolResult> DfmCheck(
        string document,
        string mode = "all",
        double[]? pullDirection = null,
        string? directionEntity = null,
        double? minWallThicknessMm = null,
        double? maxWallThicknessMm = null,
        double? minDraftAngleDeg = null,
        double? minInternalRadiusMm = null,
        double? maxPocketDepthRatio = null,
        double? maxHoleDepthDiameterRatio = null,
        double? minHoleDiameterMm = null,
        double? minBendRadiusRatio = null,
        double? minHoleEdgeDistanceRatio = null,
        string resolution = "medium",
        [Description("可选 FDM 输入。buildVolumeMm 为用户提供的 XYZ，marginMm 为各轴两侧合计占用。可附 bedXAxis、rotationsDeg、nozzleDiameterMm、lineWidthMm、layerHeightMm、minPerimeters、maxOverhangDeg 与试片 fit。")] JsonElement? fdmProfile = null,
        CancellationToken ct = default) =>
        Do(w => w.DfmCheck(
            document,
            mode,
            pullDirection,
            directionEntity,
            minWallThicknessMm,
            maxWallThicknessMm,
            minDraftAngleDeg,
            minInternalRadiusMm,
            maxPocketDepthRatio,
            maxHoleDepthDiameterRatio,
            minHoleDiameterMm,
            minBendRadiusRatio,
            minHoleEdgeDistanceRatio,
            resolution, fdmProfile), ct, quietEvents: true);

    [McpServerTool(Name = "sw_undercut_check", ReadOnly = true), Description("精确脱模倒扣与分型面检查：针对指定脱模/开模方向 pullDirection（默认 [0,1,0]，也可传 directionEntity 基准面/平面面/直边/轴句柄及 flipDirection），沿 +pull 与 -pull 双向发射原生 RayIntersections 采样射线并结合表面法向点积 dot(n, pull) 与最小拔模角 minDraftAngleDeg（deg，默认 0.5°），严格区分正拔模面、负拔模面、零拔模垂直面、侧抽芯/内倒扣面与跨模（Straddle）面，返回倒扣面数量、倒扣表面积与投影面积（mm²）、滑块建议方向、拔模角分布直方图及分型建议；设 evaluateCandidateDirections=true 可同步评估 6 个正交候选开模方向。")]
    public Task<CallToolResult> UndercutCheck(
        string document,
        double[]? pullDirection = null,
        string? directionEntity = null,
        bool flipDirection = false,
        double minDraftAngleDeg = 0.5,
        string resolution = "medium",
        bool evaluateCandidateDirections = false,
        CancellationToken ct = default) =>
        Do(w => w.UndercutCheck(
            document,
            pullDirection,
            directionEntity,
            flipDirection,
            minDraftAngleDeg,
            resolution,
            evaluateCandidateDirections), ct, quietEvents: true);

    [McpServerTool(Name = "sw_symmetry_check", ReadOnly = true), Description("高精度零件几何与拓扑对称性检查：支持指定基准平面 plane=XY/YZ/XZ/auto（或 planeEntity 基准面/平面面句柄、自定义 planeOriginMm + planeNormal，默认 auto 自动扫描原点三平面及包围盒中心对称面），使用隔离内存临时副本 IBody2.Copy/ApplyTransform 镜像求交体积对比与面拓扑采样配对，并在 finally 严格释放所有临时 COM 对象、绝不修改特征树或保存状态；支持按需检测旋转对称性（checkRotational/rotationalOrders/rotationAxisOriginMm/rotationAxis）。返回体积对称率（symmetricVolume / totalVolume）、对称与非对称面数/面积/句柄及质心偏离平面距离（mm）。")]
    public Task<CallToolResult> SymmetryCheck(
        string document,
        string? plane = null,
        double[]? planeOriginMm = null,
        double[]? planeNormal = null,
        string? planeEntity = null,
        bool checkRotational = false,
        int[]? rotationalOrders = null,
        double[]? rotationAxisOriginMm = null,
        double[]? rotationAxis = null,
        double toleranceMm = 0.05,
        double volumeSymmetryThreshold = 0.999,
        CancellationToken ct = default) =>
        Do(w => w.SymmetryCheck(
            document,
            plane,
            planeOriginMm,
            planeNormal,
            planeEntity,
            checkRotational,
            rotationalOrders,
            rotationAxisOriginMm,
            rotationAxis,
            toleranceMm,
            volumeSymmetryThreshold), ct, quietEvents: true);
}
