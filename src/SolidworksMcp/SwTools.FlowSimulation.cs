using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_flow"), Description(
        "管理并配置 SOLIDWORKS Flow Simulation（CFD）算例与向导参数。" +
        "支持 action='status'|'list'|'create'|'configure'|'create_or_configure'|'activate'|'delete'|'fluids'；" +
        "可设置流动类型 analysisType='internal'|'external'（内部流/外部流）、流体介质 fluid（Air/Water/Nitrogen/Oxygen/CO2/Helium/Hydrogen/Steam/Water-Glycol 50%/Engine Oil 等）、" +
        "流态 flowType='laminar'|'turbulent'|'both'、固体热传导 heatConduction（可选 defaultSolid）、辐射 radiation、" +
        "重力 gravity 与 gravityVector（m/s²）、旋转参考系 rotation 与 angularVelocityRadS（rad/s）、壁面粗糙度 wallRoughnessUm（μm，内部自动换算 SI m）、" +
        "参考压力 referencePressurePa（Pa）与参考温度 referenceTemperatureK（K）、初始/来流速度 velocityX/velocityY/velocityZ（m/s）。" +
        "会话配置只供内置估算。原生操作需 requireAddIn=true 与明确的 document。native_read 读取活动工程，native_sync 仅修改 nativeParameters 指定的字段并回读，不保存或求解。")]
    public Task<CallToolResult> Flow(
        string action = "status",
        string? projectName = null,
        string analysisType = "internal",
        string fluid = "Air",
        string flowType = "both",
        bool heatConduction = false,
        string? defaultSolid = null,
        bool radiation = false,
        bool gravity = false,
        double[]? gravityVector = null,
        bool rotation = false,
        double angularVelocityRadS = 0,
        double wallRoughnessUm = 0,
        double referencePressurePa = 101325.0,
        double referenceTemperatureK = 293.2,
        double? velocityX = null,
        double? velocityY = null,
        double? velocityZ = null,
        string? document = null,
        bool requireAddIn = false,
        [Description("仅 native_sync。传 {uuid,configuration,changes:{字段:{expected,value}}}，使用 native_read 的原值和字段名。需 projectName，温度 K、绝压 Pa、速度 m/s。")] System.Text.Json.JsonElement? nativeParameters = null,
        CancellationToken ct = default)
        => Do(w => w.Flow(
            action,
            projectName,
            analysisType,
            fluid,
            flowType,
            heatConduction,
            defaultSolid,
            radiation,
            gravity,
            gravityVector,
            rotation,
            angularVelocityRadS,
            wallRoughnessUm,
            referencePressurePa,
            referenceTemperatureK,
            velocityX,
            velocityY,
            velocityZ,
            document,
            requireAddIn, nativeParameters), ct, quietEvents: true);

    [McpServerTool(Name = "sw_flow_setup"), Description(
        "配置 Flow Simulation 算例的边界条件、工程目标（Goals）与计算网格（全 SI 单位）。" +
        "支持 action='list'|'add_bc'|'clear_bc'|'add_goal'|'clear_goals'|'mesh'|'clear'。" +
        "add_bc 的 itemType 支持：inlet_mass_flow（kg/s）、inlet_volume_flow（m³/s）、inlet_velocity（m/s）、" +
        "outlet_mass_flow（kg/s）、outlet_volume_flow（m³/s）、outlet_velocity（m/s）、" +
        "static_pressure（Pa）、total_pressure（Pa）、environment_pressure（Pa）、" +
        "real_wall、ideal_wall、heat_flux（W/m²）、total_heat_flow（W）、wall_temperature（K）、" +
        "convection_wall（需传 heatTransferCoeffWPerM2K [W/(m²·K)] 与 externalTemperatureK [K]）、symmetry；可通过 faceIds 绑定拓扑面句柄。" +
        "add_goal 的 itemType 支持 global_goal / surface_goal / volume_goal，goalParameter 支持 static_pressure / pressure_drop / total_pressure / velocity / velocity_x / velocity_y / velocity_z / temperature / wall_temperature / mass_flow / volume_flow / heat_transfer_rate / heat_flux / heat_transfer_coefficient / reynolds_number / nusselt_number / prandtl_number / force 等，" +
        "goalCalcType 支持 average / min / max / bulk_average / integral。" +
        "mesh 操作支持全局网格精细度 meshLevel（1..7）、minGapSizeM（m）、minWallThicknessM（m）、fluidRefinement（0..7）、solidRefinement（0..7）。" +
        "仅用于会话估算，不生成实际网格。requireAddIn=true 将拒绝未验证的原生同步。")]
    public Task<CallToolResult> FlowSetup(
        string action = "add_bc",
        string? projectName = null,
        string? itemType = null,
        string? name = null,
        string[]? faceIds = null,
        double? value = null,
        double? temperatureK = null,
        double? heatTransferCoeffWPerM2K = null,
        double? externalTemperatureK = null,
        string? goalParameter = null,
        string goalCalcType = "average",
        int meshLevel = 3,
        double? minGapSizeM = null,
        double? minWallThicknessM = null,
        int fluidRefinement = 0,
        int solidRefinement = 0,
        string? document = null,
        bool requireAddIn = false,
        CancellationToken ct = default)
        => Do(w => w.FlowSetup(
            action,
            projectName,
            itemType,
            name,
            faceIds,
            value,
            temperatureK,
            heatTransferCoeffWPerM2K,
            externalTemperatureK,
            goalParameter,
            goalCalcType,
            meshLevel,
            minGapSizeM,
            minWallThicknessM,
            fluidRefinement,
            solidRefinement,
            document,
            requireAddIn), ct, quietEvents: true);

    [McpServerTool(Name = "sw_flow_run"), Description(
        "默认运行内置水力热工估算，始终重测几何，不生成 CFD 网格。检查 converged、stopReason 和残差。" +
        "仅 nativeExistingProject=true 且 requireAddIn=true、明确指定 projectName 时求解已保存文档中匹配的原生活动工程。" +
        "原生模式仅用工程自身设置，不使用会话估算参数；无法核实的压降、均值与收敛性为 null。")]
    public Task<CallToolResult> FlowRun(
        string? projectName = null,
        bool rebuildMesh = true,
        bool recalculate = true,
        bool includeGoalHistory = false,
        double? characteristicLengthM = null,
        double? hydraulicDiameterM = null,
        string? document = null,
        bool requireAddIn = false,
        bool nativeExistingProject = false,
        CancellationToken ct = default)
        => Do(w => w.FlowRun(
            projectName,
            rebuildMesh,
            recalculate,
            includeGoalHistory,
            characteristicLengthM,
            hydraulicDiameterM,
            document,
            requireAddIn, nativeExistingProject), ct, quietEvents: true);
}
