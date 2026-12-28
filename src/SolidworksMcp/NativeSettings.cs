using System.Text.Json;

namespace SolidworksMcp;

internal static class NativeSettings
{
    internal static Dictionary<string, JsonElement> Fields(JsonElement input, params string[] keys)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("需要非空参数对象。");
        foreach (var p in input.EnumerateObject())
            if (!values.TryAdd(p.Name, p.Value) || keys.Length > 0 && !keys.Contains(p.Name))
                throw new ArgumentException($"重复或未知的原生参数 {p.Name}。");
        if (values.Count == 0 || keys.Any(k => !values.ContainsKey(k)))
            throw new ArgumentException($"参数不能为空且必须包含 {string.Join(", ", keys)}。");
        return values;
    }

    internal sealed record Setting(Func<object> Read, Action<object> Write);

    // No setters until all preconditions match. Include a throwing setter in recovery:
    // a COM exception need not imply that the server left its state unchanged.
    internal static Dictionary<string, object> Apply(Dictionary<string, Setting> settings,
        JsonElement changes, Action checkTarget)
    {
        checkTarget();
        var before = settings.ToDictionary(k => k.Key, k => k.Value.Read());
        var desired = new Dictionary<string, object>(before);
        foreach (var (key, change) in Fields(changes))
        {
            if (!before.TryGetValue(key, out var old))
                throw new ArgumentException($"原生工程不提供可写字段 {key}。");
            var pair = Fields(change, "expected", "value");
            object Parse(JsonElement input)
            {
                if (old is bool) return input.GetBoolean();
                if (old is int)
                {
                    if (input.ValueKind != JsonValueKind.Number)
                        throw new ArgumentException($"{key} 需要整数值。");
                    double raw = input.GetDouble();
                    if (!double.IsFinite(raw) || raw != Math.Truncate(raw) || raw < int.MinValue || raw > int.MaxValue)
                        throw new ArgumentOutOfRangeException(key);
                    return (int)raw;
                }
                if (old is long)
                {
                    if (input.ValueKind != JsonValueKind.Number)
                        throw new ArgumentException($"{key} 需要长整数值。");
                    return input.GetInt64();
                }
                double value = input.GetDouble();
                if (!double.IsFinite(value) || ((key.EndsWith("Pa") || key.EndsWith("K")) && value <= 0))
                    throw new ArgumentOutOfRangeException(key);
                return value;
            }
            if (!Equals(old, Parse(pair["expected"])))
                throw new InvalidOperationException($"{key} 原值已变化，请重新读取。");
            desired[key] = Parse(pair["value"]);
        }
        var attempted = new Stack<string>();
        Dictionary<string, object> Verify(Dictionary<string, object> expected)
        {
            checkTarget();
            var result = settings.ToDictionary(k => k.Key, k => k.Value.Read());
            foreach (var (key, value) in result)
                if (!Equals(value, expected[key]))
                    throw new InvalidOperationException($"{key} 回读不一致，期望 {expected[key]}，实测 {value}。");
            checkTarget();
            return result;
        }
        try
        {
            foreach (var (key, value) in desired)
            {
                if (Equals(value, before[key])) continue;
                checkTarget();
                if (!Equals(settings[key].Read(), before[key]))
                    throw new InvalidOperationException($"{key} 在同步中发生变化。");
                attempted.Push(key);
                settings[key].Write(value);
            }
            return Verify(desired);
        }
        catch (Exception ex) when (attempted.Count > 0)
        {
            var failures = new List<string>();
            foreach (string key in attempted)
            {
                try
                {
                    checkTarget();
                    var actual = settings[key].Read();
                    if (!Equals(actual, before[key])) settings[key].Write(before[key]);
                }
                catch (Exception restore) { failures.Add($"{key} {restore.Message}"); }
            }
            try { Verify(before); }
            catch (Exception verify) { failures.Add(verify.Message); }
            string status = failures.Count == 0 ? "已核验所列字段恢复原值" : $"恢复未确认，请检查工程。{string.Join(", ", failures)}";
            throw new InvalidOperationException($"原生同步失败。{ex.Message} {status}", ex);
        }
    }
}
