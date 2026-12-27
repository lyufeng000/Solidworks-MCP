using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Xml.Linq;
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
            string[] candidateProducts =
            [
                "{DB2C3F1B-3025-4743-AAA8-1B5E20047E34}",
                .. EnumerateInstalledSwMainProductCodes()
            ];
            foreach (var prod in candidateProducts.Distinct(StringComparer.OrdinalIgnoreCase))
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
                if (displayName.StartsWith("SOLIDWORKS 20", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Resources", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("PDM", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Visualize", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Composer", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Inspection", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Flow", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("Plastics", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("CAM", StringComparison.OrdinalIgnoreCase)
                    && !displayName.Contains("eDrawings", StringComparison.OrdinalIgnoreCase))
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

        try
        {
            using var swRoot = Registry.CurrentUser.OpenSubKey(@"Software\SolidWorks");
            if (swRoot != null)
            {
                foreach (var subName in swRoot.GetSubKeyNames()
                    .Where(n => n.StartsWith("SOLIDWORKS 20", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase))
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
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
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
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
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
            int loadErr = App.LoadAddIn(env.AddInDllPath);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    object ReadCostingReport(
        string action,
        string documentId,
        ICostManager costMgr,
        ICostPart costPart,
        IReadOnlyList<ICostBody> bodies,
        ICostAnalysis analysis,
        ICostBody? targetBody,
        string? usedTemplatePath)
    {
        double materialCost = analysis.GetMaterialCost();
        double manufacturingCost = analysis.GetManufacturingCost();
        double setupCost = analysis.GetSetupCost();
        double totalCostToManufacture = analysis.GetTotalCostToManufacture();
        double totalCostToCharge = analysis.GetTotalCostToCharge();

        var featureTree = new List<CostingFeatureNode>();
        var flatFeatures = new List<CostingFeatureFlatItem>();
        var visited = new List<object>();

        ICostFeature? rootFeat = null;
        try { rootFeat = analysis.GetFirstCostFeature(); }
        catch { }

        while (rootFeat != null)
        {
            if (visited.Any(v => Same(v, rootFeat))) break;
            visited.Add(rootFeat);

            var node = ReadCostFeatureNode(rootFeat, documentId, parentName: null, depth: 0, visited, flatFeatures);
            featureTree.Add(node);

            try { rootFeat = rootFeat.GetNextFeature(); }
            catch { rootFeat = null; }
        }

        double customOperationsCost = SumCustomFeatureCosts(featureTree);
        double markupAdjustment = totalCostToCharge - totalCostToManufacture;
        double customCost = customOperationsCost + (Math.Abs(markupAdjustment) > 1e-9 ? markupAdjustment : 0.0);

        object? specificDetails = ReadSpecificAnalysisDetails(analysis, documentId);

        return new
        {
            engine = "costing_addin",
            action,
            hasAnalysis = true,
            costManager = Pack(costMgr, documentId),
            costPart = Pack(costPart, documentId),
            costAnalysis = Pack(analysis, documentId),
            targetBody = targetBody != null ? DescribeCostBodySummary(costPart, targetBody, documentId) : null,
            templatePath = usedTemplatePath,
            templateName = SafeGet(() => analysis.CostingTemplateName, ""),
            costingType = analysis.CostingType,
            costingTypeName = CostingEnumLabel<swcCostingType_e>(analysis.CostingType),
            currency = new
            {
                code = SafeGet(() => analysis.CurrencyCode, ""),
                name = SafeGet(() => analysis.CurrencyName, ""),
                separator = SafeGet(() => analysis.CurrencySeparator, ".")
            },
            units = new
            {
                unitSystem = CostingEnumLabel<swcUnitSystem_e>(analysis.UnitSystem),
                lengthUnit = analysis.LengthUnit == (int)swcLengthUnit_e.swcLengthUnit_mm ? "mm" : "inch",
                massUnit = analysis.MassUnit == (int)swcMassUnit_e.swcMassUnit_kg ? "kg" : "lb"
            },
            lotSize = analysis.LotSize,
            totalQuantity = analysis.TotalQuantity,
            markupType = CostingEnumLabel<swcMarkUpType_e>(analysis.MarkUpType),
            markupPercent = analysis.MarkUpPercent,
            costBreakdown = new
            {
                totalCostPerPart = totalCostToCharge,
                totalCostToManufacture,
                totalCostToCharge,
                materialCost,
                manufacturingCost,
                setupCost,
                customOperationsCost,
                markupAdjustment,
                customCost
            },
            totalCostPerPart = totalCostToCharge,
            totalCostToManufacture,
            totalCostToCharge,
            materialCost,
            manufacturingCost,
            setupCost,
            customCost,
            specificAnalysis = specificDetails,
            bodyCount = bodies.Count,
            bodies = bodies.Select(b => DescribeCostBodySummary(costPart, b, documentId)).ToArray(),
            featureCount = flatFeatures.Count,
            features = flatFeatures,
            featureTree
        };
    }

    sealed record CostingFeatureNode(
        string Name,
        string Description,
        int Type,
        string TypeName,
        string Category,
        bool IsFolder,
        bool IsSetup,
        bool IsCustom,
        bool IsOverridden,
        double CombinedCost,
        double CombinedTimeSec,
        int Depth,
        object? Handle,
        IReadOnlyList<CostingFeatureNode> SubFeatures);

    sealed record CostingFeatureFlatItem(
        string Name,
        string Description,
        int Type,
        string TypeName,
        string Category,
        bool IsSetup,
        bool IsCustom,
        bool IsOverridden,
        double Cost,
        double CombinedCost,
        double TimeSec,
        double CombinedTimeSec,
        string? ParentFolder,
        int Depth,
        int SubOperationCount,
        object? Handle);

    [MethodImpl(MethodImplOptions.NoInlining)]
    CostingFeatureNode ReadCostFeatureNode(
        ICostFeature feat,
        string documentId,
        string? parentName,
        int depth,
        List<object> visited,
        List<CostingFeatureFlatItem> flatFeatures)
    {
        string name = SafeGet(() => feat.Name, "") ?? "";
        string desc = SafeGet(() => feat.Description, "") ?? "";
        int ftype = SafeGet(feat.GetType, -1);
        string typeLabel = CostingEnumLabel<swcCostFeatureType_e>(ftype);
        bool isFolder = IsCostFeatureFolder(ftype);
        bool isSetup = SafeGet(() => feat.IsSetup, false) || IsSetupFeatureType(ftype);
        bool isCustom = IsCustomFeatureType(ftype);
        bool isOverridden = SafeGet(() => feat.IsOverridden, false);
        double cost = SafeGet(() => feat.CombinedCost, 0.0);
        double time = SafeGet(() => feat.CombinedTime, 0.0);
        object? handle = Pack(feat, documentId);

        var children = new List<CostingFeatureNode>();
        if (depth < 8)
        {
            ICostFeature? sub = null;
            try { sub = feat.GetFirstSubFeature(); }
            catch { }

            while (sub != null)
            {
                if (visited.Any(v => Same(v, sub))) break;
                visited.Add(sub);

                children.Add(ReadCostFeatureNode(sub, documentId, name, depth + 1, visited, flatFeatures));

                try { sub = sub.GetNextSubFeature(); }
                catch { sub = null; }
            }
        }

        string category = ClassifyCostFeatureCategory(ftype, isSetup, isCustom);
        if (!isFolder)
        {
            flatFeatures.Add(new CostingFeatureFlatItem(
                name,
                desc,
                ftype,
                typeLabel,
                category,
                isSetup,
                isCustom,
                isOverridden,
                cost,
                cost,
                time,
                time,
                parentName,
                depth,
                children.Count,
                handle));
        }

        return new CostingFeatureNode(
            name,
            desc,
            ftype,
            typeLabel,
            category,
            isFolder,
            isSetup,
            isCustom,
            isOverridden,
            cost,
            time,
            depth,
            handle,
            children);
    }

    static double SumCustomFeatureCosts(IReadOnlyList<CostingFeatureNode> nodes)
    {
        double sum = 0.0;
        foreach (var node in nodes)
        {
            if (node.IsCustom)
                sum += node.CombinedCost;
            else if (node.SubFeatures.Count > 0)
                sum += SumCustomFeatureCosts(node.SubFeatures);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsCostFeatureFolder(int ftype)
    {
        if (!Enum.IsDefined(typeof(swcCostFeatureType_e), ftype)) return false;
        var name = Enum.GetName(typeof(swcCostFeatureType_e), ftype) ?? "";
        return name.EndsWith("FolderType", StringComparison.Ordinal);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsSetupFeatureType(int ftype) => ftype is
        (int)swcCostFeatureType_e.swcSetupBodyFolderType or
        (int)swcCostFeatureType_e.swcMultiBodySetupCostItem or
        (int)swcCostFeatureType_e.swcSheetMetalSetupCostFolderType or
        (int)swcCostFeatureType_e.swcSheetMetalItemSetupCost or
        (int)swcCostFeatureType_e.swcMachiningLocalSetupCostItemType or
        (int)swcCostFeatureType_e.swcMachiningSetupCostFeatureItem or
        (int)swcCostFeatureType_e.swcMachiningSetupCostItemType or
        (int)swcCostFeatureType_e.swcMachiningSetupCostOperationItemType or
        (int)swcCostFeatureType_e.swcMachiningSetupCostFolderType or
        (int)swcCostFeatureType_e.swcMachineSetupCostSubFolderType or
        (int)swcCostFeatureType_e.swcMachineOperationSetupCostSubFolderType or
        (int)swcCostFeatureType_e.swcMachineCustomSetupCostSubFolderType or
        (int)swcCostFeatureType_e.swcMachineSetupCostItemType;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsCustomFeatureType(int ftype) => ftype is
        (int)swcCostFeatureType_e.swcCustomBodiesFolderType or
        (int)swcCostFeatureType_e.swcCustomOperationsFolderType or
        (int)swcCostFeatureType_e.swcCustomBodyItemType or
        (int)swcCostFeatureType_e.swcSheetMetalCustomOperationsFolderType or
        (int)swcCostFeatureType_e.swcSheetMetalItemCustomOperation or
        (int)swcCostFeatureType_e.swcMachiningItemCustomOperation or
        (int)swcCostFeatureType_e.swcMachiningCustomOperationFolderType or
        (int)swcCostFeatureType_e.swcMachineCustomSetupCostSubFolderType;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string ClassifyCostFeatureCategory(int ftype, bool isSetup, bool isCustom)
    {
        if (isCustom) return "custom";
        if (isSetup) return "setup";
        if (!Enum.IsDefined(typeof(swcCostFeatureType_e), ftype)) return "other";
        string n = Enum.GetName(typeof(swcCostFeatureType_e), ftype) ?? "";
        if (n.Contains("Hole", StringComparison.OrdinalIgnoreCase)) return "hole";
        if (n.Contains("Mill", StringComparison.OrdinalIgnoreCase) || n.Contains("Volume", StringComparison.OrdinalIgnoreCase)) return "milling";
        if (n.Contains("Turn", StringComparison.OrdinalIgnoreCase) || n.Contains("Groove", StringComparison.OrdinalIgnoreCase)) return "turning";
        if (n.Contains("Face", StringComparison.OrdinalIgnoreCase)) return "facing";
        if (n.Contains("Chamfer", StringComparison.OrdinalIgnoreCase) || n.Contains("Fillet", StringComparison.OrdinalIgnoreCase)) return "edge_break";
        if (n.Contains("Bend", StringComparison.OrdinalIgnoreCase)) return "bend";
        if (n.Contains("CutPath", StringComparison.OrdinalIgnoreCase) || n.Contains("Cutpath", StringComparison.OrdinalIgnoreCase)) return "cut_path";
        if (n.Contains("SheetMetal", StringComparison.OrdinalIgnoreCase)) return "sheet_metal";
        if (n.Contains("Weld", StringComparison.OrdinalIgnoreCase)) return "weld";
        if (n.Contains("Additive", StringComparison.OrdinalIgnoreCase)) return "additive_3d";
        if (n.Contains("NCA", StringComparison.OrdinalIgnoreCase) || n.Contains("NoCostAssigned", StringComparison.OrdinalIgnoreCase)) return "no_cost_assigned";
        return "manufacturing";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? ReadSpecificAnalysisDetails(ICostAnalysis analysis, string documentId)
    {
        object? spec;
        try { spec = analysis.GetSpecificAnalysis(); }
        catch { return null; }
        if (spec == null) return null;

        if (spec is ICostAnalysisMachining mach)
        {
            string curClass = SafeGet(() => mach.CurrentMaterialClass, "") ?? "";
            return new
            {
                kind = "machining",
                handle = Pack(mach, documentId),
                materialClass = curClass,
                materialName = SafeGet(() => mach.CurrentMaterial, "") ?? "",
                availableMaterialClasses = SafeCostingStrings(mach.GetMaterialClasses),
                stockType = SafeGet(() => mach.CurrentStockType, 0),
                stockTypeName = CostingEnumLabel<swcStockType_e>(SafeGet(() => mach.CurrentStockType, 0)),
                plateThickness = SafeGet(() => mach.CurrentPlateThickness, 0.0),
                blankSize = SafeDoubleArray(mach.BlankSize),
                minimumBlankSize = SafeDoubleArray(SafeGet(mach.GetMinimumBlankSize, null)),
                margins = SafeDoubleArray(mach.Margins),
                shopRateApplied = SafeGet(() => mach.ShopRateApplied, false),
                shopRate = SafeGet(() => mach.ShopRate, 0.0)
            };
        }

        if (spec is ICostAnalysisSheetMetal sm)
        {
            return new
            {
                kind = "sheet_metal",
                handle = Pack(sm, documentId),
                materialClass = SafeGet(() => sm.CurrentMaterialClass, "") ?? "",
                materialName = SafeGet(() => sm.CurrentMaterial, "") ?? "",
                availableMaterialClasses = SafeCostingStrings(sm.GetMaterialClasses),
                blankSizeType = SafeGet(() => sm.BlankSizeType, 0),
                blankSizeTypeName = CostingEnumLabel<swcSheetMetalBlankSizeType_e>(SafeGet(() => sm.BlankSizeType, 0)),
                thickness = SafeGet(() => sm.CurrentThickness, 0.0),
                modelThickness = SafeGet(sm.GetModelThickness, 0.0),
                blankAreaFromModel = SafeGet(() => sm.BlankAreaFromModel, 0.0),
                finalAreaFromModel = SafeGet(() => sm.FinalAreaFromModel, 0.0),
                weight = SafeGet(() => sm.Weight, 0.0),
                materialCostFromTemplate = SafeGet(() => sm.MaterialCostFromTemplate, 0.0)
            };
        }

        if (spec is ICostAnalysisPlastic plastic)
        {
            return new
            {
                kind = "plastic",
                handle = Pack(plastic, documentId),
                materialClass = SafeGet(() => plastic.CurrentMaterialClass, "") ?? "",
                materialName = SafeGet(() => plastic.CurrentMaterial, "") ?? "",
                availableMaterialClasses = SafeCostingStrings(plastic.GetMaterialClasses),
                calculationMethod = CostingEnumLabel<swcMoldCalculationMethod_e>(SafeGet(() => plastic.CalculationMethod, 0)),
                runnerSystem = CostingEnumLabel<swcRunnerSystem_e>(SafeGet(() => plastic.RunnerSystem, 0)),
                maxWallThickness = SafeGet(() => plastic.MaxWallThickness, 0.0),
                cycleTimeSec = SafeGet(() => plastic.CycleTime, 0.0),
                moldCost = SafeGet(() => plastic.MoldCost, 0.0),
                percentWasteMaterial = SafeGet(() => plastic.PercentWasteMaterial, 0.0),
                shopRateApplied = SafeGet(() => plastic.ShopRateApplied, false),
                shopRate = SafeGet(() => plastic.ShopRate, 0.0)
            };
        }

        if (spec is ICostAnalysisCasting casting)
        {
            return new
            {
                kind = "casting",
                handle = Pack(casting, documentId),
                materialClass = SafeGet(() => casting.CurrentMaterialClass, "") ?? "",
                materialName = SafeGet(() => casting.CurrentMaterial, "") ?? "",
                availableMaterialClasses = SafeCostingStrings(casting.GetMaterialClasses),
                cycleTimeSec = SafeGet(() => casting.CycleTime, 0.0),
                moldCost = SafeGet(() => casting.MoldCost, 0.0),
                percentWasteMaterial = SafeGet(() => casting.PercentWasteMaterial, 0.0),
                shopRateApplied = SafeGet(() => casting.ShopRateApplied, false),
                shopRate = SafeGet(() => casting.ShopRate, 0.0)
            };
        }

        if (spec is ICostAnalysis3dPrinting print3d)
        {
            return new
            {
                kind = "printing_3d",
                handle = Pack(print3d, documentId),
                materialClass = SafeGet(() => print3d.CurrentMaterialClass, "") ?? "",
                materialName = SafeGet(() => print3d.CurrentMaterial, "") ?? "",
                availableMaterialClasses = SafeCostingStrings(print3d.GetMaterialClasses),
                orientationPlane = CostingEnumLabel<swcPlane_e>(SafeGet(() => print3d.OrientationPlane, 0)),
                flipDirection = SafeGet(() => print3d.FlipDirection, false),
                percentInfill = SafeGet(() => print3d.PercentInfill, 0.0),
                wallThickness = SafeGet(() => print3d.WallThickness, 0.0),
                structuralMaterialCost = SafeGet(() => print3d.StructuralMaterialCost, 0.0),
                shopRateApplied = SafeGet(() => print3d.ShopRateApplied, false),
                shopRate = SafeGet(() => print3d.ShopRate, 0.0)
            };
        }

        if (spec is ICostAnalysisStructural structural)
        {
            return new
            {
                kind = "structural",
                handle = Pack(structural, documentId),
                materialClass = SafeGet(() => structural.CurrentMaterialClass, "") ?? "",
                materialName = SafeGet(() => structural.CurrentMaterial, "") ?? "",
                availableMaterialClasses = SafeCostingStrings(structural.GetMaterialClasses),
                costMethodType = CostingEnumLabel<swcStructuralStockCostType_e>(SafeGet(() => structural.CurrentCostMethodType, 0)),
                profileStandard = SafeGet(() => structural.CurrentProfileStandard, "") ?? "",
                profileType = SafeGet(() => structural.CurrentProfileType, "") ?? "",
                profileSize = SafeGet(() => structural.CurrentProfileSize, "") ?? "",
                stockUnitLength = SafeGet(() => structural.CurrentStockUnitLength, 0.0),
                shopRateApplied = SafeGet(() => structural.ShopRateApplied, false),
                shopRate = SafeGet(() => structural.ShopRate, 0.0)
            };
        }

        return new { kind = "unknown", handle = Pack(spec, documentId) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<ICostBody> CollectCostBodies(ICostPart costPart)
    {
        var list = new List<ICostBody>();
        try
        {
            if (costPart.GetBodies() is Array arr)
            {
                foreach (var item in arr)
                    if (item is ICostBody cb) list.Add(cb);
            }
        }
        catch { }
        if (list.Count == 0)
        {
            try { if (costPart.ActiveBody is ICostBody active) list.Add(active); }
            catch { }
        }
        return list;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static ICostBody FindCostBody(IReadOnlyList<ICostBody> bodies, string bodyName)
    {
        string target = bodyName.Trim();
        var found = bodies.FirstOrDefault(b => string.Equals(SafeGet(b.GetName, ""), target, StringComparison.Ordinal))
            ?? bodies.FirstOrDefault(b => string.Equals(SafeGet(b.GetName, ""), target, StringComparison.OrdinalIgnoreCase));
        if (found != null) return found;
        var names = bodies.Select(b => SafeGet(b.GetName, "")).Where(n => !string.IsNullOrEmpty(n));
        throw new ArgumentException($"未找到实体 \"{bodyName}\"；当前零件可用实体：[{string.Join(", ", names)}]。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object DescribeCostBodySummary(ICostPart costPart, ICostBody body, string documentId)
    {
        string name = SafeGet(body.GetName, "") ?? "";
        int bodyType = SafeGet(body.GetBodyType, -1);
        int status = SafeGet(() => body.BodyStatus, -1);
        int methodCode = !string.IsNullOrEmpty(name) ? SafeGet(() => costPart.GetCostingMethod(name), -1) : -1;
        object? swBody = SafeGet(body.GetSWBody, null);

        return new
        {
            name,
            bodyType,
            bodyTypeName = CostingEnumLabel<swcBodyType_e>(bodyType),
            bodyStatus = status,
            bodyStatusName = CostingEnumLabel<swcBodyStatus_e>(status),
            costingMethod = methodCode,
            costingMethodName = methodCode >= 0 ? CostingEnumLabel<swcMethodType_e>(methodCode) : null,
            handle = Pack(body, documentId),
            swBody = swBody != null ? Pack(swBody, documentId) : null
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? ReadCostingDefaultsSummary(ICostingDefaults? defs)
    {
        if (defs == null) return null;
        return new
        {
            lotSizeForSingleBody = SafeGet(() => defs.LotSizeForSingleBody, 0),
            totalNumberOfPartsForSingleBody = SafeGet(() => defs.TotalNumberOfPartsForSingleBody, 0),
            lotSizeForMultibody = SafeGet(() => defs.LotSizeForMultibody, 0),
            totalNumberOfPartsForMultibody = SafeGet(() => defs.TotalNumberOfPartsForMultibody, 0),
            machiningStockBodyType = CostingEnumLabel<swcStockType_e>(SafeGet(() => defs.MachiningStockBodyType, 0)),
            sheetmetalBlankSizeType = CostingEnumLabel<swcSheetMetalBlankSizeType_e>(SafeGet(() => defs.SheetmetalBlankSizeType, 0))
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static swcMethodType_e? ResolveEffectiveMethod(string methodKey, ICostBody? targetBody)
    {
        if (methodKey == "auto")
        {
            if (targetBody == null) return null;
            int bt = SafeGet(targetBody.GetBodyType, (int)swcBodyType_e.swcBodyType_Machined);
            return bt switch
            {
                (int)swcBodyType_e.swcBodyType_SheetMetal => swcMethodType_e.swcMethodType_Sheetmetal,
                (int)swcBodyType_e.swcBodyType_Structural => swcMethodType_e.swcMethodType_Structural,
                _ => swcMethodType_e.swcMethodType_Machining
            };
        }

        return methodKey switch
        {
            "machining" => swcMethodType_e.swcMethodType_Machining,
            "machined_plate" => swcMethodType_e.swcMethodType_MachinedPlate,
            "sheet_metal" => swcMethodType_e.swcMethodType_Sheetmetal,
            "plastic" => swcMethodType_e.swcMethodType_Plastic,
            "casting" => swcMethodType_e.swcMethodType_Casting,
            "printing_3d" => swcMethodType_e.swcMethodType_3dPrinting,
            "structural" => swcMethodType_e.swcMethodType_Structural,
            _ => swcMethodType_e.swcMethodType_Machining
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string DetermineTemplateCategory(int bodyCount, ICostBody? targetBody, swcMethodType_e? resolvedMethod)
    {
        if (bodyCount > 1 && targetBody == null)
            return "multibody_structural";
        if (resolvedMethod == swcMethodType_e.swcMethodType_Sheetmetal)
            return "sheet_metal";
        if (resolvedMethod == swcMethodType_e.swcMethodType_Structural)
            return "multibody_structural";
        return "machining";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static ICostAnalysis? SafeGetBodyAnalysis(ICostBody body)
    {
        try { return body.GetCostAnalysis(); }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static ICostAnalysis? SafeGetPartAnalysis(ICostPart part)
    {
        try { return part.GetCostAnalysis(); }
        catch { return null; }
    }

    static string[] SafeCostingStrings(Func<object?> getter)
    {
        try
        {
            return getter() is Array a
                ? a.Cast<object?>().Select(x => x?.ToString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray()
                : [];
        }
        catch { return []; }
    }

    static double[]? SafeDoubleArray(object? raw)
    {
        if (raw is not Array a) return null;
        try { return a.Cast<object?>().Select(Convert.ToDouble).ToArray(); }
        catch { return null; }
    }

    static T SafeGet<T>(Func<T> getter, T fallback)
    {
        try { return getter(); }
        catch { return fallback; }
    }

    static string CostingEnumLabel<TEnum>(int code) where TEnum : struct, Enum
        => Enum.IsDefined(typeof(TEnum), code) ? $"{Enum.GetName(typeof(TEnum), code)} ({code})" : code.ToString();

    static (string Document, string Body) CostingNativeCacheKey(string documentId, string? bodyName)
        => (documentId, bodyName?.Trim() ?? "");

    void ForgetCostingDocument(string documentId)
    {
        foreach (var key in nativeCostingCache.Keys.Where(k => k.Document == documentId).ToArray())
            nativeCostingCache.Remove(key);
    }

    // Track external edits, referenced part revisions and configuration/material changes, not only CLI edits.
    static CostingBodyStamp[]? CostingStamps(List<NativeCostingBodyTarget> targets)
    {
        var stamps = new List<CostingBodyStamp>(targets.Count);
        foreach (var t in targets)
        {
            if (t.Body.GetMassProperties(1.0) is not double[] mass || mass.Length < 5
                || !double.IsFinite(mass[3]) || !double.IsFinite(mass[4])) return null;
            stamps.Add(new(t.BodyName, t.ComponentName, t.InstanceCount, t.AssignedMaterialName,
                t.AssignedMaterialLibrary, t.OwnerDoc.ConfigurationManager.ActiveConfiguration.Name,
                t.OwnerDoc.GetUpdateStamp(), mass[3], mass[4]));
        }
        return stamps.ToArray();
    }

    object CostingStatusNativeCore(string documentId, string? bodyName, CostingEnvProbe env, string? diagnosticNote = null)
    {
        var doc = Document(documentId, active: true);
        var key = CostingNativeCacheKey(documentId, bodyName);
        var targets = CollectNativeCostingBodies(doc, documentId, bodyName);
        bool stale = nativeCostingCache.TryGetValue(key, out var cached);
        if (cached != null)
        {
            if (cached.Title == doc.GetTitle() && cached.Configuration == doc.ConfigurationManager.ActiveConfiguration.Name
                && cached.Revision == doc.GetUpdateStamp() && CostingStamps(targets) is { } current
                && current.SequenceEqual(cached.Bodies))
                return cached.Report;
            ForgetCostingDocument(documentId);
            diagnosticNote = "模型、配置或材料已变更，原成本已失效。请使用 action=analyze 重新核算。";
        }
        return new
        {
            engine = "brep_costing",
            action = "status",
            hasAnalysis = false,
            stale,
            addInInstalled = env.RuntimeInstalled,
            diagnostic = diagnosticNote ?? $"尚未对当前文档执行 Costing 核算；本机未安装原生 Costing 插件（MSI={env.MsiFeatureState}），可调用 action=\"analyze\" 使用内置 B-rep 几何成本计算引擎（engine=\"brep_costing\"）。",
            document = documentId,
            title = doc.GetTitle() ?? "",
            documentType = doc.GetType() == (int)swDocumentTypes_e.swDocPART ? "part" : doc.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY ? "assembly" : "other",
            bodyCount = targets.Count,
            bodies = targets.Select(t => new
            {
                name = t.BodyName,
                componentName = t.ComponentName,
                quantity = t.InstanceCount,
                isSheetMetal = t.IsSheetMetal,
                assignedMaterial = t.AssignedMaterialName,
                assignedLibrary = t.AssignedMaterialLibrary,
                handle = Pack(t.Body, documentId)
            }).ToArray()
        };
    }

    List<NativeCostingBodyTarget> CollectNativeCostingBodies(IModelDoc2 doc, string documentId, string? bodyName)
    {
        var targets = new List<NativeCostingBodyTarget>();
        int docType = doc.GetType();
        if (docType == (int)swDocumentTypes_e.swDocPART && doc is IPartDoc part)
        {
            var partFeats = Features(doc).ToArray();
            bool docHasSheetMetal = partFeats.Any(f => (f.GetTypeName2() ?? "") is "SheetMetal" or "SMBaseFlange" or "EdgeFlange" or "SketchedBend" or "Sheet Metal");
            bool docHasWeldment = partFeats.Any(f => (f.GetTypeName2() ?? "") is "WeldMemberFeat" or "StructuralMember" or "Weldment");
            double? featSheetThickness = ExtractSheetMetalThicknessMm(partFeats);

            string docMat = "";
            string docLib = "";
            try { docMat = part.GetMaterialPropertyName2("", out docLib) ?? ""; } catch { }

            var solidBodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<IBody2>().ToArray();
            foreach (var b in solidBodies)
            {
                string bName = SafeGet(() => b.Name, "") ?? "";
                string bMat = "";
                string bLib = "";
                try { bMat = b.GetMaterialPropertyName("", out bLib) ?? ""; } catch { }
                if (string.IsNullOrWhiteSpace(bMat)) { bMat = docMat; bLib = docLib; }
                bool isSm = SafeGet(() => b.IsSheetMetal(), false) || docHasSheetMetal;
                targets.Add(new NativeCostingBodyTarget(b, doc, bName, null, 1, isSm, docHasWeldment, featSheetThickness, bMat, bLib));
            }
        }
        else if (docType == (int)swDocumentTypes_e.swDocASSEMBLY && doc is IAssemblyDoc asm)
        {
            var comps = Items(asm.GetComponents(false)).OfType<IComponent2>().Where(c => !c.IsSuppressed()).ToArray();
            var grouped = new Dictionary<string, (IModelDoc2 CompDoc, string CompName, string Mat, string Lib, int Count)>(StringComparer.OrdinalIgnoreCase);

            foreach (var c in comps)
            {
                if (c.GetModelDoc2() is not IModelDoc2 compDoc) continue;
                if (compDoc.GetType() != (int)swDocumentTypes_e.swDocPART) continue;
                string path = c.GetPathName() ?? compDoc.GetPathName() ?? compDoc.GetTitle() ?? "";
                string cfg = SafeGet(() => c.ReferencedConfiguration, "") ?? "";
                string compMat = "";
                string compLib = "";
                try { compMat = (compDoc as IPartDoc)?.GetMaterialPropertyName2(cfg, out compLib) ?? ""; } catch { }
                if (string.IsNullOrWhiteSpace(compMat))
                {
                    try { compMat = (compDoc as IPartDoc)?.GetMaterialPropertyName2("", out compLib) ?? ""; } catch { }
                }
                string key = $"{path}::{cfg}::{compMat}";
                if (grouped.TryGetValue(key, out var existing))
                    grouped[key] = (existing.CompDoc, existing.CompName, existing.Mat, existing.Lib, existing.Count + 1);
                else
                    grouped[key] = (compDoc, c.Name2 ?? compDoc.GetTitle() ?? "Component", compMat, compLib, 1);
            }

            foreach (var entry in grouped.Values)
            {
                if (entry.CompDoc is not IPartDoc cPart) continue;
                var partFeats = Features(entry.CompDoc).ToArray();
                bool docHasSheetMetal = partFeats.Any(f => (f.GetTypeName2() ?? "") is "SheetMetal" or "SMBaseFlange" or "EdgeFlange" or "SketchedBend" or "Sheet Metal");
                bool docHasWeldment = partFeats.Any(f => (f.GetTypeName2() ?? "") is "WeldMemberFeat" or "StructuralMember" or "Weldment");
                double? featSheetThickness = ExtractSheetMetalThicknessMm(partFeats);

                foreach (var b in Items(cPart.GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<IBody2>())
                {
                    string bName = SafeGet(() => b.Name, "") ?? "";
                    string bMat = "";
                    string bLib = "";
                    try { bMat = b.GetMaterialPropertyName("", out bLib) ?? ""; } catch { }
                    if (string.IsNullOrWhiteSpace(bMat)) { bMat = entry.Mat; bLib = entry.Lib; }
                    bool isSm = SafeGet(() => b.IsSheetMetal(), false) || docHasSheetMetal;
                    targets.Add(new NativeCostingBodyTarget(b, entry.CompDoc, $"{entry.CompName}:{bName}", entry.CompName, entry.Count, isSm, docHasWeldment, featSheetThickness, bMat, bLib));
                }
            }
        }
        else
        {
            throw new InvalidOperationException("sw_costing 仅支持零件文档（swDocPART）和装配体文档（swDocASSEMBLY），不支持工程图。");
        }

        if (!string.IsNullOrWhiteSpace(bodyName))
        {
            string q = bodyName.Trim();
            var matched = targets.Where(t =>
                string.Equals(t.BodyName, q, StringComparison.Ordinal)
                || string.Equals(t.BodyName, q, StringComparison.OrdinalIgnoreCase)
                || t.BodyName.EndsWith($":{q}", StringComparison.OrdinalIgnoreCase)).ToList();
            if (matched.Count == 0)
            {
                var available = targets.Select(t => t.BodyName).Where(n => !string.IsNullOrWhiteSpace(n));
                throw new ArgumentException($"未找到实体 \"{bodyName}\"；当前文档可用实体：[{string.Join(", ", available)}]。");
            }
            targets = matched;
        }

        return targets;
    }

    static double? ExtractSheetMetalThicknessMm(IFeature[] features)
    {
        foreach (var f in features)
        {
            try
            {
                if (f.GetSpecificFeature2() is ISheetMetalFeatureData sm && sm.Thickness > 0)
                    return sm.Thickness * 1000.0;
            }
            catch { }
        }
        return null;
    }

    object CostingAnalyzeNativeCore(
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
        double? percentInfill,
        CostingEnvProbe env,
        string fallbackReason)
    {
        var doc = Document(documentId, active: true);
        var targets = CollectNativeCostingBodies(doc, documentId, bodyName);
        Need(targets.Count > 0, "当前零件不包含任何可供 Costing 核算的实体（Body）；请先创建拉伸/旋转/钣金实体。");

        if (customCostOverride.HasValue && targets.Count > 1 && string.IsNullOrWhiteSpace(bodyName))
            throw new InvalidOperationException("多实体零件使用 customCostOverride 时，必须通过 bodyName 指定目标实体名称。");

        string methodKey = NormalizeCostingMethodKey(method);
        string resolvedMethodKey = methodKey == "auto"
            ? (targets.All(t => t.IsSheetMetal) ? "sheet_metal"
               : targets.All(t => t.HasWeldmentFeature) ? "structural"
               : "machining")
            : methodKey;

        int effTotalQty = totalQuantity ?? lotSize ?? 1;
        int effLotSize = lotSize ?? (totalQuantity.HasValue ? Math.Min(100, totalQuantity.Value) : 1);
        string markupKey = NormalizeCostingMarkupKey(markupType);
        double effMarkupPct = markupPercent ?? 0.0;
        string? normStockKey = string.IsNullOrWhiteSpace(stockType) ? null : NormalizeCostingStockKey(stockType);

        var matCatalog = CostingBrepEngine.GetMaterialCatalog(env.SwInstallDir);
        string swLang = "";
        try { swLang = app?.GetCurrentLanguage() ?? ""; } catch { }

        double sumMaterialCost = 0.0;
        double sumManufacturingCost = 0.0;
        double sumSetupCost = 0.0;
        double sumToolingCost = 0.0;
        double sumCustomCostOps = 0.0;
        double sumPartVolMm3 = 0.0;
        double sumStockVolMm3 = 0.0;
        double sumAreaMm2 = 0.0;
        double sumPartMassKg = 0.0;
        double sumStockMassKg = 0.0;

        int totalFaces = 0, totalPlanar = 0, totalHoles = 0, totalOuterCyl = 0, totalCones = 0, totalFreeform = 0, totalBends = 0;
        double totalEdgeLengthMm = 0.0;

        var flatFeatures = new List<CostingFeatureFlatItem>();
        var featureTree = new List<CostingFeatureNode>();
        var bodyReports = new List<object>();
        CostingBrepEngine.ResolvedCostingMaterial? primaryMaterial = null;
        CostingBrepEngine.BodyCostResult? firstBodyResult = null;

        foreach (var target in targets)
        {
            var brep = CostingBrepEngine.InspectBodyBrep(target.Body, ExactBox(target.Body), target.SheetThicknessMm);
            var mat = CostingBrepEngine.ResolveMaterial(
                matCatalog,
                swLang,
                materialClass,
                materialName,
                target.AssignedMaterialName,
                resolvedMethodKey);
            primaryMaterial ??= mat;

            var bodyCalc = CostingBrepEngine.CalculateBodyCost(
                target,
                brep,
                mat,
                resolvedMethodKey,
                normStockKey,
                effLotSize,
                effTotalQty,
                shopRate,
                moldCost,
                cycleTimeSec,
                percentInfill,
                customCostOverride);
            firstBodyResult ??= bodyCalc;

            int mult = Math.Max(1, target.InstanceCount);
            sumMaterialCost += bodyCalc.MaterialCost * mult;
            sumManufacturingCost += bodyCalc.ManufacturingCost * mult;
            sumSetupCost += bodyCalc.SetupCost * mult;
            sumToolingCost += bodyCalc.ToolingCostPerPart * mult;
            sumCustomCostOps += bodyCalc.CustomOverrideApplied ? bodyCalc.CustomCostValue * mult : 0.0;

            sumPartVolMm3 += brep.PartVolumeMm3 * mult;
            sumStockVolMm3 += bodyCalc.StockVolumeMm3 * mult;
            sumAreaMm2 += brep.SurfaceAreaMm2 * mult;
            sumPartMassKg += bodyCalc.PartMassKg * mult;
            sumStockMassKg += bodyCalc.StockMassKg * mult;

            totalFaces += brep.FaceCount * mult;
            totalPlanar += brep.PlanarFaceCount * mult;
            totalHoles += brep.HoleCount * mult;
            totalOuterCyl += brep.OuterCylinderCount * mult;
            totalCones += brep.ConicalFaceCount * mult;
            totalFreeform += brep.FreeformFaceCount * mult;
            totalBends += brep.EstimatedBendCount * mult;
            totalEdgeLengthMm += brep.TotalEdgeLengthMm * mult;

            var bodySubNodes = new List<CostingFeatureNode>();
            foreach (var op in bodyCalc.Operations)
            {
                double opCostScaled = Math.Round(op.Cost * mult, 4);
                double opTimeScaled = Math.Round(op.TimeSec * mult, 3);
                string opName = targets.Count > 1 ? $"{target.BodyName} :: {op.Name}" : op.Name;
                flatFeatures.Add(new CostingFeatureFlatItem(
                    opName,
                    op.Description,
                    0,
                    op.Category,
                    op.Category,
                    op.IsSetup,
                    op.IsCustom,
                    bodyCalc.CustomOverrideApplied,
                    opCostScaled,
                    opCostScaled,
                    opTimeScaled,
                    opTimeScaled,
                    target.BodyName,
                    1,
                    0,
                    Pack(target.Body, documentId)));

                bodySubNodes.Add(new CostingFeatureNode(
                    opName,
                    op.Description,
                    0,
                    op.Category,
                    op.Category,
                    false,
                    op.IsSetup,
                    op.IsCustom,
                    bodyCalc.CustomOverrideApplied,
                    opCostScaled,
                    opTimeScaled,
                    1,
                    Pack(target.Body, documentId),
                    []));
            }

            featureTree.Add(new CostingFeatureNode(
                target.BodyName,
                $"{resolvedMethodKey} | {mat.MaterialName} | {Math.Round(brep.PartVolumeMm3, 2)} mm³",
                0,
                "CostBody",
                resolvedMethodKey,
                true,
                false,
                bodyCalc.CustomOverrideApplied,
                bodyCalc.CustomOverrideApplied,
                Math.Round((bodyCalc.MaterialCost + bodyCalc.ManufacturingCost + bodyCalc.SetupCost + bodyCalc.ToolingCostPerPart) * mult, 4),
                Math.Round(bodyCalc.Operations.Sum(o => o.TimeSec) * mult, 3),
                0,
                Pack(target.Body, documentId),
                bodySubNodes));

            bodyReports.Add(new
            {
                name = target.BodyName,
                componentName = target.ComponentName,
                quantity = mult,
                bodyTypeName = target.IsSheetMetal ? "SheetMetal" : "Machined",
                materialClass = mat.MaterialClass,
                materialName = mat.MaterialName,
                densityKgM3 = mat.DensityKgM3,
                partVolumeMm3 = Math.Round(brep.PartVolumeMm3, 4),
                stockVolumeMm3 = Math.Round(bodyCalc.StockVolumeMm3, 4),
                removedVolumeMm3 = Math.Round(Math.Max(0, bodyCalc.StockVolumeMm3 - brep.PartVolumeMm3), 4),
                surfaceAreaMm2 = Math.Round(brep.SurfaceAreaMm2, 4),
                partMassKg = Math.Round(bodyCalc.PartMassKg, 6),
                stockMassKg = Math.Round(bodyCalc.StockMassKg, 6),
                boundingBoxMm = brep.DimsMm.Select(v => Math.Round(v, 4)).ToArray(),
                stockDimensionsMm = bodyCalc.StockDimsMm.Select(v => Math.Round(v, 4)).ToArray(),
                materialCost = Math.Round(bodyCalc.MaterialCost * mult, 4),
                manufacturingCost = Math.Round(bodyCalc.ManufacturingCost * mult, 4),
                setupCost = Math.Round(bodyCalc.SetupCost * mult, 4),
                toolingCostPerPart = Math.Round(bodyCalc.ToolingCostPerPart * mult, 4),
                holeCount = brep.HoleCount,
                bendCount = brep.EstimatedBendCount,
                handle = Pack(target.Body, documentId)
            });
        }

        double totalCostToManufacture = customCostOverride.HasValue && targets.Count == 1
            ? Math.Round(customCostOverride.Value, 4)
            : Math.Round(sumMaterialCost + sumManufacturingCost + sumSetupCost + sumToolingCost, 4);

        if (customCostOverride.HasValue && targets.Count > 1)
        {
            // When bodyName selected a subset, sumCustomCostOps holds override; otherwise standard sum
            totalCostToManufacture = Math.Round(sumMaterialCost + sumManufacturingCost + sumSetupCost + sumToolingCost, 4);
        }

        double markupBase = markupKey switch
        {
            "material" => sumMaterialCost,
            "none" => 0.0,
            _ => totalCostToManufacture
        };
        double markupAdjustment = Math.Round(markupBase * (effMarkupPct / 100.0), 4);
        double totalCostToCharge = Math.Round(Math.Max(0.0, totalCostToManufacture + markupAdjustment), 4);
        double totalBatchCost = Math.Round(totalCostToCharge * effTotalQty, 4);
        double customCost = Math.Round(sumCustomCostOps + markupAdjustment, 4);

        double roundedMaterial = Math.Round(sumMaterialCost, 4);
        double roundedMfg = Math.Round(sumManufacturingCost, 4);
        double roundedSetup = Math.Round(sumSetupCost, 4);
        double roundedTooling = Math.Round(sumToolingCost, 4);

        var matInfo = primaryMaterial!;
        object specificDetails = CostingBrepEngine.BuildSpecificAnalysisSummary(
            resolvedMethodKey,
            matInfo,
            firstBodyResult!,
            effTotalQty,
            moldCost);

        var report = new
        {
            engine = "brep_costing",
            addInInstalled = env.RuntimeInstalled,
            diagnostic = fallbackReason,
            action = "analyze",
            hasAnalysis = true,
            document = documentId,
            title = doc.GetTitle() ?? "",
            documentType = doc.GetType() == (int)swDocumentTypes_e.swDocPART ? "part" : "assembly",
            templatePath,
            templateName = string.IsNullOrWhiteSpace(templatePath) ? $"builtin_{resolvedMethodKey}_metric" : Path.GetFileName(templatePath),
            method = resolvedMethodKey,
            costingTypeName = resolvedMethodKey,
            currency = new
            {
                code = "USD",
                name = "US Dollar",
                symbol = "$",
                separator = "."
            },
            units = new
            {
                unitSystem = "MMGS",
                lengthUnit = "mm",
                massUnit = "kg"
            },
            lotSize = effLotSize,
            totalQuantity = effTotalQty,
            markupType = markupKey,
            markupPercent = effMarkupPct,
            costBreakdown = new
            {
                totalCostPerPart = totalCostToCharge,
                totalCostToManufacture,
                totalCostToCharge,
                totalBatchCost,
                materialCost = roundedMaterial,
                manufacturingCost = roundedMfg,
                setupCost = roundedSetup,
                toolingCostPerPart = roundedTooling,
                customOperationsCost = Math.Round(sumCustomCostOps, 4),
                markupAdjustment,
                customCost
            },
            totalCostPerPart = totalCostToCharge,
            totalCostToManufacture,
            totalCostToCharge,
            totalBatchCost,
            materialCost = roundedMaterial,
            manufacturingCost = roundedMfg,
            setupCost = roundedSetup,
            toolingCostPerPart = roundedTooling,
            customCost,
            material = new
            {
                materialClass = matInfo.MaterialClass,
                materialName = matInfo.MaterialName,
                densityKgM3 = matInfo.DensityKgM3,
                pricePerKgUsd = matInfo.PriceUsdPerKg,
                stockPricePerKgUsd = Math.Round(matInfo.PriceUsdPerKg * firstBodyResult!.StockPriceMultiplier, 4),
                machinabilityIndex = matInfo.MachinabilityIndex,
                source = matInfo.Source
            },
            geometrySummary = new
            {
                partVolumeMm3 = Math.Round(sumPartVolMm3, 4),
                stockVolumeMm3 = Math.Round(sumStockVolMm3, 4),
                removedVolumeMm3 = Math.Round(Math.Max(0.0, sumStockVolMm3 - sumPartVolMm3), 4),
                removalRatio = sumStockVolMm3 > 0 ? Math.Round(Math.Max(0.0, sumStockVolMm3 - sumPartVolMm3) / sumStockVolMm3, 4) : 0.0,
                surfaceAreaMm2 = Math.Round(sumAreaMm2, 4),
                partMassKg = Math.Round(sumPartMassKg, 6),
                stockMassKg = Math.Round(sumStockMassKg, 6),
                boundingBoxMm = firstBodyResult!.Brep.DimsMm.Select(v => Math.Round(v, 4)).ToArray(),
                topology = new
                {
                    totalFaces,
                    planarFaces = totalPlanar,
                    holes = totalHoles,
                    outerCylinders = totalOuterCyl,
                    conesAndChamfers = totalCones,
                    freeformSurfaces = totalFreeform,
                    estimatedBends = totalBends,
                    totalEdgeLengthMm = Math.Round(totalEdgeLengthMm, 3)
                }
            },
            specificAnalysis = specificDetails,
            bodyCount = targets.Count,
            bodies = bodyReports,
            featureCount = flatFeatures.Count,
            features = flatFeatures,
            featureTree
        };

        var status = new
        {
            stale = false,
            engine = "brep_costing",
            action = "status",
            hasAnalysis = true,
            addInInstalled = env.RuntimeInstalled,
            diagnostic = fallbackReason,
            document = documentId,
            title = doc.GetTitle() ?? "",
            documentType = doc.GetType() == (int)swDocumentTypes_e.swDocPART ? "part" : "assembly",
            report.templatePath,
            report.templateName,
            report.method,
            report.costingTypeName,
            report.currency,
            report.units,
            report.lotSize,
            report.totalQuantity,
            report.markupType,
            report.markupPercent,
            report.costBreakdown,
            report.totalCostPerPart,
            report.totalCostToManufacture,
            report.totalCostToCharge,
            report.totalBatchCost,
            report.materialCost,
            report.manufacturingCost,
            report.setupCost,
            report.toolingCostPerPart,
            report.customCost,
            report.material,
            report.geometrySummary,
            report.specificAnalysis,
            report.bodyCount,
            report.bodies,
            report.featureCount,
            report.features,
            report.featureTree
        };

        var key = CostingNativeCacheKey(documentId, bodyName);
        nativeCostingCache.Remove(key);
        if (CostingStamps(targets) is { } stamps)
            nativeCostingCache[key] = new(doc.GetTitle() ?? "", doc.ConfigurationManager.ActiveConfiguration.Name,
                doc.GetUpdateStamp(), stamps, status);
        return report;
    }
}

internal sealed record NativeCostingBodyTarget(
    IBody2 Body,
    IModelDoc2 OwnerDoc,
    string BodyName,
    string? ComponentName,
    int InstanceCount,
    bool IsSheetMetal,
    bool HasWeldmentFeature,
    double? SheetThicknessMm,
    string? AssignedMaterialName,
    string? AssignedMaterialLibrary);

internal static class CostingBrepEngine
{
    internal sealed record SldMatCostEntry(
        string MaterialClass,
        string MaterialName,
        string? MatId,
        double? DensityKgM3,
        double? FinancialImpactUsdPerKg);

    internal sealed record MaterialCatalog(
        List<SldMatCostEntry> Entries,
        Dictionary<string, SldMatCostEntry> ByEnglishMatId);

    internal sealed record ResolvedCostingMaterial(
        string MaterialClass,
        string MaterialName,
        double DensityKgM3,
        double PriceUsdPerKg,
        double MachinabilityIndex,
        double ScrapRecoveryRatio,
        string Category,
        string Source);

    internal sealed record HoleFeatureInfo(double DiameterMm, double DepthMm, double AreaMm2);

    internal sealed record BrepTopologyInfo(
        double PartVolumeMm3,
        double SurfaceAreaMm2,
        double[] DimsMm,
        int FaceCount,
        int PlanarFaceCount,
        double OuterPlanarAreaMm2,
        double InnerPlanarAreaMm2,
        int HoleCount,
        List<HoleFeatureInfo> Holes,
        int OuterCylinderCount,
        double OuterCylinderAreaMm2,
        int ConicalFaceCount,
        double ConicalAreaMm2,
        int FreeformFaceCount,
        double FreeformAreaMm2,
        double TotalEdgeLengthMm,
        double? DetectedSheetThicknessMm,
        int EstimatedBendCount);

    internal sealed record CostOperationLine(
        string Name,
        string Description,
        string Category,
        bool IsSetup,
        bool IsCustom,
        double TimeSec,
        double Cost);

    internal sealed record BodyCostResult(
        BrepTopologyInfo Brep,
        string EffectiveStockType,
        double[] StockDimsMm,
        double StockVolumeMm3,
        double PartMassKg,
        double StockMassKg,
        double StockPriceMultiplier,
        double ShopRateUsdPerHr,
        double MaterialCost,
        double ManufacturingCost,
        double SetupCost,
        double SetupCostPerLot,
        double ToolingCostPerPart,
        double MoldCostTotal,
        double EffectiveCycleTimeSec,
        double EffectiveInfillPercent,
        double EstimatedThicknessMm,
        double ProjectedAreaMm2,
        double BlankAreaMm2,
        bool CustomOverrideApplied,
        double CustomCostValue,
        List<CostOperationLine> Operations);

    static readonly object CatalogLock = new();
    static string? CachedSwDir;
    static MaterialCatalog? CachedCatalog;

    static readonly (string Pattern, string ClassName, string DefaultName, double Density, double PriceUsdPerKg, double Machinability, double ScrapRecovery, string Category)[] BuiltInMaterialProfiles =
    [
        ("1060", "Aluminium Alloys", "1060 Alloy", 2700.0, 2.201, 1.0, 0.25, "metal"),
        ("6061", "Aluminium Alloys", "6061 Alloy", 2700.0, 2.65, 1.05, 0.25, "metal"),
        ("7075", "Aluminium Alloys", "7075-T6", 2810.0, 4.40, 1.15, 0.25, "metal"),
        ("alumin", "Aluminium Alloys", "Aluminum Alloy", 2710.0, 2.50, 1.05, 0.25, "metal"),
        ("铝", "Aluminium Alloys", "Aluminum Alloy", 2710.0, 2.50, 1.05, 0.25, "metal"),
        ("304", "Steel", "AISI 304", 8000.0, 2.405, 2.6, 0.18, "metal"),
        ("316", "Steel", "AISI 316", 8000.0, 3.60, 2.8, 0.18, "metal"),
        ("stainless", "Steel", "AISI 304", 7950.0, 2.60, 2.6, 0.18, "metal"),
        ("不锈钢", "Steel", "AISI 304", 7950.0, 2.60, 2.6, 0.18, "metal"),
        ("4140", "Steel", "AISI 4140", 7850.0, 1.45, 2.1, 0.12, "metal"),
        ("1020", "Steel", "AISI 1020", 7900.0, 0.95, 1.7, 0.12, "metal"),
        ("carbon steel", "Steel", "Plain Carbon Steel", 7800.0, 0.90, 1.75, 0.12, "metal"),
        ("钢", "Steel", "Plain Carbon Steel", 7850.0, 1.05, 1.85, 0.12, "metal"),
        ("steel", "Steel", "Plain Carbon Steel", 7850.0, 1.05, 1.85, 0.12, "metal"),
        ("iron", "Iron", "Ductile Iron", 7150.0, 0.85, 1.5, 0.10, "metal"),
        ("铸铁", "Iron", "Ductile Iron", 7150.0, 0.85, 1.5, 0.10, "metal"),
        ("brass", "Copper Alloys", "Brass", 8500.0, 6.20, 0.95, 0.30, "metal"),
        ("黄铜", "Copper Alloys", "Brass", 8500.0, 6.20, 0.95, 0.30, "metal"),
        ("copper", "Copper Alloys", "Copper", 8900.0, 8.80, 1.35, 0.32, "metal"),
        ("铜", "Copper Alloys", "Copper", 8900.0, 8.80, 1.35, 0.32, "metal"),
        ("titanium", "Titanium Alloys", "Ti-6Al-4V", 4430.0, 32.0, 4.2, 0.15, "metal"),
        ("ti-6al", "Titanium Alloys", "Ti-6Al-4V", 4430.0, 32.0, 4.2, 0.15, "metal"),
        ("钛", "Titanium Alloys", "Ti-6Al-4V", 4430.0, 32.0, 4.2, 0.15, "metal"),
        ("zinc", "Zinc Alloys", "Zinc Alloy", 6700.0, 2.30, 1.0, 0.20, "metal"),
        ("abs", "Plastics", "ABS", 1020.0, 2.91, 0.65, 0.0, "plastic"),
        ("pla", "Plastics", "PLA", 1240.0, 2.40, 0.65, 0.0, "plastic"),
        ("petg", "Plastics", "PETG", 1270.0, 2.80, 0.65, 0.0, "plastic"),
        ("nylon", "Plastics", "PA66 Nylon", 1140.0, 4.10, 0.75, 0.0, "plastic"),
        ("pa6", "Plastics", "PA66 Nylon", 1140.0, 4.10, 0.75, 0.0, "plastic"),
        ("polycarbonate", "Plastics", "Polycarbonate", 1200.0, 3.80, 0.75, 0.0, "plastic"),
        ("pc", "Plastics", "Polycarbonate", 1200.0, 3.80, 0.75, 0.0, "plastic"),
        ("pom", "Plastics", "Acetal (POM)", 1410.0, 3.20, 0.60, 0.0, "plastic"),
        ("delrin", "Plastics", "Acetal (POM)", 1410.0, 3.20, 0.60, 0.0, "plastic"),
        ("peek", "Plastics", "PEEK", 1320.0, 85.0, 1.30, 0.0, "plastic"),
        ("pp", "Plastics", "Polypropylene", 910.0, 1.85, 0.65, 0.0, "plastic"),
        ("pe", "Plastics", "HDPE", 950.0, 1.75, 0.65, 0.0, "plastic"),
        ("塑", "Plastics", "ABS", 1050.0, 2.80, 0.65, 0.0, "plastic"),
        ("plastic", "Plastics", "ABS", 1050.0, 2.80, 0.65, 0.0, "plastic"),
        ("carbon", "Carbon Fibers", "Carbon Fiber Composite", 1600.0, 28.0, 3.2, 0.0, "composite"),
        ("silicon", "Silicons", "Silicone", 1150.0, 5.50, 0.8, 0.0, "plastic"),
        ("rubber", "Rubber", "Silicone Rubber", 1180.0, 3.60, 0.9, 0.0, "plastic"),
        ("wood", "Woods", "Hardwood", 650.0, 1.80, 0.5, 0.0, "wood")
    ];

    internal static MaterialCatalog GetMaterialCatalog(string swDir)
    {
        lock (CatalogLock)
        {
            if (CachedCatalog != null && string.Equals(CachedSwDir, swDir, StringComparison.OrdinalIgnoreCase))
                return CachedCatalog;

            var entries = new List<SldMatCostEntry>();
            var byEnId = new Dictionary<string, SldMatCostEntry>(StringComparer.Ordinal);

            void ScanDir(string lang, bool recordEnglishIds)
            {
                string dir = Path.Combine(swDir, "lang", lang, "sldmaterials");
                if (!Directory.Exists(dir)) return;
                string[] files =
                [
                    Path.Combine(dir, "solidworks materials.sldmat"),
                    Path.Combine(dir, "sustainability extras.sldmat"),
                    Path.Combine(dir, "SolidWorks DIN Materials.sldmat")
                ];
                foreach (var f in files)
                {
                    if (!File.Exists(f)) continue;
                    try
                    {
                        var xdoc = XDocument.Load(f);
                        foreach (var cls in xdoc.Descendants("classification"))
                        {
                            string clsName = cls.Attribute("name")?.Value ?? "";
                            foreach (var m in cls.Elements("material"))
                            {
                                string mName = m.Attribute("name")?.Value ?? "";
                                if (string.IsNullOrWhiteSpace(mName)) continue;
                                string? matId = m.Attribute("matid")?.Value;
                                double? dens = ParseXmlDouble(m.Element("physicalproperties")?.Element("DENS")?.Attribute("value")?.Value);
                                double? price = null;
                                var custom = m.Element("custom");
                                if (custom != null)
                                {
                                    foreach (var prop in custom.Elements("prop"))
                                    {
                                        if (string.Equals(prop.Attribute("name")?.Value, "Financial Impact", StringComparison.OrdinalIgnoreCase))
                                            price = ParseXmlDouble(prop.Attribute("value")?.Value);
                                    }
                                }
                                var item = new SldMatCostEntry(clsName, mName, matId, dens, price);
                                entries.Add(item);
                                if (recordEnglishIds && !string.IsNullOrWhiteSpace(matId) && !byEnId.ContainsKey(matId!))
                                    byEnId[matId!] = item;
                            }
                        }
                    }
                    catch { }
                }
            }

            ScanDir("english", recordEnglishIds: true);
            ScanDir("chinese-simplified", recordEnglishIds: false);

            CachedSwDir = swDir;
            CachedCatalog = new MaterialCatalog(entries, byEnId);
            return CachedCatalog;
        }
    }

    static double? ParseXmlDouble(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
            ? v
            : null;
    }

    internal static ResolvedCostingMaterial ResolveMaterial(
        MaterialCatalog cat,
        string swLang,
        string? reqClass,
        string? reqName,
        string? assignedName,
        string methodKey)
    {
        string source = "default_fallback";
        string queryName = "";
        string queryClass = reqClass?.Trim() ?? "";

        if (!string.IsNullOrWhiteSpace(reqName))
        {
            queryName = reqName.Trim();
            source = "explicit_parameter";
        }
        else if (!string.IsNullOrWhiteSpace(assignedName))
        {
            queryName = assignedName.Trim();
            source = "model_assigned";
        }

        SldMatCostEntry? xmlMatch = null;
        if (!string.IsNullOrWhiteSpace(queryName))
        {
            var pool = string.IsNullOrWhiteSpace(queryClass)
                ? cat.Entries
                : cat.Entries.Where(e =>
                    string.Equals(e.MaterialClass, queryClass, StringComparison.OrdinalIgnoreCase)
                    || e.MaterialClass.Contains(queryClass, StringComparison.OrdinalIgnoreCase)
                    || (queryClass.Contains("aluminum", StringComparison.OrdinalIgnoreCase) && e.MaterialClass.Contains("aluminium", StringComparison.OrdinalIgnoreCase))).ToList();
            if (pool.Count == 0) pool = cat.Entries;

            xmlMatch = pool.FirstOrDefault(e => string.Equals(e.MaterialName, queryName, StringComparison.Ordinal))
                ?? pool.FirstOrDefault(e => string.Equals(e.MaterialName, queryName, StringComparison.OrdinalIgnoreCase))
                ?? pool.FirstOrDefault(e => e.MaterialName.Contains(queryName, StringComparison.OrdinalIgnoreCase));

            if (xmlMatch != null && !string.IsNullOrWhiteSpace(xmlMatch.MatId) && cat.ByEnglishMatId.TryGetValue(xmlMatch.MatId!, out var enEntry))
                xmlMatch = enEntry;
        }

        string effectiveName = xmlMatch?.MaterialName ?? (!string.IsNullOrWhiteSpace(queryName) ? queryName : (methodKey is "plastic" or "printing_3d" ? "ABS" : "Plain Carbon Steel"));
        string effectiveClass = !string.IsNullOrWhiteSpace(xmlMatch?.MaterialClass) ? xmlMatch!.MaterialClass : queryClass;

        string probeText = $"{effectiveName} {effectiveClass} {queryName}".ToLowerInvariant();
        var profile = BuiltInMaterialProfiles.FirstOrDefault(p => probeText.Contains(p.Pattern, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(profile.ClassName))
        {
            profile = methodKey is "plastic" or "printing_3d"
                ? BuiltInMaterialProfiles.First(p => p.Pattern == "abs")
                : BuiltInMaterialProfiles.First(p => p.Pattern == "carbon steel");
        }

        double density = xmlMatch?.DensityKgM3 is > 1.0 ? xmlMatch.DensityKgM3.Value : profile.Density;
        double price = xmlMatch?.FinancialImpactUsdPerKg is > 0.01 ? xmlMatch.FinancialImpactUsdPerKg.Value : profile.PriceUsdPerKg;
        if (string.IsNullOrWhiteSpace(effectiveClass)) effectiveClass = profile.ClassName;

        return new ResolvedCostingMaterial(
            effectiveClass,
            effectiveName,
            density,
            price,
            profile.Machinability,
            profile.ScrapRecovery,
            profile.Category,
            source);
    }

    internal static BrepTopologyInfo InspectBodyBrep(IBody2 body, double[] exactBoxMm, double? featSheetThicknessMm)
    {
        double dx = Math.Max(0.0, exactBoxMm[3] - exactBoxMm[0]);
        double dy = Math.Max(0.0, exactBoxMm[4] - exactBoxMm[1]);
        double dz = Math.Max(0.0, exactBoxMm[5] - exactBoxMm[2]);
        double[] dimsMm = [dx, dy, dz];

        double partVolMm3 = 0.0;
        double partAreaMm2 = 0.0;
        try
        {
            if (body.GetMassProperties(1.0) is double[] mp && mp.Length >= 5 && double.IsFinite(mp[3]) && mp[3] > 0)
            {
                partVolMm3 = mp[3] * 1e9;
                partAreaMm2 = mp[4] * 1e6;
            }
        }
        catch { }

        int faceCount = 0;
        int planarCount = 0;
        double outerPlanarArea = 0.0;
        double innerPlanarArea = 0.0;
        var holes = new List<HoleFeatureInfo>();
        int outerCylCount = 0;
        double outerCylArea = 0.0;
        int conicalCount = 0;
        double conicalArea = 0.0;
        int freeformCount = 0;
        double freeformArea = 0.0;
        double areaSumFaces = 0.0;

        var planarCandidates = new List<(double[] Normal, double OffsetMm, double AreaMm2)>();
        int concaveCyl90Count = 0;

        foreach (IFace2 face in SwWorker.Items(body.GetFaces()).OfType<IFace2>())
        {
            faceCount++;
            double areaMm2 = Math.Max(0.0, face.GetArea() * 1e6);
            areaSumFaces += areaMm2;
            var surf = face.GetSurface() as ISurface;
            if (surf == null) continue;

            if (surf.IsPlane())
            {
                planarCount++;
                bool isOuterEnv = false;
                if (surf.PlaneParams is double[] pp && pp.Length >= 6)
                {
                    double sign = face.FaceInSurfaceSense() ? -1.0 : 1.0;
                    double[] n = [pp[0] * sign, pp[1] * sign, pp[2] * sign];
                    double nLen = Math.Sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
                    if (nLen > 1e-9)
                    {
                        n[0] /= nLen; n[1] /= nLen; n[2] /= nLen;
                        double pMmX = pp[3] * 1000.0, pMmY = pp[4] * 1000.0, pMmZ = pp[5] * 1000.0;
                        double offsetMm = n[0] * pMmX + n[1] * pMmY + n[2] * pMmZ;
                        planarCandidates.Add((n, offsetMm, areaMm2));

                        const double tol = 0.1;
                        if ((Math.Abs(n[0] - 1.0) < 1e-3 && Math.Abs(pMmX - exactBoxMm[3]) < tol) ||
                            (Math.Abs(n[0] + 1.0) < 1e-3 && Math.Abs(pMmX - exactBoxMm[0]) < tol) ||
                            (Math.Abs(n[1] - 1.0) < 1e-3 && Math.Abs(pMmY - exactBoxMm[4]) < tol) ||
                            (Math.Abs(n[1] + 1.0) < 1e-3 && Math.Abs(pMmY - exactBoxMm[1]) < tol) ||
                            (Math.Abs(n[2] - 1.0) < 1e-3 && Math.Abs(pMmZ - exactBoxMm[5]) < tol) ||
                            (Math.Abs(n[2] + 1.0) < 1e-3 && Math.Abs(pMmZ - exactBoxMm[2]) < tol))
                        {
                            isOuterEnv = true;
                        }
                    }
                }
                if (isOuterEnv) outerPlanarArea += areaMm2;
                else innerPlanarArea += areaMm2;
            }
            else if (surf.IsCylinder())
            {
                if (surf.CylinderParams is double[] cp && cp.Length >= 7 && cp[6] > 1e-9)
                {
                    double rMm = Math.Abs(cp[6]) * 1000.0;
                    double diaMm = 2.0 * rMm;
                    double depthMm = areaMm2 > 0 ? areaMm2 / (2.0 * Math.PI * rMm) : 0.0;
                    bool isConcave = IsCylinderFaceConcave(face, surf, cp);
                    if (isConcave)
                    {
                        double circ = 2.0 * Math.PI * rMm;
                        double estimatedAngleFraction = depthMm > 0 ? Math.Min(1.0, areaMm2 / (circ * Math.Max(0.5, EstimateAxialSpanMm(face, [cp[3], cp[4], cp[5]])))) : 1.0;
                        double axialDepth = EstimateAxialSpanMm(face, [cp[3], cp[4], cp[5]]);
                        if (estimatedAngleFraction >= 0.45 || rMm > 3.5)
                        {
                            holes.Add(new HoleFeatureInfo(Math.Round(diaMm, 4), Math.Round(axialDepth > 0 ? axialDepth : depthMm, 4), Math.Round(areaMm2, 4)));
                        }
                        else
                        {
                            concaveCyl90Count++;
                        }
                    }
                    else
                    {
                        outerCylCount++;
                        outerCylArea += areaMm2;
                    }
                }
            }
            else if (surf.IsCone())
            {
                conicalCount++;
                conicalArea += areaMm2;
            }
            else
            {
                freeformCount++;
                freeformArea += areaMm2;
            }
        }

        if (partAreaMm2 <= 0) partAreaMm2 = areaSumFaces;

        double totalEdgeLengthMm = 0.0;
        foreach (IEdge edge in SwWorker.Items(body.GetEdges()).OfType<IEdge>())
        {
            try
            {
                if (edge.GetCurve() is ICurve curve && curve.GetEndParams(out double s, out double e, out _, out _))
                {
                    double lenM = curve.GetLength3(s, e);
                    if (double.IsFinite(lenM) && lenM > 0)
                        totalEdgeLengthMm += lenM * 1000.0;
                }
            }
            catch { }
        }

        double? detectedThickness = featSheetThicknessMm ?? EstimateParallelThicknessMm(planarCandidates, dimsMm);
        int estimatedBends = Math.Max(0, concaveCyl90Count);

        return new BrepTopologyInfo(
            partVolMm3,
            partAreaMm2,
            dimsMm,
            faceCount,
            planarCount,
            outerPlanarArea,
            innerPlanarArea,
            holes.Count,
            holes,
            outerCylCount,
            outerCylArea,
            conicalCount,
            conicalArea,
            freeformCount,
            freeformArea,
            totalEdgeLengthMm,
            detectedThickness,
            estimatedBends);
    }

    static bool IsCylinderFaceConcave(IFace2 face, ISurface surf, double[] cp)
    {
        try
        {
            if (face.GetUVBounds() is double[] uv && uv.Length >= 4)
            {
                double u = 0.5 * (uv[0] + uv[1]);
                double v = 0.5 * (uv[2] + uv[3]);
                if (surf.Evaluate(u, v, 0, 0) is double[] ev && ev.Length >= 3)
                {
                    double[] pt = [ev[0], ev[1], ev[2]];
                    if (surf.EvaluateAtPoint(pt[0], pt[1], pt[2]) is double[] evP && evP.Length >= 3)
                    {
                        double sense = face.FaceInSurfaceSense() ? -1.0 : 1.0;
                        double[] nOut = [evP[0] * sense, evP[1] * sense, evP[2] * sense];
                        double[] axis = [cp[3], cp[4], cp[5]];
                        double[] rel = [pt[0] - cp[0], pt[1] - cp[1], pt[2] - cp[2]];
                        double proj = rel[0] * axis[0] + rel[1] * axis[1] + rel[2] * axis[2];
                        double[] radial = [rel[0] - proj * axis[0], rel[1] - proj * axis[1], rel[2] - proj * axis[2]];
                        double dot = radial[0] * nOut[0] + radial[1] * nOut[1] + radial[2] * nOut[2];
                        return dot < 0.0;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    static double EstimateAxialSpanMm(IFace2 face, double[] axis)
    {
        double aLen = Math.Sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2]);
        if (aLen < 1e-9) return 0.0;
        double ax = axis[0] / aLen, ay = axis[1] / aLen, az = axis[2] / aLen;

        double minS = double.PositiveInfinity, maxS = double.NegativeInfinity;
        try
        {
            foreach (IEdge e in SwWorker.Items(face.GetEdges()).OfType<IEdge>())
            {
                foreach (var v in new[] { e.GetStartVertex() as IVertex, e.GetEndVertex() as IVertex })
                {
                    if (v?.GetPoint() is double[] p && p.Length >= 3)
                    {
                        double s = (p[0] * ax + p[1] * ay + p[2] * az) * 1000.0;
                        if (s < minS) minS = s;
                        if (s > maxS) maxS = s;
                    }
                }
            }
        }
        catch { }
        return double.IsFinite(minS) && double.IsFinite(maxS) && maxS > minS ? (maxS - minS) : 0.0;
    }

    static double? EstimateParallelThicknessMm(List<(double[] Normal, double OffsetMm, double AreaMm2)> planes, double[] dimsMm)
    {
        double bestArea = 0.0;
        double? bestGap = null;
        for (int i = 0; i < planes.Count; i++)
        {
            for (int j = i + 1; j < planes.Count; j++)
            {
                var a = planes[i];
                var b = planes[j];
                double dot = a.Normal[0] * b.Normal[0] + a.Normal[1] * b.Normal[1] + a.Normal[2] * b.Normal[2];
                if (dot > -0.999) continue;
                double gap = Math.Abs(a.OffsetMm + b.OffsetMm);
                if (gap is > 0.2 and <= 25.0)
                {
                    double pairArea = Math.Min(a.AreaMm2, b.AreaMm2);
                    if (pairArea > bestArea)
                    {
                        bestArea = pairArea;
                        bestGap = gap;
                    }
                }
            }
        }
        if (bestGap.HasValue) return bestGap.Value;
        double minDim = dimsMm.Where(d => d > 0).DefaultIfEmpty(0).Min();
        return minDim is > 0.2 and <= 25.0 ? minDim : null;
    }

    internal static BodyCostResult CalculateBodyCost(
        NativeCostingBodyTarget target,
        BrepTopologyInfo brep,
        ResolvedCostingMaterial mat,
        string methodKey,
        string? normStockKey,
        int lotSize,
        int totalQty,
        double? shopRateOpt,
        double? moldCostOpt,
        double? cycleTimeOpt,
        double? percentInfillOpt,
        double? customCostOverride)
    {
        double partVolM3 = brep.PartVolumeMm3 * 1e-9;
        double partMassKg = partVolM3 * mat.DensityKgM3;
        double projectedAreaMm2 = Math.Max(
            brep.DimsMm[0] * brep.DimsMm[1],
            Math.Max(brep.DimsMm[1] * brep.DimsMm[2], brep.DimsMm[0] * brep.DimsMm[2]));
        double estThicknessMm = brep.DetectedSheetThicknessMm
            ?? Math.Clamp(brep.SurfaceAreaMm2 > 0 ? 2.0 * brep.PartVolumeMm3 / brep.SurfaceAreaMm2 : 5.0, 0.8, 50.0);

        double defaultShopRate = methodKey switch
        {
            "sheet_metal" => 65.0,
            "plastic" => 85.0,
            "casting" => 70.0,
            "printing_3d" => 35.0,
            "structural" => 60.0,
            _ => 75.0
        };
        double ratePerHr = shopRateOpt ?? defaultShopRate;
        double ratePerSec = ratePerHr / 3600.0;

        string effStockType = normStockKey ?? methodKey switch
        {
            "sheet_metal" => "bounding_box",
            "machined_plate" => "plate",
            _ => "block"
        };

        var ops = new List<CostOperationLine>();
        double stockVolMm3;
        double[] stockDimsMm;
        double stockPriceMult;
        double materialCost;
        double setupHrs;
        double moldCostTotal = 0.0;
        double toolingPerPart = 0.0;
        double effCycleTimeSec = 0.0;
        double effInfill = percentInfillOpt ?? 20.0;
        double blankAreaMm2 = projectedAreaMm2;

        if (methodKey is "machining" or "machined_plate")
        {
            double allow = effStockType == "custom" ? 0.5 : 2.5;
            if (effStockType == "cylinder")
            {
                double[] d = brep.DimsMm;
                double cylX = Math.PI * 0.25 * Math.Pow(Math.Sqrt(d[1] * d[1] + d[2] * d[2]) + 2.0 * allow, 2) * (d[0] + 2.0 * allow);
                double cylY = Math.PI * 0.25 * Math.Pow(Math.Sqrt(d[0] * d[0] + d[2] * d[2]) + 2.0 * allow, 2) * (d[1] + 2.0 * allow);
                double cylZ = Math.PI * 0.25 * Math.Pow(Math.Sqrt(d[0] * d[0] + d[1] * d[1]) + 2.0 * allow, 2) * (d[2] + 2.0 * allow);
                stockVolMm3 = Math.Max(brep.PartVolumeMm3 * 1.05, Math.Min(cylX, Math.Min(cylY, cylZ)));
                double minAxisLen = cylX <= cylY && cylX <= cylZ ? d[0] + 2 * allow : (cylY <= cylZ ? d[1] + 2 * allow : d[2] + 2 * allow);
                double eqDia = Math.Sqrt(4.0 * stockVolMm3 / (Math.PI * Math.Max(1.0, minAxisLen)));
                stockDimsMm = [eqDia, eqDia, minAxisLen];
            }
            else if (effStockType == "custom")
            {
                stockDimsMm = [brep.DimsMm[0] + 1.0, brep.DimsMm[1] + 1.0, brep.DimsMm[2] + 1.0];
                stockVolMm3 = Math.Max(brep.PartVolumeMm3 * 1.08, stockDimsMm[0] * stockDimsMm[1] * stockDimsMm[2]);
            }
            else
            {
                double zAllow = effStockType == "plate" ? 1.0 : 2.0 * allow;
                stockDimsMm = [brep.DimsMm[0] + 2.0 * allow, brep.DimsMm[1] + 2.0 * allow, brep.DimsMm[2] + zAllow];
                stockVolMm3 = Math.Max(brep.PartVolumeMm3, stockDimsMm[0] * stockDimsMm[1] * stockDimsMm[2]);
            }

            stockPriceMult = mat.Category == "metal" ? 1.45 : 1.35;
            double stockMass = stockVolM3(stockVolMm3) * mat.DensityKgM3;
            double removedMass = Math.Max(0.0, stockMass - partMassKg);
            double grossMatCost = stockMass * mat.PriceUsdPerKg * stockPriceMult;
            double scrapCredit = removedMass * mat.PriceUsdPerKg * mat.ScrapRecoveryRatio;
            materialCost = Math.Max(0.01, grossMatCost - scrapCredit);

            double removedCm3 = Math.Max(0.0, (stockVolMm3 - brep.PartVolumeMm3) / 1000.0);
            double baseMrrCm3PerMin = 42.0 / Math.Max(0.4, mat.MachinabilityIndex);

            double facingAreaCm2 = Math.Max(projectedAreaMm2, brep.OuterPlanarAreaMm2) / 100.0;
            double facingSec = 10.0 + facingAreaCm2 * 0.25 * mat.MachinabilityIndex;
            ops.Add(new CostOperationLine("Stock Facing", $"毛坯表面整平 ({Math.Round(facingAreaCm2, 1)} cm²)", "facing", false, false, facingSec, facingSec * ratePerSec));

            if (removedCm3 > 0.05)
            {
                double roughSec = (removedCm3 / baseMrrCm3PerMin) * 60.0 + 12.0;
                ops.Add(new CostOperationLine("Rough Volume Milling", $"粗加工切削去除体积 {Math.Round(removedCm3, 2)} cm³", "milling", false, false, roughSec, roughSec * ratePerSec));
            }

            if (brep.InnerPlanarAreaMm2 > 1.0)
            {
                double pocketAreaCm2 = brep.InnerPlanarAreaMm2 / 100.0;
                double pocketSec = 8.0 + pocketAreaCm2 * 0.45 * mat.MachinabilityIndex;
                ops.Add(new CostOperationLine("Pocket & Step Finishing", $"型腔与台阶面精铣 ({Math.Round(pocketAreaCm2, 1)} cm²)", "milling", false, false, pocketSec, pocketSec * ratePerSec));
            }

            foreach (var hole in brep.Holes)
            {
                double drillSec = 6.0 + (Math.Max(1.0, hole.DepthMm) / Math.Max(20.0, 180.0 / mat.MachinabilityIndex)) * 60.0 + hole.DiameterMm * 0.15;
                ops.Add(new CostOperationLine($"Hole Ø{hole.DiameterMm:0.##}x{hole.DepthMm:0.#}mm", $"孔钻铰加工 (D={hole.DiameterMm:0.##}mm, L={hole.DepthMm:0.#}mm)", "hole", false, false, drillSec, drillSec * ratePerSec));
            }

            if (brep.OuterCylinderCount > 0 && brep.OuterCylinderAreaMm2 > 5.0)
            {
                double turnSec = 10.0 + (brep.OuterCylinderAreaMm2 / 100.0) * 0.35 * mat.MachinabilityIndex;
                ops.Add(new CostOperationLine("External Profile / Turning", $"外圆柱面加工 ({brep.OuterCylinderCount} 处)", "turning", false, false, turnSec, turnSec * ratePerSec));
            }

            if (brep.FreeformFaceCount > 0 || brep.ConicalFaceCount > 0)
            {
                double surfAreaCm2 = (brep.FreeformAreaMm2 + brep.ConicalAreaMm2) / 100.0;
                double surfSec = 10.0 + surfAreaCm2 * 0.85 * mat.MachinabilityIndex;
                ops.Add(new CostOperationLine("3D / Conical Finishing", $"曲面/锥面精加工 ({brep.FreeformFaceCount + brep.ConicalFaceCount} 面)", "milling", false, false, surfSec, surfSec * ratePerSec));
            }

            double edgeBreakSec = Math.Max(4.0, (brep.TotalEdgeLengthMm / 1000.0) * 6.0);
            ops.Add(new CostOperationLine("Deburr & Edge Break", $"去毛刺/倒棱 (总边长 {Math.Round(brep.TotalEdgeLengthMm, 1)} mm)", "edge_break", false, false, edgeBreakSec, edgeBreakSec * ratePerSec));

            setupHrs = 0.45 + Math.Min(4, brep.Holes.Count) * 0.08 + (brep.FreeformFaceCount > 0 ? 0.15 : 0.0);
        }
        else if (methodKey == "sheet_metal")
        {
            double t = Math.Max(0.4, estThicknessMm);
            blankAreaMm2 = Math.Clamp(brep.SurfaceAreaMm2 * 0.48, brep.PartVolumeMm3 / t, Math.Max(projectedAreaMm2 * 1.35, brep.SurfaceAreaMm2 * 0.65));
            double blankSide = Math.Sqrt(blankAreaMm2);
            stockDimsMm = [Math.Max(brep.DimsMm[0], blankSide), Math.Max(brep.DimsMm[1], blankAreaMm2 / Math.Max(1.0, brep.DimsMm[0])), t];
            stockVolMm3 = Math.Max(brep.PartVolumeMm3, blankAreaMm2 * t * 1.08);
            stockPriceMult = 1.30;
            double stockMass = stockVolM3(stockVolMm3) * mat.DensityKgM3;
            double scrapMass = Math.Max(0.0, stockMass - partMassKg);
            materialCost = Math.Max(0.01, stockMass * mat.PriceUsdPerKg * stockPriceMult - scrapMass * mat.PriceUsdPerKg * mat.ScrapRecoveryRatio);

            double cutLengthMm = Math.Max(2.0 * (brep.DimsMm[0] + brep.DimsMm[1]), brep.TotalEdgeLengthMm * 0.45);
            double cutSpeedMmPerSec = Math.Clamp(120.0 / (Math.Sqrt(t) * Math.Max(0.6, mat.MachinabilityIndex * 0.7)), 10.0, 150.0);
            double cutSec = 6.0 + cutLengthMm / cutSpeedMmPerSec;
            ops.Add(new CostOperationLine("Laser / Profile Cutting", $"轮廓激光/冲裁下料 ({Math.Round(cutLengthMm, 1)} mm, t={t:0.##}mm)", "cut_path", false, false, cutSec, cutSec * ratePerSec));

            int bends = Math.Max(brep.EstimatedBendCount, 0);
            if (bends > 0)
            {
                double bendSec = bends * 14.0;
                ops.Add(new CostOperationLine("Press Brake Bending", $"折弯成形 ({bends} 道折弯)", "bend", false, false, bendSec, bendSec * ratePerSec));
            }
            if (brep.Holes.Count > 0)
            {
                double punchSec = brep.Holes.Count * 3.5;
                ops.Add(new CostOperationLine("Sheet Punch / Hole Cut", $"钣金冲孔/激光开孔 ({brep.Holes.Count} 处)", "hole", false, false, punchSec, punchSec * ratePerSec));
            }
            setupHrs = 0.35 + bends * 0.08;
        }
        else if (methodKey == "plastic")
        {
            stockDimsMm = [.. brep.DimsMm];
            stockVolMm3 = brep.PartVolumeMm3 * 1.10; // runner & sprue allowance
            stockPriceMult = 1.05;
            double stockMass = stockVolM3(stockVolMm3) * mat.DensityKgM3;
            materialCost = Math.Max(0.01, stockMass * mat.PriceUsdPerKg * stockPriceMult);

            double projCm2 = projectedAreaMm2 / 100.0;
            moldCostTotal = moldCostOpt ?? Math.Round(3800.0 + projCm2 * 18.0 + (brep.Holes.Count + brep.FreeformFaceCount) * 220.0, 2);
            toolingPerPart = moldCostTotal / Math.Max(1, totalQty);

            double wallMm = Math.Clamp(estThicknessMm, 0.8, 12.0);
            effCycleTimeSec = cycleTimeOpt ?? Math.Clamp(8.0 + 2.2 * wallMm * wallMm + 0.03 * (brep.PartVolumeMm3 / 1000.0), 10.0, 180.0);
            ops.Add(new CostOperationLine("Injection Molding Cycle", $"注塑成型周期 {effCycleTimeSec:0.#} s (估算壁厚 {wallMm:0.##} mm)", "manufacturing", false, false, effCycleTimeSec, effCycleTimeSec * ratePerSec));
            if (moldCostTotal > 0)
            {
                ops.Add(new CostOperationLine("Mold Tooling Amortization", $"模具分摊 (${moldCostTotal:0.##} / {totalQty} 件)", "custom", false, true, 0.0, toolingPerPart));
            }
            setupHrs = 1.50;
        }
        else if (methodKey == "casting")
        {
            stockDimsMm = [brep.DimsMm[0] + 2.0, brep.DimsMm[1] + 2.0, brep.DimsMm[2] + 2.0];
            stockVolMm3 = brep.PartVolumeMm3 * 1.14; // gating, riser & machining allowance
            stockPriceMult = 1.12;
            double stockMass = stockVolM3(stockVolMm3) * mat.DensityKgM3;
            materialCost = Math.Max(0.01, stockMass * mat.PriceUsdPerKg * stockPriceMult);

            double projCm2 = projectedAreaMm2 / 100.0;
            moldCostTotal = moldCostOpt ?? Math.Round(2400.0 + projCm2 * 12.0 + brep.FaceCount * 65.0, 2);
            toolingPerPart = moldCostTotal / Math.Max(1, totalQty);

            double wallMm = Math.Clamp(estThicknessMm, 1.5, 25.0);
            effCycleTimeSec = cycleTimeOpt ?? Math.Clamp(16.0 + 1.6 * wallMm * wallMm + 0.06 * (brep.PartVolumeMm3 / 1000.0), 18.0, 300.0);
            ops.Add(new CostOperationLine("Casting Pour & Solidification", $"铸造成型周期 {effCycleTimeSec:0.#} s", "manufacturing", false, false, effCycleTimeSec, effCycleTimeSec * ratePerSec));

            double finishSec = 10.0 + (brep.OuterPlanarAreaMm2 / 100.0) * 0.15 * mat.MachinabilityIndex + brep.Holes.Count * 8.0;
            ops.Add(new CostOperationLine("Post-Cast CNC Finish", $"铸件基准面与孔精加工", "milling", false, false, finishSec, finishSec * ratePerSec));
            if (moldCostTotal > 0)
                ops.Add(new CostOperationLine("Pattern / Die Amortization", $"模具备件分摊 (${moldCostTotal:0.##} / {totalQty} 件)", "custom", false, true, 0.0, toolingPerPart));
            setupHrs = 1.0;
        }
        else if (methodKey == "printing_3d")
        {
            stockDimsMm = [.. brep.DimsMm];
            double shellVolMm3 = Math.Min(brep.PartVolumeMm3, brep.SurfaceAreaMm2 * 1.2 * 0.5);
            double coreVolMm3 = Math.Max(0.0, brep.PartVolumeMm3 - shellVolMm3);
            double supportVolMm3 = brep.PartVolumeMm3 * 0.08;
            stockVolMm3 = shellVolMm3 + coreVolMm3 * (effInfill / 100.0) + supportVolMm3;

            bool isMetalPrint = mat.Category == "metal";
            double printMatUsdPerKg = isMetalPrint ? Math.Max(140.0, mat.PriceUsdPerKg * 12.0) : Math.Max(38.0, mat.PriceUsdPerKg * 10.0);
            stockPriceMult = printMatUsdPerKg / Math.Max(0.1, mat.PriceUsdPerKg);
            double effMass = stockVolM3(stockVolMm3) * mat.DensityKgM3;
            materialCost = Math.Max(0.05, effMass * printMatUsdPerKg);

            double volCm3 = stockVolMm3 / 1000.0;
            double depRateCm3PerHr = isMetalPrint ? 12.0 : 20.0;
            double buildSec = (volCm3 / depRateCm3PerHr) * 3600.0 + brep.DimsMm[2] * 6.0;
            ops.Add(new CostOperationLine("Additive Layer Deposition", $"3D打印成型 (填充率 {effInfill:0.#}%, 有效体积 {Math.Round(volCm3, 2)} cm³)", "additive_3d", false, false, buildSec, buildSec * ratePerSec));
            double postSec = 180.0 + (brep.SurfaceAreaMm2 / 100.0) * 1.2;
            ops.Add(new CostOperationLine("Support Removal & Post-Cure", "支撑去除与后处理", "additive_3d", false, false, postSec, postSec * ratePerSec));
            setupHrs = 0.25;
        }
        else // structural / weldment
        {
            stockDimsMm = [.. brep.DimsMm];
            stockVolMm3 = brep.PartVolumeMm3 * 1.06;
            stockPriceMult = 1.28;
            double stockMass = stockVolM3(stockVolMm3) * mat.DensityKgM3;
            materialCost = Math.Max(0.01, stockMass * mat.PriceUsdPerKg * stockPriceMult);

            double memberLenMm = Math.Max(brep.DimsMm[0], Math.Max(brep.DimsMm[1], brep.DimsMm[2]));
            double sawSec = 25.0 + Math.Max(1, brep.FaceCount / 6) * 15.0;
            ops.Add(new CostOperationLine("Saw & Miter Cutting", $"型材下料切割 (主长度 {Math.Round(memberLenMm, 1)} mm)", "cut_path", false, false, sawSec, sawSec * ratePerSec));
            double weldLenMm = Math.Max(20.0, brep.TotalEdgeLengthMm * 0.12);
            double weldSec = 15.0 + weldLenMm / 4.5;
            ops.Add(new CostOperationLine("Structural Welding", $"结构焊接与清理 (估算焊缝 {Math.Round(weldLenMm, 1)} mm)", "weld", false, false, weldSec, weldSec * ratePerSec));
            setupHrs = 0.50;
        }

        double setupPerLotCost = setupHrs * ratePerHr;
        double setupCostPerPart = setupPerLotCost / Math.Max(1, lotSize);
        ops.Add(new CostOperationLine("Lot Setup & Fixturing", $"批次装夹准备 (${setupPerLotCost:0.##} / {lotSize} 件)", "setup", true, false, setupHrs * 3600.0 / Math.Max(1, lotSize), setupCostPerPart));

        double mfgCost = ops.Where(o => !o.IsSetup && !o.IsCustom).Sum(o => o.Cost);
        bool overrideApplied = customCostOverride.HasValue;
        double customCostVal = customCostOverride ?? 0.0;
        if (overrideApplied)
        {
            mfgCost = Math.Max(0.0, customCostVal - materialCost - setupCostPerPart - toolingPerPart);
        }

        return new BodyCostResult(
            brep,
            effStockType,
            stockDimsMm,
            stockVolMm3,
            partMassKg,
            stockVolM3(stockVolMm3) * mat.DensityKgM3,
            stockPriceMult,
            ratePerHr,
            materialCost,
            mfgCost,
            setupCostPerPart,
            setupPerLotCost,
            toolingPerPart,
            moldCostTotal,
            effCycleTimeSec,
            effInfill,
            estThicknessMm,
            projectedAreaMm2,
            blankAreaMm2,
            overrideApplied,
            customCostVal,
            ops);

        static double stockVolM3(double mm3) => mm3 * 1e-9;
    }

    internal static object BuildSpecificAnalysisSummary(
        string methodKey,
        ResolvedCostingMaterial mat,
        BodyCostResult r,
        int totalQty,
        double? requestedMoldCost) => methodKey switch
    {
        "sheet_metal" => new
        {
            kind = "sheet_metal",
            materialClass = mat.MaterialClass,
            materialName = mat.MaterialName,
            blankSizeTypeName = r.EffectiveStockType,
            thicknessMm = Math.Round(r.EstimatedThicknessMm, 4),
            blankAreaMm2 = Math.Round(r.BlankAreaMm2, 4),
            finalAreaMm2 = Math.Round(r.Brep.SurfaceAreaMm2, 4),
            weightKg = Math.Round(r.PartMassKg, 6),
            shopRateApplied = true,
            shopRate = r.ShopRateUsdPerHr
        },
        "plastic" => new
        {
            kind = "plastic",
            materialClass = mat.MaterialClass,
            materialName = mat.MaterialName,
            maxWallThicknessMm = Math.Round(r.EstimatedThicknessMm, 4),
            projectedAreaMm2 = Math.Round(r.ProjectedAreaMm2, 4),
            cycleTimeSec = Math.Round(r.EffectiveCycleTimeSec, 3),
            moldCost = requestedMoldCost ?? r.MoldCostTotal,
            toolingCostPerPart = Math.Round(r.ToolingCostPerPart, 4),
            totalQuantity = totalQty,
            percentWasteMaterial = 10.0,
            shopRateApplied = true,
            shopRate = r.ShopRateUsdPerHr
        },
        "casting" => new
        {
            kind = "casting",
            materialClass = mat.MaterialClass,
            materialName = mat.MaterialName,
            cycleTimeSec = Math.Round(r.EffectiveCycleTimeSec, 3),
            moldCost = requestedMoldCost ?? r.MoldCostTotal,
            toolingCostPerPart = Math.Round(r.ToolingCostPerPart, 4),
            totalQuantity = totalQty,
            percentWasteMaterial = 14.0,
            shopRateApplied = true,
            shopRate = r.ShopRateUsdPerHr
        },
        "printing_3d" => new
        {
            kind = "printing_3d",
            materialClass = mat.MaterialClass,
            materialName = mat.MaterialName,
            percentInfill = r.EffectiveInfillPercent,
            wallThicknessMm = 1.2,
            effectiveMaterialVolumeMm3 = Math.Round(r.StockVolumeMm3, 4),
            shopRateApplied = true,
            shopRate = r.ShopRateUsdPerHr
        },
        "structural" => new
        {
            kind = "structural",
            materialClass = mat.MaterialClass,
            materialName = mat.MaterialName,
            stockUnitLengthMm = Math.Round(r.StockDimsMm.Max(), 3),
            shopRateApplied = true,
            shopRate = r.ShopRateUsdPerHr
        },
        _ => new
        {
            kind = methodKey,
            materialClass = mat.MaterialClass,
            materialName = mat.MaterialName,
            stockTypeName = r.EffectiveStockType,
            blankSizeMm = r.StockDimsMm.Select(v => Math.Round(v, 4)).ToArray(),
            minimumBlankSizeMm = r.Brep.DimsMm.Select(v => Math.Round(v, 4)).ToArray(),
            shopRateApplied = true,
            shopRate = r.ShopRateUsdPerHr
        }
    };
}
