using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // Only called once for a verified, newly launched instance. Never touch a running user's dialogs.
    static void HandleStartupNotice(int pid)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < 3500)
        {
            nint dialog = 0;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var owner);
                if (owner != pid || !IsWindowVisible(h) || !IsWindowEnabled(h)) return true;
                var title = new StringBuilder(128);
                var kind = new StringBuilder(64);
                GetClassName(h, kind, kind.Capacity);
                if (kind.ToString() != "#32770") return true;
                GetWindowText(h, title, title.Capacity);
                if (title.ToString() != "SOLIDWORKS") return true;
                dialog = h;
                return false;
            }, 0);
            if (dialog == 0) { Thread.Sleep(100); continue; }

            // UI Automation runs on an MTA, separate from SOLIDWORKS COM. A slow provider
            // cannot keep the STA blocked or cause a late click after our deadline.
            long deadline = Environment.TickCount64 + 3000;
            var inspection = Task.Run(() =>
            {
                try { return ConfirmUtf8Notice(dialog, pid, deadline); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"扫描启动提示失败，保留窗口：{ex.Message}");
                    return false;
                }
            });
            if (!inspection.Wait(3100)) return;
            if (inspection.Result)
            {
                for (int i = 0; i < 20 && IsWindowVisible(dialog); i++) Thread.Sleep(50);
                return;
            }
            Thread.Sleep(100);
        }
    }

    static bool ConfirmUtf8Notice(nint dialog, int pid, long deadline)
    {
        var root = AutomationElement.FromHandle(dialog);
        var elements = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        bool known = false;
        AutomationElement? ok = null;
        foreach (AutomationElement element in elements)
        {
            var node = element.Current;
            string name = node.Name;
            if (node.ProcessId != pid) continue;
            if (node.ControlType == ControlType.Text && name.Contains("Unicode UTF-8", StringComparison.OrdinalIgnoreCase)
                && name.Contains("Beta", StringComparison.OrdinalIgnoreCase)
                && (name.Contains("操作系统设置") || name.Contains("operating system", StringComparison.OrdinalIgnoreCase)))
                known = true;
            if (name is "确定" or "OK" && node.IsEnabled &&
                (node.ControlType == ControlType.Button || (node.ClassName == "CCPushButton" && node.AutomationId == "CommandButton_1")))
            {
                if (ok != null) return false;
                ok = element;
            }
        }
        if (!known || ok == null) return false;
        GetWindowThreadProcessId(dialog, out var owner);
        if (owner != pid || !IsWindowVisible(dialog) || Environment.TickCount64 >= deadline) return false;
        if (ok.TryGetCurrentPattern(InvokePattern.Pattern, out var action))
        {
            if (Environment.TickCount64 >= deadline) return false;
            ((InvokePattern)action).Invoke();
            return true;
        }
        // SP5 can expose the OK button as a Pane without InvokePattern.
        var button = ok.Current;
        nint handle = button.NativeWindowHandle;
        GetWindowThreadProcessId(handle, out var childOwner);
        if (button.ClassName != "CCPushButton" || button.AutomationId != "CommandButton_1"
            || childOwner != pid || !IsChild(dialog, handle) || !IsWindowEnabled(handle)
            || !IsWindowVisible(handle) || Environment.TickCount64 >= deadline) return false;
        const int point = (10 << 16) | 10;
        return PostMessage(handle, 0x0201, 1, point) && PostMessage(handle, 0x0202, 0, point);
    }

    [DllImport("user32.dll")] static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    static extern bool PostMessage(nint window, uint message, nuint keys, nint point);
}
