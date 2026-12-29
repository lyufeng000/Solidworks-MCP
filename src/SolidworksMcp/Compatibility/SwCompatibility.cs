using System.Reflection;
using Microsoft.Win32;

namespace SolidworksMcp;

internal static class SwCompatibility
{
    public static readonly int BuildMajor = typeof(SwCompatibility).Assembly.GetReferencedAssemblies()
        .Single(a => a.Name == "SolidWorks.Interop.sldworks").Version!.Major;
    public static SwProfile Profile => SwProfile.For(BuildMajor);

    public static void Verify(string revision)
    {
        if (!int.TryParse(revision.Split('.')[0], out var major) || major != Profile.Major)
            throw new InvalidOperationException($"服务端目标 SW {Profile.Year}，实际版本 {revision}。请改用匹配的构建和 SW_INSTALL_DIR。");
    }

    internal static void VerifyInstalledInterop()
    {
        var mainInterop = Path.Combine(InstallDir, "api", "redist", "SolidWorks.Interop.sldworks.dll");
        if (!File.Exists(mainInterop))
            throw new FileNotFoundException($"未找到 SOLIDWORKS 主接口库：{mainInterop}。请检查 SW_INSTALL_DIR。", mainInterop);
        Verify(AssemblyName.GetAssemblyName(mainInterop).Version!.ToString());
    }

    public static string? RegisteredClass(string progId)
    {
        using var key = Registry.ClassesRoot.OpenSubKey(progId + @"\CLSID");
        return Guid.TryParse(key?.GetValue("") as string, out var id) ? id.ToString("B") : null;
    }

    static readonly Lazy<string> LazyInstallDir = new(ResolveInstallation, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static string InstallDir => LazyInstallDir.Value;

    static string ResolveInstallation()
    {
        var configured = Environment.GetEnvironmentVariable("SW_INSTALL_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        var clsid = RegisteredClass($"SldWorks.Application.{BuildMajor}");
        using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\LocalServer32");
        if (key?.GetValue("") is string command)
        {
            var path = Environment.ExpandEnvironmentVariables(command).TrimStart().TrimStart('"');
            int end = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (end > 0 && File.Exists(path[..(end+4)])) return Path.GetDirectoryName(Path.GetFullPath(path[..(end+4)]))!;
        }
        return @"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS";
    }

    public static object Describe(string? revision) => new
    {
        targetYear = Profile.Year,
        interopMajor = BuildMajor,
        connectedRevision = revision,
        verifiedRevision = Profile.VerifiedRevision,
        revisionMatchesBaseline = revision == null ? (bool?)null : Profile.MatchesVerifiedRevision(revision),
        support = Profile.Support,
        plastics = new
        {
            progId = Profile.PlasticsProgId,
            registered = RegisteredClass(Profile.PlasticsProgId) != null,
            wrapper = Profile.WrapperProgId,
            wrapperRegistered = RegisteredClass(Profile.WrapperProgId) != null,
            nativeInputSync = false,
            nativeProcessFile = new { actions = new[] { "prc_read", "prc_sync" }, copyOnly = true }
        },
        flow = new
        {
            nativeApiRegistered = RegisteredClass("NIKCommonApi2.BaseApiObject") != null,
            nativeInputSync = true,
            nativeParameters = new[] { "native_read", "native_sync" },
            nativeExistingProject = true
        },
        note = "注册与接口库状态不代表授权、原生求解或实机验收通过。"
    };
}
