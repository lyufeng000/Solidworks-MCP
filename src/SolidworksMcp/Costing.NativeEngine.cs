using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
            var grouped = new Dictionary<string, (IComponent2 SampleComp, IModelDoc2 CompDoc, string RefConfig, string CompName, string Mat, string Lib, int Count)>(StringComparer.OrdinalIgnoreCase);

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
                    grouped[key] = (existing.SampleComp, existing.CompDoc, existing.RefConfig, existing.CompName, existing.Mat, existing.Lib, existing.Count + 1);
                else
                    grouped[key] = (c, compDoc, cfg, c.Name2 ?? compDoc.GetTitle() ?? "Component", compMat, compLib, 1);
            }

            foreach (var entry in grouped.Values)
            {
                if (entry.CompDoc is not IPartDoc cPart) continue;
                var partFeats = Features(entry.CompDoc).ToArray();
                bool docHasSheetMetal = partFeats.Any(f => (f.GetTypeName2() ?? "") is "SheetMetal" or "SMBaseFlange" or "EdgeFlange" or "SketchedBend" or "Sheet Metal");
                bool docHasWeldment = partFeats.Any(f => (f.GetTypeName2() ?? "") is "WeldMemberFeat" or "StructuralMember" or "Weldment");
                double? featSheetThickness = ExtractSheetMetalThicknessMm(partFeats);

                // 优先读取装配体组件引用配置对应的真实实体（IComponent2.GetBodies2/GetBodies3），避免错读零件文档的当前活动配置
                var compBodies = Items(entry.SampleComp.GetBodies2((int)swBodyType_e.swSolidBody)).OfType<IBody2>().ToArray();
                if (compBodies.Length == 0)
                    compBodies = Items(entry.SampleComp.GetBodies3((int)swBodyType_e.swSolidBody, out _)).OfType<IBody2>().ToArray();
                if (compBodies.Length == 0)
                    compBodies = Items(cPart.GetBodies2((int)swBodyType_e.swSolidBody, false)).OfType<IBody2>().ToArray();

                foreach (var b in compBodies)
                {
                    string bName = SafeGet(() => b.Name, "") ?? "";
                    string bMat = "";
                    string bLib = "";
                    if (!string.IsNullOrWhiteSpace(entry.RefConfig))
                    {
                        try { bMat = b.GetMaterialPropertyName(entry.RefConfig, out bLib) ?? ""; } catch { }
                    }
                    if (string.IsNullOrWhiteSpace(bMat))
                    {
                        try { bMat = b.GetMaterialPropertyName("", out bLib) ?? ""; } catch { }
                    }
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

internal static partial class CostingBrepEngine
{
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
                if (edge.GetCurve() is ICurve curve)
                {
                    double lenM = double.NaN;
                    if (edge.GetCurveParams3() is ICurveParamData cpData
                        && double.IsFinite(cpData.UMinValue)
                        && double.IsFinite(cpData.UMaxValue))
                    {
                        lenM = curve.GetLength3(cpData.UMinValue, cpData.UMaxValue);
                    }
                    else if (curve.GetEndParams(out double s, out double e, out _, out _))
                    {
                        lenM = curve.GetLength3(s, e);
                    }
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
            mfgCost = EngineeringMath.ResolveCustomCostOverrideManufacturing(
                customCostVal, materialCost, setupCostPerPart, toolingPerPart);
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
}
