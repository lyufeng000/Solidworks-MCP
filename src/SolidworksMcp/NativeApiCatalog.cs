using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace SolidworksMcp;

// Read only installed vendor type libraries. Never register a type library or
// interpret a client-supplied string as a file name or COM class to activate.
internal static class NativeApiCatalog
{
    static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CATCloudEditorIDLItfTypeLib.tlb"
    };

    // Core business PE modules containing embedded TYPELIB resources under SOLIDWORKS Corp\*
    static readonly string[] CoreCorpPeWhitelist =
    [
        "SOLIDWORKS Plastics/SimpoeWorks.dll",
        "SOLIDWORKS Plastics/SimpoeMV/SimpoeWrapperx64.exe",
        "SOLIDWORKS Plastics/SimpoeMesh/SimpoeMeshWorks.dll",
        "SOLIDWORKS Plastics/SimpoeMV/SimpoeMoldWorks.dll",
        "SOLIDWORKS CAM/cwaddinu.dll",
        "SOLIDWORKS/sldfuncfeat.dll",
        "SOLIDWORKS Composer/bin/composer.exe",
        "eDrawings/EModelView.dll",
        "SOLIDWORKS/rtFunction.dll",
        "SOLIDWORKS/swGreenU.dll",
        "SOLIDWORKS/sldCostingAddinu.dll",
        "SOLIDWORKS/dsgnchk/Dsgnchku.dll",
        "SOLIDWORKS/Simulation/ParametricObject.dll"
    ];

    // Core business PE modules under Common Files\SOLIDWORKS Shared
    static readonly string[] CoreSharedPeWhitelist =
    [
        "swdocumentmgr.dll"
    ];

    static readonly Guid NikCommonApiGuid = new("cb182ae6-7258-43f3-b058-25acfbd58535");

    internal sealed record Entry(string Name, string Source, Guid? LibId, string? Version, int? Lcid,
        int TypeCount, string? Error, bool MetadataOnly = true);

    internal sealed record Candidate(string Name, string Source, string FullPath,
        Guid? RequiredId = null, bool OptionalEmbeddedPe = false);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetLongPathName(string path, System.Text.StringBuilder output, uint length);

    internal static string ExpandLongPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        string trimmed = Path.TrimEndingDirectorySeparator(path);
        if (!OperatingSystem.IsWindows()) return trimmed;
        var buffer = new System.Text.StringBuilder(32768);
        uint length = GetLongPathName(trimmed, buffer, (uint)buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : trimmed;
    }

    internal static string NormalizeRelativeSource(string relative) =>
        relative.Replace('\\', '/').TrimStart('/');

    static string ResolveDefaultSharedDir()
    {
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        return string.IsNullOrWhiteSpace(common) ? "" : Path.Combine(common, "SOLIDWORKS Shared");
    }

    internal sealed class CatalogStore
    {
        readonly object gate = new();
        readonly string installDir;
        readonly string corpRoot;
        readonly string sharedDir;
        readonly string systemDir;
        readonly Func<Candidate, Entry?> metadataLoader;
        readonly Lazy<Dictionary<string, Candidate>> index;
        readonly ConcurrentDictionary<string, Entry?> metadataCache = new(StringComparer.OrdinalIgnoreCase);

        public CatalogStore(
            string installDir,
            string? sharedDir = null,
            string? systemDir = null,
            Func<Candidate, Entry?>? metadataLoader = null)
        {
            this.installDir = ExpandLongPath(installDir);
            corpRoot = Path.GetFullPath(Path.Combine(this.installDir, ".."));
            this.sharedDir = string.IsNullOrWhiteSpace(sharedDir) ? "" : ExpandLongPath(sharedDir);
            this.systemDir = string.IsNullOrWhiteSpace(systemDir) ? "" : ExpandLongPath(systemDir);
            this.metadataLoader = metadataLoader ?? LoadMetadataFromCom;
            index = new Lazy<Dictionary<string, Candidate>>(DiscoverIndex, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public bool IsIndexLoaded => index.IsValueCreated;
        public int LoadedMetadataCount => metadataCache.Count;

        public IReadOnlyDictionary<string, Candidate> Candidates => index.Value;

        Dictionary<string, Candidate> DiscoverIndex()
        {
            var map = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
            var seenFullPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string key, string displaySource, string fullPath,
                Guid? requiredId = null, bool optionalEmbeddedPe = false)
            {
                string canonical = Path.GetFullPath(fullPath);
                if (!File.Exists(canonical)) return;
                if (ExcludedFileNames.Contains(Path.GetFileName(canonical))) return;
                if (!seenFullPaths.Add(canonical)) return;
                if (map.ContainsKey(key)) return;
                map.Add(key, new Candidate(key, NormalizeRelativeSource(displaySource), canonical, requiredId, optionalEmbeddedPe));
            }

            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 16
            };

            // 1. Scan .tlb/.olb under SOLIDWORKS Corp\* (never unrelated siblings of a custom SW installation).
            if (Directory.Exists(corpRoot))
            {
                var dirs = Directory.EnumerateDirectories(corpRoot, "*",
                        new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
                    .Where(x => x.Equals(installDir, StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(x).StartsWith("SOLIDWORKS ", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(x).Equals("eDrawings", StringComparison.OrdinalIgnoreCase));

                foreach (string file in dirs.SelectMany(d => Directory.EnumerateFiles(d, "*", enumOptions))
                             .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".tlb" or ".olb")
                             .Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (ExcludedFileNames.Contains(Path.GetFileName(file))) continue;
                    string rel = NormalizeRelativeSource(Path.GetRelativePath(corpRoot, file));
                    string local = Path.GetRelativePath(installDir, file);
                    string key = local.ToLowerInvariant() switch
                    {
                        @"..\solidworks cam\camworks.tlb" => "camworks",
                        @"..\solidworks flow simulation\bincfw\floworks.tlb" => "floworks",
                        @"..\solidworks flow simulation\bincfw\efdapi.tlb" => "efdapi",
                        @"swscanto3d.tlb" => "swscanto3d",
                        @"scanto3d\addin\swngre.tlb" => "swngre",
                        _ => "tlb:" + rel
                    };
                    AddCandidate(key, rel, file);
                }

                // 2. Core business PE embedded TYPELIB whitelist under SOLIDWORKS Corp\*
                foreach (string relPe in CoreCorpPeWhitelist)
                {
                    string normalizedRel = NormalizeRelativeSource(relPe);
                    string full = Path.Combine(corpRoot, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
                    AddCandidate("pe:" + normalizedRel, normalizedRel, full, optionalEmbeddedPe: true);
                }
            }

            // 3. Common Files\SOLIDWORKS Shared (.tlb/.olb + core PE whitelist)
            if (!string.IsNullOrWhiteSpace(sharedDir) && Directory.Exists(sharedDir))
            {
                foreach (string file in Directory.EnumerateFiles(sharedDir, "*", enumOptions)
                             .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".tlb" or ".olb")
                             .Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (ExcludedFileNames.Contains(Path.GetFileName(file))) continue;
                    string rel = NormalizeRelativeSource(Path.GetRelativePath(sharedDir, file));
                    string displaySource = "SOLIDWORKS Shared/" + rel;
                    AddCandidate("tlb:" + displaySource, displaySource, file);
                }

                foreach (string relPe in CoreSharedPeWhitelist)
                {
                    string normalizedRel = NormalizeRelativeSource(relPe);
                    string full = Path.Combine(sharedDir, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
                    string displaySource = "SOLIDWORKS Shared/" + normalizedRel;
                    AddCandidate("pe:" + displaySource, displaySource, full, optionalEmbeddedPe: true);
                }
            }

            // 4. Flow interactive API embedded in system server (unified relative source, never absolute drive path)
            if (!string.IsNullOrWhiteSpace(systemDir) && map.ContainsKey("floworks"))
            {
                string nik = Path.Combine(systemDir, "nikcommonapi2.dll");
                AddCandidate("nikcommonapi2", "Flow/nikcommonapi2.dll", nik,
                    requiredId: NikCommonApiGuid, optionalEmbeddedPe: true);
            }

            return map;
        }

        public Entry? GetEntry(string key)
        {
            if (!index.Value.TryGetValue(key, out var candidate))
                return null;
            if (metadataCache.TryGetValue(candidate.Name, out var cached))
                return cached;
            lock (gate)
            {
                if (metadataCache.TryGetValue(candidate.Name, out cached))
                    return cached;
                var loaded = metadataLoader(candidate);
                metadataCache[candidate.Name] = loaded;
                return loaded;
            }
        }

        public Entry[] AvailableEntries()
        {
            var results = new List<Entry>(index.Value.Count);
            foreach (var key in index.Value.Keys)
            {
                var entry = GetEntry(key);
                if (entry != null) results.Add(entry);
            }
            return results.ToArray();
        }

        public object Search(string key, string[] words, int offset, int limit)
        {
            if (!index.Value.TryGetValue(key, out var candidate) || !File.Exists(candidate.FullPath))
                throw new ArgumentException("未找到该类型库，请检查 sw doc capabilities 返回的 api.nativeTypeLibraries。");

            // Validate single requested entry lazily without forcing full catalog parsing.
            var entry = GetEntry(candidate.Name);
            if (entry == null)
                throw new ArgumentException("未找到该类型库，请检查 sw doc capabilities 返回的 api.nativeTypeLibraries。");
            if (entry.Error != null)
                throw new InvalidOperationException($"无法加载类型库 {candidate.Name}: {entry.Error}");

            // Concurrent searches can receive the same COM wrapper. Release it
            // before the next search starts, without blocking the SW worker.
            lock (gate) return Read(candidate.FullPath, candidate.Name, words, offset, limit);
        }

        static Entry? LoadMetadataFromCom(Candidate candidate)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("COM 类型库加载仅支持 Windows。");
            return LoadMetadataFromComWindows(candidate);
        }

        [SupportedOSPlatform("windows")]
        static Entry? LoadMetadataFromComWindows(Candidate candidate)
        {
            try
            {
                LoadTypeLibEx(candidate.FullPath, 2 /* REGKIND_NONE */, out var lib);
                try
                {
                    lib.GetLibAttr(out var ptr);
                    try
                    {
                        var a = Marshal.PtrToStructure<TYPELIBATTR>(ptr);
                        if (candidate.RequiredId != null && a.guid != candidate.RequiredId)
                            return null;
                        int count = lib.GetTypeInfoCount();
                        if (candidate.OptionalEmbeddedPe && count <= 0)
                            return null;
                        return new Entry(candidate.Name, candidate.Source, a.guid,
                            $"{a.wMajorVerNum}.{a.wMinorVerNum}", a.lcid, count, null);
                    }
                    finally { lib.ReleaseTLibAttr(ptr); }
                }
                finally { Marshal.ReleaseComObject(lib); }
            }
            catch (COMException ex)
            {
                if (candidate.OptionalEmbeddedPe) return null;
                return new Entry(candidate.Name, candidate.Source, null, null, null, 0, ex.Message);
            }
        }
    }

#if !OFFLINE_TESTS
    static readonly Lazy<CatalogStore> DefaultStore = new(() =>
        new CatalogStore(SwCompatibility.InstallDir, ResolveDefaultSharedDir(), Environment.SystemDirectory),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static object[] Available() => DefaultStore.Value.AvailableEntries().ToArray<object>();

    public static object Search(string key, string[] words, int offset, int limit) =>
        DefaultStore.Value.Search(key, words, offset, limit);
#endif

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void LoadTypeLibEx(string file, int regKind, out ITypeLib library);

    [SupportedOSPlatform("windows")]
    static string Signature(ITypeInfo owner, TYPEDESC desc, int depth = 0)
    {
        if (depth > 8) return "…";
        var vt = (VarEnum)desc.vt;
        if (vt is VarEnum.VT_PTR or VarEnum.VT_SAFEARRAY && desc.lpValue != 0)
            return $"{vt}<{Signature(owner, Marshal.PtrToStructure<TYPEDESC>(desc.lpValue), depth + 1)}>";
        if (vt == VarEnum.VT_USERDEFINED)
        {
            try
            {
                owner.GetRefTypeInfo(unchecked((int)desc.lpValue), out var target);
                try { target.GetDocumentation(-1, out string n, out _, out _, out _); return $"{vt}<{n}>"; }
                finally { Marshal.ReleaseComObject(target); }
            }
            catch (COMException) { return "VT_USERDEFINED<?>"; }
        }
        return vt.ToString();
    }

    static object Read(string fullPath, string key, string[] words, int offset, int limit)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("COM 类型库读取仅支持 Windows。");
        return ReadWindows(fullPath, key, words, offset, limit);
    }

    [SupportedOSPlatform("windows")]
    static object ReadWindows(string fullPath, string key, string[] words, int offset, int limit)
    {
        LoadTypeLibEx(fullPath, 2 /* REGKIND_NONE */, out var library);
        int total = 0;
        var items = new List<object>();
        var errors = new List<object>();
        var declarations = new List<object>();
        bool Include(string name)
        {
            if (!words.All(w => name.Contains(w, StringComparison.OrdinalIgnoreCase))) return false;
            return total++ >= offset && items.Count < limit;
        }
        try
        {
            for (int i = 0; i < library.GetTypeInfoCount(); i++)
            {
                try
                {
                    library.GetTypeInfoType(i, out var kind);
                    library.GetTypeInfo(i, out var info);
                    try
                    {
                        info.GetDocumentation(-1, out string type, out _, out _, out _);
                        IntPtr ptr;
                        try { info.GetTypeAttr(out ptr); }
                        catch (COMException ex) when (ex.HResult == unchecked((int)0x80029C4A)
                            && kind == TYPEKIND.TKIND_DISPATCH)
                        {
                            // Only supplement a missing type, never mix partial COM members
                            // with a different ABI. The error remains visible to callers.
                            var local = LocalDispatchMetadata.TryRead(fullPath, library.GetTypeInfoCount(), i,
                                type, id => { info.GetDocumentation(id, out var member, out _, out _, out _); return member; });
                            if (local != null)
                            {
                                declarations.Add(new { index = i, name = type, local.DirectFunctions, baseInterface = local.Base });
                                foreach (var row in local.Rows)
                                    if (Include(row.Search)) items.Add(row.Item);
                            }
                            throw;
                        }
                        TYPEATTR attr;
                        try { attr = Marshal.PtrToStructure<TYPEATTR>(ptr); }
                        finally { info.ReleaseTypeAttr(ptr); }
                        bool isEnum = kind == TYPEKIND.TKIND_ENUM;
                        if (Include(type)) items.Add(new
                        {
                            kind = kind switch
                            {
                                TYPEKIND.TKIND_ENUM => "enum",
                                TYPEKIND.TKIND_DISPATCH or TYPEKIND.TKIND_INTERFACE => "interface",
                                _ => kind.ToString()[6..].ToLowerInvariant()
                            },
                            name = type,
                            guid = attr.guid,
                            typeKind = kind.ToString(),
                            flags = attr.wTypeFlags.ToString(),
                            functions = attr.cFuncs,
                            variables = attr.cVars
                        });
                        for (int j = 0; j < attr.cFuncs; j++)
                        {
                            info.GetFuncDesc(j, out var fp);
                            try
                            {
                                var f = Marshal.PtrToStructure<FUNCDESC>(fp);
                                info.GetDocumentation(f.memid, out var name, out _, out _, out _);
                                if (!Include(type + "." + name)) continue;
                                var names = new string[f.cParams + 1];
                                info.GetNames(f.memid, names, names.Length, out _);
                                var parameters = new List<object>();
                                for (int k = 0; k < f.cParams; k++)
                                {
                                    var p = Marshal.PtrToStructure<ELEMDESC>(f.lprgelemdescParam + k * Marshal.SizeOf<ELEMDESC>());
                                    var flags = p.desc.paramdesc.wParamFlags;
                                    parameters.Add(new
                                    {
                                        name = names[k + 1] ?? $"arg{k}",
                                        nameKnown = names[k + 1] != null,
                                        signature = Signature(info, p.tdesc),
                                        isOut = flags.HasFlag(PARAMFLAG.PARAMFLAG_FOUT),
                                        isIn = flags.HasFlag(PARAMFLAG.PARAMFLAG_FIN) || !flags.HasFlag(PARAMFLAG.PARAMFLAG_FOUT),
                                        optional = flags.HasFlag(PARAMFLAG.PARAMFLAG_FOPT) || k >= f.cParams - f.cParamsOpt,
                                        type = ((VarEnum)p.tdesc.vt).ToString(),
                                        flags = p.desc.paramdesc.wParamFlags.ToString()
                                    });
                                }
                                items.Add(new
                                {
                                    kind = f.invkind == INVOKEKIND.INVOKE_FUNC ? "method" : "property",
                                    @interface = type,
                                    guid = attr.guid,
                                    dispId = f.memid,
                                    name,
                                    returnSignature = Signature(info, f.elemdescFunc.tdesc),
                                    invokeKind = f.invkind.ToString(),
                                    parameters,
                                    returns = ((VarEnum)f.elemdescFunc.tdesc.vt).ToString()
                                });
                            }
                            finally { info.ReleaseFuncDesc(fp); }
                        }
                        for (int j = 0; j < attr.cVars; j++)
                        {
                            info.GetVarDesc(j, out var vp);
                            try
                            {
                                var v = Marshal.PtrToStructure<VARDESC>(vp);
                                info.GetDocumentation(v.memid, out var name, out _, out _, out _);
                                if (!Include(type + "." + name)) continue;
                                if (!isEnum) items.Add(new { kind = "field", type, name, signature = Signature(info, v.elemdescVar.tdesc) });
                                else if (v.varkind == VARKIND.VAR_CONST)
                                    items.Add(new
                                    {
                                        kind = "enumValue",
                                        @enum = type,
                                        name,
                                        value = Marshal.GetObjectForNativeVariant(v.desc.lpvarValue)
                                    });
                            }
                            finally { info.ReleaseVarDesc(vp); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(info); }
                }
                catch (COMException ex)
                {
                    string? name = null;
                    try { library.GetDocumentation(i, out name, out _, out _, out _); }
                    catch (COMException) { }
                    errors.Add(new { index = i, name, error = ex.Message, hresult = ex.HResult });
                }
            }
        }
        finally { Marshal.ReleaseComObject(library); }
        return new
        {
            library = key,
            metadataOnly = true,
            total,
            offset,
            items,
            errors,
            localDeclarations = declarations,
            complete = errors.Count == 0,
            nextOffset = offset + items.Count < total ? offset + items.Count : (int?)null
        };
    }
}
