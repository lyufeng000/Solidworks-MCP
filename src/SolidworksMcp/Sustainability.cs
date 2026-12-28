using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.sustainability;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    public object SustainabilityAnalyze(
        string document,
        string action,
        string? materialName,
        string? materialClass,
        string? materialLibrary,
        double? recycledContentPercent,
        string[]? components,
        string? manufacturingRegion,
        string? manufacturingProcess,
        string? paint,
        string? useRegion,
        double? durationOfUse,
        string? durationUnit,
        JsonElement transportation,
        JsonElement endOfLife,
        string? reportPath,
        bool requireAddIn = false)
    {
        return SustainabilityDispatchCore(
            document,
            action,
            materialName,
            materialClass,
            materialLibrary,
            recycledContentPercent,
            components,
            manufacturingRegion,
            manufacturingProcess,
            paint,
            useRegion,
            durationOfUse,
            durationUnit,
            transportation,
            endOfLife,
            reportPath,
            requireAddIn);
    }

    void EnsureSustainabilityInterop()
    {
        if (!catalog.Interfaces.ContainsKey("ISustainabilityApp"))
            throw new InvalidOperationException("未加载 SolidWorks.Interop.sustainability.dll；请确认本机已安装 SOLIDWORKS Sustainability 接口库。");
    }

    object SustainabilityDispatchCore(
        string document,
        string action,
        string? materialName,
        string? materialClass,
        string? materialLibrary,
        double? recycledContentPercent,
        string[]? components,
        string? manufacturingRegion,
        string? manufacturingProcess,
        string? paint,
        string? useRegion,
        double? durationOfUse,
        string? durationUnit,
        JsonElement transportation,
        JsonElement endOfLife,
        string? reportPath,
        bool requireAddIn)
    {
        string act = string.IsNullOrWhiteSpace(action) ? "analyze" : action.Trim().ToLowerInvariant();
        if (act is not ("analyze" or "status" or "probe"))
            throw new ArgumentException("action 必须为 analyze、status 或 probe。");

        bool interopLoaded = catalog.Interfaces.ContainsKey("ISustainabilityApp");
        string swDir = SustainabilityUtil.ResolveSwInstallDir();
        int swMajor = typeof(ISldWorks).Assembly.GetName().Version!.Major;
        int swYear = swMajor + 1992;
        var envProbe = SustainabilityUtil.ProbeEnvironment(swDir, swYear);

        string currentLang = "";
        if (app != null)
        {
            try { currentLang = app.GetCurrentLanguage() ?? ""; } catch { }
        }

        if (act == "probe")
        {
            if (requireAddIn && !interopLoaded)
                EnsureSustainabilityInterop();

            if (app != null && !string.IsNullOrWhiteSpace(document) && !string.Equals(document, "session", StringComparison.OrdinalIgnoreCase))
            {
                Document(document, active: false);
            }

            object? resolvedMatPreview = null;
            if (!string.IsNullOrWhiteSpace(materialName))
            {
                string? explicitLib = string.IsNullOrWhiteSpace(materialLibrary) ? null : Absolute(materialLibrary!);
                var rm = SustainabilityUtil.ResolveMaterial(swDir, currentLang, explicitLib, materialName!, materialClass);
                resolvedMatPreview = new
                {
                    databasePath = rm.DatabasePath,
                    materialClass = rm.MaterialClass,
                    materialName = rm.MaterialName,
                    englishClass = rm.EnglishClass,
                    englishName = rm.EnglishName,
                    matId = rm.MatId,
                    densityKgM3 = rm.DensityKgM3,
                    localizedDatabasePath = rm.LocalizedDatabasePath,
                    localizedClass = rm.LocalizedClass,
                    localizedName = rm.LocalizedName,
                    hasEnvironmentalData = rm.HasEnvironmentalData
                };
            }

            bool swConnected = app != null;
            bool addInLoadedInSession = false;
            bool swgAppAvailable = false;
            int? loadAddInCode = null;
            if (swConnected && envProbe.SldGreenInstalled)
            {
                var existingSwg = GetSwgAppObject(swMajor);
                addInLoadedInSession = existingSwg != null;
                swgAppAvailable = existingSwg != null;
            }

            return new
            {
                engine = (interopLoaded && envProbe.EnvironmentReady && (!swConnected || swgAppAvailable)) ? "sustainability_addin" : "lca_native",
                action = act,
                interopLoaded,
                ready = envProbe.EnvironmentReady && (!swConnected || swgAppAvailable),
                nativeEngineReady = true,
                connected = swConnected,
                addInLoadedInSession,
                loadAddInCode,
                swgAppAvailable,
                environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
                resolvedMaterial = resolvedMatPreview,
                diagnostic = envProbe.Diagnostic
            };
        }

        // 前置参数校验（无论 add-in 或 lca_native 均一致校验）
        var parsedOpts = SustainabilityUtil.ParseAndValidateOptions(
            recycledContentPercent,
            manufacturingRegion,
            manufacturingProcess,
            paint,
            useRegion,
            durationOfUse,
            durationUnit,
            transportation,
            endOfLife,
            reportPath,
            Absolute);

        bool isSessionDoc = string.IsNullOrWhiteSpace(document) || string.Equals(document, "session", StringComparison.OrdinalIgnoreCase);
        if (isSessionDoc)
        {
            if (act == "analyze")
                throw new ArgumentException("action=analyze 必须提供目标零件或装配体的 document 句柄。");

            if (app == null || app.ActiveDoc is not IModelDoc2 activeFallback)
            {
                return new
                {
                    engine = "lca_native",
                    document = "session",
                    action = act,
                    interopLoaded,
                    ready = false,
                    nativeEngineReady = true,
                    connected = app != null,
                    activeDocument = (string?)null,
                    sustainabilityAppAvailable = false,
                    environmentalImpactAvailable = false,
                    environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
                    diagnostic = app == null
                        ? "尚未连接 SOLIDWORKS 会话（可先调用 sw_connect，或使用 action=\"probe\" 进行离线环境探测）。"
                        : "当前 SOLIDWORKS 会话无活动零件或装配体文档。"
                };
            }

            document = Ref(activeFallback);
        }

        var doc = Document(document, active: act == "analyze");
        int docType = doc.GetType();
        Need(docType is (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY,
            "Sustainability 仅支持零件（part）和装配体（assembly），不支持工程图。");
        bool isPart = docType == (int)swDocumentTypes_e.swDocPART;

        SustainabilityUtil.ResolvedSldMaterial? resolvedMat = null;
        if (!string.IsNullOrWhiteSpace(materialName))
        {
            string? explicitLib = string.IsNullOrWhiteSpace(materialLibrary) ? null : Absolute(materialLibrary!);
            resolvedMat = SustainabilityUtil.ResolveMaterial(swDir, currentLang, explicitLib, materialName!, materialClass);
            if (act == "analyze" && isPart && doc is IPartDoc partDocForSet)
            {
                SustainabilityUtil.ApplyPartMaterialOnModel(partDocForSet, doc, resolvedMat);
            }
        }

        double? massKg = null;
        double? volumeMm3 = null;
        double? surfaceAreaMm2 = null;
        try
        {
            if (doc.Extension.CreateMassProperty2() is IMassProperty2 mp)
            {
                massKg = mp.Mass;
                volumeMm3 = mp.Volume * 1e9;
                surfaceAreaMm2 = mp.SurfaceArea * 1e6;
            }
        }
        catch { }

        string partAppliedMaterial = "";
        string partAppliedLibrary = "";
        if (isPart && doc is IPartDoc partDocInitialRead)
        {
            try { partAppliedMaterial = partDocInitialRead.GetMaterialPropertyName2("", out partAppliedLibrary) ?? ""; }
            catch { }
        }

        if (requireAddIn && !interopLoaded)
            EnsureSustainabilityInterop();

        bool tryFullAddIn = interopLoaded && envProbe.SldGreenInstalled;

        if (act == "status")
        {
            object? existingSwg = envProbe.SldGreenInstalled ? GetSwgAppObject(swMajor) : null;
            if (tryFullAddIn)
            {
                var statusAddInResult = TryReadSustainabilityStatusReadOnly(
                    doc,
                    document,
                    act,
                    existingSwg,
                    isPart,
                    envProbe,
                    interopLoaded,
                    resolvedMat,
                    massKg,
                    surfaceAreaMm2,
                    partAppliedMaterial,
                    partAppliedLibrary);
                if (statusAddInResult != null)
                    return statusAddInResult;
            }

            string statusDiag = !interopLoaded
                ? "未加载 SolidWorks.Interop.sustainability.dll 接口库。"
                : !envProbe.EnvironmentReady
                    ? envProbe.Diagnostic
                    : existingSwg == null
                        ? "SOLIDWORKS Sustainability 插件尚未加载（status 严格只读，不自动加载插件、不写入注册表、不修改零件材料）。"
                        : "Sustainability 插件已加载，但当前文档尚未绑定活动环境评估接口（status 严格只读，未触发 UI 唤醒）。";

            return new
            {
                engine = "lca_native",
                document,
                title = doc.GetTitle() ?? "",
                documentType = isPart ? "part" : "assembly",
                action = act,
                interopLoaded,
                ready = false,
                nativeEngineReady = true,
                sustainabilityAppAvailable = false,
                environmentalImpactAvailable = false,
                swgAppAvailable = existingSwg != null,
                environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
                wakeTrace = new[] { "ReadOnlyStatus" },
                material = new
                {
                    partMaterial = partAppliedMaterial,
                    library = partAppliedLibrary,
                    hasEnvironmentalData = resolvedMat?.HasEnvironmentalData,
                    massKg
                },
                surfaceAreaMm2,
                diagnostic = statusDiag
            };
        }

        object? swgAppFallback = null;
        var wakeTrace = new List<string>();
        string? addInDiagReason = null;

        if (tryFullAddIn)
        {
            var addInResult = TryRunSustainabilityAddIn(
                doc,
                document,
                act,
                swDir,
                swMajor,
                swYear,
                currentLang,
                isPart,
                envProbe,
                interopLoaded,
                resolvedMat,
                materialClass,
                materialName,
                components,
                parsedOpts,
                massKg,
                surfaceAreaMm2,
                partAppliedMaterial,
                partAppliedLibrary,
                wakeTrace,
                out swgAppFallback,
                out addInDiagReason);

            if (addInResult != null)
                return addInResult;
        }
        else
        {
            if (app != null && envProbe.SldGreenInstalled)
                swgAppFallback = GetSwgAppObject(swMajor);
            addInDiagReason = !interopLoaded
                ? "未加载 SolidWorks.Interop.sustainability.dll 接口库。"
                : envProbe.Diagnostic;
        }

        string diagReason = addInDiagReason ?? envProbe.Diagnostic;

        if (requireAddIn)
            throw new InvalidOperationException(diagReason);

        return SustainabilityNativeLcaEngine.Analyze(
            document,
            doc,
            act,
            swDir,
            currentLang,
            isPart,
            envProbe,
            interopLoaded,
            swgAppFallback != null,
            resolvedMat,
            materialClass,
            materialName,
            materialLibrary,
            components,
            parsedOpts,
            massKg,
            volumeMm3,
            surfaceAreaMm2,
            partAppliedMaterial,
            partAppliedLibrary,
            diagReason,
            Absolute);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? TryReadSustainabilityStatusReadOnly(
        IModelDoc2 doc,
        string document,
        string act,
        object? swgApp,
        bool isPart,
        SustainabilityUtil.EnvironmentProbe envProbe,
        bool interopLoaded,
        SustainabilityUtil.ResolvedSldMaterial? resolvedMat,
        double? massKg,
        double? surfaceAreaMm2,
        string partAppliedMaterial,
        string partAppliedLibrary)
    {
        var (sustain, envImpact) = TryResolveLiveSustainability(doc, swgApp);
        if (sustain == null || envImpact == null)
            return null;

        return new
        {
            engine = "sustainability_addin",
            document,
            title = doc.GetTitle() ?? "",
            documentType = isPart ? "part" : "assembly",
            action = act,
            interopLoaded,
            ready = true,
            nativeEngineReady = true,
            sustainabilityAppAvailable = true,
            environmentalImpactAvailable = true,
            swgAppAvailable = swgApp != null,
            sustainabilityApp = Pack(sustain, document),
            environmentalImpactHandle = Pack(envImpact, document),
            environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
            wakeTrace = new[] { "ReadOnlyStatus" },
            material = new
            {
                partMaterial = partAppliedMaterial,
                library = partAppliedLibrary,
                hasEnvironmentalData = resolvedMat?.HasEnvironmentalData,
                massKg
            },
            surfaceAreaMm2,
            diagnostic = "SOLIDWORKS Sustainability 接口已就绪。"
        };
    }

    const string FallbackSustainability2026Clsid = "{D6A25270-A29D-492D-B603-A94540871473}";

    static string ResolveSustainabilityClsid(int swMajor) =>
        SwCompatibility.RegisteredClass($"sldgreen.swgApp.{swMajor}")?.ToUpperInvariant()
        ?? SwCompatibility.RegisteredClass("sldgreen.swgApp")?.ToUpperInvariant()
        ?? FallbackSustainability2026Clsid;

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? TryRunSustainabilityAddIn(
        IModelDoc2 doc,
        string document,
        string act,
        string swDir,
        int swMajor,
        int swYear,
        string currentLang,
        bool isPart,
        SustainabilityUtil.EnvironmentProbe envProbe,
        bool interopLoaded,
        SustainabilityUtil.ResolvedSldMaterial? resolvedMat,
        string? materialClass,
        string? materialName,
        string[]? components,
        SustainabilityUtil.ValidatedOptions opts,
        double? massKg,
        double? surfaceAreaMm2,
        string partAppliedMaterial,
        string partAppliedLibrary,
        List<string> wakeTrace,
        out object? swgAppOut,
        out string? diagReasonOut)
    {
        var (sustain, envImpact, swgApp) = TryAcquireSustainabilitySession(
            doc,
            document,
            swDir,
            swMajor,
            swYear,
            isPart,
            resolvedMat?.DatabasePath,
            resolvedMat?.LocalizedClass ?? resolvedMat?.MaterialClass,
            resolvedMat?.LocalizedName ?? resolvedMat?.MaterialName,
            resolvedMat?.MatId,
            wakeTrace);

        swgAppOut = swgApp;

        if (sustain == null || envImpact == null)
        {
            diagReasonOut = !envProbe.EnvironmentReady
                ? envProbe.Diagnostic
                : $"Sustainability 插件（swGreenU.dll）已加载（swgApp={(swgApp != null)}），但未能绑定活动文档的环境评估接口（sustain={(sustain != null)}, envImpact={(envImpact != null)}）。唤醒轨迹：{string.Join(" -> ", wakeTrace)}。请确认当前 SOLIDWORKS 会话具有完整 Sustainability 许可（非仅无 API 的 Xpress 受限态）且活动窗口未被模态对话框占用。";
            return null;
        }

        diagReasonOut = null;
        if (act == "status")
        {
            return new
            {
                engine = "sustainability_addin",
                document,
                title = doc.GetTitle() ?? "",
                documentType = isPart ? "part" : "assembly",
                action = act,
                interopLoaded,
                ready = true,
                nativeEngineReady = true,
                sustainabilityAppAvailable = true,
                environmentalImpactAvailable = true,
                swgAppAvailable = swgApp != null,
                sustainabilityApp = Pack(sustain, document),
                environmentalImpactHandle = Pack(envImpact, document),
                environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
                wakeTrace,
                material = new
                {
                    partMaterial = partAppliedMaterial,
                    library = partAppliedLibrary,
                    hasEnvironmentalData = resolvedMat?.HasEnvironmentalData,
                    massKg
                },
                surfaceAreaMm2,
                diagnostic = "SOLIDWORKS Sustainability 接口已就绪。"
            };
        }

        return SustainabilityAddInBridge.ExecuteFullAnalysis(
            Pack,
            doc,
            document,
            act,
            currentLang,
            isPart,
            envProbe,
            interopLoaded,
            sustain,
            envImpact,
            swgApp,
            resolvedMat,
            materialClass,
            materialName,
            components,
            opts,
            massKg,
            surfaceAreaMm2,
            partAppliedMaterial,
            partAppliedLibrary);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    (ISustainabilityApp? sustain, ISustainabilityEnvironmentalImpact? envImpact, object? swgApp) TryAcquireSustainabilitySession(
        IModelDoc2 doc,
        string documentId,
        string swDir,
        int swMajor,
        int swYear,
        bool isPart,
        string? matDbPath,
        string? matClass,
        string? matName,
        string? matId,
        List<string> trace)
    {
        SustainabilityUtil.EnsureNonInteractiveRegistryPrefs(swYear);
        int swPid = 0;
        try { swPid = App.GetProcessID(); } catch { }
        SustainabilityUtil.DismissSustainabilitySplash(swPid);

        if (!App.Visible)
        {
            App.Visible = true;
            trace.Add("App.Visible=true");
        }

        if (!Same(doc, App.ActiveDoc))
        {
            Activate(documentId);
            trace.Add("Activate(doc)");
        }

        object? swgApp = GetSwgAppObject(swMajor);
        var (sustain, envImpact) = TryResolveLiveSustainability(doc, swgApp);
        if (sustain != null && envImpact != null)
        {
            SustainabilityUtil.DismissSustainabilitySplash(swPid);
            trace.Add("DirectReady");
            return (sustain, envImpact, swgApp);
        }

        string greenDll = Path.Combine(swDir, "swGreenU.dll");
        if (!File.Exists(greenDll))
        {
            trace.Add($"MissingDll({greenDll})");
            return (sustain, null, swgApp);
        }

        if (swgApp == null)
        {
            int loadErr = LoadOptionalAddIn(ResolveSustainabilityClsid(swMajor), greenDll);
            trace.Add($"LoadAddIn(swGreenU)={loadErr}");
            SustainabilityUtil.PumpMessages(100);
            SustainabilityUtil.DismissSustainabilitySplash(swPid);
            swgApp = GetSwgAppObject(swMajor);
        }
        else
        {
            trace.Add("swgAppAlreadyLoaded");
        }

        (sustain, envImpact) = TryResolveLiveSustainability(doc, swgApp);
        if (sustain != null && envImpact != null)
        {
            SustainabilityUtil.DismissSustainabilitySplash(swPid);
            trace.Add("ReadyAfterLoadAddIn");
            return (sustain, envImpact, swgApp);
        }

        if (swgApp != null)
        {
            object? uiState = SustainabilityUtil.InvokeCom(swgApp, "ShowXpressUIUpdate");
            trace.Add($"ShowXpressUIUpdate={uiState ?? "null"}");

            if (SustainabilityUtil.TryInvokeCom(swgApp, "ShowXpressUI", out string? showErr))
                trace.Add("ShowXpressUI=ok");
            else
                trace.Add($"ShowXpressUI=err({showErr})");

            SustainabilityUtil.PumpMessages(150);
            int dismissed = SustainabilityUtil.DismissSustainabilitySplash(swPid);
            if (dismissed > 0) trace.Add($"DismissedSplash={dismissed}");
            SustainabilityUtil.PumpMessages(120);
            (sustain, envImpact) = TryResolveLiveSustainability(doc, swgApp);
            if (sustain != null && envImpact != null)
            {
                SustainabilityUtil.DismissSustainabilitySplash(swPid);
                trace.Add("ReadyAfterShowXpressUI");
                return (sustain, envImpact, swgApp);
            }

            string gbmPath = Path.Combine(swDir, "gabiswengine.gbm");
            if (File.Exists(gbmPath))
            {
                if (SustainabilityUtil.TryInvokeCom(swgApp, "InitializeGabiEngine", out string? gabiErr, gbmPath))
                    trace.Add("InitializeGabiEngine=ok");
                else
                    trace.Add($"InitializeGabiEngine=err({gabiErr})");
            }

            if (isPart && !string.IsNullOrWhiteSpace(matDbPath) && !string.IsNullOrWhiteSpace(matName))
            {
                string dbShort = Path.GetFileNameWithoutExtension(matDbPath);
                SustainabilityUtil.TryInvokeCom(swgApp, "OnApplyPartMaterial", out _, doc, dbShort, matClass ?? "", matName!, matId ?? "");
                trace.Add("OnApplyPartMaterial");
            }

            try
            {
                int actErr = 0;
                App.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr);
                doc.EditRebuild3();
            }
            catch { }

            SustainabilityUtil.TryInvokeCom(swgApp, "ShowXpressUI", out _);
            SustainabilityUtil.PumpMessages(150);
            SustainabilityUtil.DismissSustainabilitySplash(swPid);
            SustainabilityUtil.PumpMessages(150);

            (sustain, envImpact) = TryResolveLiveSustainability(doc, swgApp);
            if (sustain != null && envImpact != null)
            {
                SustainabilityUtil.DismissSustainabilitySplash(swPid);
                trace.Add("ReadyAfterGabiAndReactivate");
                return (sustain, envImpact, swgApp);
            }
        }

        trace.Add($"FinalCheck(sustain={sustain != null},envImpact={envImpact != null})");
        return (sustain, envImpact, swgApp);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    (ISustainabilityApp? sustain, ISustainabilityEnvironmentalImpact? envImpact) TryResolveLiveSustainability(IModelDoc2 doc, object? swgApp)
    {
        ISustainabilityApp? candidate = null;
        try
        {
            candidate = doc.Extension.GetSustainability() as ISustainabilityApp;
        }
        catch { }

        if (candidate != null)
        {
            var env = SustainabilityUtil.SafeGet(() => candidate.GetSustainabilityEnvironmentalImpact() as ISustainabilityEnvironmentalImpact);
            if (env != null) return (candidate, env);
        }

        if (swgApp != null)
        {
            var fromMgr = SustainabilityUtil.InvokeCom(swgApp, "GetSustainabilityManager") as ISustainabilityApp;
            if (fromMgr != null)
            {
                var env = SustainabilityUtil.SafeGet(() => fromMgr.GetSustainabilityEnvironmentalImpact() as ISustainabilityEnvironmentalImpact);
                if (env != null) return (fromMgr, env);
                candidate ??= fromMgr;
            }
        }

        return (candidate, null);
    }

    object? GetSwgAppObject(int swMajor)
    {
        string versionedProgId = $"sldgreen.swgApp.{swMajor}";
        string? versionedClsid = SwCompatibility.RegisteredClass(versionedProgId)?.ToUpperInvariant();
        string? unversionedClsid = SwCompatibility.RegisteredClass("sldgreen.swgApp")?.ToUpperInvariant();
        var ids = new[]
        {
            versionedProgId,
            versionedClsid,
            "sldgreen.swgApp",
            unversionedClsid
        }
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            try
            {
                var obj = App.GetAddInObject(id!);
                if (obj != null) return obj;
            }
            catch { }
        }
        return null;
    }
}

internal static class SustainabilityAddInBridge
{
    internal delegate int LegacyImpactGetter(out object values);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static object ExecuteFullAnalysis(
        Func<object?, string?, object?> pack,
        IModelDoc2 doc,
        string document,
        string act,
        string currentLang,
        bool isPart,
        SustainabilityUtil.EnvironmentProbe envProbe,
        bool interopLoaded,
        ISustainabilityApp sustain,
        ISustainabilityEnvironmentalImpact envImpact,
        object? swgApp,
        SustainabilityUtil.ResolvedSldMaterial? resolvedMat,
        string? materialClass,
        string? materialName,
        string[]? components,
        SustainabilityUtil.ValidatedOptions opts,
        double? massKg,
        double? surfaceAreaMm2,
        string partAppliedMaterial,
        string partAppliedLibrary)
    {
        var susMat = SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityMaterial() as ISustainabilityMaterial);
        var susMfg = isPart ? SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityManufacturing() as ISustainabilityManufacturing) : null;
        var susAsmProc = !isPart ? SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityAssemblyProcess() as ISustainabilityAssemblyProcess) : null;
        var susPartUse = isPart ? SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityPartUse() as ISustainabilityUse) : null;
        var susAsmUse = !isPart ? SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityAssemblyUse() as ISustainabilityAssemblyUse) : null;
        var susTrans = SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityTransportation() as ISustainabilityTransportation);
        var susEol = SustainabilityUtil.SafeGet(() => sustain.GetSustainabilityEndOfLife() as ISustainabilityEndOfLife);

        if (susMat != null)
        {
            if (resolvedMat != null || !string.IsNullOrWhiteSpace(materialClass) || !string.IsNullOrWhiteSpace(materialName))
            {
                ApplySustainabilityMaterial(susMat, swgApp, doc, isPart, resolvedMat, materialClass, materialName, isPart ? null : components);
            }

            if (opts.RecycledContentPercent.HasValue)
            {
                try { susMat.RecycledContent = opts.RecycledContentPercent.Value; } catch { }
            }
        }

        if (opts.ManufacturingRegionCode.HasValue)
        {
            if (susMfg != null) susMfg.ManufacturingRegion = opts.ManufacturingRegionCode.Value;
            if (susAsmProc != null) susAsmProc.Region = opts.ManufacturingRegionCode.Value;
        }

        if (!string.IsNullOrWhiteSpace(opts.ManufacturingProcessRaw) && susMfg != null)
        {
            ApplyManufacturingProcess(susMfg, opts.ManufacturingProcessRaw!, currentLang);
        }

        if (opts.PaintCode.HasValue && susMfg != null)
        {
            susMfg.Paint = opts.PaintCode.Value;
        }

        if (opts.UseRegionCode.HasValue)
        {
            if (susPartUse != null) susPartUse.Region = opts.UseRegionCode.Value;
            if (susAsmUse != null) susAsmUse.AssemblyRegion = opts.UseRegionCode.Value;
        }

        if (opts.HasTransportation && susTrans != null)
        {
            if (opts.TrainKm.HasValue) susTrans.Train = opts.TrainKm.Value;
            if (opts.TruckKm.HasValue) susTrans.Truck = opts.TruckKm.Value;
            if (opts.BoatKm.HasValue) susTrans.Boat = opts.BoatKm.Value;
            if (opts.PlaneKm.HasValue) susTrans.Plane = opts.PlaneKm.Value;
        }

        if (opts.HasEndOfLife && susEol != null)
        {
            if (opts.EolRecycledPercent.HasValue) susEol.Recycled = opts.EolRecycledPercent.Value;
            if (opts.EolIncineratedPercent.HasValue) susEol.Incinerated = opts.EolIncineratedPercent.Value;
            if (opts.EolLandfillPercent.HasValue) susEol.Landfill = opts.EolLandfillPercent.Value;
        }

        if (opts.DurationTypeCode.HasValue)
        {
            envImpact.DurationType = opts.DurationTypeCode.Value;
            if (susMfg != null) { try { susMfg.DurationType = opts.DurationTypeCode.Value; } catch { } }
            if (susAsmUse != null) { try { susAsmUse.DurationType = opts.DurationTypeCode.Value; } catch { } }
        }

        if (opts.DurationOfUse.HasValue)
        {
            envImpact.DurationOfUse = opts.DurationOfUse.Value;
        }

        if (isPart && doc is IPartDoc partDocRead)
        {
            try { partAppliedMaterial = partDocRead.GetMaterialPropertyName2("", out partAppliedLibrary) ?? ""; }
            catch { }
        }
        string susMaterialName = SustainabilityUtil.SafeGet(() => susMat?.MaterialName) ?? "";
        string susMaterialClass = SustainabilityUtil.SafeGet(() => susMat?.MaterialClass) ?? "";

        if (act == "analyze" && isPart && string.IsNullOrWhiteSpace(partAppliedMaterial) && string.IsNullOrWhiteSpace(susMaterialName))
        {
            throw new InvalidOperationException(
                "当前零件尚未指定材料，无法评估 Sustainability 环境影响；请在参数中传入 materialName（如 \"1060 Alloy\"、\"AISI 304\" 或 \"Plain Carbon Steel\"）或先为零件赋材料。");
        }

        var (carbon, energy, air, water) = ComputeAndReadImpacts(susMat, envImpact, waitForNonZero: act == "analyze" && (massKg ?? 0.0) > 0.0);

        string? savedReport = null;
        if (!string.IsNullOrWhiteSpace(opts.AbsoluteReportPath))
        {
            string absReport = opts.AbsoluteReportPath!;
            string repDir = Path.GetDirectoryName(absReport)!;
            Directory.CreateDirectory(repDir);
            string ext = Path.GetExtension(absReport).ToLowerInvariant();
            int fileType = ext switch
            {
                ".csv" or ".xls" or ".xlsx" => (int)swSustainabilitySaveAsFileType_e.swSustainabilitySpreadsheet,
                ".gabi" => (int)swSustainabilitySaveAsFileType_e.swSustainabilityGabiInputFile,
                _ => (int)swSustainabilitySaveAsFileType_e.swSustainabilityDocxReport
            };
            string baseName = Path.GetFileNameWithoutExtension(absReport);
            envImpact.SaveAsReport(fileType, baseName, repDir);
            savedReport = absReport;
        }

        int missingCount = SustainabilityUtil.SafeGetValue(() => susMat != null ? susMat.GetMissingMaterialComponentCount() : 0, 0);
        string[] missingComponents = SustainabilityUtil.SafeStringArray(() => susMat?.GetMissingMaterialComponentList());

        object? manufacturingSummary = null;
        if (isPart && susMfg != null)
        {
            int mReg = SustainabilityUtil.SafeGetValue(() => susMfg.ManufacturingRegion, 0);
            int pCode = SustainabilityUtil.SafeGetValue(() => susMfg.Paint, -1);
            int mDurType = SustainabilityUtil.SafeGetValue(() => susMfg.DurationType, 1);
            manufacturingSummary = new
            {
                handle = pack(susMfg, document),
                regionCode = mReg,
                region = SustainabilityUtil.RegionLabel(mReg),
                process = SustainabilityUtil.SafeGet(() => susMfg.ManufacturingProcess) ?? "",
                paintCode = pCode,
                paint = SustainabilityUtil.PaintLabel(pCode),
                builtToLast = SustainabilityUtil.SafeGetValue(() => susMfg.BuiltToLast, 0.0),
                durationType = mDurType,
                durationUnit = SustainabilityUtil.DurationLabel(mDurType),
                primaryElectricity = SustainabilityUtil.SafeGetValue(() => susMfg.PrimaryElectricity, 0.0),
                primaryNaturalGas = SustainabilityUtil.SafeGetValue(() => susMfg.PrimaryNaturalGas, 0.0),
                primaryScrapRate = SustainabilityUtil.SafeGetValue(() => susMfg.PrimaryScrapRate, 0.0),
                rawSurfaceArea = SustainabilityUtil.SafeGetValue(() => susMfg.SurfaceArea, 0.0),
                surfaceAreaMm2
            };
        }
        else if (!isPart && susAsmProc != null)
        {
            int aReg = SustainabilityUtil.SafeGetValue(() => susAsmProc.Region, 0);
            int aDur = SustainabilityUtil.SafeGetValue(() => susAsmProc.DurationType, 1);
            manufacturingSummary = new
            {
                handle = pack(susAsmProc, document),
                regionCode = aReg,
                region = SustainabilityUtil.RegionLabel(aReg),
                energyForAssemblyProcess = SustainabilityUtil.SafeGetValue(() => susAsmProc.EnergyForAssemblyProcess, false),
                fuelType = SustainabilityUtil.SafeGetValue(() => susAsmProc.FuelType, -1),
                builtToLast = SustainabilityUtil.SafeGetValue(() => susAsmProc.BuiltToLast, 0.0),
                durationType = aDur,
                durationUnit = SustainabilityUtil.DurationLabel(aDur)
            };
        }

        int useRegVal = isPart
            ? SustainabilityUtil.SafeGetValue(() => susPartUse != null ? susPartUse.Region : 0, 0)
            : SustainabilityUtil.SafeGetValue(() => susAsmUse != null ? susAsmUse.AssemblyRegion : 0, 0);

        int envDurType = SustainabilityUtil.SafeGetValue(() => envImpact.DurationType, 1);
        double envDurVal = SustainabilityUtil.SafeGetValue(() => envImpact.DurationOfUse, 1.0);

        var impactsCore = new
        {
            carbonFootprintKgCo2e = carbon.Payload,
            totalEnergyMj = energy.Payload,
            airAcidificationKgSo2e = air.Payload,
            waterEutrophicationKgPo4e = water.Payload
        };

        return new
        {
            engine = "sustainability_addin",
            document,
            title = doc.GetTitle() ?? "",
            documentType = isPart ? "part" : "assembly",
            action = act,
            interopLoaded,
            ready = true,
            sustainabilityApp = pack(sustain, document),
            environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
            material = new
            {
                handle = susMat != null ? pack(susMat, document) : null,
                materialClass = !string.IsNullOrWhiteSpace(susMaterialClass) ? susMaterialClass : (resolvedMat?.MaterialClass ?? ""),
                materialName = !string.IsNullOrWhiteSpace(susMaterialName) ? susMaterialName : (!string.IsNullOrWhiteSpace(partAppliedMaterial) ? partAppliedMaterial : (resolvedMat?.MaterialName ?? "")),
                partMaterial = partAppliedMaterial,
                library = !string.IsNullOrWhiteSpace(partAppliedLibrary) ? partAppliedLibrary : (resolvedMat?.DatabasePath ?? ""),
                hasEnvironmentalData = resolvedMat?.HasEnvironmentalData,
                recycledContentPercent = SustainabilityUtil.SafeGetValue(() => susMat != null ? susMat.RecycledContent : 0.0, 0.0),
                sustainabilityWeight = SustainabilityUtil.SafeGetValue(() => susMat != null ? susMat.Weight : 0.0, 0.0),
                massKg,
                missingMaterialComponentCount = missingCount,
                missingMaterialComponents = missingComponents
            },
            manufacturing = manufacturingSummary,
            use = new
            {
                handle = isPart ? (susPartUse != null ? pack(susPartUse, document) : null) : (susAsmUse != null ? pack(susAsmUse, document) : null),
                regionCode = useRegVal,
                region = SustainabilityUtil.RegionLabel(useRegVal),
                durationOfUse = envDurVal,
                durationUnit = SustainabilityUtil.DurationLabel(envDurType)
            },
            transportation = susTrans == null ? null : new
            {
                handle = pack(susTrans, document),
                trainKm = SustainabilityUtil.SafeGetValue(() => susTrans.Train, 0.0),
                truckKm = SustainabilityUtil.SafeGetValue(() => susTrans.Truck, 0.0),
                boatKm = SustainabilityUtil.SafeGetValue(() => susTrans.Boat, 0.0),
                planeKm = SustainabilityUtil.SafeGetValue(() => susTrans.Plane, 0.0)
            },
            endOfLife = susEol == null ? null : new
            {
                handle = pack(susEol, document),
                recycledPercent = SustainabilityUtil.SafeGetValue(() => susEol.Recycled, 0.0),
                incineratedPercent = SustainabilityUtil.SafeGetValue(() => susEol.Incinerated, 0.0),
                landfillPercent = SustainabilityUtil.SafeGetValue(() => susEol.Landfill, 0.0)
            },
            impacts = impactsCore,
            environmentalImpact = new
            {
                handle = pack(envImpact, document),
                durationOfUse = envDurVal,
                durationType = envDurType,
                durationUnit = SustainabilityUtil.DurationLabel(envDurType),
                carbonFootprintKgCo2e = carbon.Payload,
                totalEnergyMj = energy.Payload,
                airAcidificationKgSo2e = air.Payload,
                waterEutrophicationKgPo4e = water.Payload
            },
            carbonFootprintTotalKgCo2e = carbon.Total,
            totalEnergyTotalMj = energy.Total,
            airAcidificationTotalKgSo2e = air.Total,
            waterEutrophicationTotalKgPo4e = water.Total,
            savedReportPath = savedReport
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ApplySustainabilityMaterial(
        ISustainabilityMaterial susMat,
        object? swgApp,
        IModelDoc2 doc,
        bool isPart,
        SustainabilityUtil.ResolvedSldMaterial? resolved,
        string? explicitClass,
        string? explicitName,
        string[]? components)
    {
        var pairs = new List<(string? cls, string? name, string? db)>();
        if (!string.IsNullOrWhiteSpace(resolved?.LocalizedName))
            pairs.Add((explicitClass ?? resolved!.LocalizedClass, resolved.LocalizedName, resolved.LocalizedDatabasePath ?? resolved.DatabasePath));
        if (resolved != null)
            pairs.Add((explicitClass ?? resolved.MaterialClass, resolved.MaterialName, resolved.DatabasePath));
        if (!string.IsNullOrWhiteSpace(explicitClass) || !string.IsNullOrWhiteSpace(explicitName))
            pairs.Add((explicitClass ?? resolved?.MaterialClass, explicitName ?? resolved?.MaterialName, resolved?.DatabasePath));

        foreach (var (cls, name, db) in pairs)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(cls)) susMat.MaterialClass = cls!;
                if (!string.IsNullOrWhiteSpace(name)) susMat.MaterialName = name!;
                if (components is { Length: > 0 })
                {
                    object compArray = components;
                    susMat.SetPropertiesForComponent(ref compArray);
                }
                if (isPart && swgApp != null && !string.IsNullOrWhiteSpace(db) && !string.IsNullOrWhiteSpace(name))
                {
                    SustainabilityUtil.TryInvokeCom(swgApp, "OnApplyPartMaterial", out _, doc, Path.GetFileNameWithoutExtension(db), cls ?? "", name!, resolved?.MatId ?? "");
                }
                if (!string.IsNullOrWhiteSpace(SustainabilityUtil.SafeGet(() => susMat.MaterialName)))
                    break;
            }
            catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (SustainabilityUtil.ImpactMetricResult carbon, SustainabilityUtil.ImpactMetricResult energy, SustainabilityUtil.ImpactMetricResult air, SustainabilityUtil.ImpactMetricResult water) ComputeAndReadImpacts(
        ISustainabilityMaterial? susMat,
        ISustainabilityEnvironmentalImpact envImpact,
        bool waitForNonZero)
    {
        int maxAttempts = waitForNonZero ? 8 : 1;
        SustainabilityUtil.ImpactMetricResult carbon = default!, energy = default!, air = default!, water = default!;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try { susMat?.ViewResults(); } catch { }
            try { envImpact.UpdateResults(); } catch { }
            SustainabilityUtil.PumpMessages(attempt == 0 ? 120 : 200);

            carbon = ReadImpactMetric(
                () => envImpact.GetCurrentCarbonFootPrint2(),
                (out object vals) => envImpact.GetCurrentCarbonFootPrint(out vals),
                "kg CO2e");
            energy = ReadImpactMetric(
                () => envImpact.GetEnergyConsumption2(),
                (out object vals) => envImpact.GetEnergyConsumption(out vals),
                "MJ");
            air = ReadImpactMetric(
                () => envImpact.GetAirAcidification2(),
                (out object vals) => envImpact.GetAirAcidification(out vals),
                "kg SO2e");
            water = ReadImpactMetric(
                () => envImpact.GetWaterEutrophication2(),
                (out object vals) => envImpact.GetWaterEutrophication(out vals),
                "kg PO4e");

            if (!waitForNonZero || Math.Abs(carbon.Total) > 1e-12 || Math.Abs(energy.Total) > 1e-12)
                break;
        }

        return (carbon, energy, air, water);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ApplyManufacturingProcess(ISustainabilityManufacturing susMfg, string input, string currentLang)
    {
        string norm = SustainabilityUtil.NormalizeProcessKey(input);
        var matched = SustainabilityUtil.ProcessTable.FirstOrDefault(p =>
            string.Equals(p.Key, norm, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.En, input.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Zh, input.Trim(), StringComparison.OrdinalIgnoreCase));

        bool preferZh = currentLang.Contains("chinese", StringComparison.OrdinalIgnoreCase);
        string[] candidates = !string.IsNullOrEmpty(matched.En)
            ? (preferZh ? [matched.Zh, matched.En] : [matched.En, matched.Zh])
            : [input.Trim()];

        foreach (var cand in candidates.Distinct(StringComparer.Ordinal))
        {
            try
            {
                susMfg.ManufacturingProcess = cand;
                string after = SustainabilityUtil.SafeGet(() => susMfg.ManufacturingProcess) ?? "";
                if (string.Equals(after, cand, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static SustainabilityUtil.ImpactMetricResult ReadImpactMetric(Func<object?> v2Getter, LegacyImpactGetter legacyGetter, string unit)
    {
        double[]? arr = null;
        int statusCode = (int)swSustainabilityErrors_e.swSustainabilityNoError;

        try
        {
            arr = SustainabilityUtil.ToDoubleArray(v2Getter());
        }
        catch { }

        if (arr == null || arr.Length == 0)
        {
            try
            {
                statusCode = legacyGetter(out object legacyObj);
                arr = SustainabilityUtil.ToDoubleArray(legacyObj);
            }
            catch { statusCode = (int)swSustainabilityErrors_e.swSustainabilityUnkownError; }
        }

        arr ??= [];
        double material = 0, use = 0, transport = 0, manufacturing = 0, endOfLife = 0, total = 0;
        if (arr.Length == 5)
        {
            material = arr[0];
            use = arr[1];
            transport = arr[2];
            manufacturing = arr[3];
            endOfLife = arr[4];
            total = material + use + transport + manufacturing + endOfLife;
        }
        else if (arr.Length >= 6)
        {
            double sumLast5 = arr[1] + arr[2] + arr[3] + arr[4] + arr[5];
            double sumFirst5 = arr[0] + arr[1] + arr[2] + arr[3] + arr[4];
            if (Math.Abs(arr[0] - sumLast5) <= 1e-5 * Math.Max(1.0, Math.Abs(arr[0])))
            {
                total = arr[0];
                material = arr[1];
                use = arr[2];
                transport = arr[3];
                manufacturing = arr[4];
                endOfLife = arr[5];
            }
            else
            {
                material = arr[0];
                use = arr[1];
                transport = arr[2];
                manufacturing = arr[3];
                endOfLife = arr[4];
                total = Math.Abs(arr[5] - sumFirst5) <= 1e-5 * Math.Max(1.0, Math.Abs(arr[5])) ? arr[5] : sumFirst5;
            }
        }
        else if (arr.Length > 0)
        {
            total = arr.Sum();
            material = arr[0];
        }

        return new SustainabilityUtil.ImpactMetricResult(total, new
        {
            unit,
            statusCode,
            total,
            material,
            use,
            transportation = transport,
            manufacturing,
            endOfLife,
            raw = arr
        });
    }
}

internal static class SustainabilityUtil
{
    internal sealed record EnvironmentProbe(
        string SwInstallDir,
        int SwYear,
        bool SldGreenInstalled,
        string SldGreenDllPath,
        bool TaskPaneDllInstalled,
        string TaskPaneDllPath,
        bool MaterialDllInstalled,
        bool GabiEngineInstalled,
        string GabiEnginePath,
        bool GabiDatabaseInstalled,
        string GabiDatabasePath,
        bool ProcessDataInstalled,
        string ProcessDataPath,
        bool ExtrasSldmatInstalled,
        string ExtrasSldmatPath,
        bool SwgAppComRegistered,
        string? SwgAppClsid,
        bool GabiComRegistered,
        bool EnvironmentReady,
        string Diagnostic);

    internal sealed record ResolvedSldMaterial(
        string DatabasePath,
        string MaterialClass,
        string MaterialName,
        string? MatId,
        double? DensityKgM3,
        string EnglishClass,
        string EnglishName,
        string? LocalizedDatabasePath,
        string? LocalizedClass,
        string? LocalizedName,
        bool HasEnvironmentalData);

    internal sealed record ValidatedOptions(
        double? RecycledContentPercent,
        int? ManufacturingRegionCode,
        string? ManufacturingProcessRaw,
        string? ManufacturingProcessKey,
        int? PaintCode,
        int? UseRegionCode,
        double? DurationOfUse,
        int? DurationTypeCode,
        bool HasTransportation,
        double? TrainKm,
        double? TruckKm,
        double? BoatKm,
        double? PlaneKm,
        bool HasEndOfLife,
        double? EolRecycledPercent,
        double? EolIncineratedPercent,
        double? EolLandfillPercent,
        string? AbsoluteReportPath);

    internal sealed record ImpactMetricResult(double Total, object Payload);

    internal static readonly (string Key, string En, string Zh, string ProcessDatGroup)[] ProcessTable =
    [
        ("milled", "Milled", "碾磨", "milled_mfg_params"),
        ("turned", "Turned", "车削", "turned_mfg_params"),
        ("forged", "Forged", "锻造", "forged_mfg_params"),
        ("die_casted", "Die Casted", "压模", "die_cast_mfg_params"),
        ("sand_casted", "Sand Casted", "铸造砂型", "sand_cast_mfg_params"),
        ("machined_sand_casting", "Machined Sand Casting", "机加工砂型铸造", "mach_sand_cast_mfg_params"),
        ("sheetmetal", "Sheetmetal", "钣金", "sheet_mfg_params"),
        ("stamped_sheetmetal", "Stamped/Formed Sheetmetal", "模印/成型钣金", "stamped_sheet_mfg_params"),
        ("extrusion", "Extrusion", "拉伸", "extrusion_mfg_params"),
        ("injection_molded", "Injection Molded", "注射浇模", "injection_mold_mfg_params"),
        ("custom", "Custom", "自定义", "custom_mfg_params"),
        ("none", "None", "无", "")
    ];

    internal static (bool Exists, string Path) ResolveSustainabilityDataFile(
        string swDir,
        int swYear,
        string fileName,
        params string[] extraFallbacks)
    {
        string primary = Path.GetFullPath(Path.Combine(swDir, "data", "resources", "swgreen", fileName));
        if (File.Exists(primary)) return (true, primary);

        string commonAppData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(commonAppData))
        {
            string legacy = Path.GetFullPath(Path.Combine(commonAppData, "SOLIDWORKS", $"SOLIDWORKS {swYear}", "Sustainability", fileName));
            if (File.Exists(legacy)) return (true, legacy);
        }

        foreach (var extra in extraFallbacks)
        {
            if (string.IsNullOrWhiteSpace(extra)) continue;
            string full = Path.GetFullPath(extra);
            if (File.Exists(full)) return (true, full);
        }

        return (false, primary);
    }

    internal static EnvironmentProbe ProbeEnvironment(string swDir, int swYear)
    {
        string greenDll = Path.Combine(swDir, "swGreenU.dll");
        string greenTpDll = Path.Combine(swDir, "swGreenTPU.dll");
        string greenMatDll = Path.Combine(swDir, "swGreenMatU.dll");
        string gabiExe = Path.Combine(swDir, "gabiswengine.exe");
        string gabiGbm = Path.Combine(swDir, "gabiswengine.gbm");
        var (hasProcDat, procDat) = ResolveSustainabilityDataFile(swDir, swYear, "materials process.dat");
        var (hasExtras, extrasSldmat) = ResolveSustainabilityDataFile(
            swDir,
            swYear,
            "Sustainability Extras.sldmat",
            Path.Combine(swDir, "lang", "english", "sldmaterials", "sustainability extras.sldmat"));

        bool hasGreen = File.Exists(greenDll);
        bool hasTp = File.Exists(greenTpDll);
        bool hasMat = File.Exists(greenMatDll);
        bool hasGabiExe = File.Exists(gabiExe);
        bool hasGabiGbm = File.Exists(gabiGbm);

        int swMajor = swYear - 1992;
        bool swgCom = false;
        string? swgAppClsid = null;
        bool gabiCom = false;
        try
        {
            foreach (var progId in new[] { $"sldgreen.swgApp.{swMajor}", "sldgreen.swgApp" })
            {
                var clsid = SwCompatibility.RegisteredClass(progId)?.ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(clsid)) continue;
                using var k1 = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
                var rawServer = (k1?.GetValue("") as string)?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(rawServer)) continue;
                string expanded = System.Environment.ExpandEnvironmentVariables(rawServer);
                string resolved = Path.IsPathRooted(expanded)
                    ? Path.GetFullPath(expanded)
                    : Path.GetFullPath(Path.Combine(swDir, expanded));
                if (File.Exists(resolved))
                {
                    swgCom = true;
                    swgAppClsid = clsid;
                    break;
                }
            }
        }
        catch { }
        try
        {
            using var k2 = Registry.ClassesRoot.OpenSubKey(@"CLSID\{697582CF-21B2-4FBC-85BD-203EE2A6C939}\LocalServer32");
            gabiCom = k2 != null;
        }
        catch { }

        bool ready = hasGreen && hasTp && hasGabiExe && hasGabiGbm && swgCom && gabiCom;
        var missing = new List<string>();
        if (!hasGreen) missing.Add("swGreenU.dll");
        if (!hasTp) missing.Add("swGreenTPU.dll");
        if (!hasGabiExe) missing.Add("gabiswengine.exe");
        if (!hasGabiGbm) missing.Add("gabiswengine.gbm");
        if (!swgCom) missing.Add("CLSID_swgApp");
        if (!gabiCom) missing.Add("CLSID_GaBiSWCalculation2017");

        string diag = ready
            ? "SOLIDWORKS Sustainability（SldGreen / swGreenU.dll）与 GaBi LCA 计算引擎（gabiswengine.exe + gabiswengine.gbm）均已安装并注册就绪。"
            : $"SOLIDWORKS Sustainability 运行环境缺少组件：{string.Join(", ", missing)}。";

        return new EnvironmentProbe(
            swDir,
            swYear,
            hasGreen,
            greenDll,
            hasTp,
            greenTpDll,
            hasMat,
            hasGabiExe,
            gabiExe,
            hasGabiGbm,
            gabiGbm,
            hasProcDat,
            procDat,
            hasExtras,
            extrasSldmat,
            swgCom,
            swgAppClsid,
            gabiCom,
            ready,
            diag);
    }

    internal static object FormatProbePayload(EnvironmentProbe p, bool interopLoaded) => new
    {
        interopLoaded,
        swInstallDir = p.SwInstallDir,
        swYear = p.SwYear,
        environmentReady = p.EnvironmentReady,
        sldGreenInstalled = p.SldGreenInstalled,
        sldGreenDllPath = p.SldGreenDllPath,
        taskPaneDllInstalled = p.TaskPaneDllInstalled,
        taskPaneDllPath = p.TaskPaneDllPath,
        materialDllInstalled = p.MaterialDllInstalled,
        gabiEngineInstalled = p.GabiEngineInstalled,
        gabiEnginePath = p.GabiEnginePath,
        gabiDatabaseInstalled = p.GabiDatabaseInstalled,
        gabiDatabasePath = p.GabiDatabasePath,
        processDataInstalled = p.ProcessDataInstalled,
        processDataPath = p.ProcessDataPath,
        extrasSldmatInstalled = p.ExtrasSldmatInstalled,
        extrasSldmatPath = p.ExtrasSldmatPath,
        swgAppComRegistered = p.SwgAppComRegistered,
        swgAppClsid = p.SwgAppClsid,
        gabiComRegistered = p.GabiComRegistered
    };

    internal static ValidatedOptions ParseAndValidateOptions(
        double? recycledContentPercent,
        string? manufacturingRegion,
        string? manufacturingProcess,
        string? paint,
        string? useRegion,
        double? durationOfUse,
        string? durationUnit,
        JsonElement transportation,
        JsonElement endOfLife,
        string? reportPath,
        Func<string, string> toAbsolute)
    {
        if (recycledContentPercent.HasValue && (!double.IsFinite(recycledContentPercent.Value) || recycledContentPercent.Value is < 0 or > 100))
            throw new ArgumentException("recycledContentPercent 必须在 0..100 之间。");

        int? mfgReg = string.IsNullOrWhiteSpace(manufacturingRegion) ? null : ParseRegion(manufacturingRegion!);
        int? useReg = string.IsNullOrWhiteSpace(useRegion) ? null : ParseRegion(useRegion!);
        int? paintCode = string.IsNullOrWhiteSpace(paint) ? null : ParsePaint(paint!);
        int? durType = string.IsNullOrWhiteSpace(durationUnit) ? null : ParseDurationType(durationUnit!);
        string? procKey = string.IsNullOrWhiteSpace(manufacturingProcess) ? null : NormalizeProcessKey(manufacturingProcess!);

        if (durationOfUse.HasValue && (!double.IsFinite(durationOfUse.Value) || durationOfUse.Value <= 0))
            throw new ArgumentException("durationOfUse 必须大于 0。");

        bool hasTrans = false;
        double? tr = null, tk = null, bt = null, pl = null;
        if (transportation.ValueKind == JsonValueKind.Object)
        {
            hasTrans = true;
            tr = OptionalNonNegativeDouble(transportation, "trainKm");
            tk = OptionalNonNegativeDouble(transportation, "truckKm");
            bt = OptionalNonNegativeDouble(transportation, "boatKm");
            pl = OptionalNonNegativeDouble(transportation, "planeKm");
        }
        else if (transportation.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw new ArgumentException("transportation 必须是 JSON 对象（支持 trainKm/truckKm/boatKm/planeKm）。");
        }

        bool hasEol = false;
        double? rec = null, inc = null, ldf = null;
        if (endOfLife.ValueKind == JsonValueKind.Object)
        {
            hasEol = true;
            rec = OptionalPercent(endOfLife, "recycledPercent");
            inc = OptionalPercent(endOfLife, "incineratedPercent");
            ldf = OptionalPercent(endOfLife, "landfillPercent");
            double explicitSum = (rec ?? 0.0) + (inc ?? 0.0) + (ldf ?? 0.0);
            if (explicitSum > 100.001)
                throw new ArgumentException($"endOfLife 各处置比例之和 ({explicitSum:F2}%) 不能超过 100%。");
        }
        else if (endOfLife.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw new ArgumentException("endOfLife 必须是 JSON 对象（支持 recycledPercent/incineratedPercent/landfillPercent）。");
        }

        string? absReport = null;
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            absReport = toAbsolute(reportPath!);
            string? repDir = Path.GetDirectoryName(absReport);
            if (string.IsNullOrWhiteSpace(repDir))
                throw new ArgumentException("无效的 reportPath 目录。");
            string baseName = Path.GetFileNameWithoutExtension(absReport);
            if (string.IsNullOrWhiteSpace(baseName))
                throw new ArgumentException("reportPath 必须包含有效文件名。");
        }

        return new ValidatedOptions(
            recycledContentPercent,
            mfgReg,
            manufacturingProcess,
            procKey,
            paintCode,
            useReg,
            durationOfUse,
            durType,
            hasTrans,
            tr,
            tk,
            bt,
            pl,
            hasEol,
            rec,
            inc,
            ldf,
            absReport);
    }

    internal static void EnsureNonInteractiveRegistryPrefs(int swYear)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\SolidWorks\SOLIDWORKS {swYear}\Sustainability", writable: true);
            if (key != null)
            {
                if (key.GetValue("LCAMethod") == null)
                    key.SetValue("LCAMethod", 0, RegistryValueKind.DWord);
                key.SetValue("ShowSplash", 0, RegistryValueKind.DWord);
                key.SetValue("Survey Done", 1, RegistryValueKind.DWord);
                key.SetValue("Survey DoneSP", 1, RegistryValueKind.DWord);
            }
        }
        catch { }
    }

    internal static int DismissSustainabilitySplash(int swPid)
    {
        if (swPid <= 0) return 0;
        int closed = 0;
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != (uint)swPid) return true;

                var clsBuf = new StringBuilder(64);
                GetClassName(hwnd, clsBuf, clsBuf.Capacity);
                if (!string.Equals(clsBuf.ToString(), "#32770", StringComparison.Ordinal)) return true;

                var titleBuf = new StringBuilder(128);
                GetWindowText(hwnd, titleBuf, titleBuf.Capacity);
                if (string.Equals(titleBuf.ToString().Trim(), "SOLIDWORKS Sustainability", StringComparison.OrdinalIgnoreCase))
                {
                    PostMessage(hwnd, 0x0111, 1, 0);
                    PostMessage(hwnd, 0x0010, 0, 0);
                    closed++;
                }
                return true;
            }, 0);
        }
        catch { }
        return closed;
    }

    delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    internal static void PumpMessages(int totalMs)
    {
        int step = 25;
        int elapsed = 0;
        try { System.Windows.Forms.Application.DoEvents(); } catch { }
        while (elapsed < totalMs)
        {
            Thread.Sleep(step);
            elapsed += step;
            try { System.Windows.Forms.Application.DoEvents(); } catch { }
        }
    }

    internal static object? InvokeCom(object comObj, string memberName, params object?[] args)
    {
        try
        {
            return comObj.GetType().InvokeMember(memberName, BindingFlags.InvokeMethod, null, comObj, args);
        }
        catch { return null; }
    }

    internal static bool TryInvokeCom(object comObj, string memberName, out string? error, params object?[] args)
    {
        try
        {
            comObj.GetType().InvokeMember(memberName, BindingFlags.InvokeMethod, null, comObj, args);
            error = null;
            return true;
        }
        catch (TargetInvocationException tie)
        {
            error = tie.InnerException?.Message ?? tie.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static string ResolveSwInstallDir() => SwCompatibility.InstallDir;

    internal static void ApplyPartMaterialOnModel(IPartDoc partDoc, IModelDoc2 doc, ResolvedSldMaterial resolvedMat)
    {
        var attempts = new List<(string db, string name)>();
        if (!string.IsNullOrWhiteSpace(resolvedMat.LocalizedDatabasePath) && !string.IsNullOrWhiteSpace(resolvedMat.LocalizedName))
            attempts.Add((resolvedMat.LocalizedDatabasePath!, resolvedMat.LocalizedName!));
        attempts.Add((resolvedMat.DatabasePath, resolvedMat.MaterialName));

        foreach (var (db, name) in attempts)
        {
            try
            {
                partDoc.SetMaterialPropertyName2("", db, name);
                doc.EditRebuild3();
                string applied = partDoc.GetMaterialPropertyName2("", out _) ?? "";
                if (!string.IsNullOrWhiteSpace(applied))
                    return;
            }
            catch { }
        }
    }

    internal static ResolvedSldMaterial ResolveMaterial(
        string swDir,
        string currentLang,
        string? explicitLibrary,
        string requestedName,
        string? requestedClass)
    {
        if (!string.IsNullOrWhiteSpace(explicitLibrary))
        {
            if (!File.Exists(explicitLibrary))
                throw new ArgumentException($"指定的材料库文件不存在：{explicitLibrary}");
            var hit = SearchSldmat(explicitLibrary, requestedName, requestedClass);
            if (hit != null)
            {
                var enHit = TryMapToEnglishByMatId(swDir, explicitLibrary, hit.Value.MatId);
                return new ResolvedSldMaterial(
                    explicitLibrary,
                    hit.Value.ClassName,
                    hit.Value.MatName,
                    hit.Value.MatId,
                    hit.Value.DensityKgM3,
                    enHit?.ClassName ?? hit.Value.ClassName,
                    enHit?.MatName ?? hit.Value.MatName,
                    null,
                    null,
                    null,
                    hit.Value.HasEnvData);
            }
            return new ResolvedSldMaterial(explicitLibrary, requestedClass ?? "", requestedName, null, null, requestedClass ?? "", requestedName, null, null, null, false);
        }

        var langs = new[] { currentLang, "english", "chinese-simplified" }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var candidates = new List<(string lang, string path)>();
        foreach (var l in langs)
        {
            string dir = Path.Combine(swDir, "lang", l, "sldmaterials");
            if (!Directory.Exists(dir)) continue;
            string primary = Path.Combine(dir, "solidworks materials.sldmat");
            if (File.Exists(primary)) candidates.Add((l, primary));
            string extras = Path.Combine(dir, "sustainability extras.sldmat");
            if (File.Exists(extras)) candidates.Add((l, extras));
            foreach (var f in Directory.GetFiles(dir, "*.sldmat"))
            {
                if (!string.Equals(f, primary, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(f, extras, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((l, f));
                }
            }
        }

        int swYear = typeof(ISldWorks).Assembly.GetName().Version!.Major + 1992;
        var (extrasExists, extrasPath) = ResolveSustainabilityDataFile(swDir, swYear, "Sustainability Extras.sldmat");
        if (extrasExists && !candidates.Any(c => string.Equals(c.path, extrasPath, StringComparison.OrdinalIgnoreCase)))
            candidates.Add(("english", extrasPath));

        foreach (var (lang, file) in candidates)
        {
            var found = SearchSldmat(file, requestedName, requestedClass);
            if (found == null) continue;

            string? locDb = null;
            string? locClass = null;
            string? locName = null;
            if (!string.IsNullOrWhiteSpace(currentLang)
                && !string.Equals(lang, currentLang, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(found.Value.MatId))
            {
                string fileName = Path.GetFileName(file);
                string localCandidate = Path.Combine(swDir, "lang", currentLang, "sldmaterials", fileName);
                if (File.Exists(localCandidate))
                {
                    var byId = FindByMatId(localCandidate, found.Value.MatId!);
                    if (byId != null)
                    {
                        locDb = localCandidate;
                        locClass = byId.Value.ClassName;
                        locName = byId.Value.MatName;
                    }
                }
            }

            string enCls = found.Value.ClassName;
            string enName = found.Value.MatName;
            if (!string.Equals(lang, "english", StringComparison.OrdinalIgnoreCase))
            {
                var enById = TryMapToEnglishByMatId(swDir, file, found.Value.MatId);
                if (enById != null)
                {
                    enCls = enById.Value.ClassName;
                    enName = enById.Value.MatName;
                }
            }

            return new ResolvedSldMaterial(
                file,
                found.Value.ClassName,
                found.Value.MatName,
                found.Value.MatId,
                found.Value.DensityKgM3,
                enCls,
                enName,
                locDb,
                locClass,
                locName,
                found.Value.HasEnvData);
        }

        throw new ArgumentException(
            $"未在 SOLIDWORKS 材料库中找到材料 \"{requestedName}\"；请传入标准材料名（如 \"1060 Alloy\"、\"AISI 304\"、\"Plain Carbon Steel\"、\"ABS\"）或通过 materialLibrary 指定 .sldmat 路径。");
    }

    internal static ResolvedSldMaterial? TryResolveExistingModelMaterial(string swDir, string currentLang, string matName, string? matDbPath)
    {
        if (string.IsNullOrWhiteSpace(matName)) return null;
        try
        {
            string? validExplicit = !string.IsNullOrWhiteSpace(matDbPath) && File.Exists(matDbPath) ? matDbPath : null;
            if (validExplicit != null)
            {
                var hit = SearchSldmat(validExplicit, matName, null);
                if (hit != null)
                {
                    var enById = TryMapToEnglishByMatId(swDir, validExplicit, hit.Value.MatId);
                    return new ResolvedSldMaterial(
                        validExplicit,
                        hit.Value.ClassName,
                        hit.Value.MatName,
                        hit.Value.MatId,
                        hit.Value.DensityKgM3,
                        enById?.ClassName ?? hit.Value.ClassName,
                        enById?.MatName ?? hit.Value.MatName,
                        null, null, null,
                        hit.Value.HasEnvData);
                }
            }
            return ResolveMaterial(swDir, currentLang, null, matName, null);
        }
        catch { return null; }
    }

    static (string ClassName, string MatName)? TryMapToEnglishByMatId(string swDir, string sourceFile, string? matId)
    {
        if (string.IsNullOrWhiteSpace(matId)) return null;
        string fileName = Path.GetFileName(sourceFile);
        string[] enCandidates =
        [
            Path.Combine(swDir, "lang", "english", "sldmaterials", fileName),
            Path.Combine(swDir, "lang", "english", "sldmaterials", "solidworks materials.sldmat"),
            Path.Combine(swDir, "lang", "english", "sldmaterials", "sustainability extras.sldmat")
        ];
        foreach (var cand in enCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(cand)) continue;
            var hit = FindByMatId(cand, matId!);
            if (hit != null) return hit;
        }
        return null;
    }

    static (string ClassName, string MatName, string? MatId, bool HasEnvData, double? DensityKgM3)? SearchSldmat(
        string path,
        string requestedName,
        string? requestedClass)
    {
        try
        {
            var xdoc = SafeXml.LoadFile(path);
            var entries = new List<(string ClassName, string MatName, string? MatId, bool HasEnvData, double? DensityKgM3)>();
            foreach (var cls in xdoc.Descendants("classification"))
            {
                string clsName = cls.Attribute("name")?.Value ?? "";
                if (!string.IsNullOrWhiteSpace(requestedClass)
                    && !string.Equals(clsName, requestedClass, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var mat in cls.Elements("material"))
                {
                    string mName = mat.Attribute("name")?.Value ?? "";
                    if (string.IsNullOrWhiteSpace(mName)) continue;
                    string? matId = mat.Attribute("matid")?.Value;
                    bool env = mat.Attribute("envdata")?.Value == "1";
                    double? dens = ParseSldmatDensity(mat);
                    entries.Add((clsName, mName, matId, env, dens));
                }
            }

            var exact = entries.FirstOrDefault(e => string.Equals(e.MatName, requestedName, StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(exact.MatName)) return exact;

            var ignoreCase = entries.FirstOrDefault(e => string.Equals(e.MatName, requestedName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(ignoreCase.MatName)) return ignoreCase;

            return null;
        }
        catch { return null; }
    }

    static double? ParseSldmatDensity(XElement matElem)
    {
        var raw = matElem.Element("physicalproperties")?.Element("DENS")?.Attribute("value")?.Value;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0)
            return d;
        return null;
    }

    static (string ClassName, string MatName)? FindByMatId(string path, string matId)
    {
        try
        {
            var xdoc = SafeXml.LoadFile(path);
            foreach (var cls in xdoc.Descendants("classification"))
            {
                string clsName = cls.Attribute("name")?.Value ?? "";
                foreach (var mat in cls.Elements("material"))
                {
                    if (string.Equals(mat.Attribute("matid")?.Value, matId, StringComparison.Ordinal))
                    {
                        string mName = mat.Attribute("name")?.Value ?? "";
                        if (!string.IsNullOrWhiteSpace(mName)) return (clsName, mName);
                    }
                }
            }
            return null;
        }
        catch { return null; }
    }

    internal static string NormalizeProcessKey(string input)
    {
        string trimmed = input.Trim();
        string norm = trimmed.ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (norm.StartsWith("swsustainability", StringComparison.Ordinal))
            norm = norm["swsustainability".Length..];

        return norm switch
        {
            "sheet_metal" or "sheetmetal" or "钣金" => "sheetmetal",
            "stamped_formed_sheetmetal" or "stamped_sheetmetal" or "stamping" or "stamped" or "模印/成型钣金" => "stamped_sheetmetal",
            "milled" or "milling" or "machining" or "cnc" or "cnc_machining" or "碾磨" or "铣削" or "机加工" => "milled",
            "turned" or "turning" or "lathe" or "车削" => "turned",
            "forged" or "forging" or "锻造" => "forged",
            "die_casted" or "die_cast" or "diecasting" or "压铸" or "压模" => "die_casted",
            "sand_casted" or "sand_cast" or "casting" or "铸造" or "铸造砂型" => "sand_casted",
            "machined_sand_casting" or "mach_sand_cast" or "机加工砂型铸造" => "machined_sand_casting",
            "extrusion" or "extruded" or "挤压" or "拉伸" => "extrusion",
            "injection_molded" or "injection_mold" or "injection" or "plastic" or "注塑" or "注射浇模" => "injection_molded",
            "none" or "无" => "none",
            "custom" or "自定义" => "custom",
            _ => MatchTableKeyOrCustom(trimmed, norm)
        };
    }

    static string MatchTableKeyOrCustom(string trimmed, string norm)
    {
        var hit = ProcessTable.FirstOrDefault(p =>
            string.Equals(p.Key, norm, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.En, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Zh, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Key.Replace("_", ""), norm.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
        return !string.IsNullOrEmpty(hit.Key) ? hit.Key : trimmed.ToLowerInvariant();
    }

    internal static int ParseRegion(string value)
    {
        string v = value.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return v switch
        {
            "1" or "north_america" or "northamerica" or "na" or "swsustainabilitynorthamerica" or "北美" => 1,
            "2" or "europe" or "eu" or "swsustainabilityeurope" or "欧洲" => 2,
            "3" or "asia" or "swsustainabilityasia" or "亚洲" => 3,
            "4" or "japan" or "jp" or "swsustainabilityjapan" or "日本" => 4,
            "5" or "south_america" or "southamerica" or "sa" or "swsustainabilitysouthamerica" or "南美" => 5,
            "6" or "australia" or "au" or "swsustainabilityaustralia" or "澳大利亚" => 6,
            "7" or "india" or "in" or "swsustainabilityindia" or "印度" => 7,
            _ => throw new ArgumentException($"不支持的区域 \"{value}\"；支持 north_america/europe/asia/japan/south_america/australia/india。")
        };
    }

    internal static string RegionLabel(int code) => code switch
    {
        1 => "north_america",
        2 => "europe",
        3 => "asia",
        4 => "japan",
        5 => "south_america",
        6 => "australia",
        7 => "india",
        _ => "unknown"
    };

    internal static int ParsePaint(string value)
    {
        string v = value.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return v switch
        {
            "none" or "no_paint" or "-1" or "swsustainabilitynopaint" => -1,
            "water_based" or "waterbased" or "water" or "0" or "swsustainabilitywaterbasedpaint" => 0,
            "solvent_based" or "solventbased" or "solvent" or "1" or "swsustainabilitysolventbasedpaint" => 1,
            _ => throw new ArgumentException($"不支持的涂装类型 \"{value}\"；支持 none/water_based/solvent_based。")
        };
    }

    internal static string PaintLabel(int code) => code switch
    {
        0 => "water_based",
        1 => "solvent_based",
        _ => "none"
    };

    internal static int ParseDurationType(string value)
    {
        string v = value.Trim().ToLowerInvariant();
        return v switch
        {
            "year" or "years" or "1" or "swsustainabilityyear" => 1,
            "month" or "months" or "2" or "swsustainabilitymonth" => 2,
            "day" or "days" or "3" or "swsustainabilityday" => 3,
            "hour" or "hours" or "4" or "swsustainabilityhour" => 4,
            _ => throw new ArgumentException($"不支持的时间单位 \"{value}\"；支持 year/month/day/hour。")
        };
    }

    internal static string DurationLabel(int code) => code switch
    {
        1 => "year",
        2 => "month",
        3 => "day",
        4 => "hour",
        _ => "unknown"
    };

    internal static double[]? ToDoubleArray(object? raw)
    {
        if (raw is double[] da) return da;
        if (raw is Array a)
        {
            var res = new double[a.Length];
            for (int i = 0; i < a.Length; i++)
                res[i] = Convert.ToDouble(a.GetValue(i), CultureInfo.InvariantCulture);
            return res;
        }
        return null;
    }

    internal static double? OptionalNonNegativeDouble(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var p) || p.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        double val = p.GetDouble();
        if (!double.IsFinite(val) || val < 0)
            throw new ArgumentException($"{propName} 必须为非负有限数值。");
        return val;
    }

    internal static double? OptionalPercent(JsonElement obj, string propName)
    {
        var v = OptionalNonNegativeDouble(obj, propName);
        if (v.HasValue && v.Value > 100)
            throw new ArgumentException($"{propName} 必须在 0..100 之间。");
        return v;
    }

    internal static T? SafeGet<T>(Func<T?> getter) where T : class
    {
        try { return getter(); } catch { return null; }
    }

    internal static T SafeGetValue<T>(Func<T> getter, T fallback) where T : struct
    {
        try { return getter(); } catch { return fallback; }
    }

    internal static string[] SafeStringArray(Func<object?> getter)
    {
        try
        {
            var raw = getter();
            if (raw is string[] sa) return sa;
            if (raw is Array a) return a.Cast<object?>().Select(x => x?.ToString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToArray();
        }
        catch { }
        return [];
    }
}

internal static class SustainabilityNativeLcaEngine
{
    internal sealed record ProcessMetrics(
        double AirNm3PerKg,
        double ElectricityKwhPerKg,
        double LubricantsGPerKg,
        double NatGasBtuPerKg,
        double ScrapPercent);

    internal sealed record MaterialProcessInventory(
        string MaterialAlias,
        string CategoryAlias,
        double DefaultRecycledContentPercent,
        Dictionary<string, ProcessMetrics> Processes);

    internal sealed record EmbodiedFactors(
        string FamilyName,
        bool IsMetal,
        double PrimaryCo2KgPerKg,
        double PrimaryEnergyMjPerKg,
        double PrimarySo2KgPerKg,
        double PrimaryPo4KgPerKg,
        double RecycledCo2KgPerKg,
        double RecycledEnergyMjPerKg,
        double RecycledSo2KgPerKg,
        double RecycledPo4KgPerKg,
        double DefaultDensityKgM3);

    internal sealed record GridFactors(
        int Code,
        string Label,
        double Co2KgPerKwh,
        double PrimaryEnergyMjPerKwh,
        double So2KgPerKwh,
        double Po4KgPerKwh);

    internal sealed record LcaVector(
        double CarbonKgCo2e,
        double EnergyMj,
        double AirKgSo2e,
        double WaterKgPo4e)
    {
        public static readonly LcaVector Zero = new(0, 0, 0, 0);
        public static LcaVector operator +(LcaVector a, LcaVector b) => new(
            a.CarbonKgCo2e + b.CarbonKgCo2e,
            a.EnergyMj + b.EnergyMj,
            a.AirKgSo2e + b.AirKgSo2e,
            a.WaterKgPo4e + b.WaterKgPo4e);
        public static LcaVector operator *(LcaVector a, double k) => new(
            a.CarbonKgCo2e * k,
            a.EnergyMj * k,
            a.AirKgSo2e * k,
            a.WaterKgPo4e * k);
    }

    internal sealed record StageImpacts(
        LcaVector Material,
        LcaVector Manufacturing,
        LcaVector Transportation,
        LcaVector Use,
        LcaVector EndOfLife)
    {
        public LcaVector Total => Material + Manufacturing + Transportation + Use + EndOfLife;
    }

    internal sealed record ComponentLcaSpec(
        string Name,
        string? PartNumber,
        string MaterialName,
        string MaterialClass,
        double MassKg,
        double VolumeMm3,
        double SurfaceAreaMm2,
        double RecycledPercent,
        bool HasAssignedMaterial,
        string ProcessKey);

    static readonly object InventoryLock = new();
    static string? CachedProcessDatPath;
    static Dictionary<string, MaterialProcessInventory>? CachedInventory;

    static readonly Dictionary<int, GridFactors> RegionalGrids = new()
    {
        [1] = new(1, "north_america", 0.42, 10.2, 0.0016, 0.00014),
        [2] = new(2, "europe", 0.29, 9.4, 0.0010, 0.00010),
        [3] = new(3, "asia", 0.64, 10.8, 0.0032, 0.00024),
        [4] = new(4, "japan", 0.48, 9.8, 0.0013, 0.00011),
        [5] = new(5, "south_america", 0.21, 6.8, 0.0008, 0.00008),
        [6] = new(6, "australia", 0.68, 11.0, 0.0029, 0.00021),
        [7] = new(7, "india", 0.74, 11.2, 0.0039, 0.00028)
    };

    static readonly Dictionary<string, EmbodiedFactors> MaterialFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["aluminum"] = new("Aluminum Alloys", true, 11.2, 155.0, 0.052, 0.0028, 1.45, 22.0, 0.0068, 0.00045, 2700.0),
        ["steel_carbon"] = new("Carbon & Alloy Steel", true, 2.35, 28.5, 0.0095, 0.00072, 0.78, 11.2, 0.0032, 0.00028, 7850.0),
        ["steel_stainless"] = new("Stainless Steel", true, 5.65, 72.0, 0.028, 0.0019, 2.10, 28.0, 0.0105, 0.00075, 8000.0),
        ["iron"] = new("Cast Iron", true, 1.95, 22.0, 0.0082, 0.00060, 0.72, 9.8, 0.0029, 0.00024, 7200.0),
        ["copper"] = new("Copper & Brass Alloys", true, 4.20, 58.0, 0.068, 0.0042, 1.35, 20.0, 0.015, 0.0011, 8900.0),
        ["titanium"] = new("Titanium Alloys", true, 38.0, 520.0, 0.185, 0.0095, 14.5, 210.0, 0.065, 0.0036, 4430.0),
        ["magnesium"] = new("Magnesium Alloys", true, 22.0, 280.0, 0.095, 0.0048, 3.8, 52.0, 0.016, 0.0009, 1780.0),
        ["zinc"] = new("Zinc Alloys", true, 3.40, 46.0, 0.018, 0.0012, 1.15, 16.5, 0.0055, 0.00042, 7100.0),
        ["abs"] = new("ABS Plastic", false, 3.85, 94.0, 0.014, 0.0011, 1.85, 44.0, 0.0068, 0.00052, 1040.0),
        ["polyolefin"] = new("PE / PP Polyolefin", false, 2.05, 76.0, 0.0075, 0.00055, 0.92, 32.0, 0.0034, 0.00025, 920.0),
        ["nylon"] = new("Polyamide (Nylon)", false, 7.80, 128.0, 0.029, 0.0032, 3.40, 56.0, 0.013, 0.0014, 1140.0),
        ["eng_plastic"] = new("Engineering Thermoplastics (PC/POM/PET)", false, 5.20, 98.0, 0.018, 0.0016, 2.25, 43.0, 0.0080, 0.00072, 1200.0),
        ["elastomer"] = new("Elastomer / Rubber", false, 3.10, 82.0, 0.013, 0.0009, 1.40, 35.0, 0.0058, 0.00042, 1150.0),
        ["glass"] = new("Glass & Silicates", false, 1.15, 16.5, 0.0052, 0.00038, 0.65, 9.8, 0.0029, 0.00021, 2500.0),
        ["wood"] = new("Woods & Timber", false, 0.45, 9.2, 0.0018, 0.00022, 0.25, 5.0, 0.0010, 0.00012, 650.0)
    };

    internal static object Analyze(
        string documentId,
        IModelDoc2 doc,
        string act,
        string swDir,
        string currentLang,
        bool isPart,
        SustainabilityUtil.EnvironmentProbe envProbe,
        bool interopLoaded,
        bool swgAppAvailable,
        SustainabilityUtil.ResolvedSldMaterial? requestedMat,
        string? materialClass,
        string? materialName,
        string? materialLibrary,
        string[]? requestedComponents,
        SustainabilityUtil.ValidatedOptions opts,
        double? totalMassKg,
        double? totalVolumeMm3,
        double? totalSurfaceAreaMm2,
        string partAppliedMaterial,
        string partAppliedLibrary,
        string diagReason,
        Func<string, string> toAbsolute)
    {
        var procInventory = LoadProcessInventory(envProbe.ProcessDataPath);

        int mfgRegionCode = opts.ManufacturingRegionCode ?? 3; // Default Asia if unspecified
        int useRegionCode = opts.UseRegionCode ?? mfgRegionCode;
        var mfgGrid = RegionalGrids.GetValueOrDefault(mfgRegionCode, RegionalGrids[3]);
        var useGrid = RegionalGrids.GetValueOrDefault(useRegionCode, RegionalGrids[3]);

        int paintCode = opts.PaintCode ?? -1;
        int durType = opts.DurationTypeCode ?? 1;
        double durVal = opts.DurationOfUse ?? 1.0;
        double durYears = ToYears(durVal, durType);

        var components = new List<ComponentLcaSpec>();
        var missingMaterialComponents = new List<string>();
        SustainabilityUtil.ResolvedSldMaterial? primaryMat = requestedMat;

        if (isPart)
        {
            string effName = !string.IsNullOrWhiteSpace(partAppliedMaterial)
                ? partAppliedMaterial
                : (requestedMat?.MaterialName ?? materialName ?? "");

            if (string.IsNullOrWhiteSpace(effName))
            {
                throw new InvalidOperationException(
                    "当前零件尚未指定材料，无法评估 Sustainability 环境影响；请在参数中传入 materialName（如 \"1060 Alloy\"、\"AISI 304\" 或 \"Plain Carbon Steel\"）或先为零件赋材料。");
            }

            primaryMat ??= SustainabilityUtil.TryResolveExistingModelMaterial(swDir, currentLang, effName, partAppliedLibrary);
            string engName = primaryMat?.EnglishName ?? effName;
            string engClass = primaryMat?.EnglishClass ?? (requestedMat?.MaterialClass ?? materialClass ?? "");
            var family = ResolveEmbodiedFactors(engName, engClass);
            var matInv = FindMaterialInventory(procInventory, engName, primaryMat?.MaterialName ?? effName);
            double recPct = opts.RecycledContentPercent ?? matInv?.DefaultRecycledContentPercent ?? (family.IsMetal ? 10.0 : 0.0);

            double volMm3 = totalVolumeMm3 ?? 0.0;
            double mass = totalMassKg ?? 0.0;
            if (mass <= 0 && volMm3 > 0)
            {
                double dens = primaryMat?.DensityKgM3 ?? family.DefaultDensityKgM3;
                mass = volMm3 * 1e-9 * dens;
            }
            double areaMm2 = totalSurfaceAreaMm2 ?? 0.0;
            string procKey = ResolveEffectiveProcessKey(opts.ManufacturingProcessKey, family, matInv);

            components.Add(new ComponentLcaSpec(
                doc.GetTitle() ?? "Part",
                null,
                engName,
                engClass,
                Math.Max(mass, 0.0),
                Math.Max(volMm3, 0.0),
                Math.Max(areaMm2, 0.0),
                recPct,
                true,
                procKey));
        }
        else if (doc is IAssemblyDoc assy)
        {
            CollectAssemblyComponents(
                assy,
                swDir,
                currentLang,
                requestedMat,
                requestedComponents,
                opts,
                procInventory,
                components,
                missingMaterialComponents);

            if (components.Count == 0 && (totalMassKg ?? 0.0) > 0)
            {
                string fallbackName = requestedMat?.EnglishName ?? materialName ?? "Plain Carbon Steel";
                string fallbackCls = requestedMat?.EnglishClass ?? materialClass ?? "Steel";
                var fam = ResolveEmbodiedFactors(fallbackName, fallbackCls);
                var inv = FindMaterialInventory(procInventory, fallbackName, fallbackName);
                double recPct = opts.RecycledContentPercent ?? inv?.DefaultRecycledContentPercent ?? 18.0;
                components.Add(new ComponentLcaSpec(
                    doc.GetTitle() ?? "Assembly",
                    null,
                    fallbackName,
                    fallbackCls,
                    totalMassKg ?? 0.0,
                    totalVolumeMm3 ?? 0.0,
                    totalSurfaceAreaMm2 ?? 0.0,
                    recPct,
                    !string.IsNullOrWhiteSpace(materialName),
                    ResolveEffectiveProcessKey(opts.ManufacturingProcessKey, fam, inv)));
            }
        }

        double effTotalMassKg = components.Sum(c => c.MassKg);
        if (effTotalMassKg <= 0 && (totalMassKg ?? 0.0) > 0) effTotalMassKg = totalMassKg!.Value;
        double effTotalVolumeMm3 = components.Sum(c => c.VolumeMm3);
        if (effTotalVolumeMm3 <= 0 && (totalVolumeMm3 ?? 0.0) > 0) effTotalVolumeMm3 = totalVolumeMm3!.Value;
        double effTotalAreaMm2 = components.Sum(c => c.SurfaceAreaMm2);
        if (effTotalAreaMm2 <= 0 && (totalSurfaceAreaMm2 ?? 0.0) > 0) effTotalAreaMm2 = totalSurfaceAreaMm2!.Value;

        var primarySpec = components.FirstOrDefault();
        var primaryFamily = ResolveEmbodiedFactors(primarySpec?.MaterialName ?? "Plain Carbon Steel", primarySpec?.MaterialClass ?? "Steel");

        // Resolve Transport & End-of-Life parameters
        bool transDefaulted = !opts.HasTransportation;
        double trainKm = opts.TrainKm ?? 0.0;
        double truckKm = opts.HasTransportation ? (opts.TruckKm ?? 0.0) : (mfgRegionCode == useRegionCode ? 1500.0 : 800.0);
        double boatKm = opts.HasTransportation ? (opts.BoatKm ?? 0.0) : (mfgRegionCode == useRegionCode ? 0.0 : 8000.0);
        double planeKm = opts.PlaneKm ?? 0.0;

        var (eolRecPct, eolIncPct, eolLandPct) = ResolveEolSplit(opts, primaryFamily);

        var stageImpacts = LcaVector.Zero;
        var totalMatVec = LcaVector.Zero;
        var totalMfgVec = LcaVector.Zero;
        var totalTransVec = LcaVector.Zero;
        var totalUseVec = LcaVector.Zero;
        var totalEolVec = LcaVector.Zero;

        double totalPrimaryElecKwh = 0.0;
        double totalPrimaryNatGasBtu = 0.0;
        double weightedScrapRate = 0.0;
        var componentDetails = new List<object>();

        foreach (var comp in components)
        {
            var fam = ResolveEmbodiedFactors(comp.MaterialName, comp.MaterialClass);
            var matInv = FindMaterialInventory(procInventory, comp.MaterialName, comp.MaterialName);
            var stages = EvaluateComponentStages(
                comp.MassKg,
                comp.SurfaceAreaMm2,
                comp.RecycledPercent,
                fam,
                matInv,
                comp.ProcessKey,
                mfgGrid,
                useGrid,
                paintCode,
                trainKm,
                truckKm,
                boatKm,
                planeKm,
                durYears,
                eolRecPct,
                eolIncPct,
                eolLandPct,
                out double elecKwh,
                out double natGasBtu,
                out double scrapPct);

            totalMatVec += stages.Material;
            totalMfgVec += stages.Manufacturing;
            totalTransVec += stages.Transportation;
            totalUseVec += stages.Use;
            totalEolVec += stages.EndOfLife;
            totalPrimaryElecKwh += elecKwh;
            totalPrimaryNatGasBtu += natGasBtu;
            if (effTotalMassKg > 0)
                weightedScrapRate += scrapPct * (comp.MassKg / effTotalMassKg);

            var compTot = stages.Total;
            componentDetails.Add(new
            {
                name = comp.Name,
                materialName = comp.MaterialName,
                materialClass = comp.MaterialClass,
                process = comp.ProcessKey,
                hasAssignedMaterial = comp.HasAssignedMaterial,
                massKg = Math.Round(comp.MassKg, 6),
                volumeMm3 = Math.Round(comp.VolumeMm3, 4),
                surfaceAreaMm2 = Math.Round(comp.SurfaceAreaMm2, 4),
                recycledContentPercent = Math.Round(comp.RecycledPercent, 2),
                carbonFootprintKgCo2e = Math.Round(compTot.CarbonKgCo2e, 6),
                totalEnergyMj = Math.Round(compTot.EnergyMj, 6),
                airAcidificationKgSo2e = Math.Round(compTot.AirKgSo2e, 8),
                waterEutrophicationKgPo4e = Math.Round(compTot.WaterKgPo4e, 8)
            });
        }

        // Assembly joining overhead (fasteners / assembly energy) when evaluating a multi-part assembly
        if (!isPart && components.Count > 1)
        {
            double joiningKwh = 0.04 * components.Count + 0.08 * effTotalMassKg;
            var joinVec = new LcaVector(
                joiningKwh * mfgGrid.Co2KgPerKwh,
                joiningKwh * mfgGrid.PrimaryEnergyMjPerKwh,
                joiningKwh * mfgGrid.So2KgPerKwh,
                joiningKwh * mfgGrid.Po4KgPerKwh);
            totalMfgVec += joinVec;
        }

        var aggregateStages = new StageImpacts(totalMatVec, totalMfgVec, totalTransVec, totalUseVec, totalEolVec);
        var aggregateTotal = aggregateStages.Total;

        var carbonPayload = FormatMetricPayload("kg CO2e",
            totalMatVec.CarbonKgCo2e, totalMfgVec.CarbonKgCo2e, totalTransVec.CarbonKgCo2e, totalUseVec.CarbonKgCo2e, totalEolVec.CarbonKgCo2e, 6);
        var energyPayload = FormatMetricPayload("MJ",
            totalMatVec.EnergyMj, totalMfgVec.EnergyMj, totalTransVec.EnergyMj, totalUseVec.EnergyMj, totalEolVec.EnergyMj, 6);
        var airPayload = FormatMetricPayload("kg SO2e",
            totalMatVec.AirKgSo2e, totalMfgVec.AirKgSo2e, totalTransVec.AirKgSo2e, totalUseVec.AirKgSo2e, totalEolVec.AirKgSo2e, 8);
        var waterPayload = FormatMetricPayload("kg PO4e",
            totalMatVec.WaterKgPo4e, totalMfgVec.WaterKgPo4e, totalTransVec.WaterKgPo4e, totalUseVec.WaterKgPo4e, totalEolVec.WaterKgPo4e, 8);

        var alternatives = ComputeAlternativeMaterials(
            swDir,
            currentLang,
            procInventory,
            primarySpec?.MaterialName ?? "Plain Carbon Steel",
            effTotalVolumeMm3,
            effTotalAreaMm2,
            aggregateTotal,
            opts,
            mfgGrid,
            useGrid,
            paintCode,
            trainKm,
            truckKm,
            boatKm,
            planeKm,
            durYears);

        string displayMatName = isPart
            ? (!string.IsNullOrWhiteSpace(partAppliedMaterial) ? partAppliedMaterial : (primarySpec?.MaterialName ?? ""))
            : (components.Count == 1 ? primarySpec!.MaterialName : $"Assembly ({components.Count} components)");

        string displayMatClass = primaryMat?.MaterialClass ?? primarySpec?.MaterialClass ?? "";
        string displayProcKey = primarySpec?.ProcessKey ?? "milled";

        string? savedReport = null;
        if (!string.IsNullOrWhiteSpace(opts.AbsoluteReportPath))
        {
            WriteNativeReport(
                opts.AbsoluteReportPath!,
                doc.GetTitle() ?? "Model",
                isPart ? "part" : "assembly",
                displayMatName,
                displayMatClass,
                effTotalMassKg,
                effTotalAreaMm2,
                mfgGrid.Label,
                useGrid.Label,
                displayProcKey,
                aggregateStages,
                alternatives,
                componentDetails);
            savedReport = opts.AbsoluteReportPath;
        }

        var impactsObj = new
        {
            carbonFootprintKgCo2e = carbonPayload,
            totalEnergyMj = energyPayload,
            airAcidificationKgSo2e = airPayload,
            waterEutrophicationKgPo4e = waterPayload
        };

        return new
        {
            engine = "lca_native",
            document = documentId,
            title = doc.GetTitle() ?? "",
            documentType = isPart ? "part" : "assembly",
            action = act,
            interopLoaded,
            ready = true,
            nativeEngineReady = true,
            swgAppAvailable,
            environment = SustainabilityUtil.FormatProbePayload(envProbe, interopLoaded),
            material = new
            {
                materialClass = displayMatClass,
                materialName = displayMatName,
                englishName = primarySpec?.MaterialName ?? "",
                partMaterial = partAppliedMaterial,
                library = !string.IsNullOrWhiteSpace(partAppliedLibrary) ? partAppliedLibrary : (primaryMat?.DatabasePath ?? materialLibrary ?? ""),
                hasEnvironmentalData = primaryMat?.HasEnvironmentalData ?? (procInventory.Count > 0),
                densityKgM3 = Math.Round(primaryMat?.DensityKgM3 ?? primaryFamily.DefaultDensityKgM3, 3),
                recycledContentPercent = Math.Round(primarySpec?.RecycledPercent ?? 0.0, 2),
                massKg = Math.Round(effTotalMassKg, 6),
                volumeMm3 = Math.Round(effTotalVolumeMm3, 4),
                missingMaterialComponentCount = missingMaterialComponents.Count,
                missingMaterialComponents = missingMaterialComponents.ToArray()
            },
            manufacturing = new
            {
                regionCode = mfgGrid.Code,
                region = mfgGrid.Label,
                gridCo2KgPerKwh = mfgGrid.Co2KgPerKwh,
                process = displayProcKey,
                paintCode,
                paint = SustainabilityUtil.PaintLabel(paintCode),
                durationOfUse = durVal,
                durationType = durType,
                durationUnit = SustainabilityUtil.DurationLabel(durType),
                primaryElectricityKwh = Math.Round(totalPrimaryElecKwh, 6),
                primaryNaturalGasBtu = Math.Round(totalPrimaryNatGasBtu, 4),
                primaryScrapRatePercent = Math.Round(weightedScrapRate, 3),
                surfaceAreaMm2 = Math.Round(effTotalAreaMm2, 4),
                processDatabaseLoaded = procInventory.Count > 0,
                processDatabaseMaterialCount = procInventory.Count
            },
            use = new
            {
                regionCode = useGrid.Code,
                region = useGrid.Label,
                gridCo2KgPerKwh = useGrid.Co2KgPerKwh,
                durationOfUse = durVal,
                durationYears = Math.Round(durYears, 4),
                durationUnit = SustainabilityUtil.DurationLabel(durType)
            },
            transportation = new
            {
                isDefaultAssumption = transDefaulted,
                trainKm,
                truckKm,
                boatKm,
                planeKm
            },
            endOfLife = new
            {
                recycledPercent = Math.Round(eolRecPct, 2),
                incineratedPercent = Math.Round(eolIncPct, 2),
                landfillPercent = Math.Round(eolLandPct, 2)
            },
            impacts = impactsObj,
            environmentalImpact = new
            {
                durationOfUse = durVal,
                durationType = durType,
                durationUnit = SustainabilityUtil.DurationLabel(durType),
                carbonFootprintKgCo2e = carbonPayload,
                totalEnergyMj = energyPayload,
                airAcidificationKgSo2e = airPayload,
                waterEutrophicationKgPo4e = waterPayload
            },
            carbonFootprintTotalKgCo2e = Math.Round(aggregateTotal.CarbonKgCo2e, 6),
            totalEnergyTotalMj = Math.Round(aggregateTotal.EnergyMj, 6),
            airAcidificationTotalKgSo2e = Math.Round(aggregateTotal.AirKgSo2e, 8),
            waterEutrophicationTotalKgPo4e = Math.Round(aggregateTotal.WaterKgPo4e, 8),
            alternativeMaterials = alternatives,
            components = componentDetails.ToArray(),
            savedReportPath = savedReport,
            diagnostic = $"原生 Sustainability 插件完整评估不可用（{diagReason}），已自动启用内置 LCA 工程评估引擎（lca_native，结合模型真实质量/表面积、.sldmat 材质属性及 SOLIDWORKS materials process.dat 工艺清单）完成计算。"
        };
    }

    static void CollectAssemblyComponents(
        IAssemblyDoc assy,
        string swDir,
        string currentLang,
        SustainabilityUtil.ResolvedSldMaterial? overrideMat,
        string[]? targetCompFilter,
        SustainabilityUtil.ValidatedOptions opts,
        Dictionary<string, MaterialProcessInventory> procInventory,
        List<ComponentLcaSpec> outSpecs,
        List<string> missingMaterials)
    {
        object[]? comps = null;
        try { comps = assy.GetComponents(false) as object[]; } catch { }
        if (comps == null) return;

        var filterSet = targetCompFilter is { Length: > 0 }
            ? new HashSet<string>(targetCompFilter.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var obj in comps)
        {
            if (obj is not IComponent2 cp) continue;
            if (cp.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed) continue;

            var cpDoc = cp.GetModelDoc2();
            if (cpDoc is not IPartDoc cpPart) continue;

            string compName = cp.Name2 ?? Path.GetFileNameWithoutExtension(cp.GetPathName() ?? "") ?? "Component";
            string baseCompName = compName.Split('/')[0];
            int lastDash = baseCompName.LastIndexOf('-');
            string stemCompName = lastDash > 0 ? baseCompName[..lastDash] : baseCompName;

            bool matchesOverride = overrideMat != null && (filterSet == null
                || filterSet.Contains(compName)
                || filterSet.Contains(baseCompName)
                || filterSet.Contains(stemCompName));

            string refCfg = "";
            try { refCfg = cp.ReferencedConfiguration ?? ""; } catch { }

            string appliedMat = "";
            string appliedLib = "";
            try
            {
                if (!string.IsNullOrWhiteSpace(refCfg))
                    appliedMat = cpPart.GetMaterialPropertyName2(refCfg, out appliedLib) ?? "";
            }
            catch { }
            if (string.IsNullOrWhiteSpace(appliedMat))
            {
                try { appliedMat = cpPart.GetMaterialPropertyName2("", out appliedLib) ?? ""; } catch { }
            }

            bool hasAssigned = !string.IsNullOrWhiteSpace(appliedMat);
            if (!hasAssigned && !matchesOverride)
                missingMaterials.Add(compName);

            var resolved = matchesOverride
                ? overrideMat
                : (hasAssigned ? SustainabilityUtil.TryResolveExistingModelMaterial(swDir, currentLang, appliedMat, appliedLib) : null);

            string effMatName = resolved?.EnglishName ?? (hasAssigned ? appliedMat : "Plain Carbon Steel");
            string effMatClass = resolved?.EnglishClass ?? "Steel";
            var fam = ResolveEmbodiedFactors(effMatName, effMatClass);
            var inv = FindMaterialInventory(procInventory, effMatName, effMatName);

            double volMm3 = 0.0;
            double areaMm2 = 0.0;
            double massKg = 0.0;
            bool readFromComponentBodies = false;
            try
            {
                var compBodies = SwWorker.Items(cp.GetBodies2((int)swBodyType_e.swSolidBody)).OfType<IBody2>().ToArray();
                if (compBodies.Length == 0)
                    compBodies = SwWorker.Items(cp.GetBodies3((int)swBodyType_e.swSolidBody, out _)).OfType<IBody2>().ToArray();
                if (compBodies.Length > 0)
                {
                    foreach (var body in compBodies)
                    {
                        if (body.GetMassProperties(1.0) is double[] bmp && bmp.Length >= 5 && double.IsFinite(bmp[3]) && bmp[3] > 0)
                        {
                            volMm3 += bmp[3] * 1e9;
                            areaMm2 += Math.Max(0.0, bmp[4]) * 1e6;
                            readFromComponentBodies = true;
                        }
                    }
                }
            }
            catch { }

            if (!readFromComponentBodies)
            {
                try
                {
                    if (cpDoc is IModelDoc2 cpModel && cpModel.Extension.CreateMassProperty2() is IMassProperty2 mp)
                    {
                        massKg = mp.Mass;
                        volMm3 = mp.Volume * 1e9;
                        areaMm2 = mp.SurfaceArea * 1e6;
                    }
                }
                catch { }
            }
            else if (cpDoc is IModelDoc2 cpModel)
            {
                // 若底层零件当前活动配置与组件引用配置一致且未覆盖材料，可优先复用模型真实质量属性
                string activePartCfg = "";
                try { activePartCfg = cpModel.ConfigurationManager?.ActiveConfiguration?.Name ?? ""; } catch { }
                if (!matchesOverride && hasAssigned
                    && (string.IsNullOrWhiteSpace(refCfg) || string.Equals(activePartCfg, refCfg, StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        if (cpModel.Extension.CreateMassProperty2() is IMassProperty2 mp && mp.Mass > 0)
                            massKg = mp.Mass;
                    }
                    catch { }
                }
            }

            if (resolved?.DensityKgM3 is > 0 && volMm3 > 0 && (readFromComponentBodies && massKg <= 0 || !hasAssigned || matchesOverride))
            {
                massKg = volMm3 * 1e-9 * resolved.DensityKgM3.Value;
            }
            else if (massKg <= 0 && volMm3 > 0)
            {
                massKg = volMm3 * 1e-9 * fam.DefaultDensityKgM3;
            }

            double recPct = opts.RecycledContentPercent ?? inv?.DefaultRecycledContentPercent ?? (fam.IsMetal ? 15.0 : 0.0);
            string procKey = ResolveEffectiveProcessKey(opts.ManufacturingProcessKey, fam, inv);

            outSpecs.Add(new ComponentLcaSpec(
                compName,
                null,
                effMatName,
                effMatClass,
                massKg,
                volMm3,
                areaMm2,
                recPct,
                hasAssigned || matchesOverride,
                procKey));
        }
    }

    static StageImpacts EvaluateComponentStages(
        double massKg,
        double surfaceAreaMm2,
        double recycledPercent,
        EmbodiedFactors fam,
        MaterialProcessInventory? matInv,
        string procKey,
        GridFactors mfgGrid,
        GridFactors useGrid,
        int paintCode,
        double trainKm,
        double truckKm,
        double boatKm,
        double planeKm,
        double durationYears,
        double eolRecycledPct,
        double eolIncineratedPct,
        double eolLandfillPct,
        out double elecKwhOut,
        out double natGasBtuOut,
        out double scrapRatePctOut)
    {
        elecKwhOut = 0.0;
        natGasBtuOut = 0.0;
        scrapRatePctOut = 0.0;

        if (massKg <= 0)
            return new StageImpacts(LcaVector.Zero, LcaVector.Zero, LcaVector.Zero, LcaVector.Zero, LcaVector.Zero);

        // 1. Manufacturing process inventory lookup (materials process.dat or physics fallback)
        ProcessMetrics? proc = null;
        if (procKey != "none")
        {
            string datGroup = SustainabilityUtil.ProcessTable.FirstOrDefault(p => p.Key == procKey).ProcessDatGroup ?? "";
            if (matInv != null && !string.IsNullOrEmpty(datGroup))
            {
                matInv.Processes.TryGetValue(datGroup, out proc);
                if (proc == null || (proc.ElectricityKwhPerKg <= 0 && proc.NatGasBtuPerKg <= 0))
                    proc = matInv.Processes.Values.FirstOrDefault(v => v.ElectricityKwhPerKg > 0 || v.NatGasBtuPerKg > 0);
            }
            proc ??= FallbackProcessMetrics(procKey, fam);
        }
        else
        {
            proc = new ProcessMetrics(0, 0, 0, 0, 0);
        }

        scrapRatePctOut = Math.Clamp(proc.ScrapPercent, 0.0, 60.0);
        double grossMassKg = massKg * (1.0 + scrapRatePctOut / 100.0);

        // 2. Material stage (primary/recycled blend + process scrap multiplier)
        double r = Math.Clamp(recycledPercent / 100.0, 0.0, 1.0);
        double matCo2PerKg = fam.PrimaryCo2KgPerKg * (1.0 - r) + fam.RecycledCo2KgPerKg * r;
        double matEngPerKg = fam.PrimaryEnergyMjPerKg * (1.0 - r) + fam.RecycledEnergyMjPerKg * r;
        double matSo2PerKg = fam.PrimarySo2KgPerKg * (1.0 - r) + fam.RecycledSo2KgPerKg * r;
        double matPo4PerKg = fam.PrimaryPo4KgPerKg * (1.0 - r) + fam.RecycledPo4KgPerKg * r;
        var matVec = new LcaVector(
            grossMassKg * matCo2PerKg,
            grossMassKg * matEngPerKg,
            grossMassKg * matSo2PerKg,
            grossMassKg * matPo4PerKg);

        // 3. Manufacturing stage (electricity + compressed air + natural gas + lubricants + surface coating)
        double compAirKwhPerKg = proc.AirNm3PerKg * 0.11;
        double totalElecKwh = massKg * (proc.ElectricityKwhPerKg + compAirKwhPerKg);
        double totalNatGasBtu = massKg * proc.NatGasBtuPerKg;
        double totalNatGasMj = totalNatGasBtu * 0.001055056;
        double totalLubeG = massKg * proc.LubricantsGPerKg;

        elecKwhOut = totalElecKwh;
        natGasBtuOut = totalNatGasBtu;

        double mfgCo2 = totalElecKwh * mfgGrid.Co2KgPerKwh + totalNatGasMj * 0.0561 + totalLubeG * 0.0025;
        double mfgEng = totalElecKwh * mfgGrid.PrimaryEnergyMjPerKwh + totalNatGasMj * 1.11 + totalLubeG * 0.045;
        double mfgSo2 = totalElecKwh * mfgGrid.So2KgPerKwh + totalNatGasMj * 0.000045 + totalLubeG * 0.000012;
        double mfgPo4 = totalElecKwh * mfgGrid.Po4KgPerKwh + totalNatGasMj * 0.000004 + totalLubeG * 0.0000015;

        double areaM2 = surfaceAreaMm2 * 1e-6;
        if (areaM2 > 0 && paintCode == 0) // water_based
        {
            mfgCo2 += areaM2 * 0.222;
            mfgEng += areaM2 * 3.84;
            mfgSo2 += areaM2 * 0.0012;
            mfgPo4 += areaM2 * 0.00018;
        }
        else if (areaM2 > 0 && paintCode == 1) // solvent_based
        {
            mfgCo2 += areaM2 * 0.476;
            mfgEng += areaM2 * 8.96;
            mfgSo2 += areaM2 * 0.0038;
            mfgPo4 += areaM2 * 0.00032;
        }
        var mfgVec = new LcaVector(mfgCo2, mfgEng, mfgSo2, mfgPo4);

        // 4. Transportation stage (ton-km across 4 modes)
        double massTons = massKg / 1000.0;
        double transCo2 = massTons * (truckKm * 0.105 + trainKm * 0.028 + boatKm * 0.015 + planeKm * 0.95);
        double transEng = massTons * (truckKm * 1.48 + trainKm * 0.42 + boatKm * 0.21 + planeKm * 13.2);
        double transSo2 = massTons * (truckKm * 0.00048 + trainKm * 0.00014 + boatKm * 0.00022 + planeKm * 0.0034);
        double transPo4 = massTons * (truckKm * 0.000055 + trainKm * 0.000018 + boatKm * 0.000014 + planeKm * 0.00026);
        var transVec = new LcaVector(transCo2, transEng, transSo2, transPo4);

        // 5. Use stage (baseline lifetime handling / maintenance energy scaled by use region grid & duration)
        double useElecKwh = massKg * durationYears * 0.12;
        var useVec = new LcaVector(
            useElecKwh * useGrid.Co2KgPerKwh,
            useElecKwh * useGrid.PrimaryEnergyMjPerKwh,
            useElecKwh * useGrid.So2KgPerKwh,
            useElecKwh * useGrid.Po4KgPerKwh);

        // 6. End-of-life stage (cut-off ISO 14040 method: collection/sorting/incineration/landfill)
        double fRec = eolRecycledPct / 100.0;
        double fInc = eolIncineratedPct / 100.0;
        double fLand = eolLandfillPct / 100.0;

        double recSortKwh = massKg * fRec * 0.12;
        double incDirectCo2PerKg = fam.IsMetal ? 0.035 : 2.15;
        double eolCo2 = recSortKwh * useGrid.Co2KgPerKwh + massKg * fInc * incDirectCo2PerKg + massKg * fLand * 0.025;
        double eolEng = recSortKwh * useGrid.PrimaryEnergyMjPerKwh + massKg * fInc * 0.35 + massKg * fLand * 0.32;
        double eolSo2 = recSortKwh * useGrid.So2KgPerKwh + massKg * fInc * (fam.IsMetal ? 0.00012 : 0.0014) + massKg * fLand * 0.00009;
        double eolPo4 = recSortKwh * useGrid.Po4KgPerKwh + massKg * fInc * 0.00015 + massKg * fLand * 0.00006;
        var eolVec = new LcaVector(eolCo2, eolEng, eolSo2, eolPo4);

        return new StageImpacts(matVec, mfgVec, transVec, useVec, eolVec);
    }

    static object[] ComputeAlternativeMaterials(
        string swDir,
        string currentLang,
        Dictionary<string, MaterialProcessInventory> procInventory,
        string baselineName,
        double volumeMm3,
        double surfaceAreaMm2,
        LcaVector baselineTotal,
        SustainabilityUtil.ValidatedOptions opts,
        GridFactors mfgGrid,
        GridFactors useGrid,
        int paintCode,
        double trainKm,
        double truckKm,
        double boatKm,
        double planeKm,
        double durationYears)
    {
        if (volumeMm3 <= 0) return [];

        string[] candidates =
        [
            "1060 Alloy",
            "6061 Alloy",
            "Plain Carbon Steel",
            "AISI 304",
            "ABS",
            "PC High Viscosity"
        ];

        var results = new List<(double Carbon, object Item)>();
        double volumeM3 = volumeMm3 * 1e-9;

        foreach (var cand in candidates)
        {
            if (string.Equals(cand, baselineName, StringComparison.OrdinalIgnoreCase))
                continue;

            var resolved = SustainabilityUtil.TryResolveExistingModelMaterial(swDir, currentLang, cand, null);
            string engCls = resolved?.EnglishClass ?? "";
            var fam = ResolveEmbodiedFactors(cand, engCls);
            var inv = FindMaterialInventory(procInventory, cand, cand);
            double dens = resolved?.DensityKgM3 ?? fam.DefaultDensityKgM3;
            double altMassKg = volumeM3 * dens;
            double altRecPct = opts.RecycledContentPercent ?? inv?.DefaultRecycledContentPercent ?? (fam.IsMetal ? 15.0 : 0.0);
            string altProc = fam.IsMetal
                ? (opts.ManufacturingProcessKey is { Length: > 0 } k && k != "injection_molded" ? k : "milled")
                : "injection_molded";
            var (eRec, eInc, eLand) = ResolveEolSplit(opts, fam);

            var st = EvaluateComponentStages(
                altMassKg,
                surfaceAreaMm2,
                altRecPct,
                fam,
                inv,
                altProc,
                mfgGrid,
                useGrid,
                paintCode,
                trainKm,
                truckKm,
                boatKm,
                planeKm,
                durationYears,
                eRec,
                eInc,
                eLand,
                out _, out _, out _);

            var tot = st.Total;
            double deltaCo2 = tot.CarbonKgCo2e - baselineTotal.CarbonKgCo2e;
            double redPct = baselineTotal.CarbonKgCo2e > 1e-12
                ? ((baselineTotal.CarbonKgCo2e - tot.CarbonKgCo2e) / baselineTotal.CarbonKgCo2e) * 100.0
                : 0.0;

            results.Add((tot.CarbonKgCo2e, new
            {
                materialName = cand,
                materialClass = engCls,
                process = altProc,
                densityKgM3 = Math.Round(dens, 2),
                massKg = Math.Round(altMassKg, 6),
                carbonFootprintKgCo2e = Math.Round(tot.CarbonKgCo2e, 6),
                carbonDeltaKgCo2e = Math.Round(deltaCo2, 6),
                carbonReductionPercent = Math.Round(redPct, 2),
                totalEnergyMj = Math.Round(tot.EnergyMj, 6),
                airAcidificationKgSo2e = Math.Round(tot.AirKgSo2e, 8),
                waterEutrophicationKgPo4e = Math.Round(tot.WaterKgPo4e, 8),
                reducesCarbon = deltaCo2 < 0
            }));

            if (results.Count >= 4) break;
        }

        return results.OrderBy(x => x.Carbon).Select(x => x.Item).ToArray();
    }

    static object FormatMetricPayload(string unit, double mat, double mfg, double trans, double use, double eol, int digits)
    {
        double tot = mat + mfg + trans + use + eol;
        double Share(double v) => tot > 1e-15 ? Math.Round(v / tot * 100.0, 2) : 0.0;
        return new
        {
            unit,
            total = Math.Round(tot, digits),
            material = Math.Round(mat, digits),
            manufacturing = Math.Round(mfg, digits),
            transportation = Math.Round(trans, digits),
            use = Math.Round(use, digits),
            endOfLife = Math.Round(eol, digits),
            sharesPercent = new
            {
                material = Share(mat),
                manufacturing = Share(mfg),
                transportation = Share(trans),
                use = Share(use),
                endOfLife = Share(eol)
            }
        };
    }

    static (double rec, double inc, double land) ResolveEolSplit(SustainabilityUtil.ValidatedOptions opts, EmbodiedFactors fam)
    {
        double defRec = fam.IsMetal ? 75.0 : 20.0;
        double defInc = fam.IsMetal ? 5.0 : 35.0;

        if (!opts.HasEndOfLife)
            return (defRec, defInc, 100.0 - defRec - defInc);

        double? r = opts.EolRecycledPercent;
        double? i = opts.EolIncineratedPercent;
        double? l = opts.EolLandfillPercent;

        if (r.HasValue && i.HasValue && l.HasValue)
        {
            double s = r.Value + i.Value + l.Value;
            if (s <= 0) return (0, 0, 100);
            if (Math.Abs(s - 100.0) <= 0.05) return (r.Value, i.Value, l.Value);
            return (r.Value / s * 100.0, i.Value / s * 100.0, l.Value / s * 100.0);
        }

        if (r.HasValue && !i.HasValue && !l.HasValue)
            return (r.Value, 0.0, Math.Max(0.0, 100.0 - r.Value));
        if (!r.HasValue && i.HasValue && !l.HasValue)
            return (Math.Max(0.0, 100.0 - i.Value), i.Value, 0.0);
        if (!r.HasValue && !i.HasValue && l.HasValue)
            return (Math.Max(0.0, 100.0 - l.Value), 0.0, l.Value);

        double recVal = r ?? Math.Max(0.0, 100.0 - (i ?? 0.0) - (l ?? 0.0));
        double incVal = i ?? Math.Max(0.0, 100.0 - recVal - (l ?? 0.0));
        double ldfVal = l ?? Math.Max(0.0, 100.0 - recVal - incVal);
        return (recVal, incVal, ldfVal);
    }

    static string ResolveEffectiveProcessKey(string? requestedKey, EmbodiedFactors fam, MaterialProcessInventory? inv)
    {
        if (!string.IsNullOrWhiteSpace(requestedKey))
            return requestedKey!;

        if (!fam.IsMetal) return "injection_molded";
        if (inv != null)
        {
            if (inv.Processes.ContainsKey("milled_mfg_params")) return "milled";
            if (inv.Processes.ContainsKey("sheet_mfg_params")) return "sheetmetal";
        }
        return "milled";
    }

    static ProcessMetrics FallbackProcessMetrics(string procKey, EmbodiedFactors fam) => procKey switch
    {
        "turned" => new(0.05, fam.IsMetal ? 0.48 : 0.35, 0.25, 0.0, 12.0),
        "forged" => new(0.10, 0.65, 0.15, 1600.0, 6.0),
        "die_casted" => new(0.08, 1.85, 0.20, 1200.0, 3.0),
        "sand_casted" => new(0.12, 1.05, 0.10, 1850.0, 5.5),
        "machined_sand_casting" => new(0.14, 1.25, 0.30, 1950.0, 14.0),
        "sheetmetal" => new(0.04, 0.72, 0.08, 1200.0, 4.5),
        "stamped_sheetmetal" => new(0.08, 0.82, 0.14, 1500.0, 7.5),
        "extrusion" => new(0.05, 0.88, 0.10, 2200.0, 7.8),
        "injection_molded" => new(0.12, 1.45, 0.05, 450.0, 2.5),
        "custom" => new(0.04, 0.50, 0.10, 400.0, 6.0),
        _ => new(0.05, fam.IsMetal ? 0.55 : 0.45, 0.20, 250.0, 10.0)
    };

    static EmbodiedFactors ResolveEmbodiedFactors(string matName, string matClass)
    {
        string key = MaterialClassification.ClassifySustainabilityFamily(matName, matClass);
        return MaterialFamilies.TryGetValue(key, out var fam) ? fam : MaterialFamilies["steel_carbon"];
    }

    static MaterialProcessInventory? FindMaterialInventory(Dictionary<string, MaterialProcessInventory> dict, string engName, string rawName)
    {
        if (dict.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(engName) && dict.TryGetValue(engName.Trim(), out var inv)) return inv;
        if (!string.IsNullOrWhiteSpace(rawName) && dict.TryGetValue(rawName.Trim(), out inv)) return inv;
        return null;
    }

    static Dictionary<string, MaterialProcessInventory> LoadProcessInventory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return [];

        lock (InventoryLock)
        {
            if (CachedInventory != null && string.Equals(CachedProcessDatPath, path, StringComparison.OrdinalIgnoreCase))
                return CachedInventory;

            var map = new Dictionary<string, MaterialProcessInventory>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var doc = SafeXml.LoadFile(path);
                foreach (var g in doc.Descendants("Grouping"))
                {
                    string? matAlias = g.Attribute("Alias")?.Value;
                    if (string.IsNullOrWhiteSpace(matAlias)) continue;
                    // Material groupings contain child *_mfg_params groupings
                    var subGroups = g.Elements("Grouping")
                        .Where(sg => (sg.Attribute("Alias")?.Value ?? "").EndsWith("_mfg_params", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (subGroups.Count == 0) continue;

                    double recCont = 0.0;
                    var recParam = g.Elements("Parameter").FirstOrDefault(p => string.Equals(p.Attribute("Alias")?.Value, "recycled_cont", StringComparison.OrdinalIgnoreCase));
                    if (recParam != null)
                        recCont = ReadParamAmount(recParam);

                    var procDict = new Dictionary<string, ProcessMetrics>(StringComparer.OrdinalIgnoreCase);
                    foreach (var sg in subGroups)
                    {
                        string sgAlias = sg.Attribute("Alias")?.Value ?? "";
                        double air = 0, elec = 0, lube = 0, gas = 0, scrap = 0;
                        foreach (var pr in sg.Elements("Parameter"))
                        {
                            string pAlias = (pr.Attribute("Alias")?.Value ?? "").ToLowerInvariant();
                            double val = ReadParamAmount(pr);
                            switch (pAlias)
                            {
                                case "air": air = val; break;
                                case "electricity": elec = val; break;
                                case "lubricants": lube = val; break;
                                case "nat_gas": gas = val; break;
                                case "scrap": scrap = val; break;
                            }
                        }
                        procDict[sgAlias] = new ProcessMetrics(air, elec, lube, gas, scrap);
                    }

                    string catAlias = g.Parent?.Attribute("Alias")?.Value ?? "";
                    map.TryAdd(matAlias.Trim(), new MaterialProcessInventory(matAlias.Trim(), catAlias, recCont, procDict));
                }
            }
            catch { }

            CachedProcessDatPath = path;
            CachedInventory = map;
            return map;
        }
    }

    static double ReadParamAmount(XElement paramElem)
    {
        var raw = paramElem.Element("Value")?.Attribute("Amount")?.Value;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
            ? v
            : 0.0;
    }

    static double ToYears(double val, int durType) => durType switch
    {
        2 => val / 12.0,
        3 => val / 365.0,
        4 => val / 8760.0,
        _ => val
    };

    static void WriteNativeReport(
        string absPath,
        string docTitle,
        string docType,
        string matName,
        string matClass,
        double massKg,
        double areaMm2,
        string mfgRegion,
        string useRegion,
        string procKey,
        StageImpacts stages,
        object[] alternatives,
        List<object> components)
    {
        string dir = Path.GetDirectoryName(absPath)!;
        Directory.CreateDirectory(dir);
        string ext = Path.GetExtension(absPath).ToLowerInvariant();
        var tot = stages.Total;

        if (ext == ".json")
        {
            var obj = new
            {
                engine = "lca_native",
                generatedAtUtc = DateTime.UtcNow.ToString("O"),
                documentTitle = docTitle,
                documentType = docType,
                materialName = matName,
                materialClass = matClass,
                massKg = Math.Round(massKg, 6),
                surfaceAreaMm2 = Math.Round(areaMm2, 4),
                manufacturingRegion = mfgRegion,
                useRegion,
                manufacturingProcess = procKey,
                totals = new
                {
                    carbonFootprintKgCo2e = Math.Round(tot.CarbonKgCo2e, 6),
                    totalEnergyMj = Math.Round(tot.EnergyMj, 6),
                    airAcidificationKgSo2e = Math.Round(tot.AirKgSo2e, 8),
                    waterEutrophicationKgPo4e = Math.Round(tot.WaterKgPo4e, 8)
                },
                stages = new
                {
                    material = stages.Material,
                    manufacturing = stages.Manufacturing,
                    transportation = stages.Transportation,
                    use = stages.Use,
                    endOfLife = stages.EndOfLife
                },
                alternativeMaterials = alternatives,
                components
            };
            File.WriteAllText(absPath, JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        else if (ext == ".csv")
        {
            var sb = new StringBuilder();
            sb.AppendLine("Stage,CarbonFootprint(kg CO2e),TotalEnergy(MJ),AirAcidification(kg SO2e),WaterEutrophication(kg PO4e)");
            sb.AppendLine($"Material,{stages.Material.CarbonKgCo2e:F6},{stages.Material.EnergyMj:F6},{stages.Material.AirKgSo2e:F8},{stages.Material.WaterKgPo4e:F8}");
            sb.AppendLine($"Manufacturing,{stages.Manufacturing.CarbonKgCo2e:F6},{stages.Manufacturing.EnergyMj:F6},{stages.Manufacturing.AirKgSo2e:F8},{stages.Manufacturing.WaterKgPo4e:F8}");
            sb.AppendLine($"Transportation,{stages.Transportation.CarbonKgCo2e:F6},{stages.Transportation.EnergyMj:F6},{stages.Transportation.AirKgSo2e:F8},{stages.Transportation.WaterKgPo4e:F8}");
            sb.AppendLine($"Use,{stages.Use.CarbonKgCo2e:F6},{stages.Use.EnergyMj:F6},{stages.Use.AirKgSo2e:F8},{stages.Use.WaterKgPo4e:F8}");
            sb.AppendLine($"EndOfLife,{stages.EndOfLife.CarbonKgCo2e:F6},{stages.EndOfLife.EnergyMj:F6},{stages.EndOfLife.AirKgSo2e:F8},{stages.EndOfLife.WaterKgPo4e:F8}");
            sb.AppendLine($"Total,{tot.CarbonKgCo2e:F6},{tot.EnergyMj:F6},{tot.AirKgSo2e:F8},{tot.WaterKgPo4e:F8}");
            File.WriteAllText(absPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        else if (ext == ".xlsx")
        {
            SustainabilityXlsx.WriteMinimalXlsx(
                absPath,
                docTitle,
                docType,
                matName,
                massKg,
                mfgRegion,
                useRegion,
                procKey,
                [
                    new("Material", stages.Material.CarbonKgCo2e, stages.Material.EnergyMj, stages.Material.AirKgSo2e, stages.Material.WaterKgPo4e),
                    new("Manufacturing", stages.Manufacturing.CarbonKgCo2e, stages.Manufacturing.EnergyMj, stages.Manufacturing.AirKgSo2e, stages.Manufacturing.WaterKgPo4e),
                    new("Transportation", stages.Transportation.CarbonKgCo2e, stages.Transportation.EnergyMj, stages.Transportation.AirKgSo2e, stages.Transportation.WaterKgPo4e),
                    new("Use", stages.Use.CarbonKgCo2e, stages.Use.EnergyMj, stages.Use.AirKgSo2e, stages.Use.WaterKgPo4e),
                    new("EndOfLife", stages.EndOfLife.CarbonKgCo2e, stages.EndOfLife.EnergyMj, stages.EndOfLife.AirKgSo2e, stages.EndOfLife.WaterKgPo4e),
                    new("Total", tot.CarbonKgCo2e, tot.EnergyMj, tot.AirKgSo2e, tot.WaterKgPo4e)
                ]);
        }
        else if (ext is ".xml" or ".gabi")
        {
            var root = new XElement("SustainabilityReport",
                new XAttribute("Engine", "lca_native"),
                new XAttribute("Document", docTitle),
                new XAttribute("Type", docType),
                new XAttribute("Material", matName),
                new XAttribute("MassKg", massKg.ToString("F6", CultureInfo.InvariantCulture)),
                new XElement("Impacts",
                    new XAttribute("CarbonKgCO2e", tot.CarbonKgCo2e.ToString("F6", CultureInfo.InvariantCulture)),
                    new XAttribute("EnergyMJ", tot.EnergyMj.ToString("F6", CultureInfo.InvariantCulture)),
                    new XAttribute("AirKgSO2e", tot.AirKgSo2e.ToString("F8", CultureInfo.InvariantCulture)),
                    new XAttribute("WaterKgPO4e", tot.WaterKgPo4e.ToString("F8", CultureInfo.InvariantCulture))));
            new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root).Save(absPath);
        }
        else if (ext == ".docx")
        {
            WriteMinimalDocx(absPath, docTitle, docType, matName, massKg, mfgRegion, useRegion, procKey, stages);
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# SOLIDWORKS Sustainability Native LCA Report ({docTitle})");
            sb.AppendLine($"- Document Type: {docType}");
            sb.AppendLine($"- Material: {matName} ({matClass}), Mass: {massKg:F6} kg, Surface Area: {areaMm2:F2} mm^2");
            sb.AppendLine($"- Region: Mfg={mfgRegion}, Use={useRegion}, Process={procKey}");
            sb.AppendLine($"- Carbon Footprint: {tot.CarbonKgCo2e:F6} kg CO2e");
            sb.AppendLine($"- Total Energy: {tot.EnergyMj:F6} MJ");
            sb.AppendLine($"- Air Acidification: {tot.AirKgSo2e:F8} kg SO2e");
            sb.AppendLine($"- Water Eutrophication: {tot.WaterKgPo4e:F8} kg PO4e");
            File.WriteAllText(absPath, sb.ToString(), Encoding.UTF8);
        }
    }

    static void WriteMinimalDocx(
        string absPath,
        string docTitle,
        string docType,
        string matName,
        double massKg,
        string mfgRegion,
        string useRegion,
        string procKey,
        StageImpacts st)
    {
        var tot = st.Total;
        string[] lines =
        [
            $"SOLIDWORKS Sustainability Native LCA Report - {docTitle}",
            $"Type: {docType} | Material: {matName} | Mass: {massKg:F6} kg",
            $"Manufacturing: {mfgRegion} ({procKey}) | Use Region: {useRegion}",
            $"Total Carbon Footprint: {tot.CarbonKgCo2e:F6} kg CO2e",
            $"Total Energy: {tot.EnergyMj:F6} MJ",
            $"Total Air Acidification: {tot.AirKgSo2e:F8} kg SO2e",
            $"Total Water Eutrophication: {tot.WaterKgPo4e:F8} kg PO4e",
            $"Stages CO2e (kg): Mat={st.Material.CarbonKgCo2e:F6}, Mfg={st.Manufacturing.CarbonKgCo2e:F6}, Trans={st.Transportation.CarbonKgCo2e:F6}, Use={st.Use.CarbonKgCo2e:F6}, EoL={st.EndOfLife.CarbonKgCo2e:F6}"
        ];

        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var docXml = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(w + "document",
                new XAttribute(XNamespace.Xmlns + "w", w.NamespaceName),
                new XElement(w + "body",
                    lines.Select(l => new XElement(w + "p", new XElement(w + "r", new XElement(w + "t", l)))))));

        const string contentTypes = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """;
        const string rels = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
            </Relationships>
            """;

        using var fs = new FileStream(absPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        WriteZipEntry(zip, "[Content_Types].xml", contentTypes);
        WriteZipEntry(zip, "_rels/.rels", rels);
        WriteZipEntry(zip, "word/document.xml", docXml.ToString());
    }

    static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
        sw.Write(content);
    }
}
