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
        "优先尝试静默接入原生 Flow Simulation（FW03.dll / FloWorks.App / NIKCommonApi2）；" +
        "不可用时若 requireAddIn=false 则平滑回退至内置水力-热工联立引擎（hydraulic_thermal_native），requireAddIn=true 则抛出包含 Flow Simulation 诊断信息的异常。")]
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
            requireAddIn), ct, quietEvents: true);

    [McpServerTool(Name = "sw_flow_setup"), Description(
        "配置 Flow Simulation 算例的边界条件、工程目标（Goals）与计算网格（全 SI 单位）。" +
        "支持 action='list'|'add_bc'|'clear_bc'|'add_goal'|'clear_goals'|'mesh'|'clear'。" +
        "add_bc 的 itemType 支持：inlet_mass_flow（kg/s）、inlet_volume_flow（m³/s）、inlet_velocity（m/s）、" +
        "outlet_mass_flow（kg/s）、outlet_volume_flow（m³/s）、outlet_velocity（m/s）、" +
        "static_pressure（Pa）、total_pressure（Pa）、environment_pressure（Pa）、" +
        "real_wall、ideal_wall、heat_flux（W/m²）、total_heat_flow（W）、wall_temperature（K）、" +
        "convection_wall（需传 heatTransferCoeffWPerM2K [W/(m²·K)] 与 externalTemperatureK [K]）、symmetry；可通过 faceIds 绑定拓扑面句柄。" +
        "add_goal 的 itemType 支持 global_goal / surface_goal / volume_goal，goalParameter 支持 static_pressure / total_pressure / velocity / temperature / wall_temperature / mass_flow / volume_flow / heat_transfer_rate / heat_flux / heat_transfer_coefficient / reynolds_number / nusselt_number / prandtl_number / force 等，" +
        "goalCalcType 支持 average / min / max / bulk_average / integral。" +
        "mesh 操作支持全局网格精细度 meshLevel（1..7）、minGapSizeM（m）、minWallThicknessM（m）、fluidRefinement（0..7）、solidRefinement（0..7）。" +
        "末尾可选 requireAddIn=true 强制使用原生 Flow Simulation。")]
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
        "执行 Flow Simulation CFD 网格生成与求解，并提取全 SI 单位流动与传热结果：" +
        "压降 pressureDropPa（Pa）、进出口压力（Pa）、平均/最大流速（m/s）、质量流量（kg/s）与体积流量（m³/s）、" +
        "雷诺数 Re、流态 flowRegime、Darcy 摩擦系数、普朗特数 Pr、努塞尔数 Nu、对流换热系数 h [W/(m²·K)]、" +
        "流体与壁面最高/平均温度（K）、总传热量（W）、质量/能量边界平衡 boundaryBalance 及目标 Goals 汇总。" +
        "优先静默尝试原生 Flow Simulation（FW03.dll / NIKCommonApi2），结束自动清理 COM 与后台求解进程（EFDApiSrv.exe / efdsolver.exe）；" +
        "原生不可用时，requireAddIn=false 平滑回退至基于活动文档实测 B-rep 几何的内置水力-热工联立引擎（engine='hydraulic_thermal_native'），" +
        "可选 characteristicLengthM 与 hydraulicDiameterM 显式覆盖特征尺寸；requireAddIn=true 则抛出明确诊断异常。")]
    public Task<CallToolResult> FlowRun(
        string? projectName = null,
        bool rebuildMesh = true,
        bool recalculate = true,
        bool includeGoalHistory = false,
        double? characteristicLengthM = null,
        double? hydraulicDiameterM = null,
        string? document = null,
        bool requireAddIn = false,
        CancellationToken ct = default)
        => Do(w => w.FlowRun(
            projectName,
            rebuildMesh,
            recalculate,
            includeGoalHistory,
            characteristicLengthM,
            hydraulicDiameterM,
            document,
            requireAddIn), ct, quietEvents: true);
}
