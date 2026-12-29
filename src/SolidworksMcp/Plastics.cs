using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // ======================== SOLIDWORKS Plastics Constants ========================

    static string PlasticsSimpoeWorksProgId => SwCompatibility.Profile.PlasticsProgId;
    static string PlasticsSimpoeWrapperProgId => SwCompatibility.Profile.WrapperProgId;
    static string? PlasticsSimpoeWorksClsid => SwCompatibility.RegisteredClass(PlasticsSimpoeWorksProgId);
    static string? PlasticsSimpoeWrapperClsid => SwCompatibility.RegisteredClass(PlasticsSimpoeWrapperProgId);
    const double PlasticsAtmosphericPressurePa = 101325.0;
    const double PlasticsTaitConstantC = 0.0894;

    static readonly string[] PlasticsChildProcessNames =
    [
        "SimpoeWrapperx64",
        "packw",
        "cool",
        "warp"
    ];

    // ======================== Plastics Domain Records ========================

    internal sealed record PlasticsCrossWlfParams(
        string ModelKind,
        double D1PaS,
        double D2K,
        double D3KPerPa,
        double A1,
        double A2K,
        double TauStarPa,
        double PowerLawN);

    internal sealed record PlasticsTaitPvtParams(
        string ModelKind,
        double B1mM3PerKg,
        double B2mM3PerKgK,
        double B3mPa,
        double B4mPerK,
        double B1sM3PerKg,
        double B2sM3PerKgK,
        double B3sPa,
        double B4sPerK,
        double B5K,
        double B6KPerPa,
        double B7M3PerKg,
        double B8PerK,
        double B9PerPa);

    internal sealed record PlasticsPolymerRecord(
        string Id,
        string FamilyName,
        string Company,
        string GradeName,
        string Source,
        string? KindBlock,
        int GroupNo,
        int MaterialNo,
        double MeltTempC,
        double MoldTempC,
        double EjectTempC,
        double GlassTempC,
        double MeltTempMinC,
        double MeltTempMaxC,
        double MoldTempMinC,
        double MoldTempMaxC,
        double SpecificHeatJPerKgK,
        double ConductivityWPerMK,
        PlasticsCrossWlfParams Viscosity,
        PlasticsTaitPvtParams? Pvt,
        double SolidDensityKgPerM3,
        double MeltDensityKgPerM3,
        double YoungModulusParallelPa,
        double YoungModulusNormalPa,
        double ShearModulusParallelPa,
        double PoissonRatio12,
        double PoissonRatio23,
        double CteParallelPerK,
        double CteNormalPerK,
        double MaxShearRatePerS,
        double MaxShearStressPa,
        double MeltFlowRateGPer10Min,
        double FiberPercent,
        double? OriginalCgsSpecificHeatErgPerGK,
        double? OriginalCgsConductivityErgPerCmSK,
        double? OriginalCgsD1Poise,
        double? OriginalCgsTauStarDynPerCm2,
        double? OriginalCgsYoungModulusDynPerCm2,
        double? OriginalCgsMaxShearStressDynPerCm2);

    internal sealed record PlasticsAuxMaterialRecord(
        string Category,
        int MaterialNo,
        string Name,
        string Source,
        double SpecificHeatJPerKgK,
        double ConductivityWPerMK,
        double DensityKgPerM3,
        double? ViscosityPaS,
        double? YoungModulusPa,
        double? ShearModulusPa,
        double? PoissonRatio,
        double? CtePerK);

    internal sealed record PlasticsRayThicknessMetrics(
        int TotalRays,
        int HitRays,
        double? MinMeasuredMm,
        double? MaxMeasuredMm,
        double? AreaWeightedMeanMm,
        double NominalThicknessMm,
        double EffectiveThickSectionMm,
        double EffectiveThinSectionMm,
        double ThicknessUniformityRatio,
        string Source);

    internal sealed record PlasticsBrepGeometryMetrics(
        int BodyCount,
        string[] BodyNames,
        double VolumeM3,
        double SurfaceAreaM2,
        double[] CenterOfMassM,
        double[] BboxMinM,
        double[] BboxMaxM,
        double[] BboxSpanM,
        double[] MoldOpeningDirectionUnit,
        double ProjectedAreaM2,
        double BboxProjectedAreaM2,
        double[] GateLocationM,
        bool GateAutoSelected,
        double FlowLengthM,
        double EffectiveFlowWidthM,
        double FlowLengthToThicknessRatio,
        int InternalLoopCount,
        int EstimatedThroughObstructionCount,
        PlasticsRayThicknessMetrics Thickness);

    // ======================== Entry Dispatcher ========================

    public object PlasticsRun(
        string? document,
        string action = "analyze",
        string? stages = null,
        string? materialQuery = null,
        string materialCategory = "all",
        string? malPath = null,
        string? materialName = null,
        double? meltTempC = null,
        double? moldTempC = null,
        double? ejectTempC = null,
        double? coolantTempC = null,
        double? fillTimeSec = null,
        double? packTimeSec = null,
        double? packPressureMPa = null,
        double maxInjectionPressureMPa = 180.0,
        double[]? gateLocationMm = null,
        double[]? moldOpeningDirection = null,
        double? wallThicknessMm = null,
        double runnerLengthMm = 0.0,
        double runnerDiameterMm = 6.0,
        string? bodyHandle = null,
        int limit = 20,
        bool requireAddIn = false)
    {
        string act = (action ?? "analyze").Trim().ToLowerInvariant();
        if (act is "probe" or "status")
        {
            return ProbePlasticsEnvironment(querySwSession: app != null);
        }

        if (act is "materials" or "material" or "list_materials" or "search_materials")
        {
            return QueryPlasticsMaterials(materialQuery, materialCategory, malPath, Math.Clamp(limit, 1, 200));
        }

        // A global wrapper batch cannot verify which document and inputs would be used.
        const string nativeUnavailableReason = "Plastics 尚无法逐项回读并核实原生研究参数，未启动批处理。";
        if (requireAddIn) throw new NotSupportedException(nativeUnavailableReason);
        var nativeProbeSummary = new { attempted = false, inputSyncVerified = false };

        string[] resolvedStages = ResolveRequestedStages(act, stages);
        PlasticsNeed(resolvedStages.Length > 0, "未识别有效的注塑分析阶段；支持 fill、pack、cool、warp、all 或 action=analyze/fill/pack/cool/warp。");

        PlasticsNeed(double.IsFinite(maxInjectionPressureMPa) && maxInjectionPressureMPa > 0, "maxInjectionPressureMPa 必须为大于 0 的有限数。");
        PlasticsNeed(double.IsFinite(runnerLengthMm) && runnerLengthMm >= 0, "runnerLengthMm 必须为非负有限数。");
        PlasticsNeed(double.IsFinite(runnerDiameterMm) && runnerDiameterMm > 0, "runnerDiameterMm 必须为大于 0 的有限数。");
        PlasticsNeed(!wallThicknessMm.HasValue || (double.IsFinite(wallThicknessMm.Value) && wallThicknessMm.Value > 0), "wallThicknessMm 必须为大于 0 的有限数。");
        PlasticsNeed(!fillTimeSec.HasValue || (double.IsFinite(fillTimeSec.Value) && fillTimeSec.Value > 0), "fillTimeSec 必须为大于 0 的有限数。");
        PlasticsNeed(!packTimeSec.HasValue || (double.IsFinite(packTimeSec.Value) && packTimeSec.Value >= 0), "packTimeSec 必须为非负有限数。");
        PlasticsNeed(!packPressureMPa.HasValue || (double.IsFinite(packPressureMPa.Value) && packPressureMPa.Value >= 0), "packPressureMPa 必须为非负有限数。");

        PlasticsNeed(app != null, "SOLIDWORKS 未连接；请先调用 sw_connect，或使用 action=probe / action=materials 进行离线环境与材料查询。");
        IModelDoc2 doc = ResolvePlasticsDocument(document, out string docId);

        string installDir = ResolvePlasticsInstallDir();
        string targetMaterial = string.IsNullOrWhiteSpace(materialName) ? "ABS" : materialName.Trim();
        var loadedDb = LoadAllPlasticsMaterials(malPath, installDir);
        PlasticsPolymerRecord polymer = ResolvePolymerMaterial(loadedDb, targetMaterial, out bool matchedExact, out string[] candidateMatches);
        PlasticsAuxMaterialRecord moldMat = ResolveAuxMaterial(loadedDb, "mold", "Steel");
        PlasticsAuxMaterialRecord coolantMat = ResolveAuxMaterial(loadedDb, "coolant", "Water");

        PlasticsBrepGeometryMetrics geom = ExtractBrepMetricsForPlastics(
            doc,
            docId,
            bodyHandle,
            moldOpeningDirection,
            gateLocationMm,
            wallThicknessMm);

        return RunCrossWlfHeleShawPhysicsSimulation(
            doc,
            docId,
            resolvedStages,
            polymer,
            matchedExact,
            candidateMatches,
            moldMat,
            coolantMat,
            geom,
            meltTempC,
            moldTempC,
            ejectTempC,
            coolantTempC,
            fillTimeSec,
            packTimeSec,
            packPressureMPa,
            maxInjectionPressureMPa,
            runnerLengthMm,
            runnerDiameterMm,
            requireAddIn,
            nativeUnavailableReason,
            nativeProbeSummary);
    }

    // ======================== Isolated Native COM Probe & Guard ========================

    static string ResolvePlasticsInstallDir()
    {
        string? env = System.Environment.GetEnvironmentVariable("PLASTICS_INSTALL_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string normalizedEnv = Path.GetFullPath(System.Environment.ExpandEnvironmentVariables(env.Trim().Trim('"')));
            if (Directory.Exists(normalizedEnv))
                return normalizedEnv;
        }

        string? clsid = PlasticsSimpoeWorksClsid;
        if (!string.IsNullOrWhiteSpace(clsid))
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
                string? rawDllPath = (key?.GetValue(null) as string)?.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(rawDllPath))
                {
                    string dllPath = Path.GetFullPath(System.Environment.ExpandEnvironmentVariables(rawDllPath));
                    if (File.Exists(dllPath))
                    {
                        string? dir = Path.GetDirectoryName(dllPath);
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            return Path.GetFullPath(dir);
                    }
                }
            }
            catch { }
        }

        return Path.GetFullPath(Path.Combine(SwCompatibility.InstallDir, "..", "SOLIDWORKS Plastics"));
    }

    static HashSet<int> SnapshotPlasticsChildProcessIds()
    {
        var pids = new HashSet<int>();
        foreach (string procName in PlasticsChildProcessNames)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    using (p) { pids.Add(p.Id); }
                }
            }
            catch { }
        }
        return pids;
    }

    static bool HasPlasticsLicenseRegistryEntry()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SolidWorks\Licenses\Serial Numbers");
            string? serial = key?.GetValue("Plastics") as string;
            return !string.IsNullOrWhiteSpace(serial);
        }
        catch
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? TryGetActivePlasticsAddInObjectNoInlining()
    {
        if (app == null) return null;
        try
        {
            var obj = PlasticsSimpoeWorksClsid is string clsid ? app.GetAddInObject(clsid) : null;
            if (obj != null) return obj;
        }
        catch { }

        try
        {
            return app.GetAddInObject(PlasticsSimpoeWorksProgId);
        }
        catch
        {
            return null;
        }
    }

    object ProbePlasticsEnvironment(bool querySwSession)
    {
        string installDir = ResolvePlasticsInstallDir();
        bool dirExists = Directory.Exists(installDir);
        string simpoeWorksDll = Path.Combine(installDir, "SimpoeWorks.dll");
        string simpoeWrapperExe = Path.Combine(installDir, "SimpoeMV", "SimpoeWrapperx64.exe");
        string fileMal = Path.Combine(installDir, "Standard", "File.MAL");
        string unitStd = Path.Combine(installDir, "Standard", "Unit.STD");
        string filePrc = Path.Combine(installDir, "Standard", "File.PRC");
        string fileMch = Path.Combine(installDir, "Standard", "File.MCH");
        string mbPolymer = Path.Combine(installDir, "MB", "Polymer", "polymermaterial.bin");
        string mbPolymerUser = Path.Combine(installDir, "MB", "Polymer", "polymermaterialuser.bin");
        string mbCoolant = Path.Combine(installDir, "MB", "Coolant", "coolantmaterial.bin");
        string mbMold = Path.Combine(installDir, "MB", "Mold", "moldmaterial.bin");

        var solverVariants = new[] { "b-style", "c-style", "e-style" }
            .Select(style => new
            {
                style,
                packw = File.Exists(Path.Combine(installDir, "Software", style, "packw.exe")),
                cool = File.Exists(Path.Combine(installDir, "Software", style, "cool.exe")),
                warp = File.Exists(Path.Combine(installDir, "Software", style, "warp.exe"))
            })
            .ToArray();

        bool worksRegistered = PlasticsSimpoeWorksClsid != null;
        bool wrapperRegistered = PlasticsSimpoeWrapperClsid != null;
        bool licenseSerialPresent = HasPlasticsLicenseRegistryEntry();
        object? loadedAddIn = querySwSession ? TryGetActivePlasticsAddInObjectNoInlining() : null;

        var db = LoadAllPlasticsMaterials(customMalPath: null, installDir);

        return new
        {
            installDir,
            installDirExists = dirExists,
            simpoeWorks = new
            {
                clsid = PlasticsSimpoeWorksClsid,
                progId = PlasticsSimpoeWorksProgId,
                registered = worksRegistered,
                dllExists = File.Exists(simpoeWorksDll),
                dllPath = simpoeWorksDll,
                loadedInActiveSession = loadedAddIn != null
            },
            simpoeWrapper = new
            {
                clsid = PlasticsSimpoeWrapperClsid,
                progId = PlasticsSimpoeWrapperProgId,
                registered = wrapperRegistered,
                exeExists = File.Exists(simpoeWrapperExe),
                exePath = simpoeWrapperExe
            },
            solvers = solverVariants,
            licenseSerialPresent,
            materialDatabases = new
            {
                standardMalPath = fileMal,
                standardMalExists = File.Exists(fileMal),
                standardMalSizeBytes = File.Exists(fileMal) ? new FileInfo(fileMal).Length : 0,
                unitStdExists = File.Exists(unitStd),
                filePrcExists = File.Exists(filePrc),
                fileMchExists = File.Exists(fileMch),
                mbPolymerBinExists = File.Exists(mbPolymer),
                mbPolymerBinSizeBytes = File.Exists(mbPolymer) ? new FileInfo(mbPolymer).Length : 0,
                mbPolymerUserBinExists = File.Exists(mbPolymerUser),
                mbCoolantBinExists = File.Exists(mbCoolant),
                mbMoldBinExists = File.Exists(mbMold),
                noteMbBinaryFormat = "MB\\*\\*.bin files are encrypted MFC binary databases (SimpoeMPDx64.dll); Standard\\File.MAL is parsed live in CGS and converted to SI, supplemented by the verified built-in SI polymer table."
            },
            parsedCounts = new
            {
                totalPolymersAvailable = db.Polymers.Count,
                fromFileMal = db.Polymers.Count(p => p.Source.Contains("File.MAL", StringComparison.OrdinalIgnoreCase)),
                fromBuiltinReferenceSi = db.Polymers.Count(p => !p.Source.Contains("File.MAL", StringComparison.OrdinalIgnoreCase)),
                moldMaterials = db.MoldMaterials.Count,
                coolantMaterials = db.CoolantMaterials.Count
            },
            activeChildProcesses = SnapshotPlasticsChildProcessIds().Count
        };
    }

    static void PlasticsNeed(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
