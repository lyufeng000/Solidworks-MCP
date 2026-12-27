using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_motion", ReadOnly = true), Description("列出装配体所有运动算例（Motion Study）、当前活动算例、算例类型（animation / basic_motion / motion_analysis）、时长（s）、帧率（FPS）、求解过期状态、算例中的运动特征列表（马达、引力、弹簧、阻尼器、3D 接触、外力/扭矩）及 IMotionStudyManager / IMotionStudy 句柄。")]
    public Task<CallToolResult> Motion(
        string document,
        string? studyName = null,
        CancellationToken ct = default)
        => Do(w => w.MotionStatus(document, studyName), ct);

    [McpServerTool(Name = "sw_motion_setup"), Description(
        "创建、激活、配置或删除装配体运动算例（action=create/configure/create_or_configure/activate/delete/delete_feature），" +
        "配置算例类型 studyType=animation/basic_motion/motion_analysis（Motion Analysis 多体动力学模式自动加载 cmotionsw.dll 插件）、总时长 durationSec（s）、帧率 fps、3D 接触精度与积分器选项 options，" +
        "并添加运动特征：motors（旋转/线性马达：kind='rotary'|'linear'，entity 驱动几何句柄，profile='constant'|'oscillating'|'distance'|'expression'，speedRpm 或 speedMmPerSec 等）、" +
        "gravity（引力：axis='X'|'Y'|'Z' 或 reference 几何句柄，reverse，strengthMS2 或 strengthMmPerSec2）、" +
        "springs（弹簧：kind='linear'|'torsional'，endpoints 双端点句柄，stiffnessNPerMm/freeLengthMm 或 stiffnessNmPerDeg/freeAngleDeg）、" +
        "dampers（阻尼器：kind='linear'|'torsional'，endpoints 双端点句柄，dampingNPerMmPerSec 或 dampingNmPerDegPerSec）、" +
        "contacts（3D 实体接触：components 组件句柄数组或自动全组件，material/friction/restitutionCoeff/stiffnessNPerMm）、" +
        "forces（外力/扭矩：kind='force'|'torque'，entity 作用位置，valueN 或 valueNm）。")]
    public Task<CallToolResult> MotionSetup(
        string document,
        string? studyName = null,
        string action = "create",
        string? studyType = null,
        double? durationSec = null,
        int? fps = null,
        bool? usePreciseContact = null,
        int? contactAccuracy = null,
        JsonElement? options = null,
        JsonElement? motors = null,
        JsonElement? gravity = null,
        JsonElement? springs = null,
        JsonElement? dampers = null,
        JsonElement? contacts = null,
        JsonElement? forces = null,
        string? itemName = null,
        CancellationToken ct = default)
        => Do(w => w.MotionSetup(
            document,
            studyName,
            action,
            studyType,
            durationSec,
            fps,
            usePreciseContact,
            contactAccuracy,
            options ?? default,
            motors ?? default,
            gravity ?? default,
            springs ?? default,
            dampers ?? default,
            contacts ?? default,
            forces ?? default,
            itemName), ct, quietEvents: true);

    [McpServerTool(Name = "sw_motion_run"), Description(
        "执行装配体运动算例求解（IMotionStudy.Calculate），并通过 IMotionStudyResults / ICosmosMotionStudyResults 及时间步 SetTime+Transform2/SO(3) 采样兜底，" +
        "提取指定或默认全部活动组件、马达与配合在仿真区间内的位移（mm）、质心轨迹（mm）、线速度（mm/s）、线加速度（mm/s²）、累计转角（deg）、角速度（deg/s 与 RPM）、角加速度（deg/s²）、" +
        "马达力矩（Nm）/推力（N）、功率（W）及配合支反力（N）/反作用力矩（Nm）的时间序列与极值摘要。")]
    public Task<CallToolResult> MotionRun(
        string document,
        string? studyName = null,
        bool solve = true,
        int sampleCount = 21,
        double? startTimeSec = null,
        double? endTimeSec = null,
        string[]? components = null,
        string[]? motors = null,
        string[]? mates = null,
        bool includeMateReactions = true,
        double? atTimeSec = null,
        CancellationToken ct = default)
        => Do(w => w.MotionRun(
            document,
            studyName,
            solve,
            sampleCount,
            startTimeSec,
            endTimeSec,
            components,
            motors,
            mates,
            includeMateReactions,
            atTimeSec), ct, quietEvents: true);
}
