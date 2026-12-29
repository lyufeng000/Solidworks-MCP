using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldcostingapi;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
}

internal static partial class CostingBrepEngine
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

    static readonly object CatalogLock = new();
    static string? CachedSwDir;
    static string? CachedFilesSignature;
    static MaterialCatalog? CachedCatalog;

    internal static MaterialCatalog GetMaterialCatalog(string swDir)
    {
        var scanPlan = new List<(string Path, bool RecordEnglishIds, long Ticks, long Length)>();
        void CollectDir(string lang, bool recordEnglishIds)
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
                var info = new FileInfo(f);
                if (!info.Exists) continue;
                scanPlan.Add((info.FullName, recordEnglishIds, info.LastWriteTimeUtc.Ticks, info.Length));
            }
        }

        CollectDir("english", recordEnglishIds: true);
        CollectDir("chinese-simplified", recordEnglishIds: false);

        string signature = string.Join("|", scanPlan.Select(x => $"{x.Path}:{x.Ticks}:{x.Length}"));

        lock (CatalogLock)
        {
            if (CachedCatalog != null
                && string.Equals(CachedSwDir, swDir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(CachedFilesSignature, signature, StringComparison.Ordinal))
                return CachedCatalog;

            var entries = new List<SldMatCostEntry>();
            var byEnId = new Dictionary<string, SldMatCostEntry>(StringComparer.Ordinal);

            foreach (var (filePath, recordEnglishIds, _, _) in scanPlan)
            {
                var index = MaterialLibraryCache.TryGetSldmat(filePath);
                if (index == null) continue;
                foreach (var m in index.Entries)
                {
                    var item = new SldMatCostEntry(m.ClassName, m.Name, m.MatId, m.DensityKgM3, m.FinancialImpactUsdPerKg);
                    entries.Add(item);
                    if (recordEnglishIds && !string.IsNullOrWhiteSpace(m.MatId) && !byEnId.ContainsKey(m.MatId!))
                        byEnId[m.MatId!] = item;
                }
            }

            CachedSwDir = swDir;
            CachedFilesSignature = signature;
            CachedCatalog = new MaterialCatalog(entries, byEnId);
            return CachedCatalog;
        }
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

        string probeText = $"{effectiveName} {effectiveClass} {queryName}";
        var profile = MaterialClassification.ClassifyCostingProfile(probeText, methodKey);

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
