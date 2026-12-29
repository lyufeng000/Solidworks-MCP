using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

internal static partial class SustainabilityNativeLcaEngine
{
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
        ReportOutput.Validate(absPath);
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
            sb.AppendLine(FormattableString.Invariant($"Material,{stages.Material.CarbonKgCo2e:F6},{stages.Material.EnergyMj:F6},{stages.Material.AirKgSo2e:F8},{stages.Material.WaterKgPo4e:F8}"));
            sb.AppendLine(FormattableString.Invariant($"Manufacturing,{stages.Manufacturing.CarbonKgCo2e:F6},{stages.Manufacturing.EnergyMj:F6},{stages.Manufacturing.AirKgSo2e:F8},{stages.Manufacturing.WaterKgPo4e:F8}"));
            sb.AppendLine(FormattableString.Invariant($"Transportation,{stages.Transportation.CarbonKgCo2e:F6},{stages.Transportation.EnergyMj:F6},{stages.Transportation.AirKgSo2e:F8},{stages.Transportation.WaterKgPo4e:F8}"));
            sb.AppendLine(FormattableString.Invariant($"Use,{stages.Use.CarbonKgCo2e:F6},{stages.Use.EnergyMj:F6},{stages.Use.AirKgSo2e:F8},{stages.Use.WaterKgPo4e:F8}"));
            sb.AppendLine(FormattableString.Invariant($"EndOfLife,{stages.EndOfLife.CarbonKgCo2e:F6},{stages.EndOfLife.EnergyMj:F6},{stages.EndOfLife.AirKgSo2e:F8},{stages.EndOfLife.WaterKgPo4e:F8}"));
            sb.AppendLine(FormattableString.Invariant($"Total,{tot.CarbonKgCo2e:F6},{tot.EnergyMj:F6},{tot.AirKgSo2e:F8},{tot.WaterKgPo4e:F8}"));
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
            sb.AppendLine(FormattableString.Invariant($"- Material: {matName} ({matClass}), Mass: {massKg:F6} kg, Surface Area: {areaMm2:F2} mm^2"));
            sb.AppendLine($"- Region: Mfg={mfgRegion}, Use={useRegion}, Process={procKey}");
            sb.AppendLine(FormattableString.Invariant($"- Carbon Footprint: {tot.CarbonKgCo2e:F6} kg CO2e"));
            sb.AppendLine(FormattableString.Invariant($"- Total Energy: {tot.EnergyMj:F6} MJ"));
            sb.AppendLine(FormattableString.Invariant($"- Air Acidification: {tot.AirKgSo2e:F8} kg SO2e"));
            sb.AppendLine(FormattableString.Invariant($"- Water Eutrophication: {tot.WaterKgPo4e:F8} kg PO4e"));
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
            FormattableString.Invariant($"Type: {docType} | Material: {matName} | Mass: {massKg:F6} kg"),
            $"Manufacturing: {mfgRegion} ({procKey}) | Use Region: {useRegion}",
            FormattableString.Invariant($"Total Carbon Footprint: {tot.CarbonKgCo2e:F6} kg CO2e"),
            FormattableString.Invariant($"Total Energy: {tot.EnergyMj:F6} MJ"),
            FormattableString.Invariant($"Total Air Acidification: {tot.AirKgSo2e:F8} kg SO2e"),
            FormattableString.Invariant($"Total Water Eutrophication: {tot.WaterKgPo4e:F8} kg PO4e"),
            FormattableString.Invariant($"Stages CO2e (kg): Mat={st.Material.CarbonKgCo2e:F6}, Mfg={st.Manufacturing.CarbonKgCo2e:F6}, Trans={st.Transportation.CarbonKgCo2e:F6}, Use={st.Use.CarbonKgCo2e:F6}, EoL={st.EndOfLife.CarbonKgCo2e:F6}")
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

        using var fs = new FileStream(absPath, FileMode.CreateNew, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        WriteZipEntry(zip, "[Content_Types].xml", contentTypes);
        WriteZipEntry(zip, "_rels/.rels", rels);
        WriteZipEntry(zip, "word/document.xml", docXml.Declaration + "\n" + docXml.ToString());
    }

    static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }
}

internal static partial class SustainabilityUtil
{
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
            ReportOutput.Validate(absReport);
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

    internal static void ApplyPartMaterialOnModel(IPartDoc partDoc, IModelDoc2 doc, string config, ResolvedSldMaterial resolvedMat)
    {
        var attempts = new List<(string db, string name)>();
        if (!string.IsNullOrWhiteSpace(resolvedMat.LocalizedDatabasePath) && !string.IsNullOrWhiteSpace(resolvedMat.LocalizedName))
            attempts.Add((resolvedMat.LocalizedDatabasePath!, resolvedMat.LocalizedName!));
        attempts.Add((resolvedMat.DatabasePath, resolvedMat.MaterialName));

        foreach (var (db, name) in attempts)
        {
            try
            {
                partDoc.SetMaterialPropertyName2(config, db, name);
                if (!doc.EditRebuild3()) throw new InvalidOperationException("Sustainability 赋材后重建失败。");
                string applied = partDoc.GetMaterialPropertyName2(config, out var library) ?? "";
                if (MaterialMatches(db, name, library, applied)) return;
            }
            catch (System.Runtime.InteropServices.COMException) { }
        }
        throw new InvalidOperationException("Sustainability 无法确认指定材质和材料库已生效。");
    }

    internal static bool MaterialMatches(string? expectedDb, string? expectedName, string? db, string? name) =>
        string.Equals(expectedName ?? "", name ?? "", StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrEmpty(expectedName) ||
         (Path.IsPathFullyQualified(db ?? "") && Path.IsPathFullyQualified(expectedDb ?? "")
            ? string.Equals(Path.GetFullPath(db!), Path.GetFullPath(expectedDb!), StringComparison.OrdinalIgnoreCase)
            : string.Equals(Path.GetFileNameWithoutExtension(db), Path.GetFileNameWithoutExtension(expectedDb), StringComparison.OrdinalIgnoreCase)));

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
        var hit = MaterialLibraryCache.TryGetSldmat(path)?.FindByName(requestedName, requestedClass);
        return hit == null ? null : (hit.ClassName, hit.Name, hit.MatId, hit.HasEnvData, hit.DensityKgM3);
    }

    static (string ClassName, string MatName)? FindByMatId(string path, string matId)
    {
        var hit = MaterialLibraryCache.TryGetSldmat(path)?.FindByMatId(matId);
        return hit == null ? null : (hit.ClassName, hit.Name);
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
