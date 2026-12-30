using System.Reflection;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    static IEnumerable<IView> SheetViews(IDrawingDoc drawing)
    {
        var sheet = Required<IView>(drawing.GetFirstView(), "当前图纸");
        for (var view = sheet.GetNextView() as IView; view != null; view = view.GetNextView() as IView)
            yield return view;
    }

    static IEnumerable<IDisplayDimension> ViewDimensions(IView view)
    {
        for (var d = view.GetFirstDisplayDimension6() as IDisplayDimension; d != null; d = d.GetNext5() as IDisplayDimension)
            yield return d;
    }

    const string InspectionTag = "SWCLI_Inspection_";

    static INote[] InspectionNotes(IDrawingDoc drawing) =>
        SheetViews(drawing).Prepend(Required<IView>(drawing.GetFirstView(), "图纸"))
            .SelectMany(v => Items(v.GetNotes()).OfType<INote>())
            .Where(n => n.TagName?.StartsWith(InspectionTag, StringComparison.Ordinal) == true).ToArray();

    static void MarkDimensions(IModelDoc2 doc, IDrawingDoc drawing, double width, double height)
    {
        Need(InspectionNotes(drawing).Length == 0, "本页已有 CLI 检验气泡，未重复标注。");
        var dimensions = SheetViews(drawing).SelectMany(ViewDimensions).ToArray();
        Need(dimensions.Length > 0, "本页没有可用尺寸。");
        var positions = dimensions.Select(d =>
        {
            var a = Required<IAnnotation>(d.GetAnnotation(), "尺寸注解");
            var pos = Items(a.GetPosition()).Select(Convert.ToDouble).ToArray();
            Need(pos.Length >= 2 && pos[0] >= 0 && pos[1] >= 0 && pos[0] <= width && pos[1] <= height, "尺寸不在图纸内。");
            return (X: pos[0] + (pos[0] + .021 > width ? -.015 : .015), Y: pos[1] + (pos[1] + .012 > height ? -.006 : .006));
        }).ToArray();
        doc.ClearSelection2(true);
        drawing.ActivateView("");
        for (int i = 0; i < dimensions.Length; i++)
        {
            var (text, balloonFit) = DrawingLogic.FormatInspectionBalloon(i + 1);
            var note = Required<INote>(doc.InsertNote(text), "创建编号");
            note.TagName = InspectionTag + text;
            Need(note.SetBalloon((int)swBalloonStyle_e.swBS_Circular, balloonFit), "设置气泡样式失败。");
            var annotation = Required<IAnnotation>(note.GetAnnotation(), "编号注解");
            Need(annotation.SetPosition2(positions[i].X, positions[i].Y, 0), "放置气泡失败。");
            doc.ClearSelection2(true);
        }
        Need(doc.EditRebuild3() && InspectionNotes(drawing).Length == dimensions.Length, "气泡回读不完整，检查当前页。");
    }

    public object Drawing(string document, string action, string? model, string viewName, double? x, double? y, double scale,
        string? parentView, string? label, double[]? sectionLineMm, bool reverse, double[]? centerMm, double? radiusMm, double[]? marginsMm, double gapMm,
        string? saveFolder = null, string? drawingStandard = null, string? template = null, bool confirm = false, CancellationToken ct = default)
    {
        string normalizedAction = (action ?? "").Trim().ToLowerInvariant();
        if (normalizedAction == "auto_probe")
        {
            if (!string.Equals(document?.Trim(), "session", StringComparison.OrdinalIgnoreCase))
                Document(document ?? "", active: false);
            var probe = InvokeBridgeJson("auto_drawing_probe", new { });
            return new
            {
                action = "auto_probe",
                document,
                engine = "sw_auto_drawings_inproc",
                probe,
                fallbackHint = "若 SWAutoDrawingsAddIn 或 ONNX 模型不可用，请改用常规 sw_drawing 工作流（view / section / detail / layout / dimensions）。"
            };
        }
        if (normalizedAction == "auto_generate")
        {
            Need(SwCompatibility.BuildMajor == 34, "auto_generate 仅支持 SOLIDWORKS 2026 的 SWAutoDrawingsAddIn。");
            string sourceHandle = !string.IsNullOrWhiteSpace(model) ? model! : (document ?? "");
            Need(!string.Equals(sourceHandle.Trim(), "session", StringComparison.OrdinalIgnoreCase),
                "auto_generate 需要已保存的零件或装配体文档句柄（通过 document 或 model 指定）。");
            var sourceDoc = Document(sourceHandle, active: false);
            Need(sourceDoc.GetType() is 1 or 2, "auto_generate 仅支持零件 (.sldprt) 或装配体 (.sldasm) 文档。");
            string modelPath = sourceDoc.GetPathName() ?? "";
            string? activeConfig = null;
            try { activeConfig = sourceDoc.ConfigurationManager?.ActiveConfiguration?.Name; } catch { }
            var spec = BridgeAddinHost.BuildAutoDrawingSpec(modelPath, activeConfig, saveFolder, drawingStandard, template, confirm);
            ct.ThrowIfCancellationRequested();
            VerifyCurrentSession();
            var enqueueRes = InvokeBridgeJsonRaw("auto_drawing_enqueue", new
            {
                specJson = spec.SpecJson,
                expectedOutputPath = spec.ExpectedOutputPath
            });
            bool enqueueOk = enqueueRes.TryGetProperty("ok", out var eqOkProp) && eqOkProp.ValueKind == System.Text.Json.JsonValueKind.True;
            if (!enqueueOk)
            {
                string eqStatus = enqueueRes.TryGetProperty("status", out var stProp) ? (stProp.GetString() ?? "EnqueueFailed") : "EnqueueFailed";
                string eqErr = enqueueRes.TryGetProperty("error", out var errProp) ? (errProp.GetString() ?? "入队失败") : "入队失败";
                throw new InvalidOperationException(
                    $"SW 2026 自动出图入队失败（status={eqStatus}）：{eqErr}。建议改用常规 sw_drawing 工作流（view / section / detail / layout / dimensions）。");
            }

            long watermark = enqueueRes.GetProperty("watermark").GetInt64();
            var swTimer = System.Diagnostics.Stopwatch.StartNew();
            const int pollTimeoutSeconds = 180;
            System.Text.Json.JsonElement pollRes = default;
            bool terminal = false;
            bool succeeded = false;
            string status = "Queued";
            string taskError = "";
            string outputPath = spec.ExpectedOutputPath;

            // Poll out-of-process so SLDWORKS.exe's main STA UI thread remains 100% unblocked
            // while SWAutoDrawingsAddIn runs its BackgroundWorker and WPF dispatcher.
            while (swTimer.Elapsed.TotalSeconds < pollTimeoutSeconds)
            {
                if (ct.WaitHandle.WaitOne(500))
                    throw new OperationCanceledException($"已停止等待，后台出图可能仍在运行，请检查 {spec.ExpectedOutputPath}，不要重复提交。", ct);
                pollRes = InvokeBridgeJsonRaw("auto_drawing_poll", new
                {
                    inputFilePath = modelPath,
                    expectedOutputPath = spec.ExpectedOutputPath,
                    watermark
                });
                if (pollRes.TryGetProperty("status", out var pSt) && pSt.ValueKind == System.Text.Json.JsonValueKind.String)
                    status = pSt.GetString() ?? status;
                if (pollRes.TryGetProperty("taskErrorDetails", out var pErr) && pErr.ValueKind == System.Text.Json.JsonValueKind.String)
                    taskError = pErr.GetString() ?? "";
                if (pollRes.TryGetProperty("outputPath", out var pOut) && pOut.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(pOut.GetString()))
                    outputPath = pOut.GetString()!;
                terminal = pollRes.TryGetProperty("terminal", out var pTerm) && pTerm.ValueKind == System.Text.Json.JsonValueKind.True;
                succeeded = pollRes.TryGetProperty("succeeded", out var pSucc) && pSucc.ValueKind == System.Text.Json.JsonValueKind.True;
                if (terminal)
                    break;
            }
            swTimer.Stop();

            if (!terminal)
            {
                throw new InvalidOperationException(
                    $"SW 2026 自动出图在 {pollTimeoutSeconds}s 内未到达终态（lastStatus={status}）。后台任务可能仍在运行，请先检查 {spec.ExpectedOutputPath}。");
            }
            if (!succeeded || !File.Exists(outputPath))
            {
                string detail = !string.IsNullOrWhiteSpace(taskError)
                    ? taskError
                    : (!File.Exists(outputPath) ? "未生成目标工程图文件" : $"任务以状态 {status} 结束");
                throw new InvalidOperationException(
                    $"SW 2026 自动出图未完成（status={status}）：{detail}。建议改用常规 sw_drawing 工作流（view / section / detail / layout / dimensions）。");
            }
            return new
            {
                action = "auto_generate",
                document = sourceHandle,
                engine = "sw_auto_drawings_inproc",
                sourceModel = modelPath,
                configuration = activeConfig ?? "Default",
                drawingStandard = spec.NormalizedStandard,
                template = spec.TemplatePath,
                status,
                elapsedMs = swTimer.ElapsedMilliseconds,
                outputPath,
                outputFileExists = File.Exists(outputPath),
                taskErrorDetails = taskError,
                enqueue = enqueueRes,
                poll = pollRes
            };
        }

        var doc = Document(document);
        var drawing = Required<IDrawingDoc>(doc, "活动工程图");
        var sheet = Required<ISheet>(drawing.GetCurrentSheet(), "图纸");
        double width = 0, height = 0;
        sheet.GetSize(ref width, ref height);
        string? added = null;
        if (action != "read") Need(!doc.IsOpenedReadOnly() && drawing.GetEditSheet() && !drawing.GetEditBlock(), "需要可写图纸，请先退出图纸格式和块编辑。");
        switch (action)
        {
            case "view":
                var source = Document(model ?? throw new ArgumentException("必须指定 model 文档句柄。"), false);
                var path = source.GetPathName();
                Need(source.GetType() is 1 or 2 && File.Exists(path), "请先保存模型。");
                double px = x.HasValue ? Mm(x.Value) : width / 2, py = y.HasValue ? Mm(y.Value) : height / 2;
                Need(px > 0 && px < width && py > 0 && py < height && double.IsFinite(scale) && scale > 0,
                    "视图中心须位于图纸内，比例须为正值。");
                var localized = Items(source.GetModelViewNames()).OfType<string>().ToArray();
                viewName = DrawingLogic.ResolveModelViewName(viewName, localized);
                var view = Required<IView>(drawing.CreateDrawViewFromModelView3(path, viewName, px, py, 0), "插入模型视图 " + viewName + "，可用名称 " + string.Join(", ", localized));
                view.UseSheetScale = 0;
                view.ScaleDecimal = scale;
                added = view.GetName2();
                Need(doc.EditRebuild3() && Math.Abs(view.ScaleDecimal - scale) < 1e-8, "视图已添加，比例或重建未通过。");
                break;
            case "detail":
            case "section":
            case "move":
                added = ChangeDrawingView(doc, drawing, action, FindSheetView(drawing, parentView), SheetPoint(x, y, width, height),
                    scale, label, sectionLineMm, reverse, centerMm, radiusMm);
                break;
            case "layout":
                ArrangeViews(doc, drawing, width, height, marginsMm, gapMm);
                break;
            case "dimensions":
                Need(SheetViews(drawing).Any(), "当前图纸没有模型视图。");
                doc.ClearSelection2(true);
                drawing.InsertModelAnnotations4((int)swImportModelItemsSource_e.swImportModelItemsFromEntireModel,
                    (int)(swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing | swInsertAnnotation_e.swInsertDimensionsNotMarkedForDrawing),
                    true, true, false, false, false, false);
                doc.ClearSelection2(true);
                Need(doc.EditRebuild3(), "标注后重建失败。");
                break;
            case "mark":
                MarkDimensions(doc, drawing, width, height);
                break;
            case "read": break;
            default: throw new ArgumentException("支持 read/view/section/detail/move/layout/dimensions/mark/auto_probe/auto_generate。");
        }
        var views = SheetViews(drawing).Select(v => new
        {
            name = v.GetName2(), view = Ref(v, document), type = v.Type, parent = (v.GetBaseView() as IView)?.GetName2(),
            positionMm = SheetCoordinates(v.Position), originMm = SheetCoordinates(v.GetXform()), source = v.GetReferencedModelName(),
            scale = v.ScaleDecimal, outlineMm = Items(v.GetOutline()).Select(x => Convert.ToDouble(x) * 1000).ToArray(),
            dimensions = ViewDimensions(v).Select(d => new { display = Ref(d, document),
                valueSI = (d.GetDimension2(0) as IDimension)?.SystemValue }).ToArray()
        }).ToArray();
        return new { action, added, document, sheets = Items(drawing.GetSheetNames()), sheet = sheet.GetName(),
            widthMm = width * 1000, heightMm = height * 1000, views,
            marks = InspectionNotes(drawing).Select(n => new { tag = n.TagName, text = n.GetText(), balloon = n.HasBalloon() }).ToArray(),
            dimensionCount = views.Sum(v => v.dimensions.Length) };
    }

    public object InspectionProject(string document, string action, string? template)
    {
        var doc = Document(document);
        var drawing = Required<IDrawingDoc>(doc, "活动工程图");
        var obj = App.GetAddInObject("Inspection.ExtSwAddin") ?? App.GetAddInObject("{D984E7C5-3AD6-4335-9942-FED5F5976560}")
            ?? throw new InvalidOperationException("未取得 Inspection 插件。请检查加载状态。");
        var it = catalog.Interface("IInspectionAddinMgr");
        object? Call(string method, params object?[] args)
        {
            var mi = it.GetMethod(method)
                ?? throw new InvalidOperationException($"IInspectionAddinMgr 缺少方法 {method}，请检查本机 SOLIDWORKS Inspection 接口库版本。");
            try
            {
                return mi.Invoke(obj, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw new InvalidOperationException($"调用 Inspection 接口 IInspectionAddinMgr.{method} 失败：{ex.InnerException.Message}", ex.InnerException);
            }
        }
        if (action != "read") Need(!doc.IsOpenedReadOnly() && drawing.GetEditSheet() && !drawing.GetEditBlock(), "需要可写图纸，请先退出图纸格式和块编辑。");
        object? Project() => Call("GetInspectionProjectData") == null ? null : Call("GetInspectionProject");
        var project = Project();
        if (action == "create")
        {
            Need(project == null, "工程已存在，未替换。");
            var file = template == null ? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
                "SOLIDWORKS", $"SOLIDWORKS Inspection {SwCompatibility.Profile.Year} Addin", "Templates", "default.swidot") : Absolute(template);
            Need(Path.GetExtension(file).Equals(".swidot", StringComparison.OrdinalIgnoreCase) && File.Exists(file), "找不到 .swidot 模板。");
            RunInspection(action, doc.GetPathName(), file);
            project = Project();
            Need(project != null, "插件未返回创建后的检验工程。");
        }
        else if (action == "add")
        {
            Need(project != null, "请先创建 Inspection 工程。");
            var previous = Items(Call("GetCharacteristicIDs")).Length;
            RunInspection(action, doc.GetPathName());
            Need(Items(Call("GetCharacteristicIDs")).Length > previous, "未增加特征，检查是否已自动提取。");
        }
        else if (action == "balloons")
        {
            Need(project != null && Items(Call("GetCharacteristicIDs")).Length > 0, "未找到可标注的特征。");
            RunInspection(action, doc.GetPathName());
        }
        else Need(action == "read", "支持 read/create/add/balloons。");
        var ids = project == null ? [] : Items(Call("GetCharacteristicIDs"));
        return new { action, document, project = Pack(project, document), active = project != null,
            execution = action == "read" ? "com" : "inProcess", characteristicIds = ids, count = ids.Length, balloonCommandAccepted = action == "balloons" };
    }
}
