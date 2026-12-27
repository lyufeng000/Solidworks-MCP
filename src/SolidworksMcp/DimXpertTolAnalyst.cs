using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swdimxpert;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    bool HasDimXpertInterop() => catalog.Interfaces.ContainsKey("IDimXpertPart");

    // ======================== 1. DimXpert Schema & Tolerancing ========================

    public object DimXpertRun(
        string document = "active",
        string action = "inspect",
        string? configuration = null,
        bool? createSchema = null,
        string[]? entities = null,
        string[]? datumEntities = null,
        string? partType = null,
        string? toleranceType = null,
        string? patternType = null,
        int? polarPatternHoleCount = null,
        bool scopeAllFeature = true,
        string[]? featureFilters = null,
        string[]? featureSelector = null,
        string? dimensionPosition = null,
        string? dimensionPosition2 = null,
        double? datumLengthMm = null,
        double[]? textPositionMm = null,
        string? datumIdentifier = null,
        string? gtolType = null,
        double? toleranceMm = null,
        bool? diameterZone = null,
        string? materialCondition = null,
        string[]? datums = null,
        bool findAll = true,
        bool? showToleranceStatus = null,
        string? importFilename = null,
        string? importConfiguration = null,
        string? schemaName = null,
        string? schemaDescription = null,
        string? schemaComment = null,
        string? treeDisplay = null)
    {
        string act = NormalizeDimXpertAction(action);

        // Must guard before calling any [NoInlining] method whose IL references SolidWorks.Interop.swdimxpert types.
        Need(
            HasDimXpertInterop(),
            "未加载 SolidWorks.Interop.swdimxpert.dll，请确认 SOLIDWORKS 安装目录 api\\redist\\SolidWorks.Interop.swdimxpert.dll 存在且可用。");

        var doc = Document(document, active: false);
        Need(
            doc is IPartDoc or IAssemblyDoc,
            "sw_dimxpert 仅支持零件文档（IPartDoc）或装配体文档（IAssemblyDoc）。");

        if (datumLengthMm.HasValue)
            Need(double.IsFinite(datumLengthMm.Value) && datumLengthMm.Value > 0, "datumLengthMm 必须为大于 0 的有限数（mm）。");
        if (toleranceMm.HasValue)
            Need(double.IsFinite(toleranceMm.Value) && toleranceMm.Value >= 0, "toleranceMm 必须为非负有限数（mm）。");
        if (textPositionMm != null)
        {
            Need(textPositionMm.Length == 3 && textPositionMm.All(double.IsFinite), "textPositionMm 必须为长度为 3 的有限坐标数组 [xMm, yMm, zMm]。");
        }

        string cfgName = ResolveConfigName(doc, configuration);
        bool effectiveCreateSchema = createSchema ?? act is not ("inspect" or "delete_all");

        try
        {
            return DimXpertBridge.Execute(
                this,
                doc,
                document,
                act,
                cfgName,
                effectiveCreateSchema,
                entities,
                datumEntities,
                partType,
                toleranceType,
                patternType,
                polarPatternHoleCount,
                scopeAllFeature,
                featureFilters,
                featureSelector,
                dimensionPosition,
                dimensionPosition2,
                datumLengthMm,
                textPositionMm,
                datumIdentifier,
                gtolType,
                toleranceMm,
                diameterZone,
                materialCondition,
                datums,
                findAll,
                showToleranceStatus,
                importFilename,
                importConfiguration,
                schemaName,
                schemaDescription,
                schemaComment,
                treeDisplay);
        }
        finally
        {
            try { doc.ClearSelection2(true); } catch { }
        }
    }

    static string NormalizeDimXpertAction(string action)
    {
        string raw = (action ?? "inspect").Trim().ToLowerInvariant();
        return raw switch
        {
            "inspect" or "list" or "status" or "get" => "inspect",
            "auto_scheme" or "autoscheme" or "auto" => "auto_scheme",
            "insert_datum" or "datum" or "add_datum" => "insert_datum",
            "insert_size" or "size" or "add_size" => "insert_size",
            "insert_location" or "location" or "add_location" => "insert_location",
            "insert_basic" or "basic" or "add_basic" => "insert_basic",
            "insert_angle" or "angle" or "add_angle" => "insert_angle",
            "insert_pattern" or "pattern" or "add_pattern" => "insert_pattern",
            "insert_gtol" or "gtol" or "add_gtol" => "insert_gtol",
            "delete_all" or "clear" or "reset" => "delete_all",
            "show_tolerance_status" or "tolerance_status" => "show_tolerance_status",
            "import_scheme" or "import" => "import_scheme",
            "configure_schema" or "configure" or "schema" => "configure_schema",
            _ => throw new ArgumentException(
                $"未知 action=\"{action}\"；支持：inspect/list、auto_scheme、insert_datum、insert_size、insert_location、insert_basic、insert_angle、insert_pattern、insert_gtol、delete_all/clear、show_tolerance_status、import_scheme、configure_schema。")
        };
    }

    static string ResolveConfigName(IModelDoc2 doc, string? configuration)
    {
        if (!string.IsNullOrWhiteSpace(configuration))
            return configuration.Trim();
        try
        {
            return doc.ConfigurationManager?.ActiveConfiguration?.Name ?? "";
        }
        catch
        {
            return "";
        }
    }

    // ======================== 2. TolAnalyst Add-In Probe & Stackup Engine ========================

    sealed record TolAnalystProbeResult(
        bool InteropOrBinaryPresent,
        bool AddInLoaded,
        bool CanExecuteHeadlessAddIn,
        string? AddInDllPath,
        string Diagnostic);

    internal sealed record NormalizedToleranceLink(
        string Name,
        string Source,
        string DimensionType,
        double Nominal,
        double PlusTol,
        double MinusTol,
        double Midpoint,
        double BaseHalfTol,
        double GeoTol,
        double BonusTol,
        double EffectiveHalfTol,
        double SignOrScalarSensitivity,
        double[]? DirectionUnit,
        double ProjectedSensitivity,
        double[] SensitivityVector,
        string Distribution,
        double ContributorSigmaLevel,
        double StandardDeviation,
        string? FeatureName,
        string? RawType);

    public object TolAnalystRun(
        string document = "session",
        string action = "analyze",
        string mode = "1d",
        JsonElement? chain = null,
        double[]? analysisDirection = null,
        double? specMin = null,
        double? specMax = null,
        double? targetNominal = null,
        double? targetTolerance = null,
        double sigmaLevel = 3.0,
        double benderFactor = 1.5,
        string unit = "mm",
        string? configuration = null,
        bool includeModelDimensions = true,
        bool includeMates = true,
        bool requireAddIn = false)
    {
        string act = NormalizeTolAnalystAction(action);
        string solveMode = (mode ?? "1d").Trim().ToLowerInvariant();
        Need(solveMode is "1d" or "3d", $"未知 mode=\"{mode}\"；仅支持 \"1d\" 或 \"3d\"。");

        var unitInfo = ParseStackupUnit(unit);
        Need(double.IsFinite(sigmaLevel) && sigmaLevel > 0 && sigmaLevel <= 12, "sigmaLevel 必须位于 (0, 12] 之间。");
        Need(double.IsFinite(benderFactor) && benderFactor >= 1.0 && benderFactor <= 5.0, "benderFactor 必须位于 [1.0, 5.0] 之间。");

        double[] axisUnit = NormalizeAnalysisDirection(analysisDirection);
        var (resolvedSpecMin, resolvedSpecMax) = ResolveSpecLimits(specMin, specMax, targetNominal, targetTolerance);

        var probe = ProbeTolAnalystAddIn();
        if (requireAddIn && !probe.CanExecuteHeadlessAddIn)
            throw new InvalidOperationException($"{probe.Diagnostic} 当前已启用 requireAddIn=true，无法回退到内置求解器。");

        bool hasSessionOnly = string.Equals(document, "session", StringComparison.OrdinalIgnoreCase);
        IModelDoc2? doc = hasSessionOnly ? null : Document(document, active: false);
        if (doc != null)
            Need(doc is IPartDoc or IAssemblyDoc, "sw_tolanalyst 从模型提取公差时仅支持零件（IPartDoc）或装配体（IAssemblyDoc）文档。");

        if (act == "probe")
        {
            object? modelCapability = doc != null
                ? InspectModelToleranceSources(doc, document, configuration, includeModelDimensions, includeMates, unitInfo)
                : null;

            return new
            {
                engine = probe.CanExecuteHeadlessAddIn ? "tolanalyst_addin" : "tolerance_chain_native",
                tolAnalystAddInInstalled = probe.InteropOrBinaryPresent,
                tolAnalystAddInLoaded = probe.AddInLoaded,
                tolAnalystHeadlessAvailable = probe.CanExecuteHeadlessAddIn,
                tolAnalystDllPath = probe.AddInDllPath,
                tolAnalystDiagnostic = probe.Diagnostic,
                dimXpertInteropLoaded = HasDimXpertInterop(),
                unit = unitInfo.Name,
                document = doc != null ? new { handle = document, title = doc.GetTitle(), path = doc.GetPathName() } : null,
                modelSources = modelCapability
            };
        }

        JsonElement chainElem = chain ?? default;
        bool hasExplicitChain = chainElem.ValueKind == JsonValueKind.Array;

        var links = new List<NormalizedToleranceLink>();
        int dimXpertCount = 0;
        int modelDimCount = 0;
        int mateCount = 0;

        if (hasExplicitChain)
        {
            int idx = 0;
            foreach (var item in chainElem.EnumerateArray())
            {
                idx++;
                links.Add(ParseExplicitLink(item, idx, axisUnit, sigmaLevel, unitInfo));
            }
        }
        else
        {
            Need(doc != null, "未提供显式 chain 公差链时，请指定已打开的零件或装配体 document（不能为 \"session\"）。");
            var extracted = ExtractToleranceChainFromModel(
                doc!,
                document,
                configuration,
                includeModelDimensions,
                includeMates,
                axisUnit,
                sigmaLevel,
                unitInfo);
            links.AddRange(extracted.Links);
            dimXpertCount = extracted.DimXpertCount;
            modelDimCount = extracted.ModelDimCount;
            mateCount = extracted.MateCount;
        }

        if (act == "extract")
        {
            return new
            {
                engine = probe.CanExecuteHeadlessAddIn ? "tolanalyst_addin" : "tolerance_chain_native",
                tolAnalystDiagnostic = probe.Diagnostic,
                unit = unitInfo.Name,
                siUnit = unitInfo.SiName,
                document = doc != null ? new { handle = document, title = doc.GetTitle(), path = doc.GetPathName() } : null,
                analysisDirection = axisUnit,
                extractedCounts = new
                {
                    total = links.Count,
                    dimXpert = dimXpertCount,
                    modelDimension = modelDimCount,
                    mate = mateCount
                },
                chain = links.Select(FormatLinkSummary).ToArray()
            };
        }

        Need(
            links.Count > 0,
            hasExplicitChain
                ? "chain 不能为空数组，至少需要 1 个公差环节。"
                : "当前模型中未提取到带公差的 DimXpert 注释、驱动尺寸或限位配合；请先运行 sw_dimxpert(action=\"auto_scheme\") 或显式传入 chain 参数。");

        // At this point TolAnalyst add-in headless automation is unavailable unless CanExecuteHeadlessAddIn is true;
        // The local model reports its bounded/approximate methods and process assumptions.
        return BuildNativeStackupReport(
            probe,
            doc,
            doc != null ? document : null,
            solveMode,
            hasExplicitChain ? "explicit_chain" : "model_extracted",
            links,
            dimXpertCount,
            modelDimCount,
            mateCount,
            axisUnit,
            resolvedSpecMin,
            resolvedSpecMax,
            sigmaLevel,
            benderFactor,
            unitInfo);
    }

    static string NormalizeTolAnalystAction(string action)
    {
        string raw = (action ?? "analyze").Trim().ToLowerInvariant();
        return raw switch
        {
            "analyze" or "stackup" or "solve" or "run" => "analyze",
            "extract" or "inspect_chain" or "chain" => "extract",
            "probe" or "status" => "probe",
            _ => throw new ArgumentException($"未知 action=\"{action}\"；支持：analyze/stackup/solve、extract/inspect_chain、probe/status。")
        };
    }

    TolAnalystProbeResult ProbeTolAnalystAddIn()
    {
        string swDir = InspGeo.ResolveSwInstallDirectory();
        string addInDll = Path.Combine(swDir, "SwAddinTolAnalyst.dll");
        bool dllExists = File.Exists(addInDll);

        bool regFound = false;
        try
        {
            using var addinsKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\SolidWorks\AddIns");
            if (addinsKey != null)
            {
                foreach (var subName in addinsKey.GetSubKeyNames())
                {
                    using var sub = addinsKey.OpenSubKey(subName);
                    string title = Convert.ToString(sub?.GetValue("Title")) ?? "";
                    string desc = Convert.ToString(sub?.GetValue("Description")) ?? "";
                    if (title.Contains("TolAnalyst", StringComparison.OrdinalIgnoreCase)
                        || desc.Contains("TolAnalyst", StringComparison.OrdinalIgnoreCase))
                    {
                        regFound = true;
                        break;
                    }
                }
            }
        }
        catch { }

        bool addInLoaded = false;
        if (app != null)
        {
            string[] progIds = ["TolAnalyst.Addin", "SwAddinTolAnalyst.SwAddinTolAnalyst", "TolAnalyst.TolAnalystAddin"];
            foreach (var pid in progIds)
            {
                try
                {
                    if (app.GetAddInObject(pid) != null)
                    {
                        addInLoaded = true;
                        break;
                    }
                }
                catch { }
            }
        }

        if (!dllExists && !regFound)
        {
            string diag =
                $"本机未安装 SOLIDWORKS TolAnalyst 插件组件（缺少 {addInDll}，MSI 特性 TolAnalyst 未启用/未安装且注册表无 TolAnalyst AddIn）。";
            return new TolAnalystProbeResult(false, false, false, null, diag);
        }

        string headlessDiag =
            $"检测到 TolAnalyst 组件（DLL={(dllExists ? addInDll : "Registry")}, Loaded={addInLoaded}），但 SOLIDWORKS 未公开静默无弹窗的 COM TolAnalyst 研究自动化接口。";
        return new TolAnalystProbeResult(true, addInLoaded, false, dllExists ? addInDll : null, headlessDiag);
    }

    sealed record StackupUnitSpec(string Name, string SiName, bool IsAngular, double FactorToSi, double FactorFromMetersOrRad);

    static StackupUnitSpec ParseStackupUnit(string unit)
    {
        string u = (unit ?? "mm").Trim().ToLowerInvariant();
        return u switch
        {
            "mm" or "millimeter" or "millimeters" => new StackupUnitSpec("mm", "m", false, 1e-3, 1e3),
            "m" or "meter" or "meters" => new StackupUnitSpec("m", "m", false, 1.0, 1.0),
            "um" or "μm" or "micron" or "microns" => new StackupUnitSpec("um", "m", false, 1e-6, 1e6),
            "deg" or "degree" or "degrees" => new StackupUnitSpec("deg", "rad", true, Math.PI / 180.0, 180.0 / Math.PI),
            "rad" or "radian" or "radians" => new StackupUnitSpec("rad", "rad", true, 1.0, 1.0),
            _ => throw new ArgumentException($"不支持的 unit=\"{unit}\"；请使用 mm、m、um、deg 或 rad。")
        };
    }

    static double[] NormalizeAnalysisDirection(double[]? dir)
    {
        if (dir == null || dir.Length == 0)
            return [1.0, 0.0, 0.0];
        Need(dir.Length == 3 && dir.All(double.IsFinite), "analysisDirection 必须为长度为 3 的有限向量 [dx, dy, dz]。");
        double len = InspGeo.VecLen(dir);
        Need(len > 1e-12, "analysisDirection 向量长度不能为 0。");
        return [dir[0] / len, dir[1] / len, dir[2] / len];
    }

    static (double? Min, double? Max) ResolveSpecLimits(
        double? specMin,
        double? specMax,
        double? targetNominal,
        double? targetTolerance)
    {
        if (specMin.HasValue) Need(double.IsFinite(specMin.Value), "specMin 必须为有限数。");
        if (specMax.HasValue) Need(double.IsFinite(specMax.Value), "specMax 必须为有限数。");
        if (targetNominal.HasValue) Need(double.IsFinite(targetNominal.Value), "targetNominal 必须为有限数。");
        if (targetTolerance.HasValue) Need(double.IsFinite(targetTolerance.Value) && targetTolerance.Value >= 0, "targetTolerance 必须为非负有限数。");

        double? min = specMin;
        double? max = specMax;
        if (!min.HasValue && !max.HasValue && targetNominal.HasValue && targetTolerance.HasValue)
        {
            min = targetNominal.Value - targetTolerance.Value;
            max = targetNominal.Value + targetTolerance.Value;
        }
        if (min.HasValue && max.HasValue)
            Need(max.Value > min.Value, "规格上限 specMax 必须严格大于下限 specMin。");
        return (min, max);
    }

    static NormalizedToleranceLink ParseExplicitLink(
        JsonElement item,
        int index,
        double[] axisUnit,
        double defaultSigmaLevel,
        StackupUnitSpec targetUnit)
    {
        Need(item.ValueKind == JsonValueKind.Object, $"chain[{index - 1}] 必须为 JSON 对象。");

        string name = TryGetString(item, "name") ?? $"Link_{index}";
        string source = TryGetString(item, "source") ?? "explicit";
        string dimType = TryGetString(item, "type") ?? TryGetString(item, "dimensionType") ?? (targetUnit.IsAngular ? "angle" : "linear");

        string? linkUnitStr = TryGetString(item, "unit");
        double scale = 1.0;
        if (!string.IsNullOrWhiteSpace(linkUnitStr))
        {
            var linkUnit = ParseStackupUnit(linkUnitStr!);
            Need(linkUnit.IsAngular == targetUnit.IsAngular, $"chain[{index - 1}] (\"{name}\") 单位类型 {linkUnit.Name} 与分析单位 {targetUnit.Name} 不兼容。");
            scale = linkUnit.FactorToSi / targetUnit.FactorToSi;
        }

        double? nomOpt = TryGetDouble(item, "nominal") ?? TryGetDouble(item, "nominalMm") ?? TryGetDouble(item, "nominalDeg");
        double? upperOpt = TryGetDouble(item, "upperLimit") ?? TryGetDouble(item, "maxLimit") ?? TryGetDouble(item, "upper");
        double? lowerOpt = TryGetDouble(item, "lowerLimit") ?? TryGetDouble(item, "minLimit") ?? TryGetDouble(item, "lower");
        double? plusMinusOpt = TryGetDouble(item, "plusMinus") ?? TryGetDouble(item, "symmetricTol") ?? TryGetDouble(item, "symmetric");
        double? plusOpt = TryGetDouble(item, "plusTol") ?? TryGetDouble(item, "plusTolerance") ?? TryGetDouble(item, "plus");
        double? minusOpt = TryGetDouble(item, "minusTol") ?? TryGetDouble(item, "minusTolerance") ?? TryGetDouble(item, "minus");

        double nominal;
        double plusTol;
        double minusTol;

        if (upperOpt.HasValue && lowerOpt.HasValue)
        {
            double u = upperOpt.Value * scale;
            double l = lowerOpt.Value * scale;
            Need(u >= l, $"chain[{index - 1}] (\"{name}\") 的 upperLimit 必须 >= lowerLimit。");
            nominal = nomOpt.HasValue ? nomOpt.Value * scale : 0.5 * (u + l);
            plusTol = u - nominal;
            minusTol = l - nominal;
        }
        else if (plusMinusOpt.HasValue)
        {
            Need(nomOpt.HasValue, $"chain[{index - 1}] (\"{name}\") 使用 plusMinus 时必须提供 nominal。");
            double pm = Math.Abs(plusMinusOpt.Value * scale);
            nominal = nomOpt!.Value * scale;
            plusTol = pm;
            minusTol = -pm;
        }
        else if (plusOpt.HasValue || minusOpt.HasValue)
        {
            Need(nomOpt.HasValue, $"chain[{index - 1}] (\"{name}\") 使用 plusTol/minusTol 时必须提供 nominal。");
            nominal = nomOpt!.Value * scale;
            plusTol = (plusOpt ?? 0.0) * scale;
            minusTol = (minusOpt ?? (plusOpt.HasValue ? -Math.Abs(plusOpt.Value) : 0.0)) * scale;
            Need(plusTol >= minusTol, $"chain[{index - 1}] (\"{name}\") 的 plusTol ({plusTol}) 不能小于 minusTol ({minusTol})（注：对称负下差应传负值如 -0.05）。");
        }
        else
        {
            Need(nomOpt.HasValue, $"chain[{index - 1}] (\"{name}\") 必须提供 nominal（或 upperLimit + lowerLimit）。");
            nominal = nomOpt!.Value * scale;
            plusTol = 0.0;
            minusTol = 0.0;
        }

        double geoTol = Math.Max(0.0, (TryGetDouble(item, "geoTol") ?? TryGetDouble(item, "geoTolMm") ?? 0.0) * scale);
        double bonusTol = Math.Max(0.0, (TryGetDouble(item, "bonusTol") ?? TryGetDouble(item, "bonusTolMm") ?? 0.0) * scale);
        double midpoint = nominal + 0.5 * (plusTol + minusTol);
        double baseHalfTol = 0.5 * (plusTol - minusTol);
        double effectiveHalfTol = baseHalfTol + 0.5 * (geoTol + bonusTol);

        double scalarFactor = TryGetDouble(item, "sensitivity") ?? TryGetDouble(item, "sign") ?? 1.0;
        Need(double.IsFinite(scalarFactor), $"chain[{index - 1}] (\"{name}\") 的 sensitivity/sign 必须为有限数。");

        double[]? dirVec = TryGetVector3(item, "direction") ?? TryGetVector3(item, "vector");
        double[]? dirUnit = null;
        double projectedSensitivity;
        double[] sensVec;

        if (dirVec != null)
        {
            double len = InspGeo.VecLen(dirVec);
            Need(len > 1e-12, $"chain[{index - 1}] (\"{name}\") 的 direction 向量长度不能为 0。");
            dirUnit = [dirVec[0] / len, dirVec[1] / len, dirVec[2] / len];
            double dot = dirUnit[0] * axisUnit[0] + dirUnit[1] * axisUnit[1] + dirUnit[2] * axisUnit[2];
            projectedSensitivity = scalarFactor * dot;
            sensVec = [scalarFactor * dirUnit[0], scalarFactor * dirUnit[1], scalarFactor * dirUnit[2]];
        }
        else
        {
            projectedSensitivity = scalarFactor;
            sensVec = [scalarFactor * axisUnit[0], scalarFactor * axisUnit[1], scalarFactor * axisUnit[2]];
        }

        string dist = (TryGetString(item, "distribution") ?? "normal").Trim().ToLowerInvariant();
        Need(dist is "normal" or "uniform" or "triangular", $"chain[{index - 1}] (\"{name}\") distribution 仅支持 normal/uniform/triangular。");

        double? linkCpk = TryGetDouble(item, "cpk");
        double linkSigmaLevel = TryGetDouble(item, "sigmaLevel")
            ?? (linkCpk.HasValue && linkCpk.Value > 0 ? 3.0 * linkCpk.Value : defaultSigmaLevel);
        Need(double.IsFinite(linkSigmaLevel) && linkSigmaLevel > 0, $"chain[{index - 1}] (\"{name}\") sigmaLevel 必须大于 0。");

        double stdDev = ComputeContributorStdDev(effectiveHalfTol, dist, linkSigmaLevel);

        return new NormalizedToleranceLink(
            name,
            source,
            dimType,
            nominal,
            plusTol,
            minusTol,
            midpoint,
            baseHalfTol,
            geoTol,
            bonusTol,
            effectiveHalfTol,
            scalarFactor,
            dirUnit,
            projectedSensitivity,
            sensVec,
            dist,
            linkSigmaLevel,
            stdDev,
            TryGetString(item, "feature") ?? TryGetString(item, "featureName"),
            null);
    }

    static double ComputeContributorStdDev(double halfTol, string distribution, double normalSigmaLevel)
    {
        if (halfTol <= 0) return 0.0;
        return distribution switch
        {
            "uniform" => halfTol / Math.Sqrt(3.0),
            "triangular" => halfTol / Math.Sqrt(6.0),
            _ => halfTol / normalSigmaLevel
        };
    }

    object InspectModelToleranceSources(
        IModelDoc2 doc,
        string docHandle,
        string? configuration,
        bool includeModelDimensions,
        bool includeMates,
        StackupUnitSpec unitInfo)
    {
        var extracted = ExtractToleranceChainFromModel(
            doc, docHandle, configuration, includeModelDimensions, includeMates, [1, 0, 0], 3.0, unitInfo);
        return new
        {
            dimXpertAvailable = HasDimXpertInterop(),
            dimXpertTolerances = extracted.DimXpertCount,
            modelDrivingDimensions = extracted.ModelDimCount,
            assemblyMates = extracted.MateCount,
            totalCandidateLinks = extracted.Links.Count
        };
    }

    (List<NormalizedToleranceLink> Links, int DimXpertCount, int ModelDimCount, int MateCount) ExtractToleranceChainFromModel(
        IModelDoc2 doc,
        string docHandle,
        string? configuration,
        bool includeModelDimensions,
        bool includeMates,
        double[] axisUnit,
        double sigmaLevel,
        StackupUnitSpec unitInfo)
    {
        var links = new List<NormalizedToleranceLink>();
        int dxCount = 0;
        int modelCount = 0;
        int mateCount = 0;
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (HasDimXpertInterop())
        {
            if (doc is IPartDoc)
            {
                string cfg = ResolveConfigName(doc, configuration);
                var dxLinks = DimXpertBridge.ExtractToleranceLinks(doc, cfg, null, axisUnit, sigmaLevel, unitInfo);
                foreach (var link in dxLinks)
                {
                    if (seenNames.Add(link.Name))
                    {
                        links.Add(link);
                        dxCount++;
                    }
                }
            }
            else if (doc is IAssemblyDoc asm)
            {
                string asmCfg = ResolveConfigName(doc, configuration);
                var asmDx = DimXpertBridge.ExtractToleranceLinks(doc, asmCfg, null, axisUnit, sigmaLevel, unitInfo);
                foreach (var link in asmDx)
                {
                    if (seenNames.Add(link.Name))
                    {
                        links.Add(link);
                        dxCount++;
                    }
                }

                foreach (IComponent2 comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
                {
                    if (comp.IsSuppressed()) continue;
                    if (comp.GetModelDoc2() is not IModelDoc2 compDoc) continue;
                    string compCfg = comp.ReferencedConfiguration ?? "";
                    double[]? rot3x3 = ExtractRotation3x3(comp.Transform2);
                    var compDx = DimXpertBridge.ExtractToleranceLinks(
                        compDoc, compCfg, $"{comp.Name2}:", axisUnit, sigmaLevel, unitInfo, rot3x3);
                    foreach (var link in compDx)
                    {
                        if (seenNames.Add(link.Name))
                        {
                            links.Add(link);
                            dxCount++;
                        }
                    }
                }
            }
        }

        if (includeModelDimensions)
        {
            ExtractModelDisplayDimensions(doc, null, axisUnit, sigmaLevel, unitInfo, null, links, seenNames, ref modelCount);
            if (doc is IAssemblyDoc asm)
            {
                var visitedModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (IComponent2 comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
                {
                    if (comp.IsSuppressed()) continue;
                    if (comp.GetModelDoc2() is not IModelDoc2 compDoc) continue;
                    string prefix = $"{comp.Name2}:";
                    double[]? rot3x3 = ExtractRotation3x3(comp.Transform2);
                    ExtractModelDisplayDimensions(compDoc, prefix, axisUnit, sigmaLevel, unitInfo, rot3x3, links, seenNames, ref modelCount);
                }
            }
        }

        if (includeMates && doc is IAssemblyDoc asmDoc)
        {
            ExtractAssemblyMateTolerances(asmDoc, axisUnit, sigmaLevel, unitInfo, links, seenNames, ref mateCount);
        }

        return (links, dxCount, modelCount, mateCount);
    }

    static double[]? ExtractRotation3x3(IMathTransform? xf)
    {
        if (xf?.ArrayData is double[] arr && arr.Length >= 9)
            return [arr[0], arr[1], arr[2], arr[3], arr[4], arr[5], arr[6], arr[7], arr[8]];
        return null;
    }

    static double[] TransformDir(double[] dir, double[]? rot3x3)
    {
        double x = dir[0], y = dir[1], z = dir[2];
        if (rot3x3 != null && rot3x3.Length >= 9)
        {
            // SOLIDWORKS IMathTransform ArrayData stores rotation in row/col layout [R00,R01,R02, R10,R11,R12, R20,R21,R22]
            // (transposed in IMathVector.MultiplyTransform). Normalizing guards scaling.
            double nx = rot3x3[0] * x + rot3x3[3] * y + rot3x3[6] * z;
            double ny = rot3x3[1] * x + rot3x3[4] * y + rot3x3[7] * z;
            double nz = rot3x3[2] * x + rot3x3[5] * y + rot3x3[8] * z;
            x = nx; y = ny; z = nz;
        }
        double len = Math.Sqrt(x * x + y * y + z * z);
        return len > 1e-12 ? [x / len, y / len, z / len] : [1, 0, 0];
    }

    void ExtractModelDisplayDimensions(
        IModelDoc2 targetDoc,
        string? namePrefix,
        double[] axisUnit,
        double sigmaLevel,
        StackupUnitSpec unitInfo,
        double[]? rot3x3,
        List<NormalizedToleranceLink> outLinks,
        HashSet<string> seenNames,
        ref int addedCount)
    {
        object? rawAnns = null;
        try { rawAnns = targetDoc.Extension.GetAnnotations(); } catch { }
        if (rawAnns == null) return;

        foreach (IAnnotation ann in Items(rawAnns).OfType<IAnnotation>())
        {
            if (ann.GetType() != (int)swAnnotationType_e.swDisplayDimension)
                continue;
            if (ann.GetSpecificAnnotation() is not IDisplayDimension dispDim)
                continue;
            try
            {
                if (dispDim.IsDimXpert()) continue;
            }
            catch { }

            if (dispDim.GetDimension2(0) is not IDimension dim) continue;
            var tol = dim.Tolerance;
            if (tol == null) continue;

            int tolType = tol.Type;
            if (tolType == (int)swTolType_e.swTolNONE || tolType == (int)swTolType_e.swTolBASIC)
                continue;

            bool dimIsAngular = dim.GetType() == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular
                || dispDim.Type2 == (int)swDimensionType_e.swAngularDimension;
            if (dimIsAngular != unitInfo.IsAngular)
                continue;

            double nomSi = dim.SystemValue;
            if (!TryExtractSwDimensionToleranceSi(dim, tol, tolType, out double plusSi, out double minusSi))
                continue;

            double nom = nomSi * unitInfo.FactorFromMetersOrRad;
            double plus = plusSi * unitInfo.FactorFromMetersOrRad;
            double minus = minusSi * unitInfo.FactorFromMetersOrRad;

            double[]? dirUnit = null;
            try
            {
                if (dim.DimensionLineDirection?.ArrayData is double[] dArr && dArr.Length >= 3)
                {
                    double dLen = InspGeo.VecLen(dArr);
                    if (dLen > 1e-12)
                        dirUnit = TransformDir([dArr[0] / dLen, dArr[1] / dLen, dArr[2] / dLen], rot3x3);
                }
            }
            catch { }

            double projected = dirUnit != null
                ? dirUnit[0] * axisUnit[0] + dirUnit[1] * axisUnit[1] + dirUnit[2] * axisUnit[2]
                : 1.0;
            double[] sensVec = dirUnit ?? [axisUnit[0], axisUnit[1], axisUnit[2]];

            string rawName = dim.FullName ?? dim.Name ?? $"Dim_{outLinks.Count + 1}";
            string linkName = string.IsNullOrEmpty(namePrefix) ? rawName : $"{namePrefix}{rawName}";
            if (!seenNames.Add(linkName)) continue;

            double mid = nom + 0.5 * (plus + minus);
            double halfTol = 0.5 * (plus - minus);
            double stdDev = ComputeContributorStdDev(halfTol, "normal", sigmaLevel);

            outLinks.Add(new NormalizedToleranceLink(
                linkName,
                "model_dimension",
                dimIsAngular ? "angular" : "linear",
                nom,
                plus,
                minus,
                mid,
                halfTol,
                0.0,
                0.0,
                halfTol,
                1.0,
                dirUnit,
                projected,
                sensVec,
                "normal",
                sigmaLevel,
                stdDev,
                dim.GetFeatureOwner()?.Name,
                ((swTolType_e)tolType).ToString()));
            addedCount++;
        }
    }

    static bool TryExtractSwDimensionToleranceSi(
        IDimension dim,
        IDimensionTolerance tol,
        int tolType,
        out double plusSi,
        out double minusSi)
    {
        plusSi = 0;
        minusSi = 0;
        double nom = dim.SystemValue;
        double minVal = 0;
        double maxVal = 0;
        bool hasVals = tol.GetMinValue2(out minVal) != 0 && tol.GetMaxValue2(out maxVal) != 0;
        if (!hasVals)
        {
            try
            {
                minVal = tol.GetMinValue();
                maxVal = tol.GetMaxValue();
                hasVals = true;
            }
            catch { }
        }
        if (!hasVals) return false;

        switch ((swTolType_e)tolType)
        {
            case swTolType_e.swTolSYMMETRIC:
            {
                double sym = Math.Max(Math.Abs(maxVal), Math.Abs(minVal));
                plusSi = sym;
                minusSi = -sym;
                return sym > 0;
            }
            case swTolType_e.swTolBILAT:
            case swTolType_e.swTolFITWITHTOL:
            case swTolType_e.swTolFITTOLONLY:
            case swTolType_e.swTolBLOCK:
            case swTolType_e.swTolGeneral:
                plusSi = maxVal;
                minusSi = minVal <= 0 ? minVal : -minVal;
                return plusSi >= minusSi;
            case swTolType_e.swTolLIMIT:
                plusSi = maxVal - nom;
                minusSi = minVal - nom;
                return plusSi >= minusSi;
            case swTolType_e.swTolMIN:
                plusSi = 0;
                minusSi = minVal <= 0 ? minVal : 0;
                return true;
            case swTolType_e.swTolMAX:
                plusSi = maxVal >= 0 ? maxVal : 0;
                minusSi = 0;
                return true;
            default:
                return false;
        }
    }

    void ExtractAssemblyMateTolerances(
        IAssemblyDoc asmDoc,
        double[] axisUnit,
        double sigmaLevel,
        StackupUnitSpec unitInfo,
        List<NormalizedToleranceLink> outLinks,
        HashSet<string> seenNames,
        ref int mateCount)
    {
        var model = (IModelDoc2)asmDoc;
        IFeature? feat = model.FirstFeature() as IFeature;
        while (feat != null)
        {
            if (feat.GetSpecificFeature2() is IMate2 mate)
            {
                int mType = mate.Type;
                bool isDist = mType == (int)swMateType_e.swMateDISTANCE;
                bool isAng = mType == (int)swMateType_e.swMateANGLE;
                if ((isDist && !unitInfo.IsAngular) || (isAng && unitInfo.IsAngular))
                {
                    var dispDim = mate.DisplayDimension;
                    var dim = dispDim?.GetDimension2(0);
                    double nomSi = dim?.SystemValue ?? 0.0;
                    double minVarSi = mate.MinimumVariation;
                    double maxVarSi = mate.MaximumVariation;

                    double plus = 0, minus = 0;
                    bool hasTol = false;
                    if (dim?.Tolerance is IDimensionTolerance dimTol && dimTol.Type != (int)swTolType_e.swTolNONE)
                    {
                        hasTol = TryExtractSwDimensionToleranceSi(dim, dimTol, dimTol.Type, out double pSi, out double mSi);
                        plus = pSi * unitInfo.FactorFromMetersOrRad;
                        minus = mSi * unitInfo.FactorFromMetersOrRad;
                    }
                    else if (maxVarSi > minVarSi && Math.Abs(maxVarSi - minVarSi) > 1e-12)
                    {
                        hasTol = true;
                        plus = (maxVarSi - nomSi) * unitInfo.FactorFromMetersOrRad;
                        minus = (minVarSi - nomSi) * unitInfo.FactorFromMetersOrRad;
                    }

                    if (hasTol)
                    {
                        double nom = nomSi * unitInfo.FactorFromMetersOrRad;
                        double[]? dirUnit = null;
                        try
                        {
                            if (dim?.DimensionLineDirection?.ArrayData is double[] dArr && dArr.Length >= 3)
                            {
                                double dLen = InspGeo.VecLen(dArr);
                                if (dLen > 1e-12)
                                    dirUnit = [dArr[0] / dLen, dArr[1] / dLen, dArr[2] / dLen];
                            }
                        }
                        catch { }

                        double projected = dirUnit != null
                            ? dirUnit[0] * axisUnit[0] + dirUnit[1] * axisUnit[1] + dirUnit[2] * axisUnit[2]
                            : 1.0;
                        double[] sensVec = dirUnit ?? [axisUnit[0], axisUnit[1], axisUnit[2]];

                        string mName = feat.Name ?? $"Mate_{outLinks.Count + 1}";
                        if (seenNames.Add(mName))
                        {
                            double mid = nom + 0.5 * (plus + minus);
                            double halfTol = 0.5 * (plus - minus);
                            double stdDev = ComputeContributorStdDev(halfTol, "normal", sigmaLevel);
                            outLinks.Add(new NormalizedToleranceLink(
                                mName,
                                "assembly_mate",
                                isAng ? "mate_angle" : "mate_distance",
                                nom,
                                plus,
                                minus,
                                mid,
                                halfTol,
                                0.0,
                                0.0,
                                halfTol,
                                1.0,
                                dirUnit,
                                projected,
                                sensVec,
                                "normal",
                                sigmaLevel,
                                stdDev,
                                mName,
                                ((swMateType_e)mType).ToString()));
                            mateCount++;
                        }
                    }
                }
            }
            feat = feat.GetNextFeature() as IFeature;
        }
    }

    static object BuildNativeStackupReport(
        TolAnalystProbeResult probe,
        IModelDoc2? doc,
        string? docHandle,
        string solveMode,
        string chainOrigin,
        List<NormalizedToleranceLink> links,
        int dimXpertCount,
        int modelDimCount,
        int mateCount,
        double[] axisUnit,
        double? specMin,
        double? specMax,
        double sigmaLevel,
        double benderFactor,
        StackupUnitSpec unitInfo)
    {
        // 1D projected totals along analysisDirection
        double nom1d = 0;
        double mid1d = 0;
        double wcHalf1d = 0;
        double wcMin1d = 0;
        double wcMax1d = 0;
        double var1d = 0;

        // 3D vector accumulators
        double[] nomVec = [0, 0, 0];
        double[] midVec = [0, 0, 0];
        double[] wcHalfVec = [0, 0, 0];
        double[] varVec = [0, 0, 0];

        foreach (var l in links)
        {
            double k = l.ProjectedSensitivity;
            nom1d += k * l.Nominal;
            mid1d += k * l.Midpoint;
            double absK = Math.Abs(k);
            wcHalf1d += absK * l.EffectiveHalfTol;

            double low = l.Midpoint - l.EffectiveHalfTol;
            double high = l.Midpoint + l.EffectiveHalfTol;
            wcMin1d += k >= 0 ? k * low : k * high;
            wcMax1d += k >= 0 ? k * high : k * low;

            double kSigma = k * l.StandardDeviation;
            var1d += kSigma * kSigma;

            for (int a = 0; a < 3; a++)
            {
                double sv = l.SensitivityVector[a];
                nomVec[a] += sv * l.Nominal;
                midVec[a] += sv * l.Midpoint;
                wcHalfVec[a] += Math.Abs(sv) * l.EffectiveHalfTol;
                double s3 = sv * l.StandardDeviation;
                varVec[a] += s3 * s3;
            }
        }

        double rssSigma1d = Math.Sqrt(var1d);
        double rssHalf1d = sigmaLevel * rssSigma1d;
        double rssMin1d = mid1d - rssHalf1d;
        double rssMax1d = mid1d + rssHalf1d;

        double modRssHalf1d = benderFactor * rssHalf1d;
        double modRssMin1d = mid1d - modRssHalf1d;
        double modRssMax1d = mid1d + modRssHalf1d;

        double rss3dSigma = Math.Sqrt(varVec[0] + varVec[1] + varVec[2]);
        double rss3dHalf = sigmaLevel * rss3dSigma;
        double wc3dHalf = Math.Sqrt(wcHalfVec[0] * wcHalfVec[0] + wcHalfVec[1] * wcHalfVec[1] + wcHalfVec[2] * wcHalfVec[2]);

        var exactOffset = solveMode == "3d"
            ? EngineeringMath.MaxOffset(links.Select(l => l.SensitivityVector.Select(v => v * l.EffectiveHalfTol).ToArray()).ToArray())
            : null;

        var contributorRows = links.Select(l =>
        {
            double absK = Math.Abs(l.ProjectedSensitivity);
            double wcContrib = absK * l.EffectiveHalfTol;
            double rssVar = Math.Pow(l.ProjectedSensitivity * l.StandardDeviation, 2);
            double wcPct = wcHalf1d > 1e-15 ? (wcContrib / wcHalf1d) * 100.0 : 0.0;
            double rssPct = var1d > 1e-18 ? (rssVar / var1d) * 100.0 : 0.0;
            return new
            {
                name = l.Name,
                source = l.Source,
                dimensionType = l.DimensionType,
                featureName = l.FeatureName,
                distribution = l.Distribution,
                nominal = Math.Round(l.Nominal, 6),
                plusTol = Math.Round(l.PlusTol, 6),
                minusTol = Math.Round(l.MinusTol, 6),
                geoTol = Math.Round(l.GeoTol, 6),
                bonusTol = Math.Round(l.BonusTol, 6),
                effectiveHalfTol = Math.Round(l.EffectiveHalfTol, 6),
                sensitivity = Math.Round(l.ProjectedSensitivity, 6),
                direction = l.DirectionUnit?.Select(v => Math.Round(v, 6)).ToArray(),
                sensitivityVector = l.SensitivityVector.Select(v => Math.Round(v, 6)).ToArray(),
                nominalContribution = Math.Round(l.ProjectedSensitivity * l.Nominal, 6),
                midpointContribution = Math.Round(l.ProjectedSensitivity * l.Midpoint, 6),
                standardDeviation = Math.Round(l.StandardDeviation, 6),
                wcContribution = Math.Round(wcContrib, 6),
                wcContributionPercent = Math.Round(wcPct, 4),
                rssVariance = Math.Round(rssVar, 9),
                rssContributionPercent = Math.Round(rssPct, 4)
            };
        }).ToArray();

        var topContributors = contributorRows
            .OrderByDescending(c => c.rssContributionPercent)
            .ThenByDescending(c => c.wcContributionPercent)
            .ToArray();

        object? capability = ComputeProcessCapability(
            mid1d, wcMin1d, wcMax1d, rssMin1d, rssMax1d, rssSigma1d, specMin, specMax, unitInfo,
            links.Where(l => l.ProjectedSensitivity != 0 && l.EffectiveHalfTol > 0).ToArray());

        return new
        {
            engine = "tolerance_chain_native",
            tolAnalystAddInInstalled = probe.InteropOrBinaryPresent,
            tolAnalystAddInLoaded = probe.AddInLoaded,
            tolAnalystDiagnostic = probe.Diagnostic,
            mode = solveMode,
            chainOrigin,
            unit = unitInfo.Name,
            siUnit = unitInfo.SiName,
            siScaleFactorToSi = unitInfo.FactorToSi,
            document = doc != null ? new { handle = docHandle, title = doc.GetTitle(), path = doc.GetPathName() } : null,
            analysisDirection = axisUnit.Select(v => Math.Round(v, 8)).ToArray(),
            contributorCount = links.Count,
            sourceCounts = new { dimXpert = dimXpertCount, modelDimension = modelDimCount, mate = mateCount, @explicit = chainOrigin == "explicit_chain" ? links.Count : 0 },
            sigmaLevel,
            benderFactor,
            nominal = Math.Round(nom1d, 6),
            midpoint = Math.Round(mid1d, 6),
            meanShift = Math.Round(mid1d - nom1d, 6),
            nominalSi = nom1d * unitInfo.FactorToSi,
            midpointSi = mid1d * unitInfo.FactorToSi,
            worstCase = new
            {
                min = Math.Round(wcMin1d, 6),
                max = Math.Round(wcMax1d, 6),
                plusMinus = Math.Round(wcHalf1d, 6),
                totalRange = Math.Round(2.0 * wcHalf1d, 6),
                minSi = wcMin1d * unitInfo.FactorToSi,
                maxSi = wcMax1d * unitInfo.FactorToSi,
                plusMinusSi = wcHalf1d * unitInfo.FactorToSi
            },
            rss = new
            {
                sigma = Math.Round(rssSigma1d, 6),
                sigmaLevel,
                plusMinus = Math.Round(rssHalf1d, 6),
                min = Math.Round(rssMin1d, 6),
                max = Math.Round(rssMax1d, 6),
                totalRange = Math.Round(2.0 * rssHalf1d, 6),
                sigmaSi = rssSigma1d * unitInfo.FactorToSi,
                plusMinusSi = rssHalf1d * unitInfo.FactorToSi,
                minSi = rssMin1d * unitInfo.FactorToSi,
                maxSi = rssMax1d * unitInfo.FactorToSi
            },
            modifiedRss = new
            {
                benderFactor,
                plusMinus = Math.Round(modRssHalf1d, 6),
                min = Math.Round(modRssMin1d, 6),
                max = Math.Round(modRssMax1d, 6)
            },
            vector3D = solveMode == "3d"
                ? new
                {
                    nominalVector = nomVec.Select(v => Math.Round(v, 6)).ToArray(),
                    midpointVector = midVec.Select(v => Math.Round(v, 6)).ToArray(),
                    nominalMagnitude = Math.Round(InspGeo.VecLen(nomVec), 6),
                    midpointMagnitude = Math.Round(InspGeo.VecLen(midVec), 6),
                    worstCaseAxesPlusMinus = wcHalfVec.Select(v => Math.Round(v, 6)).ToArray(),
                    worstCaseResultantPlusMinus = exactOffset,
                    worstCaseResultantMethod = exactOffset.HasValue ? "exact_vertices" : "upper_bound_only",
                    worstCaseResultantUpperBound = wc3dHalf,
                    note = "最大偏移量相对中点向量。独立变化项超过 16 个时仅给出轴向包络上界。RSS 合量是偏移向量的均方根。",
                    rssAxesSigma = varVec.Select(v => Math.Round(Math.Sqrt(v), 6)).ToArray(),
                    rssAxesPlusMinus = varVec.Select(v => Math.Round(sigmaLevel * Math.Sqrt(v), 6)).ToArray(),
                    rssResultantSigma = Math.Round(rss3dSigma, 6),
                    rssResultantPlusMinus = Math.Round(rss3dHalf, 6)
                }
                : null,
            capability,
            contributors = contributorRows,
            topContributors
        };
    }

    static object? ComputeProcessCapability(
        double mean,
        double wcMin,
        double wcMax,
        double rssMin,
        double rssMax,
        double sigma,
        double? lsl,
        double? usl,
        StackupUnitSpec unitInfo,
        NormalizedToleranceLink[] varying)
    {
        if (!lsl.HasValue && !usl.HasValue)
            return null;

        bool wcPass = (!lsl.HasValue || wcMin >= lsl.Value - 1e-12) && (!usl.HasValue || wcMax <= usl.Value + 1e-12);
        bool rssPass = (!lsl.HasValue || rssMin >= lsl.Value - 1e-12) && (!usl.HasValue || rssMax <= usl.Value + 1e-12);

        double? cp = null;
        double? cpu = null;
        double? cpl = null;
        double? cpk = null;
        double? zUpper = null;
        double? zLower = null;
        double yieldProb;

        bool allNormal = varying.All(l => l.Distribution == "normal");
        string yieldMethod = "deterministic";
        if (sigma <= 0)
        {
            bool inside = (!lsl.HasValue || mean >= lsl.Value) && (!usl.HasValue || mean <= usl.Value);
            yieldProb = inside ? 1.0 : 0.0;
        }
        else
        {
            double pUpper = 1.0;
            double pLower = 0.0;
            if (usl.HasValue)
            {
                zUpper = (usl.Value - mean) / sigma;
                cpu = zUpper / 3.0;
                pUpper = NormalCdf(zUpper.Value);
            }
            if (lsl.HasValue)
            {
                zLower = (mean - lsl.Value) / sigma;
                cpl = zLower / 3.0;
                pLower = NormalCdf(-zLower.Value);
            }
            if (usl.HasValue && lsl.HasValue)
                cp = (usl.Value - lsl.Value) / (6.0 * sigma);

            cpk = (cpu, cpl) switch
            {
                (double u, double l) => Math.Min(u, l),
                (double u, null) => u,
                (null, double l) => l,
                _ => null
            };
            yieldMethod = allNormal ? "normal_model" : "normal_approximation";
            yieldProb = Math.Clamp(pUpper - pLower, 0.0, 1.0);
            if (varying.Length == 1 && !allNormal)
            {
                var link = varying[0];
                double half = Math.Abs(link.ProjectedSensitivity) * link.EffectiveHalfTol;
                double Cdf(double x) => EngineeringMath.BoundedCdf(link.Distribution, (x - mean) / half);
                yieldProb = (usl.HasValue ? Cdf(usl.Value) : 1) - (lsl.HasValue ? Cdf(lsl.Value) : 0);
                yieldMethod = "exact_" + link.Distribution;
            }
            else if (varying.All(l => l.Distribution is "uniform" or "triangular") &&
                (wcPass || usl <= wcMin || lsl >= wcMax))
            {
                yieldProb = wcPass ? 1 : 0;
                yieldMethod = "bounded_support";
            }
        }

        double rejectProb = Math.Clamp(1.0 - yieldProb, 0.0, 1.0);
        return new
        {
            specMin = lsl.HasValue ? Math.Round(lsl.Value, 6) : (double?)null,
            specMax = usl.HasValue ? Math.Round(usl.Value, 6) : (double?)null,
            specMinSi = lsl.HasValue ? lsl.Value * unitInfo.FactorToSi : (double?)null,
            specMaxSi = usl.HasValue ? usl.Value * unitInfo.FactorToSi : (double?)null,
            yieldMethod,
            assumptions = "基于输入公差与独立、居中分布假设的轴向估计。Cp/Cpk 是设计推算，非实测过程能力。非正态组合的正态近似可能偏离真实良率。",
            measuredProcess = false,
            wcPassesSpec = wcPass,
            rssPassesSpec = rssPass,
            cp = cp.HasValue ? Math.Round(cp.Value, 4) : (double?)null,
            cpu = cpu.HasValue ? Math.Round(cpu.Value, 4) : (double?)null,
            cpl = cpl.HasValue ? Math.Round(cpl.Value, 4) : (double?)null,
            cpk = cpk.HasValue ? Math.Round(cpk.Value, 4) : (double?)null,
            zUpper = zUpper.HasValue ? Math.Round(zUpper.Value, 4) : (double?)null,
            zLower = zLower.HasValue ? Math.Round(zLower.Value, 4) : (double?)null,
            yieldPercent = Math.Round(yieldProb * 100.0, 6),
            rejectPercent = Math.Round(rejectProb * 100.0, 6),
            dpmo = Math.Round(rejectProb * 1_000_000.0, 2)
        };
    }

    // Standard normal CDF Phi(z) using Abramowitz & Stegun 7.1.26 erf approximation (max error < 1.5e-7).
    static double NormalCdf(double z)
    {
        if (double.IsNaN(z)) return double.NaN;
        if (z <= -38.0) return 0.0;
        if (z >= 38.0) return 1.0;

        double x = z / Math.Sqrt(2.0);
        int sign = x < 0 ? -1 : 1;
        double ax = Math.Abs(x);
        const double p = 0.3275911;
        const double a1 = 0.254829592;
        const double a2 = -0.284496736;
        const double a3 = 1.421413741;
        const double a4 = -1.453152027;
        const double a5 = 1.061405429;
        double t = 1.0 / (1.0 + p * ax);
        double poly = ((((a5 * t + a4) * t + a3) * t + a2) * t + a1) * t;
        double erf = sign * (1.0 - poly * Math.Exp(-ax * ax));
        return 0.5 * (1.0 + erf);
    }

    static object FormatLinkSummary(NormalizedToleranceLink l) => new
    {
        name = l.Name,
        source = l.Source,
        dimensionType = l.DimensionType,
        featureName = l.FeatureName,
        rawType = l.RawType,
        nominal = Math.Round(l.Nominal, 6),
        plusTol = Math.Round(l.PlusTol, 6),
        minusTol = Math.Round(l.MinusTol, 6),
        effectiveHalfTol = Math.Round(l.EffectiveHalfTol, 6),
        sensitivity = Math.Round(l.ProjectedSensitivity, 6),
        direction = l.DirectionUnit?.Select(v => Math.Round(v, 6)).ToArray()
    };

    static string? TryGetString(JsonElement obj, string prop)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    static double? TryGetDouble(JsonElement obj, string prop)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v) && double.IsFinite(v))
            return v;
        return null;
    }

    static double[]? TryGetVector3(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != 3)
            return null;
        double[] vec = new double[3];
        int i = 0;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out double v) || !double.IsFinite(v))
                return null;
            vec[i++] = v;
        }
        return vec;
    }

    // ======================== 3. JIT-Isolated SolidWorks.Interop.swdimxpert Bridge ========================

    // ALL references to SolidWorks.Interop.swdimxpert strong types are strictly isolated inside this static class
    // and every member carries [MethodImpl(MethodImplOptions.NoInlining)] so missing optional interop DLLs never fail JIT.
    static class DimXpertBridge
    {
        const double RadToDeg = 180.0 / Math.PI;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Execute(
            SwWorker worker,
            IModelDoc2 doc,
            string docHandle,
            string act,
            string cfgName,
            bool createSchema,
            string[]? entities,
            string[]? datumEntities,
            string? partType,
            string? toleranceType,
            string? patternType,
            int? polarPatternHoleCount,
            bool scopeAllFeature,
            string[]? featureFilters,
            string[]? featureSelector,
            string? dimensionPosition,
            string? dimensionPosition2,
            double? datumLengthMm,
            double[]? textPositionMm,
            string? datumIdentifier,
            string? gtolType,
            double? toleranceMm,
            bool? diameterZone,
            string? materialCondition,
            string[]? datums,
            bool findAll,
            bool? showToleranceStatus,
            string? importFilename,
            string? importConfiguration,
            string? schemaName,
            string? schemaDescription,
            string? schemaComment,
            string? treeDisplay)
        {
            DimXpertManager? mgr = null;
            try { mgr = doc.Extension.get_DimXpertManager(cfgName, createSchema); } catch { }
            var dxPart = mgr?.DimXpertPart as IDimXpertPart;

            if (act == "inspect")
                return BuildInspectPayload(worker, doc, docHandle, cfgName, mgr, dxPart);

            if (act == "delete_all")
            {
                if (dxPart == null)
                {
                    return new
                    {
                        action = act,
                        document = new { handle = docHandle, title = doc.GetTitle(), configuration = cfgName },
                        hadSchema = false,
                        deleted = true,
                        previousFeatureCount = 0,
                        previousAnnotationCount = 0
                    };
                }

                int prevFeat = dxPart.GetFeatureCount();
                int prevAnn = dxPart.GetAnnotationCount();
                bool deleted = dxPart.DeleteAllTolerances();
                try { doc.EditRebuild3(); } catch { }
                return new
                {
                    action = act,
                    document = new { handle = docHandle, title = doc.GetTitle(), configuration = cfgName },
                    hadSchema = true,
                    deleted,
                    previousFeatureCount = prevFeat,
                    previousAnnotationCount = prevAnn,
                    remainingFeatureCount = dxPart.GetFeatureCount(),
                    remainingAnnotationCount = dxPart.GetAnnotationCount()
                };
            }

            if (mgr == null || dxPart == null)
                throw new InvalidOperationException($"无法获取配置 \"{cfgName}\" 的 DimXpertPart 管理器。");

            switch (act)
            {
                case "configure_schema":
                {
                    if (!string.IsNullOrWhiteSpace(schemaName)) mgr.SchemaName = schemaName!;
                    if (schemaDescription != null) mgr.SchemaDescription = schemaDescription;
                    if (schemaComment != null) mgr.SchemaComment = schemaComment;
                    if (!string.IsNullOrWhiteSpace(treeDisplay)) mgr.TreeDisplay = (int)ParseTreeDisplay(treeDisplay!);
                    return BuildInspectPayload(worker, doc, docHandle, cfgName, mgr, dxPart, act);
                }
                case "show_tolerance_status":
                {
                    bool enable = showToleranceStatus ?? !dxPart.ShowToleranceStatus;
                    dxPart.ShowToleranceStatus = enable;
                    try { doc.EditRebuild3(); } catch { }
                    return new
                    {
                        action = act,
                        document = new { handle = docHandle, title = doc.GetTitle(), configuration = cfgName },
                        showToleranceStatus = dxPart.ShowToleranceStatus
                    };
                }
                case "import_scheme":
                {
                    Need(!string.IsNullOrWhiteSpace(importFilename), "import_scheme 操作需要提供 importFilename（源零件文件路径）。");
                    string absPath = Path.GetFullPath(importFilename!);
                    Need(File.Exists(absPath), $"importFilename 文件不存在：{absPath}");
                    string srcCfg = string.IsNullOrWhiteSpace(importConfiguration) ? "Default" : importConfiguration!.Trim();
                    bool ok = dxPart.ImportScheme(absPath, srcCfg);
                    Need(ok, $"ImportScheme 导入失败（file={absPath}, configuration={srcCfg}）。");
                    try { doc.EditRebuild3(); } catch { }
                    return BuildInspectPayload(worker, doc, docHandle, cfgName, mgr, dxPart, act);
                }
                case "auto_scheme":
                {
                    var opt = dxPart.GetAutoDimSchemeOption()
                        ?? throw new InvalidOperationException("无法创建 IDimXpertAutoDimSchemeOption。");
                    if (!string.IsNullOrWhiteSpace(partType))
                        opt.PartType = (int)ParseAutoPartType(partType!);
                    if (!string.IsNullOrWhiteSpace(toleranceType))
                        opt.ToleranceType = (int)ParseAutoTolType(toleranceType!);
                    if (!string.IsNullOrWhiteSpace(patternType))
                        opt.PatternType = (int)ParseAutoPatternType(patternType!);
                    if (polarPatternHoleCount.HasValue)
                    {
                        Need(polarPatternHoleCount.Value >= 1, "polarPatternHoleCount 必须 >= 1。");
                        opt.PolarPatternHoleCount = polarPatternHoleCount.Value;
                    }
                    if (featureFilters is { Length: > 0 })
                        opt.FeatureFilters = ParseFeatureFilters(featureFilters);

                    int preFeat = dxPart.GetFeatureCount();
                    int preAnn = dxPart.GetAnnotationCount();

                    doc.ClearSelection2(true);
                    bool hasDatumPreSelect = datumEntities is { Length: > 0 };
                    bool hasScopeSelect = entities is { Length: > 0 };
                    opt.ScopeAllFeature = scopeAllFeature && !hasScopeSelect;

                    if (hasDatumPreSelect)
                        SelectDatumSequence(worker, doc, dxPart, datumEntities!);
                    if (hasScopeSelect)
                        SelectDimXpertTargets(worker, doc, dxPart, entities!, mark: 0, append: hasDatumPreSelect);

                    // SOLIDWORKS 2025 COM AutoDimensionScheme may return false even when features/annotations were created.
                    bool ok = dxPart.AutoDimensionScheme(opt);
                    bool createdDelta = dxPart.GetFeatureCount() > preFeat || dxPart.GetAnnotationCount() > preAnn;

                    if (!ok && !createdDelta && hasDatumPreSelect && !hasScopeSelect)
                    {
                        doc.ClearSelection2(true);
                        SelectDimXpertTargets(worker, doc, dxPart, datumEntities!, mark: 0, append: false);
                        ok = dxPart.AutoDimensionScheme(opt);
                        createdDelta = dxPart.GetFeatureCount() > preFeat || dxPart.GetAnnotationCount() > preAnn;
                    }

                    if (!ok && !hasDatumPreSelect && !hasScopeSelect && scopeAllFeature
                        && preAnn == 0 && dxPart.GetAnnotationCount() <= preAnn + 1 && CountDatums(dxPart) == 0)
                    {
                        if (TrySelectOrthogonalPlanarDatums(doc))
                        {
                            opt.ScopeAllFeature = true;
                            ok = dxPart.AutoDimensionScheme(opt);
                            createdDelta = dxPart.GetFeatureCount() > preFeat || dxPart.GetAnnotationCount() > preAnn;
                        }
                    }

                    Need(ok || createdDelta, "DimXpert AutoDimensionScheme 执行失败，请确认模型包含可识别的几何特征或通过 datumEntities 指定合法基准面。");
                    try { doc.EditRebuild3(); } catch { }

                    var result = BuildInspectPayload(worker, doc, docHandle, cfgName, mgr, dxPart, act);
                    return new
                    {
                        action = act,
                        succeeded = true,
                        comReturnValue = ok,
                        previousFeatureCount = preFeat,
                        previousAnnotationCount = preAnn,
                        autoSchemeOptions = new
                        {
                            partType = ((swDimXpertAutoDimSchemePartType_e)opt.PartType).ToString(),
                            toleranceType = ((swDimXpertAutoDimSchemeToleranceType_e)opt.ToleranceType).ToString(),
                            patternType = ((swDimXpertAutoDimSchemePatternType_e)opt.PatternType).ToString(),
                            polarPatternHoleCount = opt.PolarPatternHoleCount,
                            scopeAllFeature = opt.ScopeAllFeature,
                            featureFiltersMask = opt.FeatureFilters
                        },
                        schema = result
                    };
                }
                case "insert_datum":
                case "insert_size":
                case "insert_location":
                case "insert_basic":
                case "insert_angle":
                case "insert_pattern":
                {
                    Need(entities is { Length: > 0 }, $"{act} 操作需要提供至少 1 个目标实体句柄/特征名（entities）。");
                    if (act is "insert_location" or "insert_angle")
                        Need(entities!.Length >= 2, $"{act} 操作通常需要提供 2 个实体/特征句柄（起点与目标）。");

                    var opt = BuildDimensionOption(
                        dxPart,
                        featureSelector,
                        dimensionPosition,
                        dimensionPosition2,
                        datumLengthMm,
                        textPositionMm);

                    int preFeat = dxPart.GetFeatureCount();
                    int preAnn = dxPart.GetAnnotationCount();
                    var prevAnnNames = CollectAnnotationNames(worker, dxPart);
                    doc.ClearSelection2(true);
                    SelectDimXpertTargets(worker, doc, dxPart, entities!, mark: 0, append: false);

                    bool ok = InvokeInsertAction(dxPart, opt, act, patternType, findAll);
                    bool createdDelta = dxPart.GetFeatureCount() > preFeat || dxPart.GetAnnotationCount() > preAnn;
                    if (!ok && !createdDelta && featureSelector == null)
                    {
                        int[]? guessed = GuessSelectorsFromSelection(doc);
                        if (guessed != null)
                        {
                            opt.FeatureSelectorOptions = guessed;
                            ok = InvokeInsertAction(dxPart, opt, act, patternType, findAll);
                            createdDelta = dxPart.GetFeatureCount() > preFeat || dxPart.GetAnnotationCount() > preAnn;
                        }
                    }

                    Need(ok || createdDelta, $"{act} 执行失败，请检查所选几何实体类型与数量是否符合 DimXpert 要求。");

                    if (act == "insert_datum" && !string.IsNullOrWhiteSpace(datumIdentifier))
                        TryApplyDatumIdentifier(worker, dxPart, prevAnnNames, datumIdentifier!.Trim());

                    try { doc.EditRebuild3(); } catch { }
                    return BuildInsertResult(worker, doc, docHandle, cfgName, dxPart, act, prevAnnNames);
                }
                case "insert_gtol":
                {
                    Need(entities is { Length: > 0 }, "insert_gtol 操作需要提供至少 1 个目标实体句柄/特征名（entities）。");
                    var gType = ParseGtolType(gtolType ?? "position");

                    var prevAnnNames = CollectAnnotationNames(worker, dxPart);
                    doc.ClearSelection2(true);
                    SelectDimXpertTargets(worker, doc, dxPart, entities!, mark: 0, append: false, preferFaces: true);

                    DimXpertAnnotation? created = dxPart.InsertGtol((int)gType);
                    Need(created != null, $"InsertGtol(type={gType}) 返回 null，请确认所选实体允许添加 {gType} 几何公差。");

                    IGtol? swGtol = FindDisplayGtol(doc, created!);
                    if (swGtol != null)
                        ConfigureGtolFrame(doc, dxPart, gType, swGtol, toleranceMm, diameterZone, materialCondition, datums);

                    try { doc.EditRebuild3(); } catch { }
                    return BuildInsertResult(worker, doc, docHandle, cfgName, dxPart, act, prevAnnNames);
                }
                default:
                    throw new ArgumentException($"未处理的 DimXpert action: {act}");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static List<NormalizedToleranceLink> ExtractToleranceLinks(
            IModelDoc2 doc,
            string cfgName,
            string? prefix,
            double[] axisUnit,
            double sigmaLevel,
            StackupUnitSpec unitInfo,
            double[]? rot3x3 = null)
        {
            var links = new List<NormalizedToleranceLink>();
            DimXpertManager? mgr = null;
            try { mgr = doc.Extension.get_DimXpertManager(cfgName, false); } catch { }
            if (mgr?.DimXpertPart is not IDimXpertPart dxPart)
                return links;

            // Gather geometric tolerances keyed by owning feature name so positional/profile bands can attach as bonus/geo context.
            var gtolByFeature = new Dictionary<string, (double TolMm, string Label)>(StringComparer.OrdinalIgnoreCase);
            object? rawAnns = null;
            try { rawAnns = dxPart.GetAnnotations(); } catch { }
            if (rawAnns is not Array arr) return links;

            foreach (var obj in arr)
            {
                if (obj is not IDimXpertAnnotation ann || ann.IsSuppressed()) continue;
                if (ann is IDimXpertTolerance tol && ann.Feature != null)
                {
                    string fName = ann.Feature.Name ?? "";
                    if (!string.IsNullOrEmpty(fName) && tol.Tolerance > 0)
                    {
                        if (!gtolByFeature.TryGetValue(fName, out var prev) || tol.Tolerance > prev.TolMm)
                            gtolByFeature[fName] = (tol.Tolerance, ann.Type.ToString());
                    }
                }
            }

            foreach (var obj in arr)
            {
                if (obj is not IDimXpertAnnotation ann || ann.IsSuppressed()) continue;
                if (ann is not IDimXpertDimensionTolerance dimTol) continue;

                bool isAng = IsAngularAnnotation(ann);
                if (isAng != unitInfo.IsAngular) continue;

                // SolidWorks.Interop.swdimxpert getters return linear values in mm and angular values in radians.
                double rawToUnit = isAng ? (1.0 / unitInfo.FactorToSi) : (0.001 / unitInfo.FactorToSi);
                double nomRaw = dimTol.GetNominalValue();
                if (!TryReadDimTolLimitsRaw(dimTol, nomRaw, out double upperRaw, out double lowerRaw))
                    continue;

                double plusRaw = upperRaw - nomRaw;
                double minusRaw = lowerRaw - nomRaw;
                double nom = nomRaw * rawToUnit;
                double plus = plusRaw * rawToUnit;
                double minus = minusRaw * rawToUnit;

                double[]? dirUnit = TryGetAnnotationDirectionVector(ann, rot3x3);
                double projected = dirUnit != null
                    ? dirUnit[0] * axisUnit[0] + dirUnit[1] * axisUnit[1] + dirUnit[2] * axisUnit[2]
                    : 1.0;
                double[] sensVec = dirUnit ?? [axisUnit[0], axisUnit[1], axisUnit[2]];

                double geoTol = 0.0;
                string? featName = ann.Feature?.Name;
                if (!unitInfo.IsAngular && !string.IsNullOrEmpty(featName) && gtolByFeature.TryGetValue(featName, out var geo))
                    geoTol = geo.TolMm * (0.001 / unitInfo.FactorToSi);

                double mid = nom + 0.5 * (plus + minus);
                double baseHalf = 0.5 * (plus - minus);
                double effHalf = baseHalf + 0.5 * geoTol;
                string dist = ann.IsStatistical() ? "normal" : "normal";
                double stdDev = ComputeContributorStdDev(effHalf, dist, sigmaLevel);

                string linkName = string.IsNullOrEmpty(prefix) ? (ann.Name ?? "DimXpertDim") : $"{prefix}{ann.Name}";
                links.Add(new NormalizedToleranceLink(
                    linkName,
                    "dimxpert",
                    isAng ? "dimxpert_angular" : "dimxpert_linear",
                    nom,
                    plus,
                    minus,
                    mid,
                    baseHalf,
                    geoTol,
                    0.0,
                    effHalf,
                    1.0,
                    dirUnit,
                    projected,
                    sensVec,
                    dist,
                    sigmaLevel,
                    stdDev,
                    featName,
                    dimTol.DimensionType.ToString()));
            }

            return links;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool TryReadDimTolLimitsRaw(
            IDimXpertDimensionTolerance dt,
            double nomRaw,
            out double upperRaw,
            out double lowerRaw)
        {
            upperRaw = nomRaw;
            lowerRaw = nomRaw;
            if (dt.DimensionType == swDimXpertDimensionToleranceType_e.swDimXpertDimTolType_NoTolerance)
                return false;

            double u = 0, l = 0;
            if (dt.GetUpperAndLowerLimit(ref u, ref l) && u >= l)
            {
                upperRaw = u;
                lowerRaw = l;
                return true;
            }

            double p = 0, m = 0;
            if (dt.GetPlusAndMinusTolerance(ref p, ref m))
            {
                double hi = nomRaw + Math.Abs(p);
                double lo = m <= 0 ? nomRaw + m : nomRaw - Math.Abs(m);
                if (hi >= lo)
                {
                    upperRaw = hi;
                    lowerRaw = lo;
                    return true;
                }
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static double[]? TryGetAnnotationDirectionVector(IDimXpertAnnotation ann, double[]? rot3x3)
        {
            double i = 0, j = 0, k = 0, u0 = 0, u1 = 0, u2 = 0, r0 = 0;
            bool ok = false;
            if (ann is IDimXpertDistanceBetweenDimTol dist)
                ok = dist.GetDirectionVector(ref i, ref j, ref k);
            else if (ann is IDimXpertCompositeDistanceBetweenDimTol compDist)
                ok = compDist.GetDirectionVector(ref i, ref j, ref k);
            else if (ann is IDimXpertAngleBetweenDimTol ang)
                ok = ang.GetDirectionVector(ref i, ref j, ref k);
            else if (ann.Feature is IDimXpertPlaneFeature pf)
                ok = pf.GetNominalPlane(ref u0, ref u1, ref u2, ref i, ref j, ref k);
            else if (ann.Feature is IDimXpertCylinderFeature cf)
                ok = cf.GetNominalCylinder(ref r0, ref u0, ref u1, ref u2, ref i, ref j, ref k);

            if (!ok) return null;
            double len = Math.Sqrt(i * i + j * j + k * k);
            if (len <= 1e-12) return null;
            return TransformDir([i / len, j / len, k / len], rot3x3);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object BuildInspectPayload(
            SwWorker worker,
            IModelDoc2 doc,
            string docHandle,
            string cfgName,
            DimXpertManager? mgr,
            IDimXpertPart? dxPart,
            string actionName = "inspect")
        {
            int docLenUnit = -1;
            try { docLenUnit = doc.LengthUnit; } catch { }

            if (mgr == null || dxPart == null)
            {
                return new
                {
                    action = actionName,
                    hasSchema = false,
                    document = new { handle = docHandle, title = doc.GetTitle(), path = doc.GetPathName(), configuration = cfgName, docLengthUnit = ((swLengthUnit_e)docLenUnit).ToString() },
                    units = new { linear = "mm", siLinear = "m", angular = "deg", siAngular = "rad" },
                    featureCount = 0,
                    annotationCount = 0,
                    datumCount = 0,
                    dimensionToleranceCount = 0,
                    geometricToleranceCount = 0,
                    features = Array.Empty<object>(),
                    datums = Array.Empty<object>(),
                    dimensionTolerances = Array.Empty<object>(),
                    geometricTolerances = Array.Empty<object>(),
                    blockTolerances = (object?)null
                };
            }

            object? blockTolPayload = ReadBlockTolerances(doc, dxPart);

            var featureList = new List<object>();
            foreach (var obj in Items(dxPart.GetFeatures()))
            {
                if (obj is IDimXpertFeature feat)
                    featureList.Add(PackFeature(worker, docHandle, feat));
            }

            var datumList = new List<object>();
            var dimTolList = new List<object>();
            var geoTolList = new List<object>();
            var otherAnns = new List<object>();

            foreach (var obj in Items(dxPart.GetAnnotations()))
            {
                if (obj is not IDimXpertAnnotation ann) continue;
                var packed = PackAnnotation(worker, docHandle, ann, out string category);
                switch (category)
                {
                    case "datum": datumList.Add(packed); break;
                    case "dimension_tolerance": dimTolList.Add(packed); break;
                    case "geometric_tolerance": geoTolList.Add(packed); break;
                    default: otherAnns.Add(packed); break;
                }
            }

            return new
            {
                action = actionName,
                hasSchema = true,
                document = new { handle = docHandle, title = doc.GetTitle(), path = doc.GetPathName(), configuration = cfgName, docLengthUnit = ((swLengthUnit_e)docLenUnit).ToString() },
                units = new { linear = "mm", siLinear = "m", angular = "deg", siAngular = "rad" },
                schema = new
                {
                    name = mgr.SchemaName,
                    description = mgr.SchemaDescription,
                    comment = mgr.SchemaComment,
                    treeDisplay = ((swDimXpertTreeDisplay_e)mgr.TreeDisplay).ToString(),
                    showToleranceStatus = dxPart.ShowToleranceStatus
                },
                featureCount = featureList.Count,
                annotationCount = datumList.Count + dimTolList.Count + geoTolList.Count + otherAnns.Count,
                datumCount = datumList.Count,
                dimensionToleranceCount = dimTolList.Count,
                geometricToleranceCount = geoTolList.Count,
                blockTolerances = blockTolPayload,
                features = featureList,
                datums = datumList,
                dimensionTolerances = dimTolList,
                geometricTolerances = geoTolList,
                otherAnnotations = otherAnns
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object? ReadBlockTolerances(IModelDoc2 doc, IDimXpertPart dxPart)
        {
            var bt = dxPart.GetBlockTolerances();
            if (bt == null) return null;

            string? isoType = null;
            var isoEnum = swDimXpertISO2768PartType_e.swDimXpertISO2768PartType_unknown;
            if (bt.GetISO2768PartType(ref isoEnum))
                isoType = isoEnum.ToString();

            double l1 = 0, l2 = 0, l3 = 0, ang = 0;
            int l1p = 0, l2p = 0, l3p = 0;
            bool hasVals = bt.GetToleranceValues(
                ref l1, ref l1p,
                ref l2, ref l2p,
                ref l3, ref l3p,
                ref ang);

            // User preferences always store linear values in SI meters and angular values in SI radians.
            double? prefL1Mm = null, prefL2Mm = null, prefL3Mm = null, prefAngDeg = null;
            try
            {
                var ext = doc.Extension;
                prefL1Mm = Math.Round(ext.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swPartDimXpertLengthUnitTol1Value, 0) * 1000.0, 6);
                prefL2Mm = Math.Round(ext.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swPartDimXpertLengthUnitTol2Value, 0) * 1000.0, 6);
                prefL3Mm = Math.Round(ext.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swPartDimXpertLengthUnitTol3Value, 0) * 1000.0, 6);
                prefAngDeg = Math.Round(ext.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swPartDimXpertAngularUnitTolValue, 0) * RadToDeg, 6);
            }
            catch { }

            return new
            {
                type = bt.Type.ToString(),
                iso2768Class = isoType,
                hasValues = hasVals,
                linear1Mm = hasVals ? Math.Round(l1, 6) : (double?)null,
                linear1Precision = hasVals ? l1p : (int?)null,
                linear2Mm = hasVals ? Math.Round(l2, 6) : (double?)null,
                linear2Precision = hasVals ? l2p : (int?)null,
                linear3Mm = hasVals ? Math.Round(l3, 6) : (double?)null,
                linear3Precision = hasVals ? l3p : (int?)null,
                angularDeg = hasVals ? Math.Round(ang * RadToDeg, 6) : (double?)null,
                rawLinear1 = hasVals ? l1 : (double?)null,
                rawLinear2 = hasVals ? l2 : (double?)null,
                rawLinear3 = hasVals ? l3 : (double?)null,
                rawAngular = hasVals ? ang : (double?)null,
                userPrefLinear1Mm = prefL1Mm,
                userPrefLinear2Mm = prefL2Mm,
                userPrefLinear3Mm = prefL3Mm,
                userPrefAngularDeg = prefAngDeg
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object PackFeature(SwWorker worker, string docHandle, IDimXpertFeature feat)
        {
            string? modelFeatName = null;
            try { modelFeatName = (feat.GetModelFeature() as IFeature)?.Name; } catch { }

            var appliedAnnNames = new List<string>();
            foreach (var a in Items(feat.GetAppliedAnnotations()))
                if (a is IDimXpertAnnotation da && !string.IsNullOrEmpty(da.Name)) appliedAnnNames.Add(da.Name);

            object? geometry = ExtractFeatureGeometry(feat);

            return new
            {
                handle = worker.Ref(feat, docHandle),
                name = feat.Name,
                type = feat.Type.ToString(),
                suppressed = feat.IsSuppressed(),
                faceCount = feat.GetFaceCount(),
                appliedAnnotationCount = feat.GetAppliedAnnotationCount(),
                appliedAnnotations = appliedAnnNames,
                combinedAnnotation = feat.IsCombinedAnnotation(),
                modelFeatureName = modelFeatName,
                geometry
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object? ExtractFeatureGeometry(IDimXpertFeature feat)
        {
            // SolidWorks.Interop.swdimxpert feature geometry getters return linear values in mm and angles in radians.
            double px = 0, py = 0, pz = 0, pi = 0, pj = 0, pk = 0;
            if (feat is IDimXpertPlaneFeature pf && pf.GetNominalPlane(ref px, ref py, ref pz, ref pi, ref pj, ref pk))
                return new { originMm = Round3(px, py, pz), normal = Vec3(pi, pj, pk) };

            double cr = 0, cx = 0, cy = 0, cz = 0, ci = 0, cj = 0, ck = 0;
            if (feat is IDimXpertCylinderFeature cf && cf.GetNominalCylinder(ref cr, ref cx, ref cy, ref cz, ref ci, ref cj, ref ck))
            {
                bool isThr = false;
                string thrDesig = "";
                double thrDepthMm = 0;
                try { cf.GetThread(ref isThr, ref thrDesig, ref thrDepthMm); } catch { }
                return new
                {
                    inner = cf.Inner,
                    radiusMm = Math.Round(cr, 6),
                    diameterMm = Math.Round(cr * 2.0, 6),
                    centerMm = Round3(cx, cy, cz),
                    axis = Vec3(ci, cj, ck),
                    isThreaded = isThr,
                    threadDesignation = string.IsNullOrEmpty(thrDesig) ? null : thrDesig,
                    threadDepthMm = isThr ? Math.Round(thrDepthMm, 6) : (double?)null
                };
            }

            double cAng = 0, kx = 0, ky = 0, kz = 0, ki = 0, kj = 0, kk = 0;
            if (feat is IDimXpertConeFeature cone && cone.GetNominalCone(ref cAng, ref kx, ref ky, ref kz, ref ki, ref kj, ref kk))
                return new { inner = cone.Inner, halfAngleDeg = Math.Round(cAng * RadToDeg, 6), apexMm = Round3(kx, ky, kz), axis = Vec3(ki, kj, kk) };

            double sr = 0, sx = 0, sy = 0, sz = 0;
            if (feat is IDimXpertSphereFeature sf && sf.GetNominalSphere(ref sr, ref sx, ref sy, ref sz))
                return new { inner = sf.Inner, radiusMm = Math.Round(sr, 6), diameterMm = Math.Round(sr * 2.0, 6), centerMm = Round3(sx, sy, sz) };

            if (feat is IDimXpertFilletFeature ff)
                return new { inner = ff.Inner, radiusMm = Math.Round(ff.Radius, 6) };

            if (feat is IDimXpertChamferFeature ch)
                return new
                {
                    chamferType = ch.ChamferType.ToString(),
                    angleType = ch.AngleType.ToString(),
                    distance1Mm = Math.Round(ch.Distance1, 6),
                    distance2Mm = Math.Round(ch.Distance2, 6),
                    angleDeg = Math.Round(ch.Angle * RadToDeg, 6)
                };

            double ww = 0, wx = 0, wy = 0, wz = 0, wi = 0, wj = 0, wk = 0;
            if (feat is IDimXpertCompoundWidthFeature cw && cw.GetNominalCompoundWidth(ref ww, ref wx, ref wy, ref wz, ref wi, ref wj, ref wk))
                return new { inner = cw.Inner, widthMm = Math.Round(ww, 6), centerMm = Round3(wx, wy, wz), normal = Vec3(wi, wj, wk) };

            double sw = 0, sl = 0, sx2 = 0, sy2 = 0, sz2 = 0, si = 0, sj = 0, sk = 0, li = 0, lj = 0, lk = 0;
            if (feat is IDimXpertCompoundClosedSlot3DFeature cs && cs.GetNominalClosedSlot(ref sw, ref sl, ref sx2, ref sy2, ref sz2, ref si, ref sj, ref sk, ref li, ref lj, ref lk))
                return new { blind = cs.Blind, widthMm = Math.Round(sw, 6), lengthMm = Math.Round(sl, 6), centerMm = Round3(sx2, sy2, sz2), normal = Vec3(si, sj, sk), longitude = Vec3(li, lj, lk) };

            double nw = 0, nl = 0, nx = 0, ny = 0, nz = 0, ni = 0, nj = 0, nk = 0, nli = 0, nlj = 0, nlk = 0;
            if (feat is IDimXpertCompoundNotchFeature nf && nf.GetNominalNotch(ref nw, ref nl, ref nx, ref ny, ref nz, ref ni, ref nj, ref nk, ref nli, ref nlj, ref nlk))
                return new { blind = nf.Blind, widthMm = Math.Round(nw, 6), lengthMm = Math.Round(nl, 6), centerMm = Round3(nx, ny, nz), normal = Vec3(ni, nj, nk), longitude = Vec3(nli, nlj, nlk) };

            if (feat is IDimXpertCompoundHoleFeature chf)
                return new { blind = chf.Blind, compoundHoleType = chf.CompoundHoleType.ToString(), subFeatureCount = chf.GetSubFeatureCount() };

            if (feat is IDimXpertPatternFeature pat)
                return new { patternType = pat.PatternType.ToString(), subFeatureCount = pat.GetSubFeatureCount() };

            if (feat is IDimXpertExtrudeFeature ext)
                return new { blind = ext.Blind, subFeatureCount = ext.GetSubFeatureCount() };

            double bx = 0, by = 0, bz = 0, bi = 0, bj = 0, bk = 0;
            if (feat is IDimXpertBestfitPlaneFeature bf && bf.GetNominalPlane(ref bx, ref by, ref bz, ref bi, ref bj, ref bk))
                return new { originMm = Round3(bx, by, bz), normal = Vec3(bi, bj, bk), subFeatureCount = bf.GetSubFeatureCount() };

            double ipx = 0, ipy = 0, ipz = 0, ipi = 0, ipj = 0, ipk = 0;
            if (feat is IDimXpertIntersectPlaneFeature ip && ip.GetNominalPlane(ref ipx, ref ipy, ref ipz, ref ipi, ref ipj, ref ipk))
                return new { originMm = Round3(ipx, ipy, ipz), normal = Vec3(ipi, ipj, ipk) };

            double ilx = 0, ily = 0, ilz = 0, ili = 0, ilj = 0, ilk = 0;
            if (feat is IDimXpertIntersectLineFeature il && il.GetNominalLine(ref ilx, ref ily, ref ilz, ref ili, ref ilj, ref ilk))
                return new { originMm = Round3(ilx, ily, ilz), direction = Vec3(ili, ilj, ilk) };

            double icr = 0, icx = 0, icy = 0, icz = 0, ici = 0, icj = 0, ick = 0;
            if (feat is IDimXpertIntersectCircleFeature ic && ic.GetNominalCircle(ref icr, ref icx, ref icy, ref icz, ref ici, ref icj, ref ick))
                return new { radiusMm = Math.Round(icr, 6), centerMm = Round3(icx, icy, icz), normal = Vec3(ici, icj, ick) };

            double ptx = 0, pty = 0, ptz = 0;
            if (feat is IDimXpertIntersectPointFeature ipt && ipt.GetNominalPoint(ref ptx, ref pty, ref ptz))
                return new { pointMm = Round3(ptx, pty, ptz) };

            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object PackAnnotation(
            SwWorker worker,
            string docHandle,
            IDimXpertAnnotation ann,
            out string category)
        {
            string handle = worker.Ref(ann, docHandle);
            string? featName = null;
            try { featName = ann.Feature?.Name; } catch { }

            if (ann is IDimXpertDatum datum)
            {
                category = "datum";
                object? disp = ann.GetDisplayEntity();
                IDatumTag? tag = disp as IDatumTag ?? (disp as IAnnotation)?.GetSpecificAnnotation() as IDatumTag;
                string? label = null;
                try { label = tag?.GetLabel(); } catch { }
                return new
                {
                    handle,
                    name = ann.Name,
                    type = ann.Type.ToString(),
                    identifier = !string.IsNullOrWhiteSpace(label) ? label.Trim() : datum.Identifier,
                    featureName = featName,
                    suppressed = ann.IsSuppressed(),
                    toBeInspected = ann.IsToBeInspected()
                };
            }

            if (ann is IDimXpertDimensionTolerance dt)
            {
                category = "dimension_tolerance";
                bool isAng = IsAngularAnnotation(ann);
                // SolidWorks.Interop.swdimxpert dimension getters return mm (linear) or rad (angular).
                double displayFactor = isAng ? RadToDeg : 1.0;
                double siFactor = isAng ? 1.0 : 0.001;
                double nomRaw = dt.GetNominalValue();
                bool hasLimits = TryReadDimTolLimitsRaw(dt, nomRaw, out double upperRaw, out double lowerRaw);
                double rawPlus = 0, rawMinus = 0;
                bool hasPm = dt.GetPlusAndMinusTolerance(ref rawPlus, ref rawMinus);

                string? originFeat = null;
                string? targetFeat = null;
                double[]? dirVec = null;
                if (ann is IDimXpertDistanceBetweenDimTol dist)
                {
                    DimXpertFeature of = null!, tf = null!;
                    var u1 = swDimXpertDistanceFosUsage_e.swDimXpertDistanceFosUsage_unknown;
                    var u2 = swDimXpertDistanceFosUsage_e.swDimXpertDistanceFosUsage_unknown;
                    double di = 0, dj = 0, dk = 0;
                    if (dist.GetOriginFeature(ref of, ref u1)) originFeat = of?.Name;
                    if (dist.GetFeature(ref tf, ref u2)) targetFeat = tf?.Name;
                    if (dist.GetDirectionVector(ref di, ref dj, ref dk)) dirVec = Vec3(di, dj, dk);
                }
                else if (ann is IDimXpertAngleBetweenDimTol ang)
                {
                    originFeat = ang.OriginFeature?.Name;
                    double ai = 0, aj = 0, ak = 0;
                    if (ang.GetDirectionVector(ref ai, ref aj, ref ak))
                        dirVec = Vec3(ai, aj, ak);
                }

                return new
                {
                    handle,
                    name = ann.Name,
                    type = ann.Type.ToString(),
                    dimensionType = dt.DimensionType.ToString(),
                    unit = isAng ? "deg" : "mm",
                    siUnit = isAng ? "rad" : "m",
                    featureName = featName,
                    originFeature = originFeat,
                    targetFeature = targetFeat,
                    direction = dirVec,
                    nominal = Math.Round(nomRaw * displayFactor, 6),
                    nominalSi = Math.Round(nomRaw * siFactor, 9),
                    upperLimit = hasLimits ? Math.Round(upperRaw * displayFactor, 6) : (double?)null,
                    lowerLimit = hasLimits ? Math.Round(lowerRaw * displayFactor, 6) : (double?)null,
                    plusTolerance = hasLimits ? Math.Round((upperRaw - nomRaw) * displayFactor, 6) : (hasPm ? Math.Round(rawPlus * displayFactor, 6) : (double?)null),
                    minusTolerance = hasLimits ? Math.Round((lowerRaw - nomRaw) * displayFactor, 6) : (hasPm ? Math.Round(rawMinus * displayFactor, 6) : (double?)null),
                    limitsAndFitsCode = string.IsNullOrEmpty(dt.LimitsAndFitsCode) ? null : dt.LimitsAndFitsCode,
                    blockToleranceDecimalPlaces = dt.BlockToleranceDecimalPlaces,
                    statistical = ann.IsStatistical(),
                    freeState = ann.IsFreeState(),
                    suppressed = ann.IsSuppressed(),
                    toBeInspected = ann.IsToBeInspected()
                };
            }

            if (ann is IDimXpertTolerance tol)
            {
                category = "geometric_tolerance";
                var primary = ReadDatumRefs(tol, 1);
                var secondary = ReadDatumRefs(tol, 2);
                var tertiary = ReadDatumRefs(tol, 3);
                double tolMm = tol.Tolerance;
                ReadDisplayGtolFallback(ann, ref tolMm, ref primary, ref secondary, ref tertiary);
                object? details = ExtractGeoTolDetails(ann);

                return new
                {
                    handle,
                    name = ann.Name,
                    type = ann.Type.ToString(),
                    unit = "mm",
                    siUnit = "m",
                    featureName = featName,
                    toleranceMm = Math.Round(tolMm, 6),
                    toleranceSi = Math.Round(tolMm / 1000.0, 9),
                    primaryDatums = primary,
                    secondaryDatums = secondary,
                    tertiaryDatums = tertiary,
                    details,
                    freeState = ann.IsFreeState(),
                    statistical = ann.IsStatistical(),
                    suppressed = ann.IsSuppressed(),
                    toBeInspected = ann.IsToBeInspected()
                };
            }

            category = "other";
            return new
            {
                handle,
                name = ann.Name,
                type = ann.Type.ToString(),
                featureName = featName,
                suppressed = ann.IsSuppressed()
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object[] ReadDatumRefs(IDimXpertTolerance tol, int tier)
        {
            object? rawDatums = null;
            object? rawMods = null;
            try
            {
                switch (tier)
                {
                    case 1:
                        if (tol.GetPrimaryDatumCount() <= 0) return [];
                        rawDatums = tol.GetPrimaryDatums();
                        rawMods = tol.GetPrimaryDatumModifiers();
                        break;
                    case 2:
                        if (tol.GetSecondaryDatumCount() <= 0) return [];
                        rawDatums = tol.GetSecondaryDatums();
                        rawMods = tol.GetSecondaryDatumModifiers();
                        break;
                    default:
                        if (tol.GetTertiaryDatumCount() <= 0) return [];
                        rawDatums = tol.GetTertiaryDatums();
                        rawMods = tol.GetTertiaryDatumModifiers();
                        break;
                }
            }
            catch
            {
                return [];
            }

            if (rawDatums is not Array dArr) return [];
            Array? mArr = rawMods as Array;
            var list = new List<object>(dArr.Length);
            for (int i = 0; i < dArr.Length; i++)
            {
                string? id = (dArr.GetValue(i) as IDimXpertDatum)?.Identifier;
                string? mod = null;
                if (mArr != null && i < mArr.Length)
                {
                    var mv = mArr.GetValue(i);
                    if (mv is int mi) mod = ((swDimXpertMaterialConditionModifier_e)mi).ToString();
                    else if (mv is swDimXpertMaterialConditionModifier_e me) mod = me.ToString();
                }
                if (!string.IsNullOrEmpty(id))
                    list.Add(new { identifier = id, modifier = mod });
            }
            return list.ToArray();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object? ExtractGeoTolDetails(IDimXpertAnnotation ann)
        {
            if (ann is IDimXpertPositionTolerance pos)
            {
                double i = 0, j = 0, k = 0, projVal = 0, maxVal = 0;
                bool projEn = false, isMax = false;
                bool hasVec = pos.GetPlanarZoneVector(ref i, ref j, ref k);
                bool hasProj = pos.GetProjectedZone(ref projEn, ref projVal);
                bool hasMax = pos.GetMaxTolerance(ref isMax, ref maxVal);
                return new
                {
                    modifier = pos.Modifier.ToString(),
                    zoneType = pos.ZoneType.ToString(),
                    planarZoneVector = hasVec ? Vec3(i, j, k) : null,
                    projectedZoneEnabled = hasProj && projEn,
                    projectedZoneMm = hasProj && projEn ? Math.Round(projVal, 6) : (double?)null,
                    maxToleranceEnabled = hasMax && isMax,
                    maxToleranceMm = hasMax && isMax ? Math.Round(maxVal, 6) : (double?)null
                };
            }
            if (ann is IDimXpertOrientationTolerance orient)
            {
                double i = 0, j = 0, k = 0;
                bool hasVec = orient.GetPlanarZoneVector(ref i, ref j, ref k);
                return new
                {
                    modifier = orient.Modifier.ToString(),
                    zoneType = orient.ZoneType.ToString(),
                    tangentPlane = orient.IsTangentPlane(),
                    planarZoneVector = hasVec ? Vec3(i, j, k) : null
                };
            }
            if (ann is IDimXpertFlatnessTolerance flat)
            {
                bool en = false;
                double l = 0, w = 0, i = 0, j = 0, k = 0;
                bool hasPerUnit = flat.GetPerUnitArea(ref en, ref l, ref w, ref i, ref j, ref k);
                return new
                {
                    perUnitAreaEnabled = hasPerUnit && en,
                    perUnitLengthMm = hasPerUnit && en ? Math.Round(l, 6) : (double?)null,
                    perUnitWidthMm = hasPerUnit && en ? Math.Round(w, 6) : (double?)null,
                    normal = hasPerUnit && en ? Vec3(i, j, k) : null
                };
            }
            if (ann is IDimXpertStraightnessTolerance str)
                return new { modifier = str.Modifier.ToString(), zoneType = str.ZoneType.ToString() };
            if (ann is IDimXpertConcentricityTolerance conc)
                return new { modifier = conc.Modifier.ToString() };
            if (ann is IDimXpertSymmetryTolerance sym)
                return new { modifier = sym.Modifier.ToString() };
            if (ann is IDimXpertSurfaceProfileTolerance sp)
                return new { outerToleranceMm = Math.Round(sp.OuterToleranceValue, 6) };
            if (ann is IDimXpertLineProfileTolerance lp)
                return new { outerToleranceMm = Math.Round(lp.OuterToleranceValue, 6) };
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ReadDisplayGtolFallback(
            IDimXpertAnnotation ann,
            ref double tolMm,
            ref object[] primary,
            ref object[] secondary,
            ref object[] tertiary)
        {
            if (tolMm > 0 && (primary.Length > 0 || secondary.Length > 0 || tertiary.Length > 0))
                return;

            IGtol? swGtol = (ann.GetDisplayEntity() as IAnnotation)?.GetSpecificAnnotation() as IGtol;
            if (swGtol == null) return;

            try
            {
                if (swGtol.GetFrameValues(1) is object[] vals && vals.Length > 0)
                {
                    if (tolMm <= 0 && double.TryParse(vals[0]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double meters) && meters > 0)
                        tolMm = meters * 1000.0;

                    if (primary.Length == 0 && secondary.Length == 0 && tertiary.Length == 0)
                    {
                        if (vals.Length > 2 && !string.IsNullOrWhiteSpace(vals[2]?.ToString()))
                            primary = [new { identifier = vals[2].ToString()!.Trim(), modifier = (string?)null }];
                        if (vals.Length > 3 && !string.IsNullOrWhiteSpace(vals[3]?.ToString()))
                            secondary = [new { identifier = vals[3].ToString()!.Trim(), modifier = (string?)null }];
                        if (vals.Length > 4 && !string.IsNullOrWhiteSpace(vals[4]?.ToString()))
                            tertiary = [new { identifier = vals[4].ToString()!.Trim(), modifier = (string?)null }];
                    }
                }
            }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool IsAngularAnnotation(IDimXpertAnnotation ann)
        {
            if (ann.Type is swDimXpertAnnotationType_e.swDimXpertDimTol_AngleBetween
                or swDimXpertAnnotationType_e.swDimXpertDimTol_AngleBetweenCircular
                or swDimXpertAnnotationType_e.swDimXpertDimTol_AngleSize
                or swDimXpertAnnotationType_e.swDimXpertDimTol_CounterSinkAngle
                or swDimXpertAnnotationType_e.swDimXpertDimTol_ConeAngle
                or swDimXpertAnnotationType_e.swDimXpertDimTol_PatternAngleBetween)
                return true;

            if (ann is IDimXpertChamferDimTol ch)
                return ch.ChamferType == swDimXpertChamferDimensionType_e.swDimXpertChamferDimensionType_Angle;

            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static IDimXpertDimensionOption BuildDimensionOption(
            IDimXpertPart dxPart,
            string[]? featureSelector,
            string? dimensionPosition,
            string? dimensionPosition2,
            double? datumLengthMm,
            double[]? textPositionMm)
        {
            var opt = dxPart.GetDimOption()
                ?? throw new InvalidOperationException("无法创建 IDimXpertDimensionOption。");
            if (featureSelector is { Length: > 0 })
                opt.FeatureSelectorOptions = featureSelector.Select(s => (int)ParseFeatureSelector(s)).ToArray();
            if (!string.IsNullOrWhiteSpace(dimensionPosition))
                opt.DimensionPositionOption = (int)ParseDimPos(dimensionPosition!);
            if (!string.IsNullOrWhiteSpace(dimensionPosition2))
                opt.DimensionPositionOption2 = (int)ParseDimPos(dimensionPosition2!);
            if (datumLengthMm.HasValue)
                opt.DatumLength = datumLengthMm.Value / 1000.0;
            if (textPositionMm != null)
                opt.TextPosition = new[] { textPositionMm[0] / 1000.0, textPositionMm[1] / 1000.0, textPositionMm[2] / 1000.0 };
            return opt;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool InvokeInsertAction(
            IDimXpertPart dxPart,
            IDimXpertDimensionOption opt,
            string act,
            string? patternType,
            bool findAll)
        {
            return act switch
            {
                "insert_datum" => dxPart.InsertDatum((DimXpertDimensionOption)opt),
                "insert_size" => dxPart.InsertSizeDimension((DimXpertDimensionOption)opt),
                "insert_location" => dxPart.InsertLocationDimension((DimXpertDimensionOption)opt),
                "insert_basic" => dxPart.InsertBasicDimension((DimXpertDimensionOption)opt),
                "insert_angle" => dxPart.InsertAngleDimension((DimXpertDimensionOption)opt),
                "insert_pattern" => dxPart.InsertPattern(
                    (DimXpertDimensionOption)opt,
                    (int)ParseAutoPatternType(patternType ?? "linear"),
                    findAll),
                _ => false
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int[]? GuessSelectorsFromSelection(IModelDoc2 doc)
        {
            var selMgr = doc.SelectionManager as ISelectionMgr;
            if (selMgr == null || selMgr.GetSelectedObjectCount2(-1) <= 0) return null;
            var obj = selMgr.GetSelectedObject6(1, -1);
            if (obj is IFace2 face && face.GetSurface() is ISurface surf)
            {
                if (surf.IsPlane()) return [(int)swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Plane];
                if (surf.IsCylinder()) return [(int)swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Cylinder];
                if (surf.IsCone()) return [(int)swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Cone];
                if (surf.IsSphere()) return [(int)swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Sphere];
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int CountDatums(IDimXpertPart dxPart)
        {
            int count = 0;
            foreach (var obj in Items(dxPart.GetAnnotations()))
                if (obj is IDimXpertDatum) count++;
            return count;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool TrySelectOrthogonalPlanarDatums(IModelDoc2 doc)
        {
            if (doc is not IPartDoc partDoc) return false;
            var selMgr = doc.SelectionManager as ISelectionMgr;
            var candidates = new List<(IFace2 Face, double[] Normal, double Area)>();

            foreach (var bObj in Items(partDoc.GetBodies2((int)swBodyType_e.swSolidBody, true)))
            {
                if (bObj is not IBody2 body) continue;
                foreach (var fObj in Items(body.GetFaces()))
                {
                    if (fObj is not IFace2 face) continue;
                    var surf = face.GetSurface() as ISurface;
                    if (surf == null || !surf.IsPlane()) continue;
                    if (face.Normal is not double[] n || n.Length < 3) continue;
                    double len = Math.Sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
                    if (len <= 1e-12) continue;
                    double area = face.GetArea();
                    if (area <= 1e-12) continue;
                    candidates.Add((face, [n[0] / len, n[1] / len, n[2] / len], area));
                }
            }

            if (candidates.Count == 0) return false;
            candidates.Sort((a, b) => b.Area.CompareTo(a.Area));

            var picked = new List<(IFace2 Face, double[] Normal)>(3);
            foreach (var c in candidates)
            {
                bool ortho = picked.All(p =>
                    Math.Abs(p.Normal[0] * c.Normal[0] + p.Normal[1] * c.Normal[1] + p.Normal[2] * c.Normal[2]) < 1e-3);
                if (!ortho) continue;
                picked.Add((c.Face, c.Normal));
                if (picked.Count == 3) break;
            }

            if (picked.Count == 0) return false;

            doc.ClearSelection2(true);
            int[] marks = [1, 2, 4];
            bool any = false;
            for (int i = 0; i < picked.Count; i++)
            {
                var sd = selMgr?.CreateSelectData();
                if (sd != null) sd.Mark = marks[i];
                if (picked[i].Face is IEntity ent && ent.Select4(any, sd))
                    any = true;
            }
            return any;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SelectDatumSequence(SwWorker worker, IModelDoc2 doc, IDimXpertPart dxPart, string[] datumHandles)
        {
            int[] marks = [1, 2, 4];
            for (int i = 0; i < datumHandles.Length; i++)
            {
                int mark = i < marks.Length ? marks[i] : 0;
                SelectOneTarget(worker, doc, dxPart, datumHandles[i], mark, append: i > 0);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SelectDimXpertTargets(
            SwWorker worker,
            IModelDoc2 doc,
            IDimXpertPart dxPart,
            string[] targets,
            int mark,
            bool append,
            bool preferFaces = false)
        {
            for (int i = 0; i < targets.Length; i++)
                SelectOneTarget(worker, doc, dxPart, targets[i], mark, append: append || i > 0, preferFaces: preferFaces);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SelectOneTarget(
            SwWorker worker,
            IModelDoc2 doc,
            IDimXpertPart dxPart,
            string target,
            int mark,
            bool append,
            bool preferFaces = false)
        {
            object? resolved = null;
            try { resolved = worker.Resolve(target); } catch { }

            if (resolved == null && !target.Contains(':'))
            {
                try { resolved = dxPart.GetFeature(target) ?? (object?)dxPart.GetAnnotation(target); } catch { }
            }

            if (resolved is IDimXpertFeature dxFeat)
            {
                if (!preferFaces && !string.IsNullOrEmpty(dxFeat.Name)
                    && doc.Extension.SelectByID2(dxFeat.Name, "SWIFTFEATURE", 0, 0, 0, append, mark, null, 0))
                    return;

                bool selectedAnyFace = false;
                var selData = (doc.SelectionManager as ISelectionMgr)?.CreateSelectData();
                if (selData != null) selData.Mark = mark;
                foreach (var f in Items(dxFeat.GetFaces()))
                {
                    if (f is IEntity ent && ent.Select4(append || selectedAnyFace, selData))
                        selectedAnyFace = true;
                }
                if (selectedAnyFace) return;

                if (preferFaces && !string.IsNullOrEmpty(dxFeat.Name)
                    && doc.Extension.SelectByID2(dxFeat.Name, "SWIFTFEATURE", 0, 0, 0, append, mark, null, 0))
                    return;

                if (dxFeat.GetModelFeature() is IFeature mf && mf.Select2(append, mark))
                    return;
            }
            else if (resolved is IDimXpertAnnotation dxAnn)
            {
                if (!string.IsNullOrEmpty(dxAnn.Name)
                    && doc.Extension.SelectByID2(dxAnn.Name, "SWIFTANNOTATION", 0, 0, 0, append, mark, null, 0))
                    return;
            }

            if (resolved is IEntity entity)
            {
                var selData = (doc.SelectionManager as ISelectionMgr)?.CreateSelectData();
                if (selData != null) selData.Mark = mark;
                Need(entity.Select4(append, selData), $"无法选择几何实体：{target}");
                return;
            }

            if (resolved is IFeature feat)
            {
                Need(feat.Select2(append, mark), $"无法选择特征：{target}");
                return;
            }

            if (resolved is IComponent2 comp)
            {
                var selData = (doc.SelectionManager as ISelectionMgr)?.CreateSelectData();
                if (selData != null) selData.Mark = mark;
                Need(comp.Select4(append, selData, false), $"无法选择装配体组件：{target}");
                return;
            }

            // Fallback: try selecting by feature/face name in document.
            if (doc.Extension.SelectByID2(target, "SWIFTFEATURE", 0, 0, 0, append, mark, null, 0)
                || doc.Extension.SelectByID2(target, "PLANE", 0, 0, 0, append, mark, null, 0)
                || doc.Extension.SelectByID2(target, "BODYFEATURE", 0, 0, 0, append, mark, null, 0)
                || doc.Extension.SelectByID2(target, "FACE", 0, 0, 0, append, mark, null, 0))
                return;

            throw new ArgumentException($"无法解析或选择 DimXpert 目标实体：{target}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static HashSet<string> CollectAnnotationNames(SwWorker worker, IDimXpertPart dxPart)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var obj in Items(dxPart.GetAnnotations()))
                if (obj is IDimXpertAnnotation ann && !string.IsNullOrEmpty(ann.Name))
                    names.Add(ann.Name);
            return names;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void TryApplyDatumIdentifier(SwWorker worker, IDimXpertPart dxPart, HashSet<string> previousNames, string identifier)
        {
            foreach (var obj in Items(dxPart.GetAnnotations()))
            {
                if (obj is IDimXpertAnnotation ann
                    && obj is IDimXpertDatum
                    && !string.IsNullOrEmpty(ann.Name)
                    && !previousNames.Contains(ann.Name))
                {
                    object? disp = ann.GetDisplayEntity();
                    IDatumTag? tag = disp as IDatumTag ?? (disp as IAnnotation)?.GetSpecificAnnotation() as IDatumTag;
                    if (tag != null)
                    {
                        try { tag.SetLabel(identifier); } catch { }
                    }
                    break;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static IGtol? FindDisplayGtol(IModelDoc2 doc, DimXpertAnnotation created)
        {
            if (created.GetDisplayEntity() is IAnnotation dispAnn
                && dispAnn.GetSpecificAnnotation() is IGtol directGtol)
                return directGtol;

            if (created is IDimXpertGtol dxGtol && dxGtol.Annotation is IGtol legacyGtol)
                return legacyGtol;

            string? targetName = created.Name;
            if (!string.IsNullOrEmpty(targetName))
            {
                foreach (var aObj in Items(doc.Extension.GetAnnotations()))
                {
                    if (aObj is IAnnotation ann
                        && string.Equals(ann.GetDimXpertName(), targetName, StringComparison.OrdinalIgnoreCase)
                        && ann.GetSpecificAnnotation() is IGtol g)
                        return g;
                }
            }
            return null;
        }

        static bool GtolTypeRequiresDatum(swDimXpertGtolType_e gType) => gType is
            swDimXpertGtolType_e.swDimXpertGtolType_Angularity or
            swDimXpertGtolType_e.swDimXpertGtolType_Perpendicularity or
            swDimXpertGtolType_e.swDimXpertGtolType_Parallelism or
            swDimXpertGtolType_e.swDimXpertGtolType_Position or
            swDimXpertGtolType_e.swDimXpertGtolType_Symmetry or
            swDimXpertGtolType_e.swDimXpertGtolType_Concentricity or
            swDimXpertGtolType_e.swDimXpertGtolType_CircularRunout or
            swDimXpertGtolType_e.swDimXpertGtolType_TotalRunout;

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string? TryFindFirstDatumIdentifier(IDimXpertPart dxPart)
        {
            foreach (var obj in Items(dxPart.GetAnnotations()))
            {
                if (obj is IDimXpertAnnotation ann && obj is IDimXpertDatum datum)
                {
                    object? disp = ann.GetDisplayEntity();
                    IDatumTag? tag = disp as IDatumTag ?? (disp as IAnnotation)?.GetSpecificAnnotation() as IDatumTag;
                    string? lbl = null;
                    try { lbl = tag?.GetLabel(); } catch { }
                    if (!string.IsNullOrWhiteSpace(lbl)) return lbl.Trim();
                    if (!string.IsNullOrWhiteSpace(datum.Identifier)) return datum.Identifier.Trim();
                }
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ConfigureGtolFrame(
            IModelDoc2 doc,
            IDimXpertPart dxPart,
            swDimXpertGtolType_e gType,
            IGtol swGtol,
            double? toleranceMm,
            bool? diameterZone,
            string? materialCondition,
            string[]? datums)
        {
            string gcs = "";
            bool curDia = false;
            string curMc = "";
            try
            {
                if (swGtol.GetFrameSymbols2(1) is object[] syms && syms.Length > 0)
                {
                    gcs = syms[0]?.ToString() ?? "";
                    if (syms.Length > 1 && syms[1] is bool b) curDia = b;
                    if (syms.Length > 2) curMc = syms[2]?.ToString() ?? "";
                }
            }
            catch { }

            if (!string.IsNullOrEmpty(gcs) && (diameterZone.HasValue || !string.IsNullOrWhiteSpace(materialCondition)))
            {
                string mcTag = MapMaterialConditionTag(materialCondition, curMc);
                try
                {
                    swGtol.SetFrameSymbols2(1, gcs, diameterZone ?? curDia, mcTag, false, "", "", "", "");
                }
                catch { }
            }

            string curTol1 = "";
            string d1 = "", d2 = "", d3 = "";
            try
            {
                if (swGtol.GetFrameValues(1) is object[] vals && vals.Length > 0)
                {
                    curTol1 = vals[0]?.ToString() ?? "";
                    if (vals.Length > 2) d1 = vals[2]?.ToString() ?? "";
                    if (vals.Length > 3) d2 = vals[3]?.ToString() ?? "";
                    if (vals.Length > 4) d3 = vals[4]?.ToString() ?? "";
                }
            }
            catch { }

            bool needUpdateValues = toleranceMm.HasValue || datums is { Length: > 0 };
            if (toleranceMm.HasValue)
            {
                Need(toleranceMm.Value > 0, "toleranceMm 必须大于 0。");
                // IGtol.SetFrameValues2 interprets numeric frame strings in SI meters regardless of doc units.
                double tolMeters = toleranceMm.Value / 1000.0;
                curTol1 = tolMeters.ToString("0.########", CultureInfo.InvariantCulture);
            }
            else if (string.IsNullOrWhiteSpace(curTol1)
                || (double.TryParse(curTol1, NumberStyles.Float, CultureInfo.InvariantCulture, out double curMeters) && curMeters <= 0))
            {
                // Ensure a positive tolerance before EditRebuild3() so SOLIDWORKS does not purge the newly created GTol.
                double defaultMeters = 0.00005;
                try
                {
                    double pref = doc.Extension.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swPartDimXpertGeometricPrimaryTolValue, 0);
                    if (pref > 0) defaultMeters = pref;
                }
                catch { }
                curTol1 = defaultMeters.ToString("0.########", CultureInfo.InvariantCulture);
                needUpdateValues = true;
            }

            if (datums is { Length: > 0 })
            {
                d1 = datums.Length > 0 ? datums[0] : "";
                d2 = datums.Length > 1 ? datums[1] : "";
                d3 = datums.Length > 2 ? datums[2] : "";
            }
            else if (string.IsNullOrWhiteSpace(d1) && GtolTypeRequiresDatum(gType))
            {
                string? fallbackDatum = TryFindFirstDatumIdentifier(dxPart);
                if (!string.IsNullOrEmpty(fallbackDatum))
                {
                    d1 = fallbackDatum;
                    needUpdateValues = true;
                }
            }

            if (needUpdateValues)
            {
                bool okSet = swGtol.SetFrameValues2(1, curTol1, "", d1, d2, d3);
                if (!okSet && datums is { Length: > 0 })
                    throw new ArgumentException($"设置几何公差框格失败：基准 [{string.Join(", ", datums)}] 在当前 DimXpert 方案中不存在或与 {gType} 不兼容。");
            }
        }

        static string MapMaterialConditionTag(string? mc, string fallback)
        {
            if (string.IsNullOrWhiteSpace(mc)) return fallback;
            return mc.Trim().ToUpperInvariant() switch
            {
                "MMC" or "M" => "<MOD-MMC>",
                "LMC" or "L" => "<MOD-LMC>",
                "RFS" or "S" or "NONE" => "",
                _ => mc.Trim()
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static object BuildInsertResult(
            SwWorker worker,
            IModelDoc2 doc,
            string docHandle,
            string cfgName,
            IDimXpertPart dxPart,
            string act,
            HashSet<string> prevAnnNames)
        {
            var created = new List<object>();
            foreach (var obj in Items(dxPart.GetAnnotations()))
            {
                if (obj is IDimXpertAnnotation ann && !string.IsNullOrEmpty(ann.Name) && !prevAnnNames.Contains(ann.Name))
                    created.Add(PackAnnotation(worker, docHandle, ann, out _));
            }

            return new
            {
                action = act,
                succeeded = true,
                document = new { handle = docHandle, title = doc.GetTitle(), configuration = cfgName },
                createdCount = created.Count,
                createdAnnotations = created,
                totalFeatureCount = dxPart.GetFeatureCount(),
                totalAnnotationCount = dxPart.GetAnnotationCount()
            };
        }

        static double[] Round3(double xm, double ym, double zm) =>
            [Math.Round(xm, 6), Math.Round(ym, 6), Math.Round(zm, 6)];

        static double[] Vec3(double i, double j, double k) =>
            [Math.Round(i, 8), Math.Round(j, 8), Math.Round(k, 8)];

        static swDimXpertAutoDimSchemePartType_e ParseAutoPartType(string s) => s.Trim().ToLowerInvariant() switch
        {
            "prismatic" or "0" => swDimXpertAutoDimSchemePartType_e.swDimXpertAutoDimSchemePartType_Prismatic,
            "turned" or "1" => swDimXpertAutoDimSchemePartType_e.swDimXpertAutoDimSchemePartType_Turned,
            _ => throw new ArgumentException($"未知 partType=\"{s}\"；支持 prismatic / turned。")
        };

        static swDimXpertAutoDimSchemeToleranceType_e ParseAutoTolType(string s) => s.Trim().ToLowerInvariant() switch
        {
            "plus_minus" or "plusminus" or "0" => swDimXpertAutoDimSchemeToleranceType_e.swDimXpertAutoDimSchemeToleranceType_PlusMinus,
            "geometric" or "gdt" or "1" => swDimXpertAutoDimSchemeToleranceType_e.swDimXpertAutoDimSchemeToleranceType_Geometric,
            _ => throw new ArgumentException($"未知 toleranceType=\"{s}\"；支持 geometric / plus_minus。")
        };

        static swDimXpertAutoDimSchemePatternType_e ParseAutoPatternType(string s) => s.Trim().ToLowerInvariant() switch
        {
            "linear" or "0" => swDimXpertAutoDimSchemePatternType_e.swDimXpertAutoDimSchemePatternType_Linear,
            "polar" or "circular" or "1" => swDimXpertAutoDimSchemePatternType_e.swDimXpertAutoDimSchemePatternType_Polar,
            _ => throw new ArgumentException($"未知 patternType=\"{s}\"；支持 linear / polar。")
        };

        static swDimXpertTreeDisplay_e ParseTreeDisplay(string s) => s.Trim().ToLowerInvariant() switch
        {
            "flat" or "1" => swDimXpertTreeDisplay_e.swDimXpertTreeDisplay_Flat,
            "annotation" or "2" => swDimXpertTreeDisplay_e.swDimXpertTreeDisplay_Annotation,
            "feature" or "3" => swDimXpertTreeDisplay_e.swDimXpertTreeDisplay_Feature,
            _ => throw new ArgumentException($"未知 treeDisplay=\"{s}\"；支持 flat / annotation / feature。")
        };

        static swDimXpertDimensionPositionOption_e ParseDimPos(string s) => s.Trim().ToLowerInvariant() switch
        {
            "n" or "normal" or "0" => swDimXpertDimensionPositionOption_e.swDimXpertDimensionPositionOption_N,
            "x" or "1" => swDimXpertDimensionPositionOption_e.swDimXpertDimensionPositionOption_X,
            "y" or "2" => swDimXpertDimensionPositionOption_e.swDimXpertDimensionPositionOption_Y,
            "z" or "3" => swDimXpertDimensionPositionOption_e.swDimXpertDimensionPositionOption_Z,
            _ => throw new ArgumentException($"未知 dimensionPosition=\"{s}\"；支持 N / X / Y / Z。")
        };

        static int ParseFeatureFilters(string[] filters)
        {
            int mask = 0;
            foreach (var raw in filters)
            {
                string key = raw.Trim().ToLowerInvariant().Replace("_", "");
                mask |= key switch
                {
                    "plane" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Plane,
                    "surface" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Surface,
                    "cone" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Cone,
                    "cylinder" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Cylinder,
                    "boss" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Boss,
                    "fillet" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Fillet,
                    "chamfer" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Chamfer,
                    "simplehole" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_SimpleHole,
                    "counterbore" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Counterbore,
                    "countersink" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Countersink,
                    "slot" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Slot,
                    "notch" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Notch,
                    "pocket" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Pocket,
                    "surfofrev" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_SurfOfRev,
                    "torus" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_Torus,
                    "compoundhole" => (int)swDimXpertFeatureFilters_e.swDimXpertFeatureFilters_CompoundHole,
                    _ => throw new ArgumentException($"未知 featureFilter=\"{raw}\"。")
                };
            }
            return mask;
        }

        static swDimXpertFeatureSelectorOption_e ParseFeatureSelector(string raw)
        {
            string key = raw.Trim().ToLowerInvariant().Replace("_", "");
            return key switch
            {
                "plane" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Plane,
                "cylinder" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Cylinder,
                "sphere" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Sphere,
                "freeform" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Freeform,
                "cone" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Cone,
                "simplehole" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_SimpleHole,
                "slot" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Slot,
                "width" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Width,
                "boss" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Boss,
                "tab" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Tab,
                "fillet" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Fillet,
                "chamfer" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Chamfer,
                "conicalhole" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_ConicalHole,
                "pocket" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Pocket,
                "notch" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Notch,
                "extrude" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Extrude,
                "splitplane" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_SplitPlane,
                "splitcylinder" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_SplitCylinder,
                "cntrbore" or "counterbore" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_CntrBore,
                "cntrsink" or "countersink" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_CntrSink,
                "compoundhole" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_CompoundHole,
                "holepattern" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_HolePattern,
                "pattern" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Pattern,
                "mixedpattern" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_MixedPattern,
                "default" => swDimXpertFeatureSelectorOption_e.swDimXpertFeatureSelectorOption_Default,
                _ => throw new ArgumentException($"未知 featureSelector=\"{raw}\"。")
            };
        }

        static swDimXpertGtolType_e ParseGtolType(string raw)
        {
            string key = raw.Trim().ToLowerInvariant().Replace("_", "");
            return key switch
            {
                "straightness" or "0" => swDimXpertGtolType_e.swDimXpertGtolType_Straightness,
                "flatness" or "1" => swDimXpertGtolType_e.swDimXpertGtolType_Flatness,
                "circularity" or "2" => swDimXpertGtolType_e.swDimXpertGtolType_Circularity,
                "cylindricity" or "3" => swDimXpertGtolType_e.swDimXpertGtolType_Cylindricity,
                "surfaceprofile" or "4" => swDimXpertGtolType_e.swDimXpertGtolType_SurfaceProfile,
                "lineprofile" or "5" => swDimXpertGtolType_e.swDimXpertGtolType_LineProfile,
                "angularity" or "6" => swDimXpertGtolType_e.swDimXpertGtolType_Angularity,
                "perpendicularity" or "7" => swDimXpertGtolType_e.swDimXpertGtolType_Perpendicularity,
                "parallelism" or "8" => swDimXpertGtolType_e.swDimXpertGtolType_Parallelism,
                "position" or "trueposition" or "9" => swDimXpertGtolType_e.swDimXpertGtolType_Position,
                "symmetry" or "10" => swDimXpertGtolType_e.swDimXpertGtolType_Symmetry,
                "concentricity" or "11" => swDimXpertGtolType_e.swDimXpertGtolType_Concentricity,
                "circularrunout" or "12" => swDimXpertGtolType_e.swDimXpertGtolType_CircularRunout,
                "totalrunout" or "13" => swDimXpertGtolType_e.swDimXpertGtolType_TotalRunout,
                _ => throw new ArgumentException($"未知 gtolType=\"{raw}\"；支持 straightness、flatness、circularity、cylindricity、surface_profile、line_profile、angularity、perpendicularity、parallelism、position、symmetry、concentricity、circular_runout、total_runout。")
            };
        }
    }
}
