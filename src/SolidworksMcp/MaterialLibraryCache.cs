using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;

namespace SolidworksMcp;

internal sealed record SldmatMaterialEntry(
    string ClassName,
    string Name,
    string? MatId,
    bool HasEnvData,
    bool HasPhysicalProperties,
    double? DensityKgM3,
    double? FinancialImpactUsdPerKg,
    IReadOnlyDictionary<string, double> PhysicalProperties);

internal sealed class SldmatFileIndex
{
    public IReadOnlyList<SldmatMaterialEntry> Entries { get; }
    public IReadOnlyDictionary<string, SldmatMaterialEntry> ExactByName { get; }
    public IReadOnlyDictionary<string, SldmatMaterialEntry> IgnoreCaseByName { get; }
    public IReadOnlyDictionary<string, SldmatMaterialEntry> ByMatId { get; }

    public SldmatFileIndex(
        IReadOnlyList<SldmatMaterialEntry> entries,
        IReadOnlyDictionary<string, SldmatMaterialEntry> exactByName,
        IReadOnlyDictionary<string, SldmatMaterialEntry> ignoreCaseByName,
        IReadOnlyDictionary<string, SldmatMaterialEntry> byMatId)
    {
        Entries = entries;
        ExactByName = exactByName;
        IgnoreCaseByName = ignoreCaseByName;
        ByMatId = byMatId;
    }

    public SldmatMaterialEntry? FindByName(string requestedName, string? requestedClass = null)
    {
        if (string.IsNullOrWhiteSpace(requestedName)) return null;
        if (string.IsNullOrWhiteSpace(requestedClass))
        {
            if (ExactByName.TryGetValue(requestedName, out var exact)) return exact;
            if (IgnoreCaseByName.TryGetValue(requestedName, out var ic)) return ic;
            return null;
        }

        SldmatMaterialEntry? ignoreCaseHit = null;
        foreach (var entry in Entries)
        {
            if (!string.Equals(entry.ClassName, requestedClass, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(entry.Name, requestedName, StringComparison.Ordinal))
                return entry;
            if (ignoreCaseHit == null && string.Equals(entry.Name, requestedName, StringComparison.OrdinalIgnoreCase))
                ignoreCaseHit = entry;
        }
        return ignoreCaseHit;
    }

    public SldmatMaterialEntry? FindByMatId(string matId) =>
        !string.IsNullOrWhiteSpace(matId) && ByMatId.TryGetValue(matId, out var entry) ? entry : null;
}

/// <summary>
/// Thread-safe, mtime+size keyed bounded cache for parsed SOLIDWORKS .sldmat XML libraries
/// and Plastics File.MAL databases. Shared across Simulation, Sustainability, Plastics, and Costing.
/// </summary>
internal static class MaterialLibraryCache
{
    const int DefaultMaxEntries = 64;

    readonly record struct CacheKey(string Category, string NormalizedPath, long LastWriteUtcTicks, long FileLength);

    sealed class CacheEntry
    {
        public object Value { get; }
        long lastAccessTick;
        public long LastAccessTick => Volatile.Read(ref lastAccessTick);

        public CacheEntry(object value)
        {
            Value = value;
            lastAccessTick = Environment.TickCount64;
        }

        public void Touch() => Volatile.Write(ref lastAccessTick, Environment.TickCount64);
    }

    static readonly ConcurrentDictionary<CacheKey, CacheEntry> Cache = new();
    static readonly object EvictLock = new();
    static int maxEntries = DefaultMaxEntries;

    internal static int Count => Cache.Count;

    internal static void ClearForTests(int? maxEntriesOverride = null)
    {
        lock (EvictLock)
        {
            Cache.Clear();
            maxEntries = maxEntriesOverride is > 0 ? maxEntriesOverride.Value : DefaultMaxEntries;
        }
    }

    static CacheKey BuildKey(string category, string path)
    {
        string normalized = Path.GetFullPath(path);
        var info = new FileInfo(normalized);
        if (!info.Exists)
            throw new FileNotFoundException($"材料库文件不存在：{normalized}", normalized);
        return new CacheKey(category, normalized.ToUpperInvariant(), info.LastWriteTimeUtc.Ticks, info.Length);
    }

    internal static SldmatFileIndex GetSldmat(string path) =>
        GetOrParse("sldmat", path, ParseSldmatFile);

    internal static SldmatFileIndex? TryGetSldmat(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try { return GetSldmat(path); }
        catch { return null; }
    }

    internal static T GetOrParse<T>(string category, string path, Func<string, T> parser) where T : class
    {
        var key = BuildKey(category, path);
        if (Cache.TryGetValue(key, out var existing) && existing.Value is T typed)
        {
            existing.Touch();
            return typed;
        }

        string fullPath = Path.GetFullPath(path);
        var parsed = parser(fullPath);
        var newEntry = new CacheEntry(parsed);

        if (Cache.TryAdd(key, newEntry))
        {
            PruneStaleAndExcess(key);
            return parsed;
        }

        if (Cache.TryGetValue(key, out var raced) && raced.Value is T racedTyped)
        {
            raced.Touch();
            return racedTyped;
        }

        return parsed;
    }

    static void PruneStaleAndExcess(CacheKey insertedKey)
    {
        // Remove older versions of the same (Category, NormalizedPath) immediately
        foreach (var existingKey in Cache.Keys)
        {
            if (existingKey.Category == insertedKey.Category
                && existingKey.NormalizedPath == insertedKey.NormalizedPath
                && existingKey != insertedKey)
            {
                Cache.TryRemove(existingKey, out _);
            }
        }

        int limit = Volatile.Read(ref maxEntries);
        if (Cache.Count <= limit) return;

        lock (EvictLock)
        {
            limit = Volatile.Read(ref maxEntries);
            if (Cache.Count <= limit) return;

            int toRemove = Cache.Count - limit;
            var victims = Cache
                .Where(kv => kv.Key != insertedKey)
                .OrderBy(kv => kv.Value.LastAccessTick)
                .Take(toRemove)
                .Select(kv => kv.Key)
                .ToArray();

            foreach (var victim in victims)
                Cache.TryRemove(victim, out _);
        }
    }

    static SldmatFileIndex ParseSldmatFile(string fullPath)
    {
        var xdoc = SafeXml.LoadFile(fullPath);
        var entries = new List<SldmatMaterialEntry>();
        var exactByName = new Dictionary<string, SldmatMaterialEntry>(StringComparer.Ordinal);
        var ignoreCaseByName = new Dictionary<string, SldmatMaterialEntry>(StringComparer.OrdinalIgnoreCase);
        var byMatId = new Dictionary<string, SldmatMaterialEntry>(StringComparer.Ordinal);

        // Preserve both classification-nested and any standalone material elements in document order.
        var visited = new HashSet<XElement>();

        void AddMaterial(string className, XElement matElem)
        {
            if (!visited.Add(matElem)) return;
            string matName = matElem.Attribute("name")?.Value ?? "";
            if (string.IsNullOrWhiteSpace(matName)) return;

            string? matId = matElem.Attribute("matid")?.Value;
            bool hasEnv = matElem.Attribute("envdata")?.Value == "1";

            var physProps = new Dictionary<string, double>(StringComparer.Ordinal);
            var phys = matElem.Element("physicalproperties");
            if (phys != null)
            {
                foreach (var propElem in phys.Elements())
                {
                    string? rawVal = propElem.Attribute("value")?.Value;
                    if (TryParseFiniteDouble(rawVal, out double val))
                        physProps.TryAdd(propElem.Name.LocalName, val);
                }
            }

            double? dens = physProps.TryGetValue("DENS", out double dVal) && dVal > 0 ? dVal : null;
            double? price = null;
            var custom = matElem.Element("custom");
            if (custom != null)
            {
                foreach (var prop in custom.Elements("prop"))
                {
                    if (string.Equals(prop.Attribute("name")?.Value, "Financial Impact", StringComparison.OrdinalIgnoreCase)
                        && TryParseFiniteDouble(prop.Attribute("value")?.Value, out double pVal))
                    {
                        price = pVal;
                    }
                }
            }

            var entry = new SldmatMaterialEntry(className, matName, matId, hasEnv, phys != null, dens, price, physProps);
            entries.Add(entry);
            exactByName.TryAdd(matName, entry);
            ignoreCaseByName.TryAdd(matName, entry);
            if (!string.IsNullOrWhiteSpace(matId))
                byMatId.TryAdd(matId, entry);
        }

        foreach (var cls in xdoc.Descendants("classification"))
        {
            string clsName = cls.Attribute("name")?.Value ?? "";
            foreach (var mat in cls.Elements("material"))
                AddMaterial(clsName, mat);
        }

        foreach (var mat in xdoc.Descendants("material"))
            AddMaterial("", mat);

        return new SldmatFileIndex(entries, exactByName, ignoreCaseByName, byMatId);
    }

    static bool TryParseFiniteDouble(string? raw, out double value)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }
}
