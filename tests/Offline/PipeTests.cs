using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidworksMcp.Cli;

static class PipeTests
{
    public static async Task Run()
    {
        const string key = "SW_CLI_TIMEOUT_SECONDS";
        const string pipeEnvKey = "SW_CLI_PIPE";
        string? previous = Environment.GetEnvironmentVariable(key);
        string? previousPipe = Environment.GetEnvironmentVariable(pipeEnvKey);
        try
        {
            Environment.SetEnvironmentVariable(pipeEnvKey, null);
            string defaultPipe = IpcProtocol.GetPipeName();
            string expectedPrefix = $"solidworks-cli-sw{IpcProtocol.TargetYear}-";
            if (!defaultPipe.StartsWith(expectedPrefix, StringComparison.Ordinal))
                throw new Exception($"Default pipe name missing target year prefix: {defaultPipe}");
            foreach (var bad in new[] { "", "   ", @"a\b", "a/b", "foo..bar", "bad\0pipe", "bad\npipe", new string('a', IpcProtocol.MaxPipeNameLength + 1) })
            {
                bool rejected = false;
                try { IpcProtocol.ValidatePipeName(bad); }
                catch (ArgumentException) { rejected = true; }
                if (!rejected) throw new Exception($"Invalid pipe name accepted: {bad}");
            }
            if (IpcProtocol.GetMutexName("valid-pipe_1") != @"Local\SolidworksCli.Daemon.valid-pipe_1")
                throw new Exception("Unexpected mutex name format");
            Console.WriteLine("PASS Year-scoped default pipe name and pipe name validation");

            var movie = new IpcRequest { Cmd = "view visualize",
                Args = JsonNode.Parse("""{"action":"animation","settings":{"frames":60}}""")!.AsObject() };
            var batch = new IpcRequest { Type = "batch",
                Batch = JsonNode.Parse("""{"steps":[{"cmd":"sw_visualize","args":{"action":"animation","settings":{"frames":24}}},{"cmd":"sw view.visualize","args":{"action":"animation"}}]}""") };
            if (IpcProtocol.DefaultExecutionTimeoutMs(movie) != 10920000 ||
                IpcProtocol.DefaultExecutionTimeoutMs(batch) != 6720000 ||
                IpcProtocol.DefaultExecutionTimeoutMs(new IpcRequest()) != 600000)
                throw new Exception("Visualize animation deadline");
            movie.Args["settings"]!["frames"] = 1800;
            if (IpcProtocol.DefaultExecutionTimeoutMs(movie) != 86400000) throw new Exception("Visualize timeout cap");
            Console.WriteLine("PASS Visualize invocation, batch and default deadlines");
            Environment.SetEnvironmentVariable(key, "1");
            await CheckReplyLoss("invoke", false);
            await CheckReplyLoss("batch", false);
            await CheckReplyLoss("invoke", true);
            await CheckReplyLoss("batch", true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
            Environment.SetEnvironmentVariable(pipeEnvKey, previousPipe);
        }
    }

    // The test daemon accepts a full write, then either loses the reply or stops responding.
    static async Task CheckReplyLoss(string kind, bool stall)
    {
        string name = $"sw-offline-{Guid.NewGuid():N}";
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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
