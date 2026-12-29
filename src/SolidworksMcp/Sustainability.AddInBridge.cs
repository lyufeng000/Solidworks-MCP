using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.sustainability;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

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
