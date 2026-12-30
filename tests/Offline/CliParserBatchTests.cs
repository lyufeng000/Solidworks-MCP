using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidworksMcp.Cli;

static class CliParserBatchTests
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("CliParserBatchTests FAILED: " + name);
        Console.WriteLine($"PASS {name}");
    }

    // 供反射构建真实 ToolDescriptor 的测试桩方法
    sealed class FakeCliTools
    {
        public static void ConnectStub(bool visible = true) { }
        public static void StudyStub(string document = "", string action = "read", bool confirm = false) { }
        public static void EventsStub(string action = "read", long after = 0, int limit = 100) { }
        public static void ConstraintsStub(string document, string[][]? constraints = null, double depthMm = 10.0) { }
        public static void NullableJsonStub(string document, JsonElement? nativeParameters = null, JsonElement? expectations = null) { }
    }

    static ToolDescriptor MakeTool(string group, string action, string legacy, string methodName)
    {
        var method = typeof(FakeCliTools).GetMethod(methodName)!;
        var parameters = ToolRegistry.BuildMethodParameters(method, legacy);
        return new ToolDescriptor(
            Group: group,
            Action: action,
            LegacyName: legacy,
            ShortSummary: methodName,
            Description: methodName,
            ReadOnly: false,
            Destructive: false,
            Method: method,
            Parameters: parameters);
    }

    public static async Task Run()
    {
        var eventsTool = MakeTool("doc", "events", "sw_events", nameof(FakeCliTools.EventsStub));
        var constraintsTool = MakeTool("feature", "constraints", "sw_constraints_stub", nameof(FakeCliTools.ConstraintsStub));
        var nullableJsonTool = MakeTool("sim", "flow", "sw_flow", nameof(FakeCliTools.NullableJsonStub));

        var study = MakeTool("sim", "plastics-study", "sw_plastics_study", nameof(FakeCliTools.StudyStub));
        var connect = MakeTool("doc", "connect", "sw_connect", nameof(FakeCliTools.ConnectStub));
        ToolRegistry.RegisterOfflineTools([eventsTool, constraintsTool, nullableJsonTool, study, connect]);

        // 1. ToolRegistry 类型格式化与示例支持 long 与 string[][]
        {
            var evSchema = ToolRegistry.BuildSchemaJson(eventsTool);
            var afterParam = evSchema["parameters"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(p => p["name"]!.GetValue<string>() == "after");
            Check(afterParam["type"]!.GetValue<string>() == "long",
                "ToolRegistry formats long parameter type as long");

            var cSchema = ToolRegistry.BuildSchemaJson(constraintsTool);
            var constraintsParam = cSchema["parameters"]!.AsArray()
                .Select(n => n!.AsObject())
                .Single(p => p["name"]!.GetValue<string>() == "constraints");
            Check(constraintsParam["type"]!.GetValue<string>() == "string[][]?",
                "ToolRegistry formats string[][]? parameter type as string[][]?");
        }

        // 2. CliArgParser 正确解析 long（含超 32 位整数）与 string[][]
        {
            long bigVal = 5_000_000_000L;
            var parsedLong = CliArgParser.ParseForTool(eventsTool, ["--action", "read", "--after", bigVal.ToString()]);
            var boundLong = CliArgParser.BindToMethodArguments(eventsTool, parsedLong.Args, CancellationToken.None);
            Check(boundLong[1] is long l && l == bigVal,
                "CliArgParser parses and binds 64-bit long from CLI flag");

            var parsedLongFromJson = CliArgParser.ParseForTool(eventsTool, ["--json", "{\"after\":9000000000}"]);
            var boundLongFromJson = CliArgParser.BindToMethodArguments(eventsTool, parsedLongFromJson.Args, CancellationToken.None);
            Check(boundLongFromJson[1] is long l2 && l2 == 9_000_000_000L,
                "CliArgParser parses and binds 64-bit long from JSON");

            var parsedMatrix = CliArgParser.ParseForTool(constraintsTool, [
                "--document", "sw:1",
                "--constraints", "[[\"FaceA\",\"FaceB\"],[\"Edge1\",\"Edge2\",\"Edge3\"]]"
            ]);
            var boundMatrix = CliArgParser.BindToMethodArguments(constraintsTool, parsedMatrix.Args, CancellationToken.None);
            var matrix = boundMatrix[1] as string[][];
            Check(matrix != null
                && matrix.Length == 2
                && matrix[0].SequenceEqual(["FaceA", "FaceB"])
                && matrix[1].SequenceEqual(["Edge1", "Edge2", "Edge3"]),
                "CliArgParser parses and binds string[][] from CLI flag");

            var parsedMatrixJson = CliArgParser.ParseForTool(constraintsTool, [
                "--json", "{\"document\":\"sw:1\",\"constraints\":[[\"x\",\"y\"]]}"
            ]);
            var boundMatrixJson = CliArgParser.BindToMethodArguments(constraintsTool, parsedMatrixJson.Args, CancellationToken.None);
            var matrix2 = boundMatrixJson[1] as string[][];
            Check(matrix2 != null && matrix2.Length == 1 && matrix2[0].SequenceEqual(["x", "y"]),
                "CliArgParser parses and binds string[][] from JSON");
        }

        // 3. CliArgParser 拒绝标量小数带千分位逗号（如 10,5 和 10,20,30）
        {
            foreach (var bad in new[] { "10,5", "10,20,30", "1,000" })
            {
                bool rejected = false;
                try
                {
                    CliArgParser.ParseForTool(constraintsTool, ["--document", "sw:1", "--depth-mm", bad]);
                }
                catch (CliArgumentException)
                {
                    rejected = true;
                }
                Check(rejected, $"CliArgParser rejects comma-formatted scalar double \"{bad}\"");
            }

            var okDouble = CliArgParser.ParseForTool(constraintsTool, ["--document", "sw:1", "--depth-mm", "10.5"]);
            var boundDouble = CliArgParser.BindToMethodArguments(constraintsTool, okDouble.Args, CancellationToken.None);
            Check(boundDouble[2] is double d && Math.Abs(d - 10.5) < 1e-12,
                "CliArgParser still accepts standard decimal double 10.5");
        }

        {
            var plan = JsonNode.Parse("""
                {"stopOnError":false,"steps":[
                  {"cmd":"doc events","args":{"action":"read"}},
                  {"cmd":"doc connect","args":{"visible":false}}
                ]}
                """)!;
            var hidden = BatchEngine.CheckBeforeSend(plan);
            Check(hidden?.Payload["errorCode"]?.ToString() == "SW_INTERACTIVE_SESSION_REQUIRED"
                && hidden?.Payload["completed"]?.GetValue<int>() == 0, "Hidden connections reject the entire batch");
            foreach (var text in new[] { " FALSE ", "0", "No" })
            {
                plan["steps"]![1]!["args"]!["visible"] = text;
                var variant = BatchEngine.CheckBeforeSend(plan);
                Check(variant?.Payload["errorCode"]?.ToString() == "SW_INTERACTIVE_SESSION_REQUIRED"
                    && variant?.Payload["completed"]?.GetValue<int>() == 0, "Hidden connection alias " + text);
            }
            plan["steps"]![1]!["args"]!["visible"] = true;
            foreach (var code in new[] { "SW_SESSION_PAUSED", "SW_INTERACTIVE_SESSION_REQUIRED" })
            {
                int count = 0;
                var (ok, result) = await BatchEngine.ExecuteAsync(plan, null, (_, _, _, _) =>
                {
                    count++;
                    var env = new JsonObject { ["errorCode"] = code };
                    return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((false, null, "stopped", env));
                }, CancellationToken.None);
                Check(!ok && count == 1 && result["results"]?[0]?["errorCode"]?.ToString() == code,
                    "Safety errors stop even a continue-on-error batch");
            }
        }

        // Unavailable actions are rejected even with confirmation. Literal actions block the entire plan.
        {
            var plan = JsonNode.Parse("""
                {"atomicUndo":true,"steps":[
                  {"id":"s1","cmd":"doc events","args":{"action":"read"}},
                  {"id":"s2","cmd":"sim plastics-study","args":{"action":"prepare","confirm":true}}
                ]}
                """)!;
            var rejected = BatchEngine.CheckBeforeSend(plan);
            Check(rejected is { } local && local.ExitCode == CliExitCodes.ExecutionError
                && local.Payload["phase"]?.ToString() == "preflight" && local.Payload["results"] is JsonArray { Count: 0 }
                && JsonNode.DeepEquals(local.Payload, BatchEngine.CheckBeforeSend(plan["steps"]!)?.Payload),
                "CLI rejects both batch input shapes before opening the daemon pipe");
            var (ok, result) = await BatchEngine.ExecuteAsync(plan, null,
                (_, _, _, _) => throw new Exception("must reject before dispatch"), CancellationToken.None);
            Check(!ok && JsonNode.DeepEquals(rejected?.Payload, result)
                && result["failedStep"]?.ToString() == "s2" && result["completed"]?.GetValue<int>() == 0
                && result["errorCode"]?.ToString() == "FEATURE_NOT_IMPLEMENTED" && result["sideEffects"]?.GetValue<bool>() == false,
                "Literal unavailable actions reject before any batch step");
            plan["steps"]![1]!["args"]!["action"] = "$s1.operation";
            Check(BatchEngine.CheckBeforeSend(plan) == null,
                "CLI leaves interpolated actions for the daemon to validate after resolution");
            var invalid = BatchEngine.CheckBeforeSend(JsonNode.Parse("""[{"cmd":"missing command"}]""")!);
            Check(invalid is { } bad && bad.ExitCode == CliExitCodes.ArgumentError
                && bad.Payload["phase"]?.ToString() == "preflight" && bad.Payload["completed"]?.GetValue<int>() == 0
                && bad.Payload["results"] is JsonArray { Count: 0 }, "CLI preserves preflight argument error details");
            int dispatched = 0;
            var (dynamicOk, dynamicResult) = await BatchEngine.ExecuteAsync(plan, null, (_, _, _, _) =>
            {
                dispatched++;
                var data = new JsonObject { ["operation"] = "prepare" };
                return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, data, null, null));
            }, CancellationToken.None);
            Check(!dynamicOk && dispatched == 1 && dynamicResult["completed"]?.GetValue<int>() == 1
                && dynamicResult["results"]?[1]?["errorCode"]?.ToString() == "FEATURE_NOT_IMPLEMENTED",
                "Interpolated unavailable actions never dispatch");
        }

        // 4. BatchEngine 预检接受 JsonElement? 参数中的 $s1.ref 插值（含嵌套对象/数组）
        {
            var batchJson = JsonNode.Parse("""
                {
                  "steps": [
                    {
                      "id": "s1",
                      "cmd": "doc events",
                      "args": { "action": "read", "after": 0 }
                    },
                    {
                      "id": "s2",
                      "cmd": "sim flow",
                      "args": {
                        "document": "$s1.doc",
                        "nativeParameters": {
                          "uuid": "$s1.ref",
                          "changes": {
                            "gravity": { "expected": false, "value": true }
                          }
                        },
                        "expectations": [
                          { "target": "$s1.ref" }
                        ]
                      }
                    }
                  ]
                }
                """)!;

            JsonObject? capturedStep2Args = null;
            var (allOk, payload) = await BatchEngine.ExecuteAsync(
                batchJson,
                cwd: null,
                invoker: (tool, args, _, _) =>
                {
                    if (tool.FullCommand == "doc events")
                    {
                        var data = new JsonObject
                        {
                            ["doc"] = "sw:sess:1",
                            ["ref"] = "uuid-abc-123"
                        };
                        return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, data, null, new JsonObject { ["ok"] = true, ["data"] = data.DeepClone() }));
                    }
                    capturedStep2Args = args.DeepClone().AsObject();
                    var bound = CliArgParser.BindToMethodArguments(tool, args, CancellationToken.None);
                    Check(bound[1] is JsonElement np && np.GetProperty("uuid").GetString() == "uuid-abc-123",
                        "BatchEngine binds interpolated JsonElement? nativeParameters accurately");
                    return Task.FromResult<(bool, JsonNode?, string?, JsonObject?)>((true, new JsonObject { ["synced"] = true }, null, null));
                },
                ct: CancellationToken.None);

            Check(allOk
                && payload["completed"]!.GetValue<int>() == 2
                && capturedStep2Args != null
                && capturedStep2Args["nativeParameters"]!["uuid"]!.GetValue<string>() == "uuid-abc-123"
                && capturedStep2Args["expectations"]![0]!["target"]!.GetValue<string>() == "uuid-abc-123",
                "BatchEngine preflight accepts $s1.ref inside nullable JsonElement? object and array");

            // 确认前向未定义引用在 JsonElement? 中仍然会在预检阶段被拒绝
            var badForward = JsonNode.Parse("""
                [
                  {
                    "id": "s1",
                    "cmd": "sim flow",
                    "args": {
                      "document": "sw:1",
                      "nativeParameters": { "uuid": "$future.ref" }
                    }
                  }
                ]
                """)!;
            bool rejectedForward = false;
            try
            {
                await BatchEngine.ExecuteAsync(badForward, null, (_, _, _, _) => throw new Exception("should not run"), CancellationToken.None);
            }
            catch (CliArgumentException)
            {
                rejectedForward = true;
            }
            Check(rejectedForward, "BatchEngine preflight still rejects forward reference inside JsonElement?");
        }

        // 5. IpcProtocol.QuoteArg 符合 Windows MSVCRT CommandLineToArgvW 转义规则
        {
            var cases = new (string Input, string Expected)[]
            {
                ("", "\"\""),
                ("plain", "plain"),
                (@"C:\SolidWorks\app.dll", @"C:\SolidWorks\app.dll"),
                (@"C:\Program Files\Solidworks MCP\SolidworksMcp.dll", "\"C:\\Program Files\\Solidworks MCP\\SolidworksMcp.dll\""),
                (@"\\server\share folder\part 1.sldprt", "\"\\\\server\\share folder\\part 1.sldprt\""),
                (@"C:\My Folder\", "\"C:\\My Folder\\\\\""),
                (@"C:\My Folder\\", "\"C:\\My Folder\\\\\\\\\""),
                ("a \"b\" c", "\"a \\\"b\\\" c\""),
                ("foo\\\"bar", "\"foo\\\\\\\"bar\""),
                ("a\\\\\"b", "\"a\\\\\\\\\\\"b\""),
                ("quote\"only", "\"quote\\\"only\"")
            };

            foreach (var (input, expected) in cases)
            {
                string actual = IpcProtocol.QuoteArg(input);
                Check(actual == expected, $"IpcProtocol.QuoteArg({input}) == {expected}");

                if (OperatingSystem.IsWindows())
                {
                    string[] parsed = ParseWindowsCommandLine("dummy.exe " + actual);
                    Check(parsed.Length == 2 && parsed[1] == input,
                        $"CommandLineToArgvW round-trip matches original for ({input})");
                }
            }
        }
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern nint CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint hMem);

    static string[] ParseWindowsCommandLine(string cmdLine)
    {
        nint argv = CommandLineToArgvW(cmdLine, out int argc);
        if (argv == 0) throw new InvalidOperationException("CommandLineToArgvW failed");
        try
        {
            var result = new string[argc];
            for (int i = 0; i < argc; i++)
            {
                nint ptr = Marshal.ReadIntPtr(argv, i * IntPtr.Size);
                result[i] = Marshal.PtrToStringUni(ptr) ?? "";
            }
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }
}
