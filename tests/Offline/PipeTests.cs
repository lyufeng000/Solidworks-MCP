using System.IO.Pipes;
using System.Text.Json;
using SolidworksMcp.Cli;

static class PipeTests
{
    public static async Task Run()
    {
        const string key = "SW_CLI_TIMEOUT_SECONDS";
        string? previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "1");
            await CheckReplyLoss("invoke", false);
            await CheckReplyLoss("batch", false);
            await CheckReplyLoss("invoke", true);
            await CheckReplyLoss("batch", true);
        }
        finally { Environment.SetEnvironmentVariable(key, previous); }
    }

    // The test daemon accepts a full write, then either loses the reply or stops responding.
    static async Task CheckReplyLoss(string kind, bool stall)
    {
        string name = $"sw-offline-{Guid.NewGuid():N}";
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var request = new IpcRequest { Type = kind, Cmd = "doc new" };
        var send = stall ? IpcProtocol.SendWithAutoStartAsync(name, request, ct: guard.Token)
                         : IpcProtocol.SendAfterStartupAsync(name, request, 0, guard.Token);
        await server.WaitForConnectionAsync(guard.Token);
        using var reader = new StreamReader(server, leaveOpen: true);
        string line = await reader.ReadLineAsync(guard.Token) ?? throw new Exception("Missing request");
        var received = JsonSerializer.Deserialize<IpcRequest>(line, CliJson.Compact)!;
        if (received.Type != kind || received.DeadlineTick is not long deadline || deadline - Environment.TickCount64 > 1000)
            throw new Exception("Execution deadline missing from request");
        if (!stall) server.Disconnect();
        try
        {
            await send;
            throw new Exception("Lost reply unexpectedly succeeded");
        }
        catch (IOException) when (!stall)
        {
            // A replay would connect again or spin until the guard expires.
            using var observation = new CancellationTokenSource(300);
            try
            {
                await server.WaitForConnectionAsync(observation.Token);
                throw new Exception("Request replayed");
            }
            catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
        }
        catch (TimeoutException) when (stall)
        {
            if (Environment.TickCount64 < deadline - 100) throw new Exception("Unexpected early timeout");
        }
        Console.WriteLine($"PASS {kind} {(stall ? "reply timeout" : "no replay after lost cold reply")}");
    }
}
