using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SolidworksMcp.Cli;

internal static class CliExitCodes
{
    public const int Ok = 0;
    public const int ExecutionError = 1;
    public const int ArgumentError = 2;
    public const int DaemonError = 3;
}

internal static class CliJson
{
    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public static readonly JsonSerializerOptions Pretty = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    public static void WriteStdout(JsonNode node, bool pretty = false)
    {
        Console.Out.WriteLine(node.ToJsonString(pretty ? Pretty : Compact));
    }

    public static void WriteErrorJson(string error, int exitCode, string? code = null, string? hint = null)
    {
        var obj = new JsonObject
        {
            ["ok"] = false,
            ["error"] = error,
            ["exitCode"] = exitCode
        };
        if (!string.IsNullOrEmpty(code)) obj["code"] = code;
        if (!string.IsNullOrEmpty(hint)) obj["hint"] = hint;
        Console.Out.WriteLine(obj.ToJsonString(Compact));
    }
}
