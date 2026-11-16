using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed class ApiCatalog
{
    readonly Assembly? cosworks = TryLoad("SolidWorks.Interop.cosworks");
    readonly Assembly? swmotionstudy = TryLoad("SolidWorks.Interop.swmotionstudy");
    readonly Assembly? gtswutilities = TryLoad("SolidWorks.Interop.gtswutilities");
    readonly Assembly? sldcostingapi = TryLoad("SolidWorks.Interop.sldcostingapi");
    readonly Assembly? sustainability = TryLoad("SolidWorks.Interop.sustainability");
    readonly Assembly? dsgnchk = TryLoad("SolidWorks.Interop.dsgnchk");
    readonly Assembly? swdimxpert = TryLoad("SolidWorks.Interop.swdimxpert");
    public readonly Dictionary<string, Type> Interfaces;
    public readonly Dictionary<string, Type> Enums;

    public ApiCatalog()
    {
        Assembly?[] extraAssemblies = [cosworks, swmotionstudy, gtswutilities, sldcostingapi, sustainability, dsgnchk, swdimxpert];
        var extraTypes = extraAssemblies.SelectMany(SafeTypes).ToArray();

        var ifaceTypes = SafeTypes(typeof(ISldWorks).Assembly)
            .Concat(extraTypes)
            .Where(t => t.IsInterface && t.Name.StartsWith('I') && t.IsImport)
            .DistinctBy(t => t.Name, StringComparer.Ordinal);
        Interfaces = ifaceTypes.ToDictionary(t => t.Name, StringComparer.Ordinal);

        var enumTypes = SafeTypes(typeof(swDocumentTypes_e).Assembly)
            .Concat(extraTypes)
            .Where(t => t.IsEnum)
            .DistinctBy(t => t.Name, StringComparer.Ordinal);
        Enums = enumTypes.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    static Assembly? TryLoad(string assemblyName)
    {
        try { return Assembly.Load(assemblyName); }
        catch { return null; }
    }

    static IEnumerable<Type> SafeTypes(Assembly? assembly)
    {
        if (assembly == null) return [];
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.OfType<Type>(); }
        catch { return []; }
    }

    public object Statistics() => new
    {
        assemblyVersion = typeof(ISldWorks).Assembly.GetName().Version?.ToString(),
        simulationInteropLoaded = cosworks != null,
        simulationAssemblyVersion = cosworks?.GetName().Version?.ToString(),
        motionInteropLoaded = swmotionstudy != null,
        utilitiesInteropLoaded = gtswutilities != null,
        costingInteropLoaded = sldcostingapi != null,
        sustainabilityInteropLoaded = sustainability != null,
        designCheckerInteropLoaded = dsgnchk != null,
        dimXpertInteropLoaded = swdimxpert != null,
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
        var ns = type.Namespace ?? "SolidWorks.Interop.sldworks";
        var docSet = ns switch
        {
            "SolidWorks.Interop.cosworks" => "swsimulationapi",
            "SolidWorks.Interop.swmotionstudy" => "swmotionapi",
            "SolidWorks.Interop.gtswutilities" => "swutilitiesapi",
            "SolidWorks.Interop.sldcostingapi" => "swcostingapi",
            "SolidWorks.Interop.sustainability" => "swsustainabilityapi",
            "SolidWorks.Interop.dsgnchk" => "swdesigncheckerapi",
            "SolidWorks.Interop.swdimxpert" => "swdimxpertapi",
            _ => "sldworksapi"
        };
        return $"https://help.solidworks.com/{year}/English/api/{docSet}/{ns}~{ns}.{type.Name}~{member}.html";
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
