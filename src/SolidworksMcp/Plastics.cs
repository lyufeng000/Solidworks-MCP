using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // ======================== SOLIDWORKS Plastics Constants ========================

    const string PlasticsSimpoeWorksClsid = "{10F5A14F-E81C-4323-91C7-4D2FC0D43124}";
    const string PlasticsSimpoeWorksProgId = "SimpoePlastics.SimpoePlastics.33";
    const string PlasticsSimpoeWrapperClsid = "{21EE348A-E4CA-448C-BEFF-ABB0E72DB68B}";
    const string PlasticsSimpoeWrapperProgId = "SimpoeWrapper.SimpoeWrapperClass.33";
    const string PlasticsDefaultInstallDir = @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS Plastics";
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
        PlasticsPolymerRecord polymer = ResolvePolymerMaterial(targetMaterial, malPath, installDir, out bool matchedExact, out string[] candidateMatches);
        PlasticsAuxMaterialRecord moldMat = ResolveAuxMaterial("mold", "Steel", malPath, installDir);
        PlasticsAuxMaterialRecord coolantMat = ResolveAuxMaterial("coolant", "Water", malPath, installDir);

        // 1. Strictly isolated native SimpoePlastics / SimpoeWrapper attempt with leak-proof cleanup
        if (TryAttemptNativePlasticsNoInlining(
                doc,
                resolvedStages,
                polymer,
                requireAddIn,
                out object? nativePayload,
                out string nativeUnavailableReason,
                out object nativeProbeSummary))
        {
            return nativePayload!;
        }

        if (requireAddIn)
        {
            throw new InvalidOperationException(
                $"SOLIDWORKS Plastics (SimpoePlastics / SimpoeWrapper) 原生求解不可用：{nativeUnavailableReason}");
        }

        // 2. Native physics engine fallback: B-rep ray-cast geometry + Cross-WLF + Hele-Shaw + Tait PVT + 1D Fourier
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
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return env;

        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{PlasticsSimpoeWorksClsid}\InprocServer32");
            string? dllPath = key?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath))
            {
                string? dir = Path.GetDirectoryName(dllPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }
        }
        catch { }

        return PlasticsDefaultInstallDir;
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

    static int CleanupSpawnedPlasticsChildProcesses(HashSet<int> baselinePids)
    {
        int killed = 0;
        foreach (string procName in PlasticsChildProcessNames)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    using (p)
                    {
                        if (!baselinePids.Contains(p.Id))
                        {
                            try
                            {
                                p.Kill(entireProcessTree: true);
                                p.WaitForExit(1500);
                                killed++;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
        }
        return killed;
    }

    static void PlasticsSafeReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    static bool IsRegistryClassRegistered(string progId, string clsid)
    {
        try
        {
            using var k1 = Registry.ClassesRoot.OpenSubKey(progId);
            using var k2 = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}");
            return k1 != null || k2 != null;
        }
        catch
        {
            return false;
        }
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
            var obj = app.GetAddInObject(PlasticsSimpoeWorksClsid);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool TryAttemptNativePlasticsNoInlining(
        IModelDoc2 doc,
        string[] stages,
        PlasticsPolymerRecord polymer,
        bool requireAddIn,
        out object? nativeResult,
        out string unavailableReason,
        out object probeSummary)
    {
        nativeResult = null;
        string installDir = ResolvePlasticsInstallDir();
        string simpoeWorksDll = Path.Combine(installDir, "SimpoeWorks.dll");
        string simpoeWrapperExe = Path.Combine(installDir, "SimpoeMV", "SimpoeWrapperx64.exe");
        bool worksRegistered = IsRegistryClassRegistered(PlasticsSimpoeWorksProgId, PlasticsSimpoeWorksClsid);
        bool wrapperRegistered = IsRegistryClassRegistered(PlasticsSimpoeWrapperProgId, PlasticsSimpoeWrapperClsid);
        bool dllExists = File.Exists(simpoeWorksDll);
        bool wrapperExists = File.Exists(simpoeWrapperExe);
        bool licensePresent = HasPlasticsLicenseRegistryEntry();

        object? addInObj = TryGetActivePlasticsAddInObjectNoInlining();
        bool addInLoaded = addInObj != null;

        // Only attempt silent LoadAddIn if caller explicitly requested requireAddIn AND it is not yet loaded.
        // Keeping requireAddIn=false non-intrusive avoids launching modal Simpoe startup/license UI in SW.
        string? loadAttemptNote = null;
        if (!addInLoaded && requireAddIn && dllExists && app != null)
        {
            try
            {
                int loadStatus = app.LoadAddIn(simpoeWorksDll);
                loadAttemptNote = $"LoadAddIn({simpoeWorksDll}) => {loadStatus}";
                addInObj = TryGetActivePlasticsAddInObjectNoInlining();
                addInLoaded = addInObj != null;
            }
            catch (Exception ex)
            {
                loadAttemptNote = $"LoadAddIn failed: {ex.Message}";
            }
        }

        if (!addInLoaded)
        {
            unavailableReason =
                $"SOLIDWORKS Plastics (SimpoePlastics / SimpoeWorks, CLSID {PlasticsSimpoeWorksClsid}) 当前未在 SOLIDWORKS 会话中加载" +
                (loadAttemptNote != null ? $"（{loadAttemptNote}）" : "（为避免弹窗与无研究上下文挂载，默认不强行加载 UI 加载项）") +
                $"; wrapperRegistered={wrapperRegistered}, dllExists={dllExists}, licenseSerialPresent={licensePresent}.";
            probeSummary = new
            {
                addInLoaded = false,
                simpoeWorksRegistered = worksRegistered,
                simpoeWrapperRegistered = wrapperRegistered,
                simpoeWorksDllExists = dllExists,
                simpoeWrapperExeExists = wrapperExists,
                licenseSerialPresent = licensePresent,
                loadAttemptNote
            };
            return false;
        }

        // Add-in IS already loaded in active SOLIDWORKS session: probe SimpoeWrapper COM safely with process-leak guard.
        HashSet<int> baselinePids = SnapshotPlasticsChildProcessIds();
        object? wrapperObj = null;
        try
        {
            if (!wrapperRegistered)
            {
                unavailableReason = "SimpoePlastics 加载项已加载，但 SimpoeWrapper (SimpoeWrapper.SimpoeWrapperClass.33) COM 未注册。";
                probeSummary = new { addInLoaded = true, simpoeWrapperRegistered = false };
                return false;
            }

            Type? wrapperType = Type.GetTypeFromProgID(PlasticsSimpoeWrapperProgId, throwOnError: false);
            if (wrapperType == null)
            {
                unavailableReason = $"无法通过 ProgID {PlasticsSimpoeWrapperProgId} 解析 SimpoeWrapper COM 类型。";
                probeSummary = new { addInLoaded = true, simpoeWrapperRegistered = true, resolvedWrapperType = false };
                return false;
            }

            wrapperObj = Activator.CreateInstance(wrapperType);
            if (wrapperObj == null)
            {
                unavailableReason = "Activator.CreateInstance(SimpoeWrapper.SimpoeWrapperClass.33) 返回 null。";
                probeSummary = new { addInLoaded = true, simpoeWrapperCreated = false };
                return false;
            }

            // Read-only probe via ISimpoeWrapper non-modal queries (never invoke GUI modal dialogs)
            bool hasReadyStudy = false;
            bool isRunning = false;
            string? docTitle = doc.GetTitle();
            string? activeMat = null;
            try
            {
                object? r = wrapperType.InvokeMember(
                    "SWPAPI_GetAnalyzeIsRunningDirectly",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    wrapperObj,
                    null);
                isRunning = r is bool b && b;
                object? s = wrapperType.InvokeMember(
                    "SWPAPI_GetStringData",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    wrapperObj,
                    ["PolymerFamily"]);
                activeMat = s as string;
                hasReadyStudy = !string.IsNullOrWhiteSpace(activeMat) && !isRunning;
            }
            catch
            {
                hasReadyStudy = false;
            }

            if (hasReadyStudy)
            {
                // Even if a study exists, check whether batch execution is safe & populated
                object? batchOk = null;
                try
                {
                    batchOk = wrapperType.InvokeMember(
                        "SWPAPI_RunBatchManager",
                        System.Reflection.BindingFlags.InvokeMethod,
                        null,
                        wrapperObj,
                        [true]);
                }
                catch { batchOk = false; }

                if (batchOk is true)
                {
                    double? fillTime = TryWrapperDouble(wrapperType, wrapperObj, "FillTime");
                    double? maxInjMPa = TryWrapperDouble(wrapperType, wrapperObj, "MaxInjectionPressure");
                    double? clampTonne = TryWrapperDouble(wrapperType, wrapperObj, "ClampForce");
                    double? cycleSec = TryWrapperDouble(wrapperType, wrapperObj, "CoolingTime");
                    if (fillTime.HasValue || maxInjMPa.HasValue || clampTonne.HasValue)
                    {
                        nativeResult = new
                        {
                            engine = "simpoe_plastics_native",
                            document = docTitle,
                            polymer = new { requested = polymer.GradeName, activeInStudy = activeMat },
                            stages,
                            fillTimeSec = fillTime,
                            maxInjectionPressureMPa = maxInjMPa,
                            clampingForceTonne = clampTonne,
                            coolingTimeSec = cycleSec
                        };
                        unavailableReason = string.Empty;
                        probeSummary = new { addInLoaded = true, simpoeWrapperAttached = true, nativeSolved = true };
                        return true;
                    }
                }
            }

            unavailableReason =
                $"SOLIDWORKS Plastics (SimpoePlastics / SimpoeWrapper) 已连接但当前文档 '{docTitle}' 未在原生 Simpoe 共享内存研究中包含可直接无界面批量求解的完整网格与边界定义" +
                (isRunning ? "（当前已有求解任务运行中）" : "") + "。";
            probeSummary = new
            {
                addInLoaded = true,
                simpoeWrapperCreated = true,
                activeStudyPolymer = activeMat,
                studySolverBusy = isRunning
            };
            return false;
        }
        catch (Exception ex)
        {
            unavailableReason = $"探测 SimpoePlastics / SimpoeWrapper COM 失败：{ex.Message}";
            probeSummary = new { addInLoaded = true, error = ex.Message };
            return false;
        }
        finally
        {
            PlasticsSafeReleaseCom(wrapperObj);
            CleanupSpawnedPlasticsChildProcesses(baselinePids);
        }
    }

    static double? TryWrapperDouble(Type wrapperType, object wrapperObj, string dataName)
    {
        try
        {
            object? val = wrapperType.InvokeMember(
                "SWPAPI_GetDoubleData",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                wrapperObj,
                [dataName]);
            if (val is double d && double.IsFinite(d) && d > 0) return d;
        }
        catch { }
        return null;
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

        bool worksRegistered = IsRegistryClassRegistered(PlasticsSimpoeWorksProgId, PlasticsSimpoeWorksClsid);
        bool wrapperRegistered = IsRegistryClassRegistered(PlasticsSimpoeWrapperProgId, PlasticsSimpoeWrapperClsid);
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

    // ======================== Material DB Parser (CGS -> SI) ========================

    sealed record LoadedMaterialDatabases(
        List<PlasticsPolymerRecord> Polymers,
        List<PlasticsAuxMaterialRecord> MoldMaterials,
        List<PlasticsAuxMaterialRecord> CoolantMaterials);

    object QueryPlasticsMaterials(string? query, string category, string? customMalPath, int limit)
    {
        string installDir = ResolvePlasticsInstallDir();
        var db = LoadAllPlasticsMaterials(customMalPath, installDir);
        string cat = (category ?? "all").Trim().ToLowerInvariant();
        string q = (query ?? string.Empty).Trim();

        bool match(params string?[] fields)
        {
            if (string.IsNullOrEmpty(q)) return true;
            foreach (string? f in fields)
            {
                if (!string.IsNullOrEmpty(f) && f.Contains(q, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        object[] polymers = cat is "all" or "polymer" or "polymers"
            ? db.Polymers
                .Where(p => match(p.Id, p.FamilyName, p.Company, p.GradeName))
                .Take(limit)
                .Select(FormatPolymerMaterialDto)
                .ToArray()
            : [];

        object[] molds = cat is "all" or "mold" or "molds"
            ? db.MoldMaterials
                .Where(m => match(m.Name, m.Category))
                .Take(limit)
                .Select(FormatAuxMaterialDto)
                .ToArray()
            : [];

        object[] coolants = cat is "all" or "coolant" or "coolants"
            ? db.CoolantMaterials
                .Where(c => match(c.Name, c.Category))
                .Take(limit)
                .Select(FormatAuxMaterialDto)
                .ToArray()
            : [];

        return new
        {
            unitSystem = "SI (kg, m, s, K, Pa, Pa·s, W/(m·K), J/(kg·K), 1/s, 1/K); temperatures shown in both °C and K",
            cgsToSiConversionsVerified = new
            {
                specificHeat = "erg/(g·K) / 1e4 => J/(kg·K)",
                thermalConductivity = "erg/(cm·s·K) / 1e5 => W/(m·K)",
                viscosityD1 = "poise (dyn·s/cm²) / 10 => Pa·s",
                viscosityD3AndPvtB6AndB9 = "K/(dyn/cm²) * 10 => K/Pa; 1/(dyn/cm²) * 10 => 1/Pa",
                stressAndModulusAndTauStarAndPvtB3 = "dyn/cm² / 10 => Pa",
                density = "g/cm³ * 1000 => kg/m³",
                specificVolumeB1B2B7 = "cm³/g / 1000 => m³/kg"
            },
            query = q,
            category = cat,
            counts = new
            {
                polymers = polymers.Length,
                molds = molds.Length,
                coolants = coolants.Length
            },
            polymers,
            molds,
            coolants
        };
    }

    static object FormatPolymerMaterialDto(PlasticsPolymerRecord p) => new
    {
        id = p.Id,
        family = p.FamilyName,
        company = p.Company,
        grade = p.GradeName,
        source = p.Source,
        kindBlock = p.KindBlock,
        temperatures = new
        {
            meltTempC = InspGeo.CleanDouble(p.MeltTempC),
            meltTempK = InspGeo.CleanDouble(p.MeltTempC + 273.15),
            moldTempC = InspGeo.CleanDouble(p.MoldTempC),
            moldTempK = InspGeo.CleanDouble(p.MoldTempC + 273.15),
            ejectTempC = InspGeo.CleanDouble(p.EjectTempC),
            ejectTempK = InspGeo.CleanDouble(p.EjectTempC + 273.15),
            glassTempC = InspGeo.CleanDouble(p.GlassTempC),
            glassTempK = InspGeo.CleanDouble(p.GlassTempC + 273.15),
            meltWindowC = new[] { InspGeo.CleanDouble(p.MeltTempMinC), InspGeo.CleanDouble(p.MeltTempMaxC) },
            moldWindowC = new[] { InspGeo.CleanDouble(p.MoldTempMinC), InspGeo.CleanDouble(p.MoldTempMaxC) }
        },
        thermalSI = new
        {
            specificHeatJPerKgK = InspGeo.CleanDouble(p.SpecificHeatJPerKgK),
            conductivityWPerMK = InspGeo.CleanDouble(p.ConductivityWPerMK),
            thermalDiffusivityM2PerS = p.ConductivityWPerMK / (Math.Max(p.MeltDensityKgPerM3, 500.0) * Math.Max(p.SpecificHeatJPerKgK, 200.0)),
            cteParallelPerK = p.CteParallelPerK,
            cteNormalPerK = p.CteNormalPerK
        },
        rheologyCrossWlfSI = new
        {
            model = p.Viscosity.ModelKind,
            d1PaS = p.Viscosity.D1PaS,
            d2K = p.Viscosity.D2K,
            d3KPerPa = p.Viscosity.D3KPerPa,
            a1 = p.Viscosity.A1,
            a2K = p.Viscosity.A2K,
            tauStarPa = p.Viscosity.TauStarPa,
            n = p.Viscosity.PowerLawN,
            viscosityAtRecMelt1000s1PaS = InspGeo.CleanDouble(
                EvaluateCrossWlfViscosityPaS(p.Viscosity, p.MeltTempC + 273.15, PlasticsAtmosphericPressurePa, 1000.0)),
            meltFlowRateGPer10Min = InspGeo.CleanDouble(p.MeltFlowRateGPer10Min),
            maxShearRatePerS = p.MaxShearRatePerS,
            maxShearStressPa = p.MaxShearStressPa
        },
        pvtAndDensitySI = new
        {
            hasTaitPvt = p.Pvt != null,
            tait = p.Pvt == null ? null : new
            {
                model = p.Pvt.ModelKind,
                b1mM3PerKg = p.Pvt.B1mM3PerKg,
                b2mM3PerKgK = p.Pvt.B2mM3PerKgK,
                b3mPa = p.Pvt.B3mPa,
                b4mPerK = p.Pvt.B4mPerK,
                b1sM3PerKg = p.Pvt.B1sM3PerKg,
                b2sM3PerKgK = p.Pvt.B2sM3PerKgK,
                b3sPa = p.Pvt.B3sPa,
                b4sPerK = p.Pvt.B4sPerK,
                b5K = p.Pvt.B5K,
                b6KPerPa = p.Pvt.B6KPerPa,
                b7M3PerKg = p.Pvt.B7M3PerKg,
                b8PerK = p.Pvt.B8PerK,
                b9PerPa = p.Pvt.B9PerPa
            },
            solidDensity25CKgPerM3 = InspGeo.CleanDouble(p.SolidDensityKgPerM3),
            meltDensityRecTempKgPerM3 = InspGeo.CleanDouble(p.MeltDensityKgPerM3)
        },
        mechanicalSI = new
        {
            youngModulusParallelPa = p.YoungModulusParallelPa,
            youngModulusNormalPa = p.YoungModulusNormalPa,
            shearModulusParallelPa = p.ShearModulusParallelPa,
            poissonRatio12 = p.PoissonRatio12,
            poissonRatio23 = p.PoissonRatio23,
            fiberPercent = p.FiberPercent
        },
        originalCgsMetadata = p.OriginalCgsSpecificHeatErgPerGK.HasValue ? new
        {
            specificHeatErgPerGK = p.OriginalCgsSpecificHeatErgPerGK,
            conductivityErgPerCmSK = p.OriginalCgsConductivityErgPerCmSK,
            viscosityD1Poise = p.OriginalCgsD1Poise,
            tauStarDynPerCm2 = p.OriginalCgsTauStarDynPerCm2,
            youngModulusDynPerCm2 = p.OriginalCgsYoungModulusDynPerCm2,
            maxShearStressDynPerCm2 = p.OriginalCgsMaxShearStressDynPerCm2
        } : null
    };

    static object FormatAuxMaterialDto(PlasticsAuxMaterialRecord m) => new
    {
        category = m.Category,
        materialNo = m.MaterialNo,
        name = m.Name,
        source = m.Source,
        specificHeatJPerKgK = InspGeo.CleanDouble(m.SpecificHeatJPerKgK),
        conductivityWPerMK = InspGeo.CleanDouble(m.ConductivityWPerMK),
        densityKgPerM3 = InspGeo.CleanDouble(m.DensityKgPerM3),
        viscosityPaS = m.ViscosityPaS,
        youngModulusPa = m.YoungModulusPa,
        shearModulusPa = m.ShearModulusPa,
        poissonRatio = m.PoissonRatio,
        ctePerK = m.CtePerK
    };

    static LoadedMaterialDatabases LoadAllPlasticsMaterials(string? customMalPath, string installDir)
    {
        var polymers = new List<PlasticsPolymerRecord>();
        var molds = new List<PlasticsAuxMaterialRecord>();
        var coolants = new List<PlasticsAuxMaterialRecord>();

        if (!string.IsNullOrWhiteSpace(customMalPath))
        {
            string full = Path.GetFullPath(customMalPath);
            PlasticsNeed(File.Exists(full), $"指定的自定义 .MAL 材料文件不存在：{full}");
            ParseMalFileInto(full, polymers, molds, coolants);
        }

        string stdMal = Path.Combine(installDir, "Standard", "File.MAL");
        if (File.Exists(stdMal))
        {
            ParseMalFileInto(stdMal, polymers, molds, coolants);
        }

        // Supplement with SI reference polymer grades (matching standard Moldflow/Simpoe engineering materials)
        foreach (var bp in BuildBuiltinSiPolymers())
        {
            if (!polymers.Any(p => string.Equals(p.Id, bp.Id, StringComparison.OrdinalIgnoreCase)))
                polymers.Add(bp);
        }

        foreach (var bm in BuildBuiltinAuxMaterials())
        {
            if (bm.Category == "mold" && !molds.Any(m => string.Equals(m.Name, bm.Name, StringComparison.OrdinalIgnoreCase)))
                molds.Add(bm);
            else if (bm.Category == "coolant" && !coolants.Any(c => string.Equals(c.Name, bm.Name, StringComparison.OrdinalIgnoreCase)))
                coolants.Add(bm);
        }

        return new LoadedMaterialDatabases(polymers, molds, coolants);
    }

    static void ParseMalFileInto(
        string malFilePath,
        List<PlasticsPolymerRecord> polymers,
        List<PlasticsAuxMaterialRecord> molds,
        List<PlasticsAuxMaterialRecord> coolants)
    {
        string[] lines = File.ReadAllLines(malFilePath);
        string sourceLabel = malFilePath.EndsWith(@"Standard\File.MAL", StringComparison.OrdinalIgnoreCase)
            ? @"Standard\File.MAL"
            : malFilePath;

        string? section = null;
        string? subKind = null;
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void FlushBlock()
        {
            if (kv.Count == 0 || string.IsNullOrEmpty(section))
            {
                kv.Clear();
                return;
            }

            if (section.Equals("[Polymer_Material]", StringComparison.OrdinalIgnoreCase))
            {
                if (TryBuildPolymerFromMalKv(kv, sourceLabel, subKind, out var rec))
                    polymers.Add(rec);
            }
            else if (section.Equals("[Mold_Material]", StringComparison.OrdinalIgnoreCase)
                  || section.Equals("[Minsert_Material]", StringComparison.OrdinalIgnoreCase))
            {
                string cat = section.Equals("[Minsert_Material]", StringComparison.OrdinalIgnoreCase) ? "mold_insert" : "mold";
                if (TryBuildAuxFromMalKv(kv, cat, sourceLabel, out var rec))
                {
                    if (cat == "mold" || !molds.Any(m => m.Name.Equals(rec.Name, StringComparison.OrdinalIgnoreCase)))
                        molds.Add(rec with { Category = "mold" });
                }
            }
            else if (section.Equals("[Cool_Material]", StringComparison.OrdinalIgnoreCase))
            {
                if (TryBuildAuxFromMalKv(kv, "coolant", sourceLabel, out var rec))
                    coolants.Add(rec);
            }

            kv.Clear();
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (line.Equals("[EOF]", StringComparison.OrdinalIgnoreCase))
                {
                    FlushBlock();
                    subKind = null;
                    continue;
                }

                if (line.Equals("[Polymer_Material]", StringComparison.OrdinalIgnoreCase)
                 || line.Equals("[Mold_Material]", StringComparison.OrdinalIgnoreCase)
                 || line.Equals("[Minsert_Material]", StringComparison.OrdinalIgnoreCase)
                 || line.Equals("[Cool_Material]", StringComparison.OrdinalIgnoreCase)
                 || line.Equals("[Data_Bank]", StringComparison.OrdinalIgnoreCase))
                {
                    FlushBlock();
                    section = line;
                    subKind = null;
                    continue;
                }

                // [First_Kind], [Second_Kind], etc. inside [Polymer_Material]
                FlushBlock();
                subKind = line.Trim('[', ']');
                continue;
            }

            int eqIdx = line.IndexOf('=');
            if (eqIdx <= 0) continue;

            string key = line[..eqIdx].Trim();
            string val = line[(eqIdx + 1)..].Trim();
            kv[key] = val;
        }

        FlushBlock();
    }

    static double[] ParseMalNumberTokens(string? rawValue, out string? trailingMeta)
    {
        trailingMeta = null;
        if (string.IsNullOrWhiteSpace(rawValue)) return [];

        string text = rawValue;
        int pipeIdx = text.IndexOf('|');
        if (pipeIdx >= 0)
        {
            trailingMeta = text[(pipeIdx + 1)..].Trim();
            text = text[..pipeIdx].Trim();
        }

        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<double>(parts.Length);
        foreach (string part in parts)
        {
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                list.Add(v);
        }
        return [.. list];
    }

    static bool TryBuildPolymerFromMalKv(
        Dictionary<string, string> kv,
        string sourceLabel,
        string? subKind,
        out PlasticsPolymerRecord record)
    {
        record = null!;
        if (!kv.TryGetValue("Material_Name", out string? familyName) || string.IsNullOrWhiteSpace(familyName))
            return false;

        string rawProduct = kv.TryGetValue("Product_Name", out string? pn) ? pn : familyName;
        string productLeft = rawProduct;
        int pipeIdx = rawProduct.IndexOf('|');
        if (pipeIdx >= 0)
            productLeft = rawProduct[..pipeIdx].Trim();

        // Format: "(P)  Asahi Chemical / R240A"
        string cleanedProd = Regex.Replace(productLeft, @"^\([A-Za-z]+\)\s*", "").Trim();
        string company = "Generic";
        string grade = cleanedProd;
        int slashIdx = cleanedProd.IndexOf('/');
        if (slashIdx >= 0)
        {
            company = cleanedProd[..slashIdx].Trim();
            grade = cleanedProd[(slashIdx + 1)..].Trim();
        }

        int groupNo = kv.TryGetValue("Group_No", out string? gs) && int.TryParse(gs, out int g) ? g : 1;
        int matNo = kv.TryGetValue("Material_No", out string? ms) && int.TryParse(ms, out int m) ? m : 1;

        double meltC = ParseScalar(kv.GetValueOrDefault("Melt_Temp"), 230.0);
        double moldC = ParseScalar(kv.GetValueOrDefault("Mold_Temp"), 50.0);
        double ejectC = ParseScalar(kv.GetValueOrDefault("Eject_Temp"), 90.0);

        double[] glassArr = ParseMalNumberTokens(kv.GetValueOrDefault("Glass_Temp"), out _);
        double glassC = glassArr.Length >= 2 && glassArr[0] > 0 ? glassArr[1] : ejectC;

        double[] minMaxArr = ParseMalNumberTokens(kv.GetValueOrDefault("MaxMin_MeltMold_Temp"), out _);
        double meltMaxC = minMaxArr.Length >= 5 && minMaxArr[0] >= 4 ? minMaxArr[1] : meltC + 30.0;
        double meltMinC = minMaxArr.Length >= 5 && minMaxArr[0] >= 4 ? minMaxArr[2] : meltC - 25.0;
        double moldMaxC = minMaxArr.Length >= 5 && minMaxArr[0] >= 4 ? minMaxArr[3] : moldC + 25.0;
        double moldMinC = minMaxArr.Length >= 5 && minMaxArr[0] >= 4 ? minMaxArr[4] : Math.Max(20.0, moldC - 20.0);

        // CGS Specific_Heat: erg/(g*K) -> / 1e4 = J/(kg*K)
        double[] cpArr = ParseMalNumberTokens(kv.GetValueOrDefault("Specific_Heat"), out _);
        double? cgsCp = null;
        double cpSi = 2000.0;
        if (cpArr.Length >= 2 && cpArr[0] > 0)
        {
            cgsCp = cpArr[0] == 1 ? cpArr[1] : cpArr[^1];
            cpSi = cgsCp.Value / 1e4;
        }

        // CGS Conductivity: erg/(cm*s*K) -> / 1e5 = W/(m*K)
        double[] kArr = ParseMalNumberTokens(kv.GetValueOrDefault("Conductivity"), out _);
        double? cgsK = null;
        double kSi = 0.18;
        if (kArr.Length >= 2 && kArr[0] > 0)
        {
            cgsK = kArr[0] == 1 ? kArr[1] : kArr[^1];
            kSi = cgsK.Value / 1e5;
        }

        // Viscosity (Cross-WLF: 7 D1[poise] D2[K] D3[K/(dyn/cm2)] A1[-] A2[K] tau*[dyn/cm2] n[-])
        double[] visArr = ParseMalNumberTokens(kv.GetValueOrDefault("Viscosity"), out _);
        double? cgsD1 = null, cgsTau = null;
        PlasticsCrossWlfParams visParams;
        if (visArr.Length >= 8 && Math.Round(visArr[0]) == 7)
        {
            cgsD1 = visArr[1];
            cgsTau = visArr[6];
            visParams = new PlasticsCrossWlfParams(
                "Cross-WLF",
                D1PaS: visArr[1] / 10.0,
                D2K: visArr[2],
                D3KPerPa: visArr[3] * 10.0,
                A1: visArr[4],
                A2K: visArr[5],
                TauStarPa: visArr[6] / 10.0,
                PowerLawN: visArr[7]);
        }
        else
        {
            double mu = visArr.Length >= 2 && visArr[0] > 0 ? visArr[1] / 10.0 : 250.0;
            visParams = new PlasticsCrossWlfParams("Cross-WLF-Fallback", mu, 373.15, 0.0, 28.0, 51.6, 5e4, 0.25);
        }

        // Density: Tait 2-domain PVT (10 or 13 parameters) or constant density
        double[] denArr = ParseMalNumberTokens(kv.GetValueOrDefault("Density"), out _);
        PlasticsTaitPvtParams? pvt = null;
        double solidRho = 1050.0;
        double meltRho = 960.0;
        if (denArr.Length >= 11 && denArr[0] >= 10)
        {
            pvt = new PlasticsTaitPvtParams(
                "Tait-2Domain",
                B1mM3PerKg: denArr[1] / 1000.0,
                B2mM3PerKgK: denArr[2] / 1000.0,
                B3mPa: denArr[3] / 10.0,
                B4mPerK: denArr[4],
                B1sM3PerKg: denArr[5] / 1000.0,
                B2sM3PerKgK: denArr[6] / 1000.0,
                B3sPa: denArr[7] / 10.0,
                B4sPerK: denArr[8],
                B5K: denArr[9],
                B6KPerPa: denArr[10] * 10.0,
                B7M3PerKg: denArr.Length >= 12 ? denArr[11] / 1000.0 : 0.0,
                B8PerK: denArr.Length >= 13 ? denArr[12] : 0.0,
                B9PerPa: denArr.Length >= 14 ? denArr[13] * 10.0 : 0.0);
            solidRho = EvaluateTaitDensityKgPerM3(pvt, 298.15, PlasticsAtmosphericPressurePa);
            meltRho = EvaluateTaitDensityKgPerM3(pvt, meltC + 273.15, PlasticsAtmosphericPressurePa);
        }
        else if (denArr.Length >= 2 && denArr[0] >= 1)
        {
            solidRho = denArr[1] * 1000.0;
            meltRho = solidRho * 0.92;
        }

        double[] solidDenArr = ParseMalNumberTokens(kv.GetValueOrDefault("Solid_Density"), out _);
        if (solidDenArr.Length >= 2 && solidDenArr[0] > 0)
            solidRho = solidDenArr[1] * 1000.0;

        // Mechanical properties: dyn/cm² -> / 10 = Pa
        double[] eArr = ParseMalNumberTokens(kv.GetValueOrDefault("Young_Modulus"), out _);
        double? cgsE = null;
        double e1 = 2.0e9, e2 = 2.0e9;
        if (eArr.Length >= 2 && eArr[0] > 0)
        {
            cgsE = eArr[1];
            e1 = eArr[1] / 10.0;
            e2 = eArr.Length >= 3 ? eArr[2] / 10.0 : e1;
        }

        double[] nuArr = ParseMalNumberTokens(kv.GetValueOrDefault("Poisson_Ratio"), out _);
        double nu12 = nuArr.Length >= 2 && nuArr[0] > 0 ? nuArr[1] : 0.39;
        double nu23 = nuArr.Length >= 3 ? nuArr[2] : nu12;

        double[] gArr = ParseMalNumberTokens(kv.GetValueOrDefault("Parallel_Shear_Modulus"), out _);
        if (gArr.Length < 2 || gArr[0] <= 0)
            gArr = ParseMalNumberTokens(kv.GetValueOrDefault("Shear_Modulus"), out _);
        double gPar = gArr.Length >= 2 && gArr[0] > 0 ? gArr[1] / 10.0 : e1 / (2.0 * (1.0 + nu12));

        double[] cteArr = ParseMalNumberTokens(kv.GetValueOrDefault("Thermal_Volume_Expans_Coeff"), out _);
        double cte1 = cteArr.Length >= 2 && cteArr[0] > 0 ? cteArr[1] : 8.0e-5;
        double cte2 = cteArr.Length >= 3 ? cteArr[2] : cte1;

        double[] mfrArr = ParseMalNumberTokens(kv.GetValueOrDefault("Melt_Flow_Rate_Index"), out _);
        double mfr = mfrArr.Length >= 2 && mfrArr[0] > 0 ? mfrArr[1] : 20.0;

        double[] fibArr = ParseMalNumberTokens(kv.GetValueOrDefault("Fiber"), out _);
        double fiberPct = fibArr.Length >= 2 && fibArr[0] > 0 ? fibArr[1] : 0.0;

        double[] srArr = ParseMalNumberTokens(kv.GetValueOrDefault("Max_Shear_Rate"), out _);
        double maxSr = srArr.Length >= 2 && srArr[0] > 0 ? srArr[1] : 4.0e4;

        double[] ssArr = ParseMalNumberTokens(kv.GetValueOrDefault("Max_Shear_Stress"), out _);
        double? cgsMaxSs = null;
        double maxSs = 3.0e5;
        if (ssArr.Length >= 2 && ssArr[0] > 0)
        {
            cgsMaxSs = ssArr[1];
            maxSs = ssArr[1] / 10.0;
        }

        string id = $"{familyName}:{grade}";
        record = new PlasticsPolymerRecord(
            id,
            familyName.Trim(),
            company,
            grade,
            sourceLabel,
            subKind,
            groupNo,
            matNo,
            meltC,
            moldC,
            ejectC,
            glassC,
            meltMinC,
            meltMaxC,
            moldMinC,
            moldMaxC,
            cpSi,
            kSi,
            visParams,
            pvt,
            solidRho,
            meltRho,
            e1,
            e2,
            gPar,
            nu12,
            nu23,
            cte1,
            cte2,
            maxSr,
            maxSs,
            mfr,
            fiberPct,
            cgsCp,
            cgsK,
            cgsD1,
            cgsTau,
            cgsE,
            cgsMaxSs);
        return true;
    }

    static bool TryBuildAuxFromMalKv(
        Dictionary<string, string> kv,
        string category,
        string sourceLabel,
        out PlasticsAuxMaterialRecord record)
    {
        record = null!;
        if (!kv.TryGetValue("Material_Name", out string? name) || string.IsNullOrWhiteSpace(name))
            return false;

        int matNo = kv.TryGetValue("Material_No", out string? ms) && int.TryParse(ms, out int m) ? m : 1;
        double[] cpArr = ParseMalNumberTokens(kv.GetValueOrDefault("Specific_Heat"), out _);
        double cpSi = cpArr.Length >= 2 && cpArr[0] > 0 ? cpArr[1] / 1e4 : 462.0;

        double[] kArr = ParseMalNumberTokens(kv.GetValueOrDefault("Conductivity"), out _);
        double kSi = kArr.Length >= 2 && kArr[0] > 0 ? kArr[1] / 1e5 : 25.0;

        double[] dArr = ParseMalNumberTokens(kv.GetValueOrDefault("Density"), out _);
        double dSi = dArr.Length >= 2 && dArr[0] > 0 ? dArr[1] * 1000.0 : 1000.0;

        double[] vArr = ParseMalNumberTokens(kv.GetValueOrDefault("Viscosity"), out _);
        double? vSi = vArr.Length >= 2 && vArr[0] > 0 ? vArr[1] / 10.0 : null;

        double[] eArr = ParseMalNumberTokens(kv.GetValueOrDefault("Young_Modulus"), out _);
        double? eSi = eArr.Length >= 2 && eArr[0] > 0 ? eArr[1] / 10.0 : null;

        double[] gArr = ParseMalNumberTokens(kv.GetValueOrDefault("Shear_Modulus"), out _);
        double? gSi = gArr.Length >= 2 && gArr[0] > 0 ? gArr[1] / 10.0 : null;

        double[] nuArr = ParseMalNumberTokens(kv.GetValueOrDefault("Poisson_Ratio"), out _);
        double? nu = nuArr.Length >= 2 && nuArr[0] > 0 ? nuArr[1] : null;

        double[] cteArr = ParseMalNumberTokens(kv.GetValueOrDefault("Thermal_Volume_Expans_Coeff"), out _);
        double? cte = cteArr.Length >= 2 && cteArr[0] > 0 ? cteArr[1] : null;

        record = new PlasticsAuxMaterialRecord(category, matNo, name.Trim(), sourceLabel, cpSi, kSi, dSi, vSi, eSi, gSi, nu, cte);
        return true;
    }

    static double ParseScalar(string? raw, double fallback)
    {
        double[] arr = ParseMalNumberTokens(raw, out _);
        return arr.Length > 0 ? arr[0] : fallback;
    }

    static PlasticsPolymerRecord ResolvePolymerMaterial(
        string query,
        string? customMalPath,
        string installDir,
        out bool matchedExact,
        out string[] candidateMatches)
    {
        var db = LoadAllPlasticsMaterials(customMalPath, installDir);
        string q = query.Trim();

        PlasticsPolymerRecord? exact =
            db.Polymers.FirstOrDefault(p => p.Id.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? db.Polymers.FirstOrDefault(p => p.GradeName.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? db.Polymers.FirstOrDefault(p => p.FamilyName.Equals(q, StringComparison.OrdinalIgnoreCase));

        if (exact != null)
        {
            matchedExact = true;
            candidateMatches = db.Polymers
                .Where(p => p.FamilyName.Equals(exact.FamilyName, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Id)
                .Take(5)
                .ToArray();
            return exact;
        }

        var partial = db.Polymers.Where(p =>
            p.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
            || p.GradeName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || p.FamilyName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || p.Company.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        if (partial.Count > 0)
        {
            matchedExact = false;
            candidateMatches = partial.Select(p => p.Id).Take(5).ToArray();
            return partial[0];
        }

        string available = string.Join(", ", db.Polymers.Select(p => p.FamilyName).Distinct().Take(18));
        throw new ArgumentException($"未在 File.MAL 或内置聚合物库中找到匹配 '{query}' 的材料；可用聚合物族包括：{available}。");
    }

    static PlasticsAuxMaterialRecord ResolveAuxMaterial(string category, string query, string? customMalPath, string installDir)
    {
        var db = LoadAllPlasticsMaterials(customMalPath, installDir);
        var list = category == "coolant" ? db.CoolantMaterials : db.MoldMaterials;
        return list.FirstOrDefault(m => m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? list[0];
    }

    // ======================== Built-in SI Engineering Polymers ========================

    static PlasticsPolymerRecord[] BuildBuiltinSiPolymers()
    {
        static PlasticsPolymerRecord Make(
            string family,
            string grade,
            double meltC, double moldC, double ejectC, double glassC,
            double meltMinC, double meltMaxC, double moldMinC, double moldMaxC,
            double cp, double k,
            double d1, double d2, double d3, double a1, double a2, double tauStar, double n,
            PlasticsTaitPvtParams pvt,
            double e1, double e2, double nu12, double nu23,
            double cte1, double cte2,
            double maxSr, double maxSs, double mfr, double fiberPct = 0.0)
        {
            double solidRho = EvaluateTaitDensityKgPerM3(pvt, 298.15, PlasticsAtmosphericPressurePa);
            double meltRho = EvaluateTaitDensityKgPerM3(pvt, meltC + 273.15, PlasticsAtmosphericPressurePa);
            return new PlasticsPolymerRecord(
                $"{family}:{grade}",
                family,
                "Generic SI Reference",
                grade,
                "builtin_reference_si",
                null,
                2,
                0,
                meltC, moldC, ejectC, glassC,
                meltMinC, meltMaxC, moldMinC, moldMaxC,
                cp, k,
                new PlasticsCrossWlfParams("Cross-WLF", d1, d2, d3, a1, a2, tauStar, n),
                pvt,
                solidRho, meltRho,
                e1, e2, e1 / (2.0 * (1.0 + nu12)), nu12, nu23,
                cte1, cte2, maxSr, maxSs, mfr, fiberPct,
                null, null, null, null, null, null);
        }

        static PlasticsTaitPvtParams PvtAmorphous(double b1m, double b2m, double b3m, double b4m, double b1s, double b2s, double b3s, double b4s, double b5, double b6)
            => new("Tait-2Domain", b1m, b2m, b3m, b4m, b1s, b2s, b3s, b4s, b5, b6, 0.0, 0.0, 0.0);

        static PlasticsTaitPvtParams PvtSemiCryst(double b1m, double b2m, double b3m, double b4m, double b1s, double b2s, double b3s, double b4s, double b5, double b6, double b7, double b8, double b9)
            => new("Tait-2Domain", b1m, b2m, b3m, b4m, b1s, b2s, b3s, b4s, b5, b6, b7, b8, b9);

        return
        [
            Make("PP", "Generic PP Homopolymer", 220, 45, 90, 0, 195, 255, 20, 70, 2850, 0.16,
                8.60e11, 263.15, 0.0, 24.5, 51.6, 2.80e4, 0.28,
                PvtSemiCryst(1.160e-3, 9.20e-7, 1.15e8, 4.90e-3, 1.095e-3, 3.80e-7, 1.78e8, 3.50e-3, 408.15, 2.50e-7, 6.20e-5, 0.032, 1.2e-8),
                1.55e9, 1.55e9, 0.42, 0.42, 1.10e-4, 1.10e-4, 1.0e5, 2.5e5, 18.0),

            Make("HDPE", "Generic HDPE", 210, 40, 85, -110, 180, 250, 15, 65, 2700, 0.34,
                2.10e10, 163.15, 0.0, 18.6, 51.6, 4.20e4, 0.36,
                PvtSemiCryst(1.245e-3, 9.50e-7, 1.12e8, 4.60e-3, 1.055e-3, 4.20e-7, 2.15e8, 3.30e-3, 398.15, 2.20e-7, 1.85e-4, 0.058, 1.5e-8),
                1.05e9, 1.05e9, 0.43, 0.43, 1.30e-4, 1.30e-4, 4.0e4, 2.0e5, 12.0),

            Make("LDPE", "Generic LDPE", 190, 35, 70, -110, 160, 230, 15, 55, 2650, 0.26,
                5.40e10, 163.15, 0.0, 20.1, 51.6, 2.40e4, 0.34,
                PvtSemiCryst(1.258e-3, 8.80e-7, 1.05e8, 4.40e-3, 1.088e-3, 4.50e-7, 1.82e8, 3.40e-3, 378.15, 2.00e-7, 9.80e-5, 0.048, 1.3e-8),
                3.20e8, 3.20e8, 0.45, 0.45, 1.60e-4, 1.60e-4, 5.0e4, 1.6e5, 20.0),

            Make("PA6", "Generic PA6 Unfilled", 255, 75, 130, 50, 235, 285, 45, 100, 2450, 0.24,
                1.40e11, 323.15, 0.0, 25.4, 51.6, 1.15e5, 0.30,
                PvtSemiCryst(9.75e-4, 5.80e-7, 1.85e8, 4.20e-3, 8.85e-4, 2.90e-7, 3.15e8, 3.10e-3, 488.15, 2.60e-7, 7.80e-5, 0.045, 1.1e-8),
                2.80e9, 2.80e9, 0.39, 0.39, 8.20e-5, 8.20e-5, 6.0e4, 4.5e5, 32.0),

            Make("PA66", "Generic PA66 Unfilled", 285, 80, 160, 55, 265, 310, 50, 110, 2600, 0.25,
                9.50e10, 328.15, 0.0, 24.8, 51.6, 1.35e5, 0.31,
                PvtSemiCryst(9.85e-4, 6.10e-7, 1.75e8, 4.30e-3, 8.78e-4, 2.80e-7, 3.25e8, 3.00e-3, 523.15, 2.80e-7, 8.50e-5, 0.046, 1.1e-8),
                3.10e9, 3.10e9, 0.38, 0.38, 8.00e-5, 8.00e-5, 6.0e4, 5.0e5, 40.0),

            Make("PA66-GF30", "Generic PA66 30% Glass Fiber", 290, 90, 175, 60, 275, 315, 65, 115, 1950, 0.32,
                3.20e11, 333.15, 0.0, 26.2, 51.6, 1.65e5, 0.28,
                PvtSemiCryst(8.15e-4, 4.40e-7, 2.25e8, 4.10e-3, 7.36e-4, 2.00e-7, 3.90e8, 2.80e-3, 523.15, 2.80e-7, 5.90e-5, 0.045, 1.0e-8),
                9.00e9, 4.80e9, 0.35, 0.42, 2.80e-5, 7.50e-5, 4.0e4, 5.2e5, 18.0, fiberPct: 30.0),

            Make("PC", "Generic Polycarbonate", 295, 90, 125, 148, 270, 325, 70, 120, 1900, 0.21,
                1.85e12, 418.15, 0.0, 29.4, 51.6, 2.10e5, 0.24,
                PvtAmorphous(8.56e-4, 5.20e-7, 2.02e8, 3.90e-3, 8.38e-4, 2.15e-7, 3.05e8, 2.90e-3, 421.15, 3.20e-7),
                2.35e9, 2.35e9, 0.38, 0.38, 6.80e-5, 6.80e-5, 4.0e4, 5.0e5, 12.0),

            Make("PC+ABS", "Generic PC/ABS Blend", 265, 75, 110, 122, 240, 290, 55, 95, 2100, 0.20,
                2.80e12, 395.15, 0.0, 29.2, 51.6, 1.15e5, 0.24,
                PvtAmorphous(8.98e-4, 5.65e-7, 1.88e8, 4.00e-3, 8.85e-4, 2.35e-7, 2.80e8, 3.20e-3, 395.15, 3.00e-7),
                2.30e9, 2.30e9, 0.39, 0.39, 7.20e-5, 7.20e-5, 4.5e4, 4.0e5, 18.0),

            Make("POM", "Generic Acetal Homopolymer", 205, 85, 130, -60, 185, 225, 60, 110, 2250, 0.29,
                7.20e10, 213.15, 0.0, 21.8, 51.6, 9.80e4, 0.33,
                PvtSemiCryst(8.18e-4, 5.40e-7, 1.65e8, 4.10e-3, 7.12e-4, 2.40e-7, 2.85e8, 2.95e-3, 443.15, 2.30e-7, 7.20e-5, 0.052, 1.1e-8),
                3.00e9, 3.00e9, 0.35, 0.35, 9.50e-5, 9.50e-5, 4.0e4, 4.2e5, 15.0),

            Make("PMMA", "Generic Acrylic (PMMA)", 240, 65, 95, 105, 215, 265, 45, 85, 2100, 0.19,
                6.80e12, 378.15, 0.0, 30.2, 51.6, 1.20e5, 0.22,
                PvtAmorphous(8.66e-4, 5.30e-7, 1.92e8, 4.20e-3, 8.46e-4, 2.25e-7, 2.85e8, 3.15e-3, 378.15, 2.70e-7),
                3.10e9, 3.10e9, 0.37, 0.37, 7.00e-5, 7.00e-5, 4.0e4, 4.0e5, 8.0),

            Make("PS", "Generic GPPS", 215, 45, 85, 98, 190, 250, 25, 65, 2150, 0.15,
                1.10e13, 373.15, 0.0, 28.5, 51.6, 3.60e4, 0.25,
                PvtAmorphous(9.72e-4, 5.90e-7, 1.68e8, 4.30e-3, 9.56e-4, 2.30e-7, 2.52e8, 3.30e-3, 371.15, 3.10e-7),
                3.20e9, 3.20e9, 0.35, 0.35, 7.50e-5, 7.50e-5, 4.0e4, 2.5e5, 14.0),

            Make("PBT", "Generic PBT Unfilled", 250, 70, 140, 45, 230, 275, 40, 95, 2050, 0.22,
                3.80e11, 318.15, 0.0, 26.8, 51.6, 9.50e4, 0.29,
                PvtSemiCryst(8.35e-4, 5.50e-7, 1.85e8, 4.30e-3, 7.65e-4, 2.30e-7, 3.10e8, 3.10e-3, 495.15, 2.50e-7, 5.50e-5, 0.048, 1.0e-8),
                2.60e9, 2.60e9, 0.38, 0.38, 8.00e-5, 8.00e-5, 5.0e4, 3.8e5, 24.0),

            Make("PET", "Generic PET Injection Grade", 275, 100, 155, 78, 260, 295, 25, 130, 1950, 0.23,
                6.40e11, 351.15, 0.0, 27.6, 51.6, 1.40e5, 0.31,
                PvtSemiCryst(8.05e-4, 5.10e-7, 1.98e8, 4.10e-3, 7.45e-4, 2.15e-7, 3.25e8, 2.95e-3, 520.15, 2.60e-7, 4.80e-5, 0.042, 1.0e-8),
                2.90e9, 2.90e9, 0.38, 0.38, 7.00e-5, 7.00e-5, 5.0e4, 4.2e5, 22.0),

            Make("PEEK", "Generic PEEK", 385, 175, 230, 143, 365, 410, 155, 200, 2050, 0.27,
                4.20e12, 416.15, 0.0, 29.8, 51.6, 1.95e5, 0.26,
                PvtSemiCryst(8.30e-4, 4.90e-7, 2.20e8, 3.80e-3, 7.70e-4, 1.95e-7, 3.60e8, 2.80e-3, 610.15, 3.00e-7, 4.20e-5, 0.040, 1.0e-8),
                3.80e9, 3.80e9, 0.38, 0.38, 5.00e-5, 5.00e-5, 3.5e4, 5.5e5, 10.0),

            Make("PVC", "Generic Rigid PVC", 190, 40, 75, 82, 175, 205, 25, 55, 1650, 0.16,
                3.50e13, 355.15, 0.0, 31.0, 51.6, 1.05e5, 0.23,
                PvtAmorphous(7.60e-4, 4.20e-7, 1.95e8, 4.00e-3, 7.25e-4, 1.85e-7, 2.90e8, 3.00e-3, 355.15, 2.60e-7),
                3.00e9, 3.00e9, 0.38, 0.38, 6.50e-5, 6.50e-5, 2.0e4, 3.5e5, 6.0),

            Make("TPU", "Generic TPU 90A", 205, 35, 65, -35, 185, 225, 20, 50, 2000, 0.19,
                2.50e11, 238.15, 0.0, 24.0, 51.6, 8.00e4, 0.32,
                PvtAmorphous(8.85e-4, 6.10e-7, 1.65e8, 4.40e-3, 8.40e-4, 3.30e-7, 2.40e8, 3.50e-3, 293.15, 2.40e-7),
                4.50e7, 4.50e7, 0.48, 0.48, 1.50e-4, 1.50e-4, 3.5e4, 2.8e5, 25.0)
        ];
    }

    static PlasticsAuxMaterialRecord[] BuildBuiltinAuxMaterials() =>
    [
        new("mold", 1, "Steel - 420SS", "builtin_reference_si", 462.0, 25.0, 7730.0, null, 2.10e11, 7.90e10, 0.28, 1.30e-5),
        new("mold", 2, "Steel - P20", "builtin_reference_si", 460.0, 31.5, 7850.0, null, 2.05e11, 7.95e10, 0.29, 1.28e-5),
        new("mold", 3, "Steel - H13", "builtin_reference_si", 460.0, 28.6, 7800.0, null, 2.10e11, 8.10e10, 0.30, 1.15e-5),
        new("mold", 4, "Aluminum - 7075-T6", "builtin_reference_si", 960.0, 130.0, 2810.0, null, 7.17e10, 2.69e10, 0.33, 2.36e-5),
        new("coolant", 1, "Water", "builtin_reference_si", 4183.0, 0.598, 1000.0, 1.006e-3, null, null, null, null),
        new("coolant", 2, "Ethylene Glycol 50%", "builtin_reference_si", 3470.0, 0.405, 1065.0, 3.80e-3, null, null, null, null)
    ];

    // ======================== Constitutive Models (SI) ========================

    static double EvaluateCrossWlfViscosityPaS(
        PlasticsCrossWlfParams wlf,
        double tempK,
        double pressurePa,
        double shearRatePerS)
    {
        double tStar = wlf.D2K + wlf.D3KPerPa * Math.Max(0.0, pressurePa);
        double dt = tempK - tStar;
        // Clamp below glass transition to avoid numeric overflow while modeling steep freeze thickening
        double minDt = -0.82 * Math.Max(wlf.A2K, 10.0);
        if (dt < minDt) dt = minDt;

        double denom = wlf.A2K + dt;
        double expo = Math.Clamp((-wlf.A1 * dt) / Math.Max(denom, 1.0), -60.0, 45.0);
        double eta0 = wlf.D1PaS * Math.Exp(expo);

        double sr = Math.Max(1e-3, shearRatePerS);
        double oneMinusN = Math.Clamp(1.0 - wlf.PowerLawN, 0.05, 0.95);
        double stressRatio = (eta0 * sr) / Math.Max(wlf.TauStarPa, 1.0);
        double denomCross = 1.0 + Math.Pow(Math.Max(stressRatio, 0.0), oneMinusN);
        return eta0 / denomCross;
    }

    static double EvaluateTaitSpecificVolumeM3PerKg(PlasticsTaitPvtParams pvt, double tempK, double pressurePa)
    {
        double p = Math.Max(0.0, pressurePa);
        double tTransK = pvt.B5K + pvt.B6KPerPa * p;
        double tBar = tempK - pvt.B5K;

        double v0, bPa, vt;
        if (tempK > tTransK)
        {
            v0 = pvt.B1mM3PerKg + pvt.B2mM3PerKgK * tBar;
            double bExp = Math.Clamp(-pvt.B4mPerK * tBar, -30.0, 30.0);
            bPa = Math.Max(1e5, pvt.B3mPa * Math.Exp(bExp));
            vt = 0.0;
        }
        else
        {
            v0 = pvt.B1sM3PerKg + pvt.B2sM3PerKgK * tBar;
            double bExp = Math.Clamp(-pvt.B4sPerK * tBar, -30.0, 30.0);
            bPa = Math.Max(1e5, pvt.B3sPa * Math.Exp(bExp));
            if (pvt.B7M3PerKg > 0.0)
            {
                double vtExp = Math.Clamp(pvt.B8PerK * tBar - pvt.B9PerPa * p, -40.0, 20.0);
                vt = pvt.B7M3PerKg * Math.Exp(vtExp);
            }
            else
            {
                vt = 0.0;
            }
        }

        double v = v0 * (1.0 - PlasticsTaitConstantC * Math.Log(1.0 + p / bPa)) + vt;
        return Math.Max(v, 2.0e-4);
    }

    static double EvaluateTaitDensityKgPerM3(PlasticsTaitPvtParams pvt, double tempK, double pressurePa)
        => 1.0 / EvaluateTaitSpecificVolumeM3PerKg(pvt, tempK, pressurePa);

    // ======================== B-rep Geometry & Ray-Cast Wall Thickness ========================

    IModelDoc2 ResolvePlasticsDocument(string? document, out string docId)
    {
        if (string.IsNullOrWhiteSpace(document) || document.Equals("active", StringComparison.OrdinalIgnoreCase))
        {
            var active = app?.ActiveDoc as IModelDoc2
                ?? throw new ArgumentException("未提供 document 句柄且当前无活动 SOLIDWORKS 文档。");
            docId = Ref(active);
            return active;
        }

        var doc = Document(document, active: false);
        docId = document;
        return doc;
    }

    PlasticsBrepGeometryMetrics ExtractBrepMetricsForPlastics(
        IModelDoc2 doc,
        string docId,
        string? bodyHandle,
        double[]? moldOpeningDirection,
        double[]? gateLocationMm,
        double? wallThicknessOverrideMm)
    {
        var bodies = CollectSolidBodiesForPlastics(doc, bodyHandle);
        PlasticsNeed(bodies.Length > 0, "当前文档未检测到可用于注塑分析的实体（swSolidBody）。");

        double totalVolM3 = 0.0;
        double totalAreaM2 = 0.0;
        double weightedComX = 0.0, weightedComY = 0.0, weightedComZ = 0.0;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

        var bodyNames = new List<string>(bodies.Length);
        var allFaces = new List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)>();
        int internalLoopCount = 0;

        foreach (IBody2 body in bodies)
        {
            bodyNames.Add(string.IsNullOrWhiteSpace(body.Name) ? $"Body_{bodyNames.Count + 1}" : body.Name);
            if (body.GetMassProperties(1.0) is double[] mp && mp.Length >= 5 && double.IsFinite(mp[3]) && mp[3] > 0)
            {
                double v = mp[3];
                totalVolM3 += v;
                totalAreaM2 += Math.Max(0.0, mp[4]);
                weightedComX += mp[0] * v;
                weightedComY += mp[1] * v;
                weightedComZ += mp[2] * v;
            }

            if (body.GetBodyBox() is double[] bb && bb.Length >= 6)
            {
                minX = Math.Min(minX, bb[0]); minY = Math.Min(minY, bb[1]); minZ = Math.Min(minZ, bb[2]);
                maxX = Math.Max(maxX, bb[3]); maxY = Math.Max(maxY, bb[4]); maxZ = Math.Max(maxZ, bb[5]);
            }

            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                double areaM2 = Math.Max(0.0, face.GetArea());
                int loopCount = 1;
                try { loopCount = Math.Max(1, face.GetLoopCount()); } catch { }
                internalLoopCount += Math.Max(0, loopCount - 1);

                float[]? tris = null;
                try { tris = face.GetTessTriangles(true) as float[]; } catch { }

                double[] fCent = EstimateFaceCentroidFromTrisOrBox(face, tris);
                allFaces.Add((face, areaM2, fCent, loopCount, tris));
            }
        }

        PlasticsNeed(totalVolM3 > 1e-13 && totalAreaM2 > 1e-10, "实体体积或表面积为零，无法执行注塑成型分析。");
        double[] comM = [weightedComX / totalVolM3, weightedComY / totalVolM3, weightedComZ / totalVolM3];

        if (!double.IsFinite(minX) || !double.IsFinite(maxX))
        {
            minX = comM[0] - 0.01; maxX = comM[0] + 0.01;
            minY = comM[1] - 0.01; maxY = comM[1] + 0.01;
            minZ = comM[2] - 0.01; maxZ = comM[2] + 0.01;
        }

        double[] spanM = [Math.Max(1e-6, maxX - minX), Math.Max(1e-6, maxY - minY), Math.Max(1e-6, maxZ - minZ)];

        // Determine mold opening direction unit vector (user vector or shortest bbox axis)
        double[] dOpen = [0.0, 0.0, 1.0];
        if (moldOpeningDirection != null)
        {
            PlasticsNeed(
                moldOpeningDirection.Length >= 3
                && moldOpeningDirection.Take(3).All(double.IsFinite)
                && InspGeo.TryNormalize([moldOpeningDirection[0], moldOpeningDirection[1], moldOpeningDirection[2]], out dOpen),
                "moldOpeningDirection 必须是长度至少为 3 的非零有限向量。");
        }
        else
        {
            dOpen = spanM[2] <= spanM[0] && spanM[2] <= spanM[1]
                ? [0.0, 0.0, 1.0]
                : (spanM[1] <= spanM[0] ? [0.0, 1.0, 0.0] : [1.0, 0.0, 0.0]);
        }

        // Compute true projected silhouette area normal to dOpen via UV rasterization + normal integral cross-check
        ComputeProjectedAreaM2(allFaces, dOpen, out double projectedAreaM2, out double bboxProjectedAreaM2);

        // Ray-cast wall thickness measurement (unless explicitly overridden)
        PlasticsRayThicknessMetrics thicknessMetrics = MeasurePlasticsWallThickness(
            doc,
            docId,
            bodies,
            allFaces,
            totalVolM3,
            totalAreaM2,
            spanM,
            wallThicknessOverrideMm);

        // Gate placement & geodesic/Euclidean longest flow path
        bool gateAutoSelected;
        double[] gateM;
        if (gateLocationMm != null)
        {
            PlasticsNeed(
                gateLocationMm.Length >= 3 && gateLocationMm.Take(3).All(double.IsFinite),
                "gateLocationMm 必须是包含 [x, y, z]（mm）的三维有限坐标数组。");
            gateM = [gateLocationMm[0] * 1e-3, gateLocationMm[1] * 1e-3, gateLocationMm[2] * 1e-3];
            gateAutoSelected = false;
        }
        else
        {
            var largestFace = allFaces.OrderByDescending(f => f.AreaM2).First();
            gateM = largestFace.Face.GetClosestPointOn(comM[0], comM[1], comM[2]) is double[] cp && cp.Length >= 3
                ? [cp[0], cp[1], cp[2]]
                : largestFace.CentroidM;
            gateAutoSelected = true;
        }

        double flowLengthM = EstimateMaxFlowLengthM(allFaces, gateM, thicknessMetrics.NominalThicknessMm, spanM);
        double nominalThicknessM = Math.Max(1e-4, thicknessMetrics.NominalThicknessMm * 1e-3);
        double effWidthM = Math.Clamp(totalVolM3 / Math.Max(flowLengthM * nominalThicknessM, 1e-10), nominalThicknessM, Math.Sqrt(totalAreaM2));
        double ltRatio = flowLengthM / nominalThicknessM;
        int estimatedObstructions = Math.Max(0, internalLoopCount / 2);

        return new PlasticsBrepGeometryMetrics(
            bodies.Length,
            [.. bodyNames],
            totalVolM3,
            totalAreaM2,
            comM,
            [minX, minY, minZ],
            [maxX, maxY, maxZ],
            spanM,
            dOpen,
            projectedAreaM2,
            bboxProjectedAreaM2,
            gateM,
            gateAutoSelected,
            flowLengthM,
            effWidthM,
            ltRatio,
            internalLoopCount,
            estimatedObstructions,
            thicknessMetrics);
    }

    IBody2[] CollectSolidBodiesForPlastics(IModelDoc2 doc, string? bodyHandle)
    {
        if (!string.IsNullOrWhiteSpace(bodyHandle))
        {
            var b = Resolve(bodyHandle) as IBody2
                ?? throw new ArgumentException("bodyHandle 必须是有效的 IBody2 句柄。");
            return [b];
        }

        if (doc is IPartDoc part)
        {
            return Items(part.GetBodies2((int)swBodyType_e.swSolidBody, true)).OfType<IBody2>().ToArray();
        }

        if (doc is IAssemblyDoc asm)
        {
            var list = new List<IBody2>();
            foreach (IComponent2 comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
            {
                if (comp.IsSuppressed()) continue;
                foreach (IBody2 b in Items(comp.GetBodies3((int)swBodyType_e.swSolidBody, out _)).OfType<IBody2>())
                    list.Add(b);
            }
            return [.. list];
        }

        throw new ArgumentException("sw_plastics 仅支持零件（IPartDoc）或装配体（IAssemblyDoc）文档。");
    }

    static double[] EstimateFaceCentroidFromTrisOrBox(IFace2 face, float[]? tris)
    {
        if (tris is { Length: >= 9 })
        {
            double sx = 0, sy = 0, sz = 0, areaSum = 0;
            int triCount = tris.Length / 9;
            for (int i = 0; i < triCount; i++)
            {
                int b = i * 9;
                double x0 = tris[b], y0 = tris[b + 1], z0 = tris[b + 2];
                double x1 = tris[b + 3], y1 = tris[b + 4], z1 = tris[b + 5];
                double x2 = tris[b + 6], y2 = tris[b + 7], z2 = tris[b + 8];
                double[] e1 = [x1 - x0, y1 - y0, z1 - z0];
                double[] e2 = [x2 - x0, y2 - y0, z2 - z0];
                double a = 0.5 * InspGeo.VecLen(InspGeo.VecCross(e1, e2));
                if (!double.IsFinite(a) || a <= 0) continue;
                sx += a * (x0 + x1 + x2) / 3.0;
                sy += a * (y0 + y1 + y2) / 3.0;
                sz += a * (z0 + z1 + z2) / 3.0;
                areaSum += a;
            }
            if (areaSum > 0) return [sx / areaSum, sy / areaSum, sz / areaSum];
        }

        if (face.GetBox() is double[] fb && fb.Length >= 6)
            return [(fb[0] + fb[3]) * 0.5, (fb[1] + fb[4]) * 0.5, (fb[2] + fb[5]) * 0.5];
        return [0.0, 0.0, 0.0];
    }

    static void ComputeProjectedAreaM2(
        List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)> allFaces,
        double[] dOpen,
        out double silhouetteAreaM2,
        out double bboxProjectedAreaM2)
    {
        InspGeo.BuildOrthonormalBasis(dOpen, out double[] uAxis, out double[] vAxis);

        double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
        double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
        double halfNormalIntegral = 0.0;
        var uvTris = new List<(double u0, double v0, double u1, double v1, double u2, double v2)>();

        foreach (var f in allFaces)
        {
            if (f.Tris is not { Length: >= 9 } tris) continue;
            int triCount = tris.Length / 9;
            for (int t = 0; t < triCount; t++)
            {
                int b = t * 9;
                double[] p0 = [tris[b], tris[b + 1], tris[b + 2]];
                double[] p1 = [tris[b + 3], tris[b + 4], tris[b + 5]];
                double[] p2 = [tris[b + 6], tris[b + 7], tris[b + 8]];

                double[] e1 = [p1[0] - p0[0], p1[1] - p0[1], p1[2] - p0[2]];
                double[] e2 = [p2[0] - p0[0], p2[1] - p0[1], p2[2] - p0[2]];
                double[] cross = InspGeo.VecCross(e1, e2);
                halfNormalIntegral += 0.25 * Math.Abs(InspGeo.VecDot(cross, dOpen)); // 0.5 * triArea = 0.25 * |cross.d|

                double u0 = InspGeo.VecDot(p0, uAxis), v0 = InspGeo.VecDot(p0, vAxis);
                double u1 = InspGeo.VecDot(p1, uAxis), v1 = InspGeo.VecDot(p1, vAxis);
                double u2 = InspGeo.VecDot(p2, uAxis), v2 = InspGeo.VecDot(p2, vAxis);

                uMin = Math.Min(uMin, Math.Min(u0, Math.Min(u1, u2)));
                uMax = Math.Max(uMax, Math.Max(u0, Math.Max(u1, u2)));
                vMin = Math.Min(vMin, Math.Min(v0, Math.Min(v1, v2)));
                vMax = Math.Max(vMax, Math.Max(v0, Math.Max(v1, v2)));
                uvTris.Add((u0, v0, u1, v1, u2, v2));
            }
        }

        if (uvTris.Count == 0 || !double.IsFinite(uMin))
        {
            silhouetteAreaM2 = Math.Max(1e-6, halfNormalIntegral);
            bboxProjectedAreaM2 = silhouetteAreaM2;
            return;
        }

        double du = Math.Max(1e-6, uMax - uMin);
        double dv = Math.Max(1e-6, vMax - vMin);
        bboxProjectedAreaM2 = du * dv;

        // 2D rasterized non-overlapping silhouette in UV plane (96 x 96 grid)
        const int grid = 96;
        var filled = new bool[grid * grid];
        double invCellU = grid / du;
        double invCellV = grid / dv;

        static double EdgeFn(double ax, double ay, double bx, double by, double px, double py)
            => (px - ax) * (by - ay) - (py - ay) * (bx - ax);

        foreach (var tri in uvTris)
        {
            double triArea2 = Math.Abs(EdgeFn(tri.u0, tri.v0, tri.u1, tri.v1, tri.u2, tri.v2));
            if (triArea2 <= 1e-16) continue;

            int ix0 = Math.Clamp((int)Math.Floor((Math.Min(tri.u0, Math.Min(tri.u1, tri.u2)) - uMin) * invCellU), 0, grid - 1);
            int ix1 = Math.Clamp((int)Math.Floor((Math.Max(tri.u0, Math.Max(tri.u1, tri.u2)) - uMin) * invCellU), 0, grid - 1);
            int iy0 = Math.Clamp((int)Math.Floor((Math.Min(tri.v0, Math.Min(tri.v1, tri.v2)) - vMin) * invCellV), 0, grid - 1);
            int iy1 = Math.Clamp((int)Math.Floor((Math.Max(tri.v0, Math.Max(tri.v1, tri.v2)) - vMin) * invCellV), 0, grid - 1);

            for (int iy = iy0; iy <= iy1; iy++)
            {
                double py = vMin + (iy + 0.5) / invCellV;
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    if (filled[iy * grid + ix]) continue;
                    double px = uMin + (ix + 0.5) / invCellU;

                    double w0 = EdgeFn(tri.u1, tri.v1, tri.u2, tri.v2, px, py);
                    double w1 = EdgeFn(tri.u2, tri.v2, tri.u0, tri.v0, px, py);
                    double w2 = EdgeFn(tri.u0, tri.v0, tri.u1, tri.v1, px, py);
                    if ((w0 >= -1e-14 && w1 >= -1e-14 && w2 >= -1e-14)
                     || (w0 <= 1e-14 && w1 <= 1e-14 && w2 <= 1e-14))
                    {
                        filled[iy * grid + ix] = true;
                    }
                }
            }
        }

        int hitCells = 0;
        for (int i = 0; i < filled.Length; i++)
            if (filled[i]) hitCells++;

        double rasterAreaM2 = bboxProjectedAreaM2 * ((double)hitCells / (grid * grid));
        silhouetteAreaM2 = rasterAreaM2 > 1e-10 ? rasterAreaM2 : Math.Max(1e-6, halfNormalIntegral);
    }

    PlasticsRayThicknessMetrics MeasurePlasticsWallThickness(
        IModelDoc2 doc,
        string docId,
        IBody2[] bodies,
        List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)> allFaces,
        double totalVolM3,
        double totalAreaM2,
        double[] spanM,
        double? wallThicknessOverrideMm)
    {
        if (wallThicknessOverrideMm.HasValue)
        {
            double ov = wallThicknessOverrideMm.Value;
            return new PlasticsRayThicknessMetrics(0, 0, ov, ov, ov, ov, ov, ov, 1.0, "user_override");
        }

        const int targetTotalRays = 360;
        var samples = new List<(double[] PointM, double[] InwardDir, double WeightAreaMm2)>();
        foreach (var f in allFaces.OrderByDescending(x => x.AreaM2))
        {
            double frac = f.AreaM2 / Math.Max(totalAreaM2, 1e-12);
            if (allFaces.Count > 60 && frac < 0.001 && samples.Count >= 120) continue;
            int countForFace = Math.Clamp((int)Math.Ceiling(frac * targetTotalRays), 3, 24);
            double faceAreaMm2 = f.AreaM2 * 1e6;
            foreach (var (ptM, weightMm2) in InspGeo.SampleFacePointsWithAreaWeights(f.Face, faceAreaMm2, countForFace))
            {
                if (InspGeo.TryEvaluateFaceOutwardNormal(f.Face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                {
                    samples.Add((ptM, [-nOut[0], -nOut[1], -nOut[2]], weightMm2));
                }
            }
            if (samples.Count >= 480) break;
        }

        var rayHits = new List<(double ThicknessMm, double WeightAreaMm2)>();
        if (samples.Count > 0)
        {
            const double inwardOffsetM = 1e-6;
            var basePoints = new double[samples.Count * 3];
            var vectors = new double[samples.Count * 3];
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                basePoints[i * 3] = s.PointM[0] + inwardOffsetM * s.InwardDir[0];
                basePoints[i * 3 + 1] = s.PointM[1] + inwardOffsetM * s.InwardDir[1];
                basePoints[i * 3 + 2] = s.PointM[2] + inwardOffsetM * s.InwardDir[2];
                vectors[i * 3] = s.InwardDir[0];
                vectors[i * 3 + 1] = s.InwardDir[1];
                vectors[i * 3 + 2] = s.InwardDir[2];
            }

            string? prevActiveTitle = (App.ActiveDoc as IModelDoc2)?.GetTitle();
            bool switched = false;
            if (!Same(doc, App.ActiveDoc))
            {
                Activate(docId);
                switched = true;
            }

            try
            {
                int options = (int)swRayPtsOpts_e.swRayPtsOptsNORMALS | (int)swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT;
                int hitCount = PlasticsInvokeRayIntersections(doc, bodies, basePoints, vectors, options);
                double?[] minRayMm = new double?[samples.Count];
                if (hitCount > 0 && doc.GetRayIntersectionsPoints() is double[] rawHits && rawHits.Length >= hitCount * 6)
                {
                    int stride = rawHits.Length % hitCount == 0 ? rawHits.Length / hitCount : 9;
                    for (int h = 0; h < hitCount; h++)
                    {
                        int baseIdx = h * stride;
                        if (baseIdx + 5 >= rawHits.Length) break;
                        int rIdx = (int)Math.Round(rawHits[baseIdx + 1]);
                        if ((uint)rIdx >= (uint)samples.Count) continue;

                        var s = samples[rIdx];
                        double projM = (rawHits[baseIdx + 3] - s.PointM[0]) * s.InwardDir[0]
                                     + (rawHits[baseIdx + 4] - s.PointM[1]) * s.InwardDir[1]
                                     + (rawHits[baseIdx + 5] - s.PointM[2]) * s.InwardDir[2];
                        if (projM <= 2e-6) continue;
                        double tMm = projM * 1000.0;
                        if (!minRayMm[rIdx].HasValue || tMm < minRayMm[rIdx]!.Value)
                            minRayMm[rIdx] = tMm;
                    }
                }

                for (int i = 0; i < samples.Count; i++)
                {
                    if (minRayMm[i] is double tMm && double.IsFinite(tMm))
                        rayHits.Add((tMm, Math.Max(samples[i].WeightAreaMm2, 1e-6)));
                }
            }
            finally
            {
                if (switched && !string.IsNullOrEmpty(prevActiveTitle))
                {
                    int actErr = 0;
                    try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
                }
            }
        }

        if (rayHits.Count > 0)
        {
            rayHits.Sort((a, b) => a.ThicknessMm.CompareTo(b.ThicknessMm));
            double minMeasured = rayHits[0].ThicknessMm;
            double maxMeasured = rayHits[^1].ThicknessMm;
            double wSum = rayHits.Sum(x => x.WeightAreaMm2);
            double wMean = rayHits.Sum(x => x.ThicknessMm * x.WeightAreaMm2) / Math.Max(wSum, 1e-9);

            // Area-weighted quantiles suppress side-edge chord outliers on thin-walled parts
            double nominal = WeightedQuantile(rayHits, wSum, 0.50);
            double effThin = WeightedQuantile(rayHits, wSum, 0.10);
            double effThick = WeightedQuantile(rayHits, wSum, 0.85);
            // If side-edge chords exceed 3.5 * median, cap effectiveThick from in-wall quantile (0.75)
            if (effThick > nominal * 3.5)
                effThick = Math.Min(effThick, WeightedQuantile(rayHits, wSum, 0.75));
            effThick = Math.Max(effThick, nominal);
            effThin = Math.Min(effThin, nominal);

            return new PlasticsRayThicknessMetrics(
                samples.Count,
                rayHits.Count,
                minMeasured,
                maxMeasured,
                wMean,
                nominal,
                effThick,
                effThin,
                effThick / Math.Max(effThin, 1e-4),
                "brep_ray_intersections");
        }

        double estMm = Math.Clamp(2.0 * totalVolM3 / Math.Max(totalAreaM2, 1e-10) * 1000.0, 0.3, spanM.Min() * 1000.0);
        return new PlasticsRayThicknessMetrics(samples.Count, 0, estMm, estMm, estMm, estMm, estMm, estMm, 1.0, "volume_surface_fallback");
    }

    static double WeightedQuantile(List<(double ThicknessMm, double WeightAreaMm2)> sortedHits, double totalWeight, double q)
    {
        double target = q * totalWeight;
        double cum = 0.0;
        for (int i = 0; i < sortedHits.Count; i++)
        {
            cum += sortedHits[i].WeightAreaMm2;
            if (cum >= target)
                return sortedHits[i].ThicknessMm;
        }
        return sortedHits[^1].ThicknessMm;
    }

    static int PlasticsInvokeRayIntersections(IModelDoc2 doc, IBody2[] bodies, double[] basePoints, double[] vectors, int options)
    {
        try
        {
            var wrappers = bodies.Select(b => new DispatchWrapper(b)).ToArray();
            return doc.Extension.RayIntersections(wrappers, basePoints, vectors, options, 0.0, 1e-6, true);
        }
        catch
        {
            object[] objBodies = bodies.Cast<object>().ToArray();
            return doc.Extension.RayIntersections(objBodies, basePoints, vectors, options, 0.0, 1e-6, true);
        }
    }

    static double EstimateMaxFlowLengthM(
        List<(IFace2 Face, double AreaM2, double[] CentroidM, int LoopCount, float[]? Tris)> allFaces,
        double[] gateM,
        double nominalThicknessMm,
        double[] spanM)
    {
        // Collect sparse representative vertices from tessellation (up to ~160 nodes) to capture bent shells (L/U shapes)
        var nodes = new List<double[]> { gateM };
        double maxEuclid = 0.0;
        double minStepSq = Math.Pow(Math.Max(nominalThicknessMm * 1e-3 * 1.5, 0.002), 2);

        foreach (var f in allFaces)
        {
            double dc = InspGeo.VecDist(gateM, f.CentroidM);
            if (dc > maxEuclid) maxEuclid = dc;
            if (nodes.Count < 160 && nodes.All(n =>
            {
                double dx = n[0] - f.CentroidM[0], dy = n[1] - f.CentroidM[1], dz = n[2] - f.CentroidM[2];
                return dx * dx + dy * dy + dz * dz >= minStepSq;
            }))
            {
                nodes.Add(f.CentroidM);
            }

            if (f.Tris is { Length: >= 9 } tris)
            {
                int vCount = tris.Length / 3;
                int stride = Math.Max(1, vCount / 64);
                for (int v = 0; v < vCount; v += stride)
                {
                    int b = v * 3;
                    double[] pt = [tris[b], tris[b + 1], tris[b + 2]];
                    double d = InspGeo.VecDist(gateM, pt);
                    if (d > maxEuclid) maxEuclid = d;
                    if (nodes.Count < 160 && nodes.All(n =>
                    {
                        double dx = n[0] - pt[0], dy = n[1] - pt[1], dz = n[2] - pt[2];
                        return dx * dx + dy * dy + dz * dz >= minStepSq;
                    }))
                    {
                        nodes.Add(pt);
                    }
                }
            }
        }

        // K-nearest-neighbor geodesic bound along surface nodes
        int count = nodes.Count;
        if (count >= 4)
        {
            double maxNeighborRadius = Math.Max(0.025, 0.45 * Math.Sqrt(spanM[0] * spanM[0] + spanM[1] * spanM[1] + spanM[2] * spanM[2]));
            double[] dist = new double[count];
            bool[] visited = new bool[count];
            Array.Fill(dist, double.PositiveInfinity);
            dist[0] = 0.0;

            for (int iter = 0; iter < count; iter++)
            {
                int u = -1;
                double best = double.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (!visited[i] && dist[i] < best)
                    {
                        best = dist[i];
                        u = i;
                    }
                }
                if (u < 0 || !double.IsFinite(best)) break;
                visited[u] = true;

                // Connect to up to 8 closest nodes within maxNeighborRadius
                var neighbors = new List<(int idx, double d)>();
                for (int v = 0; v < count; v++)
                {
                    if (v == u || visited[v]) continue;
                    double d = InspGeo.VecDist(nodes[u], nodes[v]);
                    if (d <= maxNeighborRadius)
                        neighbors.Add((v, d));
                }
                neighbors.Sort((a, b) => a.d.CompareTo(b.d));
                int take = Math.Min(8, neighbors.Count);
                for (int k = 0; k < take; k++)
                {
                    int v = neighbors[k].idx;
                    double nd = best + neighbors[k].d;
                    if (nd < dist[v]) dist[v] = nd;
                }
            }

            double maxGeodesic = dist.Where(double.IsFinite).DefaultIfEmpty(maxEuclid).Max();
            // Guard against indirect zigzag inflation on simple convex plates
            if (maxGeodesic > maxEuclid * 1.05 && maxGeodesic <= maxEuclid * 2.5)
                return Math.Max(maxEuclid, maxGeodesic * 0.92);
        }

        return Math.Max(maxEuclid, 0.5 * nominalThicknessMm * 1e-3);
    }

    // ======================== Physics Solver (Cross-WLF + Hele-Shaw + Tait PVT + 1D Fourier) ========================

    static string[] ResolveRequestedStages(string action, string? stagesArg)
    {
        if (action is "fill" or "pack" or "cool" or "warp")
            return [action];

        if (string.IsNullOrWhiteSpace(stagesArg) || stagesArg.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            return ["fill", "pack", "cool", "warp"];

        var list = new List<string>();
        foreach (string raw in stagesArg.Split([',', ';', '+', '|', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string s = raw.Trim().ToLowerInvariant();
            if (s is "flow") s = "fill";
            else if (s is "packing") s = "pack";
            else if (s is "cooling") s = "cool";
            else if (s is "warpage") s = "warp";
            if (s is "fill" or "pack" or "cool" or "warp" && !list.Contains(s))
                list.Add(s);
        }
        return [.. list];
    }

    object RunCrossWlfHeleShawPhysicsSimulation(
        IModelDoc2 doc,
        string docId,
        string[] stages,
        PlasticsPolymerRecord polymer,
        bool materialMatchedExact,
        string[] candidateMatches,
        PlasticsAuxMaterialRecord moldMat,
        PlasticsAuxMaterialRecord coolantMat,
        PlasticsBrepGeometryMetrics geom,
        double? meltTempOverrideC,
        double? moldTempOverrideC,
        double? ejectTempOverrideC,
        double? coolantTempOverrideC,
        double? fillTimeOverrideSec,
        double? packTimeOverrideSec,
        double? packPressureOverrideMPa,
        double maxInjectionPressureMPa,
        double runnerLengthMm,
        double runnerDiameterMm,
        bool requireAddIn,
        string nativeUnavailableReason,
        object nativeProbeSummary)
    {
        double tMeltC = meltTempOverrideC ?? polymer.MeltTempC;
        double tMoldC = moldTempOverrideC ?? polymer.MoldTempC;
        double tEjectC = ejectTempOverrideC ?? polymer.EjectTempC;
        double tCoolantC = coolantTempOverrideC ?? 25.0;

        PlasticsNeed(tMeltC > tMoldC + 10.0, $"熔体温度 ({tMeltC:F1} °C) 必须显著高于模壁温度 ({tMoldC:F1} °C)。");
        PlasticsNeed(tEjectC > tMoldC + 1.0, $"顶出温度 ({tEjectC:F1} °C) 必须高于模壁温度 ({tMoldC:F1} °C)，否则无法完成有效冷却。");

        double tMeltK = tMeltC + 273.15;
        double tMoldK = tMoldC + 273.15;
        double tEjectK = tEjectC + 273.15;
        double tRefAmbK = 298.15;

        double hNomM = Math.Max(1e-4, geom.Thickness.NominalThicknessMm * 1e-3);
        double hThickM = Math.Max(hNomM, geom.Thickness.EffectiveThickSectionMm * 1e-3);
        double runnerLenM = runnerLengthMm * 1e-3;
        double runnerDiaM = runnerDiameterMm * 1e-3;
        double runnerVolM3 = runnerLenM > 0 ? Math.PI * 0.25 * runnerDiaM * runnerDiaM * runnerLenM : 0.0;
        double shotVolM3 = geom.VolumeM3 + runnerVolM3;

        // Polymer densities & thermal diffusivity in SI
        double rhoMeltKgM3 = polymer.Pvt != null
            ? EvaluateTaitDensityKgPerM3(polymer.Pvt, tMeltK, PlasticsAtmosphericPressurePa)
            : polymer.MeltDensityKgPerM3;
        double rhoSolidKgM3 = polymer.Pvt != null
            ? EvaluateTaitDensityKgPerM3(polymer.Pvt, tRefAmbK, PlasticsAtmosphericPressurePa)
            : polymer.SolidDensityKgPerM3;
        double rhoAvgKgM3 = 0.5 * (rhoMeltKgM3 + rhoSolidKgM3);
        double thermalDiffusivityM2PerS = polymer.ConductivityWPerMK / Math.Max(rhoAvgKgM3 * polymer.SpecificHeatJPerKgK, 100.0);

        double partMassKg = geom.VolumeM3 * rhoSolidKgM3;
        double runnerMassKg = runnerVolM3 * rhoSolidKgM3;
        double shotMassKg = partMassKg + runnerMassKg;

        // 1. Fill stage: auto fill time -> Rabinowitsch shear rate -> Cross-WLF viscosity -> Hele-Shaw slit drop
        double tFreezeScaleSec = Math.Pow(hNomM * 0.5, 2) / Math.Max(thermalDiffusivityM2PerS, 1e-9);
        double autoFillSec = Math.Clamp(
            0.09 * tFreezeScaleSec,
            0.25,
            Math.Clamp(0.45 * Math.Pow(shotVolM3 * 1e6, 0.36), 0.4, 8.0));
        double tFillSec = fillTimeOverrideSec ?? autoFillSec;

        double volFlowRateM3PerS = shotVolM3 / Math.Max(tFillSec, 1e-3);
        double nIdx = Math.Clamp(polymer.Viscosity.PowerLawN, 0.12, 0.95);
        double rabinowitschSlit = (2.0 * nIdx + 1.0) / (3.0 * nIdx);
        double apparentShearRate = (6.0 * volFlowRateM3PerS) / Math.Max(geom.EffectiveFlowWidthM * hNomM * hNomM, 1e-15);
        double wallShearRate = apparentShearRate * rabinowitschSlit;

        // Frozen skin thickness fraction (dimensionless Stefan/Graetz estimate)
        double thetaDim = Math.Clamp((polymer.GlassTempC - tMoldC) / Math.Max(tMeltC - tMoldC, 1.0), 0.15, 0.85);
        double frozenLayerFraction = Math.Clamp(0.55 * thetaDim * Math.Sqrt(thermalDiffusivityM2PerS * tFillSec) / Math.Max(hNomM * 0.5, 1e-5), 0.03, 0.42);
        double hEffM = hNomM * (1.0 - frozenLayerFraction);

        double effectiveApparentShear = (6.0 * volFlowRateM3PerS) / Math.Max(geom.EffectiveFlowWidthM * hEffM * hEffM, 1e-15);
        double effectiveWallShear = effectiveApparentShear * rabinowitschSlit;

        // Pressure-coupled Cross-WLF fixed-point loop (converges P_inj <-> D3 pressure dependence)
        double pEstPa = 2.0e7;
        double effViscPaS = 0.0;
        double wallShearStressPa = 0.0;
        double dpCavityPa = 0.0;
        double dpRunnerPa = 0.0;
        double dpGatePa = 0.0;
        double meltTempDropC = 0.0;
        double shearHeatingC = 0.0;

        for (int iter = 0; iter < 6; iter++)
        {
            double meanP = 0.5 * pEstPa;
            double v0 = EvaluateCrossWlfViscosityPaS(polymer.Viscosity, tMeltK, meanP, effectiveWallShear);
            double tauPreview = v0 * effectiveWallShear;

            // Conduction loss vs viscous dissipation heating (Brinkman balance)
            double gzInv = (thermalDiffusivityM2PerS * tFillSec) / Math.Max(Math.Pow(hEffM * 0.5, 2), 1e-10);
            meltTempDropC = (tMeltC - tMoldC) * Math.Clamp(0.28 * Math.Sqrt(gzInv), 0.01, 0.28);
            double brinkmanHeating = (tauPreview * effectiveWallShear * tFillSec) / Math.Max(rhoMeltKgM3 * polymer.SpecificHeatJPerKgK, 1000.0);
            shearHeatingC = Math.Clamp(0.35 * brinkmanHeating, 0.0, 22.0);
            double tFlowEffK = Math.Max(tEjectK + 15.0, tMeltK - meltTempDropC + shearHeatingC);

            effViscPaS = EvaluateCrossWlfViscosityPaS(polymer.Viscosity, tFlowEffK, meanP, effectiveWallShear);
            wallShearStressPa = effViscPaS * effectiveWallShear;
            dpCavityPa = (2.0 * wallShearStressPa * geom.FlowLengthM) / Math.Max(hEffM, 1e-5);

            if (runnerLenM > 0)
            {
                double rabinowitschPipe = (3.0 * nIdx + 1.0) / (4.0 * nIdx);
                double srRun = (32.0 * volFlowRateM3PerS / (Math.PI * Math.Pow(runnerDiaM, 3))) * rabinowitschPipe;
                double viscRun = EvaluateCrossWlfViscosityPaS(polymer.Viscosity, tMeltK, pEstPa * 0.85, srRun);
                dpRunnerPa = (4.0 * viscRun * srRun * runnerLenM) / Math.Max(runnerDiaM, 1e-4);
            }

            // Bagley entrance / gate loss estimate (~1.5 MPa + minor orifice term)
            dpGatePa = Math.Max(3.0e5, 0.05 * dpCavityPa);
            pEstPa = dpCavityPa + dpRunnerPa + dpGatePa;
        }

        double maxAllowedInjPa = maxInjectionPressureMPa * 1e6;
        double peakInjPa = pEstPa;
        bool isShortShot = peakInjPa > maxAllowedInjPa;
        double fillPressureRatio = peakInjPa / maxAllowedInjPa;

        // 2. Pack stage: Tait PVT shrinkage + gate seal time
        double autoPackSec = Math.Clamp(0.38 * tFreezeScaleSec * 2.2, 1.0, 25.0);
        double tPackSec = packTimeOverrideSec ?? autoPackSec;
        double pPackPa = packPressureOverrideMPa.HasValue
            ? packPressureOverrideMPa.Value * 1e6
            : Math.Min(0.80 * peakInjPa, 0.85 * maxAllowedInjPa);

        double cavityMeanPressureDuringFillPa = 0.48 * dpCavityPa;
        double effectiveClampingPressurePa = Math.Max(cavityMeanPressureDuringFillPa, 0.72 * pPackPa);
        double clampingForceN = effectiveClampingPressurePa * geom.ProjectedAreaM2;
        double clampingForceTonne = clampingForceN / 9806.65;

        double volShrinkagePct;
        double unpackedVolShrinkagePct;
        double meltSpecificVolM3Kg;
        double packedSpecificVolM3Kg;
        double finalSpecificVolM3Kg;
        if (polymer.Pvt != null)
        {
            // Effective cavity freeze temperature under holding pressure (~ average between T_melt and T_eject weighted to T_trans)
            double tEffectiveSealK = 0.30 * tMeltK + 0.70 * tEjectK;
            double pEffectivePackPa = pPackPa * 0.78;
            meltSpecificVolM3Kg = EvaluateTaitSpecificVolumeM3PerKg(polymer.Pvt, tMeltK, PlasticsAtmosphericPressurePa);
            packedSpecificVolM3Kg = EvaluateTaitSpecificVolumeM3PerKg(polymer.Pvt, tEffectiveSealK, pEffectivePackPa);
            finalSpecificVolM3Kg = EvaluateTaitSpecificVolumeM3PerKg(polymer.Pvt, tRefAmbK, PlasticsAtmosphericPressurePa);

            unpackedVolShrinkagePct = Math.Max(0.2, (meltSpecificVolM3Kg - finalSpecificVolM3Kg) / meltSpecificVolM3Kg * 100.0);
            volShrinkagePct = Math.Clamp((packedSpecificVolM3Kg - finalSpecificVolM3Kg) / packedSpecificVolM3Kg * 100.0, 0.15, unpackedVolShrinkagePct);
        }
        else
        {
            meltSpecificVolM3Kg = 1.0 / rhoMeltKgM3;
            finalSpecificVolM3Kg = 1.0 / rhoSolidKgM3;
            packedSpecificVolM3Kg = 0.5 * (meltSpecificVolM3Kg + finalSpecificVolM3Kg);
            unpackedVolShrinkagePct = Math.Max(0.5, (meltSpecificVolM3Kg - finalSpecificVolM3Kg) / meltSpecificVolM3Kg * 100.0);
            volShrinkagePct = unpackedVolShrinkagePct * 0.55;
        }

        double linearShrinkageIsoPct = (1.0 - Math.Pow(Math.Max(1e-4, 1.0 - volShrinkagePct / 100.0), 1.0 / 3.0)) * 100.0;
        double anisoRatio = polymer.FiberPercent > 0 ? 0.42 : 0.92;
        double linearShrinkageParallelPct = linearShrinkageIsoPct * anisoRatio;
        double linearShrinkageNormalPct = linearShrinkageIsoPct * (polymer.FiberPercent > 0 ? 1.55 : 1.08);
        double sinkMarkRiskIndex = geom.Thickness.ThicknessUniformityRatio;
        double estimatedSinkDepthMm = geom.Thickness.EffectiveThickSectionMm * (volShrinkagePct / 100.0) * Math.Max(0.0, sinkMarkRiskIndex - 1.05) * 0.35;

        // 3. Cool stage: 1D Transient Fourier conduction equation
        double moldThermalResistanceFactor = 1.0 + 0.08 * (polymer.ConductivityWPerMK / Math.Max(moldMat.ConductivityWPerMK, 1.0)) * 100.0;
        double logRatio = Math.Log(Math.Max(1.0001, (4.0 / Math.PI) * ((tMeltC - tMoldC) / Math.Max(tEjectC - tMoldC, 0.5))));
        double nominalCoolingTimeSec = (hNomM * hNomM / (Math.PI * Math.PI * thermalDiffusivityM2PerS)) * logRatio * moldThermalResistanceFactor;
        double thickSectionCoolingTimeSec = (hThickM * hThickM / (Math.PI * Math.PI * thermalDiffusivityM2PerS)) * logRatio * moldThermalResistanceFactor;
        double partCoolingTimeSec = Math.Max(nominalCoolingTimeSec, thickSectionCoolingTimeSec);
        double moldOpenCloseSec = 4.5;
        double estimatedCycleTimeSec = tFillSec + tPackSec + partCoolingTimeSec + moldOpenCloseSec;

        double heatRemovalPerShotJ = shotMassKg * polymer.SpecificHeatJPerKgK * (tMeltC - tEjectC);
        double avgCoolingHeatLoadW = heatRemovalPerShotJ / Math.Max(estimatedCycleTimeSec, 0.5);
        double requiredCoolantFlowKgPerS = avgCoolingHeatLoadW / Math.Max(coolantMat.SpecificHeatJPerKgK * 2.0, 100.0); // dT_coolant = 2 K
        double requiredCoolantFlowLPerMin = (requiredCoolantFlowKgPerS / Math.Max(coolantMat.DensityKgPerM3, 500.0)) * 60000.0;

        // 4. Warp stage: differential shrinkage + thermal asymmetry + fiber anisotropy
        double freeShrinkageDispM = (linearShrinkageIsoPct / 100.0) * geom.FlowLengthM;
        double moldTempDiffK = Math.Max(2.0, 0.15 * Math.Abs(tMoldC - tCoolantC));
        double thermalBendingStrain = polymer.CteParallelPerK * moldTempDiffK;
        double thicknessDiffStrain = ((linearShrinkageNormalPct - linearShrinkageParallelPct) / 100.0)
                                   + 0.25 * (linearShrinkageIsoPct / 100.0) * Math.Clamp(geom.Thickness.ThicknessUniformityRatio - 1.0, 0.0, 1.5);
        double totalCurvatureStrain = thermalBendingStrain + thicknessDiffStrain;
        // Out-of-plane bending deflection ~ k_geom * (strain / h) * L^2 / 8, damped by structural rigidity (aspect & modulus)
        double slendernessFactor = Math.Clamp(geom.FlowLengthM / Math.Max(hNomM, 1e-4), 1.0, 220.0);
        double structuralStiffnessFactor = Math.Clamp(2.2e9 / Math.Max(polymer.YoungModulusParallelPa, 5.0e7), 0.25, 2.5);
        double warpageOutOfPlaneM = (totalCurvatureStrain / (8.0 * hNomM)) * geom.FlowLengthM * geom.FlowLengthM * 0.22 * Math.Sqrt(structuralStiffnessFactor);
        warpageOutOfPlaneM = Math.Min(warpageOutOfPlaneM, geom.BboxSpanM.Max() * 0.15);
        double totalWarpageDispM = Math.Sqrt(warpageOutOfPlaneM * warpageOutOfPlaneM + Math.Pow(freeShrinkageDispM * 0.35, 2));

        // 5. Flow defects & diagnostics (aligned with Standard/STRING.STD engineering limits)
        string shearStressStatus = wallShearStressPa > polymer.MaxShearStressPa
            ? "exceeded"
            : (wallShearStressPa > 0.75 * polymer.MaxShearStressPa ? "warning" : "ok");
        string shearRateStatus = effectiveWallShear > polymer.MaxShearRatePerS
            ? "exceeded"
            : (effectiveWallShear > 0.75 * polymer.MaxShearRatePerS ? "warning" : "ok");

        string weldLineRisk = geom.EstimatedThroughObstructionCount >= 2 || (geom.EstimatedThroughObstructionCount >= 1 && geom.Thickness.ThicknessUniformityRatio > 1.8)
            ? "high"
            : (geom.EstimatedThroughObstructionCount == 1 || geom.Thickness.ThicknessUniformityRatio > 1.6 ? "medium" : "low");

        string airTrapRisk = (geom.FlowLengthToThicknessRatio > 140 || isShortShot || geom.InternalLoopCount >= 4)
            ? "high"
            : (geom.FlowLengthToThicknessRatio > 90 || geom.Thickness.ThicknessUniformityRatio > 1.75 ? "medium" : "low");

        bool includeFill = stages.Contains("fill");
        bool includePack = stages.Contains("pack");
        bool includeCool = stages.Contains("cool");
        bool includeWarp = stages.Contains("warp");

        var warnings = new List<string>();
        if (isShortShot)
            warnings.Add($"峰值注射压力 {peakInjPa * 1e-6:F2} MPa 超过机台上限 {maxInjectionPressureMPa:F1} MPa，存在短射（Short Shot）风险。");
        else if (fillPressureRatio > 0.90)
            warnings.Add($"峰值注射压力达上限的 {fillPressureRatio * 100:F1}%（>90%），建议提高熔温或增厚壁厚/多点浇口。");
        else if (fillPressureRatio > 0.66)
            warnings.Add($"峰值注射压力占机台能力 {fillPressureRatio * 100:F1}%（>66%）。");

        if (shearStressStatus != "ok")
            warnings.Add($"壁面剪切应力 {wallShearStressPa * 1e-3:F1} kPa 接近或超过材料上限 {polymer.MaxShearStressPa * 1e-3:F1} kPa，存在表面熔体破裂/喷射纹风险。");
        if (shearRateStatus != "ok")
            warnings.Add($"壁面剪切速率 {effectiveWallShear:F0} 1/s 接近或超过材料上限 {polymer.MaxShearRatePerS:F0} 1/s，可能引起降解。");
        if (geom.Thickness.ThicknessUniformityRatio > 2.0)
            warnings.Add($"壁厚不均匀度 {geom.Thickness.ThicknessUniformityRatio:F2}x（{geom.Thickness.EffectiveThinSectionMm:F2}..{geom.Thickness.EffectiveThickSectionMm:F2} mm），易产生迟滞与缩痕/翘曲。");
        if (!materialMatchedExact)
            warnings.Add($"材料名称按关键字匹配为 '{polymer.Id}'（候选：{string.Join(" / ", candidateMatches)}）。");

        return new
        {
            engine = "cross_wlf_heleshaw_native",
            unitSystem = "SI_with_engineering_aliases",
            document = new
            {
                id = docId,
                title = doc.GetTitle()
            },
            stagesRequested = stages,
            nativeAddInProbe = new
            {
                requireAddIn,
                available = false,
                reason = nativeUnavailableReason,
                details = nativeProbeSummary
            },
            material = new
            {
                id = polymer.Id,
                family = polymer.FamilyName,
                company = polymer.Company,
                grade = polymer.GradeName,
                source = polymer.Source,
                matchedExact = materialMatchedExact,
                moldMaterial = moldMat.Name,
                coolantMaterial = coolantMat.Name,
                processTemperaturesC = new
                {
                    meltTempC = InspGeo.CleanDouble(tMeltC),
                    moldTempC = InspGeo.CleanDouble(tMoldC),
                    ejectTempC = InspGeo.CleanDouble(tEjectC),
                    coolantTempC = InspGeo.CleanDouble(tCoolantC)
                },
                propertiesSI = new
                {
                    meltTempK = InspGeo.CleanDouble(tMeltK),
                    moldTempK = InspGeo.CleanDouble(tMoldK),
                    ejectTempK = InspGeo.CleanDouble(tEjectK),
                    specificHeatJPerKgK = InspGeo.CleanDouble(polymer.SpecificHeatJPerKgK),
                    conductivityWPerMK = InspGeo.CleanDouble(polymer.ConductivityWPerMK),
                    thermalDiffusivityM2PerS,
                    solidDensityKgPerM3 = InspGeo.CleanDouble(rhoSolidKgM3),
                    meltDensityKgPerM3 = InspGeo.CleanDouble(rhoMeltKgM3),
                    youngModulusParallelPa = polymer.YoungModulusParallelPa,
                    poissonRatio12 = polymer.PoissonRatio12,
                    cteParallelPerK = polymer.CteParallelPerK,
                    fiberPercent = polymer.FiberPercent,
                    crossWlf = polymer.Viscosity
                }
            },
            geometry = new
            {
                bodyCount = geom.BodyCount,
                bodyNames = geom.BodyNames,
                volumeM3 = geom.VolumeM3,
                volumeCm3 = InspGeo.CleanDouble(geom.VolumeM3 * 1e6),
                surfaceAreaM2 = geom.SurfaceAreaM2,
                surfaceAreaMm2 = InspGeo.CleanDouble(geom.SurfaceAreaM2 * 1e6),
                projectedAreaM2 = geom.ProjectedAreaM2,
                projectedAreaCm2 = InspGeo.CleanDouble(geom.ProjectedAreaM2 * 1e4),
                bboxProjectedAreaM2 = geom.BboxProjectedAreaM2,
                moldOpeningDirection = geom.MoldOpeningDirectionUnit.Select(InspGeo.CleanDouble).ToArray(),
                bboxSpanMm = geom.BboxSpanM.Select(v => InspGeo.CleanDouble(v * 1000.0)).ToArray(),
                gateLocationM = geom.GateLocationM,
                gateLocationMm = geom.GateLocationM.Select(v => InspGeo.CleanDouble(v * 1000.0)).ToArray(),
                gateAutoSelected = geom.GateAutoSelected,
                flowLengthM = geom.FlowLengthM,
                flowLengthMm = InspGeo.CleanDouble(geom.FlowLengthM * 1000.0),
                flowLengthToThicknessRatio = InspGeo.CleanDouble(geom.FlowLengthToThicknessRatio),
                partMassKg = partMassKg,
                partMassG = InspGeo.CleanDouble(partMassKg * 1000.0),
                shotMassKg = shotMassKg,
                shotMassG = InspGeo.CleanDouble(shotMassKg * 1000.0),
                wallThickness = new
                {
                    source = geom.Thickness.Source,
                    totalRays = geom.Thickness.TotalRays,
                    hitRays = geom.Thickness.HitRays,
                    nominalWallThicknessMm = InspGeo.CleanDouble(geom.Thickness.NominalThicknessMm),
                    nominalWallThicknessM = hNomM,
                    effectiveThinSectionMm = InspGeo.CleanDouble(geom.Thickness.EffectiveThinSectionMm),
                    effectiveThickSectionMm = InspGeo.CleanDouble(geom.Thickness.EffectiveThickSectionMm),
                    minMeasuredMm = geom.Thickness.MinMeasuredMm.HasValue ? (double?)InspGeo.CleanDouble(geom.Thickness.MinMeasuredMm.Value) : null,
                    maxMeasuredMm = geom.Thickness.MaxMeasuredMm.HasValue ? (double?)InspGeo.CleanDouble(geom.Thickness.MaxMeasuredMm.Value) : null,
                    areaWeightedMeanMm = geom.Thickness.AreaWeightedMeanMm.HasValue ? (double?)InspGeo.CleanDouble(geom.Thickness.AreaWeightedMeanMm.Value) : null,
                    uniformityRatio = InspGeo.CleanDouble(geom.Thickness.ThicknessUniformityRatio)
                }
            },
            fill = !includeFill ? null : new
            {
                fillTimeSec = InspGeo.CleanDouble(tFillSec),
                autoCalculatedFillTime = !fillTimeOverrideSec.HasValue,
                volumetricFlowRateM3PerS = volFlowRateM3PerS,
                volumetricFlowRateCcPerSec = InspGeo.CleanDouble(volFlowRateM3PerS * 1e6),
                effectiveViscosityPaS = InspGeo.CleanDouble(effViscPaS),
                wallShearRatePerS = InspGeo.CleanDouble(effectiveWallShear),
                maxShearRateLimitPerS = polymer.MaxShearRatePerS,
                shearRateStatus,
                wallShearStressPa = wallShearStressPa,
                wallShearStressMPa = InspGeo.CleanDouble(wallShearStressPa * 1e-6),
                maxShearStressLimitPa = polymer.MaxShearStressPa,
                shearStressStatus,
                frozenLayerFractionAtEndOfFill = InspGeo.CleanDouble(frozenLayerFraction),
                meltTemperatureChangeC = new
                {
                    coolingLossC = InspGeo.CleanDouble(-meltTempDropC),
                    viscousShearHeatingC = InspGeo.CleanDouble(shearHeatingC),
                    effectiveBulkTempC = InspGeo.CleanDouble(tMeltC - meltTempDropC + shearHeatingC)
                },
                cavityPressureDropPa = dpCavityPa,
                runnerPressureDropPa = dpRunnerPa,
                gatePressureDropPa = dpGatePa,
                peakInjectionPressurePa = peakInjPa,
                peakInjectionPressureMPa = InspGeo.CleanDouble(peakInjPa * 1e-6),
                machineMaxInjectionPressurePa = maxAllowedInjPa,
                machinePressureUtilizationPct = InspGeo.CleanDouble(fillPressureRatio * 100.0),
                shortShotRisk = isShortShot,
                clampingForceN = clampingForceN,
                clampingForceKN = InspGeo.CleanDouble(clampingForceN * 1e-3),
                clampingForceTonne = InspGeo.CleanDouble(clampingForceTonne),
                weldLineRisk = new
                {
                    level = weldLineRisk,
                    internalFaceLoopCount = geom.InternalLoopCount,
                    estimatedFlowSplittingObstructions = geom.EstimatedThroughObstructionCount
                },
                airTrapRisk = new
                {
                    level = airTrapRisk,
                    flowLengthToThicknessRatio = InspGeo.CleanDouble(geom.FlowLengthToThicknessRatio)
                }
            },
            pack = !includePack ? null : new
            {
                packTimeSec = InspGeo.CleanDouble(tPackSec),
                packPressurePa = pPackPa,
                packPressureMPa = InspGeo.CleanDouble(pPackPa * 1e-6),
                clampingForceDuringPackN = clampingForceN,
                clampingForceDuringPackTonne = InspGeo.CleanDouble(clampingForceTonne),
                pvtModel = polymer.Pvt?.ModelKind ?? "constant_density_fallback",
                meltSpecificVolumeM3PerKg = meltSpecificVolM3Kg,
                packedSpecificVolumeM3PerKg = packedSpecificVolM3Kg,
                finalSpecificVolumeM3PerKg = finalSpecificVolM3Kg,
                volumetricShrinkagePct = InspGeo.CleanDouble(volShrinkagePct),
                unpackedVolumetricShrinkagePct = InspGeo.CleanDouble(unpackedVolShrinkagePct),
                linearShrinkageIsotropicPct = InspGeo.CleanDouble(linearShrinkageIsoPct),
                linearShrinkageParallelPct = InspGeo.CleanDouble(linearShrinkageParallelPct),
                linearShrinkageNormalPct = InspGeo.CleanDouble(linearShrinkageNormalPct),
                sinkMarkRisk = sinkMarkRiskIndex > 1.6 ? "high" : (sinkMarkRiskIndex > 1.25 ? "medium" : "low"),
                estimatedMaxSinkDepthMm = InspGeo.CleanDouble(estimatedSinkDepthMm)
            },
            cool = !includeCool ? null : new
            {
                equation = "1D_Fourier_Transient_Conduction",
                nominalWallCoolingTimeSec = InspGeo.CleanDouble(nominalCoolingTimeSec),
                thickestSectionCoolingTimeSec = InspGeo.CleanDouble(thickSectionCoolingTimeSec),
                recommendedCoolingTimeSec = InspGeo.CleanDouble(partCoolingTimeSec),
                estimatedTotalCycleTimeSec = InspGeo.CleanDouble(estimatedCycleTimeSec),
                heatRemovalPerShotJ = heatRemovalPerShotJ,
                averageCoolingHeatLoadW = InspGeo.CleanDouble(avgCoolingHeatLoadW),
                requiredCoolantFlowKgPerS = requiredCoolantFlowKgPerS,
                requiredCoolantFlowLPerMin = InspGeo.CleanDouble(requiredCoolantFlowLPerMin)
            },
            warp = !includeWarp ? null : new
            {
                totalMaxDisplacementM = totalWarpageDispM,
                totalMaxDisplacementMm = InspGeo.CleanDouble(totalWarpageDispM * 1000.0),
                freeLinearShrinkageDisplacementM = freeShrinkageDispM,
                freeLinearShrinkageDisplacementMm = InspGeo.CleanDouble(freeShrinkageDispM * 1000.0),
                outOfPlaneBendingWarpageM = warpageOutOfPlaneM,
                outOfPlaneBendingWarpageMm = InspGeo.CleanDouble(warpageOutOfPlaneM * 1000.0),
                warpageToLengthRatioPct = InspGeo.CleanDouble(totalWarpageDispM / Math.Max(geom.FlowLengthM, 1e-6) * 100.0),
                governingDrivers = new
                {
                    differentialShrinkageStrain = InspGeo.CleanDouble(thicknessDiffStrain),
                    moldThermalAsymmetryStrain = InspGeo.CleanDouble(thermalBendingStrain),
                    assumedMoldTempGradientK = InspGeo.CleanDouble(moldTempDiffK),
                    slendernessRatio = InspGeo.CleanDouble(slendernessFactor),
                    fiberOrientationAnisotropy = polymer.FiberPercent > 0
                },
                riskLevel = (totalWarpageDispM * 1000.0 > Math.Max(0.5, geom.FlowLengthM * 1000.0 * 0.005))
                    ? "high"
                    : (totalWarpageDispM * 1000.0 > 0.25 ? "medium" : "low")
            },
            warnings
        };
    }

    static void PlasticsNeed(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
