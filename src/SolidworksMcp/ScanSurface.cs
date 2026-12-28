using System.Diagnostics;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    object SurfaceWizard(IModelDoc2 doc, object plugin, ScanSummary input, int? detail)
    {
        Need(detail == null || detail is >= 0 and <= 100, "detail 是曲面细节百分比，0..100。");
        RequireSimplifiedChineseUi(App, "ScanTo3D 曲面向导");
        var meshes = PartNodes(doc).Where(f => f.GetTypeName2() == "MacroFeature").ToArray();
        Need(input.ClosedOriented && input.EnclosedVolumeMm3 > 0 && MeshCounts(doc).Length == 1 &&
            meshes.Length == 1 && Items(((IPartDoc)doc).GetBodies2(-1, false)).Length == 0,
            "自动生成要求单一封闭、方向一致的网格，零件中不能有其它宏特征或实体、曲面。");
        int pid = App.GetProcessID();
        var frame = (nint)App.IFrameObject().GetHWndx64();

        void Check()
        {
            Need(WindowOf(frame,pid) && IsWindowEnabled(frame) && Same(App.ActiveDoc,doc),
                "活动零件发生变化或窗口被阻塞。");
            App.GetRunningCommandInfo(out _, out var title, out bool active);
            string name = (doc.Extension.GetActivePropertyManagerPage() ?? "").Replace("_c","");
            Need(active && title == "曲面向导" && name is "DveApiPage2" or "uiDveApiPage2",
                "不能确认当前为 ScanTo3D 曲面向导。");
        }

        nint Page(string title, int timeout = 10000)
        {
            var label = AwaitControl(() => ChildControls(frame,pid).SingleOrDefault(h => GetDlgCtrlID(h) == 5085 &&
                ControlClass(h) == "Button" && ControlText(h) == title), title, timeout);
            AwaitControl(() => IsWindowEnabled(frame) ? frame : 0, "ScanTo3D 进度结束", timeout);
            Check();
            return GetParent(label);
        }
        nint Button(int id) => ChildControls(frame,pid).Single(h => GetDlgCtrlID(h) == id && ControlClass(h) == "Button");
        void Next(nint page)
        {
            Check();
            var next = Button(5725);
            Need(WindowOf(page,pid) && IsWindowVisible(page) && IsWindowEnabled(next) &&
                PostMessage(next, 0xF5, 0, 0), "曲面向导未接受下一步。");
        }
        doc.ClearSelection2(true);
        Need(Convert.ToInt32(ReadMember(plugin,"SurfaceWizardUpdate")) == 1, "ScanTo3D 曲面向导当前不可用。");
        Dispatch(plugin,"SurfaceWizard");
        bool accepted = false;
        try
        {
            var welcome = Page("欢迎(&W)");
            Need(meshes[0].Select2(false,0), "未选中网格。");
            var list = ChildControls(welcome,pid).Single(h => GetDlgCtrlID(h) == 8535 && ControlClass(h) == "ListBox");
            Need(ControlMessage(list,0x18B) == 1 && ControlText(GetDlgItem(welcome,5086)).Contains($"面数: {input.Facets}"),
                "向导中的网格与读取数据不符。");
            Next(welcome);
            var mode = Page("生成实体/曲面(&S)");
            var auto = GetDlgItem(mode,5760);
            Need(ControlText(auto) == "自动生成(&A)", "未找到自动生成选项。");
            if (ControlMessage(auto,0xF0) != 1) PanelClick(frame,auto,pid);
            Need(ControlMessage(auto,0xF0) == 1, "曲面向导未选中自动生成。");
            Next(mode);
            var settings = Page("自动生成曲面(&A)",30000);
            var slider = GetDlgItem(settings,5760);
            Need(ControlClass(slider) == "msctls_trackbar32" && ControlMessage(slider,1025) == 0 &&
                ControlMessage(slider,1026) == 100, "无法确认曲面细节范围。");
            if (detail.HasValue && ControlMessage(slider,1024) != detail.Value)
            {
                ControlMessage(slider,1029,1,detail.Value); // TBM_SETPOS
                ControlMessage(settings,0x114,(detail.Value<<16)|4,slider); // TB_THUMBPOSITION
                ControlMessage(settings,0x114,8,slider); // TB_ENDTRACK
                var preview = GetDlgItem(settings, 5761);
                Need(ControlText(preview) == "更新预览(&U)", "曲面更新控件不一致。");
                string previousInfo = ControlText(GetDlgItem(settings, 5086));
                Need(PostMessage(preview, 0xF5, 0, 0), "曲面预览未接受。");
                bool sawTransition = false;
                string? stableInfo = null;
                long stableSince = 0;
                var triggerClock = Stopwatch.StartNew();
                AwaitControl(() => {
                    if (!WindowOf(frame, pid) || !WindowOf(settings, pid) || !IsWindowVisible(settings))
                    {
                        sawTransition = true;
                        stableInfo = null;
                        return 0;
                    }
                    if (!IsWindowEnabled(frame) || !IsWindowEnabled(preview))
                    {
                        sawTransition = true;
                        stableInfo = null;
                        return 0;
                    }
                    string info = ControlText(GetDlgItem(settings, 5086));
                    bool hasCount = Regex.IsMatch(info, @"曲面数[：:]\s*[1-9][0-9]*");
                    if (!hasCount || !string.Equals(info, previousInfo, StringComparison.Ordinal))
                        sawTransition = true;
                    if (!hasCount)
                    {
                        stableInfo = null;
                        return 0;
                    }
                    if (!sawTransition && triggerClock.ElapsedMilliseconds < 1500)
                        return 0;
                    long now = triggerClock.ElapsedMilliseconds;
                    if (!string.Equals(stableInfo, info, StringComparison.Ordinal))
                    {
                        stableInfo = info;
                        stableSince = now;
                        return 0;
                    }
                    return now - stableSince >= 250 ? settings : 0;
                }, "ScanTo3D 曲面预览完成", 90000);
                Check();
                Need(ControlMessage(slider,1024) == detail.Value, "曲面细节读回不一致。");
            }
            int resolution = (int)ControlMessage(slider,1024);
            Next(settings);
            var finish = Page("模型完成(&M)",120000);
            string message = ControlText(GetDlgItem(finish,5086));
            Need(message.Contains("实体模型已完成") && !IsWindowEnabled(Button(5725)), $"插件未确认实体。{message}");
            Check();
            Need(App.RunCommand(-2, ""), "曲面向导未确认完成。");
            accepted = true;
            AwaitControl(() => !IsWindowVisible(finish) && IsWindowEnabled(frame) ? frame : 0, "向导退出",15000);
            Need(Same(App.ActiveDoc,doc) && RunningCommandInfo() == null, "向导退出后激活的零件不符。");
            bool rebuild = doc.ForceRebuild3(false);
            var solid = MeasureBody(FeatureWorksBody(doc));
            var created = PartNodes(doc).Where(IsImported).ToArray();
            Need(created.Length == 1, "未确认新建的实体特征。");
            int error = created[0].GetErrorCode2(out bool warning);
            double volumeDeltaMm3 = solid.VolumeMm3 - input.EnclosedVolumeMm3!.Value;
            return new { action = "surface", document = Ref(doc), engine = "ScanTo3D", resolution, message, input,
                feature = created[0].Name, solid, volumeDeltaMm3, volumeDeltaPercent = volumeDeltaMm3/input.EnclosedVolumeMm3*100,
                rebuild, error, warning, saved = false, verified = rebuild && error == 0 && solid.Faces > 0,
                revisionWarning = RevisionBaselineWarning() };
        }
        finally
        {
            if (!accepted && IsWindowEnabled(frame))
            {
                try { Check(); App.RunCommand(-1,""); }
                catch { /* Do not dismiss another page or suppress the original failure. */ }
            }
        }
    }
}
