using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SolidWorks.Interop.sldcostingapi;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record CostingBodyStamp(string Body, string? Component, int Count, string? Material,
        string? Library, string Configuration, int Revision, double Volume, double Area);
    sealed record CostingSnapshot(string Title, string Configuration, int Revision, CostingBodyStamp[] Bodies, object Report);
    readonly Dictionary<(string Document, string Body), CostingSnapshot> nativeCostingCache = new();

    public object Costing(
        string? document = null,
        string action = "analyze",
        string method = "auto",
        string? templatePath = null,
        string? materialClass = null,
        string? materialName = null,
        int? lotSize = null,
        int? totalQuantity = null,
        string? stockType = null,
        string? bodyName = null,
        double? customCostOverride = null,
        double? markupPercent = null,
        string markupType = "total",
        double? shopRate = null,
        double? moldCost = null,
        double? cycleTimeSec = null,
        double? percentInfill = null,
        bool requireAddIn = false)
    {
        string act = (action ?? "").Trim().ToLowerInvariant();
        if (act is not ("templates" or "analyze" or "status"))
            throw new ArgumentException($"不支持的 action \"{action}\"；支持 templates / analyze / status。");

        bool hasInterop = catalog.Interfaces.ContainsKey("ICostManager");
        if (act == "templates")
        {
            return hasInterop
                ? CostingTemplatesCore(document)
                : CostingTemplatesNoInterop();
        }

        if (string.IsNullOrWhiteSpace(document))
            throw new ArgumentException($"action=\"{act}\" 时必须提供活动零件文档句柄 document。");

        if (act == "analyze")
        {
            ValidateCostingInputs(
                method,
                ref templatePath,
                lotSize,
                totalQuantity,
                stockType,
                customCostOverride,
                markupPercent,
                markupType,
                shopRate,
                moldCost,
                cycleTimeSec,
                percentInfill);
        }

        var env = ProbeCostingEnvironment();
        if (!hasInterop || !env.RuntimeInstalled)
        {
            if (requireAddIn)
            {
                EnsureCostingInterop();
                RequireCostingAddInReady(document);
            }

            return act == "status"
                ? CostingStatusNativeCore(document, bodyName, env)
                : CostingAnalyzeNativeCore(
                    document,
                    method,
                    templatePath,
                    materialClass,
                    materialName,
                    lotSize,
                    totalQuantity,
                    stockType,
                    bodyName,
                    customCostOverride,
                    markupPercent,
                    markupType,
                    shopRate,
                    moldCost,
                    cycleTimeSec,
                    percentInfill,
                    env,
                    fallbackReason: hasInterop
                        ? $"本机未安装 SOLIDWORKS Costing 运行时插件（MSI SolidWorksCosting={env.MsiFeatureState}），已启用内置 B-rep 几何成本计算引擎。"
                        : "未加载 SolidWorks.Interop.sldcostingapi.dll，已启用内置 B-rep 几何成本计算引擎。");
        }

        if (act == "status")
        {
            var docForStatus = Document(document, active: true);
            if (docForStatus.GetType() != (int)swDocumentTypes_e.swDocPART && !requireAddIn)
                return CostingStatusNativeCore(document, bodyName, env);

            try
            {
                return CostingStatusCore(document, bodyName);
            }
            catch (Exception ex) when (!requireAddIn && ex is not ArgumentException)
            {
                return CostingStatusNativeCore(document, bodyName, env, ex.Message);
            }
        }

        var docForAnalyze = Document(document, active: true);
        if (docForAnalyze.GetType() != (int)swDocumentTypes_e.swDocPART && !requireAddIn)
        {
            return CostingAnalyzeNativeCore(
                document,
                method,
                templatePath,
                materialClass,
                materialName,
                lotSize,
                totalQuantity,
                stockType,
                bodyName,
                customCostOverride,
                markupPercent,
                markupType,
                shopRate,
                moldCost,
                cycleTimeSec,
                percentInfill,
                env,
                fallbackReason: "SOLIDWORKS Costing 原生插件仅支持零件文档（swDocPART），当前为装配体，已自动启用内置 B-rep 成本计算引擎。");
        }

        try
        {
            return CostingAnalyzeCore(
                document,
                method,
                templatePath,
                materialClass,
                materialName,
                lotSize,
                totalQuantity,
                stockType,
                bodyName,
                customCostOverride,
                markupPercent,
                markupType,
                shopRate,
                moldCost,
                cycleTimeSec,
                percentInfill);
        }
        catch (Exception ex) when (!requireAddIn && IsCostingAddInFallbackEligible(ex))
        {
            return CostingAnalyzeNativeCore(
                document,
                method,
                templatePath,
                materialClass,
                materialName,
                lotSize,
                totalQuantity,
                stockType,
                bodyName,
                customCostOverride,
                markupPercent,
                markupType,
                shopRate,
                moldCost,
                cycleTimeSec,
                percentInfill,
                env,
                fallbackReason: $"SOLIDWORKS Costing 原生插件运行受限（{ex.Message}），已自动回退到内置 B-rep 成本计算引擎。");
        }
    }

    static bool IsCostingAddInFallbackEligible(Exception ex)
    {
        if (ex is ArgumentException) return false;
        string msg = ex.Message ?? "";
        if (msg.Contains("不包含任何可供 Costing 核算的实体", StringComparison.Ordinal)) return false;
        if (msg.Contains("customCostOverride 时，必须通过 bodyName", StringComparison.Ordinal)) return false;
        return ex is InvalidOperationException or COMException;
    }

    void EnsureCostingInterop()
    {
        if (!catalog.Interfaces.ContainsKey("ICostManager"))
            throw new InvalidOperationException("未加载 SolidWorks.Interop.sldcostingapi.dll；请确认本机已安装 SOLIDWORKS Costing 接口库。");
    }

    static void ValidateCostingInputs(
        string method,
        ref string? templatePath,
        int? lotSize,
        int? totalQuantity,
        string? stockType,
        double? customCostOverride,
        double? markupPercent,
        string markupType,
        double? shopRate,
        double? moldCost,
        double? cycleTimeSec,
        double? percentInfill)
    {
        _ = NormalizeCostingMethodKey(method);
        _ = NormalizeCostingMarkupKey(markupType);

        if (!string.IsNullOrWhiteSpace(stockType))
            _ = NormalizeCostingStockKey(stockType);

        if (!string.IsNullOrWhiteSpace(templatePath))
        {
            templatePath = Absolute(templatePath);
            string ext = Path.GetExtension(templatePath).ToLowerInvariant();
            if (ext is not (".sldctm" or ".sldcts" or ".sldctc"))
                throw new ArgumentException($"不支持的 Costing 模板扩展名 \"{ext}\"；支持 .sldctm（机加工/注塑/铸造/3D打印）、.sldcts（钣金）、.sldctc（多实体/焊件结构）。");
            Need(File.Exists(templatePath), $"指定的 Costing 模板文件不存在：{templatePath}");
        }

        if (lotSize.HasValue && lotSize.Value <= 0)
            throw new ArgumentException("lotSize 必须大于 0。");
        if (totalQuantity.HasValue && totalQuantity.Value <= 0)
            throw new ArgumentException("totalQuantity 必须大于 0。");
        if (lotSize.HasValue && totalQuantity.HasValue && lotSize.Value > totalQuantity.Value)
            throw new ArgumentException("lotSize 不能大于 totalQuantity。");
        if (customCostOverride.HasValue && (!double.IsFinite(customCostOverride.Value) || customCostOverride.Value < 0))
            throw new ArgumentException("customCostOverride 必须是大于等于 0 的有限数。");
        if (markupPercent.HasValue && (!double.IsFinite(markupPercent.Value) || markupPercent.Value < -100 || markupPercent.Value > 10000))
            throw new ArgumentException("markupPercent 范围必须在 [-100, 10000] 之间。");
        if (shopRate.HasValue && (!double.IsFinite(shopRate.Value) || shopRate.Value < 0))
            throw new ArgumentException("shopRate 必须是大于等于 0 的有限数。");
        if (moldCost.HasValue && (!double.IsFinite(moldCost.Value) || moldCost.Value < 0))
            throw new ArgumentException("moldCost 必须是大于等于 0 的有限数。");
        if (cycleTimeSec.HasValue && (!double.IsFinite(cycleTimeSec.Value) || cycleTimeSec.Value <= 0))
            throw new ArgumentException("cycleTimeSec 必须大于 0。");
        if (percentInfill.HasValue && (!double.IsFinite(percentInfill.Value) || percentInfill.Value <= 0 || percentInfill.Value > 100))
            throw new ArgumentException("percentInfill 范围必须在 (0, 100] 之间。");
    }

    static string NormalizeCostingMethodKey(string? method)
    {
        string key = (method ?? "auto").Trim().ToLowerInvariant();
        return key switch
        {
            "" or "auto" => "auto",
            "machining" or "machine" => "machining",
            "machined_plate" or "plate" => "machined_plate",
            "sheet_metal" or "sheetmetal" => "sheet_metal",
            "plastic" or "injection" or "injection_molding" => "plastic",
            "casting" or "cast" => "casting",
            "printing_3d" or "3d_printing" or "3d_print" or "3dprinting" or "3dprint" or "additive" => "printing_3d",
            "structural" or "weldment" => "structural",
            _ => throw new ArgumentException($"不支持的制造工艺 method=\"{method}\"；支持 auto/machining/machined_plate/sheet_metal/plastic/casting/printing_3d/3d_print/structural/weldment。")
        };
    }

    static string NormalizeCostingMarkupKey(string? markupType)
    {
        string key = (markupType ?? "total").Trim().ToLowerInvariant();
        return key switch
        {
            "" or "total" or "total_cost" => "total",
            "material" or "material_cost" => "material",
            "none" => "none",
            _ => throw new ArgumentException($"不支持的 markupType=\"{markupType}\"；支持 total/material/none。")
        };
    }

    static string NormalizeCostingStockKey(string stockType)
    {
        string key = stockType.Trim().ToLowerInvariant();
        return key switch
        {
            "block" or "billet" => "block",
            "plate" => "plate",
            "cylinder" or "rod" or "bar" => "cylinder",
            "custom" => "custom",
            "bounding_box" or "boundingbox" => "bounding_box",
            "flat_pattern" or "flatpattern" => "flat_pattern",
            "custom_size" or "customsize" => "custom_size",
            "custom_area" or "customarea" => "custom_area",
            _ => throw new ArgumentException($"不支持的 stockType=\"{stockType}\"；机加工支持 block/plate/cylinder/custom，钣金支持 bounding_box/flat_pattern/custom_size/custom_area。")
        };
    }

    sealed record CostingEnvProbe(
        string SwInstallDir,
        string InteropDllPath,
        bool InteropDllExists,
        string AddInDllPath,
        bool AddInDllExists,
        string ApiRuntimeDllPath,
        bool ApiRuntimeDllExists,
        string BridgeDllPath,
        bool BridgeDllExists,
        bool RuntimeInstalled,
        string MsiFeatureState,
        string ExpectedTemplateDirectory);

    sealed record CostingTemplateEntry(
        string Path,
        string FileName,
        string Extension,
        string Category,
        string UnitSystem,
        bool IsTutorial,
        string Source);

    static CostingEnvProbe ProbeCostingEnvironment()
    {
        string swDir = ResolveCostingSwDir();
        string interopDll = Path.Combine(swDir, "api", "redist", "SolidWorks.Interop.sldcostingapi.dll");
        string addInDll = Path.Combine(swDir, "sldCostingAddinu.dll");
        string apiDll = Path.Combine(swDir, "sldcostingapiu.dll");
        string bridgeDll = Path.Combine(swDir, "sldCostingAppBridgeU.dll");

        bool addInExists = File.Exists(addInDll);
        bool apiExists = File.Exists(apiDll);
        bool bridgeExists = File.Exists(bridgeDll);
        bool runtimeInstalled = addInExists && apiExists;
        string msiState = QueryCostingMsiFeatureState(runtimeInstalled);

        string commonData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData);
        string expectedTplDir = Path.Combine(commonData, "SOLIDWORKS", SwCompatibility.Profile.DataFolder, "lang", "chinese-simplified", "Costing templates");
        string enTplDir = Path.Combine(commonData, "SOLIDWORKS", SwCompatibility.Profile.DataFolder, "lang", "english", "Costing templates");
        if (!Directory.Exists(expectedTplDir) && Directory.Exists(enTplDir))
            expectedTplDir = enTplDir;

        return new CostingEnvProbe(
            swDir,
            interopDll,
            File.Exists(interopDll),
            addInDll,
            addInExists,
            apiDll,
            apiExists,
            bridgeDll,
            bridgeExists,
            runtimeInstalled,
            msiState,
            expectedTplDir);
    }

    static string QueryCostingMsiFeatureState(bool runtimeInstalled)
    {
        try
        {
            foreach (var prod in EnumerateInstalledSwMainProductCodes().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                int state = MsiQueryFeatureStateW(prod, "SolidWorksCosting");
                if (state is 3 or 4) return "installed_local";
                if (state == 2) return "absent";
                if (state == 1) return "advertised";
            }
        }
        catch { }
        return runtimeInstalled ? "installed" : "absent_or_unknown";
    }

    static IEnumerable<string> EnumerateInstalledSwMainProductCodes()
    {
        var results = new List<string>();
        string targetPrefix = $"SOLIDWORKS {SwCompatibility.Profile.Year}";
        try
        {
            using var uninstall = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall == null) return results;
            foreach (var subName in uninstall.GetSubKeyNames())
            {
                if (!subName.StartsWith('{') || !subName.EndsWith('}')) continue;
                using var sub = uninstall.OpenSubKey(subName);
                var displayName = sub?.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(displayName)) continue;
                if (displayName.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Resources", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("PDM", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Visualize", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Composer", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Inspection", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Flow", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Plastics", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("CAM", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("eDrawings", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("File Utilities", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(subName);
                }
            }
        }
        catch { }
        return results;
    }

    static string ResolveCostingSwDir() => SwCompatibility.InstallDir;

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    static extern int MsiQueryFeatureStateW(string szProduct, string szFeature);

    [MethodImpl(MethodImplOptions.NoInlining)]
    object CostingTemplatesCore(string? document)
    {
        var env = ProbeCostingEnvironment();
        ICostManager? costMgr = null;
        if (env.RuntimeInstalled && !string.IsNullOrWhiteSpace(document) && !string.Equals(document, "session", StringComparison.OrdinalIgnoreCase) && app != null)
        {
            try
            {
                var doc = Document(document, active: true);
                if (doc.GetType() == (int)swDocumentTypes_e.swDocPART)
                    (costMgr, _) = EnsureCostingManager(doc, document);
            }
            catch { }
        }

        var (searchedDirs, templates) = DiscoverCostingTemplates(env, costMgr);
        return BuildCostingTemplatesPayload(env, searchedDirs, templates, interopLoaded: catalog.Interfaces.ContainsKey("ICostManager"));
    }

    object CostingTemplatesNoInterop()
    {
        var env = ProbeCostingEnvironment();
        var (searchedDirs, templates) = DiscoverCostingTemplatesOnDisk(env);
        return BuildCostingTemplatesPayload(env, searchedDirs, templates, interopLoaded: false);
    }

    static object BuildCostingTemplatesPayload(
        CostingEnvProbe env,
        List<object> searchedDirs,
        List<CostingTemplateEntry> templates,
        bool interopLoaded)
    {
        string? defaultMachining = PickDefaultCostingTemplate(templates, "machining");
        string? defaultSheetMetal = PickDefaultCostingTemplate(templates, "sheet_metal");
        string? defaultMultibody = PickDefaultCostingTemplate(templates, "multibody_structural");

        string? diagnostic = null;
        if (!env.RuntimeInstalled)
        {
            diagnostic = $"本机{(interopLoaded ? "已加载 SolidWorks.Interop.sldcostingapi.dll 接口元数据，但" : "")}尚未安装 SOLIDWORKS Costing 运行时组件（MSI 特性 SolidWorksCosting 状态：{env.MsiFeatureState}，缺失 {env.AddInDllPath} 与 {env.ApiRuntimeDllPath}），因此本机磁盘暂无自带 .sldctm/.sldcts/.sldctc 模板文件。默认 requireAddIn=false 时将使用内置 B-rep 几何成本计算引擎（engine=\"brep_costing\"）。";
        }
        else if (templates.Count == 0)
        {
            diagnostic = "本机已检测到 SOLIDWORKS Costing 运行时 DLL，但在标准模板目录中未找到 .sldctm/.sldcts/.sldctc 模板文件；调用 action=analyze 时可通过 templatePath 显式传入模板绝对路径，或以 requireAddIn=false 使用内置 B-rep 引擎。";
        }

        return new
        {
            action = "templates",
            engine = env.RuntimeInstalled && interopLoaded ? "costing_addin" : "brep_costing",
            nativeEngine = "brep_costing",
            nativeFallbackAvailable = true,
            interopLoaded,
            runtimeInstalled = env.RuntimeInstalled,
            msiFeatureState = env.MsiFeatureState,
            swInstallDir = env.SwInstallDir,
            addInDllPath = env.AddInDllPath,
            addInDllExists = env.AddInDllExists,
            apiRuntimeDllPath = env.ApiRuntimeDllPath,
            apiRuntimeDllExists = env.ApiRuntimeDllExists,
            searchedDirectories = searchedDirs,
            expectedStandardTemplateNames = new
            {
                machiningMetric = "machiningtemplate_default(metric).sldctm",
                machiningEnglish = "machiningtemplate_default(englishstandard).sldctm",
                sheetMetalMetric = "sheetmetaltemplate_default(metric).sldcts",
                sheetMetalEnglish = "sheetmetaltemplate_default(englishstandard).sldcts",
                multibodyStructuralMetric = "multibodytemplate_default(metric).sldctc",
                multibodyStructuralEnglish = "multibodytemplate_default(englishstandard).sldctc"
            },
            defaults = new
            {
                machining = defaultMachining,
                sheetMetal = defaultSheetMetal,
                multibodyStructural = defaultMultibody
            },
            templateCount = templates.Count,
            byCategory = new
            {
                machining = templates.Where(t => t.Category == "machining").Select(t => t.Path).ToArray(),
                sheetMetal = templates.Where(t => t.Category == "sheet_metal").Select(t => t.Path).ToArray(),
                multibodyStructural = templates.Where(t => t.Category == "multibody_structural").Select(t => t.Path).ToArray()
            },
            templates,
            diagnostic
        };
    }

    (List<object> searchedDirs, List<CostingTemplateEntry> templates) DiscoverCostingTemplatesOnDisk(CostingEnvProbe env)
        => DiscoverCostingTemplatesDiskCore(env, out _, out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    (List<object> searchedDirs, List<CostingTemplateEntry> templates) DiscoverCostingTemplates(CostingEnvProbe env, ICostManager? costMgr)
    {
        var (searchedReport, templates) = DiscoverCostingTemplatesDiskCore(env, out var seenFiles, out var addTemplateFile);

        if (costMgr != null)
        {
            foreach (var ct in new[]
            {
                swcCostingType_e.swcCostingType_Machining,
                swcCostingType_e.swcCostingType_SheetMetal,
                swcCostingType_e.swcCostingType_Common,
                swcCostingType_e.swcCostingType_Structural
            })
            {
                try
                {
                    if (costMgr.GetTemplatePathnames((int)ct) is Array arr)
                    {
                        foreach (var item in arr)
                        {
                            if (item is string p && !string.IsNullOrWhiteSpace(p))
                                addTemplateFile(p, $"ICostManager.{ct}");
                        }
                    }
                }
                catch { }
            }
        }

        return (searchedReport, templates);
    }

    (List<object> searchedDirs, List<CostingTemplateEntry> templates) DiscoverCostingTemplatesDiskCore(
        CostingEnvProbe env,
        out HashSet<string> seenFilesOut,
        out Action<string, string> addTemplateFileOut)
    {
        var candidateDirs = new List<(string Path, string Source)>();
        void AddCandidate(string? raw, string source)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var seg in raw.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    if (Path.IsPathFullyQualified(seg))
                        candidateDirs.Add((Path.GetFullPath(seg), source));
                }
                catch { }
            }
        }

        if (app != null)
        {
            try
            {
                string? swPref = app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsCostingTemplates);
                AddCandidate(swPref, "swUserPreference_CostingTemplates");
            }
            catch { }
        }

        string targetDataFolder = SwCompatibility.Profile.DataFolder;
        try
        {
            using var swRoot = Registry.CurrentUser.OpenSubKey(@"Software\SolidWorks");
            if (swRoot != null)
            {
                foreach (var subName in swRoot.GetSubKeyNames()
                    .Where(n => n.StartsWith("SOLIDWORKS 20", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => string.Equals(n, targetDataFolder, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenByDescending(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    using var extRef = swRoot.OpenSubKey($@"{subName}\ExtReferences");
                    if (extRef == null) continue;
                    AddCandidate(extRef.GetValue("Costing templates Folders") as string, $"HKCU:{subName}\\Costing templates Folders");
                    AddCandidate(extRef.GetValue("Costing template Folders") as string, $"HKCU:{subName}\\Costing template Folders");
                }
            }
        }
        catch { }

        string commonData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData);
        string swCommonRoot = Path.Combine(commonData, "SOLIDWORKS");
        if (Directory.Exists(swCommonRoot))
        {
            try
            {
                foreach (var verDir in Directory.GetDirectories(swCommonRoot, "SOLIDWORKS 20*")
                    .OrderBy(d => string.Equals(Path.GetFileName(d), targetDataFolder, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    AddCandidate(Path.Combine(verDir, "lang", "chinese-simplified", "Costing templates"), "ProgramData_zhCN");
                    AddCandidate(Path.Combine(verDir, "lang", "english", "Costing templates"), "ProgramData_en");
                    string langDir = Path.Combine(verDir, "lang");
                    if (Directory.Exists(langDir))
                    {
                        foreach (var l in Directory.GetDirectories(langDir))
                            AddCandidate(Path.Combine(l, "Costing templates"), "ProgramData_lang");
                    }
                }
            }
            catch { }
        }

        AddCandidate(Path.Combine(env.SwInstallDir, "lang", "chinese-simplified", "Costing templates"), "SwInstallDir_zhCN");
        AddCandidate(Path.Combine(env.SwInstallDir, "lang", "english", "Costing templates"), "SwInstallDir_en");
        AddCandidate(Path.Combine(env.SwInstallDir, "lang", "chinese-simplified"), "SwInstallDir_lang_zhCN");
        AddCandidate(Path.Combine(env.SwInstallDir, "lang", "english"), "SwInstallDir_lang_en");

        string pubDocs = System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonDocuments);
        string pubSwRoot = Path.Combine(pubDocs, "SOLIDWORKS");
        if (Directory.Exists(pubSwRoot))
        {
            try
            {
                foreach (var verDir in Directory.GetDirectories(pubSwRoot, "SOLIDWORKS 20*")
                    .OrderBy(d => string.Equals(Path.GetFileName(d), targetDataFolder, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    AddCandidate(Path.Combine(verDir, "samples", "tutorial", "costing"), "PublicDocs_tutorial");
                }
            }
            catch { }
        }

        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var searchedReport = new List<object>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var templates = new List<CostingTemplateEntry>();
        seenFilesOut = seenFiles;

        void AddTemplateFile(string filePath, string source)
        {
            string full;
            try { full = Path.GetFullPath(filePath); }
            catch { return; }
            if (!File.Exists(full) || !seenFiles.Add(full)) return;

            string ext = Path.GetExtension(full).ToLowerInvariant();
            string? category = ext switch
            {
                ".sldctm" => "machining",
                ".sldcts" => "sheet_metal",
                ".sldctc" => "multibody_structural",
                _ => null
            };
            if (category == null) return;

            string fileName = Path.GetFileName(full);
            string lower = fileName.ToLowerInvariant();
            string unitSys = lower.Contains("metric") ? "metric"
                : (lower.Contains("english") || lower.Contains("inch")) ? "english"
                : "unknown";
            bool isTutorial = lower.Contains("tutorial") || full.Contains("tutorial", StringComparison.OrdinalIgnoreCase);
            templates.Add(new CostingTemplateEntry(full, fileName, ext, category, unitSys, isTutorial, source));
        }

        addTemplateFileOut = AddTemplateFile;

        foreach (var (dir, source) in candidateDirs)
        {
            if (!seenDirs.Add(dir)) continue;
            bool exists = Directory.Exists(dir);
            searchedReport.Add(new { path = dir, source, exists });
            if (!exists) continue;

            bool recurse = dir.EndsWith("Costing templates", StringComparison.OrdinalIgnoreCase)
                || dir.EndsWith("costing", StringComparison.OrdinalIgnoreCase);
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = recurse,
                MaxRecursionDepth = 2
            };
            foreach (var pattern in new[] { "*.sldctm", "*.sldcts", "*.sldctc" })
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, pattern, opts))
                        AddTemplateFile(f, source);
                }
                catch { }
            }
        }

        return (searchedReport, templates);
    }

    static string? PickDefaultCostingTemplate(IReadOnlyList<CostingTemplateEntry> templates, string category)
    {
        return templates
            .Where(t => t.Category == category)
            .OrderBy(t => t.IsTutorial ? 1 : 0)
            .ThenBy(t => t.UnitSystem == "metric" ? 0 : t.UnitSystem == "unknown" ? 1 : 2)
            .ThenBy(t => t.FileName.Contains("default", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(t => t.Path.Contains("chinese-simplified", StringComparison.OrdinalIgnoreCase) ? 0
                : t.Path.Contains("english", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .Select(t => t.Path)
            .FirstOrDefault();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void RequireCostingAddInReady(string documentId)
    {
        var docStrict = Document(documentId, active: true);
        _ = EnsureCostingManager(docStrict, documentId);
    }

    const string FallbackCosting2026Clsid = "{C306A4E5-6CAB-4401-A6D1-76C48BA8987C}";

    static string ResolveCostingClsid() =>
        SwCompatibility.RegisteredClass($"swcCostingAddin.SwcAddin.{SwCompatibility.BuildMajor}")?.ToUpperInvariant()
        ?? SwCompatibility.RegisteredClass("swcCostingAddin.SwcAddin")?.ToUpperInvariant()
        ?? FallbackCosting2026Clsid;

    [MethodImpl(MethodImplOptions.NoInlining)]
    (ICostManager costMgr, ICostPart costPart) EnsureCostingManager(IModelDoc2 doc, string documentId)
    {
        int docType = doc.GetType();
        Need(docType == (int)swDocumentTypes_e.swDocPART,
            "SOLIDWORKS Costing API（sldcostingapi）仅支持单实体或多实体零件文档（swDocPART），不支持装配体或工程图。");

        var env = ProbeCostingEnvironment();
        if (!env.RuntimeInstalled)
        {
            throw new InvalidOperationException(
                $"本机未安装 SOLIDWORKS Costing 运行时插件组件（MSI 特性 SolidWorksCosting 状态：{env.MsiFeatureState}），缺失运行库 \"{env.AddInDllPath}\" 及本地默认成本模板目录（\"{env.ExpectedTemplateDirectory}\"）。" +
                "SolidWorks.Interop.sldcostingapi.dll 元数据已加载，但无法实例化运行期 ICostManager；请在 SOLIDWORKS 安装管理程序中勾选安装 SolidWorksCosting 特性后重试。");
        }

        var costMgr = doc.Extension.GetCostingManager() as ICostManager;
        if (costMgr == null)
        {
            int loadErr = LoadOptionalAddIn(ResolveCostingClsid(), env.AddInDllPath);
            Need(loadErr is 0 or 2, $"加载 SOLIDWORKS Costing 插件失败（错误码 {loadErr}，路径：{env.AddInDllPath}）；请检查安装完整性与 Professional/Premium 许可状态。");
            if (!App.Visible) App.Visible = true;
            if (!Same(doc, App.ActiveDoc)) Activate(documentId);
            costMgr = doc.Extension.GetCostingManager() as ICostManager;
        }

        Need(costMgr != null, "IModelDocExtension.GetCostingManager() 返回空对象；请确认当前 SOLIDWORKS 许可支持 Costing 且目标零件文档已激活并包含有效几何体。");
        costMgr!.WaitForUIUpdate();

        var costPart = costMgr.CostingModel as ICostPart
            ?? throw new InvalidOperationException("ICostManager.CostingModel 未返回有效的 ICostPart 对象；请确认目标零件至少包含一个有效实体（Body）。");

        return (costMgr, costPart);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object CostingStatusCore(string documentId, string? bodyName)
    {
        var doc = Document(documentId, active: true);
        var (costMgr, costPart) = EnsureCostingManager(doc, documentId);
        var bodies = CollectCostBodies(costPart);

        ICostBody? targetBody = null;
        if (!string.IsNullOrWhiteSpace(bodyName))
            targetBody = FindCostBody(bodies, bodyName);
        else if (bodies.Count == 1)
            targetBody = bodies[0];
        else if (costPart.ActiveBody is ICostBody activeBody)
            targetBody = activeBody;

        var analysis = (targetBody != null ? SafeGetBodyAnalysis(targetBody) : null)
            ?? SafeGetPartAnalysis(costPart);

        if (analysis == null)
        {
            return new
            {
                action = "status",
                hasAnalysis = false,
                costManager = Pack(costMgr, documentId),
                costPart = Pack(costPart, documentId),
                bodyCount = bodies.Count,
                bodies = bodies.Select(b => DescribeCostBodySummary(costPart, b, documentId)).ToArray(),
                defaults = ReadCostingDefaultsSummary(costMgr.CostingDefaults as ICostingDefaults)
            };
        }

        return ReadCostingReport(
            "status",
            documentId,
            costMgr,
            costPart,
            bodies,
            analysis,
            targetBody,
            usedTemplatePath: null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object CostingAnalyzeCore(
        string documentId,
        string method,
        string? templatePath,
        string? materialClass,
        string? materialName,
        int? lotSize,
        int? totalQuantity,
        string? stockType,
        string? bodyName,
        double? customCostOverride,
        double? markupPercent,
        string markupType,
        double? shopRate,
        double? moldCost,
        double? cycleTimeSec,
        double? percentInfill)
    {
        var doc = Document(documentId, active: true);
        var (costMgr, costPart) = EnsureCostingManager(doc, documentId);
        var bodies = CollectCostBodies(costPart);
        Need(bodies.Count > 0, "当前零件不包含任何可供 Costing 核算的实体（Body）；请先创建拉伸/旋转/钣金实体。");

        string methodKey = NormalizeCostingMethodKey(method);
        ICostBody? targetBody = null;
        if (!string.IsNullOrWhiteSpace(bodyName))
        {
            targetBody = FindCostBody(bodies, bodyName);
            costPart.ActivateBody(targetBody.GetName(), out int actErr);
            Need(actErr == (int)swcActivateBodyResult_e.swcActivateBodyResult_Success,
                $"激活实体 \"{targetBody.GetName()}\" 失败：{CostingEnumLabel<swcActivateBodyResult_e>(actErr)}。");
            costMgr.WaitForUIUpdate();
        }
        else if (bodies.Count == 1)
        {
            targetBody = bodies[0];
        }

        if (customCostOverride.HasValue)
        {
            Need(targetBody != null, "多实体零件使用 customCostOverride 时，必须通过 bodyName 指定目标实体名称。");
            targetBody!.AssignCustomCost(customCostOverride.Value);
            costMgr.WaitForUIUpdate();
        }

        swcMethodType_e? resolvedMethod = ResolveEffectiveMethod(methodKey, targetBody);
        string requiredCategory = DetermineTemplateCategory(bodies.Count, targetBody, resolvedMethod);

        string? resolvedTemplate = templatePath;
        if (string.IsNullOrWhiteSpace(resolvedTemplate))
        {
            var env = ProbeCostingEnvironment();
            var (_, discovered) = DiscoverCostingTemplates(env, costMgr);
            resolvedTemplate = PickDefaultCostingTemplate(discovered, requiredCategory);

            if (string.IsNullOrWhiteSpace(resolvedTemplate) && costMgr.CostingDefaults is ICostingDefaults defs)
            {
                int ctCode = requiredCategory switch
                {
                    "sheet_metal" => (int)swcCostingType_e.swcCostingType_SheetMetal,
                    "multibody_structural" => (int)swcCostingType_e.swcCostingType_Common,
                    _ => (int)swcCostingType_e.swcCostingType_Machining
                };
                try
                {
                    string defName = defs.GetTemplateName(ctCode);
                    if (!string.IsNullOrWhiteSpace(defName) && Path.IsPathFullyQualified(defName) && File.Exists(defName))
                        resolvedTemplate = Path.GetFullPath(defName);
                }
                catch { }
            }
        }

        Need(!string.IsNullOrWhiteSpace(resolvedTemplate) && File.Exists(resolvedTemplate),
            $"未找到适用于类别 \"{requiredCategory}\" 的 Costing 模板文件；请通过 templatePath 参数指定有效的 .sldctm/.sldcts/.sldctc 绝对路径。");

        if (targetBody != null && resolvedMethod.HasValue && !customCostOverride.HasValue)
        {
            string targetName = targetBody.GetName() ?? "";
            ICostBody? switched = null;
            if (!string.IsNullOrEmpty(targetName))
            {
                try { switched = costPart.SetCostingMethod(targetName, (int)resolvedMethod.Value); }
                catch { }
            }
            if (switched == null && bodies.Count == 1)
            {
                try { switched = costPart.SetCostingMethod("", (int)resolvedMethod.Value); }
                catch { }
            }
            if (switched != null) targetBody = switched;
            costMgr.WaitForUIUpdate();
        }

        ICostAnalysis? analysis = null;
        if (bodies.Count > 1 && targetBody == null)
        {
            analysis = costPart.CreateCostAnalysis(resolvedTemplate!);
        }
        else if (targetBody != null)
        {
            try { analysis = targetBody.CreateCostAnalysis(resolvedTemplate!); }
            catch { }
            analysis ??= costPart.CreateCostAnalysis(resolvedTemplate!);
        }
        else
        {
            analysis = costPart.CreateCostAnalysis(resolvedTemplate!);
        }

        costMgr.WaitForUIUpdate();
        analysis ??= (targetBody != null ? SafeGetBodyAnalysis(targetBody) : null) ?? SafeGetPartAnalysis(costPart);
        Need(analysis != null, $"调用 CreateCostAnalysis(\"{resolvedTemplate}\") 未能生成有效 ICostAnalysis 实例。");

        ApplyLotAndQuantity(analysis!, lotSize, totalQuantity);

        if (markupPercent.HasValue)
        {
            analysis!.MarkUpType = NormalizeCostingMarkupKey(markupType) switch
            {
                "material" => (int)swcMarkUpType_e.swcMarkUpType_MaterialCost,
                "none" => (int)swcMarkUpType_e.swcMarkUpType_None,
                _ => (int)swcMarkUpType_e.swcMarkUpType_TotalCost
            };
            analysis.MarkUpPercent = markupPercent.Value;
        }

        ApplySpecificAnalysisSettings(
            analysis!,
            materialClass,
            materialName,
            stockType,
            shopRate,
            moldCost,
            cycleTimeSec,
            percentInfill);

        if (bodies.Count > 1)
        {
            if (costPart.UpdateCostForAllBodies() is Array errArr)
            {
                var nonZero = errArr.Cast<object?>()
                    .Select(x => Convert.ToInt32(x))
                    .Where(code => code != (int)swcUpdateCostError_e.swcUpdateCostError_None)
                    .Select(CostingEnumLabel<swcUpdateCostError_e>)
                    .ToArray();
                Need(nonZero.Length == 0, $"多实体成本更新返回错误：[{string.Join(", ", nonZero)}]。");
            }
        }

        costMgr.WaitForUIUpdate();
        bodies = CollectCostBodies(costPart);

        return ReadCostingReport(
            "analyze",
            documentId,
            costMgr,
            costPart,
            bodies,
            analysis!,
            targetBody,
            resolvedTemplate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ApplyLotAndQuantity(ICostAnalysis analysis, int? lotSize, int? totalQuantity)
    {
        if (!lotSize.HasValue && !totalQuantity.HasValue) return;

        int curLot = Math.Max(1, analysis.LotSize);
        int curTotal = Math.Max(curLot, analysis.TotalQuantity);
        int nextTotal = totalQuantity ?? Math.Max(curTotal, lotSize ?? curLot);
        int nextLot = lotSize ?? Math.Min(curLot, nextTotal);

        if (nextTotal >= curTotal)
        {
            analysis.TotalQuantity = nextTotal;
            analysis.LotSize = nextLot;
        }
        else
        {
            analysis.LotSize = Math.Min(curLot, nextLot);
            analysis.TotalQuantity = nextTotal;
            analysis.LotSize = nextLot;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ApplySpecificAnalysisSettings(
        ICostAnalysis analysis,
        string? materialClass,
        string? materialName,
        string? stockType,
        double? shopRate,
        double? moldCost,
        double? cycleTimeSec,
        double? percentInfill)
    {
        object? spec;
        try { spec = analysis.GetSpecificAnalysis(); }
        catch { spec = null; }
        if (spec == null) return;

        if (spec is ICostAnalysisMachining mach)
        {
            ApplyMaterialSelection(
                materialClass,
                materialName,
                () => SafeCostingStrings(mach.GetMaterialClasses),
                cls => SafeCostingStrings(() => mach.GetMaterials(cls)),
                () => mach.CurrentMaterialClass,
                cls => mach.CurrentMaterialClass = cls,
                mat => mach.CurrentMaterial = mat);

            if (!string.IsNullOrWhiteSpace(stockType))
            {
                string sk = NormalizeCostingStockKey(stockType);
                mach.CurrentStockType = sk switch
                {
                    "block" => (int)swcStockType_e.swcStockType_Block,
                    "plate" => (int)swcStockType_e.swcStockType_Plate,
                    "cylinder" => (int)swcStockType_e.swcStockType_Cylinder,
                    "custom" => (int)swcStockType_e.swcStockType_Custom,
                    _ => throw new ArgumentException($"机加工工艺不支持 stockType=\"{stockType}\"；支持 block/plate/cylinder/custom。")
                };
            }

            if (shopRate.HasValue)
            {
                mach.ShopRateApplied = true;
                mach.ShopRate = shopRate.Value;
            }
        }
        else if (spec is ICostAnalysisSheetMetal sm)
        {
            ApplyMaterialSelection(
                materialClass,
                materialName,
                () => SafeCostingStrings(sm.GetMaterialClasses),
                cls => SafeCostingStrings(() => sm.GetMaterials(cls)),
                () => sm.CurrentMaterialClass,
                cls => sm.CurrentMaterialClass = cls,
                mat => sm.CurrentMaterial = mat);

            if (!string.IsNullOrWhiteSpace(stockType))
            {
                string sk = NormalizeCostingStockKey(stockType);
                sm.BlankSizeType = sk switch
                {
                    "bounding_box" => (int)swcSheetMetalBlankSizeType_e.swcSheetMetalBlankSizeType_BoundingBox,
                    "flat_pattern" => (int)swcSheetMetalBlankSizeType_e.swcSheetMetalBlankSizeType_FlatPattern,
                    "custom_size" => (int)swcSheetMetalBlankSizeType_e.swcSheetMetalBlankSizeType_CustomSize,
                    "custom_area" => (int)swcSheetMetalBlankSizeType_e.swcSheetMetalBlankSizeType_CustomArea,
                    _ => throw new ArgumentException($"钣金工艺不支持 stockType=\"{stockType}\"；支持 bounding_box/flat_pattern/custom_size/custom_area。")
                };
            }
        }
        else if (spec is ICostAnalysisPlastic plastic)
        {
            ApplyMaterialSelection(
                materialClass,
                materialName,
                () => SafeCostingStrings(plastic.GetMaterialClasses),
                cls => SafeCostingStrings(() => plastic.GetMaterials(cls)),
                () => plastic.CurrentMaterialClass,
                cls => plastic.CurrentMaterialClass = cls,
                mat => plastic.CurrentMaterial = mat);

            if (moldCost.HasValue) plastic.MoldCost = moldCost.Value;
            if (cycleTimeSec.HasValue)
            {
                plastic.CalculationMethod = (int)swcMoldCalculationMethod_e.swcMoldCalculationMethod_CycleTime;
                plastic.CycleTime = cycleTimeSec.Value;
            }
            if (shopRate.HasValue)
            {
                plastic.ShopRateApplied = true;
                plastic.ShopRate = shopRate.Value;
            }
        }
        else if (spec is ICostAnalysisCasting casting)
        {
            ApplyMaterialSelection(
                materialClass,
                materialName,
                () => SafeCostingStrings(casting.GetMaterialClasses),
                cls => SafeCostingStrings(() => casting.GetMaterials(cls)),
                () => casting.CurrentMaterialClass,
                cls => casting.CurrentMaterialClass = cls,
                mat => casting.CurrentMaterial = mat);

            if (moldCost.HasValue) casting.MoldCost = moldCost.Value;
            if (cycleTimeSec.HasValue) casting.CycleTime = cycleTimeSec.Value;
            if (shopRate.HasValue)
            {
                casting.ShopRateApplied = true;
                casting.ShopRate = shopRate.Value;
            }
        }
        else if (spec is ICostAnalysis3dPrinting print3d)
        {
            ApplyMaterialSelection(
                materialClass,
                materialName,
                () => SafeCostingStrings(print3d.GetMaterialClasses),
                cls => SafeCostingStrings(() => print3d.GetMaterials(cls)),
                () => print3d.CurrentMaterialClass,
                cls => print3d.CurrentMaterialClass = cls,
                mat => print3d.CurrentMaterial = mat);

            if (percentInfill.HasValue) print3d.PercentInfill = percentInfill.Value;
            if (shopRate.HasValue)
            {
                print3d.ShopRateApplied = true;
                print3d.ShopRate = shopRate.Value;
            }
        }
        else if (spec is ICostAnalysisStructural structural)
        {
            ApplyMaterialSelection(
                materialClass,
                materialName,
                () => SafeCostingStrings(structural.GetMaterialClasses),
                cls => SafeCostingStrings(() => structural.GetMaterials(cls)),
                () => structural.CurrentMaterialClass,
                cls => structural.CurrentMaterialClass = cls,
                mat => structural.CurrentMaterial = mat);

            if (shopRate.HasValue)
            {
                structural.ShopRateApplied = true;
                structural.ShopRate = shopRate.Value;
            }
        }
    }

    static void ApplyMaterialSelection(
        string? requestedClass,
        string? requestedMaterial,
        Func<string[]> getClasses,
        Func<string, string[]> getMaterials,
        Func<string?> getCurrentClass,
        Action<string> setClass,
        Action<string> setMaterial)
    {
        if (!string.IsNullOrWhiteSpace(requestedClass))
        {
            var classes = getClasses();
            // SOLIDWORKS material databases and Costing templates use both spellings.
            // Match the exact class first; never substitute one alloy grade for another.
            string? alias = requestedClass.Trim().ToLowerInvariant() switch
            {
                "aluminum alloys" => "Aluminium Alloys",
                "aluminium alloys" => "Aluminum Alloys",
                _ => null
            };
            string targetClass = MatchTemplateName(requestedClass, classes)
                ?? classes.FirstOrDefault(c => string.Equals(c, alias, StringComparison.OrdinalIgnoreCase))
                ?? (classes.Length == 0
                    ? requestedClass.Trim()
                    : throw new ArgumentException($"Costing 模板中未找到材料类别 \"{requestedClass}\"；当前模板可用类别：[{string.Join(", ", classes)}]。"));
            setClass(targetClass);
        }

        if (!string.IsNullOrWhiteSpace(requestedMaterial))
        {
            string activeClass = getCurrentClass() ?? "";
            var materials = !string.IsNullOrWhiteSpace(activeClass) ? getMaterials(activeClass) : [];
            string? matchedMat = MatchTemplateName(requestedMaterial, materials);

            if (matchedMat == null && string.IsNullOrWhiteSpace(requestedClass))
            {
                foreach (var cls in getClasses())
                {
                    var matsInClass = getMaterials(cls);
                    matchedMat = MatchTemplateName(requestedMaterial, matsInClass);
                    if (matchedMat != null)
                    {
                        setClass(cls);
                        activeClass = cls;
                        materials = matsInClass;
                        break;
                    }
                }
            }

            if (matchedMat == null && materials.Length > 0)
            {
                throw new ArgumentException($"材料类别 \"{activeClass}\" 下未找到材料 \"{requestedMaterial}\"；可用材料：[{string.Join(", ", materials)}]。");
            }
            setMaterial(matchedMat ?? requestedMaterial.Trim());
        }
    }

    static string? MatchTemplateName(string query, string[] candidates)
    {
        string trimmed = query.Trim();
        return candidates.FirstOrDefault(c => string.Equals(c, trimmed, StringComparison.Ordinal))
            ?? candidates.FirstOrDefault(c => string.Equals(c, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(c => c.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
