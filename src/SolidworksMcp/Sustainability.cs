using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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

        bool supportsNativeOutput = parsedOpts.AbsoluteReportPath is not string target || ReportOutput.SupportsAddIn(target);
        if (parsedOpts.AbsoluteReportPath is string output &&
            string.Equals(output, doc.GetPathName(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("报告路径不能指向源模型。");
        if (act == "analyze" && requireAddIn)
        {
            EnsureSustainabilityInterop();
            Need(supportsNativeOutput, "Sustainability 完整插件仅支持 docx、gabi、xlsx 报告。");
            Need(envProbe.SldGreenInstalled && ProbeFullSession(doc, document, swDir, swMajor, swYear, isPart),
                "Sustainability 完整插件无法绑定环境评估接口，未修改材质。");
        }

        static double ReadMass(IModelDoc2 part)
        {
            var mp = part.Extension.CreateMassProperty2() as IMassProperty2
                ?? throw new InvalidOperationException("Sustainability 无法读取零件质量。");
            mp.Recalculate();
            double mass = mp.Mass;
            Need(double.IsFinite(mass) && mass >= 0, "Sustainability 零件质量无效。");
            return mass;
        }
        IPartDoc? changed = null;
        double originalMass = 0;
        bool wasDirty = false;
        string originalName = "", originalLibrary = "", config = "";
        try
        {
            SustainabilityUtil.ResolvedSldMaterial? resolvedMat = null;
            if (!string.IsNullOrWhiteSpace(materialName))
            {
                string? explicitLib = string.IsNullOrWhiteSpace(materialLibrary) ? null : Absolute(materialLibrary!);
                resolvedMat = SustainabilityUtil.ResolveMaterial(swDir, currentLang, explicitLib, materialName!, materialClass);
                if (act == "analyze" && isPart && doc is IPartDoc partDocForSet)
                {
                    config = ActiveConfig(doc) ?? throw new InvalidOperationException("未能读取活动配置。");
                    originalName = partDocForSet.GetMaterialPropertyName2(config, out originalLibrary) ?? "";
                    Need(string.IsNullOrEmpty(originalName) || !string.IsNullOrWhiteSpace(originalLibrary),
                        "Sustainability 无法确认原材料库，取消写入。");
                    originalMass = ReadMass(doc);
                    wasDirty = doc.GetSaveFlag();
                    Need(!doc.IsOpenedReadOnly() && ActiveConfig(doc) == config, "零件只读或活动配置已变化，取消赋材。");
                    changed = partDocForSet;
                    SustainabilityUtil.ApplyPartMaterialOnModel(partDocForSet, doc, config, resolvedMat);
                    Need(ActiveConfig(doc) == config, "赋材期间活动配置已变化。");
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

            bool tryFullAddIn = supportsNativeOutput && interopLoaded && envProbe.SldGreenInstalled;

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

            string diagReason = !supportsNativeOutput ? "使用内置 LCA 输出请求的格式。" : addInDiagReason ?? envProbe.Diagnostic;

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
        catch (Exception failure) when (changed != null)
        {
            try
            {
                string restoreLibrary = string.IsNullOrEmpty(originalName) ? "" : (originalLibrary ?? "");
                changed.SetMaterialPropertyName2(config, restoreLibrary, originalName);
                Need(doc.EditRebuild3(), "材质恢复后重建失败。");
                string restored = changed.GetMaterialPropertyName2(config, out var library) ?? "";
                Need(SustainabilityUtil.MaterialMatches(originalLibrary, originalName, library, restored),
                    "原配置材质回读不匹配。");
                Need(ActiveConfig(doc) == config && Math.Abs(ReadMass(doc) - originalMass) <= Math.Max(1e-8, 1e-8 * originalMass),
                    "恢复后活动配置或质量与修改前不同。");
            }
            catch (Exception restore)
            {
                throw new AggregateException("Sustainability 分析和材质恢复均失败，请检查原配置。", failure, restore);
            }
            throw new InvalidOperationException(
                $"Sustainability 操作失败，已恢复原材质并核对质量。修改标记 {wasDirty} → {doc.GetSaveFlag()}。{failure.Message}", failure);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool ProbeFullSession(IModelDoc2 model, string id, string directory, int major, int year, bool part)
    {
        var session = TryAcquireSustainabilitySession(model, id, directory, major, year, part,
            null, null, null, null, new List<string>());
        return session.sustain != null && session.envImpact != null;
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

internal static partial class SustainabilityUtil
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
                string className = clsBuf.ToString();
                if (!string.Equals(className, "#32770", StringComparison.Ordinal)) return true;

                var titleBuf = new StringBuilder(128);
                GetWindowText(hwnd, titleBuf, titleBuf.Capacity);
                string title = titleBuf.ToString().Trim();

                var childControls = new List<DialogChildControl>();
                EnumChildWindows(hwnd, (childHwnd, _) =>
                {
                    var childCls = new StringBuilder(64);
                    GetClassName(childHwnd, childCls, childCls.Capacity);
                    var childTxt = new StringBuilder(512);
                    GetWindowText(childHwnd, childTxt, childTxt.Capacity);
                    childControls.Add(new DialogChildControl(childCls.ToString(), childTxt.ToString()));
                    return true;
                }, 0);

                if (SustainabilitySplashMatcher.IsSplashDialog(className, title, childControls))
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
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint hwndParent, EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    internal static void PumpMessages(int totalMs)
    {
        // Avoid System.Windows.Forms.Application.DoEvents() on the COM STA worker thread
        // so cross-thread/COM message pumping cannot trigger unexpected re-entrancy.
        if (totalMs <= 0) return;
        const int step = 25;
        int remaining = totalMs;
        while (remaining > 0)
        {
            int wait = Math.Min(step, remaining);
            Thread.Sleep(wait);
            remaining -= wait;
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
}
