using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
#if HAS_FWORKS_INTEROP
using SolidWorks.Interop.fworks;
#endif

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record BodyMetrics(int Faces, int Edges, double VolumeMm3, double AreaMm2, double[] CenterMm, double[] BoxMm);
    static BodyMetrics MeasureBody(IBody2 body)
    {
        var m = (double[])body.GetMassProperties(1);
        Need(m.Length >= 5 && m.Take(5).All(double.IsFinite) && m[3] > 0 && m[4] > 0, "无法读取有效实体质量属性。");
        return new(body.GetFaceCount(), body.GetEdgeCount(), m[3] * 1e9, m[4] * 1e6,
            m.Take(3).Select(x => x * 1000).ToArray(), ExactBox(body));
    }

    static IBody2 FeatureWorksBody(IModelDoc2 part)
    {
        var solids = Items(((IPartDoc)part).GetBodies2(0, false));
        Need(solids.Length == 1 && Items(((IPartDoc)part).GetBodies2(1, false)).Length == 0,
            "FeatureWorks 目前要求一个实体且没有单独的曲面体。");
        return (IBody2)solids[0];
    }

    static IFeature[] PartNodes(IModelDoc2 model) =>
        Items(model.FeatureManager.GetFeatures(true)).OfType<IFeature>().ToArray();

    static bool IsImported(IFeature f) => f.GetTypeName2() == "BaseBody";

    static bool IsResultFeature(IFeature f) => f.GetTypeName2() is
        "ICE" or "Boss" or "BossThin" or "Extrusion" or "Cut" or "CutThin" or "Revolution" or
        "RevCut" or "HoleWzd" or "Hole" or "Fillet" or "Chamfer" or "Rib" or "Draft" or
        "LPattern" or "CirPattern" or "MirrorPattern" or "SMBaseFlange" or "SheetMetal" or "EdgeFlange";

    static object[] RecognizedNodes(IModelDoc2 model) =>
        PartNodes(model).Where(IsResultFeature).Select(f =>
        {
            int code = f.GetErrorCode2(out bool warning);
            return new { name = f.Name, type = f.GetTypeName2(), kind = f.GetTypeName(), code, warning };
        }).ToArray();

    bool HasFWorksInterop() => catalog.Interfaces.ContainsKey("IFeatureWorksApp");

    const string FeatureWorksProgId = "FeatureWorks.FeatureWorksApp";
    const string FeatureWorksFallbackClsid = "{7CF8CA03-1DCE-11D1-A89B-0020AF351FA9}";

    object? EnsureFeatureWorksAddInObject(out int? loadCode, out string? diagnostic)
    {
        loadCode = null;
        diagnostic = null;
        var existing = App.GetAddInObject(FeatureWorksProgId);
        if (existing != null) return existing;

        var file = Path.Combine(App.GetExecutablePath(), "fworks", "fworks.dll");
        if (!File.Exists(file))
        {
            diagnostic = "未安装 FeatureWorks（缺少 fworks\\fworks.dll）。";
            return null;
        }
        string clsid = SwCompatibility.RegisteredClass(FeatureWorksProgId)?.ToUpperInvariant() ?? FeatureWorksFallbackClsid;
        int rc = LoadOptionalAddIn(clsid, file);
        loadCode = rc;
        var loaded = App.GetAddInObject(FeatureWorksProgId);
        if (loaded == null)
            diagnostic = $"加载 FeatureWorks 返回 {rc}，未取得 FeatureWorks.FeatureWorksApp 回调对象。";
        return loaded;
    }

    sealed record FeatureWorksComAttempt(
        bool Succeeded,
        int RecognizedCount,
        bool FeaturesCreated,
        int RecognitionMask,
        short CreationOptions,
        string? Diagnostic);

    static readonly string[] ComAutomaticFeatures = ["extrude", "volume", "revolve", "hole", "fillet-chamfer", "rib"];

    static class FeatureWorksComBridge
    {
#if HAS_FWORKS_INTEROP
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static FeatureWorksComAttempt TryRecognizeAutomatic(object addInObject)
        {
            if (addInObject is not IFeatureWorksApp fw)
                return new(false, 0, false, 0, 0, "FeatureWorks 回调对象未实现 IFeatureWorksApp。");

            int mask = (int)(
                fwAutomaticRecognitionOptions_e.fwExtrudeOption |
                fwAutomaticRecognitionOptions_e.fwVolume |
                fwAutomaticRecognitionOptions_e.fwRevolve |
                fwAutomaticRecognitionOptions_e.fwHoles |
                fwAutomaticRecognitionOptions_e.fwChamfils |
                fwAutomaticRecognitionOptions_e.fwRibs);
            short createOptions = (short)fwFeatureCreationOptions_e.fwAddConstraintsToSketch;
            short advancedOptions = (short)(
                fwAdvancedOptions_e.fwAdvAddConstraintsToSketch |
                fwAdvancedOptions_e.fwAdvAllowWizardHoleRecognition);

            try { fw.SetAdvancedOptions(advancedOptions); }
            catch (COMException) { /* Non-fatal; proceed with current advanced options. */ }

            int recognized = fw.RecognizeFeatureAutomatic(mask);
            if (recognized <= 0)
            {
                return new(false, recognized, false, mask, createOptions,
                    $"IFeatureWorksApp.RecognizeFeatureAutomatic(0x{mask:X}) 返回 {recognized}（可能受空 Tables 节点或前置状态阻断）。");
            }

            bool created = fw.CreateFeatures(createOptions);
            if (!created)
            {
                return new(false, recognized, false, mask, createOptions,
                    $"IFeatureWorksApp.CreateFeatures({createOptions}) 返回 false（已识别 {recognized} 个特征）。");
            }

            return new(true, recognized, true, mask, createOptions, null);
        }
#else
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static FeatureWorksComAttempt TryRecognizeAutomatic(object _) =>
            new(false, 0, false, 0, 0, "当前构建未包含 SolidWorks.Interop.fworks 编译引用。");
#endif
    }

    // Stage only the requested solid. The wizard can remove unsupported nodes, change
    // the active part, or add a separate part. Never start it in a caller's document.
    IModelDoc2 FeatureWorksInput(string? path, string? document)
    {
        var prior = Items(App.GetDocuments());
        IModelDoc2 stage;
        if (path != null)
        {
            path = Absolute(path);
            Need(File.Exists(path) && Path.GetExtension(path).ToLowerInvariant() is ".x_t" or ".x_b",
                "path 需要存在的 Parasolid .x_t 或 .x_b 文件。");
            string name = Path.GetFileNameWithoutExtension(path);
            Need(!prior.OfType<IModelDoc2>().Any(d => new[] { name, name + ".sldprt", Path.GetFileName(path) }
                .Contains(d.GetTitle(), StringComparer.OrdinalIgnoreCase)), "已有同名文档，请避免重用。");
            int err = 0;
            stage = Required<IModelDoc2>(App.LoadFile4(path, "r", null, ref err), $"导入 Parasolid ({err})");
            Need(err == 0, $"导入返回 {err}，请检查新文档。");
        }
        else
        {
            var source = Document(document!);
            Need(source is IPartDoc && source.SketchManager.ActiveSketch == null, "需要退出草图的活动零件。");
            var copy = Required<IBody2>(FeatureWorksBody(source).Copy2(true), "复制单实体");
            var template = App.GetDocumentTemplate(1, "", 0, 0, 0);
            Need(File.Exists(template), "未找到默认零件模板。");
            stage = Required<IModelDoc2>(App.NewDocument(template, 0, 0, 0), "新建 FeatureWorks 工作零件");
            Need(!prior.Any(x => Same(x, stage)) && Same(App.ActiveDoc, stage) && stage is IPartDoc &&
                Items(((IPartDoc)stage).GetBodies2(-1, false)).Length == 0, "工作零件应为全新的空零件。");
            ownedDocuments.Add(Ref(stage));
            Required<IFeature>(((IPartDoc)stage).CreateFeatureFromBody3(copy, false, 0), "插入独立实体");
        }
        Need(!prior.Any(x => Same(x, stage)) && Same(App.ActiveDoc, stage) && stage is IPartDoc &&
            stage.GetPathName().Length == 0, "未得到独立未保存的零件。");
        ownedDocuments.Add(Ref(stage));
        return stage;
    }

    NativeCommand FeatureWorksCommand()
    {
        NativeCommand? Find() => FrameCommands(App).SingleOrDefault(x =>
            x.Parent == "FeatureWorks" && x.Title is "识别特征" or "Recognize Features");
        var addIn = EnsureFeatureWorksAddInObject(out int? rc, out string? diag);
        Need(addIn != null, diag ?? $"未取得 FeatureWorks 回调。加载状态 {rc}。");
        return Find() ?? throw new InvalidOperationException($"FeatureWorks 没有提供识别命令。加载状态 {rc}。");
    }
    static readonly string[] AutomaticFeatures = ["extrude", "volume", "draft", "revolve", "hole", "fillet-chamfer", "rib"];

    sealed record FwPage(IModelDoc2 Model, string[] Options, string? TablesDialog);
    FwPage StartFeatureWorks(IModelDoc2 stage, NativeCommand command)
    {
        RequireSimplifiedChineseUi(App, "FeatureWorks");
        int pid = App.GetProcessID();
        var frame = (nint)App.IFrameObject().GetHWndx64();
        var old = Items(App.GetDocuments());
        stage.ClearSelection2(true);
        var tables = PartNodes(stage).SingleOrDefault(f => f.GetTypeName2() == "ConfigTableFolder");
        bool defaultTable = false;
        if (tables?.Name == "Tables" && tables.GetFirstSubFeature() is IFeature sub &&
            sub.GetTypeName2() == "NativeConfigurationTableFeature" && sub.GetNextSubFeature() == null)
            defaultTable = !stage.Extension.HasDesignTable() && stage.GetConfigurationCount() == 1;
        string? dialog = null;
        DispatchMenu(stage, command);
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 30000)
        {
            var popup = ToolWindows(pid, "#32770").FirstOrDefault(h => ControlText(h) == "FeatureWorks");
            if (popup != 0)
            {
                string handle = $"0x{popup:X}";
                if (dialog == handle) { Thread.Sleep(40); continue; }
                // 2026's default ConfigTableFolder blocks automatic recognition even for a new import.
                // Accept this ONE known warning on our scratch part. Never accept a list of other nodes.
                nint Child(int id) => GetDlgItem(popup, id);
                var unexpected = ControlText(Child(1296)).Trim();
                Need(dialog == null && defaultTable && !IsWindowEnabled(frame) && WindowOf(popup, pid) &&
                    IsWindowEnabled(popup) && ControlClass(Child(1296)) == "Edit" && unexpected == "Tables" &&
                    ControlClass(Child(1299)) == "Edit" && ControlText(Child(1299)).Trim() == "" &&
                    ControlText(Child(1301)) == "以下特征不受 FeatureWorks 支持。" &&
                    ControlMessage(Child(1297), 0xF0) == 1 && ControlText(Child(1)) == "确定" &&
                    ControlClass(Child(1)) == "Button" && IsWindowEnabled(Child(1)) && IsWindowVisible(Child(1)),
                    $"未自动确认 FeatureWorks 窗口。请核对不支持的特征 {unexpected}。");
                Need(PostMessage(Child(1), 0xF5, 0, 0), "未能确认默认表文件夹提示。");
                dialog = handle;
            }
            else if (IsWindowEnabled(frame))
            {
                var auto = ChildControls(frame, pid).FirstOrDefault(h => GetDlgCtrlID(h) == 5761 &&
                    ControlClass(h) == "Button" && ControlText(h) == "自动(&A)");
                if (auto != 0)
                {
                    var page = GetParent(auto);
                    App.GetRunningCommandInfo(out _, out var title, out var active);
                    var model = Required<IModelDoc2>(App.ActiveDoc, "FeatureWorks 活动零件");
                    if (!active || title != "FeatureWorks") { Thread.Sleep(70); continue; }
                    var name = model.Extension.GetActivePropertyManagerPage()?.Replace("_c", "");
                    var selections = ((ISelectionMgr)model.SelectionManager).GetSelectedObjectCount2(-1);
                    bool source = Same(model, stage), known = old.Any(x => Same(x, model));
                    bool matching = name is "uiDveApiPage2" or "DveApiPage2";
                    if ((!matching || selections != 0 || (known && !source)) && watch.ElapsedMilliseconds < 9000)
                    {
                        Thread.Sleep(100);
                        continue;
                    }
                    Need(model is IPartDoc && string.IsNullOrEmpty(model.GetPathName()) && (source || !known) &&
                        matching && selections == 0,
                        $"未确认 FeatureWorks 工作零件。{name}，选择 {selections}，工作零件 {source}，已有 {known}，零件 {model is IPartDoc}。");
                    ownedDocuments.Add(Ref(model));
                    bool Selected(int id)
                    {
                        var h = GetDlgItem(page, id);
                        Need(WindowOf(h, pid) && IsWindowVisible(h) && ControlClass(h) == "Button", "自动识别面板已变化。");
                        return ControlMessage(h, 0xF0) == 1;
                    }
                    Need(Selected(5761) && Selected(5763), "请使用 FeatureWorks 的自动、标准特征模式。");
                    var options = AutomaticFeatures.Where((_, i) => Selected(5765 + i)).ToArray();
                    Need(options.Length > 0, "未选择自动识别的特征类型。");
                    return new(model, options, dialog);
                }
            }
            Thread.Sleep(55);
        }
        throw new TimeoutException("没有确认 FeatureWorks 自动识别页，请检查原生窗口。");
    }

    void FinishFeatureWorks(FwPage page, int timeoutSeconds)
    {
        var clock = Stopwatch.StartNew();
        var frame = (nint)App.IFrameObject().GetHWndx64();
        App.GetRunningCommandInfo(out _, out var title, out var active);
        Need(active && title == "FeatureWorks" && IsWindowEnabled(frame) && Same(App.ActiveDoc, page.Model) &&
             RunKnownCommand(page.Model, SwKnownCommand.PmOK, allowActiveCommand: true, requireEnabled: false),
             "未能确认 FeatureWorks 属性页。");
        // PmOK can return before the last sketches/fillets are added. Demand a stable
        // native tree outside edit mode, with at least one new editable feature.
        string previous = "";
        long changed = 0;
        while (clock.Elapsed.TotalSeconds < timeoutSeconds)
        {
            Thread.Sleep(250);
            if (!IsWindowEnabled(frame)) { previous = ""; continue; }
            var model = page.Model;
            Need(Same(App.ActiveDoc, model), "识别期间活动零件发生变化，请检查结果。");
            if (RunningCommandInfo() != null || model.SketchManager.ActiveSketch != null)
            {
                previous = "";
                continue;
            }
            var all = PartNodes(model);
            if (!all.Any(IsResultFeature)) { previous = ""; continue; }
            var now = string.Join("|", all.Select(f => f.Name));
            if (now != previous) { previous = now; changed = clock.ElapsedMilliseconds; continue; }
            if (clock.ElapsedMilliseconds - changed >= 1600) return;
        }
        throw new TimeoutException("未观察到可编辑特征或命令仍在运行。请检查 FeatureWorks，勿直接重试。");
    }

    bool TryFeatureWorksCom(IModelDoc2 stage, out IModelDoc2? comResultDoc, out string? diagnostic)
    {
        comResultDoc = null;
        diagnostic = null;
        if (!HasFWorksInterop())
        {
            diagnostic = "未加载 SolidWorks.Interop.fworks.dll，已回退至 UI 自动化路径。";
            return false;
        }
        var addIn = EnsureFeatureWorksAddInObject(out _, out string? loadDiag);
        if (addIn == null)
        {
            diagnostic = loadDiag ?? "未取得 FeatureWorks.FeatureWorksApp 回调对象，已回退至 UI 自动化路径。";
            return false;
        }

        var priorDocs = Items(App.GetDocuments());
        stage.ClearSelection2(true);

        // SW 2026 imports can include a default empty ConfigTableFolder("Tables") that triggers a
        // synchronous modal prompt inside IFeatureWorksApp.RecognizeFeatureAutomatic().
        // Spawn a tightly scoped Win32 watcher ONLY for that single known default-Tables dialog.
        bool hasDefaultEmptyTables = false;
        var tables = PartNodes(stage).SingleOrDefault(f => f.GetTypeName2() == "ConfigTableFolder");
        if (tables?.Name == "Tables" && tables.GetFirstSubFeature() is IFeature sub &&
            sub.GetTypeName2() == "NativeConfigurationTableFeature" && sub.GetNextSubFeature() == null)
        {
            hasDefaultEmptyTables = !stage.Extension.HasDesignTable() && stage.GetConfigurationCount() == 1;
        }

        int pid = App.GetProcessID();
        nint frame = (nint)App.IFrameObject().GetHWndx64();
        CancellationTokenSource? tablesWatcherCts = null;
        Task? tablesWatcherTask = null;
        if (hasDefaultEmptyTables)
        {
            tablesWatcherCts = new CancellationTokenSource();
            var token = tablesWatcherCts.Token;
            tablesWatcherTask = Task.Run(() =>
            {
                bool confirmedOnce = false;
                var watch = Stopwatch.StartNew();
                while (!token.IsCancellationRequested && !confirmedOnce && watch.ElapsedMilliseconds < 30000)
                {
                    try
                    {
                        var popup = ToolWindows(pid, "#32770").FirstOrDefault(h => ControlText(h) == "FeatureWorks");
                        if (popup != 0 && !IsWindowEnabled(frame) && WindowOf(popup, pid) && IsWindowEnabled(popup))
                        {
                            nint Child(int id) => GetDlgItem(popup, id);
                            string unexpected = ControlText(Child(1296)).Trim();
                            string msg = ControlText(Child(1301));
                            bool knownTablesPrompt =
                                ControlClass(Child(1296)) == "Edit" && unexpected == "Tables" &&
                                ControlClass(Child(1299)) == "Edit" && ControlText(Child(1299)).Trim() == "" &&
                                (msg == "以下特征不受 FeatureWorks 支持。" ||
                                 msg.Contains("not supported by FeatureWorks", StringComparison.OrdinalIgnoreCase)) &&
                                ControlMessage(Child(1297), 0xF0) == 1 &&
                                ControlClass(Child(1)) == "Button" && IsWindowEnabled(Child(1)) && IsWindowVisible(Child(1));
                            if (knownTablesPrompt)
                            {
                                PostMessage(Child(1), 0xF5, 0, 0);
                                confirmedOnce = true;
                                break;
                            }
                        }
                    }
                    catch { }
                    Thread.Sleep(50);
                }
            }, token);
        }

        FeatureWorksComAttempt attempt;
        try
        {
            attempt = FeatureWorksComBridge.TryRecognizeAutomatic(addIn);
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x800706BA))
        {
            throw;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or MissingMethodException)
        {
            diagnostic = $"FeatureWorks 原生 COM 调用异常：{ex.Message}";
            return false;
        }
        finally
        {
            if (tablesWatcherCts != null)
            {
                try { tablesWatcherCts.Cancel(); } catch { }
                try { tablesWatcherTask?.Wait(1500); } catch { }
                tablesWatcherCts.Dispose();
            }
        }

        if (!attempt.Succeeded)
        {
            diagnostic = attempt.Diagnostic ?? "FeatureWorks 原生 COM 自动识别未完成。";
            return false;
        }

        var candidate = App.ActiveDoc as IModelDoc2 ?? stage;
        if (!Same(candidate, stage) && candidate is IPartDoc && string.IsNullOrEmpty(candidate.GetPathName()) &&
            !priorDocs.Any(x => Same(x, candidate)))
        {
            ownedDocuments.Add(Ref(candidate));
        }

        if (candidate is not IPartDoc candidatePart)
        {
            diagnostic = "FeatureWorks 原生 COM 返回后活动文档不是零件。";
            return false;
        }

        candidate.ForceRebuild3(false);
        var solids = Items(candidatePart.GetBodies2(0, false));
        var surfaces = Items(candidatePart.GetBodies2(1, false));
        var editable = PartNodes(candidate).Where(IsResultFeature).ToArray();
        if (solids.Length != 1 || surfaces.Length != 0 || editable.Length == 0)
        {
            diagnostic = $"FeatureWorks 原生 COM 未生成有效单实体可编辑特征（solids={solids.Length}, surfaces={surfaces.Length}, features={editable.Length}）。";
            if (!Same(candidate, stage) && ownedDocuments.Contains(Ref(candidate)) && string.IsNullOrEmpty(candidate.GetPathName()))
            {
                try { Close(Ref(candidate), true); } catch { }
            }
            return false;
        }

        comResultDoc = candidate;
        return true;
    }

    public object FeatureWorks(string action, string? document, string? path, bool confirm, int timeoutSeconds)
    {
        if (action == "read")
        {
            Need(document != null && path == null, "read 需要 document。");
            var part = Document(document!, false);
            Need(part is IPartDoc, "需要零件文档。");
            return new
            {
                action,
                document,
                solids = Items(((IPartDoc)part).GetBodies2(0, false)).Cast<IBody2>().Select(MeasureBody).ToArray(),
                imported = PartNodes(part).Where(IsImported).Select(f => f.Name).ToArray(),
                features = RecognizedNodes(part)
            };
        }
        Need(action == "recognize" && (document == null) != (path == null) && confirm &&
             timeoutSeconds is >= 10 and <= 900, "recognize 需要 document 或 path 二选一、confirm=true 和 10..900 秒的超时。");
        Need(SwCompatibility.BuildMajor == 34 && App.Visible && RunningCommandInfo() == null, "需要可见且空闲的 SOLIDWORKS 2026。");
        return WithCamGuard(() =>
        {
            IModelDoc2? sourceDoc = document != null ? Document(document, false) : null;
            IModelDoc2? stage = null;
            IModelDoc2? comResultDoc = null;
            FwPage? page = null;
            bool succeeded = false;
            Exception? primaryError = null;
            try
            {
                stage = FeatureWorksInput(path, document);
                var before = MeasureBody(FeatureWorksBody(stage));
                Need(PartNodes(stage).Count(IsImported) == 1, "未得到单一导入特征。");

                bool usedCom = TryFeatureWorksCom(stage, out comResultDoc, out string? comFallbackDiagnostic);
                if (!usedCom)
                {
                    // Ensure stage is clean before entering UI fallback.
                    bool stageClean = Items(App.GetDocuments()).Any(x => Same(x, stage))
                        && PartNodes(stage).Count(IsImported) == 1
                        && !PartNodes(stage).Any(IsResultFeature);
                    if (!stageClean)
                    {
                        if (Items(App.GetDocuments()).Any(x => Same(x, stage)) && ownedDocuments.Contains(Ref(stage)) &&
                            string.IsNullOrEmpty(stage.GetPathName()))
                        {
                            try { Close(Ref(stage), true); } catch { }
                        }
                        if (sourceDoc != null && !Same(App.ActiveDoc, sourceDoc))
                            Activate(Ref(sourceDoc));
                        stage = FeatureWorksInput(path, document);
                        before = MeasureBody(FeatureWorksBody(stage));
                        Need(PartNodes(stage).Count(IsImported) == 1, "未得到单一导入特征。");
                    }
                    else if (!Same(App.ActiveDoc, stage))
                    {
                        Activate(Ref(stage));
                    }

                    page = StartFeatureWorks(stage, FeatureWorksCommand());
                    FinishFeatureWorks(page, timeoutSeconds);
                }

                var result = usedCom ? comResultDoc! : page!.Model;
                var rebuild = result.ForceRebuild3(false);
                var after = MeasureBody(FeatureWorksBody(result));
                var editable = RecognizedNodes(result);
                var residual = PartNodes(result).Where(IsImported).Select(f => f.Name).ToArray();
                var errors = Features(result).Select(f =>
                {
                    int code = f.GetErrorCode2(out var warning);
                    return new { name = f.Name, code, warning };
                }).Where(f => f.code != 0).ToArray();
                double volumeDifferenceMm3 = after.VolumeMm3 - before.VolumeMm3;
                double areaDifferenceMm2 = after.AreaMm2 - before.AreaMm2;
                double maxDeviationMm = before.CenterMm.Concat(before.BoxMm)
                    .Zip(after.CenterMm.Concat(after.BoxMm), (a, b) => Math.Abs(a - b)).Max();
                bool metricsMatch = Math.Abs(volumeDifferenceMm3) <= before.VolumeMm3 * 1e-6 &&
                    Math.Abs(areaDifferenceMm2) <= before.AreaMm2 * 1e-6 && maxDeviationMm <= 0.001;
                var id = Ref(result);
                bool closedStage = false;
                if (!Same(stage, result) && Items(App.GetDocuments()).Any(x => Same(stage, x)) &&
                    ownedDocuments.Contains(Ref(stage)) && stage.GetPathName().Length == 0)
                {
                    Close(Ref(stage), true);
                    closedStage = true;
                    if (!Same(result, App.ActiveDoc)) Activate(id);
                }
                succeeded = true;
                return new
                {
                    action,
                    document = id,
                    source = document,
                    path,
                    saved = false,
                    closedStage,
                    processId = App.GetProcessID(),
                    engine = usedCom ? "featureworks_com" : "FeatureWorks",
                    mode = "automatic-standard",
                    options = usedCom ? ComAutomaticFeatures : page!.Options,
                    tablesDialog = usedCom ? null : page!.TablesDialog,
                    comFallbackDiagnostic,
                    before,
                    after,
                    volumeDifferenceMm3,
                    areaDifferenceMm2,
                    maxDeviationMm,
                    metricsMatch,
                    rebuild,
                    errors,
                    residual,
                    features = editable,
                    count = editable.Length,
                    verified = rebuild && metricsMatch && residual.Length == 0 && editable.Length != 0 && !errors.Any(e => !e.warning),
                    revisionWarning = RevisionBaselineWarning()
                };
            }
            catch (Exception ex)
            {
                primaryError = ex;
                throw;
            }
            finally
            {
                if (!succeeded)
                {
                    RunCleanup(primaryError, () =>
                    {
                        var frameObj = App.IFrameObject();
                        nint frame = frameObj != null ? (nint)frameObj.GetHWndx64() : 0;
                        if (frame != 0 && IsWindowEnabled(frame))
                        {
                            try
                            {
                                App.GetRunningCommandInfo(out _, out var cmdTitle, out var cmdActive);
                                string? pmp = (App.ActiveDoc as IModelDoc2)?.Extension.GetActivePropertyManagerPage();
                                if ((cmdActive && cmdTitle == "FeatureWorks") ||
                                    (pmp != null && pmp.Contains("DveApiPage", StringComparison.OrdinalIgnoreCase)))
                                {
                                    RunKnownCommand(App.ActiveDoc as IModelDoc2, SwKnownCommand.PmCancel,
                                        allowActiveCommand: true, requireEnabled: false);
                                    var wait = Stopwatch.StartNew();
                                    while (wait.ElapsedMilliseconds < 3000)
                                    {
                                        App.GetRunningCommandInfo(out _, out var tNow, out var aNow);
                                        if (!aNow || tNow != "FeatureWorks") break;
                                        Thread.Sleep(75);
                                    }
                                }
                            }
                            catch { }
                        }

                        var candidates = new List<IModelDoc2>();
                        if (comResultDoc != null) candidates.Add(comResultDoc);
                        if (page?.Model != null && !candidates.Any(c => Same(c, page.Model))) candidates.Add(page.Model);
                        if (stage != null && !candidates.Any(c => Same(c, stage))) candidates.Add(stage);
                        foreach (var tempDoc in candidates)
                        {
                            try
                            {
                                if (sourceDoc != null && Same(tempDoc, sourceDoc)) continue;
                                if (!Items(App.GetDocuments()).Any(x => Same(tempDoc, x))) continue;
                                string tempId = Ref(tempDoc);
                                if (!ownedDocuments.Contains(tempId)) continue;
                                if (!string.IsNullOrEmpty(tempDoc.GetPathName())) continue;
                                if (frame != 0 && !IsWindowEnabled(frame)) continue;
                                Close(tempId, discardChanges: true);
                            }
                            catch { }
                        }
                    }, "FeatureWorks 失败后取消属性页或清理临时零件失败");
                }
            }
        }, allowExisting: document != null);
    }
}
