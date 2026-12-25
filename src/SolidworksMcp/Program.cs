using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

internal static class Program
{
    static async Task Main(string[] args)
    {
        var install = SwCompatibility.InstallDir;
        var mainInterop = Path.Combine(install, "api", "redist", "SolidWorks.Interop.sldworks.dll");
        SwCompatibility.Verify(AssemblyName.GetAssemblyName(mainInterop).Version!.ToString());
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (name.Name?.StartsWith("SolidWorks.Interop.", StringComparison.Ordinal) != true) return null;
            var path = Path.Combine(install, "api", "redist", name.Name + ".dll");
            if (!File.Exists(path)) return null;
            SwCompatibility.Verify(AssemblyName.GetAssemblyName(path).Version!.ToString());
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        };
        await Run(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task Run(string[] args)
    {
        if (args.Contains("--catalog-stats"))
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new ApiCatalog().Statistics()));
            return;
        }
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton<ApiCatalog>();
        builder.Services.AddSingleton<SwWorker>();
        builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<SwTools>();
        await builder.Build().RunAsync();
    }
}
