using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using SolidworksMcp.Cli;

namespace SolidworksMcp;

internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.OutputEncoding = utf8NoBom;
            Console.InputEncoding = utf8NoBom;
        }
        catch { }

        var installDir = new Lazy<string>(() => SwCompatibility.InstallDir, LazyThreadSafetyMode.ExecutionAndPublication);
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (name.Name?.StartsWith("SolidWorks.Interop.", StringComparison.Ordinal) != true) return null;
            var install = installDir.Value;
            var path = Path.Combine(install, "api", "redist", name.Name + ".dll");
            if (name.Name == "SolidWorks.Interop.swinspectionAddIn")
            {
                path = Path.GetFullPath(Path.Combine(install, "..", "SOLIDWORKS Inspection", "SWAddin", name.Name + ".dll"));
                if (!File.Exists(path)) return null;
                var identity = AssemblyName.GetAssemblyName(path);
                if (identity.Name != name.Name || Convert.ToHexString(identity.GetPublicKeyToken() ?? []) != "ECE7262F96549208") return null;
            }
            else if (name.Name == "SolidWorks.Interop.swdocumentmgr" && !File.Exists(path))
            {
                string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
                if (!string.IsNullOrWhiteSpace(common))
                    path = Path.Combine(common, "SOLIDWORKS Shared", name.Name + ".dll");
            }
            if (!File.Exists(path)) return null;
            SwCompatibility.Verify(AssemblyName.GetAssemblyName(path).Version!.ToString());
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        };

        return await CliApp.RunAsync(args);
    }
}
