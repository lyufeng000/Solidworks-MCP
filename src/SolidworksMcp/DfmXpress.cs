using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
#if !OFFLINE_TESTS
using SolidWorks.Interop.sldworks;
#endif

namespace SolidworksMcp;

internal static class DfmXpressLogic
{
    internal enum GroupKind
    {
        Unknown = 0,
        Passed = 1,
        Failed = 2,
        Ignored = 3
    }

    internal sealed record TreeNode(int Id, string Name, TreeNode[] Children);

    internal sealed record ParsedRule(
        string Status,
        bool Passed,
        string Text,
        string Name,
        int? Reported,
        int? Inspected,
        string[] Instances);

    internal sealed record ParsedResultTree(
        int Passed,
        int Failed,
        int Ignored,
        int Total,
        ParsedRule[] Rules,
        string[] Groups);

    // Verified against DFMXpress IDFMEngine.SetPartType(BSTR)
    internal static readonly IReadOnlyDictionary<string, string> ComPartTypeMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["milling"] = "mill",
            ["turning"] = "turn",
            ["sheet-metal"] = "SheetMetal",
            ["injection"] = "InjectionMolding"
        };

    internal static bool TryMapComPartType(string? process, out string comPartType)
    {
        if (string.IsNullOrWhiteSpace(process))
        {
            comPartType = "";
            return false;
        }
        return ComPartTypeMap.TryGetValue(process.Trim(), out comPartType!);
    }

    internal static GroupKind ClassifyGroupHeader(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return GroupKind.Unknown;
        bool fail = header.Contains("失败", StringComparison.Ordinal)
            || header.Contains("失敗", StringComparison.Ordinal)
            || header.Contains("fail", StringComparison.OrdinalIgnoreCase);
        bool pass = header.Contains("通过", StringComparison.Ordinal)
            || header.Contains("通過", StringComparison.Ordinal)
            || header.Contains("pass", StringComparison.OrdinalIgnoreCase);
        bool ignored = header.Contains("忽略", StringComparison.Ordinal)
            || header.Contains("跳过", StringComparison.Ordinal)
            || header.Contains("ignore", StringComparison.OrdinalIgnoreCase)
            || header.Contains("skip", StringComparison.OrdinalIgnoreCase);

        int hits = (fail ? 1 : 0) + (pass ? 1 : 0) + (ignored ? 1 : 0);
        if (hits != 1) return GroupKind.Unknown;
        if (fail) return GroupKind.Failed;
        if (pass) return GroupKind.Passed;
        return GroupKind.Ignored;
    }

    internal static ParsedResultTree ParseResultTree(IReadOnlyList<TreeNode> groups, int previousRootId = 0)
    {
        if (groups.Count is < 1 or > 3 || (previousRootId > 0 && previousRootId == groups[0].Id))
            throw new InvalidOperationException("未确认新的 DFMXpress 结果，不能将旧结果计为本次分析。");

        int passed = 0, failed = 0, ignored = 0, total = -1;
        var rules = new List<ParsedRule>();
        var seenKinds = new HashSet<GroupKind>();

        foreach (var group in groups)
        {
            var summary = Regex.Match(group.Name, @"\[(\d+)\s*/\s*(\d+)\]");
            var kind = ClassifyGroupHeader(group.Name);
            if (kind == GroupKind.Unknown || !summary.Success || !seenKinds.Add(kind))
                throw new InvalidOperationException($"无法确认 DFMXpress 分组 {group.Name}。");

            int count = int.Parse(summary.Groups[1].Value);
            int reported = int.Parse(summary.Groups[2].Value);
            if (count != group.Children.Length || (total != -1 && reported != total))
                throw new InvalidOperationException("DFMXpress 规则数与原生摘要不符。");

            total = reported;
            if (kind == GroupKind.Failed) failed = count;
            else if (kind == GroupKind.Passed) passed = count;
            else ignored = count;

            string status = kind switch
            {
                GroupKind.Passed => "passed",
                GroupKind.Failed => "failed",
                _ => "ignored"
            };

            foreach (var rule in group.Children)
            {
                var counts = Regex.Match(rule.Name, @"\[[^\]]*?(\d+)\s*/\s*(\d+)\]$");
                rules.Add(new ParsedRule(
                    Status: status,
                    Passed: kind == GroupKind.Passed,
                    Text: rule.Name,
                    Name: counts.Success ? rule.Name[..counts.Index].TrimEnd() : rule.Name,
                    Reported: counts.Success ? int.Parse(counts.Groups[1].Value) : null,
                    Inspected: counts.Success ? int.Parse(counts.Groups[2].Value) : null,
                    Instances: rule.Children.Select(i => i.Name).ToArray()));
            }
        }

        if (total <= 0 || total != passed + failed + ignored || rules.Count != total)
            throw new InvalidOperationException("结果树缺少规则。");

        return new ParsedResultTree(passed, failed, ignored, total, rules.ToArray(), groups.Select(g => g.Name).ToArray());
    }
}

#if !OFFLINE_TESTS
public sealed partial class SwWorker
{
    // Verified against DFMXpress\dfmaddin.tlb: IDFMEngine dispinterface (GUID 3915914a-db23-4dbb-89b6-1e4ecec0b02f)
    [ComImport, Guid("3915914a-db23-4dbb-89b6-1e4ecec0b02f"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    internal interface IDfmXpressEngine
    {
        [DispId(1)] void InvokeValidator();
        [DispId(9)] void StartDFMExpress();
        [DispId(10)] void SetPartType([MarshalAs(UnmanagedType.BStr)] string iStrPartType);
    }

    static void InvokeDfmSetPartType(object engine, string comPartType)
    {
        if (engine is IDfmXpressEngine typed)
            typed.SetPartType(comPartType);
        else
            Dispatch(engine, "SetPartType", comPartType);
    }

    static void InvokeDfmValidator(object engine)
    {
        if (engine is IDfmXpressEngine typed)
            typed.InvokeValidator();
        else
            Dispatch(engine, "InvokeValidator");
    }

    static void InvokeDfmStart(object engine)
    {
        if (engine is IDfmXpressEngine typed)
            typed.StartDFMExpress();
        else
            Dispatch(engine, "StartDFMExpress");
    }

    // DFMResult is an ActiveX task pane. Bind only this pane's control set in the connected SW frame.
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

    static readonly Dictionary<string, int> DfmProcesses = new()
    {
        ["milling"] = 7067,
        ["turning"] = 7068,
        ["sheet-metal"] = 7097,
        ["injection"] = 7151
    };

    static string? DfmProcess(nint pane) => DfmProcesses.Keys.SingleOrDefault(key =>
        ControlMessage(GetDlgItem(pane, DfmProcesses[key]), 0xF0) == 1); // BM_GETCHECK

    static DfmXpressLogic.TreeNode ToDfmTreeNode(ControlNode node) =>
        new(node.Id, node.Name, node.Children.Select(ToDfmTreeNode).ToArray());

    static object DfmResult(
        string document,
        nint pane,
        int pid,
        string action,
        string? process,
        int previousRoot,
        string engineName = "DFMXpress",
        string executionPath = "ui_tree",
        string? comFallbackDiagnostic = null)
    {
        var rawGroups = ReadTree(GetDlgItem(pane, 6002), pid);
        var parsed = DfmXpressLogic.ParseResultTree(rawGroups.Select(ToDfmTreeNode).ToArray(), previousRoot);
        var rules = parsed.Rules.Select(r => new
        {
            passed = r.Passed,
            status = r.Status,
            text = r.Text,
            name = r.Name,
            reported = r.Reported,
            inspected = r.Inspected,
            instances = r.Instances
        }).ToArray();
        return new
        {
            action,
            document,
            engine = engineName,
            executionPath,
            source = "DFMResult",
            analysisVerified = action == "run",
            process,
            comFallbackDiagnostic,
            description = ControlText(GetDlgItem(pane, 7016)),
            passed = parsed.Passed,
            failed = parsed.Failed,
            ignored = parsed.Ignored,
            total = parsed.Total,
            rules,
            currentResultOnly = action != "run",
            groups = parsed.Groups
        };
    }

    object RunDfm(string document, object engine, string action, string process, bool confirm)
    {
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
            InvokeDfmStart(engine);
            var timer = Stopwatch.StartNew();
            while ((pane = DfmPanel(pid, frame)) == 0 && timer.ElapsedMilliseconds < 4000)
                Thread.Sleep(70);
        }
        EnsureActive();
        nint tree = GetDlgItem(pane, 6002);
        int previous = IsWindowVisible(tree) ? TreeId(tree, ControlMessage(tree, 0x110A)) : 0;
        nint radio = GetDlgItem(pane, 7067);
        Need(!IsWindowVisible(radio), "请先结束 DFMXpress 设置编辑。");

        string? restoreUi = null;
        string? restoreComProcess = null;
        string? comFallbackDiagnostic = null;
        Exception? primaryError = null;
        try
        {
            // Priority 1: Native IDFMEngine COM path (SetPartType + InvokeValidator)
            string? priorProcess = DfmProcess(pane);
            bool comUpdated = false;
            try
            {
                if (process != "current")
                {
                    Need(DfmXpressLogic.TryMapComPartType(process, out string comPartType),
                        $"未知 DFMXpress 制造过程 {process}。");
                    if (priorProcess != null && !string.Equals(priorProcess, process, StringComparison.OrdinalIgnoreCase))
                        restoreComProcess = priorProcess;
                    InvokeDfmSetPartType(engine, comPartType);
                }
                InvokeDfmValidator(engine);
                var comWatch = Stopwatch.StartNew();
                while (comWatch.ElapsedMilliseconds < 15000)
                {
                    if (WindowOf(pane, pid) && IsWindowEnabled(frame) && IsWindowVisible(tree) &&
                        TreeId(tree, ControlMessage(tree, 0x110A)) != previous)
                    {
                        comUpdated = true;
                        break;
                    }
                    Thread.Sleep(80);
                }
                if (!comUpdated)
                    comFallbackDiagnostic = "IDFMEngine.InvokeValidator 未在超时内刷新结果树，已回退至控件点击路径。";
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x800706BA))
            {
                throw;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or MissingMemberException)
            {
                comFallbackDiagnostic = $"IDFMEngine COM 路径不可用：{ex.Message}";
            }

            if (comUpdated)
            {
                EnsureActive();
                return DfmResult(document, pane, pid, action, process == "current" ? DfmProcess(pane) : process,
                    previous, engineName: "DFMXpress", executionPath: "com_native", comFallbackDiagnostic: null);
            }

            // Priority 2: Seamless UI click fallback (requires Simplified Chinese UI only when clicking UI controls)
            RequireSimplifiedChineseUi(App, "DFMXpress");
            restoreComProcess = null;
            if (process != "current")
            {
                Click(218);
                Need(IsWindowVisible(radio), "DFMXpress 未切换至制造过程。");
                restoreUi = DfmProcess(pane) ?? throw new InvalidOperationException("无法确定原制造过程。");
                if (restoreUi != process) Click(DfmProcesses[process]);
                Need(DfmProcess(pane) == process, "未切换到指定制造过程。");
            }
            Click(204, 120000);
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 5000 && (!IsWindowVisible(tree) ||
                TreeId(tree, ControlMessage(tree, 0x110A)) == previous)) Thread.Sleep(70);
            EnsureActive();
            return DfmResult(document, pane, pid, action, process == "current" ? DfmProcess(pane) : process,
                previous, engineName: "DFMXpress", executionPath: "ui_fallback", comFallbackDiagnostic: comFallbackDiagnostic);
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
                if (restoreComProcess != null && DfmXpressLogic.TryMapComPartType(restoreComProcess, out string origComType))
                {
                    try { InvokeDfmSetPartType(engine, origComType); } catch { }
                }
                if (restoreUi != null && WindowOf(pane, pid) && IsWindowVisible(pane) && IsWindowEnabled(frame))
                {
                    if (restoreUi != process)
                    {
                        if (!IsWindowVisible(radio)) Click(218);
                        Click(DfmProcesses[restoreUi]);
                        Need(DfmProcess(pane) == restoreUi, "DFMXpress 制造过程未恢复。");
                    }
                    if (IsWindowVisible(radio)) Click(218);
                }
            }, "DFMXpress 制造过程恢复失败");
        }
    }
}
#endif
