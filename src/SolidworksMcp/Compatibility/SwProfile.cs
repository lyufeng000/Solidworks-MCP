namespace SolidworksMcp;

// Version-specific names live here. COM registration and license availability are separate facts.
internal sealed record SwProfile(int Major, int Year, string Support, string VerifiedRevision)
{
    public string DataFolder => $"SOLIDWORKS {Year}";
    public string PlasticsProgId => $"SimpoePlastics.SimpoePlastics.{Major}";
    public string WrapperProgId => $"SimpoeWrapper.SimpoeWrapperClass.{Major}";

    public bool MatchesVerifiedRevision(string? revision) =>
        string.Equals(revision, VerifiedRevision, StringComparison.Ordinal);

    public string? RevisionWarning(string? revision) =>
        string.IsNullOrWhiteSpace(revision) || MatchesVerifiedRevision(revision)
            ? null
            : $"当前 SOLIDWORKS {Year} 版本 {revision} 与实机验证基线 {VerifiedRevision} 存在小版本差异，已放行执行；请核对原生界面与输出结果。";

    public static SwProfile For(int major) => major switch
    {
        33 => new(33, 2025, "deprecated", "33.5.0"),
        34 => new(34, 2026, "baseline", "34.5.2"),
        _ => throw new NotSupportedException($"未支持的 SOLIDWORKS 主版本 {major}，仅支持 2026（2025 已弃用）。")
    };
}
