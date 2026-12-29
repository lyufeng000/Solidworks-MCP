using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_simulation_advanced"), Description("创建、配置、求解并提取 SOLIDWORKS Simulation 7 类高级算例专项参数与结果。mode 支持：droptest（跌落测试：options 含 dropType=height/velocity、dropHeightMm、impactVelocityMS、gravityReference、gravityMS2、flipGravity、targetOrientation=normal_to_gravity/parallel_to_plane（兼容 parallel_to_gravity 或平面句柄）及 targetPlane、targetStiffness=rigid/flexible、frictionCoefficient、solutionTimeAfterImpactMicrosec、noOfPlots/saveStepsCount；提取应力/接触压力/位移/速度/加速度及多时间步包络）、nonlinear（非线性：options 含 subType=static/dynamic、endTime、steppingMode=automatic/fixed、fixedTimeIncrement、initialStep/minStep/maxStep、largeDisplacement、largeStrain、controlMethod、iterativeMethod、solver、timeCurve；提取多伪时间步应力/位移/应变/安全系数包络）、dynamic（线性动力学：options 含 subType=modal_time_history/harmonic/random_vibration、modeCount、startTimeSec/endTimeSec/timeIncrementSec 或 lowerFrequencyHz/upperFrequencyHz/frequencyPoints、dampingType=modal/rayleigh、dampingRatio、baseExcitation；提取模态参与率、瞬态/谐波峰值响应或随机振动 RMS 响应）、fatigue（疲劳：options 含 events=[{sourceStudy,cycles,loadRatio,scaleFactor,loadingType}]、meanStressCorrection=none/goodman/gerber/soderberg、snCurve={source:elastic_modulus/custom,stressRatio,points:[[cycles,stressMpa],...]}；custom 至少需要两个有效点。已有多个事件时拒绝整体替换，可用 replaceEvents=false 追加。提取最短寿命 minLifeCycles、最大损坏率 maxDamagePercent 与最小疲劳安全系数 minLoadFactorOfSafety）、pressure_vessel（压力容器：options 含 combinationType=linear/srss、combinations=[{studyName,factor},...] 至少 2 个静力算例、可选 sclLine={point1Mm,point2Mm,intermediatePoints} 或 {vertex1,vertex2}；提取组合 Von Mises、应力强度 INT、主应力、安全系数及 SCL 应力线性化）、topology（拓扑优化：options 含 goal=best_stiffness_to_weight/minimize_max_displacement/minimize_mass、reduceMassPercentage、targetMassKg、maxStressMpa、maxDisplacementMm、minFactorOfSafety、preservedRegions=[{faces/entities,depthMm}]、demoldControl={type,plane/pullEdge/pullDirectionEntity}、symmetryControl={type,planes/planeEntity}、thicknessControl={minThicknessMm/minMm,maxThicknessMm/maxMm}；提取收敛步数、平滑网格质量云图阈值与减重目标）、optimization（设计参数优化：options 含 baseStudyName、variables=[{name,minMm,maxMm,samples/stepMm/values}]、constraints=[{metric,comparator,limit}]、objective={metric,goal}，指标兼容 mass_kg/mass、von_mises_stress_mpa/von_mises_stress、displacement_mm/displacement、factor_of_safety、first_frequency_hz/frequency；执行真实 CAD 尺寸驱动重建+网格+FEA 迭代并返回最优迭代解）。action 支持 setup/create/configure/run/results/setup_and_run。")]
    public Task<CallToolResult> SimulationAdvanced(
        string document,
        string mode,
        string studyName,
        string action = "setup",
        string meshType = "solid",
        JsonElement? material = null,
        JsonElement? restraints = null,
        JsonElement? loads = null,
        JsonElement? options = null,
        double? elementSizeMm = null,
        double? toleranceMm = null,
        string quality = "high",
        bool remesh = false,
        bool solve = true,
        int step = 1,
        string stressComponent = "von_mises",
        string displacementComponent = "ures",
        string fosCriterion = "von_mises",
        string? activatePlot = null,
        CancellationToken ct = default) =>
        Do(
            w => w.SimulationAdvanced(
                document,
                mode,
                studyName,
                action,
                meshType,
                material ?? default,
                restraints ?? default,
                loads ?? default,
                options ?? default,
                elementSizeMm,
                toleranceMm,
                quality,
                remesh,
                solve,
                step,
                stressComponent,
                displacementComponent,
                fosCriterion,
                activatePlot),
            ct,
            quietEvents: !string.Equals(action, "results", StringComparison.OrdinalIgnoreCase));
}
