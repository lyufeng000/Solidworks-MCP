using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swdimxpert;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const string TaClsid = "{EDC6832A-71BF-41F3-B1C9-38742EC78988}";
    const SwKnownCommand TaKnownCommand = SwKnownCommand.SwiftAddTaStudy;

    sealed record TolDimXpertFeatureSummary(string Name, int Type, int FaceCount);

    static class TolAnalystDimXpertBridge
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static TolDimXpertFeatureSummary[] AssemblyFeatures(IComponent2 component)
        {
            if (component.GetModelDoc2() is not IModelDoc2 doc) return [];
            var mgr = doc.Extension.get_DimXpertManager(component.ReferencedConfiguration, false);
            if (mgr?.DimXpertPart is not IDimXpertPart dx) return [];
            return Items(dx.GetFeatures())
                .Cast<IDimXpertFeature>()
                .Select(f => new TolDimXpertFeatureSummary(f.Name, (int)f.Type, f.GetFaceCount()))
                .ToArray();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object[] GetFeatureFaces(IComponent2 component, string featureName)
        {
            if (component.GetModelDoc2() is not IModelDoc2 doc) return [];
            var mgr = doc.Extension.get_DimXpertManager(component.ReferencedConfiguration, false);
            if (mgr?.DimXpertPart is not IDimXpertPart dx) return [];
            var feat = Items(dx.GetFeatures())
                .Cast<IDimXpertFeature>()
                .FirstOrDefault(f => string.Equals(f.Name, featureName, StringComparison.Ordinal));
            return feat != null ? Items(feat.GetFaces()) : [];
        }
    }

    TolDimXpertFeatureSummary[] ReadAssemblyDimXpertFeatures(IComponent2 component)
    {
        Need(HasDimXpertInterop(),
            "未加载 SolidWorks.Interop.swdimxpert.dll，请确认 SOLIDWORKS 安装目录 api\\redist\\SolidWorks.Interop.swdimxpert.dll 存在且可用。");
        return TolAnalystDimXpertBridge.AssemblyFeatures(component);
    }

    internal object TolStudy(string document, string action, string? fromFeature, string? toFeature,
        string fromBound, string toBound, string axis, string[]? sequence, string[][]? constraints, bool confirm)
    {
        var model = Document(document);
        Need(model is IAssemblyDoc, "TolAnalyst 需要活动装配体。");
        bool Loaded() => App.GetAddInObject(TaClsid) != null;
        if (action == "load")
        {
            if (!Loaded())
            {
                var file = Path.Combine(InspGeo.ResolveSwInstallDirectory(), "SwAddinTolAnalyst.dll");
                Need(File.Exists(file), "未安装 TolAnalyst。");
                var rc = LoadOptionalAddIn(TaClsid, file);
                Need(Loaded(), $"未获取 TolAnalyst，加载结果 {rc}。");
            }
            return new { action, document, loaded = true, version = CurrentRevision };
        }
        var components = Items(((IAssemblyDoc)model).GetComponents(true)).Cast<IComponent2>()
            .ToDictionary(c => c.Name2, StringComparer.Ordinal);
        var pane = new TaPane(App, catalog, model);
        if (action == "read")
        {
            Need(HasDimXpertInterop(),
                "未加载 SolidWorks.Interop.swdimxpert.dll，请确认 SOLIDWORKS 安装目录 api\\redist\\SolidWorks.Interop.swdimxpert.dll 存在且可用。");
            return new { action, document, loaded = Loaded(), page = model.Extension.GetActivePropertyManagerPage(),
                studies = pane.Studies(), components = components.Values.Select(c => new {
                    name = c.Name2, path = c.GetPathName(), configuration = c.ReferencedConfiguration,
                    features = ReadAssemblyDimXpertFeatures(c).Select(f => new { name = f.Name, type = f.Type,
                        feature = $"{f.Name}@{c.Name2}", faces = f.FaceCount }).ToArray()
                }).ToArray() };
        }
        Need(action == "solve" && confirm, "solve 需要 confirm=true，将创建新的 TolAnalyst 研究。");
        Need(HasDimXpertInterop(),
            "未加载 SolidWorks.Interop.swdimxpert.dll，请确认 SOLIDWORKS 安装目录 api\\redist\\SolidWorks.Interop.swdimxpert.dll 存在且可用。");
        Need(SwCompatibility.BuildMajor == 34 && Loaded(), "需要 SOLIDWORKS 2026 和已加载的 TolAnalyst。");
        RequireSimplifiedChineseUi(App, "TolAnalyst");
        Need(!model.IsOpenedReadOnly() && !string.IsNullOrEmpty(model.GetPathName()) &&
            model.SketchManager.ActiveSketch == null && string.IsNullOrEmpty(model.Extension.GetActivePropertyManagerPage()),
            "需要已有路径、可写且退出草图和属性页的装配体。");
        Need(Items(model.GetUnits()).FirstOrDefault() is { } unit && Convert.ToInt32(unit) == 0, "目前仅支持毫米装配体。");
        var order = sequence ?? [];
        Need(order.Length is >= 2 and <= 32 && order.Distinct().Count() == order.Length &&
            order.All(n => !string.IsNullOrEmpty(n) && components.ContainsKey(n)), "sequence 需要不重复的顶层零部件名称，首项为基体。");
        var features = order.SelectMany(n => ReadAssemblyDimXpertFeatures(components[n])
            .Select(f => (key: $"{f.Name}@{n}", part: components[n], featureName: f.Name))).ToDictionary(e => e.key);
        (IEntity Face, string Component) Target(string? name)
        {
            if (name == null || !features.TryGetValue(name, out var entry))
                throw new ArgumentException($"未找到 DimXpert 特征 {name}。请先 read。");
            var faces = TolAnalystDimXpertBridge.GetFeatureFaces(entry.part, entry.featureName);
            Need(faces.Length == 1, "测量端需要唯一关联面的 DimXpert 特征。");
            var face = entry.part.GetCorresponding(faces[0]) as IEntity;
            Need(face != null && Same(face.GetComponent(), entry.part), $"无法解析 {name} 的装配体面。");
            return (face!, entry.part.Name2);
        }
        var start = Target(fromFeature);
        var end = Target(toFeature);
        Need(start.Component != end.Component, "测量端需位于不同零部件。");
        int FromButton(string bound) => bound switch {
            "center" => 15635, "min" => 2283, "max" => 2284, _ => throw new ArgumentException("fromBound=center/min/max。") };
        int ToButton(string bound) => bound switch {
            "center" => 15636, "min" => 15637, "max" => 15638, _ => throw new ArgumentException("toBound=center/min/max。") };
        int axisButton = axis switch { "x" => 7493, "y" => 7494, "z" => 7495,
            _ => throw new ArgumentException("axis=x/y/z。") };
        int first = FromButton(fromBound), last = ToButton(toBound);
        var groups = order.Skip(1).ToDictionary(n => n, _ => new List<string[]>());
        foreach (var pair in constraints ?? [])
        {
            Need(pair is { Length: 2 } && pair.All(f => f != null && features.ContainsKey(f)),
                "constraints 每一项需要两个 特征名@零部件名。");
            string next = features[pair[0]].part.Name2, previous = features[pair[1]].part.Name2;
            Need(Array.IndexOf(order, next) > Array.IndexOf(order, previous), "约束第一端应为后装入的零部件。");
            groups[next].Add(pair);
        }
        Need(groups.Values.All(group => group.Count is >= 1 and <= 3 &&
            group.Select(p => string.Join("-", p)).Distinct().Count() == group.Count),
            "必须为基体外的每个零部件按主、次、第三顺序提供 1–3 对不同约束。");
        var before = pane.Studies();
        var dpi = SetThreadDpiAwarenessContext(-4);
        Need(dpi != 0, "无法确定视图坐标系。");
        bool editing = false;
        try
        {
            model.ClearSelection2(true);
            Need(RunKnownCommand(model, TaKnownCommand, allowActiveCommand: false, requireEnabled: true), "无法启动 TolAnalyst。");
            editing = true;
            pane.Measure(fromFeature!, start.Face, toFeature!, end.Face, first, last, axisButton);
            pane.Sequence(order.Select(n => components[n]).ToArray());
            var verified = pane.Constrain(order, groups);
            var results = pane.Solve();
            pane.Accept();
            editing = false;
            var added = pane.Studies().Except(before).ToArray();
            Need(model.GetSaveFlag() && added.Length == 1,
                "已接受求解，但未在 TolAnalyst 树中确认唯一新研究。请检查装配体，勿重复创建。");
            return new { action, document, study = added[0], fromFeature, toFeature, axis, fromBound, toBound,
                sequence, constraints = verified, results, saved = false, revisionWarning = RevisionBaselineWarning() };
        }
        finally
        {
            if (editing) pane.CancelIfActive();
            SetThreadDpiAwarenessContext(dpi);
        }
    }

    sealed class TaPane(ISldWorks app, ApiCatalog apiCatalog, IModelDoc2 model)
    {
        readonly int pid = app.GetProcessID();
        readonly nint frame = (nint)app.IFrameObject().GetHWndx64();
        readonly string config = model.ConfigurationManager.ActiveConfiguration.Name;
        readonly ISelectionMgr selection = (ISelectionMgr)model.SelectionManager;
        readonly int taCommandId = TryResolveKnownCommandId(apiCatalog, TaKnownCommand, out int resolvedTaCmd) ? resolvedTaCmd : 2801;

        internal string[] Studies()
        {
            // The two halves of a split DimXpertManager may both be hidden after Save.
            var title = Path.GetFileNameWithoutExtension(model.GetPathName());
            var found = new HashSet<string>();
            foreach (var h in ChildControls(frame, pid, false).Where(h => ControlClass(h) == "SysTreeView32"))
            {
                if (ControlMessage(h, 0x1105) is < 3 or > 4096) continue;
                var first = ControlMessage(h, 0x110A);
                if (first == 0 || ControlMessage(h, 0x110A, 1, first) != 0) continue;
                var view = ControlObject(h);
                try
                {
                    if (!title.Equals(view.get_accName(TreeId(h, first)), StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var study in ReadTree(h, pid, allowHidden: true).Single().Children)
                        if (study.Children.Any(n => n.Name is "结果" or "Results")) found.Add(study.Name);
                }
                finally { Marshal.ReleaseComObject(view); }
            }
            return found.Order().ToArray();
        }

        void Active()
        {
            Need(WindowOf(frame, pid) && IsWindowEnabled(frame) && Same(app.ActiveDoc, model) &&
                 model.ConfigurationManager.ActiveConfiguration.Name == config, "活动装配体、配置或窗口已更改。");
        }

        string Page() => (model.Extension.GetActivePropertyManagerPage() ?? "").Replace("_c", "");

        void AssertPage(string stage)
        {
            Active();
            app.GetRunningCommandInfo(out int cmd, out _, out bool active);
            var page = Page();
            Need(active && cmd == taCommandId && page == $"dtlTA{stage}Dve", $"预期 {stage}，当前 {cmd} / {page}。");
        }

        void WaitFor(string stage)
        {
            string expected = $"dtlTA{stage}Dve";
            var clock = Stopwatch.StartNew();
            while (Page() != expected && clock.ElapsedMilliseconds < 9000) Thread.Sleep(100);
            AssertPage(stage);
        }

        nint Find(int id, string cls) => ChildControls(frame, pid).SingleOrDefault(h =>
            GetDlgCtrlID(h) == id && ControlClass(h) == cls && HasArea(h));

        nint Control(int id, string cls) => AwaitControl(() => Find(id, cls), $"TolAnalyst {cls} {id}");

        void Next(string stage, string next)
        {
            AssertPage(stage);
            var button = Control(5725, "Button");
            Need(IsWindowEnabled(button) && WindowOf(button, pid) && PostMessage(button, 0xF5, 0, 0),
                $"无法从 {stage} 前进。{ControlText(Find(5086, "Static"))}");
            WaitFor(next);
        }

        void Choose(int id)
        {
            var button = Control(id, "Button");
            if (ControlMessage(button, 0xF0) == 1) return;
            PanelClick(frame, button, pid);
            Need(ControlMessage(button, 0xF0) == 1, $"未选中选项 {id}。");
        }

        void Selected(string name, int control, int mark)
        {
            var list = Control(control, "ListBox");
            var access = ControlObject(list);
            try
            {
                var labels = Enumerable.Range(1, access.accChildCount).Select(i => access.get_accName(i)).Distinct().ToArray();
                Need(labels.Length == 1 && labels[0] == name && selection.GetSelectedObjectCount2(mark) > 0,
                    $"测量端应为 {name}，实际为 {string.Join(", ", labels)}，选择标记 {mark}。");
            }
            finally { Marshal.ReleaseComObject(access); }
        }

        nint View() => (nint)((IModelView)model.ActiveView).GetViewHWndx64();

        internal void Measure(string from, IEntity start, string to, IEntity end, int first, int last, int axis)
        {
            WaitFor("Measurement");
            Control(2556, "ListBox");
            start.Select4(false, selection.CreateSelectData());
            Thread.Sleep(250);
            Selected(from, 2556, 1);
            end.Select4(true, selection.CreateSelectData());
            Thread.Sleep(250);
            Selected(to, 2558, 4);
            Selected(from, 2556, 1);
            Choose(first);
            Choose(last);
            // Axis controls are owner-drawn push buttons. BM_GETCHECK is always zero.
            // Enabled Next after placing the new dimension confirms a valid measurement.
            PanelClick(frame, Control(axis, "Button"), pid);
            Thread.Sleep(160);
            AssertPage("Measurement");
            if (GetForegroundWindow() != frame) SetForegroundWindow(frame);
            var view = View();
            Need(GetClientRect(view, out var rect) && rect.Right > 650 && rect.Bottom > 400, "需要展开模型视图。");
            // Locate the dimension label in the upper right quadrant of the active viewport.
            ViewClick(view, rect.Right * 71 / 100, rect.Bottom * 23 / 100);
            Thread.Sleep(300);
            Next("Measurement", "SimpleAssembly");
        }

        internal void Sequence(IComponent2[] components)
        {
            var list = Control(15641, "SysListView32");
            for (int i = 0; i < components.Length; i++)
            {
                AssertPage("SimpleAssembly");
                Need(ControlMessage(list, 0x1004) == i, "装配顺序已变更。");
                // Select4 can return false when the command consumes the selection immediately.
                components[i].Select4(i != 0, selection.CreateSelectData(), false);
                AwaitControl(() => ControlMessage(list, 0x1004) == i + 1 ? list : 0, components[i].Name2, 2500);
            }
            Next("SimpleAssembly", "Constraints");
        }

        internal object[] Constrain(string[] order, Dictionary<string,List<string[]>> groups)
        {
            var result = new List<object>();
            var list = Control(15641, "SysListView32");
            Need(ControlMessage(list, 0x1004) == order.Length, "约束列表数量与装配顺序不符。");
            var tree = Control(15725, "SysTreeView32");
            for (int row = 1; row < order.Length; row++)
            {
                AssertPage("Constraints");
                var a = ControlObject(list);
                try
                {
                    if (((int)a.get_accState(row + 1) & 2) == 0) a.accSelect(2, row + 1);
                    Thread.Sleep(200);
                    Need(((int)a.get_accState(row + 1) & 2) == 2, "未选中对应零部件。");
                }
                finally { Marshal.ReleaseComObject(a); }
                Need(ControlMessage(tree, 0x1105) == 0, "当前零部件已有约束。");
                model.ViewZoomtofit2();
                Thread.Sleep(400);
                var pairs = groups[order[row]];
                for (int i = 0; i < pairs.Count; i++)
                {
                    AssertPage("Constraints");
                    var pair = pairs[i];
                    AddConstraint(pair[0] + "-" + pair[1], i + 1);
                    AwaitControl(() => ControlMessage(tree, 0x1105) >= 3*(i+1) ? tree : 0, "约束树回读", 3000);
                    var roots = ReadTree(tree, pid);
                    var level = new[] { "主要约束", "第二约束", "第三约束" };
                    Need(roots.Length == i + 1 && roots[i].Name.StartsWith(level[i] + "-", StringComparison.Ordinal) &&
                         roots[i].Children.Select(c => c.Name).SequenceEqual(pair),
                         $"约束回读不符，预期 {level[i]} {pair[0]} - {pair[1]}，实际 {roots[^1].Name}。");
                    result.Add(new { level = i + 1, name = roots[i].Name, pair });
                }
            }
            return result.ToArray();
        }

        static object[] Contributors(ControlNode[] nodes) => nodes.Select(n =>
        {
            int cut = n.Name.LastIndexOf(" = ", StringComparison.Ordinal);
            var percent = cut > 0 && double.TryParse(n.Name[(cut + 3)..].TrimEnd('%').Replace(',', '.'),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && double.IsFinite(amount) ? (double?)amount : null;
            return (object)new { feature = cut > 0 ? n.Name[..cut] : n.Name, percent,
                references = n.Children.Select(c => c.Name).ToArray(), raw = n.Name };
        }).ToArray();

        internal object Solve()
        {
            Next("Constraints", "Results");
            var access = ControlObject(Control(15735, "SysListView32"));
            var values = new Dictionary<string,double>();
            try
            {
                var expected = new[] { "名义", "最小", "最大", "RSS 最小值", "RSS 最大值" };
                for (int i = 1; i <= expected.Length; i++)
                {
                    string label = (access.get_accName(i) ?? "").Trim().TrimEnd(':', '：');
                    string? text = access.get_accDescription(i);
                    if (label != expected[i-1] || !double.TryParse(text?.Replace(',', '.'), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                        throw new InvalidOperationException($"无法解析原生分析摘要 {label} {text}。");
                    values.Add(label, value);
                }
            }
            finally { Marshal.ReleaseComObject(access); }
            var tree = Control(15736, "SysTreeView32");
            Choose(7587);
            var min = Contributors(ReadTree(tree, pid));
            Choose(7588);
            var max = Contributors(ReadTree(tree, pid));
            Need(values["最小"] <= values["最大"] && values["RSS 最小值"] <= values["RSS 最大值"], "公差极限顺序无效。");
            return new { nominalMm = values["名义"], minMm = values["最小"], maxMm = values["最大"],
                rssMinMm = values["RSS 最小值"], rssMaxMm = values["RSS 最大值"],
                minContributors = min, maxContributors = max };
        }

        internal void Accept()
        {
            AssertPage("Results");
            Need(RunKnownCommand(app, apiCatalog, model, SwKnownCommand.PmOK, allowActiveCommand: true, requireEnabled: false),
                "TolAnalyst 未确认研究。");
            AwaitControl(() => Page() == "" ? frame : 0, "已关闭的 TolAnalyst 页面");
            Active();
        }

        internal void CancelIfActive()
        {
            try
            {
                Active();
                app.GetRunningCommandInfo(out var cmd, out _, out bool active);
                if (cmd == taCommandId && active && Page().StartsWith("dtlTA", StringComparison.Ordinal))
                    RunKnownCommand(app, apiCatalog, model, SwKnownCommand.PmCancel, allowActiveCommand: true, requireEnabled: false);
            }
            catch (Exception ex) { Console.Error.WriteLine("TolAnalyst 取消未核实。" + ex.Message); }
        }

        void ViewClick(nint view, int x, int y)
        {
            var local = new ScreenPoint { X = x, Y = y };
            string WindowInfo(nint hwnd)
            {
                GetWindowThreadProcessId(hwnd, out uint owner);
                return $"hwnd=0x{hwnd:X} pid={owner} class={ControlClass(hwnd)}";
            }
            Need(WindowOf(view, pid), $"TolAnalyst 目标进程不符 {WindowInfo(view)}");
            Need(IsChild(frame, view), $"TolAnalyst 视图不属于主窗口 {WindowInfo(view)}");
            Need(view == View(), $"TolAnalyst 活动视图已切换 {WindowInfo(view)}");
            var foreground = GetForegroundWindow();
            Need(foreground == frame, $"TolAnalyst 主窗口不在前台 {WindowInfo(foreground)}");
            Need(GetClientRect(view, out var rect) && x is > 0 and < 32768 && y is > 0 and < 32768 &&
                x < rect.Right && y < rect.Bottom,
                $"TolAnalyst 坐标越界 x={x} y={y} w={rect.Right} h={rect.Bottom} dpi={GetDpiForWindow(view)}");
            Need(ClientToScreen(view, ref local), $"TolAnalyst ClientToScreen 失败 x={x} y={y}");
            var hit = WindowFromPoint(local);
            Need(hit == view, $"TolAnalyst 点击位置被遮挡 x={x} y={y} dpi={GetDpiForWindow(view)} {WindowInfo(hit)}");
            nint pos = (y << 16) | x;
            ControlMessage(view, 0x200, 0, pos);
            Need(PostMessage(view, 0x201, 1, pos) && PostMessage(view, 0x202, 0, pos), "未完成视图选择。");
        }

        void AddConstraint(string expected, int level)
        {
            var view = View();
            Need(WindowOf(view, pid) && IsChild(frame, view) && GetForegroundWindow() == frame,
                "创建约束需要 SOLIDWORKS 前台模型窗口。");
            var tips = new HashSet<string>();
            var observations = new List<string>();
            string? lastCalloutDiagnostic = null;
            for (int pass = 0; pass < 2; pass++)
            {
                var scan = CaptureCalloutsWithDiagnostics(view);
                var candidates = scan.Callouts;
                if (candidates.Length == 0)
                    lastCalloutDiagnostic = scan.Diagnostic;
                Need(candidates.Length <= 64, "标注过多，请简化装配。");
                foreach (var bar in candidates)
                {
                    int x = pass == 0 ? (bar.Left + bar.Right + bar.Height * 4 / 3) / 2 : bar.Right - bar.Height / 3;
                    observations.Add($"{bar.Left}.{bar.Right}.{bar.Center}");
                    int y = bar.Center;
                    var target = new ScreenPoint { X = x, Y = y };
                    if (!ClientToScreen(view, ref target) || WindowFromPoint(target) != view) continue;
                    Need(GetForegroundWindow() == frame && WindowOf(view, pid), "SOLIDWORKS 视图失去焦点。");
                    Need(GetCursorPos(out var previous), "无法读取指针位置。");
                    try
                    {
                        if (ToolWindows(pid, "tooltips_class32").Length > 0)
                        {
                            Thread.Sleep(120);
                            if (ToolWindows(pid, "tooltips_class32").Length > 0) Thread.Sleep(280);
                        }
                        Need(SetCursorPos(target.X, target.Y), "无法定位标注。");
                        ControlMessage(view, 0x200, 0, (y << 16) | x);
                        var clock = Stopwatch.StartNew();
                        do
                        {
                            Thread.Sleep(75);
                            Need(GetCursorPos(out var p) && p.X == target.X && p.Y == target.Y &&
                                GetForegroundWindow() == frame, "指针或前台窗口已改变，停止创建约束。");
                            var tip = ToolWindows(pid, "tooltips_class32").SingleOrDefault(h => GetParent(h) == frame);
                            if (tip == 0) continue;
                            string actual = ControlText(tip);
                            if (actual == "") continue;
                            tips.Add(actual);
                            observations[^1] += "=" + actual;
                            if (actual != expected) break;
                            AssertPage("Constraints");
                            var current = CaptureCallouts(view);
                            if (!current.Contains(bar)) break;
                            int button = bar.Right + (2 * level - 1) * (bar.Height + 1) / 2;
                            Need(ControlText(tip) == expected && GetCursorPos(out p) && p.X == target.X && p.Y == target.Y,
                                "约束标注已改变。");
                            ViewClick(view, button, y);
                            Thread.Sleep(180);
                            return;
                        } while (clock.ElapsedMilliseconds < 1400);
                    }
                    finally
                    {
                        if (GetCursorPos(out var p) && p.X == target.X && p.Y == target.Y)
                            SetCursorPos(previous.X, previous.Y);
                    }
                }
                if (pass == 0) Thread.Sleep(320);
            }
            if (observations.Count == 0 && !string.IsNullOrWhiteSpace(lastCalloutDiagnostic))
                throw new InvalidOperationException($"未识别约束 {expected}。{lastCalloutDiagnostic}");
            throw new InvalidOperationException($"未识别约束 {expected}。可见标注 {string.Join(", ", tips)}。{string.Join(" ", observations)}");
        }
    }
}
