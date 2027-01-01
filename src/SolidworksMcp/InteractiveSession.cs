using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // Only top-level working documents count. Assemblies may load hundreds of
    // component models in memory without opening any corresponding user windows.
    readonly HashSet<string> baselineDocuments = new();
    readonly Dictionary<string, AuthorizedDocumentRecord> authorizedIdentities = new();
    nint connectedFrame;
    volatile bool sessionPaused;
    volatile bool externalDocumentObserved;
    volatile SessionObservationSnapshot? lastSessionObservation;

    internal sealed record AuthorizedDocumentRecord(
        string Document,
        string Title,
        string NormalizedPath,
        string? Configuration,
        bool ReadOnly);

    internal sealed record ObservedDocumentSummary(
        string? Document,
        string Title,
        string Path,
        bool Active,
        bool Dirty,
        bool ReadOnly,
        string? Configuration);

    internal sealed record SessionObservationSnapshot(
        DateTimeOffset CheckedUtc,
        bool AutomationPaused,
        string? PauseReason,
        string? ActiveDocumentTitle,
        bool? ActiveDocumentAuthorized,
        ObservedDocumentSummary[] AuthorizedDocuments,
        ObservedDocumentSummary[] UnexpectedDocuments);

    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { internal uint Size, Tick; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);

    static uint? LastInputTick()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref info) ? info.Tick : null;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder name, uint length, out uint needed);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);

    static string? DesktopObjectName(nint obj)
    {
        const int UoiName = 2;
        var name = new StringBuilder(256);
        return obj != 0 && GetUserObjectInformation(obj, UoiName, name, (uint)name.Capacity * 2, out _)
            ? name.ToString() : null;
    }

    static void RequireInteractiveDesktop()
    {
        const uint DesktopReadObjects = 1;
        nint input = OpenInputDesktop(0, false, DesktopReadObjects);
        try
        {
            if (!System.Environment.UserInteractive || !InteractiveSessionPolicy.DefaultDesktop(
                DesktopObjectName(GetProcessWindowStation()), DesktopObjectName(GetThreadDesktop(GetCurrentThreadId())),
                DesktopObjectName(input)))
                throw new SessionSafetyException("无法确认当前交互式默认桌面 WinSta0\\Default，拒绝在独立、锁定或不可访问的桌面操作 SOLIDWORKS。");
        }
        finally { if (input != 0) CloseDesktop(input); }
    }

    // Read-only Win32 checks. Never change visibility, opacity, focus, desktop or window placement.
    static bool UsableFrame(nint hwnd, int pid)
    {
        const int ExStyle = -20, Layered = 0x80000, ToolWindow = 0x80;
        const uint Cloaked = 14, Alpha = 2;
        if (hwnd == 0 || !IsWindowVisible(hwnd)) return false;
        uint threadId = GetWindowThreadProcessId(hwnd, out uint owner);
        if (threadId == 0 || owner != pid ||
            !string.Equals(DesktopObjectName(GetThreadDesktop(threadId)), "Default", StringComparison.OrdinalIgnoreCase))
            return false;
        var style = GetWindowLongPtrW(hwnd, ExStyle);
        if ((style == 0 && Marshal.GetLastPInvokeError() != 0) || (style & ToolWindow) != 0 ||
            DwmGetWindowAttribute(hwnd, Cloaked, out uint cloaked, sizeof(uint)) != 0) return false;
        bool opaque = (style & Layered) == 0 ||
            (GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags) && flags == Alpha && alpha == 255);
        return InteractiveSessionPolicy.UsableWindow(true, cloaked != 0, opaque,
            IsIconic(hwnd), MonitorFromWindow(hwnd, 0) != 0);
    }

    static IFrame RequireFrame(ISldWorks sw, int pid, nint expected = 0)
    {
        RequireInteractiveDesktop();
        if (expected != 0 && !UsableFrame(expected, pid))
            throw new SessionSafetyException($"PID={pid} 的原主窗口不再可用。{InteractiveSessionPolicy.Hidden}");
        if (sw.GetProcessID() != pid || !sw.Visible)
            throw new SessionSafetyException($"无法确认 PID={pid} 的主窗口可见。{InteractiveSessionPolicy.Hidden}");
        var frame = sw.IFrameObject();
        nint hwnd = (nint)(frame?.GetHWndx64() ?? 0);
        if (frame == null || frame.KeepInvisible || (expected != 0 && hwnd != expected) || !UsableFrame(hwnd, pid))
            throw new SessionSafetyException($"无法确认 PID={pid} 的窗口归属、位置或不透明度。{InteractiveSessionPolicy.Hidden}");
        // A previous client can leave per-type invisibility behind even after
        // showing its main window. Explorer double-clicks would still disappear.
        if (!sw.GetDocumentVisible(1) || !sw.GetDocumentVisible(2) || !sw.GetDocumentVisible(3))
            throw new SessionSafetyException($"PID={pid} 会隐藏零件、装配或工程图，拒绝接管。不自动修改实例设置。");
        return frame;
    }

    static IModelDoc2[] WorkingDocuments(ISldWorks sw, IFrame frame)
    {
        if (sw.GetDocumentCount() == 0) return [];
        var docs = new List<IModelDoc2>();
        var windows = Items(frame.ModelWindows);
        if (windows.Length != frame.GetModelWindowCount())
            throw new SessionSafetyException("工作窗口列表正在变化，无法确认文档归属。");
        foreach (var window in windows.Cast<IModelWindow>())
        {
            var doc = window.ModelDoc ?? throw new SessionSafetyException("无法确认工作文档的归属。");
            RequireVisibleDocument(doc);
            docs.Add(doc);
        }
        if (sw.ActiveDoc is IModelDoc2 active)
        {
            RequireVisibleDocument(active);
            if (!docs.Any(doc => Same(doc, active))) docs.Add(active);
        }
        if (docs.Count == 0)
            throw new SessionSafetyException("检测到已加载文档但没有可见的工作文档，已停止操作。");
        return docs.ToArray();
    }

    static void RequireVisibleDocument(IModelDoc2 doc)
    {
        if (!doc.Visible) throw new SessionSafetyException("目标工作文档不可见，已停止操作。不会强制显示或关闭该文档。");
    }

    static string NormalizeDocPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path); }
        catch { return path.Trim(); }
    }

    static string? TryReadConfigurationName(IModelDoc2 doc)
    {
        try { return doc.ConfigurationManager?.ActiveConfiguration?.Name; }
        catch { return null; }
    }

    static bool TryReadDocReadOnly(IModelDoc2 doc)
    {
        try { return doc.IsOpenedReadOnly(); }
        catch { return false; }
    }

    static bool TryReadDocDirty(IModelDoc2 doc)
    {
        try { return doc.GetSaveFlag(); }
        catch { return false; }
    }

    void TrackAuthorizedDocument(IModelDoc2 doc, string docId)
    {
        authorizedIdentities[docId] = new AuthorizedDocumentRecord(
            docId,
            doc.GetTitle() ?? "",
            NormalizeDocPath(doc.GetPathName()),
            TryReadConfigurationName(doc),
            TryReadDocReadOnly(doc));
    }

    bool IsAuthorizedTopLevelId(string docId) =>
        !InteractiveSessionPolicy.IsUnexpected(docId, baselineDocuments, ownedDocuments, sessionOpenedDocuments);

    static bool DocumentReferencesTarget(IModelDoc2 container, IModelDoc2 target, string targetNormalizedPath)
    {
        if (Same(container, target)) return true;
        try
        {
            if (container is IAssemblyDoc asm)
            {
                foreach (var comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
                {
                    if (comp.GetModelDoc2() is IModelDoc2 compDoc && Same(compDoc, target)) return true;
                    if (!string.IsNullOrEmpty(targetNormalizedPath) &&
                        string.Equals(NormalizeDocPath(comp.GetPathName()), targetNormalizedPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            else if (container is IDrawingDoc drw)
            {
                foreach (var view in SheetViews(drw))
                {
                    var refDoc = view.ReferencedDocument;
                    if (refDoc != null && Same(refDoc, target)) return true;
                    if (!string.IsNullOrEmpty(targetNormalizedPath) &&
                        string.Equals(NormalizeDocPath(view.GetReferencedModelName()), targetNormalizedPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (refDoc is IAssemblyDoc && DocumentReferencesTarget(refDoc, target, targetNormalizedPath))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    bool IsAuthorizedDocument(string docId, IModelDoc2 doc, IModelDoc2[]? workingDocs = null, bool allowReferencedComponent = true)
    {
        if (IsAuthorizedTopLevelId(docId)) return true;
        workingDocs ??= TryGetWorkingDocuments();
        // A top-level working window outside the authorized sets is always foreign.
        if (workingDocs.Any(w => Same(w, doc))) return false;
        if (!allowReferencedComponent) return false;
        string targetPath = NormalizeDocPath(doc.GetPathName());
        foreach (var top in workingDocs)
        {
            if (!IsAuthorizedTopLevelId(Ref(top))) continue;
            if (DocumentReferencesTarget(top, doc, targetPath)) return true;
        }
        return false;
    }

    IModelDoc2[] TryGetWorkingDocuments()
    {
        if (app == null) return [];
        try
        {
            var frame = app.IFrameObject();
            return frame == null ? [] : WorkingDocuments(app, frame);
        }
        catch { return []; }
    }

    internal string[] FindSharedDirtyComponentsWithUnexpected(IModelDoc2 targetDoc)
    {
        if (targetDoc is not IAssemblyDoc asm) return [];
        var workingDocs = TryGetWorkingDocuments();
        var unexpected = workingDocs.Where(d => !IsAuthorizedTopLevelId(Ref(d))).ToArray();
        if (unexpected.Length == 0) return [];
        var dirtyShared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var comp in Items(asm.GetComponents(false)).OfType<IComponent2>())
        {
            IModelDoc2? compDoc = null;
            try { compDoc = comp.GetModelDoc2() as IModelDoc2; } catch { }
            if (compDoc == null || !TryReadDocDirty(compDoc)) continue;
            string compPath = NormalizeDocPath(compDoc.GetPathName());
            foreach (var foreign in unexpected)
            {
                if (Same(foreign, compDoc) || DocumentReferencesTarget(foreign, compDoc, compPath))
                {
                    dirtyShared.Add(compDoc.GetTitle() ?? comp.Name2 ?? compPath);
                    break;
                }
            }
        }
        return dirtyShared.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    ObservedDocumentSummary SummarizeObservedDocument(IModelDoc2 doc, IModelDoc2? activeDoc, bool authorized) =>
        new(
            authorized ? Ref(doc) : null,
            doc.GetTitle() ?? "",
            doc.GetPathName() ?? "",
            activeDoc != null && Same(doc, activeDoc),
            TryReadDocDirty(doc),
            TryReadDocReadOnly(doc),
            TryReadConfigurationName(doc));

    SessionSafetyException PauseForExternalActive(string? activeTitle)
    {
        sessionPaused = true;
        externalDocumentObserved = true;
        DetachLaunch("userTakeover");
        string label = string.IsNullOrWhiteSpace(activeTitle) ? "任务外文档" : $"任务外文档 \"{activeTitle}\"";
        return new SessionSafetyException(
            $"PID={connectedProcessId} 当前活动窗口为{label}，为避免抢占焦点，变更或激活操作已暂停。对已授权文档的只读查询与 sw_documents 诊断不受影响；切回已授权文档后可自动继续，或指定 processId 和 targetDocument 显式授权。",
            InteractiveSessionPolicy.Paused);
    }

    SessionSafetyException DenyUnauthorizedDocument(string? title)
    {
        externalDocumentObserved = true;
        DetachLaunch("userTakeover");
        string label = string.IsNullOrWhiteSpace(title) ? "目标文档" : $"目标文档 \"{title}\"";
        return new SessionSafetyException(
            $"PID={connectedProcessId} 的{label}不在当前会话授权范围内，拒绝操作任务外文档。保留文档和进程，如需操作请指定 processId 和 targetDocument 显式授权。",
            InteractiveSessionPolicy.Paused);
    }

    SessionSafetyException DenyProcessReleaseForExternal()
    {
        externalDocumentObserved = true;
        DetachLaunch("userTakeover");
        return new SessionSafetyException(
            $"PID={connectedProcessId} 会话中出现过任务外文档，保留文档和进程，拒绝自动退出。",
            InteractiveSessionPolicy.Paused);
    }

    void VerifyCurrentSession(IModelDoc2? temporary) =>
        VerifyCurrentSession(SessionAccessLevel.Interactive, null, temporary);

    void VerifyCurrentSession(
        SessionAccessLevel access = SessionAccessLevel.Interactive,
        string? targetDocument = null,
        IModelDoc2? temporary = null)
    {
        try
        {
            var frame = RequireFrame(App, connectedProcessId, connectedFrame);
            var workingDocs = WorkingDocuments(App, frame);
            var activeDoc = App.ActiveDoc as IModelDoc2;
            var authorizedDocs = new List<IModelDoc2>();
            var unexpectedDocs = new List<IModelDoc2>();
            foreach (var doc in workingDocs)
            {
                if (Same(temporary, doc)) continue;
                var id = Ref(doc);
                if (IsAuthorizedTopLevelId(id)) authorizedDocs.Add(doc);
                else unexpectedDocs.Add(doc);
            }

            if (unexpectedDocs.Count > 0)
            {
                externalDocumentObserved = true;
                DetachLaunch("userTakeover");
            }

            bool activeIsUnexpected = activeDoc != null &&
                !Same(temporary, activeDoc) &&
                InteractiveSessionPolicy.IsUnexpected(Ref(activeDoc), baselineDocuments, ownedDocuments, sessionOpenedDocuments);
            string? activeTitle = activeDoc?.GetTitle();
            string? pauseReason = activeIsUnexpected
                ? $"当前活动窗口为任务外文档 \"{activeTitle}\"，仅暂停变更与激活操作；切回已授权文档后自动恢复，只读查询已授权文档不受阻断。"
                : null;

            sessionPaused = activeIsUnexpected;
            lastSessionObservation = new SessionObservationSnapshot(
                DateTimeOffset.UtcNow,
                activeIsUnexpected,
                pauseReason,
                activeTitle,
                activeDoc == null ? null : !activeIsUnexpected,
                authorizedDocs.Select(d => SummarizeObservedDocument(d, activeDoc, true)).ToArray(),
                unexpectedDocs.Select(d => SummarizeObservedDocument(d, activeDoc, false)).ToArray());

            bool targetAuthorized = true;
            string? targetTitle = null;
            if (!string.IsNullOrWhiteSpace(targetDocument) &&
                !string.Equals(targetDocument, "session", StringComparison.OrdinalIgnoreCase) &&
                objects.TryGetValue(targetDocument, out var rawTarget) &&
                rawTarget is IModelDoc2 targetDoc)
            {
                if (!Items(App.GetDocuments()).Any(o => Same(o, targetDoc)))
                {
                    ForgetDocumentHandles(targetDocument);
                    throw new InvalidOperationException("文档已关闭，句柄失效。");
                }
                targetTitle = targetDoc.GetTitle();
                bool allowReferenced = access == SessionAccessLevel.ReadOnlyTarget;
                targetAuthorized = IsAuthorizedDocument(targetDocument, targetDoc, workingDocs, allowReferenced);
            }

            var decision = InteractiveSessionPolicy.EvaluateAccess(
                access,
                unexpectedDocs.Count > 0,
                externalDocumentObserved,
                activeIsUnexpected,
                targetAuthorized);

            switch (decision)
            {
                case SessionDecisionKind.Allow:
                    if (access == SessionAccessLevel.Interactive && !IsWindowEnabled(connectedFrame))
                        throw new SessionSafetyException(
                            $"PID={connectedProcessId} 主窗口当前被对话框或命令阻塞，已暂停变更或激活操作。请先检查 sw_session_status。",
                            InteractiveSessionPolicy.Paused);
                    return;
                case SessionDecisionKind.PauseExternalActive:
                    throw PauseForExternalActive(activeTitle);
                case SessionDecisionKind.DenyUnauthorizedDocument:
                    throw DenyUnauthorizedDocument(targetTitle);
                case SessionDecisionKind.DenyProcessRelease:
                    throw DenyProcessReleaseForExternal();
            }
        }
        catch (SessionSafetyException) { throw; }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException)
        {
            throw new SessionSafetyException($"无法核对 PID={connectedProcessId} 的窗口和文档，已停止操作。{ex.Message}");
        }
    }

    // Normal startup avoids an initially invisible COM automation server.
    // Never fall back to another PID, even if the requested process exits or is slow.
    SwRotInstance StartVisibleInstance()
    {
        RequireInteractiveDesktop();
        var start = new ProcessStartInfo(Path.Combine(SwCompatibility.InstallDir, "SLDWORKS.exe"))
        {
            WorkingDirectory = SwCompatibility.InstallDir, UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Normal, CreateNoWindow = false
        };
        var process = LaunchTracked(start);
        var timer = Stopwatch.StartNew();
        while (!process.HasExited && timer.Elapsed < TimeSpan.FromSeconds(60))
        {
            Thread.Sleep(400);
            RequireInteractiveDesktop();
            var windows = InspectSwProcesses(0);
            if (!windows.TryGetValue(process.Id, out var info) || info.VisibleWindowCount == 0) continue;
            var candidate = DiscoverRotInstances(windows, process.Id).SingleOrDefault(i => i.ProcessId == process.Id);
            if (candidate?.Sw != null && !process.HasExited) return candidate;
        }
        throw new SessionSafetyException($"启动的 SOLIDWORKS PID={process.Id} 未能在时限内提供可用的可见主窗口。请检查启动状态和弹窗，不自动重试或关闭进程。");
    }
}
