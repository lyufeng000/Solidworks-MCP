using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    [DllImport("user32.dll")] static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] static extern nint GetSubMenu(nint menu, int position);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    static extern int GetMenuString(nint menu, uint index, StringBuilder buffer, int length, uint flags);
    [DllImport("user32.dll")] static extern uint GetMenuState(nint menu, uint position, uint flags);
    const uint MenuByPosition = 0x400;

    // InitUserDLL3 add-ins allocate command IDs per session. Take a fresh snapshot of
    // the main frame's menu. There is deliberately no public "run arbitrary command".
    sealed record NativeCommand(nint Menu, int Index, int Id, string Parent, string Title);
    static string MenuLabel(nint menu, int index)
    {
        var buf = new StringBuilder(256);
        int len = GetMenuString(menu, (uint)index, buf, buf.Capacity, MenuByPosition);
        if (len is <= 0 or >= 255) return "";
        var label = buf.ToString().Split('\t')[0].Trim().TrimEnd('.', '…', ' ');
        if (label.Length > 4 && label[^4..^2] == "(&" && label.EndsWith(')')) label = label[..^4];
        return label.Replace("&", "").Trim();
    }

    static NativeCommand[] FrameCommands(ISldWorks sw)
    {
        var result = new List<NativeCommand>();
        var seen = new HashSet<nint>();
        void Read(nint menu, string parent, int depth)
        {
            if (menu == 0 || !seen.Add(menu)) return;
            int n = GetMenuItemCount(menu);
            Need(n is >= 0 and <= 4096 && depth < 16 && seen.Count <= 1024, "菜单不可读或超出限制。");
            for (int i = 0; i < n; ++i)
            {
                var title = MenuLabel(menu, i);
                var child = GetSubMenu(menu, i);
                if (child != 0) Read(child, title, depth+1);
                else if (title.Length > 0 && GetMenuItemID(menu, i) is > 0 and <= 65535)
                    result.Add(new(menu, i, GetMenuItemID(menu, i), parent, title));
            }
        }
        Read((nint)sw.IFrameObject().GetMenux64(), "", 0);
        return result.ToArray();
    }

    void DispatchMenu(IModelDoc2 doc, NativeCommand command)
    {
        var frame = (nint)App.IFrameObject().GetHWndx64();
        Need(WindowOf(frame, App.GetProcessID()) && IsWindowEnabled(frame) && IsWindowVisible(frame) &&
            Same(doc, App.ActiveDoc) && RunningCommandInfo() == null && FrameCommands(App).Contains(command) &&
            (GetMenuState(command.Menu, (uint)command.Index, MenuByPosition) & 3) == 0 &&
            PostMessage(frame, 0x111, (nuint)command.Id, 0), "活动文档、插件命令或窗口状态不匹配。");
    }
}
