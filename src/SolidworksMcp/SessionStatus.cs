using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal sealed record ObservedWindow(
        nint Handle,
        string Title,
        string WindowClass,
        bool Enabled,
        bool Dialog,
        bool BlockedOwner,
        nint Owner,
        IReadOnlyList<string> Text);

    internal sealed record SwProcessWindowInfo(
        int ProcessId,
        string MainWindowTitle,
        int VisibleWindowCount,
        int DialogCount,
        int BlockingDialogCount,
        int NonBlockingDialogCount,
        bool PotentiallyBlocked,
        bool IsHung,
        bool TextTruncated,
        int BestZOrder,
        bool IsForeground,
        IReadOnlyList<object> Windows)
    {
        internal nint[] FrameCandidates { get; init; } = [];
    }

    sealed class ProcessWindowBucket
    {
        public string MainWindowTitle = "";
        public int VisibleWindowCount;
        public bool IsHung;
        public bool TextTruncated;
        public int BestZOrder = int.MaxValue;
        public bool IsForeground;
        public readonly List<ObservedWindow> ObservedWindows = new();
    }

    internal static SwProcessWindowInfo SummarizeProcessWindows(
        int processId,
        string mainWindowTitle,
        int visibleWindowCount,
        bool isHung,
        bool textTruncated,
        int bestZOrder,
        bool isForeground,
        IReadOnlyList<ObservedWindow> observed)
    {
        bool hasDisabledMainWindow = observed.Any(w =>
            !(w.Dialog || w.BlockedOwner) && !w.Enabled && w.Owner == 0 && !string.IsNullOrWhiteSpace(w.Title));

        int dialogCount = 0;
        int blockingDialogCount = 0;
        var windows = new List<object>(observed.Count);
        foreach (var w in observed)
        {
            bool isDialog = w.Dialog || w.BlockedOwner;
            bool blocking = w.BlockedOwner || (isDialog && w.Owner == 0 && hasDisabledMainWindow);
            if (isDialog) dialogCount++;
            if (blocking) blockingDialogCount++;
            windows.Add(new
            {
                handle = $"0x{w.Handle:X}",
                title = w.Title,
                windowClass = w.WindowClass,
                enabled = w.Enabled,
                dialog = isDialog,
                blockedOwner = w.BlockedOwner,
                blocking,
                text = w.Text
            });
        }

        int nonBlockingDialogCount = dialogCount - blockingDialogCount;
        bool potentiallyBlocked = blockingDialogCount > 0 || hasDisabledMainWindow;

        return new SwProcessWindowInfo(
            processId,
            mainWindowTitle,
            visibleWindowCount,
            dialogCount,
            blockingDialogCount,
            nonBlockingDialogCount,
            potentiallyBlocked,
            isHung,
            textTruncated,
            bestZOrder,
            isForeground,
            windows)
        {
            FrameCandidates = observed.Where(w => !w.Dialog && w.Owner == 0).Select(w => w.Handle).ToArray()
        };
    }

    internal static Dictionary<int, SwProcessWindowInfo> InspectSwProcesses(int connectedPid)
    {
        var pids = new HashSet<int>();
        if (connectedPid != 0)
        {
            try { using var p = Process.GetProcessById(connectedPid); if (!p.HasExited) pids.Add(connectedPid); }
            catch (ArgumentException) { }
        }
        var procs = Process.GetProcessesByName("SLDWORKS");
        try
        {
            foreach (var p in procs)
            {
                try { if (!p.HasExited) pids.Add(p.Id); }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }

        var buckets = pids.ToDictionary(pid => pid, _ => new ProcessWindowBucket());
        if (buckets.Count == 0) return new();

        nint fg = GetForegroundWindow();
        uint fgPid = 0;
        if (fg != 0) GetWindowThreadProcessId(fg, out fgPid);

        var budget = Stopwatch.StartNew();
        int zOrder = 0;
        EnumWindows((h, unused) =>
        {
            if (!IsWindowVisible(h)) return true;
            zOrder++;
            GetWindowThreadProcessId(h, out uint ownerPid);
            if (!buckets.TryGetValue((int)ownerPid, out var bucket)) return true;

            var cls = new StringBuilder(256); GetClassName(h, cls, cls.Capacity);
            var title = new StringBuilder(1024); GetWindowText(h, title, title.Capacity);
            string clsStr = cls.ToString();
            string titleStr = title.ToString();
            nint owner = GetWindow(h, 4);
            bool blockedOwner = owner != 0 && !IsWindowEnabled(owner);
            bool dialog = clsStr == "#32770" || blockedOwner;

            var text = new List<string>();
            if (dialog)
            {
                EnumChildWindows(h, (child, unusedChild) =>
                {
                    if (budget.ElapsedMilliseconds >= 500 || text.Count >= 32) { bucket.TextTruncated = true; return false; }
                    if (!IsWindowVisible(child)) return true;
                    var childClass = new StringBuilder(256); GetClassName(child, childClass, childClass.Capacity);
                    // 不收集编辑框/密码框内容，只读取提示文字和按钮。
                    if (childClass.ToString() is not ("Static" or "Button")) return true;
                    var value = new StringBuilder(2048);
                    if (SendMessageTimeout(child, 0x000D, (nuint)value.Capacity, value, 2, 40, out _) != 0 && value.Length > 0)
                        text.Add(value.ToString());
                    return true;
                }, 0);
            }

            bucket.VisibleWindowCount++;
            if (IsHungAppWindow(h)) bucket.IsHung = true;
            if (zOrder < bucket.BestZOrder) bucket.BestZOrder = zOrder;
            if (fgPid != 0 && ownerPid == fgPid) bucket.IsForeground = true;
            if (!dialog && !string.IsNullOrWhiteSpace(titleStr) && titleStr.Length > bucket.MainWindowTitle.Length)
                bucket.MainWindowTitle = titleStr;

            bucket.ObservedWindows.Add(new ObservedWindow(
                h,
                titleStr,
                clsStr,
                IsWindowEnabled(h),
                dialog,
                blockedOwner,
                owner,
                text));
            return true;
        }, 0);

        return buckets.ToDictionary(
            kv => kv.Key,
            kv => SummarizeProcessWindows(
                kv.Key,
                kv.Value.MainWindowTitle,
                kv.Value.VisibleWindowCount,
                kv.Value.IsHung,
                kv.Value.TextTruncated,
                kv.Value.BestZOrder,
                kv.Value.IsForeground,
                kv.Value.ObservedWindows));
    }

    // 此观察通道不能访问任何 COM 对象；模态窗口可能正阻塞 STA。
    public object SessionStatus()
    {
        int pid = Volatile.Read(ref connectedProcessId);
        long started = Interlocked.Read(ref operationStarted);
        var processMap = InspectSwProcesses(pid);
        bool alive = pid != 0 && processMap.ContainsKey(pid);
        processMap.TryGetValue(pid, out var current);

        var allProcesses = processMap.Values
            .OrderBy(p => p.IsForeground ? 0 : 1)
            .ThenBy(p => p.BestZOrder)
            .ThenByDescending(p => p.ProcessId)
            .Select(p => new
            {
                processId = p.ProcessId,
                isConnectedInstance = p.ProcessId == pid,
                mainWindowTitle = p.MainWindowTitle,
                visibleWindowCount = p.VisibleWindowCount,
                dialogCount = p.DialogCount,
                blockingDialogCount = p.BlockingDialogCount,
                nonBlockingDialogCount = p.NonBlockingDialogCount,
                potentiallyBlocked = p.PotentiallyBlocked,
                isHung = p.IsHung,
                isForeground = p.IsForeground,
                bestZOrder = p.BestZOrder == int.MaxValue ? (int?)null : p.BestZOrder
            })
            .ToArray();

        var observation = lastSessionObservation;

        return new
        {
            processId = pid,
            connected = pid != 0,
            automationPaused = sessionPaused,
            documentOwnershipChecked = false,
            documentOwnershipCheckHint = "sw_session_status 独立于 COM 队列，不主动扫描打开文档；请调用 sw_documents 获取实时文档清单与授权归属。",
            externalDocumentObserved,
            lastSessionCheckUtc = observation?.CheckedUtc.ToString("O"),
            pauseReason = observation?.PauseReason,
            activeDocumentTitle = observation?.ActiveDocumentTitle,
            activeDocumentAuthorized = observation?.ActiveDocumentAuthorized,
            authorizedDocuments = observation?.AuthorizedDocuments ?? Array.Empty<ObservedDocumentSummary>(),
            unexpectedDocuments = observation?.UnexpectedDocuments ?? Array.Empty<ObservedDocumentSummary>(),
            processAlive = alive,
            eventSoundScopeActive = Volatile.Read(ref eventSoundsSuppressed) != 0,
            comOperationRunning = started != 0,
            operationElapsedMs = started == 0 ? 0 : Math.Max(0, Environment.TickCount64 - started),
            potentiallyBlocked = current?.PotentiallyBlocked ?? false,
            isHung = current?.IsHung ?? false,
            dialogCount = current?.DialogCount ?? 0,
            blockingDialogCount = current?.BlockingDialogCount ?? 0,
            nonBlockingDialogCount = current?.NonBlockingDialogCount ?? 0,
            textTruncated = current?.TextTruncated ?? false,
            windows = current?.Windows ?? Array.Empty<object>(),
            allProcesses,
            recovery = "发现阻塞对话框时保留诊断信息并停止后续操作，不自动确认。当前 COM 请求结束前不要重试写操作。出现任务外文档时，sw_documents 与对已授权文档的无副作用只读查询不受阻断；若 automationPaused=true（活动窗口位于任务外文档），切回已授权文档即可继续变更或激活操作，或指定 processId 和 targetDocument 显式授权新目标。"
        };
    }

    delegate bool WindowVisitor(nint handle, nint param);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor callback, nint param);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint parent, WindowVisitor callback, nint param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(nint handle);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(nint handle);
    [DllImport("user32.dll")] static extern nint GetWindow(nint handle, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint handle, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint handle, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint SendMessageTimeout(nint handle, uint message, nuint count, StringBuilder text, uint flags, uint timeout, out nuint result);
}
