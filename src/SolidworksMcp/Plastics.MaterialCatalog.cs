using System.Globalization;
using System.Text.RegularExpressions;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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

    sealed record ParsedMalSnapshot(
        PlasticsPolymerRecord[] Polymers,
        PlasticsAuxMaterialRecord[] Molds,
        PlasticsAuxMaterialRecord[] MoldInserts,
        PlasticsAuxMaterialRecord[] Coolants);

    static LoadedMaterialDatabases LoadAllPlasticsMaterials(string? customMalPath, string installDir)
    {
        var polymers = new List<PlasticsPolymerRecord>();
        var molds = new List<PlasticsAuxMaterialRecord>();
        var coolants = new List<PlasticsAuxMaterialRecord>();

        void MergeSnapshot(ParsedMalSnapshot snap)
        {
            polymers.AddRange(snap.Polymers);
            molds.AddRange(snap.Molds);
            foreach (var ins in snap.MoldInserts)
            {
                if (!molds.Any(m => m.Name.Equals(ins.Name, StringComparison.OrdinalIgnoreCase)))
                    molds.Add(ins);
            }
            coolants.AddRange(snap.Coolants);
        }

        if (!string.IsNullOrWhiteSpace(customMalPath))
        {
            string full = Path.GetFullPath(customMalPath);
            PlasticsNeed(File.Exists(full), $"指定的自定义 .MAL 材料文件不存在：{full}");
            MergeSnapshot(MaterialLibraryCache.GetOrParse("plastics_mal", full, ParseMalFileSnapshot));
        }

        string stdMal = Path.Combine(installDir, "Standard", "File.MAL");
        if (File.Exists(stdMal))
        {
            MergeSnapshot(MaterialLibraryCache.GetOrParse("plastics_mal", stdMal, ParseMalFileSnapshot));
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

    static ParsedMalSnapshot ParseMalFileSnapshot(string malFilePath)
    {
        var polymers = new List<PlasticsPolymerRecord>();
        var molds = new List<PlasticsAuxMaterialRecord>();
        var moldInserts = new List<PlasticsAuxMaterialRecord>();
        var coolants = new List<PlasticsAuxMaterialRecord>();

        string[] lines = File.ReadAllLines(malFilePath);
        string sourceLabel = malFilePath.EndsWith(@"Standard\File.MAL", StringComparison.OrdinalIgnoreCase)
            ? @"Standard\File.MAL"
            : malFilePath;

        string? section = null;
        string? subKind = null;
        string? lastKey = null;
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void FlushBlock()
        {
            lastKey = null;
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
                    if (cat == "mold")
                        molds.Add(rec with { Category = "mold" });
                    else
                        moldInserts.Add(rec with { Category = "mold" });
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
            if (eqIdx <= 0)
            {
                if (lastKey != null && kv.TryGetValue(lastKey, out string? existing)
                    && (char.IsDigit(line[0]) || line[0] is '+' or '-' or '.'))
                {
                    kv[lastKey] = existing + " " + line;
                }
                continue;
            }

            string key = line[..eqIdx].Trim();
            string val = line[(eqIdx + 1)..].Trim();
            kv[key] = val;
            lastKey = key;
        }

        FlushBlock();
        return new ParsedMalSnapshot(polymers.ToArray(), molds.ToArray(), moldInserts.ToArray(), coolants.ToArray());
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

        // 工况参考温度：熔温与模温均值，用于多点 (T, V) 热物性表插值
        double refTempC = 0.5 * (meltC + moldC);

        // CGS Specific_Heat: erg/(g*K) -> / 1e4 = J/(kg*K)
        double[] cpArr = ParseMalNumberTokens(kv.GetValueOrDefault("Specific_Heat"), out _);
        double? cgsCp = PlasticsStudyFiles.EvaluateMalThermalProperty(cpArr, refTempC);
        double cpSi = cgsCp.HasValue && cgsCp.Value > 0 ? cgsCp.Value / 1e4 : 2000.0;

        // CGS Conductivity: erg/(cm*s*K) -> / 1e5 = W/(m*K)
        double[] kArr = ParseMalNumberTokens(kv.GetValueOrDefault("Conductivity"), out _);
        double? cgsK = PlasticsStudyFiles.EvaluateMalThermalProperty(kArr, refTempC);
        double kSi = cgsK.HasValue && cgsK.Value > 0 ? cgsK.Value / 1e5 : 0.18;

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
        double? auxCpCgs = PlasticsStudyFiles.EvaluateMalThermalProperty(cpArr, 50.0);
        double cpSi = auxCpCgs is > 0 ? auxCpCgs.Value / 1e4 : 462.0;

        double[] kArr = ParseMalNumberTokens(kv.GetValueOrDefault("Conductivity"), out _);
        double? auxKCgs = PlasticsStudyFiles.EvaluateMalThermalProperty(kArr, 50.0);
        double kSi = auxKCgs is > 0 ? auxKCgs.Value / 1e5 : 25.0;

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
        LoadedMaterialDatabases db,
        string query,
        out bool matchedExact,
        out string[] candidateMatches)
    {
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

    static PlasticsAuxMaterialRecord ResolveAuxMaterial(LoadedMaterialDatabases db, string category, string query)
    {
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
}
