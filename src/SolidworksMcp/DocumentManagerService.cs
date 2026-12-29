using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
#if !OFFLINE_TESTS
using System.Drawing;
using System.Drawing.Imaging;
using Microsoft.Win32;
#if HAS_SWDM_INTEROP
using SolidWorks.Interop.swdocumentmgr;
#endif
#endif

namespace SolidworksMcp;

internal static class DocumentManagerService
{
    public const string LicenseKeyEnvVar = "SW_DM_LICENSE_KEY";
    public const string ProgId = "SwDocumentMgr.SwDMClassFactory";
    public const string MissingLicenseReason = "missing_or_invalid_dm_license_key";
    public const string MissingLicenseHint =
        "请通过环境变量 SW_DM_LICENSE_KEY 提供用户自带的 SOLIDWORKS Document Manager 授权密钥（从 SOLIDWORKS Customer Portal 申请），或改用 sw_document_open（sw doc open）通过 SOLIDWORKS 进程读写。";

    public static readonly string[] SupportedActions =
    [
        "status",
        "read",
        "set_property",
        "delete_property",
        "thumbnail"
    ];

    internal sealed record SwDmEnvironmentStatus(
        bool Registered,
        string? DllPath,
        bool DllExists,
        bool InteropAvailable,
        bool LicenseKeyConfigured,
        bool Available,
        string? Reason,
        string[] SupportedActions,
        string FallbackHint);

    /// <summary>
    /// Reads the user-supplied SOLIDWORKS Document Manager license key strictly from SW_DM_LICENSE_KEY.
    /// Never extracts or hardcodes any vendor key.
    /// </summary>
    internal static string? ReadLicenseKey(Func<string, string?>? getEnv = null)
    {
        var reader = getEnv ?? Environment.GetEnvironmentVariable;
        var raw = reader(LicenseKeyEnvVar);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim();
    }

    internal static SwDmEnvironmentStatus EvaluateStatus(
        bool registered,
        string? dllPath,
        bool dllExists,
        bool interopAvailable,
        string? licenseKey)
    {
        bool keyConfigured = !string.IsNullOrWhiteSpace(licenseKey);
        string? reason = null;
        if (!registered || !dllExists)
            reason = "swdocumentmgr_not_registered";
        else if (!interopAvailable)
            reason = "swdocumentmgr_interop_missing";
        else if (!keyConfigured)
            reason = MissingLicenseReason;

        bool available = reason == null;
        return new SwDmEnvironmentStatus(
            Registered: registered,
            DllPath: dllPath,
            DllExists: dllExists,
            InteropAvailable: interopAvailable,
            LicenseKeyConfigured: keyConfigured,
            Available: available,
            Reason: reason,
            SupportedActions: SupportedActions,
            FallbackHint: MissingLicenseHint);
    }

    internal static object BuildStatusPayload(SwDmEnvironmentStatus status) => new
    {
        action = "status",
        registered = status.Registered,
        dllPath = status.DllPath,
        dllExists = status.DllExists,
        interopAvailable = status.InteropAvailable,
        licenseKeyEnvVar = LicenseKeyEnvVar,
        licenseKeyConfigured = status.LicenseKeyConfigured,
        available = status.Available,
        reason = status.Reason,
        supportedActions = status.SupportedActions,
        fallbackHint = status.FallbackHint
    };

    internal static object BuildUnavailableReadPayload(
        string action,
        string? path,
        SwDmEnvironmentStatus status,
        int? openErrorCode = null,
        string? reasonOverride = null) => new
        {
            action,
            path,
            available = false,
            reason = reasonOverride ?? status.Reason ?? MissingLicenseReason,
            openErrorCode,
            registered = status.Registered,
            dllPath = status.DllPath,
            dllExists = status.DllExists,
            interopAvailable = status.InteropAvailable,
            licenseKeyEnvVar = LicenseKeyEnvVar,
            licenseKeyConfigured = status.LicenseKeyConfigured,
            supportedActions = status.SupportedActions,
            fallbackHint = status.FallbackHint
        };

    internal static int ResolveDocumentTypeCode(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".sldprt" => 1, // swDmDocumentPart
            ".sldasm" => 2, // swDmDocumentAssembly
            ".slddrw" => 3, // swDmDocumentDrawing
            _ => throw new ArgumentException("SwDocumentMgr 仅支持 .sldprt / .sldasm / .slddrw 文件。")
        };
    }

    internal static int ResolveCustomPropertyTypeCode(string? propertyType)
    {
        string norm = string.IsNullOrWhiteSpace(propertyType) ? "text" : propertyType.Trim().ToLowerInvariant();
        return norm switch
        {
            "text" => 30,                               // swDmCustomInfoText
            "number" => 3,                              // swDmCustomInfoNumber
            "yesno" or "yes_or_no" or "bool" => 11,     // swDmCustomInfoYesOrNo
            "date" => 64,                               // swDmCustomInfoDate
            "equation" => 105,                          // swDmCustomInfoEquation
            _ => throw new ArgumentException("propertyType 仅支持 text/number/yesno/date/equation。")
        };
    }

    internal static string FormatCustomPropertyTypeName(int code) => code switch
    {
        3 => "number",
        11 => "yesno",
        30 => "text",
        64 => "date",
        105 => "equation",
        _ => $"unknown({code})"
    };

    internal static string ValidateExistingDocumentPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("必须指定 SOLIDWORKS 文档绝对路径 path。");
        string trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
            throw new ArgumentException("path 必须为绝对路径。");
        string full = Path.GetFullPath(trimmed);
        _ = ResolveDocumentTypeCode(full);
        if (!File.Exists(full))
            throw new FileNotFoundException($"目标 SOLIDWORKS 文件不存在：{full}", full);
        return full;
    }

    internal static string ValidateThumbnailOutputPath(string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("thumbnail 操作必须指定 outputPath（新 PNG 文件绝对路径）。");
        string trimmed = outputPath.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
            throw new ArgumentException("outputPath 必须为绝对路径。");
        string full = Path.GetFullPath(trimmed);
        if (!string.Equals(Path.GetExtension(full), ".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("outputPath 必须以 .png 结尾。");
        if (File.Exists(full) || Directory.Exists(full))
            throw new ArgumentException($"目标输出路径已存在，拒绝覆盖：{full}");
        string? parentDir = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
            throw new ArgumentException($"输出目录不存在：{parentDir}");
        return full;
    }

    internal static void ValidateWritePreconditions(
        string action,
        string? path,
        string? propertyName,
        string? propertyValue,
        bool confirm,
        SwDmEnvironmentStatus status)
    {
        if (!confirm)
            throw new ArgumentException($"{action} 为写入操作，必须传 confirm=true。");
        _ = ValidateExistingDocumentPath(path);
        if (string.IsNullOrWhiteSpace(propertyName))
            throw new ArgumentException($"{action} 必须指定 propertyName。");
        if (action == "set_property" && propertyValue == null)
            throw new ArgumentException("set_property 必须指定 propertyValue。");
        EnsureRuntimeAvailableForMutation(action, status);
    }

    internal static void EnsureRuntimeAvailableForMutation(string action, SwDmEnvironmentStatus status)
    {
        if (!status.Registered || !status.DllExists)
            throw new InvalidOperationException($"本机未注册或缺少 swdocumentmgr.dll，无法执行 {action}。请改用 sw_document_open。");
        if (!status.InteropAvailable)
            throw new InvalidOperationException($"本机缺少 SolidWorks.Interop.swdocumentmgr.dll，无法执行 {action}。请改用 sw_document_open。");
        if (!status.LicenseKeyConfigured)
            throw new InvalidOperationException($"未配置环境变量 {LicenseKeyEnvVar}，无法执行无头 {action}。{MissingLicenseHint}");
    }

#if !OFFLINE_TESTS
    static bool HasSwDmInterop()
    {
        try { return Assembly.Load("SolidWorks.Interop.swdocumentmgr") != null; }
        catch { return false; }
    }

    static (bool Registered, string? DllPath, bool DllExists) ProbeRegistration()
    {
        if (!OperatingSystem.IsWindows()) return (false, null, false);
        try
        {
            using var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
            using var clsidKey = classes.OpenSubKey($@"{ProgId}\CLSID");
            var clsid = (clsidKey?.GetValue("") as string)?.Trim();
            if (string.IsNullOrWhiteSpace(clsid)) return (false, null, false);
            using var inproc = classes.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
            var raw = (inproc?.GetValue("") as string)?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(raw)) return (true, null, false);
            string expanded = Environment.ExpandEnvironmentVariables(raw);
            string full = Path.GetFullPath(expanded);
            return (true, full, File.Exists(full));
        }
        catch
        {
            return (false, null, false);
        }
    }

    internal static SwDmEnvironmentStatus ProbeEnvironment(Func<string, string?>? getEnv = null)
    {
        var (registered, dllPath, dllExists) = ProbeRegistration();
        bool interopAvailable = HasSwDmInterop();
        string? licenseKey = ReadLicenseKey(getEnv);
        return EvaluateStatus(registered, dllPath, dllExists, interopAvailable, licenseKey);
    }

    static T RunOnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { captured = ex; }
        })
        {
            IsBackground = true,
            Name = "SwDocumentMgr STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured != null) ExceptionDispatchInfo.Capture(captured).Throw();
        return result!;
    }

    public static object Execute(
        string action = "status",
        string? path = null,
        string? configuration = null,
        string? propertyName = null,
        string? propertyValue = null,
        string propertyType = "text",
        string? outputPath = null,
        bool includeReferences = false,
        bool includeComponents = false,
        bool includeTables = false,
        bool confirm = false)
    {
        string op = string.IsNullOrWhiteSpace(action) ? "status" : action.Trim().ToLowerInvariant();
        if (!SupportedActions.Contains(op, StringComparer.Ordinal))
            throw new ArgumentException($"不支持的 action \"{action}\"；支持 {string.Join("/", SupportedActions)}。");

        var status = ProbeEnvironment();
        if (op == "status")
            return BuildStatusPayload(status);

        if (op == "read")
        {
            string fullPath = ValidateExistingDocumentPath(path);
            if (!status.Available)
                return BuildUnavailableReadPayload(op, fullPath, status);
            string licenseKey = ReadLicenseKey()!;
            return RunOnSta(() => SwDmComBridge.Read(
                licenseKey, fullPath, configuration, includeReferences, includeComponents, includeTables, status));
        }

        if (op == "set_property")
        {
            int propTypeCode = ResolveCustomPropertyTypeCode(propertyType);
            ValidateWritePreconditions(op, path, propertyName, propertyValue, confirm, status);
            string fullPath = ValidateExistingDocumentPath(path);
            string licenseKey = ReadLicenseKey()!;
            return RunOnSta(() => SwDmComBridge.SetProperty(
                licenseKey, fullPath, configuration, propertyName!.Trim(), propertyValue!, propTypeCode, propertyType));
        }

        if (op == "delete_property")
        {
            ValidateWritePreconditions(op, path, propertyName, null, confirm, status);
            string fullPath = ValidateExistingDocumentPath(path);
            string licenseKey = ReadLicenseKey()!;
            return RunOnSta(() => SwDmComBridge.DeleteProperty(
                licenseKey, fullPath, configuration, propertyName!.Trim()));
        }

        // thumbnail
        string thumbDocPath = ValidateExistingDocumentPath(path);
        string thumbOutPath = ValidateThumbnailOutputPath(outputPath);
        EnsureRuntimeAvailableForMutation(op, status);
        string thumbKey = ReadLicenseKey()!;
        return RunOnSta(() => SwDmComBridge.ExportThumbnail(thumbKey, thumbDocPath, configuration, thumbOutPath));
    }

    static class SwDmComBridge
    {
        static void ReleaseAll(Stack<object> comObjects)
        {
            while (comObjects.Count > 0)
            {
                var obj = comObjects.Pop();
                if (Marshal.IsComObject(obj))
                {
                    try { Marshal.ReleaseComObject(obj); } catch { }
                }
            }
        }

        static T Track<T>(Stack<object> comObjects, T obj) where T : notnull
        {
            if (Marshal.IsComObject(obj)) comObjects.Push(obj);
            return obj;
        }

#if HAS_SWDM_INTEROP
        static (ISwDMApplication5 App, ISwDMDocument31 Doc) OpenDocument(
            Stack<object> comObjects,
            string licenseKey,
            string fullPath,
            bool readOnly,
            out SwDmDocumentOpenError openError)
        {
            var comType = Type.GetTypeFromProgID(ProgId)
                ?? throw new InvalidOperationException($"未注册 COM 类 {ProgId}。");
            var rawFactory = Activator.CreateInstance(comType)
                ?? throw new InvalidOperationException($"无法实例化 {ProgId}。");
            var factory = Track(comObjects, (ISwDMClassFactory)rawFactory);
            var dmAppObj = factory.GetApplication(licenseKey)
                ?? throw new InvalidOperationException($"ISwDMClassFactory.GetApplication 返回空对象。{MissingLicenseHint}");
            var dmApp = Track(comObjects, (ISwDMApplication5)dmAppObj);

            var docType = (SwDmDocumentType)ResolveDocumentTypeCode(fullPath);
            var dmDocObj = dmApp.GetDocument(fullPath, docType, readOnly, out openError);
            if (dmDocObj == null || openError != SwDmDocumentOpenError.swDmDocumentOpenErrorNone)
            {
                if (dmDocObj != null)
                {
                    try { dmDocObj.CloseDoc(); } catch { }
                    if (Marshal.IsComObject(dmDocObj))
                    {
                        try { Marshal.ReleaseComObject(dmDocObj); } catch { }
                    }
                }
                return (dmApp, null!);
            }
            var dmDoc = Track(comObjects, (ISwDMDocument31)dmDocObj);
            return (dmApp, dmDoc);
        }

        static object[] ReadDocumentCustomProperties(ISwDMDocument31 doc)
        {
            if (doc.GetCustomPropertyNames() is not Array names) return [];
            var list = new List<object>(names.Length);
            foreach (var rawName in names)
            {
                string? name = rawName as string;
                if (string.IsNullOrEmpty(name)) continue;
                string value = doc.GetCustomPropertyValues(name, out var propType, out string linkedTo) ?? "";
                list.Add(new
                {
                    name,
                    type = FormatCustomPropertyTypeName((int)propType),
                    typeCode = (int)propType,
                    value,
                    linkedTo = string.IsNullOrEmpty(linkedTo) ? null : linkedTo
                });
            }
            return list.ToArray();
        }

        static object[] ReadConfigurationCustomProperties(ISwDMConfiguration18 cfg)
        {
            if (cfg.GetCustomPropertyNames() is not Array names) return [];
            var list = new List<object>(names.Length);
            foreach (var rawName in names)
            {
                string? name = rawName as string;
                if (string.IsNullOrEmpty(name)) continue;
                string value = cfg.GetCustomPropertyValues(name, out var propType, out string linkedTo) ?? "";
                list.Add(new
                {
                    name,
                    type = FormatCustomPropertyTypeName((int)propType),
                    typeCode = (int)propType,
                    value,
                    linkedTo = string.IsNullOrEmpty(linkedTo) ? null : linkedTo
                });
            }
            return list.ToArray();
        }

        static object[] ReadCutList(Stack<object> comObjects, ISwDMDocument31 doc, ISwDMConfiguration18? cfg)
        {
            object? raw = null;
            try { raw = cfg?.GetCutListItems(); } catch { }
            if (raw is not Array { Length: > 0 })
            {
                try { raw = doc.GetCutListItems2(); } catch { }
            }
            if (raw is not Array arr) return [];

            var items = new List<object>(arr.Length);
            foreach (var elem in arr)
            {
                if (elem == null) continue;
                Track(comObjects, elem);
                if (elem is not ISwDMCutListItem cutBase) continue;
                var props = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (cutBase.GetCustomPropertyNames() is Array propNames)
                {
                    foreach (var pn in propNames)
                    {
                        if (pn is not string pName || string.IsNullOrEmpty(pName)) continue;
                        string val = elem is ISwDMCutListItem2 cut2
                            ? cut2.GetCustomPropertyValue2(pName, out var pType, out string linked)
                            : cutBase.GetCustomPropertyValue(pName, out pType, out linked);
                        props[pName] = new { value = val, type = FormatCustomPropertyTypeName((int)pType), linkedTo = string.IsNullOrEmpty(linked) ? null : linked };
                    }
                }
                items.Add(new
                {
                    name = cutBase.Name,
                    quantity = cutBase.Quantity,
                    cutListType = elem is ISwDMCutListItem4 cut4 ? cut4.CutlistType.ToString() : null,
                    properties = props
                });
            }
            return items.ToArray();
        }

        static object? ReadMassProperties(ISwDMConfiguration18? cfg)
        {
            if (cfg == null) return null;
            try
            {
                var raw = cfg.GetMassProperties(out var err);
                if (err != SwDmMassPropError.swDmMassPropErrorNone || raw is not double[] m || m.Length < 6)
                    return new { available = false, error = err.ToString() };
                return new
                {
                    available = true,
                    centerOfMassMm = new[] { m[0] * 1000.0, m[1] * 1000.0, m[2] * 1000.0 },
                    volumeMm3 = m[3] * 1e9,
                    surfaceAreaMm2 = m[4] * 1e6,
                    massKg = m[5],
                    massG = m[5] * 1000.0,
                    momentsOfInertiaKgM2 = m.Length >= 12 ? m[6..12] : null
                };
            }
            catch (COMException ex)
            {
                return new { available = false, error = ex.Message };
            }
        }

        static object[] ReadExternalReferences(Stack<object> comObjects, ISwDMApplication5 app, ISwDMDocument31 doc)
        {
            var searchOpt = Track(comObjects, app.GetSearchOptionObject());
            object? raw = doc.GetAllExternalReferences5(searchOpt, out object brokenObj, out object virtualObj, out _, out _);
            if (raw is not Array refs) return [];
            var broken = brokenObj as Array;
            var isVirt = virtualObj as Array;
            var list = new List<object>(refs.Length);
            for (int i = 0; i < refs.Length; i++)
            {
                list.Add(new
                {
                    path = refs.GetValue(i)?.ToString() ?? "",
                    broken = broken != null && i < broken.Length ? broken.GetValue(i) : null,
                    isVirtual = isVirt != null && i < isVirt.Length ? isVirt.GetValue(i) : null
                });
            }
            return list.ToArray();
        }

        static object[] ReadComponents(Stack<object> comObjects, ISwDMConfiguration18? cfg)
        {
            if (cfg == null) return [];
            if (cfg.GetComponents() is not Array raw) return [];
            var list = new List<object>(raw.Length);
            foreach (var elem in raw)
            {
                if (elem == null) continue;
                Track(comObjects, elem);
                if (elem is not ISwDMComponent12 comp) continue;
                list.Add(new
                {
                    name = comp.Name2,
                    path = comp.PathName,
                    configuration = comp.ConfigurationName,
                    documentType = comp.DocumentType.ToString(),
                    suppressed = comp.IsSuppressed(),
                    hidden = comp.IsHidden(),
                    envelope = comp.IsEnvelope(),
                    isVirtual = comp.IsVirtual,
                    excludeFromBom = comp.ExcludeFromBOM,
                    componentReference = comp.ComponentReference
                });
            }
            return list.ToArray();
        }

        static object[] ReadTables(Stack<object> comObjects, ISwDMDocument31 doc)
        {
            var results = new List<object>();
            foreach (var tableType in new[] { SwDmTableType.swDmTableTypeBOM, SwDmTableType.swDmTableTypeRevision })
            {
                if (doc.GetTableNames(tableType) is not Array names) continue;
                foreach (var rawName in names)
                {
                    if (rawName is not string tableName || string.IsNullOrEmpty(tableName)) continue;
                    var rawTable = doc.GetTable(tableName);
                    if (rawTable == null) continue;
                    var table = Track(comObjects, (ISwDMTable6)rawTable);
                    var rawCells = table.GetTableCellText(out var err, out int rowCount, out int colCount);
                    var rows = new List<string[]>();
                    if (err == SwDmTableError.SwDmTableErrorNone && rawCells is Array flat && rowCount > 0 && colCount > 0)
                    {
                        for (int r = 0; r < rowCount; r++)
                        {
                            var row = new string[colCount];
                            for (int c = 0; c < colCount; c++)
                            {
                                int idx = r * colCount + c;
                                row[c] = idx < flat.Length ? flat.GetValue(idx)?.ToString() ?? "" : "";
                            }
                            rows.Add(row);
                        }
                    }
                    results.Add(new
                    {
                        name = table.Name,
                        type = tableType.ToString(),
                        hidden = table.Hidden,
                        rowCount,
                        columnCount = colCount,
                        error = err == SwDmTableError.SwDmTableErrorNone ? null : err.ToString(),
                        rows
                    });
                }
            }
            return results.ToArray();
        }

        static ISwDMConfiguration18? ResolveConfiguration(
            Stack<object> comObjects,
            ISwDMDocument31 doc,
            string? requestedConfig,
            out string? activeConfigName,
            out string[] allConfigNames)
        {
            activeConfigName = null;
            allConfigNames = [];
            var rawMgr = doc.ConfigurationManager;
            if (rawMgr == null) return null;
            var mgr = Track(comObjects, (ISwDMConfigurationMgr2)rawMgr);
            try { activeConfigName = mgr.GetActiveConfigurationName(); } catch { }
            try
            {
                if (mgr.GetConfigurationNames() is Array cfgNames)
                    allConfigNames = cfgNames.Cast<object?>().Select(x => x?.ToString() ?? "").Where(s => s.Length > 0).ToArray();
            }
            catch { }

            string? targetName = !string.IsNullOrWhiteSpace(requestedConfig) ? requestedConfig.Trim() : activeConfigName;
            if (string.IsNullOrWhiteSpace(targetName)) return null;
            var rawCfg = mgr.GetConfigurationByName(targetName);
            if (rawCfg == null)
            {
                if (!string.IsNullOrWhiteSpace(requestedConfig))
                    throw new ArgumentException($"文档中不存在配置 \"{requestedConfig}\"。可用配置：{string.Join(", ", allConfigNames)}。");
                return null;
            }
            return Track(comObjects, (ISwDMConfiguration18)rawCfg);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object Read(
            string licenseKey,
            string fullPath,
            string? configuration,
            bool includeReferences,
            bool includeComponents,
            bool includeTables,
            SwDmEnvironmentStatus status)
        {
            var comObjects = new Stack<object>();
            ISwDMDocument31? doc = null;
            try
            {
                var (dmApp, opened) = OpenDocument(comObjects, licenseKey, fullPath, readOnly: true, out var openErr);
                if (openErr == SwDmDocumentOpenError.swDmDocumentOpenErrorNoLicense)
                    return BuildUnavailableReadPayload("read", fullPath, status, (int)openErr, MissingLicenseReason);
                if (openErr != SwDmDocumentOpenError.swDmDocumentOpenErrorNone || opened == null)
                    throw new InvalidOperationException($"SwDocumentMgr 打开文档失败：{openErr}（{(int)openErr}）。");

                doc = opened;
                var cfg = ResolveConfiguration(comObjects, doc, configuration, out var activeConfig, out var configNames);
                var docProps = ReadDocumentCustomProperties(doc);
                var cfgProps = cfg != null ? ReadConfigurationCustomProperties(cfg) : [];
                var massProperties = ReadMassProperties(cfg);
                var cutList = ReadCutList(comObjects, doc, cfg);
                var externalReferences = includeReferences ? ReadExternalReferences(comObjects, dmApp, doc) : null;
                var components = includeComponents ? ReadComponents(comObjects, cfg) : null;
                var tables = includeTables ? ReadTables(comObjects, doc) : null;

                return new
                {
                    action = "read",
                    available = true,
                    engine = "swdocumentmgr",
                    path = fullPath,
                    documentType = ((SwDmDocumentType)ResolveDocumentTypeCode(fullPath)).ToString(),
                    fileVersion = doc.GetVersion(),
                    latestSupportedFileVersion = dmApp.GetLatestSupportedFileVersion(),
                    summary = new
                    {
                        displayTitle = doc.GetDisplayTitleName(),
                        title = doc.Title,
                        subject = doc.Subject,
                        author = doc.Author,
                        keywords = doc.Keywords,
                        comments = doc.Comments,
                        creationDate = doc.CreationDate,
                        lastSavedBy = doc.LastSavedBy,
                        lastSavedDate = doc.LastSavedDate,
                        toolboxPart = doc.ToolboxPart.ToString()
                    },
                    activeConfiguration = activeConfig,
                    selectedConfiguration = cfg?.Name,
                    configurations = configNames,
                    customProperties = docProps,
                    configurationProperties = cfgProps,
                    massProperties,
                    cutList,
                    externalReferences,
                    components,
                    tables
                };
            }
            finally
            {
                if (doc != null)
                {
                    try { doc.CloseDoc(); } catch { }
                }
                ReleaseAll(comObjects);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object SetProperty(
            string licenseKey,
            string fullPath,
            string? configuration,
            string propertyName,
            string propertyValue,
            int propertyTypeCode,
            string propertyTypeLabel)
        {
            var comObjects = new Stack<object>();
            ISwDMDocument31? doc = null;
            try
            {
                var (_, opened) = OpenDocument(comObjects, licenseKey, fullPath, readOnly: false, out var openErr);
                if (openErr == SwDmDocumentOpenError.swDmDocumentOpenErrorNoLicense)
                    throw new InvalidOperationException($"SwDocumentMgr 授权无效或缺失（swDmDocumentOpenErrorNoLicense = {(int)openErr}）。{MissingLicenseHint}");
                if (openErr != SwDmDocumentOpenError.swDmDocumentOpenErrorNone || opened == null)
                    throw new InvalidOperationException($"SwDocumentMgr 以可写方式打开文档失败：{openErr}（{(int)openErr}）。");

                doc = opened;
                var dmType = (SwDmCustomInfoType)propertyTypeCode;
                bool existedBefore;
                string? targetConfigName = null;

                if (!string.IsNullOrWhiteSpace(configuration))
                {
                    var cfg = ResolveConfiguration(comObjects, doc, configuration, out _, out _)
                        ?? throw new ArgumentException($"未找到配置 \"{configuration}\"。");
                    targetConfigName = cfg.Name;
                    var existingNames = (cfg.GetCustomPropertyNames() as Array)?.Cast<object?>().Select(x => x?.ToString() ?? "").ToArray() ?? [];
                    existedBefore = existingNames.Contains(propertyName, StringComparer.OrdinalIgnoreCase);
                    bool ok = existedBefore
                        ? cfg.SetCustomProperty2(propertyName, propertyValue)
                        : cfg.AddCustomProperty(propertyName, dmType, propertyValue);
                    if (!ok)
                        throw new InvalidOperationException($"写入配置 \"{targetConfigName}\" 属性 \"{propertyName}\" 失败。");
                }
                else
                {
                    var existingNames = (doc.GetCustomPropertyNames() as Array)?.Cast<object?>().Select(x => x?.ToString() ?? "").ToArray() ?? [];
                    existedBefore = existingNames.Contains(propertyName, StringComparer.OrdinalIgnoreCase);
                    bool ok = existedBefore
                        ? doc.SetCustomProperty2(propertyName, propertyValue)
                        : doc.AddCustomProperty(propertyName, dmType, propertyValue);
                    if (!ok)
                        throw new InvalidOperationException($"写入文档属性 \"{propertyName}\" 失败。");
                }

                var saveErr = doc.Save();
                if (saveErr != SwDmDocumentSaveError.swDmDocumentSaveErrorNone)
                    throw new InvalidOperationException($"SwDocumentMgr.Save 失败：{saveErr}（{(int)saveErr}）。");

                return new
                {
                    action = "set_property",
                    engine = "swdocumentmgr",
                    path = fullPath,
                    configuration = targetConfigName,
                    propertyName,
                    propertyValue,
                    propertyType = propertyTypeLabel,
                    existedBefore,
                    saved = true
                };
            }
            finally
            {
                if (doc != null)
                {
                    try { doc.CloseDoc(); } catch { }
                }
                ReleaseAll(comObjects);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object DeleteProperty(
            string licenseKey,
            string fullPath,
            string? configuration,
            string propertyName)
        {
            var comObjects = new Stack<object>();
            ISwDMDocument31? doc = null;
            try
            {
                var (_, opened) = OpenDocument(comObjects, licenseKey, fullPath, readOnly: false, out var openErr);
                if (openErr == SwDmDocumentOpenError.swDmDocumentOpenErrorNoLicense)
                    throw new InvalidOperationException($"SwDocumentMgr 授权无效或缺失（swDmDocumentOpenErrorNoLicense = {(int)openErr}）。{MissingLicenseHint}");
                if (openErr != SwDmDocumentOpenError.swDmDocumentOpenErrorNone || opened == null)
                    throw new InvalidOperationException($"SwDocumentMgr 以可写方式打开文档失败：{openErr}（{(int)openErr}）。");

                doc = opened;
                string? targetConfigName = null;
                bool deleted;
                if (!string.IsNullOrWhiteSpace(configuration))
                {
                    var cfg = ResolveConfiguration(comObjects, doc, configuration, out _, out _)
                        ?? throw new ArgumentException($"未找到配置 \"{configuration}\"。");
                    targetConfigName = cfg.Name;
                    deleted = cfg.DeleteCustomProperty(propertyName);
                }
                else
                {
                    deleted = doc.DeleteCustomProperty(propertyName);
                }

                if (!deleted)
                    throw new InvalidOperationException($"未能删除属性 \"{propertyName}\"（属性可能不存在或不可编辑）。");

                var saveErr = doc.Save();
                if (saveErr != SwDmDocumentSaveError.swDmDocumentSaveErrorNone)
                    throw new InvalidOperationException($"SwDocumentMgr.Save 失败：{saveErr}（{(int)saveErr}）。");

                return new
                {
                    action = "delete_property",
                    engine = "swdocumentmgr",
                    path = fullPath,
                    configuration = targetConfigName,
                    propertyName,
                    deleted = true,
                    saved = true
                };
            }
            finally
            {
                if (doc != null)
                {
                    try { doc.CloseDoc(); } catch { }
                }
                ReleaseAll(comObjects);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object ExportThumbnail(
            string licenseKey,
            string fullPath,
            string? configuration,
            string outputPath)
        {
            var comObjects = new Stack<object>();
            ISwDMDocument31? doc = null;
            try
            {
                var (_, opened) = OpenDocument(comObjects, licenseKey, fullPath, readOnly: true, out var openErr);
                if (openErr == SwDmDocumentOpenError.swDmDocumentOpenErrorNoLicense)
                    throw new InvalidOperationException($"SwDocumentMgr 授权无效或缺失（swDmDocumentOpenErrorNoLicense = {(int)openErr}）。{MissingLicenseHint}");
                if (openErr != SwDmDocumentOpenError.swDmDocumentOpenErrorNone || opened == null)
                    throw new InvalidOperationException($"SwDocumentMgr 打开文档失败：{openErr}（{(int)openErr}）。");

                doc = opened;
                byte[]? pngBytes = null;
                string source = "";

                if (!string.IsNullOrWhiteSpace(configuration))
                {
                    var cfg = ResolveConfiguration(comObjects, doc, configuration, out _, out _)
                        ?? throw new ArgumentException($"未找到配置 \"{configuration}\"。");
                    if (cfg.GetPreviewPNGBitmapBytes(out var cfgPngErr) is byte[] cPng
                        && cfgPngErr == SwDmPreviewError.swDmPreviewErrorNone && cPng.Length > 8)
                    {
                        pngBytes = cPng;
                        source = "configuration_png";
                    }
                    else if (cfg.GetPreviewBitmapBytes(out var cfgBmpErr) is byte[] cBmp
                        && cfgBmpErr == SwDmPreviewError.swDmPreviewErrorNone && cBmp.Length > 14)
                    {
                        pngBytes = ConvertBitmapBytesToPng(cBmp);
                        source = "configuration_bmp_converted";
                    }
                }

                if (pngBytes == null && doc is ISwDMDocument11 doc11)
                {
                    if (doc11.GetPreviewPNGBitmapBytes(out var docPngErr) is byte[] dPng
                        && docPngErr == SwDmPreviewError.swDmPreviewErrorNone && dPng.Length > 8)
                    {
                        pngBytes = dPng;
                        source = "document_png";
                    }
                    else if (doc11.GetPreviewBitmapBytes(out var docBmpErr) is byte[] dBmp
                        && docBmpErr == SwDmPreviewError.swDmPreviewErrorNone && dBmp.Length > 14)
                    {
                        pngBytes = ConvertBitmapBytesToPng(dBmp);
                        source = "document_bmp_converted";
                    }
                }

                if (pngBytes == null || pngBytes.Length <= 8)
                    throw new InvalidOperationException("文档中未包含可用的预览缩略图数据。");

                using (var fs = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(pngBytes, 0, pngBytes.Length);
                }

                string sha256 = Convert.ToHexString(SHA256.HashData(pngBytes)).ToLowerInvariant();
                return new
                {
                    action = "thumbnail",
                    engine = "swdocumentmgr",
                    path = fullPath,
                    configuration,
                    outputPath,
                    source,
                    format = "png",
                    bytes = pngBytes.Length,
                    sha256
                };
            }
            finally
            {
                if (doc != null)
                {
                    try { doc.CloseDoc(); } catch { }
                }
                ReleaseAll(comObjects);
            }
        }

        static byte[] ConvertBitmapBytesToPng(byte[] bmpBytes)
        {
            using var input = new MemoryStream(bmpBytes);
            using var img = Image.FromStream(input);
            using var output = new MemoryStream();
            img.Save(output, ImageFormat.Png);
            return output.ToArray();
        }
#else
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object Read(string _, string fullPath, string? __, bool ___, bool ____, bool _____, SwDmEnvironmentStatus status) =>
            BuildUnavailableReadPayload("read", fullPath, status, reasonOverride: "swdocumentmgr_interop_missing");

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object SetProperty(string _, string __, string? ___, string ____, string _____, int ______, string _______) =>
            throw new InvalidOperationException("当前构建未包含 SolidWorks.Interop.swdocumentmgr 编译引用。");

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object DeleteProperty(string _, string __, string? ___, string ____) =>
            throw new InvalidOperationException("当前构建未包含 SolidWorks.Interop.swdocumentmgr 编译引用。");

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object ExportThumbnail(string _, string __, string? ___, string ____) =>
            throw new InvalidOperationException("当前构建未包含 SolidWorks.Interop.swdocumentmgr 编译引用。");
#endif
    }
#endif
}
