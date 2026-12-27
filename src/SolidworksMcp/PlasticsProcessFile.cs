using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SolidworksMcp;

// The Simpoe wrapper cannot identify an active study. Work only on explicit
// native PRC files, without rewriting originals or guessing field units.
internal static class PlasticsProcessFile
{
    private sealed record Cell(int Offset, int Length, decimal Value);
    private static readonly Regex Scalar = new(
        @"^\s*Strc=\s*(3100[1-4])\s+Matd=\s*0\s+Valu=\s*(-?\d+(?:\.\d+)?)\s+Sr1=\s*(\d+)\s+Sr2=\s*(\d+)\s*\|\s*edit\s*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static List<Dictionary<string, Cell>> Parse(string text)
    {
        var sections = new List<Dictionary<string, Cell>>();
        Dictionary<string, Cell>? current = null;
        int offset = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.Trim() == "[Flpk_ProcessData]" && current == null)
            {
                current = new();
                sections.Add(current);
            }
            else if (current != null)
            {
                if (line.Trim() == "[EOF]") current = null;
                else if (line.TrimStart().StartsWith('['))
                    throw new InvalidDataException("PRC 工艺段未结束。");
                else if (Regex.IsMatch(line, @"^\s*Strc=\s*3100[1-4]\b"))
                {
                    var match = Scalar.Match(line);
                    var id = match.Groups[1].Value;
                    var number = match.Groups[2];
                    if (!match.Success || (match.Groups[3].Value, match.Groups[4].Value) !=
                            (id == "31001" ? ("50001", "2") : ("0", "0")) ||
                        !current.TryAdd(id, new Cell(offset + number.Index, number.Length,
                            decimal.Parse(number.Value, CultureInfo.InvariantCulture))))
                        throw new InvalidDataException("未知或重复的 PRC 工艺字段布局。");
                }
            }
            offset += line.Length + 1;
        }
        if (current != null || sections.Count is 0 or > 64 || sections.Any(s => s.Count != 4))
            throw new InvalidDataException("不支持或不完整的 Flpk_ProcessData 段。");
        return sections;
    }

    private static string FilePath(JsonElement input)
    {
        var path = input.GetString() ?? "";
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".prc", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"\\") || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("需要本机绝对 .PRC 文件路径。");
        return Path.GetFullPath(path);
    }

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    public static object Execute(string operation, JsonElement? input, bool requireAddIn)
    {
        if (requireAddIn || operation is not ("prc_read" or "prc_sync") || !input.HasValue)
            throw new ArgumentException("PRC 文件操作需要 prc_read/prc_sync 和 nativeParameters，不支持 requireAddIn。");
        bool write = operation == "prc_sync";
        var args = NativeSettings.Fields(input.Value, write
            ? ["source", "output", "sha256", "section", "changes"] : ["source"]);
        string source = FilePath(args["source"]);
        using var file = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 4_194_304) throw new InvalidDataException("PRC 文件超过 4 MiB。");
        byte[] data = new byte[file.Length];
        file.ReadExactly(data);
        // Latin1 is a byte-preserving mapping, including for localized comment text.
        string text = Encoding.Latin1.GetString(data);
        var sections = Parse(text);
        string? output = null;
        if (write)
        {
            if (!string.Equals(Digest(data), args["sha256"].GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("源文件已变化，请重新读取。");
            output = FilePath(args["output"]);
            int index = args["section"].GetInt32();
            if ((uint)index >= sections.Count) throw new ArgumentOutOfRangeException("section");
            var edits = new Dictionary<string, decimal>();
            foreach (var (id, item) in NativeSettings.Fields(args["changes"]))
            {
                var pair = NativeSettings.Fields(item, "expected", "value");
                if (!sections[index].TryGetValue(id, out var cell) || cell.Value != pair["expected"].GetDecimal())
                    throw new InvalidOperationException($"字段 {id} 不支持或原值不符。");
                decimal value = pair["value"].GetDecimal();
                if (value != decimal.Round(value, 6) || value is <= 0 or > 999999)
                    throw new ArgumentException("仅允许正值、最多六位小数和六位整数。");
                edits.Add(id, value);
            }
            var builder = new StringBuilder(text);
            foreach (var (id, value) in edits.OrderByDescending(p => sections[index][p.Key].Offset))
            {
                var cell = sections[index][id];
                builder.Remove(cell.Offset, cell.Length).Insert(cell.Offset, value.ToString("F6", CultureInfo.InvariantCulture));
            }
            byte[] candidate = Encoding.Latin1.GetBytes(builder.ToString());
            using var dest = File.Open(output, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            dest.Write(candidate);
            dest.Flush(true);
            dest.Position = 0;
            data = new byte[dest.Length];
            dest.ReadExactly(data);
            sections = Parse(Encoding.Latin1.GetString(data));
            if (!data.SequenceEqual(candidate) || edits.Any(p => sections[index][p.Key].Value != p.Value))
                throw new IOException("PRC 新文件回读失败，请勿使用。");
        }
        return new
        {
            source, output, sha256 = Digest(data), studyApplied = false, units = "raw",
            sections = sections.Select(s => s.ToDictionary(p => p.Key, p => p.Value.Value)).ToArray()
        };
    }
}
