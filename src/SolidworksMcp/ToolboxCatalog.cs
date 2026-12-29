using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Row = SolidworksMcp.ToolboxTables.Row;

namespace SolidworksMcp;

internal sealed class ToolboxCatalog : IDisposable
{
    internal sealed record Item(string Id, string Standard, string Category, string Title, string File,
        string Prefix, string Units, string Config, string Data);
    internal sealed record Dimension(string Name, double Value);
    internal sealed record Plan(Item Item, string Source, string Size, double? LengthMm, string Display,
        Dictionary<string,string> Selected, Dimension[] Dimensions, string[] Suppress, string[] Enable);

    readonly ToolboxTables database;
    readonly Dictionary<string,Row[]> tables = new(StringComparer.OrdinalIgnoreCase);
    readonly string browser;
    internal string Root { get; }

    internal ToolboxCatalog(string revision)
    {
        var year = 1992 + int.Parse(revision.Split('.')[0], CultureInfo.InvariantCulture);
        Root = ResolveToolboxRoot(year);
        browser = Path.Combine(Root, "browser");
        database = new(ToolboxRules.DatabasePath(Root));
    }

    static string ResolveToolboxRoot(int year)
    {
        var candidates = CollectRegistryToolboxCandidates(year);
        return ToolboxRules.SelectToolboxRoot(candidates, File.Exists);
    }

    static IEnumerable<string?> CollectRegistryToolboxCandidates(int year)
    {
        string suffix = $@"SolidWorks\SOLIDWORKS {year}";

        // 1. Default machine-wide installation path (HKLM)
        yield return ReadRegistryString(Registry.LocalMachine, $@"SOFTWARE\{suffix}\General", "Toolbox Data Location");

        // 2. Fallback to per-user SOLIDWORKS settings (HKCU) for custom Toolbox / Hole Wizard library paths
        yield return ReadRegistryString(Registry.CurrentUser, $@"Software\{suffix}\General", "Toolbox Data Location");

        foreach (var subKey in new[] { $@"Software\{suffix}\Toolbox", $@"Software\{suffix}\HoleWizard" })
        {
            foreach (var valueName in new[] { "Toolbox Data Location", "Data Location", "Database Path", "Folder" })
                yield return ReadRegistryString(Registry.CurrentUser, subKey, valueName);
        }

        string? favDb = ReadRegistryString(Registry.CurrentUser, $@"Software\{suffix}\ExtReferences", "Hole Wizard Favorites DB Path");
        if (!string.IsNullOrWhiteSpace(favDb))
        {
            yield return favDb;
            string? dir = Path.GetExtension(favDb).Length > 0 ? Path.GetDirectoryName(favDb) : favDb;
            for (int depth = 0; depth < 3 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                yield return dir;
                dir = Path.GetDirectoryName(dir);
            }
        }
    }

    static string? ReadRegistryString(RegistryKey hive, string subKeyPath, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(subKeyPath);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() => database.Dispose();

    Row[] Table(string name)
    {
        if (!tables.TryGetValue(name, out var rows))
        {
            // Four ISO HCSF entries in the supplied SW 2026 database spell CFG as CGF.
            try { rows = database.Read(name); }
            catch (InvalidOperationException) when (name.StartsWith("ISO_CGF_BS_HCSF", StringComparison.OrdinalIgnoreCase))
            {
                rows = database.Read("ISO_CFG_" + name[8..]);
            }
            tables.Add(name,rows);
        }
        return rows;
    }

    Row[] Rules(Item item)
    {
        // Disabled rows have negative grid IDs. Some duplicate an enabled dimension
        // with an obsolete value and some still refer to tables that no longer exist.
        var data = Table(item.Config).Where(r => int.TryParse(r.Field("Grid_Item_Number"),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0).ToArray();
        if (!item.Config.StartsWith("ISO_CGF_BS_HCSF", StringComparison.OrdinalIgnoreCase)) return data;
        foreach (var row in data)
            foreach (var key in new[] { "Controller", "NoUnitConversion" })
                if (bool.TryParse(row.Field(key), out bool enabled)) row[key] = enabled ? "1" : "0";
        // Some releases repeat the same numeric grid, separated by a blank export row.
        var groups = data.Where(r => r.Field("Grid_Item_Number") != "").GroupBy(r => r.Field("Grid_Item_Number"));
        return groups.Select(g =>
        {
            var first = g.First();
            var keys = new[] { "Grid_Item_Name", "Grid_Item_Type", "Controller", "Dimension", "NoUnitConversion",
                "AltDataSource", "ValueList", "RelationField", "OnFeatures", "OffFeatures" };
            if (g.Any(row => keys.Any(k => !Equal(row.Field(k),first.Field(k)))))
                throw new NotSupportedException("标准件存在冲突的配置规则 " + g.Key);
            return first;
        }).ToArray();
    }

    static string Source(Row field) => Equal(field.Field("AltDataSource"), "MainData") ? "" : field.Field("AltDataSource");
    static bool Equal(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static string Expand(string name, string prefix) => name.StartsWith('+') ? prefix + name[1..] : name;
    static bool Number(string value, out double d) => ToolboxRules.Number(value, out d);

    IEnumerable<Item> Items(string? standard, string? id)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in Table("Standards").Where(r => r.Field("IsToolbox") == "1"))
        {
            string name = family.Field("Name"), prefix = family.Field("TableNamePrefix");
            if (!string.IsNullOrEmpty(standard) && !Equal(standard, name)) continue;
            if (id != null && !id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var category in Table(family.Field("CategoryID")))
            {
                var type = category.Field("TypeID");
                if (string.IsNullOrEmpty(type) || category.Field("IsToolbox") == "0" || !seen.Add(type)) continue;
                if (id != null && !id.StartsWith(type + ":", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var part in Table(type))
                {
                    string file = part.Field("Filename"), item = $"{type}:{part.Field("key")}";
                    if (!file.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) || (id != null && !Equal(item, id))) continue;
                    var units = part.Field("DataTableUnits");
                    if (units == "") units = family.Field("DefaultUnits");
                    yield return new(item, name, category.Field("Name"), part.Field("Title"), file, prefix, units,
                        Expand(part.Field("ConfigurationTable"), prefix), Expand(part.Field("DataTable"), prefix));
                }
            }
        }
    }

    static string TextKey(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    internal object Search(string? standard, string? query, int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 250) throw new ArgumentException("需要 offset>=0，limit=1..250。");
        var tokens = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(TextKey).ToArray();
        var all = Items(standard, null).Where(p =>
        {
            var key = TextKey($"{p.Title} {p.Category} {p.File} {p.Id}");
            return tokens.All(t => key.Contains(t, StringComparison.Ordinal));
        }).ToArray();
        return new { root = Root, total = all.Length, standards = all.GroupBy(p => p.Standard)
                .Select(g => new { name = g.Key, count = g.Count() }).ToArray(),
            items = all.Skip(offset).Take(limit).ToArray() };
    }

    internal Item Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) throw new ArgumentException("请提供 search 返回的 item ID。");
        return Items(null, id).SingleOrDefault() ?? throw new ArgumentException("未找到此 Toolbox 项，请重新搜索。");
    }

    // These corrections are narrow on purpose. Some stock 2026 GB entries use
    // the filename of a *different standard* in another directory. Never take
    // the first hit across GB. Require the same local family and directory.
    static string? AlternateFile(Item item) => item.Config.ToUpperInvariant() switch
    {
        "GB_CFG_SD_TAPPING_SCREWS_TYPE138" when Equal(Path.GetFileName(item.File),
            "Cross recessed pan head tapping screws GB.SLDPRT") => "cross recessed pan head self-drilling gb.sldprt",
        "GB_CFG_FASTENER_SCREWS_NCOB" when Equal(Path.GetFileName(item.File),
            "Slotted set screws with cone point GB.SLDPRT") => "slotted set screws with frustum point gb.sldprt",
        "GB_CFG_CROSS_SCREWS_TYPE140" when Equal(Path.GetFileName(item.File),
            "Cross recessed raised CTSK screws GB.SLDPRT") => "cross recessed raised ctsk thrd-forming gb.sldprt",
        _ => null
    };

    string Locate(Item item)
    {
        string candidate = Path.GetFullPath(Path.Combine(browser, item.File));
        if (!candidate.StartsWith(browser + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模板超出 Toolbox 目录。");
        if (File.Exists(candidate)) return candidate;
        // Older entries record the category, omitting the nested family directory.
        var directory = Path.GetDirectoryName(candidate)!;
        if (AlternateFile(item) is string alternate && File.Exists(Path.Combine(directory,alternate)))
            return Path.Combine(directory,alternate);
        while (!Directory.Exists(directory) && directory.Length > browser.Length) directory = Path.GetDirectoryName(directory)!;
        var hits = Directory.GetFiles(directory, Path.GetFileName(item.File),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint });
        return hits.Length == 1 ? hits[0] : throw new InvalidOperationException("无法定位唯一的标准件模板。");
    }

    static string? ValueField(string token)
    {
        var match = Regex.Match(token, @"^\{?\[([^\[\]]+)\]\}?$");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    sealed record SizeRow(string Label, Row Main, Row? Detail);
    sealed record Sizes(Row Control, Row? Secondary, string Key, SizeRow[] Items)
    {
        public SizeRow[] Filter(string? size)
        {
            if (string.IsNullOrWhiteSpace(size)) return [];
            var exact = Items.Where(x => Equal(x.Label, size)).ToArray();
            // Retain simple unqualified aliases only for an unambiguous primary row.
            if (exact.Length == 0 && Secondary == null)
                exact = Items.Where(x => Equal(x.Main.Field("Size"), size)).ToArray();
            return exact;
        }
    }

    Sizes ReadSizes(Item item, Row[] rules)
    {
        var values = Table(item.Data);
        var control = rules.FirstOrDefault(r => r.Field("Controller") == "1")
            ?? rules.FirstOrDefault(r => Equal(r.Field("Grid_Item_Name"), "Size"))
            ?? throw new NotSupportedException("未找到尺寸选型规则。");
        // Bearing families can store train/series in the controller and size in a second table.
        var variant = rules.FirstOrDefault(r => Equal(r.Field("Grid_Item_Name"), "Size") &&
            Source(r) != "" && !r.Field("RelationField").Contains('<'));
        string expr = (variant ?? control).Field("ValueList");
        string key = ValueField(expr) ?? expr.Trim('{','}');
        var result = new List<SizeRow>();
        void Add(Row parent, Row? detail)
        {
            string label = ToolboxRules.Evaluate(expr, (detail ?? parent).Field,
                _ => throw new NotSupportedException("尺寸依赖额外选项。")).Trim();
            if (label.Length > 0) result.Add(new(label, parent, detail));
        }
        if (variant == null)
        {
            foreach (var row in values) Add(row, null);
        }
        else
        {
            var options = Table(Expand(variant.Field("AltDataSource"), item.Prefix));
            foreach (var row in values)
                foreach (var option in options.Where(o => Matches(variant, o, row, _ => null, false)))
                    Add(row, option);
        }
        if (result.Count == 0) throw new NotSupportedException("此系列没有可识别的尺寸选型表。");
        return new(control, variant, key, result.ToArray());
    }

    static bool Combo(Row r) => r.Field("Grid_Item_Type").Contains("COMBO", StringComparison.OrdinalIgnoreCase);
    // Certain DIN/JIS tables hide the selector but contain more than one thread length
    // for the same size AND overall length. Require an explicit catalog value when ambiguous.
    static string ControlName(Row r) => r.Field("Grid_Item_Name").TrimStart('*');
    static bool ThreadLengths(Row r) => Equal(ControlName(r),"Thread Length") &&
        r.Field("AltDataSource") != "" && r.Field("Dimension").Contains('@') &&
        Regex.IsMatch(r.Field("RelationField"), @"\[length\s*=\s*<grid\d+>\]", RegexOptions.IgnoreCase);
    static string? RangeColumn(string token)
    {
        var match = Regex.Match(token, @"^\{\[([^\[\]]+)\]\[~[^\[\]]+\]\}$");
        return match.Success ? match.Groups[1].Value : null;
    }

    static double ScaleToMillimetres(Item item) => item.Units.ToUpperInvariant() switch
    {
        "MILLIMETER" or "MM" => 1, "INCH" => 25.4, _ => throw new NotSupportedException("未知规格数据单位。")
    };

    internal object Options(Item item, string? size)
    {
        var rules = Rules(item);
        var list = ReadSizes(item, rules);
        var sizes = list.Items.Select(v => v.Label).Distinct().ToArray();
        var matched = list.Filter(size);
        var selections = matched.Select(s => s.Main).Distinct().ToArray();
        var controls = new List<object>();
        var lengths = new List<double>();
        if (list.Secondary == null && selections.Length > 1)
            controls.Add(new { name = "rowKey", values = selections.Select(s => s.Field("key")).ToArray(),
                dependsOn = Array.Empty<string>() });
        foreach (var field in rules.Where(row => row.Field("Grid_Item_Name") != "" &&
            (Combo(row) || ThreadLengths(row) || Equal(row.Field("Dimension"), "SUPPRESSION"))))
        {
            string name = ControlName(field);
            string token = field.Field("ValueList");
            string? value = ValueField(token) ?? RangeColumn(token);
            if (selections.Length == 0 || field == list.Secondary) continue;
            if (value == null)
            {
                if (Combo(field) && !token.Contains('{') && token.Contains(','))
                    controls.Add(new { name, values = token.Split(',', StringSplitOptions.TrimEntries), dependsOn = Array.Empty<string>() });
                continue;
            }
            string source = Source(field);
            if (source == "" && field == list.Control && list.Secondary == null) continue;
            var data = source == "" ? selections : Table(Expand(source, item.Prefix));
            var candidates = data.Where(row => source == "" || selections.Any(v => Matches(field, row, v, _ => null, true)))
                .Select(row => row.Field(value)).Where(s => s.Length > 0).Distinct().ToList();
            if (RangeColumn(token) != null)
            {
                var end = Regex.Match(token, @"\[~([^\]]+)\]");
                candidates.AddRange(selections.Select(x => x.Field(end.Groups[1].Value)).Where(s => s != ""));
            }
            if (Equal(name, "Length"))
                foreach (var text in candidates)
                    if (Number(text, out var len)) lengths.Add(Math.Round(len*ScaleToMillimetres(item),8));
            if (candidates.Count > 0) controls.Add(new { name, values = candidates.Distinct().ToArray(),
                dependsOn = Regex.Matches(field.Field("RelationField"), @"<grid(\d+)>", RegexOptions.IgnoreCase)
                    .Select(m => rules.FirstOrDefault(r => r.Field("Grid_Item_Number") == m.Groups[1].Value)?.Field("Grid_Item_Name"))
                    .Where(s => !string.IsNullOrEmpty(s)).Distinct().ToArray() });
        }
        return new { item, source = Locate(item), sizeField = list.Key, sizes, rows = selections, controls,
            lengthOptionsMm = lengths.Distinct().OrderBy(x => x).ToArray(),
            editableLength = rules.Any(r => Equal(r.Field("Grid_Item_Name"),"Length") &&
                Equal(r.Field("Grid_Item_Type"),"Edit") && r.Field("Dimension").Contains('@')),
            variants = matched.Select(x => x.Detail).Where(x => x != null).ToArray(),
            dimensions = rules.Select(r => r.Field("Dimension")).Where(d => d != "").Distinct().ToArray() };
    }

    static bool Matches(Row field, Row candidate, Row row, Func<string,string?> grid, bool partial)
    {
        var relation = field.Field("RelationField");
        var links = Regex.Matches(relation, @"\[([^\]=]+)=([^\]]+)\]");
        if (!partial && string.Concat(links.Select(m => m.Value)).Trim() != relation)
            throw new NotSupportedException("不支持该系列的关联条件 " + relation);
        foreach (Match link in links)
        {
            string left = candidate.Field(link.Groups[1].Value);
            string right = link.Groups[2].Value.Trim();
            if (right.StartsWith("Controller@", StringComparison.OrdinalIgnoreCase))
                right = row.Field(right[11..]);
            else if (right.Contains("<grid", StringComparison.OrdinalIgnoreCase))
            {
                if (partial) continue;
                right = ToolboxRules.Evaluate(right, row.Field, k => grid(k) ?? "");
            }
            if (right == "" || left == "") return false;
            if (Equal(left, right)) continue;
            if (!Number(left, out var a) || !Number(right, out var b) || Math.Abs(a-b) > 1e-7) return false;
        }
        return true;
    }

    internal Plan Resolve(Item item, string? size, double? lengthMm, string display, string[]? choices)
    {
        if (string.IsNullOrWhiteSpace(size) || lengthMm != null && (!double.IsFinite(lengthMm.Value) || lengthMm <= 0))
            throw new ArgumentException("请用 options 选择 size，长度以正数毫米给出。");
        double toMm = ScaleToMillimetres(item);
        var options = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in choices ?? [])
        {
            var kv = choice.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2 || kv.Any(string.IsNullOrWhiteSpace) || !options.TryAdd(kv[0],kv[1]))
                throw new ArgumentException("choices 需要互不重复的 名称=选项。");
        }
        var rules = Rules(item);
        var sizes = ReadSizes(item, rules);
        var active = sizes.Filter(size);
        if (sizes.Secondary != null && options.TryGetValue(sizes.Control.Field("Grid_Item_Name"), out var series))
            active = active.Where(x => Equal(x.Main.Field(ValueField(sizes.Control.Field("ValueList"))!), series)).ToArray();
        var selected = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (sizes.Secondary == null && active.Length > 1 && options.TryGetValue("rowKey",out var rowKey))
        {
            active = active.Where(r => Equal(r.Main.Field("key"),rowKey)).ToArray();
            selected["rowKey"] = rowKey;
        }
        if (active.Length != 1) throw new ArgumentException("尺寸不存在或存在多行匹配。请检查 options 中的尺寸与附加规格。");
        var current = active[0].Main;
        var visited = new HashSet<string>();
        var cache = new Dictionary<string,(string Text,Row Data)>();
        bool lengthUsed = false;
        string Grid(string grid)
        {
            var rule = rules.SingleOrDefault(r => r.Field("Grid_Item_Number") == grid)
                ?? throw new NotSupportedException($"选型公式引用不存在的 Grid{grid}。");
            return Value(rule).Text;
        }

        (string Text, Row Data) Value(Row field)
        {
            string id = field.Field("Grid_Item_Number"), name = ThreadLengths(field)
                ? ControlName(field) : field.Field("Grid_Item_Name");
            if (cache.TryGetValue(id, out var hit)) return hit;
            if (!visited.Add(id) || visited.Count > 64) throw new InvalidDataException($"选型依赖循环或过深 {name}。");
            string token = field.Field("ValueList"), source = Source(field);
            var data = source == "" ? [current] : Table(Expand(source, item.Prefix));
            string? requested = null;
            if (field == sizes.Secondary || field == sizes.Control && sizes.Secondary == null) requested = active[0].Label;
            else if (Equal(name, "Length") && Equal(field.Field("Grid_Item_Type"), "Edit") &&
                field.Field("Dimension").Contains('@') && Number(token, out double defaultLength))
            {
                double requestedLength = lengthMm.HasValue ? lengthMm.Value / toMm : defaultLength;
                lengthUsed = true;
                selected[name] = requestedLength.ToString("R", CultureInfo.InvariantCulture);
                visited.Remove(id);
                return cache[id] = (selected[name],current);
            }
            else if (Equal(name, "Length") && (Combo(field) || lengthMm != null))
            {
                if (lengthMm == null) throw new ArgumentException("此系列需要 lengthMm。");
                lengthUsed = true;
            }
            else if (Equal(name, "Thread Display") || Equal(name,"ThreadDisplay") || Equal(name, "Display") && Equal(item.Category, "Bearings"))
                requested = display;
            else if (Equal(name, "Cage") && Equal(item.Category, "Bearings") &&
                Equal(ToolboxRules.Evaluate(field.Field("Grid_Item_Type"), current.Field, Grid), "Hidden"))
                requested = data.Single(v => Equal(v.Field("ABBREV"), "NC")).Field("Description");
            else if (options.TryGetValue(name, out var option) && (Combo(field) || ThreadLengths(field))) requested = option;

            var range = RangeColumn(token);
            IEnumerable<string> Values(Row row)
            {
                if (range != null)
                {
                    yield return row.Field(range);
                    if (requested != null)
                        yield return row.Field(Regex.Match(token, @"\[~([^\]]+)\]").Groups[1].Value);
                }
                else if (Combo(field) && !token.Contains('{') && token.Contains(','))
                {
                    foreach (string val in token.Split(',', StringSplitOptions.TrimEntries)) yield return val;
                }
                else yield return ToolboxRules.Evaluate(token, row.Field, Grid);
            }

            // The old rows below omit one or both join keys. Do not pick a
            // thread at random or reuse the length from another nominal size.
            bool Match(Row row)
            {
                bool Normal() => source == "" || Matches(field, row, current, Grid, false);
                bool Metric(string a, string b) => Number(a,out double x) && Number(b,out double y) && Math.Abs(x-y)<1e-7;
                if (Equal(source,"+DATA_THRD") && Equal(token,"{[THD_MINOR]}"))
                {
                    if (Equal(item.Config,"AM_CFG_Indented Hex Flange HM Screw") &&
                        Equal(field.Field("RelationField"),"[size=<grid1>]"))
                        return Normal() && Metric(row.Field("TPU"), current.Field("pitch"));
                    // GB/T 17880 rivet nuts drive the same dimension twice.
                    // Require size, pitch AND the internal diameter from the
                    // nut table. A bare M8 here uses 1.0, not 1.25 mm pitch.
                    if (Regex.IsMatch(item.Config, "^GB_CFG_Special_TYPE1[3-7]$", RegexOptions.IgnoreCase)
                        && Equal(field.Field("Dimension"),"D1@Sketch6") &&
                        Equal(field.Field("RelationField"),"[full_size=Controller@Size]"))
                        return (Equal(row.Field("SIZE"),current.Field("SIZE")) || Normal()) &&
                            Metric(row.Field("TPU"),current.Field("pitch")) &&
                            Metric(row.Field("THD_MINOR"),current.Field("Inside_Diameter"));
                }
                if (Equal(source,"+DATA_Fastener_BOLT_CHSNB_LD") && Equal(token,"{[Thread_Transition]}") &&
                    field.Field("RelationField")=="" || Equal(source,"+DATA_Fastener_BOLT_CHSNBLH_LD") &&
                    Equal(token,"{[Thread_Length]}") && Equal(field.Field("RelationField"),"[Size=Controller@Size]"))
                {
                    var length = rules.Single(r => Equal(r.Field("Grid_Item_Name"),"Length") && Equal(Source(r),source));
                    return Equal(row.Field("Size"),current.Field("Size")) && Metric(row.Field("Length"),Value(length).Text);
                }
                return Normal();
            }
            var available = data.Where(Match)
                .SelectMany(row => Values(row).Select(text => (Text: text, Data: row)))
                .Where(pair => pair.Text.Length > 0).ToArray();
            var matches = available.Where(pair => requested == null || Equal(pair.Text, requested)).ToArray();
            if (Equal(name, "Length") && lengthMm != null)
                matches = matches.Where(x => Number(x.Text, out var len) && Math.Abs(len*toMm-lengthMm!.Value)<.00001).ToArray();
            var possible = matches.Select(p => p.Text).Distinct().ToArray();
            if (possible.Length == 0 && token.Contains("$IF$", StringComparison.OrdinalIgnoreCase) && source == "" &&
                requested == null && field.Field("Dimension") == "")
            {
                visited.Remove(id);
                return cache[id] = ("", current);
            }
            if (possible.Length != 1)
            {
                bool length = Equal(name, "Length");
                var valid = available.Select(pair => pair.Text).Distinct().ToArray();
                if (length) valid = valid.Where(x => Number(x, out _)).Select(x => {
                    Number(x, out var value);
                    return Math.Round(value*toMm,8).ToString(CultureInfo.InvariantCulture);
                }).ToArray();
                var label = length ? "lengthMm" : name;
                var detail = valid.Length == 0 ? "当前组合没有匹配数据" : $"可选值 {string.Join(", ", valid.Take(32))}";
                var error = new ArgumentException($"无法唯一确定 {label} [{token}]。{detail}。请核对 options。");
                if ((Combo(field) || ThreadLengths(field)) && name != "")
                {
                    error.Data["choice"] = label;
                    error.Data["candidates"] = valid;
                }
                throw error;
            }
            if (name != "" && !name.StartsWith('*')) selected[name] = possible[0];
            visited.Remove(id);
            return cache[id] = matches[0];
        }

        Value(sizes.Control);
        if (sizes.Secondary != null) Value(sizes.Secondary);

        var dimensions = new List<Dimension>();
        var off = new HashSet<string>();
        var on = new HashSet<string>();
        var threadDisplay = "";
        foreach (var field in rules.OrderBy(r => int.Parse(r.Field("Grid_Item_Number"), CultureInfo.InvariantCulture)))
        {
            string target = field.Field("Dimension");
            if (target == "") continue;
            if (Equal(target, "SUPPRESSION"))
            {
                var (text, data) = Value(field);
                if (Equal(field.Field("Grid_Item_Name"), "Thread Display") || Equal(field.Field("Grid_Item_Name"), "ThreadDisplay") ||
                    Equal(field.Field("Grid_Item_Name"), "Display")) threadDisplay = text;
                string[] Features(string column)
                {
                    string expression = field.Field(column);
                    string list = ToolboxRules.Evaluate(expression, data.Field, Grid);
                    return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
                on.UnionWith(Features("OnFeatures"));
                off.UnionWith(Features("OffFeatures"));
            }
            else
            {
                var (text, _) = Value(field);
                if (!target.Contains('@') || !Number(text,out double number))
                    throw new NotSupportedException($"此系列尚不能驱动 {target}={text}。");
                dimensions.Add(new(target, field.Field("NoUnitConversion") == "1" ? number : number*toMm));
            }
        }
        dimensions = dimensions.Distinct().ToList();
        if (dimensions.Count == 0 || dimensions.Select(p => p.Name).Distinct().Count() != dimensions.Count || on.Overlaps(off))
            throw new NotSupportedException("模板尺寸缺失或规则冲突。");
        if (!lengthUsed && lengthMm != null) throw new ArgumentException("此系列不接受 lengthMm。");
        if (options.Any(kv => !selected.TryGetValue(kv.Key, out var value) || !Equal(kv.Value, value)))
            throw new ArgumentException("choices 中存在未使用的选项。");
        return new(item, Locate(item), active[0].Label, lengthMm, threadDisplay, selected, dimensions.ToArray(),
            off.ToArray(), on.ToArray());
    }
}
