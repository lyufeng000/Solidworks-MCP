using Microsoft.Win32;
using System.Reflection;
using System.Runtime.Versioning;

namespace SolidworksMcp;

internal static class ReportOutput
{
    internal static bool SupportsAddIn(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".gabi" or ".xlsx";

    internal static void Validate(string path)
    {
        string name = Path.GetFileName(path);
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(Path.GetDirectoryName(path)) ||
            string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Path.GetExtension(name).ToLowerInvariant() is not (".json" or ".csv" or ".xlsx" or ".xml" or ".gabi" or ".docx" or ".md"))
            throw new ArgumentException("reportPath 需要已有父目录及有效报告扩展名（json/csv/xlsx/xml/gabi/docx/md）。");
        if (Path.Exists(path)) throw new ArgumentException($"报告目标已存在，拒绝覆盖 {path}");
    }

    internal static void Publish(string target, Action<string> generate)
    {
        Validate(target);
        string folder = Path.Combine(Path.GetDirectoryName(target)!, ".sw-report-" + Guid.NewGuid().ToString("N"));
        string temp = Path.Combine(folder, "report" + Path.GetExtension(target).ToLowerInvariant());
        Directory.CreateDirectory(folder);
        try
        {
            generate(temp);
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0 || Directory.GetFileSystemEntries(folder).Length != 1)
                throw new IOException("引擎生成的报告数量、文件名或格式与请求不符。");
            if (Path.GetExtension(temp) is ".docx" or ".xlsx")
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(temp);
                if (zip.GetEntry(temp.EndsWith(".docx", StringComparison.Ordinal) ? "word/document.xml" : "xl/workbook.xml") == null)
                    throw new InvalidDataException("报告缺少必需的 Office XML 部件。");
            }
            File.Move(temp, target, overwrite: false);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

internal static class ComArrayPacking
{
    internal static object Pack(Array array, Func<object?, object?> pack, Func<string> register)
    {
        var items = array.Cast<object?>().Take(200).Select(pack).ToArray();
        if (array.Length <= 200) return items;
        return new { array = register(), count = array.Length, items, truncated = true };
    }
}

public enum SessionAccessLevel
{
    Diagnostic,
    ReadOnlyTarget,
    Interactive,
    ProcessRelease
}

internal enum SessionDecisionKind
{
    Allow,
    PauseExternalActive,
    DenyUnauthorizedDocument,
    DenyProcessRelease
}

internal sealed class SessionSafetyException(string message, string code = "SW_INTERACTIVE_SESSION_REQUIRED")
    : InvalidOperationException(message)
{
    internal string Code { get; } = code;
}

internal static class InteractiveSessionPolicy
{
    internal const string Paused = "SW_SESSION_PAUSED";
    internal const string Hidden = "禁止使用隐藏的 SOLIDWORKS 实例。请在当前交互式默认桌面使用可见、不透明的主窗口。";

    internal static bool DefaultDesktop(string? station, string? thread, string? input) =>
        string.Equals(station, "WinSta0", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(thread, "Default", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(input, "Default", StringComparison.OrdinalIgnoreCase);

    internal static bool UsableWindow(bool visible, bool cloaked, bool opaque, bool minimized, bool onScreen) =>
        visible && !cloaked && opaque && (minimized || onScreen);

    internal static bool IsUnexpected(string id, HashSet<string> baseline, HashSet<string> created, HashSet<string> opened) =>
        !baseline.Contains(id) && !created.Contains(id) && !opened.Contains(id);

    internal static SessionDecisionKind EvaluateAccess(
        SessionAccessLevel access,
        bool hasUnexpectedDocuments,
        bool externalDocumentEverObserved,
        bool activeDocumentIsUnexpected,
        bool targetDocumentAuthorized = true) =>
        access switch
        {
            SessionAccessLevel.ProcessRelease =>
                hasUnexpectedDocuments || externalDocumentEverObserved
                    ? SessionDecisionKind.DenyProcessRelease
                    : SessionDecisionKind.Allow,
            SessionAccessLevel.Diagnostic => SessionDecisionKind.Allow,
            SessionAccessLevel.ReadOnlyTarget =>
                targetDocumentAuthorized
                    ? SessionDecisionKind.Allow
                    : SessionDecisionKind.DenyUnauthorizedDocument,
            SessionAccessLevel.Interactive =>
                !targetDocumentAuthorized ? SessionDecisionKind.DenyUnauthorizedDocument :
                activeDocumentIsUnexpected ? SessionDecisionKind.PauseExternalActive :
                SessionDecisionKind.Allow,
            _ => SessionDecisionKind.PauseExternalActive
        };
}

internal static class ApiInvocationPolicy
{
    internal const string Reason = "该成员涉及文件、插件、脚本、会话或界面控制，禁止通过 sw_api_invoke 调用。";

    static bool ControlsWindow(string api, string member)
    {
        if (member.StartsWith("set_", StringComparison.Ordinal)) member = member[4..];
        bool application = api is "ISldWorks" or "ISldHotfix" or "SldWorks";
        if (application && member is "Visible" or "UserControl" or "UserControlBackground" or "DocumentVisible"
            or "ArrangeWindows" or "CreateNewWindow") return true;
        if ((application || api == "IModelView") && member is "FrameLeft" or "FrameTop" or "FrameWidth"
            or "FrameHeight" or "FrameState") return true;
        if (api == "IFrame" && member is "KeepInvisible" or "ShowModelWindow") return true;
        if (api == "IModelWindow" && member == "Activate") return true;
        if (api is "IModelDoc2" or "IModelDoc" && member == "Visible") return true;
        // Raw open/new/activate bypass document visibility, ownership and CAM checks.
        if (!application) return false;
        if (member.StartsWith('I')) member = member[1..];
        return member.StartsWith("OpenDoc", StringComparison.Ordinal) ||
            member.StartsWith("NewDocument", StringComparison.Ordinal) ||
            member.StartsWith("ActivateDoc", StringComparison.Ordinal) ||
            member.StartsWith("NewDrawing", StringComparison.Ordinal) ||
            member.StartsWith("LoadFile", StringComparison.Ordinal) ||
            member is "NewPart" or "NewAssembly";
    }

    // Interop names are matched exactly, just like ApiCatalog.Interface and reflection.
    internal static bool Blocked(string interfaceName, string member, string? operation = null) =>
        (operation != "get" && ControlsWindow(interfaceName, member)) ||
        interfaceName is "IMouse" or "IJournalManager" or "ICommandManager" or "ICommandGroup" or "ITaskpaneView" ||
        interfaceName.StartsWith("IPropertyManagerPage", StringComparison.Ordinal) ||
        interfaceName is "ISldWorks" or "ISldHotfix" && member is
            "Command" or "JournalManager" or "RunJournalCmd" or "RunAttachedMacro" or "SetMouseDragMode"
            or "DragToolbarButton" or "DragToolbarButtonFromCommandID" or "AddToolbarCommand" or "AddToolbarCommand2"
            or "GetCommandManager" or "ShowThirdPartyPopupMenu" or "GetOpenFileName" or "GetOpenFileName2"
            or "ActivateTaskPane" or "CreatePMPage" or "CreatePropertyManagerPage" ||
        interfaceName == "IModelView" && member == "GetMouse" ||
        member is "ToolsMacro" or "RunXMLCommand" ||
        member.StartsWith("Save", StringComparison.Ordinal) ||
        member is "CloseDoc" or "QuitDoc" or "CloseAllDocuments" or "ExitApp" or "RunMacro" or "RunMacro2" or "RunCommand" ||
        member is "LoadAddIn" or "UnloadAddIn" or "CopyDocument" or "MoveDocument" or "ReplaceReferencedDocument"
            or "CloseAndReopen" or "CloseAndReopen2" or "SendMsgToUser" or "SendMsgToUser2"
            or "CallBack" or "RecordLine" or "RecordLineCSharp" or "RecordLineVBnet";

    internal static bool IsSafeReadOnlyCall(string interfaceName, string member, string? operation)
    {
        if (Blocked(interfaceName, member, operation)) return false;
        if (string.Equals(operation, "get", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(operation, "call", StringComparison.OrdinalIgnoreCase)) return false;

        return (interfaceName, member) switch
        {
            ("IModelDocExtension", "CreateMassProperty" or "CreateMassProperty2" or "GetMassProperties" or "GetMassProperties2"
                or "GetPersistReferenceCount3" or "GetPersistReference3" or "GetObjectByPersistReference3" or "get_CustomPropertyManager") => true,
            ("IMassProperty" or "IMassProperty2", "GetMomentOfInertia" or "Recalculate") => true,
            ("IModelDoc2", "GetTitle" or "GetPathName" or "GetType" or "GetSaveFlag" or "IsOpenedReadOnly"
                or "GetConfigurationNames" or "GetConfigurationCount" or "GetConfigurationByName" or "GetActiveConfiguration"
                or "GetCustomInfoNames" or "GetCustomInfoValue" or "GetSummaryInfo" or "FirstFeature" or "GetFeatureCount"
                or "GetBox" or "GetMaterialPropertyName2") => true,
            ("IAssemblyDoc", "GetComponents" or "GetComponentCount" or "GetComponentByName" or "GetBox") => true,
            ("IPartDoc", "GetBodies2" or "GetMaterialPropertyName2" or "GetPartBox") => true,
            ("IComponent2", "GetModelDoc2" or "GetChildren" or "GetPathName" or "GetSuppression2" or "IsSuppressed"
                or "IsFixed" or "GetConstrainedStatus" or "GetBox" or "GetBodies3" or "GetBody"
                or "GetCorrespondingEntity" or "GetCorresponding" or "GetSelectByIDString") => true,
            ("ICustomPropertyManager", "GetNames" or "GetAll3" or "Get6" or "Get5" or "Get4") => true,
            ("IConfiguration", "GetChildren" or "GetParent" or "GetRootComponent3" or "GetParameters") => true,
            ("IBody2", "GetMassProperties" or "GetBodyBox" or "GetExtremePoint" or "GetFaces" or "GetEdges"
                or "GetVertices" or "GetFaceCount" or "GetEdgeCount" or "GetType" or "IsSheetBody" or "IsTemporaryBody") => true,
            ("IFace2", "GetArea" or "GetBox" or "GetSurface" or "GetEdges" or "GetEdgeCount" or "GetLoops") => true,
            ("IEdge", "GetCurve" or "GetCurveParams3" or "GetStartVertex" or "GetEndVertex" or "GetTwoAdjacentFaces2") => true,
            ("IVertex", "GetPoint") => true,
            ("ISurface", "Evaluate" or "EvaluateAtPoint" or "GetClosestPointOn" or "FindMinimumRadius" or "IsPlane" or "IsCylinder" or "IsSphere" or "IsCone" or "IsTorus") => true,
            ("ICurve", "Evaluate2" or "GetEndParams" or "GetClosestPointOn" or "GetLength3" or "IsCircle" or "IsLine" or "IsEllipse" or "IsBcurve") => true,
            _ => false
        };
    }
}

internal enum BridgeRegistrationAction
{
    CreateNew,
    ReuseExisting,
    MigrateOwnedShadow,
    Reject
}

internal static class BridgeRegistrationPolicy
{
    const string UnifiedBridgeClsid = "{9F4E2C81-6A73-4D15-B8E4-3C9A1F7D5E26}";
    const string UnifiedBridgeClass = "SolidworksMcp.Bridge.BridgeAddin";

    internal static bool TryCodeBaseLocalPath(string? codeBase, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(codeBase)) return false;
        if (!Uri.TryCreate(codeBase, UriKind.Absolute, out var uri) || !uri.IsFile) return false;
        try
        {
            string local = uri.LocalPath;
            if (!Path.IsPathFullyQualified(local)) return false;
            fullPath = Path.GetFullPath(local);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool SameCodeBase(string? left, string? right) =>
        TryCodeBaseLocalPath(left, out var leftPath) &&
        TryCodeBaseLocalPath(right, out var rightPath) &&
        string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);

    internal static bool IsOwnedShadowCodeBase(string? codeBase, string shadowRoot)
    {
        if (string.IsNullOrWhiteSpace(shadowRoot) || !TryCodeBaseLocalPath(codeBase, out var fullPath))
            return false;
        string root = Path.GetFullPath(shadowRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? shaDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(shaDir)) return false;
        string? parent = Path.GetDirectoryName(shaDir);
        if (!string.Equals(parent?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase))
            return false;
        string sha8 = Path.GetFileName(shaDir);
        if (sha8.Length != 8 || !sha8.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            return false;
        string expectedName = $"SolidworksMcp.BridgeAddin.{sha8}.dll";
        return string.Equals(Path.GetFileName(fullPath), expectedName, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsOwnedCompanionCodeBase(string? codeBase, string expectedDllPath) =>
        !string.IsNullOrWhiteSpace(expectedDllPath) &&
        TryCodeBaseLocalPath(codeBase, out var actual) &&
        string.Equals(actual, Path.GetFullPath(expectedDllPath), StringComparison.OrdinalIgnoreCase);

    internal static bool VerifiedShadow(string? codeBase, string root, string expectedAssembly)
    {
        if (!IsOwnedShadowCodeBase(codeBase, root) || !TryCodeBaseLocalPath(codeBase, out var file)) return false;
        try
        {
            var folder = Path.GetDirectoryName(file)!;
            if (!File.Exists(file) || new[] { root, folder, file }.Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)))
                return false;
            return BridgeAddinHost.ComputeFileSha256Hex(file).StartsWith(Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase)
                && AssemblyName.GetAssemblyName(file).FullName == expectedAssembly;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Legacy registrations have no ownership stamp. A matching location alone is
    // insufficient. Refuse additional values, categories or side-by-side versions.
    [SupportedOSPlatform("windows")]
    internal static bool MatchesLayout(RegistryKey? cls, RegistryKey? prog, string id, string progId,
        string className, string threading, string assembly, string codeBase)
    {
        if (cls == null || prog == null) return false;
        var owner = cls.GetValue("SolidworksMcpOwner");
        if (owner != null && !Guid.TryParseExact(owner as string, "N", out _)) return false;
        var source = cls.GetValue("SolidworksMcpSource");
        if (source != null && (owner == null || source is not string path || !Path.IsPathFullyQualified(path)))
            return false;
        if (!Equals(source, prog.GetValue("SolidworksMcpSource"))) return false;
        int count = 1 + (owner == null ? 0 : 1) + (source == null ? 0 : 1);
        if (!Equals(owner, prog.GetValue("SolidworksMcpOwner")) ||
            cls.ValueCount != count || prog.ValueCount != count || cls.SubKeyCount != 3 || prog.SubKeyCount != 1 ||
            cls.GetValue("") as string != progId || prog.GetValue("") as string != progId) return false;
        using var progClass = prog.OpenSubKey("CLSID");
        using var clsProg = cls.OpenSubKey("ProgId");
        using var categories = cls.OpenSubKey("Implemented Categories");
        using var category = categories?.OpenSubKey("{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}");
        using var server = cls.OpenSubKey("InprocServer32");
        using var version = server?.OpenSubKey("1.0.0.0");
        if (progClass is not { SubKeyCount: 0, ValueCount: 1 } || clsProg is not { SubKeyCount: 0, ValueCount: 1 } ||
            !string.Equals(progClass.GetValue("") as string, id, StringComparison.OrdinalIgnoreCase) ||
            clsProg.GetValue("") as string != progId || categories is not { SubKeyCount: 1, ValueCount: 0 } ||
            category is not { SubKeyCount: 0, ValueCount: 0 } || server is not { SubKeyCount: 1, ValueCount: 6 } ||
            version is not { SubKeyCount: 0, ValueCount: 4 } || server.GetValue("") as string != "mscoree.dll" ||
            server.GetValue("ThreadingModel") as string != threading) return false;
        return new[] { server, version }.All(k => k.GetValue("Class") as string == className &&
            k.GetValue("Assembly") as string == assembly && k.GetValue("RuntimeVersion") as string == "v4.0.30319" &&
            SameCodeBase(k.GetValue("CodeBase") as string, codeBase));
    }

    [SupportedOSPlatform("windows")]
    internal static void Migrate(RegistryKey cls, RegistryKey prog, string oldCode, string newCode,
        string expectedAssembly, string shadowRoot, string owner, string source)
    {
        if (!MatchesLayout(cls, prog, UnifiedBridgeClsid, BridgeAddinHost.BridgeProgId, UnifiedBridgeClass,
                "Apartment", expectedAssembly, oldCode) || !VerifiedShadow(oldCode, shadowRoot, expectedAssembly) ||
            !VerifiedShadow(newCode, shadowRoot, expectedAssembly))
            throw new InvalidOperationException("无法核实旧桥接注册、程序集或影子文件摘要，已保留现有配置。");

        // Open all writable keys before the first change. Never delete either tree during migration.
        using var server = cls.OpenSubKey("InprocServer32", true) ?? throw new IOException("无法打开桥接注册。");
        using var version = server.OpenSubKey("1.0.0.0", true) ?? throw new IOException("无法打开桥接版本注册。");
        var updates = new[] { (server, "CodeBase", newCode), (version, "CodeBase", newCode),
            (cls, "SolidworksMcpOwner", owner), (prog, "SolidworksMcpOwner", owner),
            (cls, "SolidworksMcpSource", source), (prog, "SolidworksMcpSource", source) };
        var previous = updates.Select(u => u.Item1.GetValue(u.Item2) as string).ToArray();
        int written = 0;
        try
        {
            foreach (var (key, name, value) in updates)
            {
                key.SetValue(name, value);
                written++;
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            while (written > 0)
            {
                var (key, name, value) = updates[--written];
                try
                {
                    if (key.GetValue(name) as string != value) continue;
                    if (previous[written] is string original) key.SetValue(name, original);
                    else key.DeleteValue(name, false);
                }
                catch (Exception rollback) { errors.Add(rollback); }
            }
            if (errors.Count > 1) throw new AggregateException("桥接迁移失败，部分注册项无法恢复。", errors);
            throw;
        }
    }

    internal static BridgeRegistrationAction DecideUnifiedRegistration(
        bool classExists,
        bool progExists,
        string? existingClassName,
        string? existingProgClsid,
        string? existingCodeBase,
        string targetCodeBase,
        string shadowRoot,
        bool otherSwRunning)
    {
        if (!classExists && !progExists) return BridgeRegistrationAction.CreateNew;
        if (!classExists || !progExists) return BridgeRegistrationAction.Reject;
        if (!string.Equals(existingClassName, UnifiedBridgeClass, StringComparison.Ordinal) ||
            !string.Equals(existingProgClsid, UnifiedBridgeClsid, StringComparison.OrdinalIgnoreCase))
            return BridgeRegistrationAction.Reject;
        if (SameCodeBase(existingCodeBase, targetCodeBase))
            return BridgeRegistrationAction.ReuseExisting;
        if (!otherSwRunning && IsOwnedShadowCodeBase(existingCodeBase, shadowRoot))
            return BridgeRegistrationAction.MigrateOwnedShadow;
        return BridgeRegistrationAction.Reject;
    }
}
