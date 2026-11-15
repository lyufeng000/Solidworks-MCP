using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed class ApiCatalog
{
    readonly Assembly? cosworks = TryLoadCosworks();
    public readonly Dictionary<string, Type> Interfaces;
    public readonly Dictionary<string, Type> Enums;

    public ApiCatalog()
    {
        var ifaceTypes = typeof(ISldWorks).Assembly.GetTypes()
            .Concat(cosworks?.GetTypes() ?? [])
            .Where(t => t.IsInterface && t.Name.StartsWith('I') && t.IsImport);
        Interfaces = ifaceTypes.ToDictionary(t => t.Name, StringComparer.Ordinal);

        var enumTypes = typeof(swDocumentTypes_e).Assembly.GetTypes()
            .Concat(cosworks?.GetTypes() ?? [])
            .Where(t => t.IsEnum);
        Enums = enumTypes.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    static Assembly? TryLoadCosworks()
    {
        try { return Assembly.Load("SolidWorks.Interop.cosworks"); }
        catch { return null; }
    }

    public object Statistics() => new
    {
        assemblyVersion = typeof(ISldWorks).Assembly.GetName().Version?.ToString(),
        simulationInteropLoaded = cosworks != null,
        simulationAssemblyVersion = cosworks?.GetName().Version?.ToString(),
        interfaces = Interfaces.Count,
        methods = Interfaces.Values.Sum(t => t.GetMethods().Count(m => !m.IsSpecialName)),
        properties = Interfaces.Values.Sum(t => t.GetProperties().Length),
        enums = Enums.Count,
        note = "元数据覆盖数，不代表所有接口经过实机验证。原生指针、缓冲区和事件接口不通过 JSON 直接调用。"
    };

    public Type Interface(string name) => Interfaces.TryGetValue(name, out var t) ? t
        : throw new ArgumentException($"未找到接口 {name}；先用 sw_api_search 查询。");

    public static string TypeName(Type t) => t.IsByRef ? TypeName(t.GetElementType()!) + "&" : t.Name;
    public static bool NativeOnly(MethodInfo m) => m.ReturnType.IsPointer || m.ReturnType == typeof(IntPtr)
        || m.GetParameters().Any(p => p.ParameterType.IsPointer || p.ParameterType == typeof(IntPtr))
        || (m.Name.Length > 1 && m.Name[0] == 'I' && char.IsUpper(m.Name[1]));

    public object Describe(string name, string? member)
    {
        if (Enums.TryGetValue(name, out var en))
            return new { name, kind = "enum", values = Enum.GetNames(en).Where(n => string.IsNullOrEmpty(member) || n.Contains(member, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(n => n, n => Convert.ToInt64(Enum.Parse(en, n))) };
        var t = Interface(name);
        return new
        {
            name, kind = "interface", guid = t.GUID,
            methods = t.GetMethods().Where(m => !m.IsSpecialName && (string.IsNullOrEmpty(member) || m.Name == member)).Select(m => new
            {
                name = m.Name, returns = TypeName(m.ReturnType), nativeOnly = NativeOnly(m),
                parameters = m.GetParameters().Select(p => new { name = p.Name, type = TypeName(p.ParameterType), isOut = p.IsOut, isByRef = p.ParameterType.IsByRef, optional = p.IsOptional }),
                help = Help(t, m.Name)
            }),
            properties = t.GetProperties().Where(p => string.IsNullOrEmpty(member) || p.Name == member).Select(p => new
            {
                name = p.Name, type = TypeName(p.PropertyType), read = p.CanRead, write = p.CanWrite,
                index = p.GetIndexParameters().Select(i => new { name = i.Name, type = TypeName(i.ParameterType) }),
                getParameters = p.GetMethod?.GetParameters().Select(i => new { name = i.Name, type = TypeName(i.ParameterType) }),
                setParameters = p.SetMethod?.GetParameters().Select(i => new { name = i.Position == p.SetMethod.GetParameters().Length - 1 ? "value" : i.Name, comName = i.Name, type = TypeName(i.ParameterType) }),
                help = Help(t, p.Name)
            })
        };
    }

    static string Help(Type type, string member)
    {
        var year = typeof(ISldWorks).Assembly.GetName().Version!.Major + 1992;
        if (type.Namespace == "SolidWorks.Interop.cosworks")
            return $"https://help.solidworks.com/{year}/English/api/swsimulationapi/SolidWorks.Interop.cosworks~SolidWorks.Interop.cosworks.{type.Name}~{member}.html";
        return $"https://help.solidworks.com/{year}/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.{type.Name}~{member}.html";
    }

    public object Search(string query, int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentException("offset >= 0，limit 范围 1..100。");
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Match(string s) => words.All(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));
        var rows = new List<object>();
        foreach (var (name, t) in Interfaces.OrderBy(x => x.Key))
        {
            if (Match(name)) rows.Add(new { kind = "interface", name });
            foreach (var m in t.GetMethods().Where(m => !m.IsSpecialName))
                if (Match(name + "." + m.Name)) rows.Add(new { kind = "method", @interface = name, name = m.Name, nativeOnly = NativeOnly(m) });
            foreach (var p in t.GetProperties())
                if (Match(name + "." + p.Name)) rows.Add(new { kind = "property", @interface = name, name = p.Name, read = p.CanRead, write = p.CanWrite });
        }
        foreach (var (name, t) in Enums.OrderBy(x => x.Key))
        {
            if (Match(name)) rows.Add(new { kind = "enum", name });
            else foreach (var n in Enum.GetNames(t).Where(n => Match(name + "." + n)))
                rows.Add(new { kind = "enumValue", @enum = name, name = n, value = Convert.ToInt64(Enum.Parse(t, n)) });
        }
        return new { total = rows.Count, offset, items = rows.Skip(offset).Take(limit), nextOffset = offset + limit < rows.Count ? (int?)(offset + limit) : null };
    }
}
