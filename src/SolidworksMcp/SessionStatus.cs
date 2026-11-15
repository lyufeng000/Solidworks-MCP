using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal sealed record SwProcessWindowInfo(
        int ProcessId,
        string MainWindowTitle,
        int VisibleWindowCount,
        int DialogCount,
        bool PotentiallyBlocked,
        bool IsHung,
        bool TextTruncated,
        int BestZOrder,
        bool IsForeground,
        IReadOnlyList<object> Windows);

    sealed class ProcessWindowBucket
    {
        public string MainWindowTitle = "";
        public int VisibleWindowCount;
        public int DialogCount;
        public bool IsHung;
        public bool TextTruncated;
        public int BestZOrder = int.MaxValue;
        public bool IsForeground;
        public readonly List<object> Windows = new();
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
            string titleStr = title.ToString();
            nint owner = GetWindow(h, 4);
            bool blockedOwner = owner != 0 && !IsWindowEnabled(owner);
            bool dialog = cls.ToString() == "#32770" || blockedOwner;

            var text = new List<string>();
            if (dialog)
            {
                bucket.DialogCount++;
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

            bucket.Windows.Add(new { handle = $"0x{h:X}", title = titleStr, windowClass = cls.ToString(), enabled = IsWindowEnabled(h), dialog, blockedOwner, text });
            return true;
        }, 0);

        return buckets.ToDictionary(
            kv => kv.Key,
            kv => new SwProcessWindowInfo(
                kv.Key,
                kv.Value.MainWindowTitle,
                kv.Value.VisibleWindowCount,
                kv.Value.DialogCount,
                kv.Value.DialogCount > 0,
                kv.Value.IsHung,
                kv.Value.TextTruncated,
                kv.Value.BestZOrder,
                kv.Value.IsForeground,
                kv.Value.Windows));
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
                potentiallyBlocked = p.PotentiallyBlocked,
                isHung = p.IsHung,
                isForeground = p.IsForeground,
                bestZOrder = p.BestZOrder == int.MaxValue ? (int?)null : p.BestZOrder
            })
            .ToArray();

        return new
        {
            processId = pid,
            connected = pid != 0,
            processAlive = alive,
            eventSoundScopeActive = Volatile.Read(ref eventSoundsSuppressed) != 0,
            comOperationRunning = started != 0,
            operationElapsedMs = started == 0 ? 0 : Math.Max(0, Environment.TickCount64 - started),
            potentiallyBlocked = current?.PotentiallyBlocked ?? false,
            isHung = current?.IsHung ?? false,
            dialogCount = current?.DialogCount ?? 0,
            textTruncated = current?.TextTruncated ?? false,
            windows = current?.Windows ?? Array.Empty<object>(),
            allProcesses,
            recovery = "发现对话框时读取提示并用 UI 工具处理；未知弹窗不自动确认。当前 COM 请求结束前不要重试写操作。若 allProcesses 中存在空实例挡路，可用 sw_connect 指定 processId、targetDocument 或 closeEmptyInstances=true 切换。"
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
