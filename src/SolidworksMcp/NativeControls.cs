using System.Runtime.InteropServices;
using System.Text;
using Accessibility;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // Bounded HWND operations. Callers must first bind a specific, documented tool action
    // to the active document. No mouse coordinates, global keystrokes or arbitrary message API.
    [DllImport("user32.dll")] static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(nint item);
    [DllImport("user32.dll")] static extern nint GetParent(nint item);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    static extern nint SendControlMessage(nint handle, uint message, nint wParam, nint lParam,
        uint flags, uint timeout, out nint result);
    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(nint hwnd, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);

    static void RunCleanup(Exception? primaryError, Action cleanup, string cleanupContext)
    {
        try
        {
            cleanup();
        }
        catch (Exception cleanupError)
        {
            if (primaryError != null)
                throw new AggregateException($"{cleanupContext}：{cleanupError.Message}", primaryError, cleanupError);
            throw;
        }
    }

    internal static bool IsSimplifiedChineseUiLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        string norm = language.Trim().ToLowerInvariant();
        return norm is "chinese-simplified" or "chinese_simplified" or "zh-cn" or "zh_cn" or "zh-hans";
    }

    static void RequireSimplifiedChineseUi(ISldWorks swApp, string featureName)
    {
        string? lang = null;
        try { lang = swApp.GetCurrentLanguage(); } catch { }
        if (!IsSimplifiedChineseUiLanguage(lang))
        {
            string actual = string.IsNullOrWhiteSpace(lang) ? "未知（GetCurrentLanguage 返回空或异常）" : lang.Trim();
            throw new InvalidOperationException(
                $"{featureName} 的原生 UI 自动化流程当前仅支持简体中文 SOLIDWORKS 界面（要求 chinese-simplified，当前界面语言：{actual}）。请将 SOLIDWORKS 界面语言切换为简体中文后重试。");
        }
    }

    static bool WindowOf(nint handle, int pid)
    {
        GetWindowThreadProcessId(handle, out uint owner);
        return handle != 0 && owner == pid;
    }

    static string ControlClass(nint handle)
    {
        var cls = new StringBuilder(128);
        return GetClassName(handle, cls, cls.Capacity) > 0 ? cls.ToString() : "";
    }

    static string ControlText(nint handle)
    {
        var text = new StringBuilder(2048);
        return SendMessageTimeout(handle, 0xD, (nuint)text.Capacity, text, 2, 800, out _) != 0 ? text.ToString() : "";
    }

    static nint ControlMessage(nint control, uint message, nint param = 0, nint argument = 0, uint timeout = 2000)
    {
        long start = System.Environment.TickCount64;
        if (SendControlMessage(control, message, param, argument, 2 | 32, timeout, out nint result) == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            long elapsed = System.Environment.TickCount64 - start;
            GetWindowThreadProcessId(control, out uint owner);
            throw new InvalidOperationException($"控件消息失败，完成状态未知。pid={owner} hwnd=0x{control:X} " +
                $"id={GetDlgCtrlID(control)} class={ControlClass(control)} msg=0x{message:X} " +
                $"win32={(error == 0 ? "unknown" : error.ToString())} elapsedMs={elapsed} timeoutMs={timeout}",
                error == 0 ? null : new System.ComponentModel.Win32Exception(error));
        }
        return result;
    }

    static nint[] ChildControls(nint root, int pid, bool visible = true)
    {
        Need(WindowOf(root, pid), "根窗口与当前会话不符。");
        var list = new List<nint>();
        EnumChildWindows(root, (child, _) => {
            if (WindowOf(child, pid) && (!visible || IsWindowVisible(child))) list.Add(child);
            return list.Count <= 8192;
        }, 0);
        Need(list.Count <= 8192, "控件数超出范围。");
        return list.ToArray();
    }

    static void PanelClick(nint root, nint item, int pid, uint timeout = 5000)
    {
        Need(WindowOf(root, pid) && WindowOf(item, pid) && IsChild(root, item) && IsWindowVisible(item) &&
            IsWindowEnabled(root) && IsWindowEnabled(item) && ControlClass(item) == "Button",
            $"插件按钮不可操作。pid={pid} root=0x{root:X} hwnd=0x{item:X} id={GetDlgCtrlID(item)} expected=Button actual={ControlClass(item)}");
        ControlMessage(item, 0xF5, timeout: timeout);  // BM_CLICK
    }

    sealed record ControlNode(int Id, string Name, ControlNode[] Children);

    static int TreeId(nint tree, nint item) => item == 0 ? 0 : checked((int)ControlMessage(tree, 0x112B, item));

    static ControlNode[] ReadTree(nint tree, int pid, bool allowHidden = false)
    {
        Need(WindowOf(tree, pid) && (allowHidden || IsWindowVisible(tree)) && ControlClass(tree) == "SysTreeView32", "结果树不可见。");
        var iid = typeof(IAccessible).GUID;
        Marshal.ThrowExceptionForHR(AccessibleObjectFromWindow(tree, 0xFFFFFFFC, ref iid, out var accessible));
        try
        {
            int count = checked((int)ControlMessage(tree, 0x1105)); // TVM_GETCOUNT
            Need(count is >= 1 and <= 4096, "树节点数量无效或超过 4096。");
            var seen = new HashSet<int>();

            ControlNode[] ReadBranch(nint item, int depth)
            {
                var nodes = new List<ControlNode>();
                for (; item != 0; item = ControlMessage(tree, 0x110A, 1, item))
                {
                    var id = TreeId(tree, item);
                    Need(depth < 24 && seen.Count < count && id > 0 && seen.Add(id), "树结构已变化或无法映射到辅助功能对象。");
                    string title = accessible.get_accName(id) ?? "";
                    var children = ReadBranch(ControlMessage(tree, 0x110A, 4, item), depth + 1);
                    nodes.Add(new(id, title, children));
                }
                return nodes.ToArray();
            }

            var result = ReadBranch(ControlMessage(tree, 0x110A), 0);
            Need(WindowOf(tree, pid) && seen.Count == count && count == ControlMessage(tree, 0x1105), "读取时树节点数量发生变化。");
            return result;
        }
        finally
        {
            if (accessible != null && Marshal.IsComObject(accessible))
                Marshal.ReleaseComObject(accessible);
        }
    }
}
