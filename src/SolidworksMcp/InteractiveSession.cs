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
    nint connectedFrame;
    volatile bool sessionPaused;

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

    SessionSafetyException PauseForUser()
    {
        sessionPaused = true;
        DetachLaunch("userTakeover");
        return new SessionSafetyException($"PID={connectedProcessId} 出现任务外文档，自动化已暂停。保留文档和进程，与用户确认后指定 processId 和 targetDocument 重新连接。",
            InteractiveSessionPolicy.Paused);
    }

    void VerifyCurrentSession(IModelDoc2? temporary = null)
    {
        if (sessionPaused) throw PauseForUser();
        try
        {
            var frame = RequireFrame(App, connectedProcessId, connectedFrame);
            foreach (var doc in WorkingDocuments(App, frame))
                if (!Same(temporary, doc) && InteractiveSessionPolicy.IsUnexpected(
                    Ref(doc), baselineDocuments, ownedDocuments, sessionOpenedDocuments))
                    throw PauseForUser();
        }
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
