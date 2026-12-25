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

    [GeneratedRegex(@"^\$(?<ref>[A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+|\[\d+\])*)$", RegexOptions.Compiled)]
    private static partial Regex WholeRefRegex();

    [GeneratedRegex(@"\$\{(?<ref>[A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+|\[\d+\])*)\}", RegexOptions.Compiled)]
    private static partial Regex TemplateRefRegex();

    public static async Task<(bool Ok, JsonObject Payload)> ExecuteAsync(
        JsonNode batchInput,
        string? cwd,
        StepInvoker invoker,
        CancellationToken ct)
    {
        JsonArray stepsArray;
        bool stopOnError = true;

        if (batchInput is JsonArray arr)
        {
            stepsArray = arr;
        }
        else if (batchInput is JsonObject obj)
        {
            if (obj["steps"] is not JsonArray s)
                throw new CliArgumentException("batch JSON 必须包含 \"steps\" 数组，或直接传入步骤数组 [...] 。");
            stepsArray = s;
            if (obj["stopOnError"] is JsonValue sv && sv.TryGetValue<bool>(out var soe))
                stopOnError = soe;
            else if (obj["stop_on_error"] is JsonValue sv2 && sv2.TryGetValue<bool>(out var soe2))
                stopOnError = soe2;
        }
        else
        {
            throw new CliArgumentException("batch 输入必须是 JSON 数组或包含 \"steps\" 字段的 JSON 对象。");
        }

        if (stepsArray.Count == 0)
            throw new CliArgumentException("batch 步骤列表不能为空。");

        var results = new JsonArray();
        var dataById = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        var envById = new Dictionary<string, JsonObject?>(StringComparer.OrdinalIgnoreCase);
        JsonNode? prevData = null;
        JsonObject? prevEnv = null;

        int completed = 0;
        string? failedStep = null;
        bool allOk = true;

        for (int i = 0; i < stepsArray.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (stepsArray[i] is not JsonObject stepObj)
                throw new CliArgumentException($"batch 第 {i} 步必须是 JSON 对象。");

            string stepId = stepObj["id"]?.GetValue<string>()?.Trim() is { Length: > 0 } id ? id : $"step{i + 1}";
            string? cmd = stepObj["cmd"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(cmd))
                throw new CliArgumentException($"batch 步骤 \"{stepId}\" 缺少必填字段 \"cmd\"。");

            var tool = ToolRegistry.ResolveCommandString(cmd);
            if (tool == null)
            {
                var errMsg = $"未知命令 \"{cmd}\"。";
                results.Add(new JsonObject
                {
                    ["id"] = stepId,
                    ["cmd"] = cmd,
                    ["ok"] = false,
                    ["error"] = errMsg
                });
                allOk = false;
                failedStep ??= stepId;
                if (stopOnError) break;
                continue;
            }

            JsonObject rawArgs;
            if (stepObj["args"] == null)
            {
                rawArgs = new JsonObject();
            }
            else if (stepObj["args"] is JsonObject ao)
            {
                rawArgs = (JsonObject)ao.DeepClone();
            }
            else
            {
                var errMsg = $"步骤 \"{stepId}\" 的 \"args\" 必须是 JSON 对象。";
                results.Add(new JsonObject
                {
                    ["id"] = stepId,
                    ["cmd"] = tool.FullCommand,
                    ["ok"] = false,
                    ["error"] = errMsg
                });
                allOk = false;
                failedStep ??= stepId;
                if (stopOnError) break;
                continue;
            }

            JsonObject resolvedArgs;
            try
            {
                resolvedArgs = (JsonObject)ResolveNode(rawArgs, stepId, dataById, envById, prevData, prevEnv)!;
            }
            catch (Exception ex)
            {
                results.Add(new JsonObject
                {
                    ["id"] = stepId,
                    ["cmd"] = tool.FullCommand,
                    ["ok"] = false,
                    ["error"] = ex.Message
                });
                allOk = false;
                failedStep ??= stepId;
                if (stopOnError) break;
                continue;
            }

            try
            {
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
                    completed++;
                }
                else
                {
                    stepRes["error"] = err ?? "命令执行失败。";
                    if (env != null && env["type"] != null) stepRes["type"] = env["type"]?.DeepClone();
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

                if (!stepOk && stopOnError) break;
            }
            catch (Exception ex)
            {
                results.Add(new JsonObject
                {
                    ["id"] = stepId,
                    ["cmd"] = tool.FullCommand,
                    ["ok"] = false,
                    ["error"] = ex.Message
                });
                allOk = false;
                failedStep ??= stepId;
                if (stopOnError) break;
            }
        }

        var payload = new JsonObject
        {
            ["ok"] = allOk,
            ["completed"] = completed,
            ["total"] = stepsArray.Count,
            ["failedStep"] = failedStep,
            ["results"] = results
        };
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
            && tokens[startIdx].Property is "ok" or "error"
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
