namespace SolidworksMcp;

// Version-specific names live here. COM registration and license availability are separate facts.
internal sealed record SwProfile(int Major, int Year, string Support)
{
    public string DataFolder => $"SOLIDWORKS {Year}";
    public string PlasticsProgId => $"SimpoePlastics.SimpoePlastics.{Major}";
    public string WrapperProgId => $"SimpoeWrapper.SimpoeWrapperClass.{Major}";

    public static SwProfile For(int major) => major switch
    {
        33 => new(33, 2025, "baseline"),
        34 => new(34, 2026, "experimental"),
        _ => throw new NotSupportedException($"未支持的 SOLIDWORKS 主版本 {major}，仅支持 2025/2026。")
    };
}
