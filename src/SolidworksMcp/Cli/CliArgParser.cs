using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SolidworksMcp.Cli;

internal sealed class CliArgumentException(string message, string? hint = null) : Exception(message)
{
    public string? Hint { get; } = hint;
}

internal sealed record ParsedInvocation(JsonObject Args, bool Pretty);

internal static class CliArgParser
{
    static readonly ConcurrentDictionary<ToolDescriptor, Dictionary<string, ParamDescriptor>> ParamLookupCache = new();
    static readonly ConcurrentDictionary<ToolDescriptor, Dictionary<string, ParamDescriptor>> ParamByNameCache = new();

    public static ParsedInvocation ParseForTool(ToolDescriptor tool, string[] tokens)
    {
        var paramLookup = BuildParamLookup(tool);
        var merged = new JsonObject();
        bool pretty = false;

        string? jsonInline = null;
        string? jsonFile = null;
        bool readStdin = false;

        var cliOverrides = new List<(ParamDescriptor Param, string RawFlag, string? RawValue, bool ExplicitBoolFalse)>();

        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token is "--pretty")
            {
                pretty = true;
                continue;
            }
            if (token is "--stdin")
            {
                readStdin = true;
                continue;
            }
            if (token is "--json")
            {
                if (i + 1 >= tokens.Length) throw new CliArgumentException("缺少 --json 参数值。", $"示例: sw {tool.FullCommand} --json '{{\"...\"}}'");
                jsonInline = tokens[++i];
                continue;
            }
            if (token.StartsWith("--json=", StringComparison.Ordinal))
            {
                jsonInline = token["--json=".Length..];
                continue;
            }
            if (token is "--json-file")
            {
                if (i + 1 >= tokens.Length) throw new CliArgumentException("缺少 --json-file 文件路径。");
                jsonFile = tokens[++i];
                continue;
            }
            if (token.StartsWith("--json-file=", StringComparison.Ordinal))
            {
                jsonFile = token["--json-file=".Length..];
                continue;
            }

            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                throw new CliArgumentException($"无法识别的位置参数 \"{token}\"；请使用 --flag 传参或 --json。", $"运行 sw {tool.FullCommand} --help 查看参数说明。");
            }

            string rawFlag = token[2..];
            string? inlineVal = null;
            int eqIdx = rawFlag.IndexOf('=');
            if (eqIdx >= 0)
            {
                inlineVal = rawFlag[(eqIdx + 1)..];
                rawFlag = rawFlag[..eqIdx];
            }

            bool explicitNoBool = false;
            ParamDescriptor? param = ResolveParam(paramLookup, rawFlag);
            if (param == null && rawFlag.StartsWith("no-", StringComparison.OrdinalIgnoreCase))
            {
                var positive = ResolveParam(paramLookup, rawFlag[3..]);
                if (positive is { IsBool: true })
                {
                    param = positive;
                    explicitNoBool = true;
                }
            }

            if (param == null)
            {
                throw new CliArgumentException($"未知参数 \"--{rawFlag}\"。", $"运行 sw {tool.FullCommand} --help 查看可用参数。");
            }

            if (explicitNoBool)
            {
                if (inlineVal != null) throw new CliArgumentException($"否定布尔开关 \"--{rawFlag}\" 不接受赋值。");
                cliOverrides.Add((param, rawFlag, "false", true));
                continue;
            }

            if (param.IsBool)
            {
                if (inlineVal != null)
                {
                    cliOverrides.Add((param, rawFlag, inlineVal, false));
                }
                else if (i + 1 < tokens.Length && IsBoolLiteral(tokens[i + 1]))
                {
                    cliOverrides.Add((param, rawFlag, tokens[++i], false));
                }
                else
                {
                    cliOverrides.Add((param, rawFlag, "true", false));
                }
            }
            else
            {
                string val;
                if (inlineVal != null)
                {
                    val = inlineVal;
                }
                else
                {
                    if (i + 1 >= tokens.Length)
                        throw new CliArgumentException($"参数 \"{param.Flag}\" 缺少值。", $"类型: {param.TypeDisplay}");
                    val = tokens[++i];
                }
                cliOverrides.Add((param, rawFlag, val, false));
            }
        }

        // Base payloads: stdin -> json-file -> json inline -> CLI flags
        if (readStdin)
        {
            var stdinText = Console.In.ReadToEnd();
            MergeJsonObject(merged, ParseJsonObject(stdinText, "--stdin"), tool, paramLookup);
        }
        if (jsonFile != null)
        {
            var fullPath = Path.GetFullPath(jsonFile);
            if (!File.Exists(fullPath))
                throw new CliArgumentException($"找不到 JSON 参数文件: {fullPath}");
            var text = File.ReadAllText(fullPath);
            MergeJsonObject(merged, ParseJsonObject(text, $"--json-file {jsonFile}"), tool, paramLookup);
        }
        if (jsonInline != null)
        {
            MergeJsonObject(merged, ParseJsonObject(jsonInline, "--json"), tool, paramLookup);
        }

        // Group repeated CLI array flags, or set scalar flags
        var groupedOverrides = cliOverrides.GroupBy(x => x.Param.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groupedOverrides)
        {
            var param = group.First().Param;
            var underlying = Nullable.GetUnderlyingType(param.ClrType) ?? param.ClrType;
            bool isRepeatableArray = underlying == typeof(string[]) || underlying == typeof(double[]) || underlying == typeof(int[]);
            if (!isRepeatableArray && group.Count() > 1)
            {
                var usedFlags = group.Select(x => "--" + x.RawFlag).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (usedFlags.Length > 1)
                    throw new CliArgumentException($"参数 {param.Flag} 通过不同别名重复指定（{string.Join(", ", usedFlags)}）。");
            }
            var rawValues = group.Select(x => x.RawValue!).ToArray();
            merged[param.Name] = ParseCliValueToJsonNode(param, rawValues);
        }

        // Validate locally before touching daemon
        ValidateArgsObject(tool, merged);

        return new ParsedInvocation(merged, pretty);
    }

    public static void ValidateArgsObject(ToolDescriptor tool, JsonObject argsObj,
        Func<ParamDescriptor, JsonNode, bool>? deferred = null)
    {
        var paramLookup = BuildParamLookup(tool);
        var canonical = new JsonObject();

        foreach (var kv in argsObj)
        {
            var param = ResolveParam(paramLookup, kv.Key);
            if (param == null)
                throw new CliArgumentException($"未知参数 \"{kv.Key}\"。", $"运行 sw {tool.FullCommand} --help 查看可用参数。");
            if (canonical.ContainsKey(param.Name))
                throw new CliArgumentException($"参数 {param.Flag} 重复。");
            canonical[param.Name] = kv.Value?.DeepClone();
        }

        // Replace keys with canonical parameter names in-place
        argsObj.Clear();
        foreach (var kv in canonical)
            argsObj[kv.Key] = kv.Value?.DeepClone();

        var missing = new List<string>();
        foreach (var p in tool.Parameters)
        {
            bool present = argsObj.TryGetPropertyValue(p.Name, out var node);
            if (p.Required && (!present || node == null))
            {
                missing.Add($"{p.Flag} ({p.Name}: {p.TypeDisplay})");
                continue;
            }
            if (present && (node == null || deferred?.Invoke(p, node) != true))
                ConvertJsonNodeToClr(p, node);
        }

        if (missing.Count > 0)
        {
            throw new CliArgumentException(
                $"缺少必填参数: {string.Join(", ", missing)}",
                $"运行 sw {tool.FullCommand} --help 查看示例。");
        }
    }

    public static object?[] BindToMethodArguments(ToolDescriptor tool, JsonObject argsObj, CancellationToken ct)
    {
        ValidateArgsObject(tool, argsObj);
        var methodParams = tool.Method.GetParameters();
        var bound = new object?[methodParams.Length];
        var descByName = GetParamByNameLookup(tool);

        for (int i = 0; i < methodParams.Length; i++)
        {
            var mp = methodParams[i];
            if (mp.ParameterType == typeof(CancellationToken))
            {
                bound[i] = ct;
                continue;
            }

            var pd = descByName[mp.Name!];
            if (argsObj.TryGetPropertyValue(pd.Name, out var node))
            {
                bound[i] = ConvertJsonNodeToClr(pd, node);
            }
            else if (pd.HasDefault)
            {
                if (mp.ParameterType == typeof(JsonElement) && pd.DefaultValue is JsonObject defObj)
                {
                    using var doc = JsonDocument.Parse(defObj.ToJsonString(CliJson.Compact));
                    bound[i] = doc.RootElement.Clone();
                }
                else
                    bound[i] = mp.HasDefaultValue ? mp.DefaultValue : pd.DefaultValue;
            }
            else
            {
                throw new CliArgumentException($"缺少必填参数: {pd.Flag} ({pd.Name})");
            }
        }
        return bound;
    }

    static Dictionary<string, ParamDescriptor> GetParamByNameLookup(ToolDescriptor tool) =>
        ParamByNameCache.GetOrAdd(tool, static t =>
        {
            var map = new Dictionary<string, ParamDescriptor>(t.Parameters.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var p in t.Parameters)
                map[p.Name] = p;
            return map;
        });

    public static Dictionary<string, ParamDescriptor> BuildParamLookup(ToolDescriptor tool) =>
        ParamLookupCache.GetOrAdd(tool, static t =>
        {
            var map = new Dictionary<string, ParamDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in t.Parameters)
            {
                map[p.Name] = p;
                map[p.NormalizedKey] = p;
                foreach (var alias in p.Aliases)
                {
                    var trimmed = alias.TrimStart('-');
                    map[trimmed] = p;
                    map[ToolRegistry.NormalizeKey(trimmed)] = p;
                }
            }
            return map;
        });

    static ParamDescriptor? ResolveParam(Dictionary<string, ParamDescriptor> lookup, string rawKey)
    {
        if (lookup.TryGetValue(rawKey, out var exact)) return exact;
        var norm = ToolRegistry.NormalizeKey(rawKey);
        return lookup.TryGetValue(norm, out var found) ? found : null;
    }

    public static bool HasHelpFlag(ToolDescriptor tool, string[] tokens)
    {
        var paramLookup = BuildParamLookup(tool);
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (tok is "--help" or "-h")
                return true;
            if (tok is "--json" or "--json-file")
            {
                i++; // skip value
                continue;
            }
            if (tok is "--pretty" or "--stdin"
                || tok.StartsWith("--json=", StringComparison.Ordinal)
                || tok.StartsWith("--json-file=", StringComparison.Ordinal))
            {
                continue;
            }
            if (!tok.StartsWith("--", StringComparison.Ordinal))
                continue;

            string rawFlag = tok[2..];
            if (rawFlag.Contains('='))
                continue; // inline value

            var param = ResolveParam(paramLookup, rawFlag);
            if (param == null && rawFlag.StartsWith("no-", StringComparison.OrdinalIgnoreCase))
            {
                var positive = ResolveParam(paramLookup, rawFlag[3..]);
                if (positive is { IsBool: true })
                    continue; // negative bool flag takes no value
            }
            if (param == null)
                continue;

            if (param.IsBool)
            {
                if (i + 1 < tokens.Length && IsBoolLiteral(tokens[i + 1]))
                    i++;
            }
            else
            {
                i++; // skip value token even if it looks like "-h" or "--help"
            }
        }
        return false;
    }

    static JsonObject ParseJsonObject(string raw, string source)
    {
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is not JsonObject obj)
                throw new CliArgumentException($"{source} 必须是 JSON 对象（{{...}}）。");
            // Force lazy OrderedDictionary materialization here so duplicate keys raise CliArgumentException.
            _ = obj.Count;
            return obj;
        }
        catch (JsonException ex)
        {
            throw new CliArgumentException($"{source} JSON 解析失败: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            throw new CliArgumentException($"{source} JSON 存在重复键或格式无效: {ex.Message}");
        }
    }

    static void MergeJsonObject(JsonObject target, JsonObject source, ToolDescriptor tool, Dictionary<string, ParamDescriptor> lookup)
    {
        var seenInSource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in source)
        {
            var param = ResolveParam(lookup, kv.Key);
            if (param == null)
                throw new CliArgumentException($"JSON 中存在未知参数 \"{kv.Key}\"。", $"运行 sw {tool.FullCommand} --help 查看可用参数。");
            if (seenInSource.TryGetValue(param.Name, out var firstKey))
                throw new CliArgumentException($"JSON 中参数 {param.Flag} 存在别名冲突（\"{firstKey}\" 与 \"{kv.Key}\" 不能同时指定）。");
            seenInSource[param.Name] = kv.Key;
            target[param.Name] = kv.Value?.DeepClone();
        }
    }

    static bool IsBoolLiteral(string s) =>
        s.Equals("true", StringComparison.OrdinalIgnoreCase)
        || s.Equals("false", StringComparison.OrdinalIgnoreCase)
        || s is "1" or "0"
        || s.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || s.Equals("no", StringComparison.OrdinalIgnoreCase);

    static bool ParseBool(string s, string flag) => s.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "yes" => true,
        "false" or "0" or "no" => false,
        _ => throw new CliArgumentException($"参数 {flag} 需要布尔值 (true/false)，收到 \"{s}\"。")
    };

    static JsonNode? ParseCliValueToJsonNode(ParamDescriptor p, string[] rawValues)
    {
        var t = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;

        if (rawValues.Length == 1 && rawValues[0].Equals("null", StringComparison.OrdinalIgnoreCase) && !p.Required && (Nullable.GetUnderlyingType(p.ClrType) != null || !p.ClrType.IsValueType))
            return null;

        if (t == typeof(bool))
            return JsonValue.Create(ParseBool(rawValues[^1], p.Flag));

        if (t == typeof(int))
        {
            if (!int.TryParse(rawValues[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                throw new CliArgumentException($"参数 {p.Flag} 需要整数，收到 \"{rawValues[^1]}\"。");
            return JsonValue.Create(n);
        }

        if (t == typeof(long))
        {
            if (!long.TryParse(rawValues[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                throw new CliArgumentException($"参数 {p.Flag} 需要长整数，收到 \"{rawValues[^1]}\"。");
            return JsonValue.Create(l);
        }

        if (t == typeof(double))
        {
            if (!double.TryParse(rawValues[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d))
                throw new CliArgumentException($"参数 {p.Flag} 需要有限数值，收到 \"{rawValues[^1]}\"。");
            return JsonValue.Create(d);
        }

        if (t == typeof(string))
            return JsonValue.Create(rawValues[^1]);

        if (t == typeof(JsonElement))
        {
            var raw = rawValues[^1];
            try
            {
                return JsonNode.Parse(raw);
            }
            catch (JsonException ex)
            {
                throw new CliArgumentException($"参数 {p.Flag} 需要合法 JSON，解析失败: {ex.Message}");
            }
        }

        if (t == typeof(double[][]))
        {
            var raw = rawValues[^1];
            try
            {
                var node = JsonNode.Parse(raw);
                if (node is not JsonArray) throw new CliArgumentException($"参数 {p.Flag} 需要二维数值数组 JSON，例如 \"[[0,0],[10,5]]\"。");
                return node;
            }
            catch (JsonException ex)
            {
                throw new CliArgumentException($"参数 {p.Flag} 需要二维数值数组 JSON: {ex.Message}");
            }
        }

        if (t == typeof(string[][]))
        {
            var raw = rawValues[^1];
            try
            {
                var node = JsonNode.Parse(raw);
                if (node is not JsonArray) throw new CliArgumentException($"参数 {p.Flag} 需要二维字符串数组 JSON，例如 \"[[\\\"A\\\",\\\"B\\\"]]\"。");
                return node;
            }
            catch (JsonException ex)
            {
                throw new CliArgumentException($"参数 {p.Flag} 需要二维字符串数组 JSON: {ex.Message}");
            }
        }

        if (t == typeof(string[]))
        {
            if (rawValues.Length == 1 && rawValues[0].TrimStart().StartsWith('['))
            {
                try
                {
                    var node = JsonNode.Parse(rawValues[0]);
                    if (node is JsonArray arr) return arr;
                }
                catch (JsonException ex)
                {
                    throw new CliArgumentException($"参数 {p.Flag} JSON 数组解析失败: {ex.Message}");
                }
            }
            var items = new JsonArray();
            foreach (var rv in rawValues)
            {
                items.Add(JsonValue.Create(rv));
            }
            return items;
        }

        if (t == typeof(double[]))
        {
            if (rawValues.Length == 1 && rawValues[0].TrimStart().StartsWith('['))
            {
                try
                {
                    var node = JsonNode.Parse(rawValues[0]);
                    if (node is JsonArray arr) return arr;
                }
                catch (JsonException ex)
                {
                    throw new CliArgumentException($"参数 {p.Flag} JSON 数值数组解析失败: {ex.Message}");
                }
            }
            var items = new JsonArray();
            foreach (var rv in rawValues)
            {
                foreach (var part in rv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d))
                        throw new CliArgumentException($"参数 {p.Flag} 包含非法数值 \"{part}\"。");
                    items.Add(JsonValue.Create(d));
                }
            }
            return items;
        }

        if (t == typeof(int[]))
        {
            if (rawValues.Length == 1 && rawValues[0].TrimStart().StartsWith('['))
            {
                try
                {
                    var node = JsonNode.Parse(rawValues[0]);
                    if (node is JsonArray arr) return arr;
                }
                catch (JsonException ex)
                {
                    throw new CliArgumentException($"参数 {p.Flag} JSON 整数数组解析失败: {ex.Message}");
                }
            }
            var items = new JsonArray();
            foreach (var rv in rawValues)
            {
                foreach (var part in rv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                        throw new CliArgumentException($"参数 {p.Flag} 包含非法整数 \"{part}\"。");
                    items.Add(JsonValue.Create(n));
                }
            }
            return items;
        }

        return JsonValue.Create(rawValues[^1]);
    }

    public static object? ConvertJsonNodeToClr(ParamDescriptor p, JsonNode? node)
    {
        if (node == null)
        {
            if (p.ClrType.IsValueType && Nullable.GetUnderlyingType(p.ClrType) == null)
                throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 不能为 null。");
            return null;
        }

        var t = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;

        if (t == typeof(JsonElement))
        {
            using var doc = JsonDocument.Parse(node.ToJsonString(CliJson.Compact));
            return doc.RootElement.Clone();
        }

        if (t == typeof(string))
        {
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out var s)) return s;
                return jv.ToJsonString(CliJson.Compact);
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要字符串。");
        }

        if (t == typeof(bool))
        {
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<bool>(out var b)) return b;
                if (jv.TryGetValue<string>(out var s)) return ParseBool(s, p.Flag);
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要布尔值 (true/false)。");
        }

        if (t == typeof(int))
        {
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<int>(out var n)) return n;
                if (jv.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
                if (jv.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ps)) return ps;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要整数。");
        }

        if (t == typeof(long))
        {
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<long>(out var l)) return l;
                if (jv.TryGetValue<int>(out var n)) return (long)n;
                if (jv.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pl)) return pl;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要长整数。");
        }

        if (t == typeof(double))
        {
            if (node is JsonValue jv)
            {
                if (jv.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
                if (jv.TryGetValue<int>(out var n)) return (double)n;
                if (jv.TryGetValue<long>(out var l)) return (double)l;
                if (jv.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var pd) && double.IsFinite(pd)) return pd;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要有限数值。");
        }

        if (t == typeof(string[]))
        {
            if (node is JsonArray arr)
            {
                var list = new string[arr.Count];
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue iv && iv.TryGetValue<string>(out var s)) list[i] = s;
                    else if (arr[i] != null) list[i] = arr[i]!.ToString();
                    else throw new CliArgumentException($"参数 {p.Flag} 数组第 {i} 项不能为 null。");
                }
                return list;
            }
            if (node is JsonValue sv && sv.TryGetValue<string>(out var single))
                return new[] { single };
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要字符串数组。");
        }

        if (t == typeof(double[]))
        {
            if (node is JsonArray arr)
            {
                var list = new double[arr.Count];
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue iv && iv.TryGetValue<double>(out var d) && double.IsFinite(d)) list[i] = d;
                    else if (arr[i] is JsonValue iv2 && iv2.TryGetValue<int>(out var n)) list[i] = n;
                    else throw new CliArgumentException($"参数 {p.Flag} 数组第 {i} 项必须是有限数值。");
                }
                return list;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要数值数组。");
        }

        if (t == typeof(int[]))
        {
            if (node is JsonArray arr)
            {
                var list = new int[arr.Count];
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonValue iv && iv.TryGetValue<int>(out var n)) list[i] = n;
                    else throw new CliArgumentException($"参数 {p.Flag} 数组第 {i} 项必须是整数。");
                }
                return list;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要整数数组。");
        }

        if (t == typeof(double[][]))
        {
            if (node is JsonArray outer)
            {
                var result = new double[outer.Count][];
                for (int i = 0; i < outer.Count; i++)
                {
                    if (outer[i] is not JsonArray inner)
                        throw new CliArgumentException($"参数 {p.Flag} 需要二维数值数组（第 {i} 项不是数组）。");
                    var row = new double[inner.Count];
                    for (int j = 0; j < inner.Count; j++)
                    {
                        if (inner[j] is JsonValue iv && iv.TryGetValue<double>(out var d) && double.IsFinite(d)) row[j] = d;
                        else if (inner[j] is JsonValue iv2 && iv2.TryGetValue<int>(out var n)) row[j] = n;
                        else throw new CliArgumentException($"参数 {p.Flag}[{i}][{j}] 必须是有限数值。");
                    }
                    result[i] = row;
                }
                return result;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要二维数值数组。");
        }

        if (t == typeof(string[][]))
        {
            if (node is JsonArray outer)
            {
                var result = new string[outer.Count][];
                for (int i = 0; i < outer.Count; i++)
                {
                    if (outer[i] is not JsonArray inner)
                        throw new CliArgumentException($"参数 {p.Flag} 需要二维字符串数组（第 {i} 项不是数组）。");
                    var row = new string[inner.Count];
                    for (int j = 0; j < inner.Count; j++)
                    {
                        if (inner[j] is JsonValue iv && iv.TryGetValue<string>(out var s)) row[j] = s;
                        else if (inner[j] != null) row[j] = inner[j]!.ToString();
                        else throw new CliArgumentException($"参数 {p.Flag}[{i}][{j}] 不能为 null。");
                    }
                    result[i] = row;
                }
                return result;
            }
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 需要二维字符串数组。");
        }

        try
        {
            return node.Deserialize(p.ClrType, CliJson.Compact);
        }
        catch (Exception ex)
        {
            throw new CliArgumentException($"参数 {p.Flag} ({p.Name}) 类型转换失败: {ex.Message}");
        }
    }
}
