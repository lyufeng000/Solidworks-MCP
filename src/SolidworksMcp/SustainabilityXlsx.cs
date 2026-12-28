using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace SolidworksMcp;

internal sealed record SustainabilityXlsxStage(
    string Stage,
    double CarbonKgCo2e,
    double EnergyMj,
    double AirKgSo2e,
    double WaterKgPo4e);

internal static class SustainabilityXlsx
{
    static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static void WriteMinimalXlsx(
        string absPath,
        string docTitle,
        string docType,
        string matName,
        double massKg,
        string mfgRegion,
        string useRegion,
        string procKey,
        IReadOnlyList<SustainabilityXlsxStage> rows)
    {
        string? dir = Path.GetDirectoryName(absPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var sheetRows = new List<XElement>();
        int rowIndex = 1;

        sheetRows.Add(BuildRow(rowIndex++,
            TextCell("A", rowIndex - 1, "Stage"),
            TextCell("B", rowIndex - 1, "CarbonFootprint (kg CO2e)"),
            TextCell("C", rowIndex - 1, "TotalEnergy (MJ)"),
            TextCell("D", rowIndex - 1, "AirAcidification (kg SO2e)"),
            TextCell("E", rowIndex - 1, "WaterEutrophication (kg PO4e)")));

        foreach (var item in rows)
        {
            int r = rowIndex++;
            sheetRows.Add(BuildRow(r,
                TextCell("A", r, item.Stage),
                NumberCell("B", r, item.CarbonKgCo2e),
                NumberCell("C", r, item.EnergyMj),
                NumberCell("D", r, item.AirKgSo2e),
                NumberCell("E", r, item.WaterKgPo4e)));
        }

        rowIndex++; // blank separator row
        (string Key, string Value)[] meta =
        [
            ("Document", docTitle),
            ("DocumentType", docType),
            ("Material", matName),
            ("MassKg", massKg.ToString("F6", CultureInfo.InvariantCulture)),
            ("ManufacturingRegion", mfgRegion),
            ("ManufacturingProcess", procKey),
            ("UseRegion", useRegion)
        ];
        foreach (var (k, v) in meta)
        {
            int r = rowIndex++;
            sheetRows.Add(BuildRow(r,
                TextCell("A", r, k),
                TextCell("B", r, v)));
        }

        var sheetXml = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "worksheet",
                new XElement(MainNs + "sheetData", sheetRows)));

        var workbookXml = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", RelNs.NamespaceName),
                new XElement(MainNs + "sheets",
                    new XElement(MainNs + "sheet",
                        new XAttribute("name", "Sustainability"),
                        new XAttribute("sheetId", "1"),
                        new XAttribute(RelNs + "id", "rId1")))));

        const string contentTypes = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """;

        const string rootRels = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """;

        const string workbookRels = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """;

        using var fs = new FileStream(absPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        WriteEntry(zip, "[Content_Types].xml", contentTypes);
        WriteEntry(zip, "_rels/.rels", rootRels);
        WriteEntry(zip, "xl/workbook.xml", SerializeXml(workbookXml));
        WriteEntry(zip, "xl/_rels/workbook.xml.rels", workbookRels);
        WriteEntry(zip, "xl/worksheets/sheet1.xml", SerializeXml(sheetXml));
    }

    static XElement BuildRow(int rowIndex, params XElement[] cells) =>
        new(MainNs + "row", new XAttribute("r", rowIndex.ToString(CultureInfo.InvariantCulture)), cells);

    static XElement TextCell(string col, int rowIndex, string? text) =>
        new(MainNs + "c",
            new XAttribute("r", $"{col}{rowIndex}"),
            new XAttribute("t", "inlineStr"),
            new XElement(MainNs + "is",
                new XElement(MainNs + "t", SanitizeXmlText(text))));

    static XElement NumberCell(string col, int rowIndex, double value) =>
        new(MainNs + "c",
            new XAttribute("r", $"{col}{rowIndex}"),
            new XElement(MainNs + "v", (double.IsFinite(value) ? value : 0.0).ToString("G", CultureInfo.InvariantCulture)));

    static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD))
                sb.Append(c);
        }
        return sb.ToString();
    }

    static string SerializeXml(XDocument doc) =>
        (doc.Declaration != null ? doc.Declaration + Environment.NewLine : "") + doc.ToString(SaveOptions.DisableFormatting);

    static void WriteEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
        writer.Write(content);
    }
}
