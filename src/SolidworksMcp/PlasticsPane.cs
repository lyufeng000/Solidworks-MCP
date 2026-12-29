using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    [StructLayout(LayoutKind.Sequential)]
    struct ControlRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetClientRect(nint handle, out ControlRect rect);

    static bool HasArea(nint handle) => GetClientRect(handle, out var r) && r.Right > r.Left && r.Bottom > r.Top;

    // The add-in exposes fixed ToolbarCB_* / ToolbarEN_* pairs, but several CAD-domain
    // actions only exist in its tree. Resolve those by control identity and accessible name.
    sealed class PlasticsPane
    {
        readonly ISldWorks app;
        readonly IModelDoc2 model;
        readonly object plugin;
        readonly PlasticsStudyFiles files;
        readonly int pid;
        readonly nint frame;

        internal PlasticsPane(ISldWorks app, IModelDoc2 model, object plugin, PlasticsStudyFiles files)
        {
            RequireSimplifiedChineseUi(app, "SOLIDWORKS Plastics");
            this.app = app;
            this.model = model;
            this.plugin = plugin;
            this.files = files;
            pid = app.GetProcessID();
            var frameObj = app.IFrameObject() ?? throw new InvalidOperationException("无法获取 SOLIDWORKS 主窗口句柄。");
            frame = (nint)frameObj.GetHWndx64();
        }
        internal long OperationStarted { private get; set; }
        internal Action<string>? OnStep { get; set; }
        internal List<object> Dialogs { get; } = new();
        internal bool Enabled(string name) => Convert.ToInt32(ReadMember(plugin, "ToolbarEN_" + name)) == 1;
        void Active()
        {
            Need(WindowOf(frame,pid) && IsWindowEnabled(frame) && app.GetProcessID() == pid &&
                Same(app.ActiveDoc,model) && model.GetPathName().Equals(files.Model, StringComparison.OrdinalIgnoreCase) &&
                model.ConfigurationManager.ActiveConfiguration.Name == files.Config, "活动模型、配置或窗口已更改。");
        }

        internal void Start(string name)
        {
            Active();
            Need(string.IsNullOrEmpty(model.Extension.GetActivePropertyManagerPage()) && Enabled(name),
                $"Plastics 未启用 {name}。请先结束编辑并检查算例和授权。");
            Dispatch(plugin, "ToolbarCB_" + name);
        }

        static bool Named(string name, params string[] choices) => choices.Contains(name.Trim(),StringComparer.OrdinalIgnoreCase);

        internal (nint Handle, ControlNode[] Roots) Tree()
        {
            ControlNode[] roots = [];
            bool IsStudyTree(nint h) =>
                WindowOf(h,pid) && IsChild(frame,h) && IsWindowVisible(h) && GetDlgCtrlID(h)==6043 &&
                ControlClass(h)=="SysTreeView32" && HasArea(h) && ControlClass(GetParent(h))=="#32770";

            nint FindTree()
            {
                // SW replaces both halves of its split pane while the new study is opening.
                var matches = ChildControls(frame,pid).Where(h => IsStudyTree(h) &&
                    // The solver enables result commands before the UI has finished laying out
                    // the result tree. Allow a slow *read* to finish without resending it.
                    ControlMessage(h,0x1110,timeout:10000)>0 && ControlMessage(h,0x1105,timeout:10000)>=5).ToArray();
                if (matches.Length!=1 || !IsStudyTree(matches[0])) return 0;
                var nodes = ReadTree(matches[0],pid);
                if (!IsStudyTree(matches[0]) || !nodes.Any(n=>Named(n.Name,"注塑单元","Injection Units")) ||
                    !nodes.Any(n=>Named(n.Name,"区域","Domains")) ||
                    !nodes.Any(n=>Named(n.Name,"边界条件","Boundary Conditions"))) return 0;
                roots = nodes;
                return matches[0];
            }
            nint tree = AwaitControl(() => PlasticsTreeProbe.Read(FindTree), "PlasticsManager 树");
            return (tree,roots);
        }

        internal static string[] Labels(ControlNode[] nodes) =>
            nodes.SelectMany(n=>new[]{n.Name}.Concat(Labels(n.Children))).ToArray();

        internal string[] VerifyNodes(params string[] parts)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                var names = Labels(Tree().Roots);
                if (parts.All(p=>names.Any(n=>n.Contains(p,StringComparison.OrdinalIgnoreCase)))) return names;
                Thread.Sleep(100);
            } while (clock.ElapsedMilliseconds < 4000);
            throw new InvalidOperationException("原生算例树未确认 " + string.Join(", ",parts));
        }

        static ControlNode Root(ControlNode[] nodes, params string[] names) =>
            nodes.SingleOrDefault(n=>Named(n.Name,names)) ?? throw new InvalidOperationException("没有唯一的 " + names[0] + " 节点。");

        nint Page(params string[] titles) => AwaitControl(() => ChildControls(frame,pid).Where(h =>
            GetDlgCtrlID(h) == 99 && ControlClass(h) == "Button" && Named(ControlText(h),titles))
            .Select(GetParent).SingleOrDefault(p=>ControlText(p) == "Dve sheet" &&
                ControlClass(GetDlgItem(p,4900)) == "Button"), titles[0]+" 属性页");

        nint OnPage(nint page,int id,string cls) => AwaitControl(() => ChildControls(page,pid)
            .SingleOrDefault(h=>GetDlgCtrlID(h)==id && ControlClass(h)==cls), $"Plastics {cls} {id}");

        void Accept(nint page)
        {
            Active();
            string? active=null;
            var started=Stopwatch.StartNew();
            do
            {
                active=model.Extension.GetActivePropertyManagerPage();
                if (active is "DveApiPage2" or "uiDveApiPage2_c") break;
                Thread.Sleep(80);
            } while (started.ElapsedMilliseconds < 3000);
            Need(WindowOf(page,pid) && IsWindowVisible(page) && IsChild(frame,page) && active is "DveApiPage2" or "uiDveApiPage2_c",
                $"请检查当前属性页 {ControlText(GetDlgItem(page,99))} ({active})。");
            var button = GetDlgItem(page,4900);
            Need(IsWindowEnabled(button) && IsWindowVisible(button) &&
                RunKnownCommand(app, null, model, SwKnownCommand.PmOK, allowActiveCommand: true, requireEnabled: false),
                "未接受 Plastics 属性页。");
            AwaitControl(() => !WindowOf(page,pid) || !IsWindowVisible(page) ? frame : 0, "已关闭的属性页", 12000);
            Active();
        }

        // This is only used immediately after creating a fresh study in an empty directory.
        // Any other prompt, or a different simulation change, is left for inspection.
        (bool Confirmed, string? Error) ConfirmSimulationChange(nint dialog, bool cool, long deadline, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || System.Environment.TickCount64 >= deadline)
                return (false, "读取仿真类型确认提示超时或已取消。");
            try
            {
                var element = AutomationElement.FromHandle(dialog);
                if (ct.IsCancellationRequested || System.Environment.TickCount64 >= deadline)
                    return (false, "读取仿真类型确认提示超时或已取消。");
                var nodes = element.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                    .Select(x => x.Current).Where(n => n.ProcessId == pid).ToArray();
                if (ct.IsCancellationRequested || System.Environment.TickCount64 >= deadline)
                    return (false, "读取仿真类型确认提示超时或已取消。");

                var contentNodes = nodes.Where(n => n.AutomationId == "ContentText").ToArray();
                if (contentNodes.Length != 1)
                    return (false, $"仿真类型确认弹窗中未找到唯一的 ContentText 控件（命中 {contentNodes.Length} 个）。");
                var content = contentNodes[0].Name ?? "";
                string line = Regex.Replace(content.Split('\n')[0], @"\s+", "").TrimEnd('。', '.');
                string expected = "您正试图将此算例的仿真类型从充填+保压修改为" + (cool ? "冷却+" : "") + "充填+保压+扭曲";
                if (line != expected)
                    return (false, $"仿真类型确认弹窗文案不匹配：实际 \"{line}\"，预期 \"{expected}\"。");

                var buttons = nodes.Where(n => n.AutomationId == "CommandButton_6" && n.IsEnabled && n.Name == "是(Y)").ToArray();
                if (buttons.Length != 1)
                    return (false, $"仿真类型确认弹窗中未找到唯一的 \"是(Y)\" 确认按钮（命中 {buttons.Length} 个）。");
                nint h = buttons[0].NativeWindowHandle;
                if (ct.IsCancellationRequested || System.Environment.TickCount64 >= deadline)
                    return (false, "点击仿真类型确认按钮前已超时或取消。");
                bool posted = WindowOf(dialog, pid) && ControlText(dialog) == "SOLIDWORKS Plastics" && WindowOf(h, pid) &&
                    IsChild(dialog, h) && ControlClass(h) == "Button" && IsWindowVisible(h) && IsWindowEnabled(h) &&
                    ControlText(h) == "是(&Y)" && PostMessage(dialog, 0x466, 6, 0); // TDM_CLICK_BUTTON / IDYES
                return posted ? (true, null) : (false, "仿真类型确认按钮校验或投递失败，请检查原生弹窗。");
            }
            catch (OperationCanceledException)
            {
                return (false, "读取仿真类型确认提示已取消。");
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException)
            {
                return (false, $"读取仿真类型确认弹窗 UIA 节点失败：{ex.Message}");
            }
        }

        internal void New(string stages)
        {
            Start("NewStudy");
            var page = Page("算例","Study");
            Need(ControlMessage(OnPage(page,5769,"Button"),0xf0)==1 && ControlMessage(OnPage(page,5762,"ComboBox"),0x147)==0,
                "需要单种材料、实体分析默认设置。");
            Accept(page);
            string description = Tree().Roots[1].Name;
            Need(description.Contains("充填 + 保压") || description.Contains("Fill + Pack",StringComparison.OrdinalIgnoreCase),
                "未能确认新算例的初始仿真类型。");
            if (stages=="fp") return;
            bool cool = stages=="cfpw";
            OnStep?.Invoke("simulation-start");
            Start("SimType");
            page=Page("仿真类型","Simulation Type");
            foreach (int i in new[]{0,1,2,3})
            {
                nint item=OnPage(page,5760+i,"Button");
                var needed = i!=0 || cool;
                bool check=ControlMessage(item,0xF0)==1;
                if (check!=needed)
                {
                    Need(needed && i is 0 or 3,"初始仿真类型不匹配。");
                    PanelClick(page,item,pid);
                }
                Need((ControlMessage(item,0xF0)==1)==needed,"无法设置请求的仿真类型。");
            }
            Active();
            nint accept=GetDlgItem(page,4900);
            Need(IsWindowVisible(accept) && IsWindowEnabled(accept) && PostMessage(accept,0xf5,0,0), "未提交仿真类型。");
            OnStep?.Invoke("simulation");
            bool confirmed=false;
            AwaitControl(() =>
            {
                if (!confirmed)
                {
                    var matchingDialogs = ToolWindows(pid, "#32770").Where(d =>
                    {
                        var label = new System.Text.StringBuilder(160);
                        GetWindowText(d, label, label.Capacity);
                        return label.ToString() == "SOLIDWORKS Plastics";
                    }).ToArray();
                    Need(matchingDialogs.Length <= 1, $"检测到 {matchingDialogs.Length} 个同标题 SOLIDWORKS Plastics 弹窗，无法自动确认。");
                    nint dialog = matchingDialogs.Length == 1 ? matchingDialogs[0] : 0;
                    if (dialog != 0)
                    {
                        Thread.Sleep(280);
                        Need(WindowOf(dialog, pid) && IsWindowVisible(dialog), "仿真类型提示已改变。");
                        using var cts = new CancellationTokenSource(2500);
                        long deadline = System.Environment.TickCount64 + 2400;
                        var task = Task.Run(() => ConfirmSimulationChange(dialog, cool, deadline, cts.Token), cts.Token);
                        if (!task.Wait(2500))
                        {
                            cts.Cancel();
                            throw new TimeoutException("读取 SOLIDWORKS Plastics 仿真类型确认弹窗超时（2500 ms），请检查原生窗口。");
                        }
                        var (ok, reason) = task.GetAwaiter().GetResult();
                        Need(ok, reason ?? "仿真类型确认提示不匹配，请检查。");
                        confirmed = true;
                        Dialogs.Add(new { step = "simulation", title = "SOLIDWORKS Plastics", handle = $"0x{dialog:X}", verified = true });
                        AwaitControl(() => !IsWindowVisible(dialog) ? frame : 0, "已关闭的仿真类型提示", 3000);
                    }
                }
                return !IsWindowVisible(page) && IsWindowEnabled(frame) ? frame : 0;
            }, "完成仿真类型切换");
            VerifyNodes(cool ? "冷却 + 充填 + 保压 + 扭曲" : "充填 + 保压 + 扭曲");
        }

        static string MaterialLabel(string name) => Regex.Replace(name.Trim(),@"^\d+\s+","").Trim();

        void ChooseMaterial(string dialogTitle, string db, string label)
        {
            // The main window can already be disabled while the material database is still loading.
            // Wait for the original request to complete. Do not invoke the menu a second time.
            long waitStartMs = System.Environment.TickCount64 - OperationStarted;
            var dialog=AwaitControl(()=>ToolWindows(pid,"#32770").SingleOrDefault(h=>
                ControlText(h)==dialogTitle && ControlClass(GetDlgItem(h,1))=="Button" &&
                ControlClass(GetDlgItem(h,2))=="Button"), dialogTitle + " 材料窗口", timeout: 20000);
            long readyMs = System.Environment.TickCount64 - OperationStarted;
            nint tree=AwaitControl(()=>ChildControls(dialog,pid).SingleOrDefault(h=>ControlClass(h)=="SysTreeView32" && HasArea(h)),
                "默认材料库");
            var accessible=ControlObject(tree);
            try
            {
                nint first=ControlMessage(tree,0x110A);
                Need(first!=0 && MaterialLabel(accessible.get_accName(TreeId(tree,first)))==db, "材料库首项与预期不符。");
                ControlNode? target=null;
                int count=0;
                for (nint item=ControlMessage(tree,0x110A,4,first); item!=0; item=ControlMessage(tree,0x110A,1,item))
                {
                    Need(++count<=1000,"材料库分类超出支持的范围。");
                    int id=TreeId(tree,item);
                    string name=accessible.get_accName(id);
                    if (MaterialLabel(name)!=label) continue;
                    Need(target==null,"材料名称不唯一。");
                    target=new(id,name,[]);
                }
                SelectTreeNode(tree,accessible,target ?? throw new InvalidOperationException("未找到指定材料 " + label));
            }
            finally { if (Marshal.IsComObject(accessible)) Marshal.ReleaseComObject(accessible); }
            nint ok=GetDlgItem(dialog,1);
            Need(ControlText(dialog)==dialogTitle && Named(ControlText(ok),"确定","OK"),"材料库对话框已改变。");
            PanelClick(dialog,ok,pid,15000);
            AwaitControl(()=>!IsWindowVisible(dialog) && IsWindowEnabled(frame) ? frame : 0, "接受材料后的模型");
            Dialogs.Add(new { step=dialogTitle switch {"聚合物"=>"polymer","冷却剂"=>"water",_=>"steel"},
                title=dialogTitle, handle=$"0x{dialog:X}", verified=true,
                waitStartMs, readyMs, restoredMs=System.Environment.TickCount64 - OperationStarted });
            Active();
        }

        internal void Polymer(string label)
        {
            Active();
            var (tree, nodes) = Tree();
            var units = Root(nodes, "注塑单元", "Injection Units").Children;
            Need(units.Length == 1, $"预期新建算例仅有 1 个注塑单元，实际找到 {units.Length} 个。");
            var unit = units[0];
            Need(unit.Name.Contains("未指定材料"), "只能给新建的单个空注塑单元指定材料。");
            TreeMenu(pid, frame, tree, unit, 2, "应用/编辑聚合物", "Apply/Edit Polymer");
            ChooseMaterial("聚合物", "Generic material", label);
            VerifyNodes("(-" + label.Split('/')[^1].Trim() + "-)");
        }

        void PickItem(object item,int mark, bool append, int count, nint list)
        {
            Active();
            var sm = (ISelectionMgr)model.SelectionManager;
            var data=sm.CreateSelectData();
            data.Mark=mark;
            bool ok = item switch {
                ISketchPoint pt => pt.Select4(append,data),
                ISketchSegment seg => seg.Select4(append,data),
                IEntity entity => entity.Select4(append,data),
                _ => false
            };
            // The page posts a focus change (inlet -> outlet) after receiving the CAD selection.
            // A transient marked selection alone does not imply a populated native list.
            Thread.Sleep(300);
            Need(ok && sm.GetSelectedObjectCount2(-1)==count && Same(sm.GetSelectedObject6(count,-1),item) &&
                 ControlMessage(list,0x18B)==1, "未能核实 Plastics 选择项。");
        }

        internal void Gate(object item)
        {
            model.ClearSelection2(true);
            Start("BCGeoInjectLocateCAD");
            nint page=Page("浇口","Injection Location");
            PickItem(item,0,false,1,OnPage(page,2556,"ListBox"));
            Accept(page);
            VerifyNodes("浇口-1");
        }

        void DomainCommand(int id,string label)
        {
            Active();
            var (tree,nodes)=Tree();
            var domains=Root(nodes,"区域","Domains");
            TreeMenu(pid,frame,tree,domains,id,label);
        }

        void DomainMaterial(string domain, string command, string title, string db, string material)
        {
            Active();
            var (tree, nodes) = Tree();
            var matches = Root(nodes, "区域", "Domains").Children.Where(n =>
                n.Name.StartsWith(domain, StringComparison.Ordinal) && n.Name.Contains("未指定材料")).ToArray();
            Need(matches.Length == 1, $"未找到唯一的待指定材料区域 \"{domain}\"（命中 {matches.Length} 个）。");
            var child = matches[0];
            OnStep?.Invoke(title == "冷却剂" ? "water" : "steel");
            TreeMenu(pid, frame, tree, child, 1, command);
            ChooseMaterial(title, db, material);
            VerifyNodes("(-" + material + "-)");
            OnStep?.Invoke(title == "冷却剂" ? "mold" : "inlet");
        }

        static double NumericBox(nint h)
        {
            var text=ControlText(h);
            if (!double.TryParse(text,NumberStyles.Float,CultureInfo.CurrentCulture,out var v) &&
                !double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out v) || !double.IsFinite(v))
                throw new InvalidOperationException("无法读取 Plastics 数值。");
            return v;
        }

        internal object Cooling(ISketchSegment line,bool reverse,string metal)
        {
            model.ClearSelection2(true);
            DomainCommand(170,"冷却水路");
            var page=Page("冷却水路");
            PickItem(line,0,false,1,OnPage(page,2556,"ListBox"));
            Need(ControlText(OnPage(page,5764,"ComboBox"))=="一般","冷却水路需要一般截面。");
            var profile=new[]{5770,5779}.Select(id=>NumericBox(OnPage(page,id,"Edit"))).ToArray();
            Accept(page);
            VerifyNodes("冷却水路 1");
            DomainMaterial("冷却水路 1","应用/编辑冷却剂","冷却剂","Coolant","Water");

            DomainCommand(1215,"虚拟模具");
            page=Page("虚拟模具");
            Need(ControlText(OnPage(page,5764,"ComboBox"))=="边界框","需要默认边界框。");
            double[] bounds=new[]{5768,5771,5775,5778,5782,5785}.Select(id=>NumericBox(OnPage(page,id,"Edit"))).ToArray();
            Accept(page);
            VerifyNodes("虚拟模具");
            DomainMaterial("虚拟模具","应用/编辑金属","模具","Mold Material",metal);

            model.ClearSelection2(true);
            var straight=Required<ISketchLine>(line,"直线水路");
            var a=straight.GetStartPoint2();
            var b=straight.GetEndPoint2();
            Start("BCGeoCoolantInputCAD");
            page=Page("冷却剂输入");
            var inlet = OnPage(page,2556,"ListBox");
            var outlet = OnPage(page,2652,"ListBox");
            Thread.Sleep(300);
            PickItem(reverse ? b : a,0,false,1,inlet);
            PickItem(reverse ? a : b,2,true,2,outlet);
            var selection=(ISelectionMgr)model.SelectionManager;
            Need(ControlMessage(inlet,0x18B)==1 && ControlMessage(outlet,0x18B)==1 &&
                selection.GetSelectedObjectMark(1)==1 && selection.GetSelectedObjectMark(2)==2 &&
                ControlText(OnPage(page,5766,"ComboBox")).Contains("cc/s"), "入口和出口或流量单位不匹配。");
            double flowCcSec=NumericBox(OnPage(page,5768,"Edit"));
            double inletTemperatureC=NumericBox(OnPage(page,5771,"Edit"));
            Accept(page);
            VerifyNodes("冷却剂输入-1");
            return new { profile, virtualMoldMm=bounds, metal, reverse, flowCcSec, inletTemperatureC, coolant="Water" };
        }

        internal void Mesh()
        {
            Start("CreateMesh");
            var page=Page("实体网络 - 四面体混合","实体网格 - 四面体混合","Solid Mesh - Tetrahedral Hybrid");
            Need(ControlMessage(OnPage(page,5789,"Button"),0xF0)==0 &&
                ControlText(OnPage(page,5766,"Static")).Any(char.IsDigit), "未确认网格预估值或网格设置。");
            Accept(page);
            AwaitControl(()=>files.HasMesh && files.IsBound && files.Mesh()!=null ? frame : 0,"绑定模型的三维网格",45000);
        }

        internal string[] Finish(string stages)
        {
            Active();
            if (!string.IsNullOrEmpty(model.Extension.GetActivePropertyManagerPage()))
            {
                var page=Page("结果","Results");
                Need(!IsWindowVisible(GetDlgItem(page,4903)), "非结果浏览页面。");
                Accept(page);
            }
            var commands = stages.Select(stage=>stage switch {
                'c'=>("ResCool","冷却结果"), 'f'=>("ResFlow","充填结果"), 'p'=>("ResPack","保压结果"),
                'w'=>("ResWarp","扭曲结果"), _=>throw new ArgumentException() }).ToArray();
            AwaitControl(()=>commands.All(command=>Enabled(command.Item1)) ? frame : 0,"已启用的原生结果命令",20000);
            return VerifyNodes(commands.Select(command=>command.Item2).ToArray());
        }
    }
}
