using System.Globalization;
using System.Xml.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

internal static partial class SustainabilityNativeLcaEngine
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
            ReportOutput.Publish(opts.AbsoluteReportPath!, temporary => WriteNativeReport(
                temporary,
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
                componentDetails));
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
}
