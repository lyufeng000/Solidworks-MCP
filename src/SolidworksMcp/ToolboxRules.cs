using System.Text.RegularExpressions;

namespace SolidworksMcp;

// Toolbox uses fields, grid references and simple conditional branches in its
// configuration tables. Resolve only these expressions. Never execute database text.
internal static class ToolboxRules
{
    static readonly Regex Tokens = new(@"\[([^\[\]]+)\]|<grid(\d+)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    internal static bool Number(string value, out double result)
    {
        if (double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out result)) return double.IsFinite(result);
        // Some PEM inch sizes use fractional nominal lengths rather than decimal inches.
        var fraction = Regex.Match(value, @"^(?:(\d{1,6})[ -])?(\d{1,6})/(\d{1,6})$");
        if (!fraction.Success) return false;
        int N(int i) => fraction.Groups[i].Success
            ? int.Parse(fraction.Groups[i].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        int top = N(2), bottom = N(3);
        if (bottom == 0 || fraction.Groups[1].Success && top >= bottom) return false;
        result = N(1) + (double)top / bottom;
        return true;
    }

    internal static string Evaluate(string expression, Func<string,string> field, Func<string,string> grid)
    {
        var body = expression.Trim();
        if (body.Length > 4096) throw new InvalidDataException("Toolbox 公式过长。");
        if (body.StartsWith('{') && body.EndsWith('}')) body = body[1..^1];
        string Expand(string fragment)
        {
            var literals = Tokens.Replace(fragment, "");
            if (literals.IndexOfAny(['[',']','<','>','{','}','$']) >= 0)
                throw new NotSupportedException("无法解析选型公式 " + expression);
            return Tokens.Replace(fragment, m => {
                var value = m.Groups[1].Success ? field(m.Groups[1].Value.Trim()) : grid(m.Groups[2].Value);
                if (value.Length > 1024) throw new InvalidDataException("Toolbox 选型值过长。");
                return value;
            });
        }
        if (!body.StartsWith("$IF$", StringComparison.OrdinalIgnoreCase)) return Expand(body);
        if (!body.EndsWith("$ENDIF$", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("无法解析选型条件 " + expression);
        foreach (string branch in body[4..^7].Split('|'))
        {
            int colon = branch.IndexOf(':');
            int eq = branch.IndexOf('=');
            if (eq <= 0 || eq >= colon) throw new NotSupportedException("不支持的选型条件 " + branch);
            if (Expand(branch[..eq]).Equals(Expand(branch[(eq+1)..colon]), StringComparison.OrdinalIgnoreCase))
                return Expand(branch[(colon+1)..]);
        }
        return "";
    }

    internal static string DatabasePath(string root) =>
        Path.Combine(root, "lang", "english", "swbrowser.sldedb");

    internal static string SelectToolboxRoot(IEnumerable<string?> candidates, Func<string, bool>? dbFileExists = null)
    {
        dbFileExists ??= File.Exists;
        string? firstQualifiedRoot = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string trimmed = raw.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) continue;

            string full;
            try
            {
                full = Path.GetFullPath(trimmed);
            }
            catch
            {
                continue;
            }

            // If a registry value points directly to swbrowser.sldedb, derive the Toolbox root directory.
            if (Path.GetFileName(full).Equals("swbrowser.sldedb", StringComparison.OrdinalIgnoreCase))
            {
                var langDir = Directory.GetParent(Path.GetDirectoryName(full) ?? "");
                var derivedRoot = langDir?.Parent?.FullName;
                if (!string.IsNullOrWhiteSpace(derivedRoot))
                    full = derivedRoot;
            }

            if (!seen.Add(full)) continue;
            firstQualifiedRoot ??= full;

            if (dbFileExists(DatabasePath(full)))
                return full;
        }

        if (firstQualifiedRoot != null)
            return firstQualifiedRoot;

        throw new InvalidOperationException("当前 SOLIDWORKS 未配置 Toolbox Data Location。");
    }
}
