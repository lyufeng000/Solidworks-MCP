using System.Diagnostics;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // DFMResult is an ActiveX task pane. The engine exposes StartDFMExpress but not
    // OnRun or result objects. Bind only this pane's control set in the connected SW frame.
    static nint DfmPanel(int pid, nint frame)
    {
        var panels = ChildControls(frame, pid)
            .Where(h => ControlClass(h) == "Button" && GetDlgCtrlID(h) == 204)
            .Select(GetParent).Where(pane =>
                ControlClass(pane) == "#32770" && ControlClass(GetParent(pane)).StartsWith("AfxOleControl") &&
                ControlText(GetDlgItem(pane, 7062)).Contains("DFMPro.com", StringComparison.OrdinalIgnoreCase) &&
                ControlClass(GetDlgItem(pane, 6002)) == "SysTreeView32" &&
                new[] { 204, 206, 207, 218, 7067, 7068, 7097, 7151 }.All(id => ControlClass(GetDlgItem(pane, id)) == "Button"))
            .ToArray();
        Need(panels.Length <= 1, "发现多个 DFMXpress 面板。");
        return panels.SingleOrDefault();
    }

    static readonly Dictionary<string, int> DfmProcesses = new() {
        ["milling"] = 7067, ["turning"] = 7068, ["sheet-metal"] = 7097, ["injection"] = 7151
    };

    static string? DfmProcess(nint pane) => DfmProcesses.Keys.SingleOrDefault(key =>
        ControlMessage(GetDlgItem(pane, DfmProcesses[key]), 0xF0) == 1); // BM_GETCHECK

    static object DfmResult(string document, nint pane, int pid, string action, string? process, int previousRoot)
    {
        var groups = ReadTree(GetDlgItem(pane, 6002), pid);
        Need(groups.Length is 1 or 2 && (previousRoot <= 0 || previousRoot != groups[0].Id),
            "未确认新的 DFMXpress 结果，不能将旧结果计为本次分析。");
        int passed = 0, failed = 0, total = -1;
        var rules = new List<object>();
        var categories = new HashSet<bool>();
        foreach (var group in groups)
        {
            var summary = Regex.Match(group.Name, @"\[(\d+)\s*/\s*(\d+)\]");
            bool fail = group.Name.Contains("失败") || group.Name.Contains("失敗") || group.Name.Contains("fail", StringComparison.OrdinalIgnoreCase);
            bool pass = group.Name.Contains("通过") || group.Name.Contains("通過") || group.Name.Contains("pass", StringComparison.OrdinalIgnoreCase);
            Need(fail != pass && summary.Success && categories.Add(fail), $"无法确认 DFMXpress 分组 {group.Name}。");
            int count = int.Parse(summary.Groups[1].Value);
            int reported = int.Parse(summary.Groups[2].Value);
            Need(count == group.Children.Length && (total == -1 || reported == total), "DFMXpress 规则数与原生摘要不符。");
            total = reported;
            if (fail) failed = count; else passed = count;
            foreach (var rule in group.Children)
            {
                var counts = Regex.Match(rule.Name, @"\[[^\]]*?(\d+)\s*/\s*(\d+)\]$");
                rules.Add(new { passed = pass, text = rule.Name,
                    name = counts.Success ? rule.Name[..counts.Index].TrimEnd() : rule.Name,
                    reported = counts.Success ? (int?)int.Parse(counts.Groups[1].Value) : null,
                    inspected = counts.Success ? (int?)int.Parse(counts.Groups[2].Value) : null,
                    instances = rule.Children.Select(i => i.Name).ToArray() });
            }
        }
        Need(total > 0 && total == passed + failed && rules.Count == total, "结果树缺少规则。");
        return new { action, document, engine = "DFMXpress", source = "DFMResult", analysisVerified = action == "run",
            process, description = ControlText(GetDlgItem(pane, 7016)), passed, failed, total, rules,
            currentResultOnly = action != "run", groups = groups.Select(g => g.Name).ToArray() };
    }

    object RunDfm(string document, object engine, string action, string process, bool confirm)
    {
        RequireSimplifiedChineseUi(App, "DFMXpress");
        var model = Document(document);
        Need(model is IPartDoc && model.SketchManager.ActiveSketch == null, "DFMXpress 需要已退出草图的活动零件。");
        int pid = App.GetProcessID();
        nint frame = (nint)App.IFrameObject().GetHWndx64();
        Need(WindowOf(frame, pid) && IsWindowEnabled(frame), "SW 窗口当前不可操作。");
        nint pane = DfmPanel(pid, frame);
        void EnsureActive()
        {
            Need(WindowOf(pane, pid) && IsWindowVisible(pane) && IsChild(frame, pane) && IsWindowEnabled(frame) &&
                IsWindowEnabled(pane) && Same(model, App.ActiveDoc) && App.GetProcessID() == pid,
                "活动模型、面板或进程已改变。");
        }
        void Click(int id, uint timeout = 5000)
        {
            EnsureActive();
            PanelClick(pane, GetDlgItem(pane, id), pid, timeout);
        }
        if (action == "close")
        {
            Need(confirm, "关闭 DFMXpress 面板须 confirm=true。");
            Click(206);
            var closing = Stopwatch.StartNew();
            while (closing.ElapsedMilliseconds < 4000 && WindowOf(pane, pid) && IsWindowVisible(pane))
                Thread.Sleep(70);
            bool closed = DfmPanel(pid, frame) == 0;
            Need(closed, "DFMXpress 未关闭。");
            return new { action, document, closed };
        }
        Need(process == "current" || DfmProcesses.ContainsKey(process), "制造过程支持 current/milling/turning/sheet-metal/injection。");
        if (action == "results")
        {
            EnsureActive();
            return DfmResult(document, pane, pid, action, null, 0);
        }
        Need(confirm, "原生检查须 confirm=true。");
        if (pane == 0)
        {
            Dispatch(engine, "StartDFMExpress");
            var timer = Stopwatch.StartNew();
            while ((pane = DfmPanel(pid, frame)) == 0 && timer.ElapsedMilliseconds < 4000)
                Thread.Sleep(70);
        }
        EnsureActive();
        nint tree = GetDlgItem(pane, 6002);
        int previous = IsWindowVisible(tree) ? TreeId(tree, ControlMessage(tree, 0x110A)) : 0;
        nint radio = GetDlgItem(pane, 7067);
        Need(!IsWindowVisible(radio), "请先结束 DFMXpress 设置编辑。");
        string? restore = null;
        Exception? primaryError = null;
        try
        {
            if (process != "current")
            {
                Click(218);
                Need(IsWindowVisible(radio), "DFMXpress 未切换至制造过程。");
                restore = DfmProcess(pane) ?? throw new InvalidOperationException("无法确定原制造过程。");
                if (restore != process) Click(DfmProcesses[process]);
                Need(DfmProcess(pane) == process, "未切换到指定制造过程。");
            }
            Click(204, 120000);
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 5000 && (!IsWindowVisible(tree) ||
                TreeId(tree, ControlMessage(tree, 0x110A)) == previous)) Thread.Sleep(70);
            EnsureActive();
            return DfmResult(document, pane, pid, action, process == "current" ? DfmProcess(pane) : process, previous);
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () =>
            {
                if (restore != null && WindowOf(pane, pid) && IsWindowVisible(pane) && IsWindowEnabled(frame))
                {
                    if (restore != process)
                    {
                        if (!IsWindowVisible(radio)) Click(218);
                        Click(DfmProcesses[restore]);
                        Need(DfmProcess(pane) == restore, "DFMXpress 制造过程未恢复。");
                    }
                    if (IsWindowVisible(radio)) Click(218);
                }
            }, "DFMXpress 制造过程恢复失败");
        }
    }
}
