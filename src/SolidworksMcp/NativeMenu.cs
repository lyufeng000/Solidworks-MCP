using System.Diagnostics;
using System.Runtime.InteropServices;
using Accessibility;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    [StructLayout(LayoutKind.Sequential)]
    struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool ScreenToClient(nint window, ref ScreenPoint point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] static extern int GetMenuItemID(nint menu, int position);

    static nint[] ToolWindows(int pid, string cls)
    {
        var result = new List<nint>();
        EnumWindows((w, _) => {
            if (WindowOf(w, pid) && IsWindowVisible(w) && ControlClass(w) == cls) result.Add(w);
            return true;
        }, 0);
        return result.ToArray();
    }

    static nint AwaitControl(Func<nint> search, string name, int timeout = 7000)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            var result = search();
            if (result != 0) return result;
            Thread.Sleep(60);
        } while (clock.ElapsedMilliseconds < timeout);
        throw new InvalidOperationException($"未找到{name}。请检查活动窗口及原生提示，切勿直接重复写入。");
    }

    static IAccessible ControlObject(nint handle)
    {
        var iid = typeof(IAccessible).GUID;
        Marshal.ThrowExceptionForHR(AccessibleObjectFromWindow(handle, 0xFFFFFFFC, ref iid, out var accessible));
        return accessible;
    }

    static nint SelectTreeNode(nint tree, IAccessible accessible, ControlNode node)
    {
        var item = ControlMessage(tree, 0x112A, node.Id);
        Need(item != 0 && accessible.get_accName(node.Id) == node.Name, "树节点已更改。");
        ControlMessage(tree, 0x1114, 0, item); // TVM_ENSUREVISIBLE
        if (ControlMessage(tree, 0x110A, 9) != item) ControlMessage(tree, 0x110B, 9, item);
        Need(ControlMessage(tree, 0x110A, 9) == item && TreeId(tree, item) == node.Id &&
             accessible.get_accName(node.Id) == node.Name, "插件未选中目标树节点。");
        return item;
    }

    static void DismissPopupMenus(int pid, nint frame, nint tree, nint knownPopup)
    {
        const uint WM_CANCELMODE = 0x001F;
        const uint WM_KEYDOWN = 0x0100;
        const uint WM_KEYUP = 0x0101;
        const nuint VK_ESCAPE = 0x1B;
        try
        {
            var open = ToolWindows(pid, "#32768");
            if (open.Length == 0 && (knownPopup == 0 || !WindowOf(knownPopup, pid) || !IsWindowVisible(knownPopup)))
                return;

            if (WindowOf(frame, pid)) PostMessage(frame, WM_CANCELMODE, 0, 0);
            if (WindowOf(tree, pid)) PostMessage(tree, WM_CANCELMODE, 0, 0);
            foreach (var m in open.Append(knownPopup).Where(h => h != 0).Distinct())
            {
                if (!WindowOf(m, pid) || !IsWindowVisible(m)) continue;
                PostMessage(m, WM_KEYDOWN, VK_ESCAPE, 0);
                PostMessage(m, WM_KEYUP, VK_ESCAPE, 0);
            }

            var clock = Stopwatch.StartNew();
            bool sentFrameEsc = false;
            while (clock.ElapsedMilliseconds < 800)
            {
                if (ToolWindows(pid, "#32768").Length == 0) return;
                if (!sentFrameEsc && clock.ElapsedMilliseconds >= 250 && WindowOf(frame, pid))
                {
                    sentFrameEsc = true;
                    PostMessage(frame, WM_KEYDOWN, VK_ESCAPE, 0);
                    PostMessage(frame, WM_KEYUP, VK_ESCAPE, 0);
                }
                Thread.Sleep(40);
            }
        }
        catch { /* 关闭残留右键菜单失败时不得掩盖原始异常 */ }
    }

    // The native context-menu handler hit-tests the actual pointer. Revalidate the PID,
    // foreground frame and MSAA item; only send window-local messages. If the user moves
    // the pointer we must never move it back. No menu item is chosen by position alone.
    static void TreeMenu(int pid, nint frame, nint tree, ControlNode node, int command, params string[] labels)
    {
        Need(WindowOf(frame, pid) && WindowOf(tree, pid) && IsChild(frame, tree) &&
             IsWindowEnabled(frame) && IsWindowEnabled(tree) && IsWindowVisible(tree) &&
             ControlClass(tree) == "SysTreeView32" && ToolWindows(pid, "#32768").Length == 0,
             "请先关闭其他菜单并显示目标插件树。");
        if (GetForegroundWindow() != frame)
        {
            SetForegroundWindow(frame);
            AwaitControl(() => GetForegroundWindow() == frame ? frame : 0, "前台 SOLIDWORKS 窗口", 2000);
        }
        var previousDpi = SetThreadDpiAwarenessContext(-4);
        Need(previousDpi != 0, "无法确定插件 DPI 坐标系。");
        nint popup = 0;
        bool invoked = false;
        try
        {
            var accessible = ControlObject(tree);
            ScreenPoint point;
            try
            {
                SelectTreeNode(tree, accessible, node);
                accessible.accLocation(out int x, out int y, out int width, out int height, node.Id);
                Need(width > 0 && height > 0, "树节点没有可见区域。");
                point = new() { X = x + Math.Min(10, width/2), Y = y + height/2 };
            }
            finally { if (Marshal.IsComObject(accessible)) Marshal.ReleaseComObject(accessible); }

            var local = point;
            Need(ScreenToClient(tree, ref local) && local.X is >= 0 and < 32768 && local.Y is >= 0 and < 32768 &&
                 WindowFromPoint(point) == tree && GetForegroundWindow() == frame, "插件树被遮挡。");
            Need(GetCursorPos(out var before), "无法读取指针位置。");
            try
            {
                Need(SetCursorPos(point.X, point.Y) && GetCursorPos(out var current) &&
                     current.X == point.X && current.Y == point.Y && WindowFromPoint(point) == tree &&
                     WindowOf(tree, pid) && GetForegroundWindow() == frame, "无法确认目标节点。");
                nint position = (local.Y << 16) | local.X;
                Need(PostMessage(tree, 0x204, 2, position) && PostMessage(tree, 0x205, 0, position),
                    "未向树节点发送上下文菜单请求。");
                popup = AwaitControl(() =>
                {
                    var menus = ToolWindows(pid, "#32768");
                    return menus.Length == 1 ? menus[0] : 0;
                }, "插件菜单", 2200);
            }
            finally
            {
                if (GetCursorPos(out var now) && now.X == point.X && now.Y == point.Y) SetCursorPos(before.X, before.Y);
            }
            nint menu = ControlMessage(popup, 0x1E1); // MN_GETHMENU
            var entries = ControlObject(popup);
            try
            {
                int count = entries.accChildCount;
                Need(menu != 0 && count is > 0 and <= 128, "无法确认菜单。");
                var matched = Enumerable.Range(1, count).Where(idx => GetMenuItemID(menu, idx - 1) == command &&
                    labels.Contains(entries.get_accName(idx)?.Trim(), StringComparer.OrdinalIgnoreCase)).ToArray();
                Need(matched.Length == 1,
                    $"菜单项匹配异常（命令 {command}，标签 [{string.Join("/", labels)}]，命中数 {matched.Length}）。");
                int i = matched[0];
                Need(((int)entries.get_accState(i) & 1) == 0 && WindowOf(popup, pid) &&
                     IsWindowVisible(popup) && WindowOf(tree, pid) &&
                     TreeId(tree, ControlMessage(tree, 0x110A, 9)) == node.Id, "菜单项不匹配或不可用。");
                entries.accDoDefaultAction(i);
                invoked = true;
            }
            finally { if (Marshal.IsComObject(entries)) Marshal.ReleaseComObject(entries); }
        }
        finally
        {
            if (!invoked) DismissPopupMenus(pid, frame, tree, popup);
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }
}
