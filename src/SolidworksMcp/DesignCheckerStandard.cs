namespace SolidworksMcp;

internal static partial class DesignCheckerUtil
{
    internal static string ResolveAddInOrNativeStandardForProbe(string? requested, IReadOnlyList<string> discovered, Func<string, string> toAbsolute)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string trimmed = requested.Trim();
            if (Path.IsPathFullyQualified(trimmed) || trimmed.Contains('\\') || trimmed.Contains('/'))
            {
                string abs = toAbsolute(trimmed);
                if (!File.Exists(abs))
                    throw new ArgumentException($"指定的标准检查文件不存在：{abs}");
                return abs;
            }
            string stem = Path.GetFileNameWithoutExtension(trimmed);
            var matched = discovered.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileNameWithoutExtension(f), stem, StringComparison.OrdinalIgnoreCase));
            return matched ?? trimmed;
        }
        return discovered.FirstOrDefault() ?? "iso";
    }
}
