using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SolidworksMcp.Cli;

internal static partial class BatchEngine
{
    public delegate Task<(bool Ok, JsonNode? Data, string? Error, JsonObject? RawEnvelope)> StepInvoker(
        ToolDescriptor tool,
        JsonObject args,
        string? cwd,
        CancellationToken ct);

    public sealed record BatchUndoHooks(
        Func<string, CancellationToken, Task<bool>> BeginUndoAsync,
        Func<string, string, CancellationToken, Task<bool>> FinishUndoAsync);

    [GeneratedRegex(@"^\$(?<ref>[A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+|\[\d+\])*)$", RegexOptions.Compiled)]
    private static partial Regex WholeRefRegex();

    [GeneratedRegex(@"\$\{(?<ref>[A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+|\[\d+\])*)\}", RegexOptions.Compiled)]
    private static partial Regex TemplateRefRegex();

    sealed record Step(string Id, ToolDescriptor Tool, JsonObject Args, JsonObject? Require);

    [GeneratedRegex(@"^(?:[A-Za-z_][A-Za-z0-9_-]*|\[\d+\])(?:\.[A-Za-z_][A-Za-z0-9_-]*|\[\d+\])*$")]
    private static partial Regex ResultPathRegex();

    static bool Number(JsonNode? node, out double n)
    {
        n = 0;
        return node?.GetValueKind() == JsonValueKind.Number &&
            double.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n);
    }

    static JsonObject? ParseRequirements(JsonObject step, string id)
    {
        if (!step.TryGetPropertyValue("require", out var raw)) return null;
        if (raw is not JsonObject check || check.Count == 0)
            throw new CliArgumentException($"步骤 {id} 的 require 必须是非空对象。");
        foreach (var (path, expected) in check)
        {
            if (!ResultPathRegex().IsMatch(path))
                throw new CliArgumentException($"步骤 {id} 的 require 路径无效：{path}");
            try { TokenizePath(path); }
            catch (ArgumentException ex) { throw new CliArgumentException(ex.Message); }
            if (expected is JsonObject range && (range.Count != 2 ||
                !Number(range["value"], out _) || !Number(range["absTol"], out double tol) || tol < 0))
                throw new CliArgumentException($"步骤 {id} 的 require.{path} 数值条件需要 value 与非负 absTol。");
            if (expected?.GetValueKind() == JsonValueKind.Number && !Number(expected, out _))
                throw new CliArgumentException($"步骤 {id} 的 require.{path} 需要有限数。");
        }
        return check;
    }

    static string? CheckResult(JsonNode? data, JsonObject require)
    {
        foreach (var (path, expected) in require)
        {
            var actual = data;
            foreach (var token in TokenizePath(path))
            {
                if (token.IsIndex && actual is JsonArray array && token.Index < array.Count)
                    actual = array[token.Index];
                else if (!token.IsIndex && actual is JsonObject obj && TryGetPropertyIgnoreCase(obj, token.Property!, out var child))
                    actual = child;
                else
                    return $"验收字段 {path} 不存在。";
            }
            bool ok = expected is JsonObject range
                ? Number(actual, out var a) && Number(range["value"], out var v) &&
                    Number(range["absTol"], out var t) && Math.Abs(a - v) <= t
                : JsonNode.DeepEquals(actual, expected);
            if (!ok) return $"验收字段 {path} 不满足条件，期望 {expected?.ToJsonString() ?? "null"}。";
        }
        return null;
    }

    static List<Step> ValidateSteps(JsonArray steps)
    {
        var plan = new List<Step>(steps.Count);
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step)
                throw new CliArgumentException($"batch 第 {i + 1} 步必须是 JSON 对象。");
            foreach (var field in step)
                if (field.Key is not ("cmd" or "id" or "args" or "require"))
                    throw new CliArgumentException($"batch 第 {i + 1} 步未知字段 {field.Key}。");

            string id = $"step{i + 1}";
            if (step.TryGetPropertyValue("id", out var idNode))
            {
                if (idNode is not JsonValue v || !v.TryGetValue<string>(out var value))
                    throw new CliArgumentException($"batch 第 {i + 1} 步 id 必须是字符串。");
                id = value.Trim();
            }
            if (id.Length == 0 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                || id.All(char.IsAsciiDigit) || id.Equals("prev", StringComparison.OrdinalIgnoreCase) || available.Contains(id))
                throw new CliArgumentException($"batch 第 {i + 1} 步 id 无效或重复：{id}。prev 与数字索引为保留名称。");
            if (step["cmd"] is not JsonValue cmd || !cmd.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
                throw new CliArgumentException($"步骤 {id} 缺少有效的 cmd。");
            var tool = ToolRegistry.ResolveCommandString(name.Trim())
                ?? throw new CliArgumentException($"步骤 {id} 未知命令 {name}。");
            if (step.ContainsKey("args") && step["args"] is not JsonObject)
                throw new CliArgumentException($"步骤 {id} 的 args 必须是对象。");
            var args = step["args"]?.DeepClone().AsObject() ?? new JsonObject();
            try
            {
                CliArgParser.ValidateArgsObject(tool, args, (p, node) =>
                {
                    if (!CheckReferences(node, available)) return false;
                    if (node is JsonValue || p.IsJsonElement) return true;
                    if (!p.ClrType.IsArray || node is not JsonArray array)
                        throw new CliArgumentException($"{p.Flag} 的参数结构无效。");
                    // Validate literal array items even when another item is a reference.
                    var literals = new JsonArray();
                    foreach (var item in array)
                        if (!CheckReferences(item, available)) literals.Add(item?.DeepClone());
                    CliArgParser.ConvertJsonNodeToClr(p, literals);
                    return true;
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ArgumentException or CliArgumentException)
            {
                throw new CliArgumentException($"步骤 {id} 参数无效：{ex.Message}");
            }
            plan.Add(new Step(id, tool, args, ParseRequirements(step, id)));
            available.Add(id);
            available.Add(i.ToString(CultureInfo.InvariantCulture));
            available.Add("prev");
        }
        return plan;
    }

    // Check every reference root now. Output fields and dynamic values are checked after interpolation.
    static bool CheckReferences(JsonNode? node, HashSet<string> available)
    {
        bool deferred = false;
        if (node is JsonArray array)
            foreach (var item in array) deferred |= CheckReferences(item, available);
        if (node is JsonObject obj)
            foreach (var item in obj) deferred |= CheckReferences(item.Value, available);
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !text.StartsWith("$$", StringComparison.Ordinal))
        {
            var whole = WholeRefRegex().Match(text);
            if (whole.Success) CheckRoot(whole);
            else if (text.Contains("${", StringComparison.Ordinal))
            {
                var matches = TemplateRefRegex().Matches(text);
                if (matches.Count != text.Split("${").Length - 1)
                    throw new CliArgumentException($"插值表达式无效：{text}");
                foreach (Match m in matches) CheckRoot(m);
            }
        }
        return deferred;

        void CheckRoot(Match match)
        {
            string root = TokenizePath(match.Groups["ref"].Value)[0].Property!;
            if (!available.Contains(root))
                throw new CliArgumentException($"引用了未知或尚未执行的步骤 {root}。");
            deferred = true;
        }
    }

    static bool IsAtomicUndoCandidate(ToolDescriptor tool, JsonObject resolvedArgs, out string documentHandle)
    {
        documentHandle = "";
        if (tool.ReadOnly) return false;
        if (tool.Group.Equals("doc", StringComparison.OrdinalIgnoreCase) &&
            tool.Action.ToLowerInvariant() is "new" or "open" or "close" or "connect" or "list" or "status" or "capabilities" or "headless" or "coverage" or "events" or "addins")
            return false;
        if (!TryGetPropertyIgnoreCase(resolvedArgs, "document", out var docNode)
            || docNode is not JsonValue jv
            || !jv.TryGetValue<string>(out var handle)
            || string.IsNullOrWhiteSpace(handle)
            || handle.Trim().Equals("session", StringComparison.OrdinalIgnoreCase))
            return false;
        documentHandle = handle.Trim();
        return true;
    }

    // Run locally before opening a pipe. The daemon also validates every request independently.
    internal static (int ExitCode, JsonObject Payload)? CheckBeforeSend(JsonNode batchInput)
    {
        try
        {
            var rejection = Preflight(batchInput, out _, out _, out _);
            return rejection == null ? null : (CliExitCodes.ExecutionError, rejection);
        }
        catch (CliArgumentException ex)
        {
            var payload = new JsonObject
            {
                ["ok"] = false, ["error"] = ex.Message, ["exitCode"] = CliExitCodes.ArgumentError,
                ["phase"] = "preflight", ["completed"] = 0, ["results"] = new JsonArray()
            };
            if (!string.IsNullOrEmpty(ex.Hint)) payload["hint"] = ex.Hint;
            return (CliExitCodes.ArgumentError, payload);
        }
    }

    static JsonObject? Preflight(JsonNode batchInput, out List<Step> plan, out bool stopOnError, out bool atomicUndo)
    {
        JsonArray stepsArray;
        stopOnError = true;
        atomicUndo = false;

        if (batchInput is JsonArray arr)
        {
            stepsArray = arr;
        }
        else if (batchInput is JsonObject obj)
        {
            if (obj["steps"] is not JsonArray s)
                throw new CliArgumentException("batch JSON 必须包含 \"steps\" 数组，或直接传入步骤数组 [...] 。");
            stepsArray = s;
            foreach (var field in obj)
                if (field.Key is not ("steps" or "stopOnError" or "stop_on_error" or "atomicUndo" or "atomic_undo"))
                    throw new CliArgumentException($"batch 未知字段 {field.Key}。");
            if (obj.ContainsKey("stopOnError") && obj.ContainsKey("stop_on_error"))
                throw new CliArgumentException("stopOnError 重复。");
            if ((obj.TryGetPropertyValue("stopOnError", out var option) || obj.TryGetPropertyValue("stop_on_error", out option))
                && (option is not JsonValue sv || !sv.TryGetValue<bool>(out stopOnError)))
                throw new CliArgumentException("stopOnError 必须是布尔值。");
            if (obj.ContainsKey("atomicUndo") && obj.ContainsKey("atomic_undo"))
                throw new CliArgumentException("atomicUndo 重复。");
            if ((obj.TryGetPropertyValue("atomicUndo", out var undoOpt) || obj.TryGetPropertyValue("atomic_undo", out undoOpt))
                && (undoOpt is not JsonValue uv || !uv.TryGetValue<bool>(out atomicUndo)))
                throw new CliArgumentException("atomicUndo 必须是布尔值。");
        }
        else
        {
            throw new CliArgumentException("batch 输入必须是 JSON 数组或包含 \"steps\" 字段的 JSON 对象。");
        }

        if (stepsArray.Count == 0)
            throw new CliArgumentException("batch 步骤列表不能为空。");

        plan = ValidateSteps(stepsArray);
        foreach (var step in plan)
        {
            if (ActionSupport.CheckArguments(step.Tool.LegacyName, step.Args) is not { } rejection) continue;
            rejection["phase"] = "preflight";
            rejection["failedStep"] = step.Id;
            rejection["completed"] = 0;
            rejection["results"] = new JsonArray();
            return rejection;
        }
        return null;
    }

    public static async Task<(bool Ok, JsonObject Payload)> ExecuteAsync(
        JsonNode batchInput,
        string? cwd,
        StepInvoker invoker,
        CancellationToken ct,
        BatchUndoHooks? undoHooks = null)
    {
        if (Preflight(batchInput, out var plan, out var stopOnError, out var atomicUndo) is { } rejection)
            return (false, rejection);
        var results = new JsonArray();
        var dataById = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        var envById = new Dictionary<string, JsonObject?>(StringComparer.OrdinalIgnoreCase);
        JsonNode? prevData = null;
        JsonObject? prevEnv = null;

        int completed = 0;
        string? failedStep = null;
        bool allOk = true;
        string? undoDocument = null;
        bool undoRecorded = false;
        bool undoFinished = false;
        string? undoWarning = null;

        try
        {
            for (int i = 0; i < plan.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (stepId, tool, rawArgs, require) = plan[i];
                try
                {
                    var resolvedArgs = (JsonObject)ResolveNode(rawArgs, stepId, dataById, envById, prevData, prevEnv)!;
                    // References may resolve to an unavailable action. Reject it before undo or dispatch.
                    if (ActionSupport.CheckArguments(tool.LegacyName, resolvedArgs) is { } unsupported)
                    {
                        unsupported["id"] = stepId;
                        unsupported["cmd"] = tool.FullCommand;
                        results.Add(unsupported);
                        failedStep ??= stepId;
                        allOk = false;
                        break;
                    }
                    if (atomicUndo && !undoRecorded && undoHooks != null &&
                        IsAtomicUndoCandidate(tool, resolvedArgs, out var docHandle))
                    {
                        try
                        {
                            if (await undoHooks.BeginUndoAsync(docHandle, ct))
                            {
                                undoDocument = docHandle;
                                undoRecorded = true;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            undoWarning = $"开启 atomicUndo 失败：{ex.Message}";
                        }
                    }

                    var (stepOk, data, err, env) = await invoker(tool, resolvedArgs, cwd, ct);
                    var stepRes = new JsonObject
                    {
                        ["id"] = stepId,
                        ["cmd"] = tool.FullCommand,
                        ["ok"] = stepOk
                    };
                    if (stepOk)
                    {
                        stepRes["data"] = data?.DeepClone();
                        // A postcondition is a hard stop. The COM operation has already run.
                        if (require != null && CheckResult(data, require) is string failure)
                        {
                            stepRes["ok"] = false;
                            stepRes["executed"] = true;
                            stepRes["type"] = "RequirementFailed";
                            stepRes["error"] = failure;
                            results.Add(stepRes);
                            failedStep ??= stepId;
                            allOk = false;
                            break;
                        }
                        completed++;
                    }
                    else
                    {
                        stepRes["error"] = err ?? "命令执行失败。";
                        if (env != null && env["type"] != null) stepRes["type"] = env["type"]?.DeepClone();
                        if (env?["errorCode"] != null) stepRes["errorCode"] = env["errorCode"]?.DeepClone();
                        allOk = false;
                        failedStep ??= stepId;
                    }
                    results.Add(stepRes);

                    dataById[stepId] = data;
                    dataById[i.ToString(CultureInfo.InvariantCulture)] = data;
                    envById[stepId] = env;
                    envById[i.ToString(CultureInfo.InvariantCulture)] = env;
                    prevData = data;
                    prevEnv = env;

                    if (!stepOk && (stopOnError || require != null ||
                        env?["errorCode"]?.ToString() is InteractiveSessionPolicy.Paused or "SW_INTERACTIVE_SESSION_REQUIRED")) break;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    prevData = null;
                    prevEnv = null;
                    results.Add(new JsonObject
                    {
                        ["id"] = stepId,
                        ["cmd"] = tool.FullCommand,
                        ["ok"] = false,
                        ["error"] = ex.Message
                    });
                    allOk = false;
                    failedStep ??= stepId;
                    if (stopOnError || require != null) break;
                }
            }
        }
        finally
        {
            if (undoRecorded && undoDocument != null && undoHooks != null)
            {
                try
                {
                    undoFinished = await undoHooks.FinishUndoAsync(undoDocument, "SolidworksMcp.Batch", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    undoWarning = string.IsNullOrEmpty(undoWarning)
                        ? $"关闭 atomicUndo 失败：{ex.Message}"
                        : $"{undoWarning}; 关闭 atomicUndo 失败：{ex.Message}";
                }
            }
        }

        var payload = new JsonObject
        {
            ["ok"] = allOk,
            ["completed"] = completed,
            ["total"] = plan.Count,
            ["failedStep"] = failedStep,
            ["results"] = results
        };
        if (atomicUndo)
        {
            payload["atomicUndo"] = true;
            payload["atomicUndoDocument"] = undoDocument;
            payload["atomicUndoRecorded"] = undoRecorded;
            payload["atomicUndoFinished"] = undoFinished;
            if (!string.IsNullOrEmpty(undoWarning))
                payload["atomicUndoWarning"] = undoWarning;
        }
        return (allOk, payload);
    }

    static JsonNode? ResolveNode(
        JsonNode? node,
        string stepId,
        Dictionary<string, JsonNode?> dataById,
        Dictionary<string, JsonObject?> envById,
        JsonNode? prevData,
        JsonObject? prevEnv)
    {
        if (node == null) return null;

        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var kv in obj)
                copy[kv.Key] = ResolveNode(kv.Value, stepId, dataById, envById, prevData, prevEnv);
            return copy;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
                copy.Add(ResolveNode(item, stepId, dataById, envById, prevData, prevEnv));
            return copy;
        }

        if (node is JsonValue jv && jv.TryGetValue<string>(out var str))
        {
            if (str.StartsWith("$$", StringComparison.Ordinal))
                return JsonValue.Create(str[1..]);

            // Whole-value typed reference: "$s1.document", "$prev.feature.ref", "$s2.entities[0].objects[0].ref"
            var wholeMatch = WholeRefRegex().Match(str);
            if (wholeMatch.Success)
            {
                var expr = wholeMatch.Groups["ref"].Value;
                var resolved = EvaluateRef(expr, stepId, dataById, envById, prevData, prevEnv);
                return resolved?.DeepClone();
            }

            // Embedded string interpolation: "D:\out\${doc.title}.sldprt"
            if (str.Contains("${", StringComparison.Ordinal))
            {
                var replaced = TemplateRefRegex().Replace(str, m =>
                {
                    var expr = m.Groups["ref"].Value;
                    var resolved = EvaluateRef(expr, stepId, dataById, envById, prevData, prevEnv);
                    return NodeToInlineString(resolved);
                });
                return JsonValue.Create(replaced);
            }
        }

        return node.DeepClone();
    }

    static JsonNode? EvaluateRef(
        string expr,
        string stepId,
        Dictionary<string, JsonNode?> dataById,
        Dictionary<string, JsonObject?> envById,
        JsonNode? prevData,
        JsonObject? prevEnv)
    {
        var tokens = TokenizePath(expr);
        if (tokens.Count == 0 || tokens[0].IsIndex)
            throw new ArgumentException($"步骤 \"{stepId}\" 插值表达式无效: \"${expr}\"");

        string rootKey = tokens[0].Property!;
        JsonNode? current;
        JsonObject? fallbackEnv;

        if (rootKey.Equals("prev", StringComparison.OrdinalIgnoreCase))
        {
            if (prevEnv == null && prevData == null)
                throw new ArgumentException($"步骤 \"{stepId}\" 无法引用 $prev（尚无前序步骤）。");
            current = prevData;
            fallbackEnv = prevEnv;
        }
        else if (dataById.TryGetValue(rootKey, out var foundData))
        {
            current = foundData;
            envById.TryGetValue(rootKey, out fallbackEnv);
        }
        else
        {
            throw new ArgumentException($"步骤 \"{stepId}\" 插值引用了未知或尚未执行的步骤 \"{rootKey}\"（表达式: \"${expr}\"）。");
        }

        int startIdx = 1;
        // Support both "$s1.document" (directly into data) and "$s1.data.document" (envelope-style)
        if (startIdx < tokens.Count && !tokens[startIdx].IsIndex
            && tokens[startIdx].Property!.Equals("data", StringComparison.OrdinalIgnoreCase)
            && (current is not JsonObject co || !HasPropertyIgnoreCase(co, "data")))
        {
            startIdx++;
        }
        else if (startIdx < tokens.Count && !tokens[startIdx].IsIndex
            && (tokens[startIdx].Property!.Equals("ok", StringComparison.OrdinalIgnoreCase)
                || tokens[startIdx].Property!.Equals("error", StringComparison.OrdinalIgnoreCase))
            && (current is not JsonObject co2 || !HasPropertyIgnoreCase(co2, tokens[startIdx].Property!))
            && fallbackEnv != null)
        {
            current = fallbackEnv;
        }

        for (int i = startIdx; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (current == null)
                throw new ArgumentException($"步骤 \"{stepId}\" 插值失败：\"${expr}\" 在段 {tok} 处遇到 null。");

            if (tok.IsIndex)
            {
                if (current is not JsonArray arr)
                    throw new ArgumentException($"步骤 \"{stepId}\" 插值失败：\"${expr}\" 中 [{tok.Index}] 目标不是数组。");
                if (tok.Index < 0 || tok.Index >= arr.Count)
                    throw new ArgumentException($"步骤 \"{stepId}\" 插值失败：\"${expr}\" 数组下标 [{tok.Index}] 越界（长度 {arr.Count}）。");
                current = arr[tok.Index];
            }
            else
            {
                if (current is not JsonObject obj)
                    throw new ArgumentException($"步骤 \"{stepId}\" 插值失败：\"${expr}\" 中 \".{tok.Property}\" 目标不是对象。");
                if (!TryGetPropertyIgnoreCase(obj, tok.Property!, out var next))
                    throw new ArgumentException($"步骤 \"{stepId}\" 插值失败：\"${expr}\" 找不到属性 \"{tok.Property}\"。");
                current = next;
            }
        }

        return current;
    }

    readonly record struct PathToken(string? Property, int Index, bool IsIndex)
    {
        public override string ToString() => IsIndex ? $"[{Index}]" : $".{Property}";
    }

    static List<PathToken> TokenizePath(string expr)
    {
        var list = new List<PathToken>();
        int i = 0;
        while (i < expr.Length)
        {
            if (expr[i] == '.')
            {
                i++;
                continue;
            }
            if (expr[i] == '[')
            {
                int end = expr.IndexOf(']', i + 1);
                if (end < 0) throw new ArgumentException($"插值路径缺少 ']': {expr}");
                var idxText = expr[(i + 1)..end];
                if (!int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                    throw new ArgumentException($"插值数组下标非法: [{idxText}]");
                list.Add(new PathToken(null, idx, true));
                i = end + 1;
            }
            else
            {
                int start = i;
                while (i < expr.Length && expr[i] != '.' && expr[i] != '[') i++;
                list.Add(new PathToken(expr[start..i], 0, false));
            }
        }
        return list;
    }

    static bool HasPropertyIgnoreCase(JsonObject obj, string name) => TryGetPropertyIgnoreCase(obj, name, out _);

    static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? value)
    {
        if (obj.TryGetPropertyValue(name, out value)) return true;
        foreach (var kv in obj)
        {
            if (kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    static string NodeToInlineString(JsonNode? node)
    {
        if (node == null) return "";
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s)) return s;
        return node.ToJsonString(CliJson.Compact);
    }
}
