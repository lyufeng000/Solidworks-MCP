using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace SolidworksMcp.Cli;

internal static class SwMcpRunner
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int PrintCatalogStats()
    {
        SwCompatibility.VerifyInstalledInterop();
        Console.WriteLine(JsonSerializer.Serialize(new ApiCatalog().Statistics(), CliJson.Compact));
        return CliExitCodes.Ok;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<int> RunMcpServerAsync(string[] args)
    {
        SwCompatibility.VerifyInstalledInterop();
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton<ApiCatalog>();
        builder.Services.AddSingleton<SwWorker>();
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "SolidworksMcp", Version = CliApp.ProductVersion };
        }).WithStdioServerTransport().WithTools<SwTools>();
        await builder.Build().RunAsync();
        return CliExitCodes.Ok;
    }
}
