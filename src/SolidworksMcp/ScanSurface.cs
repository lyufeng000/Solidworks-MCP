using System.Diagnostics;
using System.Text.RegularExpressions;
#if !OFFLINE_TESTS
using SolidWorks.Interop.sldworks;
#endif

namespace SolidworksMcp;

internal static class ScanSurfaceLogic
{
    static readonly Regex MnemonicSuffixRegex = new(@"\(&[A-Za-z0-9]\)$", RegexOptions.Compiled);
    static readonly Regex SurfaceCountRegex = new(
        @"(?:曲面数|Surface\s+count|Number\s+of\s+surfaces|Surfaces)\s*[：:]\s*[1-9][0-9]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly string[] WizardTitles = ["曲面向导", "Surface Wizard"];
    internal static readonly string[] WelcomePageTitles = ["欢迎", "Welcome"];
    internal static readonly string[] ModePageTitles = ["生成实体/曲面", "Surface Creation", "Create Solid/Surface"];
    internal static readonly string[] AutoOptionLabels = ["自动生成", "Automatic Creation", "Automatic"];
    internal static readonly string[] SettingsPageTitles = ["自动生成曲面", "Automatic Creation", "Automatic Surface Creation"];
    internal static readonly string[] PreviewButtonLabels = ["更新预览", "Update Preview"];
    internal static readonly string[] FinishPageTitles = ["模型完成", "Model Complete", "Completion"];

    internal static string NormalizeLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string trimmed = MnemonicSuffixRegex.Replace(text.Trim(), "");
        return trimmed.Replace("&", "").Trim();
    }

    internal static bool MatchesAnyLabel(string? actual, IEnumerable<string> expectedLabels)
    {
        string norm = NormalizeLabel(actual);
        if (norm.Length == 0) return false;
        return expectedLabels.Any(e => string.Equals(norm, NormalizeLabel(e), StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsSurfaceWizardTitle(string? title) =>
        MatchesAnyLabel(title, WizardTitles);

    internal static bool MatchesFacetCount(string? infoText, int expectedFacets)
    {
        if (string.IsNullOrWhiteSpace(infoText) || expectedFacets <= 0) return false;
        return Regex.IsMatch(
            infoText,
            $@"(?:面数|Facets|Faces|Number\s+of\s+faces|Triangles)\s*[：:]\s*{expectedFacets}(?!\d)",
            RegexOptions.IgnoreCase);
    }

    internal static bool HasPositiveSurfaceCount(string? infoText) =>
        !string.IsNullOrWhiteSpace(infoText) && SurfaceCountRegex.IsMatch(infoText);

    internal static bool IsSolidModelCompleteMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains("实体模型已完成", StringComparison.Ordinal)
            || message.Contains("solid model is complete", StringComparison.OrdinalIgnoreCase)
            || message.Contains("model is complete", StringComparison.OrdinalIgnoreCase)
            || message.Contains("surface model is complete", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSupportedWizardUiLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        string norm = language.Trim().ToLowerInvariant();
        return norm is "chinese-simplified" or "chinese_simplified" or "zh-cn" or "zh_cn" or "zh-hans"
            or "english" or "en" or "en-us" or "en_us";
    }
}

#if !OFFLINE_TESTS
public sealed partial class SwWorker
{
    object SurfaceWizard(IModelDoc2 doc, object plugin, ScanSummary input, int? detail)
    {
        Need(detail == null || detail is >= 0 and <= 100, "detail 是曲面细节百分比，0..100。");
        string? uiLang = null;
        try { uiLang = App.GetCurrentLanguage(); } catch { }
        Need(ScanSurfaceLogic.IsSupportedWizardUiLanguage(uiLang),
            $"ScanTo3D 曲面向导仅支持简体中文或英文 SOLIDWORKS 界面（当前界面语言：{uiLang ?? "未知"}）。");
        var meshes = PartNodes(doc).Where(f => f.GetTypeName2() == "MacroFeature").ToArray();
        Need(input.ClosedOriented && input.EnclosedVolumeMm3 > 0 && MeshCounts(doc).Length == 1 &&
            meshes.Length == 1 && Items(((IPartDoc)doc).GetBodies2(-1, false)).Length == 0,
            "自动生成要求单一封闭、方向一致的网格，零件中不能有其它宏特征或实体、曲面。");
        int pid = App.GetProcessID();
        var frame = (nint)App.IFrameObject().GetHWndx64();

        void Check()
        {
            Need(WindowOf(frame, pid) && IsWindowEnabled(frame) && Same(App.ActiveDoc, doc),
                "活动零件发生变化或窗口被阻塞。");
            App.GetRunningCommandInfo(out _, out var title, out bool active);
            string name = (doc.Extension.GetActivePropertyManagerPage() ?? "").Replace("_c", "");
            Need(active && ScanSurfaceLogic.IsSurfaceWizardTitle(title) && name is "DveApiPage2" or "uiDveApiPage2",
                "不能确认当前为 ScanTo3D 曲面向导。");
        }

        nint Page(string[] titles, int timeout = 10000)
        {
            var label = AwaitControl(() => ChildControls(frame, pid).SingleOrDefault(h => GetDlgCtrlID(h) == 5085 &&
                ControlClass(h) == "Button" && ScanSurfaceLogic.MatchesAnyLabel(ControlText(h), titles)),
                titles[0], timeout);
            AwaitControl(() => IsWindowEnabled(frame) ? frame : 0, "ScanTo3D 进度结束", timeout);
            Check();
            return GetParent(label);
        }
        nint Button(int id) => ChildControls(frame, pid).Single(h => GetDlgCtrlID(h) == id && ControlClass(h) == "Button");
        void Next(nint page)
        {
            Check();
            var next = Button(5725);
            Need(WindowOf(page, pid) && IsWindowVisible(page) && IsWindowEnabled(next) &&
                PostMessage(next, 0xF5, 0, 0), "曲面向导未接受下一步。");
        }
        doc.ClearSelection2(true);
        Need(Convert.ToInt32(ReadMember(plugin, "SurfaceWizardUpdate")) == 1, "ScanTo3D 曲面向导当前不可用。");
        Dispatch(plugin, "SurfaceWizard");
        bool accepted = false;
        try
        {
            var welcome = Page(ScanSurfaceLogic.WelcomePageTitles);
            Need(meshes[0].Select2(false, 0), "未选中网格。");
            var list = ChildControls(welcome, pid).Single(h => GetDlgCtrlID(h) == 8535 && ControlClass(h) == "ListBox");
            Need(ControlMessage(list, 0x18B) == 1 &&
                 ScanSurfaceLogic.MatchesFacetCount(ControlText(GetDlgItem(welcome, 5086)), input.Facets),
                "向导中的网格与读取数据不符。");
            Next(welcome);
            var mode = Page(ScanSurfaceLogic.ModePageTitles);
            var auto = GetDlgItem(mode, 5760);
            Need(ScanSurfaceLogic.MatchesAnyLabel(ControlText(auto), ScanSurfaceLogic.AutoOptionLabels), "未找到自动生成选项。");
            if (ControlMessage(auto, 0xF0) != 1) PanelClick(frame, auto, pid);
            Need(ControlMessage(auto, 0xF0) == 1, "曲面向导未选中自动生成。");
            Next(mode);
            var settings = Page(ScanSurfaceLogic.SettingsPageTitles, 30000);
            var slider = GetDlgItem(settings, 5760);
            Need(ControlClass(slider) == "msctls_trackbar32" && ControlMessage(slider, 1025) == 0 &&
                ControlMessage(slider, 1026) == 100, "无法确认曲面细节范围。");
            if (detail.HasValue && ControlMessage(slider, 1024) != detail.Value)
            {
                ControlMessage(slider, 1029, 1, detail.Value); // TBM_SETPOS
                ControlMessage(settings, 0x114, (detail.Value << 16) | 4, slider); // TB_THUMBPOSITION
                ControlMessage(settings, 0x114, 8, slider); // TB_ENDTRACK
                var preview = GetDlgItem(settings, 5761);
                Need(ScanSurfaceLogic.MatchesAnyLabel(ControlText(preview), ScanSurfaceLogic.PreviewButtonLabels), "曲面更新控件不一致。");
                string previousInfo = ControlText(GetDlgItem(settings, 5086));
                Need(PostMessage(preview, 0xF5, 0, 0), "曲面预览未接受。");
                bool sawTransition = false;
                string? stableInfo = null;
                long stableSince = 0;
                var triggerClock = Stopwatch.StartNew();
                AwaitControl(() =>
                {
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
                    bool hasCount = ScanSurfaceLogic.HasPositiveSurfaceCount(info);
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
                Need(ControlMessage(slider, 1024) == detail.Value, "曲面细节读回不一致。");
            }
            int resolution = (int)ControlMessage(slider, 1024);
            Next(settings);
            var finish = Page(ScanSurfaceLogic.FinishPageTitles, 120000);
            string message = ControlText(GetDlgItem(finish, 5086));
            Need(ScanSurfaceLogic.IsSolidModelCompleteMessage(message) && !IsWindowEnabled(Button(5725)),
                $"插件未确认实体。{message}");
            Check();
            Need(RunKnownCommand(doc, SwKnownCommand.PmOK, allowActiveCommand: true, requireEnabled: false),
                "曲面向导未确认完成。");
            accepted = true;
            AwaitControl(() => !IsWindowVisible(finish) && IsWindowEnabled(frame) ? frame : 0, "向导退出", 15000);
            Need(Same(App.ActiveDoc, doc) && RunningCommandInfo() == null, "向导退出后激活的零件不符。");
            bool rebuild = doc.ForceRebuild3(false);
            var solid = MeasureBody(FeatureWorksBody(doc));
            var created = PartNodes(doc).Where(IsImported).ToArray();
            Need(created.Length == 1, "未确认新建的实体特征。");
            int error = created[0].GetErrorCode2(out bool warning);
            double volumeDeltaMm3 = solid.VolumeMm3 - input.EnclosedVolumeMm3!.Value;
            return new
            {
                action = "surface",
                document = Ref(doc),
                engine = "ScanTo3D",
                resolution,
                message,
                input,
                feature = created[0].Name,
                solid,
                volumeDeltaMm3,
                volumeDeltaPercent = volumeDeltaMm3 / input.EnclosedVolumeMm3 * 100,
                rebuild,
                error,
                warning,
                saved = false,
                verified = rebuild && error == 0 && solid.Faces > 0,
                revisionWarning = RevisionBaselineWarning()
            };
        }
        finally
        {
            if (!accepted && IsWindowEnabled(frame))
            {
                try
                {
                    Check();
                    RunKnownCommand(doc, SwKnownCommand.PmCancel, allowActiveCommand: true, requireEnabled: false);
                }
                catch { /* Do not dismiss another page or suppress the original failure. */ }
            }
        }
    }
}
#endif
