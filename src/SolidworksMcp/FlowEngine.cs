using System.Collections.Concurrent;
using System.Globalization;

namespace SolidworksMcp;

#region Models & Validation

internal enum FlowAnalysisKind { Internal, External }
internal enum FlowRegimeSetting { Laminar, Turbulent, LaminarAndTurbulent }

internal enum FlowBcKind
{
    InletMassFlow,
    InletVolumeFlow,
    InletVelocity,
    OutletMassFlow,
    OutletVolumeFlow,
    OutletVelocity,
    StaticPressure,
    TotalPressure,
    EnvironmentPressure,
    RealWall,
    IdealWall,
    HeatFlux,
    TotalHeatFlow,
    WallTemperature,
    ConvectionWall,
    Symmetry,
}

internal enum FlowGoalScope { Global, Surface, Volume }

internal enum FlowGoalParam
{
    StaticPressure,
    PressureDrop,
    VelocityX,
    VelocityY,
    VelocityZ,
    TotalPressure,
    DynamicPressure,
    Velocity,
    Temperature,
    WallTemperature,
    MassFlow,
    VolumeFlow,
    HeatTransferRate,
    HeatFlux,
    HeatTransferCoefficient,
    ReynoldsNumber,
    PrandtlNumber,
    NusseltNumber,
    Force,
    Density,
}

internal enum FlowGoalCalc { Average, Min, Max, BulkAverage, Integral }

internal static class FlowValidation
{
    public static void RequireFinite(double v, string name)
    {
        if (double.IsNaN(v) || double.IsInfinity(v))
            throw new ArgumentException($"参数 '{name}' 必须为有限实数，收到：{v}。", name);
    }

    public static void RequirePositive(double v, string name)
    {
        RequireFinite(v, name);
        if (v <= 0)
            throw new ArgumentOutOfRangeException(name, $"参数 '{name}' 必须大于 0，收到：{v}。");
    }

    public static void RequireNonNegative(double v, string name)
    {
        RequireFinite(v, name);
        if (v < 0)
            throw new ArgumentOutOfRangeException(name, $"参数 '{name}' 不能为负，收到：{v}。");
    }

    public static double SafeFinite(double v, double fallback = 0.0)
        => double.IsNaN(v) || double.IsInfinity(v) ? fallback : v;
}

internal static class FlowParseHelper
{
    public static string NormalizeFlowAction(string? raw)
    {
        var s = (raw ?? "status").Trim().ToLowerInvariant();
        return s switch
        {
            "status" or "info" => "status",
            "list" or "ls" => "list",
            "create" or "new" => "create",
            "configure" or "update" or "edit" => "configure",
            "create_or_configure" or "upsert" => "create_or_configure",
            "activate" or "select" => "activate",
            "delete" or "remove" => "delete",
            "fluids" or "media" or "materials" => "fluids",
            _ => throw new ArgumentException($"未知 sw_flow action='{raw}'；可选：status/list/create/configure/create_or_configure/activate/delete/fluids。", nameof(raw)),
        };
    }

    public static string NormalizeSetupAction(string? raw)
    {
        var s = (raw ?? "add_bc").Trim().ToLowerInvariant();
        return s switch
        {
            "list" or "status" => "list",
            "add_bc" or "bc" or "boundary" => "add_bc",
            "clear_bc" => "clear_bc",
            "add_goal" or "goal" => "add_goal",
            "clear_goals" => "clear_goals",
            "mesh" or "set_mesh" => "mesh",
            "clear" or "reset" => "clear",
            _ => throw new ArgumentException($"未知 sw_flow_setup action='{raw}'；可选：list/add_bc/clear_bc/add_goal/clear_goals/mesh/clear。", nameof(raw)),
        };
    }

    public static FlowAnalysisKind ParseAnalysisType(string? raw)
    {
        var s = (raw ?? "internal").Trim().ToLowerInvariant();
        return s switch
        {
            "internal" or "int" or "内部流" => FlowAnalysisKind.Internal,
            "external" or "ext" or "外部流" => FlowAnalysisKind.External,
            _ => throw new ArgumentException($"analysisType='{raw}' 无效；仅支持 'internal' 或 'external'。", nameof(raw)),
        };
    }

    public static FlowRegimeSetting ParseFlowType(string? raw)
    {
        var s = (raw ?? "both").Trim().ToLowerInvariant();
        return s switch
        {
            "laminar" or "lam" or "层流" => FlowRegimeSetting.Laminar,
            "turbulent" or "turb" or "湍流" => FlowRegimeSetting.Turbulent,
            "both" or "laminar_turbulent" or "laminar_and_turbulent" or "all" => FlowRegimeSetting.LaminarAndTurbulent,
            _ => throw new ArgumentException($"flowType='{raw}' 无效；仅支持 'laminar'、'turbulent' 或 'both'。", nameof(raw)),
        };
    }

    public static FlowBcKind ParseBoundaryConditionKind(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "inlet_mass_flow" or "mass_flow" or "inlet_mass" => FlowBcKind.InletMassFlow,
            "inlet_volume_flow" or "inlet_volumetric_flow" or "volume_flow" or "volumetric_flow" => FlowBcKind.InletVolumeFlow,
            "inlet_velocity" or "velocity" => FlowBcKind.InletVelocity,
            "outlet_mass_flow" => FlowBcKind.OutletMassFlow,
            "outlet_volume_flow" or "outlet_volumetric_flow" => FlowBcKind.OutletVolumeFlow,
            "outlet_velocity" => FlowBcKind.OutletVelocity,
            "static_pressure" or "pressure" => FlowBcKind.StaticPressure,
            "total_pressure" => FlowBcKind.TotalPressure,
            "environment_pressure" or "env_pressure" or "ambient_pressure" => FlowBcKind.EnvironmentPressure,
            "real_wall" => FlowBcKind.RealWall,
            "ideal_wall" or "adiabatic_wall" => FlowBcKind.IdealWall,
            "heat_flux" or "specific_heat_flow" or "wall_heat_flux" => FlowBcKind.HeatFlux,
            "total_heat_flow" or "heat_rate" or "heat_flow" or "heat_source" => FlowBcKind.TotalHeatFlow,
            "wall_temperature" or "fixed_temperature" or "temperature" => FlowBcKind.WallTemperature,
            "convection_wall" or "convection" or "htc_wall" => FlowBcKind.ConvectionWall,
            "symmetry" => FlowBcKind.Symmetry,
            _ => throw new ArgumentException($"未知边界条件 itemType='{raw}'。", nameof(raw)),
        };
    }

    public static FlowGoalScope ParseGoalScope(string? raw)
    {
        var s = (raw ?? "global_goal").Trim().ToLowerInvariant();
        return s switch
        {
            "global_goal" or "global" or "gg" => FlowGoalScope.Global,
            "surface_goal" or "surface" or "sg" => FlowGoalScope.Surface,
            "volume_goal" or "volume" or "vg" => FlowGoalScope.Volume,
            _ => throw new ArgumentException($"add_goal itemType='{raw}' 无效；支持 global_goal / surface_goal / volume_goal。", nameof(raw)),
        };
    }

    public static FlowGoalParam ParseGoalParameter(string? raw)
    {
        var s = (raw ?? "static_pressure").Trim().ToLowerInvariant();
        return s switch
        {
            "static_pressure" or "pressure" => FlowGoalParam.StaticPressure,
            "dp" or "pressure_drop" => FlowGoalParam.PressureDrop,
            "total_pressure" => FlowGoalParam.TotalPressure,
            "dynamic_pressure" => FlowGoalParam.DynamicPressure,
            "velocity" => FlowGoalParam.Velocity,
            "velocity_x" => FlowGoalParam.VelocityX,
            "velocity_y" => FlowGoalParam.VelocityY,
            "velocity_z" => FlowGoalParam.VelocityZ,
            "temperature" or "fluid_temperature" or "total_temperature" => FlowGoalParam.Temperature,
            "wall_temperature" or "solid_temperature" => FlowGoalParam.WallTemperature,
            "mass_flow" or "mass_flow_rate" => FlowGoalParam.MassFlow,
            "volume_flow" or "volume_flow_rate" or "volumetric_flow" => FlowGoalParam.VolumeFlow,
            "heat_transfer_rate" or "total_heat_flow" or "heat_rate" => FlowGoalParam.HeatTransferRate,
            "heat_flux" or "specific_heat_flow" => FlowGoalParam.HeatFlux,
            "heat_transfer_coefficient" or "htc" => FlowGoalParam.HeatTransferCoefficient,
            "reynolds_number" or "re" => FlowGoalParam.ReynoldsNumber,
            "prandtl_number" or "pr" => FlowGoalParam.PrandtlNumber,
            "nusselt_number" or "nu" => FlowGoalParam.NusseltNumber,
            "force" or "drag_force" => FlowGoalParam.Force,
            "density" => FlowGoalParam.Density,
            _ => throw new ArgumentException($"未知 goalParameter='{raw}'。", nameof(raw)),
        };
    }

    public static FlowGoalCalc ParseGoalCalcType(string? raw)
    {
        var s = (raw ?? "average").Trim().ToLowerInvariant();
        return s switch
        {
            "average" or "avg" => FlowGoalCalc.Average,
            "min" or "minimum" => FlowGoalCalc.Min,
            "max" or "maximum" => FlowGoalCalc.Max,
            "bulk_average" or "bulk" => FlowGoalCalc.BulkAverage,
            "integral" or "value" or "sum" => FlowGoalCalc.Integral,
            _ => throw new ArgumentException($"未知 goalCalcType='{raw}'；支持 average/min/max/bulk_average/integral。", nameof(raw)),
        };
    }

    public static bool IsThermalWall(this FlowBcKind k) => k is
        FlowBcKind.HeatFlux or FlowBcKind.TotalHeatFlow or
        FlowBcKind.WallTemperature or FlowBcKind.ConvectionWall or
        FlowBcKind.RealWall or FlowBcKind.IdealWall;

    public static string ToDisplayName(this FlowBcKind k) => k switch
    {
        FlowBcKind.InletMassFlow => "inlet_mass_flow",
        FlowBcKind.InletVolumeFlow => "inlet_volume_flow",
        FlowBcKind.InletVelocity => "inlet_velocity",
        FlowBcKind.OutletMassFlow => "outlet_mass_flow",
        FlowBcKind.OutletVolumeFlow => "outlet_volume_flow",
        FlowBcKind.OutletVelocity => "outlet_velocity",
        FlowBcKind.StaticPressure => "static_pressure",
        FlowBcKind.TotalPressure => "total_pressure",
        FlowBcKind.EnvironmentPressure => "environment_pressure",
        FlowBcKind.RealWall => "real_wall",
        FlowBcKind.IdealWall => "ideal_wall",
        FlowBcKind.HeatFlux => "heat_flux",
        FlowBcKind.TotalHeatFlow => "total_heat_flow",
        FlowBcKind.WallTemperature => "wall_temperature",
        FlowBcKind.ConvectionWall => "convection_wall",
        FlowBcKind.Symmetry => "symmetry",
        _ => k.ToString(),
    };

    public static string ToDisplayPrefix(this FlowGoalScope s) => s switch
    {
        FlowGoalScope.Global => "GG",
        FlowGoalScope.Surface => "SG",
        FlowGoalScope.Volume => "VG",
        _ => "G",
    };

    public static string ToDisplayName(this FlowGoalParam p) => p switch
    {
        FlowGoalParam.StaticPressure => "static_pressure",
        FlowGoalParam.PressureDrop => "pressure_drop",
        FlowGoalParam.VelocityX => "velocity_x",
        FlowGoalParam.VelocityY => "velocity_y",
        FlowGoalParam.VelocityZ => "velocity_z",
        FlowGoalParam.TotalPressure => "total_pressure",
        FlowGoalParam.DynamicPressure => "dynamic_pressure",
        FlowGoalParam.Velocity => "velocity",
        FlowGoalParam.Temperature => "temperature",
        FlowGoalParam.WallTemperature => "wall_temperature",
        FlowGoalParam.MassFlow => "mass_flow",
        FlowGoalParam.VolumeFlow => "volume_flow",
        FlowGoalParam.HeatTransferRate => "heat_transfer_rate",
        FlowGoalParam.HeatFlux => "heat_flux",
        FlowGoalParam.HeatTransferCoefficient => "heat_transfer_coefficient",
        FlowGoalParam.ReynoldsNumber => "reynolds_number",
        FlowGoalParam.PrandtlNumber => "prandtl_number",
        FlowGoalParam.NusseltNumber => "nusselt_number",
        FlowGoalParam.Force => "force",
        FlowGoalParam.Density => "density",
        _ => p.ToString(),
    };

    public static string ToDisplayName(this FlowGoalCalc c) => c switch
    {
        FlowGoalCalc.Average => "average",
        FlowGoalCalc.Min => "min",
        FlowGoalCalc.Max => "max",
        FlowGoalCalc.BulkAverage => "bulk_average",
        FlowGoalCalc.Integral => "integral",
        _ => c.ToString(),
    };
}

internal sealed class FlowDocProjects
{
    public ConcurrentDictionary<string, FlowProjectState> Projects { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public string? ActiveProjectName { get; set; }

    public string AllocateDefaultName()
    {
        for (var i = 1; ; i++)
        {
            var candidate = $"Flow Project {i}";
            if (!Projects.ContainsKey(candidate))
                return candidate;
        }
    }

    public FlowProjectState? GetActiveOrNull(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return Projects.TryGetValue(requested.Trim(), out var p) ? p : null;
        if (!string.IsNullOrWhiteSpace(ActiveProjectName) &&
            Projects.TryGetValue(ActiveProjectName, out var active))
            return active;
        return Projects.Values.FirstOrDefault();
    }

    public FlowProjectState ResolveRequired(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (Projects.TryGetValue(requested.Trim(), out var exact))
                return exact;
            var available = Projects.Count == 0 ? "（无）" : string.Join(", ", Projects.Keys);
            throw new InvalidOperationException($"未找到 Flow 项目 '{requested}'；当前已有：{available}。");
        }

        return GetActiveOrNull(null)
            ?? throw new InvalidOperationException("当前文档尚无 Flow 项目，请先调用 sw_flow(action='create')。");
    }
}

internal sealed class FlowProjectState
{
    public string Name { get; }
    public FlowProjectSettings Settings { get; set; }
    public List<FlowBcSpec> BoundaryConditions { get; } = new();
    public List<FlowGoalSpec> Goals { get; } = new();
    public FlowMeshSpec Mesh { get; set; } = FlowMeshSpec.Default;

    public FlowProjectState(string name, FlowProjectSettings settings)
    {
        Name = name;
        Settings = settings;
    }

    public object ToSummary(bool isActive) => new
    {
        name = Name,
        active = isActive,
        analysisType = Settings.AnalysisType == FlowAnalysisKind.Internal ? "internal" : "external",
        fluid = Settings.Fluid,
        flowType = Settings.FlowType switch
        {
            FlowRegimeSetting.Laminar => "laminar",
            FlowRegimeSetting.Turbulent => "turbulent",
            _ => "both",
        },
        heatConduction = Settings.HeatConduction,
        defaultSolid = Settings.DefaultSolid,
        radiation = Settings.Radiation,
        gravity = Settings.Gravity,
        gravityVectorMS2 = Settings.GravityVectorMS2,
        rotation = Settings.Rotation,
        angularVelocityRadS = Settings.AngularVelocityRadS,
        wallRoughnessM = Settings.WallRoughnessM,
        referencePressurePa = Settings.ReferencePressurePa,
        referenceTemperatureK = Settings.ReferenceTemperatureK,
        initialVelocityMS = new[] { Settings.VelocityX, Settings.VelocityY, Settings.VelocityZ },
        boundaryConditionCount = BoundaryConditions.Count,
        goalCount = Goals.Count,
        mesh = Mesh.ToSummary(),
    };
}

internal sealed record FlowProjectSettings(
    FlowAnalysisKind AnalysisType,
    string Fluid,
    FlowRegimeSetting FlowType,
    bool HeatConduction,
    string? DefaultSolid,
    bool Radiation,
    bool Gravity,
    double[] GravityVectorMS2,
    bool Rotation,
    double AngularVelocityRadS,
    double WallRoughnessM,
    double ReferencePressurePa,
    double ReferenceTemperatureK,
    double VelocityX,
    double VelocityY,
    double VelocityZ)
{
    public static FlowProjectSettings CreateDefault() => new(
        FlowAnalysisKind.Internal,
        "Air",
        FlowRegimeSetting.LaminarAndTurbulent,
        false,
        null,
        false,
        false,
        new[] { 0.0, 0.0, 0.0 },
        false,
        0.0,
        0.0,
        101325.0,
        293.2,
        0.0,
        0.0,
        0.0);
}

internal sealed record FlowFaceSnapshot(
    string FaceId,
    double AreaM2,
    double PerimeterM,
    double HydraulicDiameterM,
    double[] CentroidM,
    double[] Normal,
    string SurfaceKind,
    double? CylinderRadiusM)
{
    public object ToSummary() => new
    {
        faceId = FaceId,
        areaM2 = Math.Round(AreaM2, 9),
        perimeterM = Math.Round(PerimeterM, 6),
        hydraulicDiameterM = Math.Round(HydraulicDiameterM, 6),
        centroidM = CentroidM.Select(v => Math.Round(v, 6)).ToArray(),
        normal = Normal.Select(v => Math.Round(v, 4)).ToArray(),
        surfaceKind = SurfaceKind,
        cylinderRadiusM = CylinderRadiusM.HasValue ? Math.Round(CylinderRadiusM.Value, 6) : (double?)null,
    };
}

internal sealed record FlowBcSpec(
    string Name,
    FlowBcKind Kind,
    double Value,
    double? TemperatureK,
    double? HeatTransferCoeffWPerM2K,
    double? ExternalTemperatureK,
    List<FlowFaceSnapshot> Faces)
{
    public double TotalFaceAreaM2 => Faces.Sum(f => f.AreaM2);

    public object ToSummary() => new
    {
        name = Name,
        type = Kind.ToDisplayName(),
        valueSi = Value,
        temperatureK = TemperatureK,
        heatTransferCoeffWPerM2K = HeatTransferCoeffWPerM2K,
        externalTemperatureK = ExternalTemperatureK,
        faceCount = Faces.Count,
        totalFaceAreaM2 = Faces.Count > 0 ? Math.Round(TotalFaceAreaM2, 9) : (double?)null,
        faces = Faces.Select(f => f.ToSummary()).ToArray(),
    };
}

internal sealed record FlowGoalSpec(
    string Name,
    FlowGoalScope Scope,
    FlowGoalParam Parameter,
    FlowGoalCalc CalcType,
    List<FlowFaceSnapshot> Faces)
{
    public object ToSummary() => new
    {
        name = Name,
        scope = Scope switch
        {
            FlowGoalScope.Global => "global_goal",
            FlowGoalScope.Surface => "surface_goal",
            _ => "volume_goal",
        },
        parameter = Parameter.ToDisplayName(),
        calcType = CalcType.ToDisplayName(),
        faceIds = Faces.Select(f => f.FaceId).ToArray(),
    };
}

internal sealed record FlowMeshSpec(
    int MeshLevel,
    double? MinGapSizeM,
    double? MinWallThicknessM,
    int FluidRefinement,
    int SolidRefinement)
{
    public static FlowMeshSpec Default { get; } = new(3, null, null, 0, 0);

    public object ToSummary() => new
    {
        meshLevel = MeshLevel,
        minGapSizeM = MinGapSizeM,
        minWallThicknessM = MinWallThicknessM,
        fluidRefinement = FluidRefinement,
        solidRefinement = SolidRefinement,
    };
}

#endregion

#region Thermophysical Media Catalog (Full SI)

internal sealed record FlowFluidProps(
    string Name,
    string Phase,
    double PressurePa,
    double TemperatureK,
    double DensityKgM3,
    double DynamicViscosityPaS,
    double SpecificHeatJPerKgK,
    double ThermalConductivityWPerMK,
    double ThermalExpansionPerK)
{
    public double KinematicViscosityM2S => DynamicViscosityPaS / Math.Max(DensityKgM3, 1e-12);
    public double ThermalDiffusivityM2S => ThermalConductivityWPerMK / Math.Max(DensityKgM3 * SpecificHeatJPerKgK, 1e-12);
    public double PrandtlNumber => DynamicViscosityPaS * SpecificHeatJPerKgK / Math.Max(ThermalConductivityWPerMK, 1e-12);

    public object ToSummary() => new
    {
        name = Name,
        phase = Phase,
        pressurePa = PressurePa,
        temperatureK = Math.Round(TemperatureK, 4),
        densityKgM3 = Math.Round(DensityKgM3, 6),
        dynamicViscosityPaS = DynamicViscosityPaS,
        kinematicViscosityM2S = KinematicViscosityM2S,
        specificHeatJPerKgK = Math.Round(SpecificHeatJPerKgK, 3),
        thermalConductivityWPerMK = Math.Round(ThermalConductivityWPerMK, 6),
        prandtlNumber = Math.Round(PrandtlNumber, 4),
    };
}

internal sealed record FlowSolidProps(string Name, double DensityKgM3, double ThermalConductivityWPerMK, double SpecificHeatJPerKgK);

internal static class FlowMediaCatalog
{
    private const double UniversalGasConstant = 8.314462618; // J/(mol*K)
    public const string DefaultSolidName = "Aluminum 6061";

    private sealed record GasModel(
        string CanonicalName,
        string[] Aliases,
        double MolarMassKgPerMol,
        double Mu0PaS,
        double T0K,
        double SutherlandC,
        double Cp0,
        double CpSlopePerK,
        double K0,
        double KExp);

    private delegate FlowFluidProps LiquidEvaluator(double pressurePa, double tempK);

    private static readonly GasModel[] Gases =
    [
        new("Air", ["air", "空气", "dry air", "理想空气"], 0.0289647, 1.716e-5, 273.15, 110.4, 1005.0, 0.06, 0.0257, 0.85),
        new("Nitrogen", ["nitrogen", "n2", "氮气"], 0.0280134, 1.663e-5, 273.15, 107.0, 1040.0, 0.04, 0.0256, 0.82),
        new("Oxygen", ["oxygen", "o2", "氧气"], 0.0319988, 1.919e-5, 273.15, 127.0, 918.0, 0.08, 0.0263, 0.86),
        new("Carbon Dioxide", ["carbon dioxide", "co2", "二氧化碳"], 0.0440095, 1.370e-5, 273.15, 222.0, 844.0, 0.65, 0.0162, 1.15),
        new("Helium", ["helium", "he", "氦气"], 0.004002602, 1.865e-5, 273.15, 79.4, 5193.0, 0.0, 0.150, 0.72),
        new("Hydrogen", ["hydrogen", "h2", "氢气"], 0.00201588, 8.411e-6, 273.15, 97.0, 14304.0, 0.4, 0.180, 0.76),
        new("Methane", ["methane", "ch4", "甲烷"], 0.0160425, 1.024e-5, 273.15, 169.0, 2226.0, 1.8, 0.0332, 1.10),
        new("Argon", ["argon", "ar", "氩气"], 0.039948, 2.125e-5, 273.15, 144.0, 520.3, 0.0, 0.0175, 0.80),
        new("Steam", ["steam", "water vapor", "水蒸气", "蒸汽"], 0.01801528, 8.85e-6, 273.15, 650.0, 1872.0, 0.35, 0.0246, 1.25),
    ];

    private static readonly Dictionary<string, (string Canonical, string[] Aliases, LiquidEvaluator Eval)> Liquids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Water"] = ("Water", ["water", "水", "liquid water", "h2o"], EvalWater),
        ["Water-Glycol 50%"] = ("Water-Glycol 50%", ["water-glycol 50%", "water glycol", "ethylene glycol 50%", "glycol", "防冻液", "乙二醇50%"], EvalGlycol50),
        ["Engine Oil"] = ("Engine Oil", ["engine oil", "sae 30", "mineral oil", "机油", "润滑油"], EvalEngineOil),
        ["Hydraulic Oil"] = ("Hydraulic Oil", ["hydraulic oil", "iso vg 32", "液压油"], EvalHydraulicOil),
        ["Methanol"] = ("Methanol", ["methanol", "ch3oh", "甲醇"], EvalMethanol),
        ["Ethanol"] = ("Ethanol", ["ethanol", "c2h5oh", "乙醇", "酒精"], EvalEthanol),
        ["R134a"] = ("R134a", ["r134a", "r-134a", "refrigerant r134a"], EvalR134a),
    };

    private static readonly FlowSolidProps[] Solids =
    [
        new("Aluminum 6061", 2700, 167.0, 896),
        new("Aluminum", 2700, 237.0, 903),
        new("Copper", 8960, 398.0, 385),
        new("Carbon Steel", 7850, 50.0, 470),
        new("Stainless Steel 304", 7900, 16.2, 500),
        new("Titanium", 4430, 6.7, 526),
        new("Brass", 8500, 109.0, 380),
        new("ABS Plastic", 1050, 0.18, 1400),
        new("Silicon", 2329, 148.0, 710),
    ];

    public static string ResolveFluidName(string? raw)
    {
        var key = (raw ?? "Air").Trim();
        foreach (var g in Gases)
        {
            if (g.CanonicalName.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                g.Aliases.Any(a => a.Equals(key, StringComparison.OrdinalIgnoreCase)))
                return g.CanonicalName;
        }
        foreach (var kv in Liquids.Values)
        {
            if (kv.Canonical.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                kv.Aliases.Any(a => a.Equals(key, StringComparison.OrdinalIgnoreCase)))
                return kv.Canonical;
        }

        var supported = string.Join(", ", Gases.Select(g => g.CanonicalName).Concat(Liquids.Keys));
        throw new ArgumentException($"未知流体介质 '{raw}'；内置支持：{supported}。", nameof(raw));
    }

    public static string ResolveSolidName(string? raw)
    {
        var key = (raw ?? DefaultSolidName).Trim();
        foreach (var s in Solids)
        {
            if (s.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                return s.Name;
        }
        if (key.Contains("steel", StringComparison.OrdinalIgnoreCase))
            return key.Contains("stainless", StringComparison.OrdinalIgnoreCase) ? "Stainless Steel 304" : "Carbon Steel";
        if (key.Contains("alum", StringComparison.OrdinalIgnoreCase) || key.Contains("铝", StringComparison.OrdinalIgnoreCase))
            return "Aluminum 6061";
        if (key.Contains("copper", StringComparison.OrdinalIgnoreCase) || key.Contains("铜", StringComparison.OrdinalIgnoreCase))
            return "Copper";

        var supported = string.Join(", ", Solids.Select(s => s.Name));
        throw new ArgumentException($"未知固体材料 '{raw}'；内置支持：{supported}。", nameof(raw));
    }

    public static FlowFluidProps EvaluateFluid(string canonicalName, double pressurePa, double tempK)
    {
        var tSafe = Math.Clamp(tempK, 150.0, 2200.0);
        var pSafe = Math.Max(pressurePa, 100.0);

        foreach (var g in Gases)
        {
            if (!g.CanonicalName.Equals(canonicalName, StringComparison.OrdinalIgnoreCase)) continue;
            var rho = pSafe * g.MolarMassKgPerMol / (UniversalGasConstant * tSafe);
            var mu = g.Mu0PaS * Math.Pow(tSafe / g.T0K, 1.5) * (g.T0K + g.SutherlandC) / (tSafe + g.SutherlandC);
            var cp = Math.Max(200.0, g.Cp0 + g.CpSlopePerK * (tSafe - 293.15));
            var k = Math.Max(1e-3, g.K0 * Math.Pow(tSafe / 293.15, g.KExp));
            return new FlowFluidProps(g.CanonicalName, "gas", pSafe, tSafe, rho, mu, cp, k, 1.0 / tSafe);
        }

        if (Liquids.TryGetValue(canonicalName, out var liq))
            return liq.Eval(pSafe, tSafe);

        throw new ArgumentException($"未注册流体 '{canonicalName}'。");
    }

    public static FlowSolidProps EvaluateSolid(string? name)
    {
        var resolved = string.IsNullOrWhiteSpace(name) ? DefaultSolidName : ResolveSolidName(name);
        return Solids.First(s => s.Name.Equals(resolved, StringComparison.OrdinalIgnoreCase));
    }

    public static object[] ListFluidsSummary(double pressurePa, double tempK)
    {
        var list = new List<object>();
        foreach (var g in Gases) list.Add(EvaluateFluid(g.CanonicalName, pressurePa, tempK).ToSummary());
        foreach (var k in Liquids.Keys) list.Add(EvaluateFluid(k, pressurePa, tempK).ToSummary());
        return list.ToArray();
    }

    public static object[] ListSolidsSummary() => Solids.Select(s => (object)new
    {
        name = s.Name,
        densityKgM3 = s.DensityKgM3,
        thermalConductivityWPerMK = s.ThermalConductivityWPerMK,
        specificHeatJPerKgK = s.SpecificHeatJPerKgK,
    }).ToArray();

    private static FlowFluidProps EvalWater(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 273.15, 420.0);
        var tc = t - 273.15;
        // Tanaka (2001) 标准纯水密度方程 + Andrade/Vogel 动力粘度方程
        var rho = 999.97495 * (1.0 - (Math.Pow(tc - 3.983035, 2) * (tc + 301.797)) / (522528.9 * (tc + 69.34881)));
        var mu = 2.414e-5 * Math.Pow(10.0, 247.8 / (t - 140.0));
        var cp = 4217.0 - 3.3 * tc + 0.095 * tc * tc - 5.5e-4 * tc * tc * tc;
        var k = 0.561 + 0.00204 * tc - 8.5e-6 * tc * tc;
        var beta = Math.Max(5e-5, 2.07e-4 + 9.0e-6 * (tc - 20.0));
        return new FlowFluidProps("Water", "liquid", pPa, t, rho, mu, cp, k, beta);
    }

    private static FlowFluidProps EvalGlycol50(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 390.0);
        var tc = t - 273.15;
        var rho = 1084.0 - 0.62 * tc;
        var mu = 0.0038 * Math.Exp(-0.0285 * (tc - 20.0));
        var cp = 3220.0 + 3.8 * tc;
        var k = 0.382 + 0.00055 * tc;
        return new FlowFluidProps("Water-Glycol 50%", "liquid", pPa, t, rho, mu, cp, k, 5.8e-4);
    }

    private static FlowFluidProps EvalEngineOil(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 273.15, 430.0);
        var tc = t - 273.15;
        var rho = 890.0 - 0.64 * (tc - 20.0);
        var mu = 0.80 * Math.Exp(-0.047 * (tc - 20.0));
        var cp = 1880.0 + 3.9 * (tc - 20.0);
        var k = 0.145 - 8.0e-5 * (tc - 20.0);
        return new FlowFluidProps("Engine Oil", "liquid", pPa, t, rho, mu, cp, k, 7.0e-4);
    }

    private static FlowFluidProps EvalHydraulicOil(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 273.15, 410.0);
        var tc = t - 273.15;
        var rho = 870.0 - 0.65 * (tc - 20.0);
        var mu = 0.068 * Math.Exp(-0.039 * (tc - 20.0));
        var cp = 1920.0 + 3.6 * (tc - 20.0);
        var k = 0.138 - 6.0e-5 * (tc - 20.0);
        return new FlowFluidProps("Hydraulic Oil", "liquid", pPa, t, rho, mu, cp, k, 7.2e-4);
    }

    private static FlowFluidProps EvalMethanol(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 340.0);
        var tc = t - 273.15;
        var rho = 791.0 - 0.94 * (tc - 20.0);
        var mu = 5.94e-4 * Math.Exp(-0.0155 * (tc - 20.0));
        var cp = 2510.0 + 5.2 * (tc - 20.0);
        var k = 0.203 - 2.8e-4 * (tc - 20.0);
        return new FlowFluidProps("Methanol", "liquid", pPa, t, rho, mu, cp, k, 1.19e-3);
    }

    private static FlowFluidProps EvalEthanol(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 350.0);
        var tc = t - 273.15;
        var rho = 789.0 - 0.86 * (tc - 20.0);
        var mu = 1.19e-3 * Math.Exp(-0.0195 * (tc - 20.0));
        var cp = 2440.0 + 5.6 * (tc - 20.0);
        var k = 0.167 - 2.2e-4 * (tc - 20.0);
        return new FlowFluidProps("Ethanol", "liquid", pPa, t, rho, mu, cp, k, 1.09e-3);
    }

    private static FlowFluidProps EvalR134a(double pPa, double tempK)
    {
        var t = Math.Clamp(tempK, 240.0, 340.0);
        var tc = t - 273.15;
        var rho = 1225.0 - 3.6 * (tc - 20.0);
        var mu = 2.08e-4 * Math.Exp(-0.0125 * (tc - 20.0));
        var cp = 1405.0 + 3.8 * (tc - 20.0);
        var k = 0.083 - 4.0e-4 * (tc - 20.0);
        return new FlowFluidProps("R134a", "liquid", pPa, t, rho, mu, cp, k, 2.8e-3);
    }
}

#endregion

internal sealed record FlowChannelMatch(
    double RadiusM,
    double DiameterM,
    double AxialLengthM,
    double CrossSectionAreaM2,
    double LateralAreaM2,
    double[] AxisDirection,
    double? ConcentricOuterRadiusM);

internal sealed record FlowGeometryMetrics(
    string DocumentType,
    double BboxMinX,
    double BboxMinY,
    double BboxMinZ,
    double BboxMaxX,
    double BboxMaxY,
    double BboxMaxZ,
    double LengthXM,
    double LengthYM,
    double LengthZM,
    double EnvelopeVolumeM3,
    double SolidVolumeM3,
    double TotalSurfaceAreaM2,
    double HydraulicDiameterM,
    double CharacteristicLengthM,
    double FlowCrossSectionAreaM2,
    double WettedAreaM2,
    double FrontalAreaM2,
    double WallThicknessM,
    double[] FlowDirection,
    FlowChannelMatch? PrimaryInternalBore,
    string GeometrySourceNote,
    string FlowDirectionSource = "provided",
    double[]? EndDisplacementM = null);

internal sealed record FlowEnds(List<FlowBcSpec> Inlet, List<FlowBcSpec> Outlet)
{
    internal static FlowEnds Resolve(FlowProjectState project)
    {
        var bcs = project.BoundaryConditions;
        var incoming = bcs.Where(b => b.Kind is FlowBcKind.InletMassFlow or FlowBcKind.InletVolumeFlow
            or FlowBcKind.InletVelocity or FlowBcKind.TotalPressure).ToList();
        var outgoing = bcs.Where(b => b.Kind is FlowBcKind.OutletMassFlow or FlowBcKind.OutletVolumeFlow
            or FlowBcKind.OutletVelocity or FlowBcKind.EnvironmentPressure).ToList();
        var pressure = bcs.Where(b => b.Kind == FlowBcKind.StaticPressure).ToList();
        if (pressure.Count == 1)
        {
            if (incoming.Count == 0 && outgoing.Count != 0) incoming.Add(pressure[0]);
            else outgoing.Add(pressure[0]);
        }
        else if (pressure.Count >= 2)
        {
            if (pressure.Count > 2 || incoming.Count + outgoing.Count > 0)
                throw new ArgumentException("内置管流模型无法唯一分配多个压力端面。");
            var s = project.Settings;
            double Position(FlowBcSpec b) => b.Faces.Average(f =>
                f.CentroidM[0]*s.VelocityX + f.CentroidM[1]*s.VelocityY + f.CentroidM[2]*s.VelocityZ);
            if (pressure.All(b => b.Faces.Count > 0) && Math.Abs(Position(pressure[0])-Position(pressure[1])) > 1e-12)
                pressure = pressure.OrderBy(Position).ToList();
            else if (s.Gravity)
                throw new ArgumentException("启用重力时双静压边界需要端面和明确的有向速度，或使用指定入口与环境压力出口。");
            else pressure = pressure.OrderByDescending(b => b.Value).ToList();
            incoming.Add(pressure[0]);
            outgoing.Add(pressure[1]);
        }
        return new(incoming, outgoing);
    }
}

#region Coupled Hydraulic-Thermal Native Solver Engine

internal static class FlowHydraulicThermalSolver
{
    public const string EngineId = "hydraulic_thermal_native";

    public static object Solve(
        string title,
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowNativeProbeResult nativeProbe,
        bool rebuildMesh,
        bool includeGoalHistory,
        int maxIterations = 30)
    {
        if (string.Equals(geom.DocumentType, "drawing", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Flow Simulation 仅支持零件和装配体文档，不支持工程图文档（swDocDRAWING）。");
        int iterLimit = Math.Clamp(maxIterations, 1, 200);
        var s = project.Settings;
        var bcs = project.BoundaryConditions;
        var notes = new List<string>();

        double pRef = s.ReferencePressurePa;
        double tIn = DetermineInletTemperature(project);
        double tBulk = tIn;
        double tOut = tIn;
        double tWallAvg = tIn;
        double tMax = tIn;
        double tMin = tIn;

        double mDot = 0.0;
        double vDot = 0.0;
        double velMean = 0.0;
        double velMax = 0.0;
        double re = 0.0;
        double fDarcy = 0.0;
        double dP = 0.0;
        double pIn = pRef;
        double pOut = pRef;
        double dragForceN = 0.0;
        double pr = 0.0;
        double nu = 0.0;
        double hConv = 0.0;
        double uEff = 0.0;
        double qTotalW = 0.0;
        double rSolidKPerW = 0.0;
        string flowRegime = "quiescent";

        var solidProps = s.HeatConduction ? FlowMediaCatalog.EvaluateSolid(s.DefaultSolid) : null;

        // 计算可施加的热载荷与边界温度条件
        var heatFluxBcs = bcs.Where(b => b.Kind == FlowBcKind.HeatFlux).ToList();
        var totalHeatBcs = bcs.Where(b => b.Kind == FlowBcKind.TotalHeatFlow).ToList();
        var wallTempBcs = bcs.Where(b => b.Kind == FlowBcKind.WallTemperature).ToList();
        var convBcs = bcs.Where(b => b.Kind == FlowBcKind.ConvectionWall).ToList();

        double heatedArea = ResolveHeatedArea(geom, heatFluxBcs, wallTempBcs, convBcs);
        double fixedHeatW = heatFluxBcs.Sum(b => b.Value * (b.Faces.Count > 0 ? b.TotalFaceAreaM2 : heatedArea))
                          + totalHeatBcs.Sum(b => b.Value);

        var iterationHistory = new List<object>();
        const double toleranceK = 1e-3;
        double residualK = 0;
        double? prescribedIn = null, prescribedOut = null;
        int iterations = 0;
        bool converged = false;
        bool clipped = false;

        // 多轮热物性-流动-换热外迭代耦合（更新 T_bulk 对应的 mu(T), rho(T), cp(T), k(T)），带收敛早停
        for (var iter = 1; iter <= iterLimit; iter++)
        {
            var props = FlowMediaCatalog.EvaluateFluid(s.Fluid, 0.5 * (pIn + pOut), tBulk);
            pr = props.PrandtlNumber;

            // 1) 求解流动与阻力特性
            SolveHydraulicsStep(
                project, geom, props, bcs,
                out prescribedIn, out prescribedOut, out mDot, out vDot, out velMean, out velMax,
                out re, out fDarcy, out dP, out pIn, out pOut, out dragForceN, out flowRegime, notes);

            // 2) 求解对流换热 Nu & h
            ComputeHeatTransfer(
                project, geom, props, velMean, re, fDarcy, tWallAvg, tIn,
                out nu, out hConv);

            // 3) 固体导热热阻耦合（开启 heatConduction 时）
            if (s.HeatConduction && solidProps is not null)
            {
                rSolidKPerW = geom.WallThicknessM / Math.Max(solidProps.ThermalConductivityWPerMK * heatedArea, 1e-12);
                double rConv = 1.0 / Math.Max(hConv * heatedArea, 1e-12);
                uEff = 1.0 / (heatedArea * (rConv + rSolidKPerW));
            }
            else
            {
                rSolidKPerW = 0.0;
                uEff = hConv;
            }

            // 4) 求解能量守恒与壁面/出口温度
            SolveThermalBalanceStep(
                props, mDot, fixedHeatW, heatedArea, hConv, uEff,
                tIn, wallTempBcs, convBcs, s.Radiation,
                out tOut, out tWallAvg, out qTotalW, out tMax, out tMin, notes);

            var rawBulk = 0.5 * (tIn + tOut);
            FlowValidation.RequireFinite(rawBulk, "bulkTemperatureK");
            var nextBulk = Math.Clamp(rawBulk, 150.0, 2200.0);
            clipped = rawBulk != nextBulk;
            iterations = iter;
            var deltaBulk = Math.Abs(rawBulk - tBulk);
            tBulk = nextBulk;

            if (includeGoalHistory)
            {
                iterationHistory.Add(new
                {
                    iteration = iter,
                    bulkTemperatureK = Math.Round(tBulk, 4),
                    pressureDropPa = Math.Round(dP, 4),
                    reynoldsNumber = Math.Round(re, 2),
                    nusseltNumber = Math.Round(nu, 4),
                    heatTransferCoeffWPerM2K = Math.Round(hConv, 4),
                    maxTemperatureK = Math.Round(tMax, 4),
                    bulkTempResidualK = Math.Round(deltaBulk, 6),
                });
            }

            residualK = deltaBulk;
            converged = !clipped && iter >= 2 && residualK < toleranceK;
            if (converged)
                break;
        }

        var finalProps = FlowMediaCatalog.EvaluateFluid(s.Fluid, 0.5 * (pIn + pOut), tBulk);
        var enthalpyRiseW = mDot > 0 ? mDot * finalProps.SpecificHeatJPerKgK * (tOut - tIn) : qTotalW;
        var heatInW = qTotalW >= 0 ? qTotalW : 0.0;
        var heatOutW = qTotalW >= 0 ? enthalpyRiseW : -qTotalW;
        var heatImbalanceW = qTotalW - enthalpyRiseW;

        var massIn = prescribedIn ?? mDot;
        var massOut = prescribedOut ?? mDot;
        if (!converged) notes.Add("未满足温度残差阈值，结果仅用于诊断。");
        var evaluatedGoals = EvaluateAllGoals(
            project, geom, finalProps, mDot, vDot, velMean, velMax,
            pIn, pOut, dP, dragForceN, re, pr, nu, hConv,
            tIn, tOut, tBulk, tWallAvg, tMax, tMin, qTotalW, heatedArea, converged);

        return new
        {
            engine = EngineId,
            resultKind = "engineering_estimate",
            meshApplied = false,
            converged, iterations, bulkTempResidualK = residualK, toleranceK,
            stopReason = converged ? "tolerance" : clipped ? "temperature_range" : "iteration_limit",
            documentTitle = title,
            project = project.Name,
            analysisType = s.AnalysisType == FlowAnalysisKind.Internal ? "internal" : "external",
            rebuildMesh,
            meshLevel = project.Mesh.MeshLevel,
            nativeAttempt = nativeProbe.ToSummary(),
            geometry = new
            {
                documentType = geom.DocumentType,
                boundingBoxM = new
                {
                    min = new[] { Math.Round(geom.BboxMinX, 6), Math.Round(geom.BboxMinY, 6), Math.Round(geom.BboxMinZ, 6) },
                    max = new[] { Math.Round(geom.BboxMaxX, 6), Math.Round(geom.BboxMaxY, 6), Math.Round(geom.BboxMaxZ, 6) },
                    size = new[] { Math.Round(geom.LengthXM, 6), Math.Round(geom.LengthYM, 6), Math.Round(geom.LengthZM, 6) },
                },
                solidVolumeM3 = geom.SolidVolumeM3,
                envelopeVolumeM3 = geom.EnvelopeVolumeM3,
                totalSurfaceAreaM2 = Math.Round(geom.TotalSurfaceAreaM2, 8),
                hydraulicDiameterM = Math.Round(geom.HydraulicDiameterM, 6),
                characteristicLengthM = Math.Round(geom.CharacteristicLengthM, 6),
                flowCrossSectionAreaM2 = Math.Round(geom.FlowCrossSectionAreaM2, 9),
                wettedHeatTransferAreaM2 = Math.Round(geom.WettedAreaM2, 8),
                frontalAreaM2 = Math.Round(geom.FrontalAreaM2, 8),
                wallThicknessM = Math.Round(geom.WallThicknessM, 6),
                flowDirectionSource = geom.FlowDirectionSource,
                endDisplacementM = geom.EndDisplacementM,
                flowDirection = geom.FlowDirection.Select(v => Math.Round(v, 4)).ToArray(),
                geometryInferenceSource = geom.GeometrySourceNote,
            },
            fluidProperties = finalProps.ToSummary(),
            solidMaterial = solidProps is null ? null : new
            {
                name = solidProps.Name,
                thermalConductivityWPerMK = solidProps.ThermalConductivityWPerMK,
                conductionResistanceKPerW = FlowValidation.SafeFinite(rSolidKPerW),
            },
            flow = new
            {
                flowRegime,
                pressureDropPa = Math.Round(FlowValidation.SafeFinite(dP), 4),
                inletPressurePa = Math.Round(FlowValidation.SafeFinite(pIn), 4),
                outletPressurePa = Math.Round(FlowValidation.SafeFinite(pOut), 4),
                meanVelocityMS = Math.Round(FlowValidation.SafeFinite(velMean), 6),
                maxVelocityMS = Math.Round(FlowValidation.SafeFinite(velMax), 6),
                massFlowKgS = FlowValidation.SafeFinite(mDot),
                volumeFlowM3S = FlowValidation.SafeFinite(vDot),
                reynoldsNumber = Math.Round(FlowValidation.SafeFinite(re), 3),
                darcyFrictionFactor = Math.Round(FlowValidation.SafeFinite(fDarcy), 6),
                dragForceN = Math.Round(FlowValidation.SafeFinite(dragForceN), 6),
            },
            thermal = new
            {
                prandtlNumber = Math.Round(FlowValidation.SafeFinite(pr), 4),
                nusseltNumber = Math.Round(FlowValidation.SafeFinite(nu), 4),
                heatTransferCoeffWPerM2K = Math.Round(FlowValidation.SafeFinite(hConv), 4),
                effectiveOverallU_WPerM2K = Math.Round(FlowValidation.SafeFinite(uEff), 4),
                inletTemperatureK = Math.Round(tIn, 4),
                outletBulkTemperatureK = Math.Round(FlowValidation.SafeFinite(tOut, tIn), 4),
                avgFluidTemperatureK = Math.Round(FlowValidation.SafeFinite(tBulk, tIn), 4),
                avgWallTemperatureK = Math.Round(FlowValidation.SafeFinite(tWallAvg, tIn), 4),
                minTemperatureK = Math.Round(FlowValidation.SafeFinite(tMin, tIn), 4),
                maxTemperatureK = Math.Round(FlowValidation.SafeFinite(tMax, tIn), 4),
                totalHeatTransferW = Math.Round(FlowValidation.SafeFinite(qTotalW), 6),
            },
            boundaryBalance = new
            {
                massInKgS = massIn, massOutKgS = massOut,
                massImbalanceKgS = massIn - massOut,
                inletSpecified = prescribedIn.HasValue, outletSpecified = prescribedOut.HasValue,
                heatInW = Math.Round(FlowValidation.SafeFinite(heatInW), 6),
                heatOutW = Math.Round(FlowValidation.SafeFinite(heatOutW), 6),
                fluidEnthalpyChangeW = Math.Round(FlowValidation.SafeFinite(enthalpyRiseW), 6),
                heatImbalanceW = Math.Round(FlowValidation.SafeFinite(heatImbalanceW), 6),
            },
            goals = evaluatedGoals,
            goalHistory = includeGoalHistory ? iterationHistory.ToArray() : null,
            notes = notes.Distinct().ToArray(),
        };
    }

    private static double DetermineInletTemperature(FlowProjectState project)
    {
        var inletWithTemp = FlowEnds.Resolve(project).Inlet
            .FirstOrDefault(b => b.TemperatureK.HasValue);
        return inletWithTemp?.TemperatureK ?? project.Settings.ReferenceTemperatureK;
    }

    private static double ResolveHeatedArea(
        FlowGeometryMetrics geom,
        List<FlowBcSpec> heatFluxBcs,
        List<FlowBcSpec> wallTempBcs,
        List<FlowBcSpec> convBcs)
    {
        double area = 0;
        foreach (var b in heatFluxBcs.Concat(wallTempBcs).Concat(convBcs))
        {
            if (b.Faces.Count > 0)
                area += b.TotalFaceAreaM2;
        }
        return area > 1e-10 ? area : geom.WettedAreaM2;
    }

    private static void SolveHydraulicsStep(
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        List<FlowBcSpec> bcs,
        out double? prescribedIn,
        out double? prescribedOut,
        out double mDot,
        out double vDot,
        out double velMean,
        out double velMax,
        out double re,
        out double fDarcy,
        out double dP,
        out double pIn,
        out double pOut,
        out double dragForceN,
        out string flowRegime,
        List<string> notes)
    {
        var s = project.Settings;
        var inlets = bcs.Where(b => b.Kind is FlowBcKind.InletMassFlow or FlowBcKind.InletVolumeFlow or FlowBcKind.InletVelocity).ToList();
        var outletsFlow = bcs.Where(b => b.Kind is FlowBcKind.OutletMassFlow or FlowBcKind.OutletVolumeFlow or FlowBcKind.OutletVelocity).ToList();
        var ends = FlowEnds.Resolve(project);
        double? imposedIn = ends.Inlet.Where(b => b.Kind is FlowBcKind.StaticPressure or FlowBcKind.TotalPressure)
            .Select(b => (double?)b.Value).Max();
        double? imposedOut = ends.Outlet.Where(b => b.Kind is FlowBcKind.StaticPressure or FlowBcKind.EnvironmentPressure)
            .Select(b => (double?)b.Value).Min();
        pOut = imposedOut ?? s.ReferencePressurePa;

        double Mass(FlowBcSpec bc) => bc.Kind switch
        {
            FlowBcKind.InletMassFlow or FlowBcKind.OutletMassFlow => bc.Value,
            FlowBcKind.InletVolumeFlow or FlowBcKind.OutletVolumeFlow => bc.Value * props.DensityKgM3,
            _ => bc.Value * props.DensityKgM3 * (bc.Faces.Count > 0 ? bc.TotalFaceAreaM2 : geom.FlowCrossSectionAreaM2)
        };
        prescribedIn = inlets.Count == 0 ? null : inlets.Sum(Mass);
        prescribedOut = outletsFlow.Count == 0 ? null : outletsFlow.Sum(Mass);
        if (prescribedIn is double input && prescribedOut is double output &&
            Math.Abs(input - output) > Math.Max(1e-9, Math.Max(input, output) * 1e-6))
            throw new ArgumentException($"稳态质量流量冲突：入口 {input:G9} kg/s，出口 {output:G9} kg/s，差值 {input-output:G9} kg/s。");
        double mDotSum = prescribedIn ?? prescribedOut ?? 0;
        bool hasPrescribedFlow = prescribedIn.HasValue || prescribedOut.HasValue;
        if (!hasPrescribedFlow && s.AnalysisType == FlowAnalysisKind.External)
        {
            var freeStreamV = Math.Sqrt(s.VelocityX * s.VelocityX + s.VelocityY * s.VelocityY + s.VelocityZ * s.VelocityZ);
            if (freeStreamV > 1e-9)
            {
                hasPrescribedFlow = true;
                mDotSum = props.DensityKgM3 * freeStreamV * geom.FrontalAreaM2;
            }
        }

        double epsRel = Math.Clamp(s.WallRoughnessM / Math.Max(geom.HydraulicDiameterM, 1e-7), 0.0, 0.05);
        double hydrostaticDp = 0.0;
        if (s.Gravity)
        {
            if (geom.FlowDirectionSource == "unsigned_geometry")
                throw new ArgumentException("重力计算需要已知进出口方向，不能由无向孔轴推断。");
            double[] delta = geom.EndDisplacementM ?? geom.FlowDirection.Select(d => d * geom.CharacteristicLengthM).ToArray();
            hydrostaticDp = -props.DensityKgM3 * (s.GravityVectorMS2[0] * delta[0] +
                s.GravityVectorMS2[1] * delta[1] + s.GravityVectorMS2[2] * delta[2]);
        }

        double rotHeadPa = 0.0;
        if (s.Rotation && Math.Abs(s.AngularVelocityRadS) > 1e-9)
        {
            var rEff = 0.5 * geom.HydraulicDiameterM;
            rotHeadPa = 0.5 * props.DensityKgM3 * s.AngularVelocityRadS * s.AngularVelocityRadS * rEff * rEff;
        }

        if (hasPrescribedFlow)
        {
            mDot = Math.Max(mDotSum, 0.0);
            vDot = mDot / Math.Max(props.DensityKgM3, 1e-9);
            var areaRef = s.AnalysisType == FlowAnalysisKind.External ? geom.FrontalAreaM2 : geom.FlowCrossSectionAreaM2;
            velMean = vDot / Math.Max(areaRef, 1e-10);
            var lenScale = s.AnalysisType == FlowAnalysisKind.External ? geom.CharacteristicLengthM : geom.HydraulicDiameterM;
            re = props.DensityKgM3 * velMean * lenScale / Math.Max(props.DynamicViscosityPaS, 1e-12);

            fDarcy = ComputeFrictionFactor(re, epsRel, s.FlowType, out flowRegime);
            velMax = flowRegime == "laminar" ? 2.0 * velMean : 1.22 * velMean;

            if (s.AnalysisType == FlowAnalysisKind.Internal)
            {
                dP = fDarcy * (geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7))
                         * (0.5 * props.DensityKgM3 * velMean * velMean)
                     + hydrostaticDp + rotHeadPa;
                dragForceN = dP * geom.FlowCrossSectionAreaM2;
            }
            else
            {
                double cd = EstimateExternalDragCoeff(re, geom);
                double dynP = 0.5 * props.DensityKgM3 * velMean * velMean;
                dragForceN = cd * dynP * geom.FrontalAreaM2;
                dP = dynP * cd + hydrostaticDp;
            }

            if (imposedIn.HasValue && !imposedOut.HasValue)
            {
                double kineticHead = ends.Inlet.Any(b => b.Kind == FlowBcKind.TotalPressure)
                    ? 0.5 * props.DensityKgM3 * velMean * velMean : 0;
                pOut = imposedIn.Value - kineticHead - dP;
            }
            pIn = pOut + dP;
            return;
        }

        // Use the same signed driving head at the branch, initial estimate and every iteration.
        if (imposedIn.HasValue)
        {
            dP = imposedIn.Value - pOut;
            pIn = imposedIn.Value;
            double head = dP - hydrostaticDp - rotHeadPa;
            if (head < -1e-6) throw new InvalidOperationException("有效压头反向，内置估算不支持逆流，请核对边界方向。");
            if (head <= 1e-6)
            {
                velMean = velMax = re = fDarcy = mDot = vDot = dragForceN = 0;
                flowRegime = "hydrostatic";
                return;
            }
            // Only an imposed total inlet pressure includes the kinetic head.
            double kinetic = ends.Inlet.Any(b => b.Kind == FlowBcKind.TotalPressure) ? 1.0 : 0.0;
            double vGuess = Math.Sqrt(2.0 * head / Math.Max(props.DensityKgM3 * (kinetic + 0.03 * geom.CharacteristicLengthM / geom.HydraulicDiameterM), 1e-9));
            for (var k = 0; k < 25; k++)
            {
                double reGuess = props.DensityKgM3 * vGuess * geom.HydraulicDiameterM / Math.Max(props.DynamicViscosityPaS, 1e-12);
                double fGuess = ComputeFrictionFactor(reGuess, epsRel, s.FlowType, out _);
                double kLoss = fGuess * (geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7)) + kinetic;
                double vNext = Math.Sqrt(head * 2.0 / Math.Max(props.DensityKgM3 * kLoss, 1e-9));
                vGuess = 0.5 * (vGuess + vNext);
            }

            velMean = vGuess;
            pIn -= kinetic * 0.5 * props.DensityKgM3 * velMean * velMean;
            dP = pIn - pOut;
            var areaRef = s.AnalysisType == FlowAnalysisKind.External ? geom.FrontalAreaM2 : geom.FlowCrossSectionAreaM2;
            vDot = velMean * areaRef;
            mDot = vDot * props.DensityKgM3;
            re = props.DensityKgM3 * velMean * (s.AnalysisType == FlowAnalysisKind.External ? geom.CharacteristicLengthM : geom.HydraulicDiameterM)
                 / Math.Max(props.DynamicViscosityPaS, 1e-12);
            fDarcy = ComputeFrictionFactor(re, epsRel, s.FlowType, out flowRegime);
            velMax = flowRegime == "laminar" ? 2.0 * velMean : 1.22 * velMean;
            dragForceN = dP * areaRef;
            return;
        }

        // 零强制流动：纯自然对流或静止基线
        mDot = 0.0;
        vDot = 0.0;
        velMean = 0.0;
        velMax = 0.0;
        re = 0.0;
        fDarcy = 0.0;
        dP = hydrostaticDp;
        pIn = pOut + dP;
        dragForceN = 0.0;
        flowRegime = s.Gravity ? "natural_convection_or_quiescent" : "quiescent";
        notes.Add("未设置流量、速度或非零压差边界条件，当前按静止/自然对流状态计算。");
    }

    private static double ComputeFrictionFactor(
        double re, double epsRel, FlowRegimeSetting setting, out string regime)
    {
        if (re <= 1e-9)
        {
            regime = "quiescent";
            return 0.0;
        }

        if (setting == FlowRegimeSetting.Laminar || (setting == FlowRegimeSetting.LaminarAndTurbulent && re < 2300.0))
        {
            regime = "laminar";
            return 64.0 / Math.Max(re, 1e-6);
        }

        if (setting == FlowRegimeSetting.Turbulent || re >= 4000.0)
        {
            regime = re >= 4000.0 || setting == FlowRegimeSetting.Turbulent ? "turbulent" : "transitional";
            // Haaland 显式 Colebrook-White 近似
            var term = Math.Pow(epsRel / 3.7, 1.11) + 6.9 / Math.Max(re, 100.0);
            var invSqrtF = -1.8 * Math.Log10(Math.Max(term, 1e-12));
            return 1.0 / (invSqrtF * invSqrtF);
        }

        // 过渡区 2300 <= Re < 4000：Churchill 1977 平滑全区公式
        regime = "transitional";
        var a = Math.Pow(2.457 * Math.Log(1.0 / (Math.Pow(7.0 / re, 0.9) + 0.27 * epsRel)), 16.0);
        var b = Math.Pow(37530.0 / re, 16.0);
        return 8.0 * Math.Pow(Math.Pow(8.0 / re, 12.0) + Math.Pow(a + b, -1.5), 1.0 / 12.0);
    }

    private static double EstimateExternalDragCoeff(double re, FlowGeometryMetrics geom)
    {
        if (re <= 1e-6) return 0.0;
        var minCross = Math.Max(Math.Min(geom.LengthXM, Math.Min(geom.LengthYM, geom.LengthZM)), 1e-6);
        var aspect = geom.CharacteristicLengthM / minCross;
        if (aspect > 4.0)
        {
            // 顺流细长平板/柱体摩擦阻力为主
            double cf = re < 5e5 ? 1.328 / Math.Sqrt(re) : 0.074 / Math.Pow(re, 0.2);
            return Math.Max(cf * (geom.TotalSurfaceAreaM2 / Math.Max(geom.FrontalAreaM2, 1e-9)), 0.05);
        }

        // 钝体/圆柱绕流经验阻力系数曲线
        if (re < 1.0) return 24.0 / re;
        if (re < 1e3) return 24.0 / re * (1.0 + 0.15 * Math.Pow(re, 0.687));
        if (re < 2e5) return 0.44 + 0.55 / Math.Max(aspect, 1.0);
        return 0.25 + 0.2 / Math.Max(aspect, 1.0);
    }

    private static void ComputeHeatTransfer(
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        double velMean,
        double re,
        double fDarcy,
        double tWallGuessK,
        double tFluidInK,
        out double nu,
        out double hConv)
    {
        var s = project.Settings;
        double pr = props.PrandtlNumber;
        double lRef = s.AnalysisType == FlowAnalysisKind.Internal ? geom.HydraulicDiameterM : geom.CharacteristicLengthM;

        if (re <= 1e-3 || velMean <= 1e-6)
        {
            if (s.Gravity)
            {
                double gMag = Math.Sqrt(
                    s.GravityVectorMS2[0] * s.GravityVectorMS2[0] +
                    s.GravityVectorMS2[1] * s.GravityVectorMS2[1] +
                    s.GravityVectorMS2[2] * s.GravityVectorMS2[2]);
                double dT = Math.Max(Math.Abs(tWallGuessK - tFluidInK), 1.0);
                double ra = gMag * props.ThermalExpansionPerK * dT * Math.Pow(lRef, 3.0)
                          / Math.Max(props.KinematicViscosityM2S * props.ThermalDiffusivityM2S, 1e-18);
                // Churchill-Chu 自然对流准则关联式
                double rootNu = 0.60 + 0.387 * Math.Pow(ra, 1.0 / 6.0) / Math.Pow(1.0 + Math.Pow(0.559 / pr, 9.0 / 16.0), 8.0 / 27.0);
                nu = rootNu * rootNu;
            }
            else
            {
                nu = s.AnalysisType == FlowAnalysisKind.Internal ? 3.66 : 2.0;
            }

            hConv = nu * props.ThermalConductivityWPerMK / Math.Max(lRef, 1e-7);
            return;
        }

        if (s.AnalysisType == FlowAnalysisKind.Internal)
        {
            double gz = re * pr * (geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7));
            double nuLam = 3.66 + (0.0668 * gz) / (1.0 + 0.04 * Math.Pow(Math.Max(gz, 0.0), 2.0 / 3.0));

            if (s.FlowType == FlowRegimeSetting.Laminar || (s.FlowType == FlowRegimeSetting.LaminarAndTurbulent && re < 2300.0))
            {
                nu = nuLam;
            }
            else if (re >= 4000.0 || s.FlowType == FlowRegimeSetting.Turbulent)
            {
                double reEff = Math.Max(re, 2301.0);
                double f8 = fDarcy / 8.0;
                double gnielinski = (f8 * Math.Max(reEff - 1000.0, 100.0) * pr)
                                  / (1.0 + 12.7 * Math.Sqrt(Math.Max(f8, 1e-8)) * (Math.Pow(pr, 2.0 / 3.0) - 1.0));
                double entranceFactor = 1.0 + Math.Pow(geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7), 2.0 / 3.0);
                double nuTurb = gnielinski * entranceFactor;

                // 若 Re 在 2300..4000 或 Pr 超越 Gnielinski 典型范围时保持平滑物理下界
                double dittus = 0.023 * Math.Pow(reEff, 0.8) * Math.Pow(pr, 0.4);
                nu = Math.Max(nuLam, re >= 3000.0 ? nuTurb : dittus);
            }
            else
            {
                // 过渡区 2300 <= Re < 4000 线性-三次平滑插值
                double gamma = (re - 2300.0) / 1700.0;
                double fTurb = ComputeFrictionFactor(4000.0, 0.0, FlowRegimeSetting.Turbulent, out _);
                double f8 = fTurb / 8.0;
                double nu4000 = (f8 * 3000.0 * pr) / (1.0 + 12.7 * Math.Sqrt(f8) * (Math.Pow(pr, 2.0 / 3.0) - 1.0))
                              * (1.0 + Math.Pow(geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7), 2.0 / 3.0));
                nu = nuLam + gamma * Math.Max(nu4000 - nuLam, 0.0);
            }
        }
        else
        {
            // 外部流：平板混合边界层 + 圆柱/钝体 Churchill-Bernstein 取代表性混合值
            double nuPlate = re < 5e5
                ? 0.664 * Math.Sqrt(re) * Math.Pow(pr, 1.0 / 3.0)
                : Math.Max(0.037 * Math.Pow(re, 0.8) - 871.0, 10.0) * Math.Pow(pr, 1.0 / 3.0);

            double reD = re * (geom.HydraulicDiameterM / Math.Max(geom.CharacteristicLengthM, 1e-7));
            double nuCyl = 0.3 + (0.62 * Math.Sqrt(reD) * Math.Pow(pr, 1.0 / 3.0))
                         / Math.Pow(1.0 + Math.Pow(0.4 / pr, 2.0 / 3.0), 0.25)
                         * Math.Pow(1.0 + Math.Pow(reD / 282000.0, 0.625), 0.8);

            var aspect = geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7);
            var wPlate = aspect > 2.5 ? 0.8 : 0.4;
            nu = wPlate * nuPlate + (1.0 - wPlate) * (nuCyl * (geom.CharacteristicLengthM / Math.Max(geom.HydraulicDiameterM, 1e-7)));
        }

        hConv = Math.Max(nu * props.ThermalConductivityWPerMK / Math.Max(lRef, 1e-7), 0.1);
    }

    private static void SolveThermalBalanceStep(
        FlowFluidProps props,
        double mDot,
        double fixedHeatW,
        double heatedArea,
        double hConv,
        double uEff,
        double tIn,
        List<FlowBcSpec> wallTempBcs,
        List<FlowBcSpec> convBcs,
        bool radiation,
        out double tOut,
        out double tWallAvg,
        out double qTotalW,
        out double tMax,
        out double tMin,
        List<string> notes)
    {
        double mCp = mDot * props.SpecificHeatJPerKgK;
        qTotalW = fixedHeatW;
        tOut = tIn;
        tWallAvg = tIn;

        if (mCp > 1e-9)
        {
            double qFromFixedTemp = 0.0;
            if (wallTempBcs.Count > 0)
            {
                double areaW = wallTempBcs.Sum(b => b.Faces.Count > 0 ? b.TotalFaceAreaM2 : heatedArea / wallTempBcs.Count);
                double tTarget = wallTempBcs.Average(b => b.TemperatureK ?? b.Value);
                double ntu = uEff * areaW / mCp;
                double eff = 1.0 - Math.Exp(-Math.Min(ntu, 50.0));
                qFromFixedTemp = mCp * (tTarget - tIn) * eff;
                tWallAvg = tTarget;
            }

            double qFromConv = 0.0;
            if (convBcs.Count > 0)
            {
                double areaC = convBcs.Sum(b => b.Faces.Count > 0 ? b.TotalFaceAreaM2 : heatedArea / convBcs.Count);
                double hExt = Math.Max(convBcs.Average(b => b.HeatTransferCoeffWPerM2K ?? b.Value), 1e-6);
                double tExt = convBcs.Average(b => b.ExternalTemperatureK ?? tIn);
                double uOverall = 1.0 / (1.0 / Math.Max(uEff, 1e-9) + 1.0 / hExt);
                double ntu = uOverall * areaC / mCp;
                double eff = 1.0 - Math.Exp(-Math.Min(ntu, 50.0));
                qFromConv = mCp * (tExt - tIn) * eff;
            }

            qTotalW = fixedHeatW + qFromFixedTemp + qFromConv;
            tOut = tIn + qTotalW / mCp;
            double tBulkMean = 0.5 * (tIn + tOut);

            if (wallTempBcs.Count == 0)
                tWallAvg = tBulkMean + qTotalW / Math.Max(uEff * heatedArea, 1e-9);
        }
        else
        {
            // 无流通质量流量时按纯静对流/表面散热平衡估算稳态壁温
            if (wallTempBcs.Count > 0)
            {
                tWallAvg = wallTempBcs.Average(b => b.TemperatureK ?? b.Value);
                qTotalW = fixedHeatW + uEff * heatedArea * (tWallAvg - tIn);
                tOut = tIn;
            }
            else if (Math.Abs(fixedHeatW) > 1e-9)
            {
                double hLoss = Math.Max(hConv + (radiation ? 5.0 : 0.0), 5.0);
                tWallAvg = tIn + fixedHeatW / Math.Max(hLoss * heatedArea, 1e-9);
                tOut = tIn;
                notes.Add("静止介质热载荷采用自然对流/辐射等效表面散热系数估算稳态温升。");
            }
        }

        // 局部热点余量：恒热流管道末端壁温较平均流体温差略高
        double tOutletWall = tOut + (mCp > 1e-9 && wallTempBcs.Count == 0
            ? fixedHeatW / Math.Max(uEff * heatedArea, 1e-9)
            : 0.0);

        tMax = Math.Max(Math.Max(tIn, tOut), Math.Max(tWallAvg, tOutletWall));
        tMin = Math.Min(Math.Min(tIn, tOut), Math.Min(tWallAvg, tOutletWall));
    }

    private static object[] EvaluateAllGoals(
        FlowProjectState project,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        double mDot,
        double vDot,
        double velMean,
        double velMax,
        double pIn,
        double pOut,
        double dP,
        double dragForceN,
        double re,
        double pr,
        double nu,
        double hConv,
        double tIn,
        double tOut,
        double tBulk,
        double tWallAvg,
        double tMax,
        double tMin,
        double qTotalW,
        double heatedArea,
        bool converged)
    {
        var results = new List<object>();

        foreach (var goal in project.Goals)
        {
            if (goal.Parameter == FlowGoalParam.PressureDrop && goal.Scope != FlowGoalScope.Global)
                throw new ArgumentException("压差仅支持全局目标。");
            if (goal.Parameter is FlowGoalParam.VelocityX or FlowGoalParam.VelocityY or FlowGoalParam.VelocityZ &&
                goal.CalcType == FlowGoalCalc.Integral && goal.Scope != FlowGoalScope.Surface)
                throw new ArgumentException("速度分量积分需要明确的截面。");
            var (minV, avgV, maxV, bulkV, integV) = ResolveGoalStats(
                project, goal, geom, props, mDot, vDot, velMean, velMax,
                pIn, pOut, dP, dragForceN, re, pr, nu, hConv,
                tIn, tOut, tBulk, tWallAvg, tMax, tMin, qTotalW, heatedArea);

            var chosen = goal.CalcType switch
            {
                FlowGoalCalc.Min => minV,
                FlowGoalCalc.Max => maxV,
                FlowGoalCalc.BulkAverage => bulkV,
                FlowGoalCalc.Integral => integV,
                _ => avgV,
            };

            results.Add(new
            {
                name = goal.Name,
                scope = goal.Scope.ToDisplayPrefix(),
                parameter = goal.Parameter.ToDisplayName(),
                calcType = goal.CalcType.ToDisplayName(),
                value = FlowValidation.SafeFinite(chosen),
                minValue = FlowValidation.SafeFinite(minV),
                avgValue = FlowValidation.SafeFinite(avgV),
                maxValue = FlowValidation.SafeFinite(maxV),
                converged,
            });
        }

        // 若未显式配置目标，也附带核心工程监控摘要目标，便于测试与快速审阅
        if (results.Count == 0)
        {
            results.Add(new { name = "GG Pressure Drop", scope = "GG", parameter = "pressure_drop", calcType = "value", value = Math.Round(dP, 4), minValue = dP, avgValue = dP, maxValue = dP, converged });
            results.Add(new { name = "GG Velocity", scope = "GG", parameter = "velocity", calcType = "average", value = Math.Round(velMean, 6), minValue = 0.0, avgValue = Math.Round(velMean, 6), maxValue = Math.Round(velMax, 6), converged });
            results.Add(new { name = "GG Fluid Temperature", scope = "GG", parameter = "temperature", calcType = "bulk_average", value = Math.Round(tBulk, 4), minValue = Math.Round(tMin, 4), avgValue = Math.Round(tBulk, 4), maxValue = Math.Round(tMax, 4), converged });
            results.Add(new { name = "GG Heat Transfer Rate", scope = "GG", parameter = "heat_transfer_rate", calcType = "integral", value = Math.Round(qTotalW, 6), minValue = Math.Round(qTotalW, 6), avgValue = Math.Round(qTotalW, 6), maxValue = Math.Round(qTotalW, 6), converged });
        }

        return results.ToArray();
    }

    private static (double Min, double Avg, double Max, double Bulk, double Integral) ResolveGoalStats(
        FlowProjectState project,
        FlowGoalSpec goal,
        FlowGeometryMetrics geom,
        FlowFluidProps props,
        double mDot,
        double vDot,
        double velMean,
        double velMax,
        double pIn,
        double pOut,
        double dP,
        double dragForceN,
        double re,
        double pr,
        double nu,
        double hConv,
        double tIn,
        double tOut,
        double tBulk,
        double tWallAvg,
        double tMax,
        double tMin,
        double qTotalW,
        double heatedArea)
    {
        double area = goal.Faces.Count > 0 ? goal.Faces.Sum(f => f.AreaM2) : geom.WettedAreaM2;
        double dynP = 0.5 * props.DensityKgM3 * velMean * velMean;
        double pAvg = 0.5 * (pIn + pOut);

        if (goal.Scope == FlowGoalScope.Surface)
        {
            var endpoints = FlowEnds.Resolve(project);
            bool On(IEnumerable<FlowBcSpec> conditions) => goal.Faces.Count != 0 && goal.Faces.All(face =>
                conditions.SelectMany(b => b.Faces).Any(f => (!string.IsNullOrEmpty(f.FaceId) && f.FaceId == face.FaceId) ||
                    (f.SurfaceKind == face.SurfaceKind && Math.Abs(f.AreaM2 - face.AreaM2) < 1e-12 &&
                     Enumerable.Range(0,3).All(i => Math.Abs(f.CentroidM[i] - face.CentroidM[i]) < 1e-8))));
            bool wall = goal.Parameter is FlowGoalParam.HeatTransferCoefficient or FlowGoalParam.HeatTransferRate
                or FlowGoalParam.HeatFlux or FlowGoalParam.WallTemperature;
            if (wall)
            {
                if (!On(project.BoundaryConditions.Where(b => b.Kind is FlowBcKind.HeatFlux or FlowBcKind.TotalHeatFlow
                    or FlowBcKind.WallTemperature or FlowBcKind.ConvectionWall)))
                    throw new InvalidOperationException("换热目标需要已配置的热边界。");
            }
            else
            {
                bool input = On(endpoints.Inlet), output = On(endpoints.Outlet);
                if (input == output || goal.Parameter == FlowGoalParam.PressureDrop)
                    throw new InvalidOperationException("表面目标无法唯一匹配进出口，内置估算不提供任意局部场。");
                if (goal.Parameter is FlowGoalParam.StaticPressure or FlowGoalParam.Temperature or FlowGoalParam.TotalPressure)
                {
                    double value = goal.Parameter == FlowGoalParam.Temperature ? (input ? tIn : tOut)
                        : (input ? pIn : pOut) + (goal.Parameter == FlowGoalParam.TotalPressure ? dynP : 0);
                    return (value, value, value, value, value * area);
                }
            }
        }
        if (goal.Parameter is FlowGoalParam.VelocityX or FlowGoalParam.VelocityY or FlowGoalParam.VelocityZ)
        {
            if (geom.FlowDirectionSource == "unsigned_geometry")
                throw new InvalidOperationException("速度分量需要明确的流动方向。");
            int axis = goal.Parameter == FlowGoalParam.VelocityX ? 0 : goal.Parameter == FlowGoalParam.VelocityY ? 1 : 2;
            double mean = velMean * geom.FlowDirection[axis], peak = velMax * geom.FlowDirection[axis];
            return (Math.Min(0, peak), mean, Math.Max(0, peak), mean, mean * area);
        }
        double low = Math.Min(pOut,pIn), high = Math.Max(pOut,pIn);
        return goal.Parameter switch
        {
            FlowGoalParam.PressureDrop => (dP, dP, dP, dP, dP),
            FlowGoalParam.StaticPressure => (low, pAvg, high, pAvg, pAvg * area),
            FlowGoalParam.TotalPressure => (low + dynP, pAvg + dynP, high + dynP, pAvg + dynP, (pAvg + dynP) * area),
            FlowGoalParam.DynamicPressure => (0.0, dynP, 0.5 * props.DensityKgM3 * velMax * velMax, dynP, dynP * area),
            FlowGoalParam.Velocity => (0.0, velMean, velMax, velMean, velMean * area),
            FlowGoalParam.Temperature => (tMin, tBulk, tMax, tBulk, tBulk),
            FlowGoalParam.WallTemperature => (tWallAvg, tWallAvg, tMax, tWallAvg, tWallAvg),
            FlowGoalParam.MassFlow => (mDot, mDot, mDot, mDot, mDot),
            FlowGoalParam.VolumeFlow => (vDot, vDot, vDot, vDot, vDot),
            FlowGoalParam.HeatTransferRate => (qTotalW, qTotalW, qTotalW, qTotalW, qTotalW),
            FlowGoalParam.HeatFlux => (qTotalW / heatedArea, qTotalW / heatedArea, qTotalW / heatedArea, qTotalW / heatedArea, qTotalW),
            FlowGoalParam.HeatTransferCoefficient => (hConv, hConv, hConv, hConv, hConv),
            FlowGoalParam.ReynoldsNumber => (re, re, re, re, re),
            FlowGoalParam.PrandtlNumber => (pr, pr, pr, pr, pr),
            FlowGoalParam.NusseltNumber => (nu, nu, nu, nu, nu),
            FlowGoalParam.Force => (dragForceN, dragForceN, dragForceN, dragForceN, dragForceN),
            FlowGoalParam.Density => (props.DensityKgM3, props.DensityKgM3, props.DensityKgM3, props.DensityKgM3, props.DensityKgM3 * geom.SolidVolumeM3),
            _ => (0, 0, 0, 0, 0),
        };
    }
}

#endregion

internal sealed record FlowNativeProbeResult(
    bool Available,
    bool AddInLoaded,
    bool NikApiAvailable,
    bool AddInLoadRejected,
    string? AddInVersion,
    string Diagnostic)
{
    public static FlowNativeProbeResult Local { get; } = new(
        false, false, false, false, null,
        "会话输入仅用于内置工程估算，未向原生 Flow 工程写入参数或网格。");

    public object ToSummary() => new
    {
        attempted = !ReferenceEquals(this, Local),
        available = Available,
        addInLoaded = AddInLoaded,
        nikApiAvailable = NikApiAvailable,
        version = AddInVersion,
        diagnostic = Diagnostic,
    };
}
