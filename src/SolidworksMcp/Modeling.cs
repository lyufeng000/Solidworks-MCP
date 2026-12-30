using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // A different client may have loaded a solver in the same owned process.
    const int OwnedProcessExitTimeoutMs = 25_000;

    static double Mm(double value) { if (!double.IsFinite(value)) throw new ArgumentException("尺寸必须是有限数。"); return value / 1000; }
    static double Positive(double value) { if (value <= 0) throw new ArgumentException("尺寸必须大于零。"); return Mm(value); }
    static void Need(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    static T Required<T>(object? o, string action) where T : class => o as T ?? throw new InvalidOperationException(action + " 未返回有效对象。请检查选择、约束和文档状态。");
    static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("必须提供绝对路径。");
        return Path.GetFullPath(path);
    }

    public object NewDocument(string kind, string? template, bool keepCam)
    {
        int type = kind switch { "part" => 1, "assembly" => 2, "drawing" => 3, _ => throw new ArgumentException("kind=part/assembly/drawing") };
        template = string.IsNullOrEmpty(template) ? App.GetDocumentTemplate(type, "", 0, 0, 0) : Absolute(template);
        Need(!string.IsNullOrEmpty(template) && File.Exists(template), "未找到有效文档模板，请提供 template 绝对路径。");
        return WithCamGuard(() =>
        {
            var doc = Required<IModelDoc2>(App.NewDocument(template, 0, 0, 0), "新建文档");
            ownedDocuments.Add(Ref(doc));
            return DocInfo(doc);
        }, keepCam, allowExisting: kind != "assembly");
    }

    static string FormatBitFlags<TEnum>(int mask) where TEnum : struct, Enum
    {
        if (mask == 0) return "None";
        var names = new List<string>();
        foreach (var val in Enum.GetValues<TEnum>())
        {
            int bit = Convert.ToInt32(val);
            if (bit != 0 && (mask & bit) == bit)
                names.Add(val.ToString());
        }
        return names.Count > 0 ? string.Join("|", names) : $"0x{mask:X}";
    }

    static string[] FindReferencingOpenDocuments(IModelDoc2[] openDocs, IModelDoc2 target, string targetPath)
    {
        string? fullTargetPath = null;
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            try { fullTargetPath = Path.GetFullPath(targetPath); } catch { }
        }
        bool MatchesTarget(IModelDoc2? candidateDoc, string? candidatePath)
        {
            if (candidateDoc != null && Same(candidateDoc, target)) return true;
            if (!string.IsNullOrEmpty(fullTargetPath) && !string.IsNullOrWhiteSpace(candidatePath))
            {
                try { return string.Equals(Path.GetFullPath(candidatePath), fullTargetPath, StringComparison.OrdinalIgnoreCase); }
                catch { }
            }
            return false;
        }

        var refs = new List<string>();
        foreach (var other in openDocs)
        {
            if (Same(other, target)) continue;
            try
            {
                if (other is IAssemblyDoc asm)
                {
                    bool hit = Items(asm.GetComponents(false)).OfType<IComponent2>()
                        .Any(c => MatchesTarget(c.GetModelDoc2() as IModelDoc2, c.GetPathName()));
                    if (hit) refs.Add($"{other.GetTitle()} (装配体)");
                }
                else if (other is IDrawingDoc drw)
                {
                    bool hit = SheetViews(drw).Any(v => MatchesTarget(v.ReferencedDocument, v.GetReferencedModelName()));
                    if (hit) refs.Add($"{other.GetTitle()} (工程图)");
                }
            }
            catch { }
        }
        return refs.ToArray();
    }

    void ExitEmptySessionLaunchedInstanceBeforeSwitch(int prevPid, List<string> addInWarnings)
    {
        if (!launchedBySession || app == null) return;
        var swApp = app;
        if (Items(swApp.GetDocuments()).Length != 0)
            throw new InvalidOperationException($"本会话自启的 SOLIDWORKS 实例（PID={prevPid}）仍有打开文档，拒绝切换以免孤立进程。");

        RestoreEventSounds(swApp);

        StopEvents();
        var companions = CaptureStartupBeforeExit(addInWarnings);
        UnloadTemporaryAddIns(addInWarnings);
        UnloadResidentBridgeOnExit(addInWarnings);
        bool exited = false;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(prevPid);
            Need(swApp.GetProcessID() == prevPid && Items(swApp.GetDocuments()).Length == 0, "旧实例或文档列表已变化，取消退出。");
            swApp.ExitApp();
            try { Marshal.FinalReleaseComObject(swApp); } catch (InvalidComObjectException) { }
            exited = proc.WaitForExit(OwnedProcessExitTimeoutMs);
        }
        catch (ArgumentException) { exited = true; } // 进程已退出

        if (exited) RestoreStartupAfterExit(companions, addInWarnings);
        app = null;
        launchedBySession = false;
        Volatile.Write(ref connectedProcessId, 0);
        if (!exited)
            addInWarnings.Add($"已请求退出原自启实例 PID={prevPid}，但进程尚未完全退出。");
    }

    public object OpenDocument(string path, bool readOnly) => OpenDocumentCore(path, readOnly, allowExistingForCam: false);

    static void RequireOpenMode(IModelDoc2 doc, bool readOnly)
    {
        if (doc.IsOpenedReadOnly() != readOnly)
            throw new InvalidOperationException($"文档已按不同模式打开，无法满足 readOnly={readOnly}，保留原文档。");
    }

    object OpenDocumentCore(string path, bool readOnly, bool allowExistingForCam)
    {
        path = Absolute(path); Need(File.Exists(path), "文件不存在。");
        var old = App.GetOpenDocumentByName(path) as IModelDoc2;
        if (old != null)
        {
            RequireOpenMode(old, readOnly);
            return new { reused = true, document = DocInfo(old) };
        }

        int currentPid = Volatile.Read(ref connectedProcessId);
        var winMap = InspectSwProcesses(currentPid);
        var instances = DiscoverRotInstances(winMap, null);
        ISldWorks? keptSw = null;
        IModelDoc2? keptDoc = null;
        var tempDocs = new List<IModelDoc2>();
        try
        {
            foreach (var inst in instances.Where(i => i.Sw != null && i.ProcessId != currentPid))
            {
                IModelDoc2? otherDoc = null;
                try { otherDoc = inst.Sw!.GetOpenDocumentByName(path) as IModelDoc2; }
                catch (System.Runtime.InteropServices.COMException) { }
                if (otherDoc != null) tempDocs.Add(otherDoc);
                if (otherDoc == null && inst.DocumentPaths.Any(p =>
                    {
                        try { return !string.IsNullOrEmpty(p) && string.Equals(Path.GetFullPath(p), path, StringComparison.OrdinalIgnoreCase); }
                        catch { return false; }
                    }))
                {
                    try
                    {
                        var docs = Items(inst.Sw!.GetDocuments()).OfType<IModelDoc2>().ToArray();
                        foreach (var doc in docs) tempDocs.Add(doc);
                        otherDoc = docs.FirstOrDefault(doc =>
                        {
                            var dp = doc.GetPathName();
                            return !string.IsNullOrEmpty(dp) && string.Equals(Path.GetFullPath(dp), path, StringComparison.OrdinalIgnoreCase);
                        });
                    }
                    catch (System.Runtime.InteropServices.COMException) { }
                }
                if (otherDoc != null)
                {
                    bool canAutoSwitch = Items(App.GetDocuments()).Length == 0 && ownedDocuments.Count == 0 && sessionOpenedDocuments.Count == 0;
                    if (canAutoSwitch)
                    {
                        RequireOpenMode(otherDoc, readOnly);
                        string revision = inst.Sw!.RevisionNumber();
                        SwCompatibility.Verify(revision);
                        string? warning = RestoreCamIfEmpty();
                        Need(!camPausedForOpen, warning ?? "当前实例需要先恢复 CAM。");
                        var cleanup = new List<string>();
                        if (launchedBySession) ExitEmptySessionLaunchedInstanceBeforeSwitch(currentPid, cleanup);
                        else PrepareSessionSwitch(cleanup);
                        ResetSessionState();
                        app = inst.Sw;
                        keptSw = inst.Sw;
                        keptDoc = otherDoc;
                        Volatile.Write(ref connectedRevision, revision);
                        launchedBySession = false;
                        Volatile.Write(ref connectedProcessId, inst.ProcessId);
                        return new { reused = true, switchedInstance = true, addInWarnings = cleanup, processId = inst.ProcessId, document = DocInfo(otherDoc) };
                    }
                    throw new InvalidOperationException($"文件已在另一个 SOLIDWORKS 实例（PID={inst.ProcessId}）中打开；直接重开会导致只读锁定。请调用 sw_connect(processId={inst.ProcessId}) 切换到该实例协同操作。");
                }
            }
        }
        finally
        {
            foreach (var doc in tempDocs.Distinct(ReferenceEqualityComparer.Instance))
            {
                if (!Same(doc, keptDoc)) SafeReleaseCom(doc);
            }
            foreach (var inst in instances)
            {
                if (inst.Sw != null && !Same(inst.Sw, keptSw) && !Same(inst.Sw, app))
                    SafeReleaseCom(inst.Sw);
            }
        }

        int kind = Path.GetExtension(path).ToLowerInvariant() switch { ".sldprt" => 1, ".sldasm" => 2, ".slddrw" => 3, _ => throw new ArgumentException("直接打开支持 SLDPRT/SLDASM/SLDDRW；中性格式请检索 LoadFile4 导入 API。") };
        int errors = 0, warnings = 0;
        return WithCamGuard(() =>
        {
            var before = Items(App.GetDocuments());
            var opened = App.OpenDoc6(path, kind, 1 | (readOnly ? 2 : 0), "", ref errors, ref warnings);
            var doc = opened as IModelDoc2 ?? throw new InvalidOperationException(
                $"打开文档 \"{path}\" 失败（errors={errors} [{FormatBitFlags<swFileLoadError_e>(errors)}], warnings={warnings} [{FormatBitFlags<swFileLoadWarning_e>(warnings)}]）。");
            if (doc.IsOpenedReadOnly() != readOnly)
            {
                bool fresh = !before.Any(o => Same(o, doc)) &&
                    string.Equals(doc.GetPathName(), path, StringComparison.OrdinalIgnoreCase);
                if (fresh && !doc.GetSaveFlag())
                {
                    App.CloseDoc(doc.GetTitle());
                    Need(!Items(App.GetDocuments()).Any(o => Same(o,doc)),
                        "文档读写模式不匹配，SOLIDWORKS 未关闭本次新开的文档。");
                }
                throw new InvalidOperationException($"文档读写模式不匹配，要求 readOnly={readOnly}。已有或已修改的文档将保留。");
            }
            sessionOpenedDocuments.Add(Ref(doc));
            return new { document = DocInfo(doc), errors, warnings, camPausedForOpen };
        }, allowExisting: allowExistingForCam);
    }

    void ForgetDocumentHandles(string document)
    {
        // A handle records validity, not exclusive ownership of the underlying RCW.
        var stale = owners.Where(p => p.Value == document).Select(p => p.Key).ToHashSet();
        stale.Add(document);
        foreach (var id in stale)
        {
            objects.Remove(id);
            owners.Remove(id);
        }
        foreach (var key in identities.Where(x => stale.Contains(x.Value)).Select(x => x.Key).ToArray()) identities.Remove(key);
        ForgetFlowDocument(document);
        ForgetCostingDocument(document);
        ForgetSimulationDocument(document);
        ownedDocuments.Remove(document);
        sessionOpenedDocuments.Remove(document);
    }

    public object Activate(string document)
    {
        var d = Document(document, false); int err = 0;
        App.ActivateDoc3(d.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);
        Document(document); return new { document = DocInfo(d), error = err,
            needsRebuild = err == (int)swActivateDocError_e.swDocNeedsRebuildWarning,
            rebuildPolicy = "deferred_to_validation" };
    }

    public object Close(string document, bool discardChanges, bool releaseProcess = false)
    {
        var d = Document(document, false);
        var frameObj = App.IFrameObject();
        if (frameObj != null)
        {
            nint hwnd = (nint)frameObj.GetHWndx64();
            if (hwnd != 0)
                Need(IsWindowEnabled(hwnd), "SOLIDWORKS 正在处理命令或对话框，不能关闭文档。");
        }
        App.GetRunningCommandInfo(out _, out var commandTitle, out var editing);
        Need(!editing || commandTitle is not ("FeatureWorks" or "曲面向导" or "Surface Wizard"),
            "请先完成或取消特征识别、曲面重建。");
        Need(discardChanges || !d.GetSaveFlag(), "文档有未保存更改。先保存；若确实要丢弃，请显式指定 discardChanges=true。");
        string title = d.GetTitle();
        string targetPath = d.GetPathName() ?? "";
        App.CloseDoc(title);
        var openDocs = Items(App.GetDocuments()).OfType<IModelDoc2>().ToArray();
        if (openDocs.Any(o => Same(o, d)))
        {
            var referencers = FindReferencingOpenDocuments(openDocs, d, targetPath);
            if (referencers.Length > 0)
                throw new InvalidOperationException(
                    $"SOLIDWORKS 未关闭目标文档 \"{title}\"：该文档仍被已打开的装配体或工程图引用（{string.Join("、", referencers)}）。请先关闭引用方文档后再关闭此文档。");
            throw new InvalidOperationException(
                $"SOLIDWORKS 未关闭目标文档 \"{title}\"（可能仍被其他打开文档引用、处于活动编辑状态或存在模态弹窗）。");
        }
        StopEvents(document);
        ForgetDocumentHandles(document);
        int remainingDocuments = Items(App.GetDocuments()).Length;
        string? camRestoreWarning = remainingDocuments == 0 ? RestoreCamIfEmpty() : null;
        var addInWarnings = new List<string>();
        bool processReleased = false;
        int releasedPid = 0;
        string? releaseWarning = releaseProcess && !launchedBySession ? "保留非本会话启动的 SOLIDWORKS 实例。" : null;
        if (releaseProcess && launchedBySession && remainingDocuments == 0 && app != null)
        {
            var swApp = app;
            RestoreEventSounds(swApp);
            releasedPid = Volatile.Read(ref connectedProcessId);
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(releasedPid);
                if (swApp.GetProcessID() != releasedPid || Items(swApp.GetDocuments()).Length != 0)
                    throw new InvalidOperationException("进程或文档列表已变化，取消退出。");
                StopEvents();
                var companions = CaptureStartupBeforeExit(addInWarnings);
                UnloadTemporaryAddIns(addInWarnings);
                UnloadResidentBridgeOnExit(addInWarnings);
                if (swApp.GetProcessID() != releasedPid || Items(swApp.GetDocuments()).Length != 0)
                    throw new InvalidOperationException("卸载后进程或文档列表已变化，取消退出。");
                swApp.ExitApp();
                app = null;
                launchedBySession = false;
                Volatile.Write(ref connectedProcessId, 0);
                ResetSessionState();
                try { Marshal.FinalReleaseComObject(swApp); } catch (InvalidComObjectException) { }
                processReleased = proc.WaitForExit(OwnedProcessExitTimeoutMs);
                if (processReleased) RestoreStartupAfterExit(companions, addInWarnings);
                if (!processReleased) releaseWarning = "退出请求已发送，进程仍运行。未强制终止。";
            }
            catch (Exception ex) { releaseWarning = $"未确认实例退出：{ex.Message}"; }
        }
        return new { closed = true, title, remainingDocuments, processReleased, releaseWarning, addInWarnings, camPausedForOpen, camRestoreWarning, releasedProcessId = processReleased ? releasedPid : (int?)null };
    }

    public object Save(string document, string path, bool overwrite, bool precise = true)
    {
        var d = Document(document);
        if (string.IsNullOrWhiteSpace(path))
        {
            var currentPath = d.GetPathName();
            Need(!string.IsNullOrWhiteSpace(currentPath), "新建文档尚未保存过，必须提供保存绝对路径 path。");
            path = Absolute(currentPath);
        }
        else
        {
            path = Absolute(path);
        }
        Need(overwrite || !File.Exists(path), "目标文件已存在；覆盖必须指定 overwrite=true。");
        Need(Directory.Exists(Path.GetDirectoryName(path)), "目标目录不存在，请先创建。");
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var supported = new[] { ".sldprt", ".sldasm", ".slddrw", ".step", ".stp", ".iges", ".igs", ".x_t", ".x_b", ".stl", ".pdf", ".dxf", ".dwg" };
        Need(supported.Contains(extension), "未支持的输出格式。");
        if (extension.StartsWith(".sld"))
        {
            string? expectedExt = d.GetType() switch
            {
                (int)swDocumentTypes_e.swDocPART => ".sldprt",
                (int)swDocumentTypes_e.swDocASSEMBLY => ".sldasm",
                (int)swDocumentTypes_e.swDocDRAWING => ".slddrw",
                _ => null
            };
            Need(expectedExt != null && extension == expectedExt, "原生文件扩展名与文档类型不一致。");
        }
        if (TwistText(d).Length > 0)
        { d.ForceRebuild3(false); var checks = CheckTwistContracts(d); Need(checks.All(x => x.Valid), "扭转输入失效，拒绝保存：" + string.Join("；", checks.Where(x => !x.Valid).Select(x => x.Error))); }
        if (GContractText(d).Length > 0)
        {
            d.ForceRebuild3(false);
            var contracts = CheckAnalyticContracts(d);
            Need(contracts.All(c => c.Valid), "解析导引输入/依赖失效，拒绝保存：" + string.Join("；", contracts.Where(c => !c.Valid).Select(c => c.Error)));
        }
        if (precise && (extension is ".step" or ".stp") && d is IPartDoc part)
        {
            var allBodies = Items(part.GetBodies2(-1, true)).Cast<IBody2>().ToArray();
            if (allBodies.Length > 0 && allBodies.All(b => b.GetType() == 0) && allBodies.Any(NeedsRefinement)
                && !allBodies.All(HasPolynomialBoundaryGeometry))
                return SaveRefinedStep(d, allBodies, path);
        }
        var docPath = d.GetPathName();
        bool isInPlaceNative = extension.StartsWith(".sld")
            && !string.IsNullOrWhiteSpace(docPath)
            && string.Equals(Absolute(docPath), path, StringComparison.OrdinalIgnoreCase);
        if (!isInPlaceNative) d.ClearSelection2(true);
        int e = 0, w = 0;
        bool ok = isInPlaceNative
            ? d.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w)
            : d.Extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
        Need(ok && e == 0 && File.Exists(path) && new FileInfo(path).Length > 0, $"保存失败：ok={ok}, errors={e}, warnings={w}。");
        return new { path, bytes = new FileInfo(path).Length, errors = e, warnings = w, inPlace = isInPlaceNative,
            precision = new { applied = false, method = isInPlaceNative ? "in_place_save3" : "native_export", requested = precise }, document = DocInfo(d) };
    }

    static IEnumerable<IFeature> Features(IModelDoc2 d)
    {
        var seen = new HashSet<nint>();
        IEnumerable<IFeature> Walk(IFeature? f, bool sub)
        {
            for (; f != null; f = (sub ? f.GetNextSubFeature() : f.GetNextFeature()) as IFeature)
            {
                nint ptr = Marshal.GetIUnknownForObject(f);
                bool added;
                try { added = seen.Add(ptr); }
                finally { Marshal.Release(ptr); }
                if (!added) continue;
                if (seen.Count > 10000) throw new InvalidOperationException("特征树超过 10000 个节点，请使用底层 API 分段读取。");
                yield return f;
                foreach (var child in Walk(f.GetFirstSubFeature() as IFeature, true)) yield return child;
            }
        }
        return Walk(d.FirstFeature() as IFeature, false);
    }

    public object FeatureTree(string document)
    {
        var d = Document(document, false);
        return Features(d).Select(f =>
        {
            bool warning; var error = f.GetErrorCode2(out warning);
            var dims = new List<object>();
            for (var display = f.GetFirstDisplayDimension() as IDisplayDimension; display != null; display = f.GetNextDisplayDimension(display) as IDisplayDimension)
            {
                var dim = display.GetDimension2(0) as IDimension;
                if (dim != null) dims.Add(new { handle = Ref(dim, document), name = dim.FullName, localName = LocalDimensionName(dim), systemValue = dim.SystemValue, type = dim.GetType(), unit = "SI: m/rad" });
            }
            var sketch = f.GetSpecificFeature2() as ISketch;
            return new { handle = Ref(f, document), name = f.Name, type = f.GetTypeName2(), error, warning, sketchStatus = sketch?.GetConstrainedStatus(), dimensions = dims };
        }).ToArray();
    }

    static object DescribeDisplayDimension(IDisplayDimension dd)
    {
        var dim = dd.GetDimension2(0) as IDimension;
        return new
        {
            kind = "displayDimension",
            displayType = dd.Type2,
            name = dim?.FullName,
            localName = dim != null ? LocalDimensionName(dim) : null,
            systemValue = dim?.SystemValue
        };
    }

    public object Select(string document, string[]? references, int mark, bool append, bool readOnly = false)
    {
        if (readOnly)
        {
            var dRead = Document(document, false);
            var selMgr = (ISelectionMgr)dRead.SelectionManager;
            int queryMark = mark == 0 ? -1 : mark;
            int count = selMgr.GetSelectedObjectCount2(queryMark);
            var items = new List<object>(count);
            for (int i = 1; i <= count; i++)
            {
                int typeCode = selMgr.GetSelectedObjectType3(i, queryMark);
                string? typeName = Enum.GetName(typeof(swSelectType_e), typeCode);
                int itemMark = queryMark != -1 ? queryMark : selMgr.GetSelectedObjectMark(i);
                var pt = selMgr.GetSelectionPoint2(i, queryMark) as double[];
                double[]? clickPointMm = pt is { Length: >= 3 } ? [pt[0] * 1000, pt[1] * 1000, pt[2] * 1000] : null;
                var obj = selMgr.GetSelectedObject6(i, queryMark);
                var comp = selMgr.GetSelectedObjectsComponent4(i, queryMark) as IComponent2;
                object? summary = obj switch
                {
                    IFace2 f => (object?)new { kind = "face", areaMm2 = f.GetArea() * 1e6, normal = Pack(f.Normal), approximateBoxMm = (f.GetBox() as double[])?.Select(v => v * 1000).ToArray() },
                    IEdge edge => (object?)new { kind = "edge", startMm = Point(edge.GetStartVertex()), endMm = Point(edge.GetEndVertex()) },
                    IVertex v => (object?)new { kind = "vertex", pointMm = Point(v) },
                    IFeature feat => (object?)new { kind = "feature", name = feat.Name, featureType = feat.GetTypeName2() },
                    ISketchSegment seg => (object?)new { kind = "sketchSegment", segmentType = seg.GetType(), construction = seg.ConstructionGeometry, lengthMm = seg.GetLength() * 1000 },
                    ISketchPoint sp => (object?)new { kind = "sketchPoint", pointMm = new[] { sp.X * 1000, sp.Y * 1000, sp.Z * 1000 } },
                    IDisplayDimension dd => (object?)DescribeDisplayDimension(dd),
                    IDimension dim => (object?)new { kind = "dimension", name = dim.FullName, localName = LocalDimensionName(dim), systemValue = dim.SystemValue },
                    IComponent2 c => (object?)new { kind = "component", name = c.Name2, path = c.GetPathName() },
                    IBody2 b => (object?)new { kind = "body", name = b.Name, solid = b.GetType() == 0 },
                    _ => null
                };
                items.Add(new
                {
                    index = i,
                    selectType = typeCode,
                    selectTypeName = typeName,
                    mark = itemMark,
                    clickPointMm,
                    entity = Pack(obj, document),
                    component = comp != null ? new { handle = Ref(comp, document), name = comp.Name2, path = comp.GetPathName() } : null,
                    summary
                });
            }
            return new { readOnly = true, count, mark = queryMark, items };
        }

        var d = Document(document);
        var selection = (ISelectionMgr)d.SelectionManager;
        // Reject the entire request before touching the user's live selection.
        var requested = (references ?? []).Select(id =>
        {
            var obj = Resolve(id);
            Need(owners[id] == null || owners[id] == document, "选择对象属于其他文档；装配实体请先转换为装配上下文。");
            Need(obj is ISketchSegment or ISketchPoint or IEntity or IComponent2 or IFeature, $"对象 {id} 不可通过该工具选择。");
            return (id, obj);
        }).ToArray();
        var previous = SnapshotSelection(selection);
        try
        {
            if (!append) d.ClearSelection2(true);
            foreach (var (id, obj) in requested) Need(Pick(d, selection, obj, mark), $"选择 {id} 失败。");
            return new { count = selection.GetSelectedObjectCount2(-1), mark };
        }
        catch (Exception failure)
        {
            try
            {
                RestoreSelection(d, selection, previous);
            }
            catch (Exception restore)
            {
                throw new AggregateException("选择失败，原选择未能完整恢复，请检查选择集。", failure, restore);
            }
            throw;
        }
    }

    sealed record SelectionEntry(object Item, int Mark, double[]? Point);

    static SelectionEntry[] SnapshotSelection(ISelectionMgr selection) =>
        Enumerable.Range(1, selection.GetSelectedObjectCount2(-1)).Select(i => new SelectionEntry(
            Item: selection.GetSelectedObject6(i, -1) ?? throw new InvalidOperationException("原选择无法读取，已保留选择。"),
            Mark: selection.GetSelectedObjectMark(i), Point: selection.GetSelectionPoint2(i, -1) as double[])).ToArray();

    static bool Pick(IModelDoc2 d, ISelectionMgr selection, object obj, int itemMark, double[]? point = null)
    {
        var data = selection.CreateSelectData();
        data.Mark = itemMark;
        if (point is { Length: >= 3 }) { data.X = point[0]; data.Y = point[1]; data.Z = point[2]; }
        return obj switch
        {
            ISketchSegment s => s.Select4(true, data), ISketchPoint p => p.Select4(true, data),
            IEntity e => e.Select4(true, data), IComponent2 c => c.Select4(true, data, false),
            IFeature f => f.Select2(true, itemMark),
            _ => d.Extension.MultiSelect2(new[] { new DispatchWrapper(obj) }, true, data) == 1
        };
    }

    static void RestoreSelection(IModelDoc2 d, ISelectionMgr selection, SelectionEntry[] previous)
    {
        d.ClearSelection2(true);
        foreach (var saved in previous)
            Need(Pick(d, selection, saved.Item, saved.Mark, saved.Point), "无法恢复原选择。");
        Need(selection.GetSelectedObjectCount2(-1) == previous.Length && previous.Select((saved, i) =>
            Same(selection.GetSelectedObject6(i + 1, -1), saved.Item)
            && selection.GetSelectedObjectMark(i + 1) == saved.Mark).All(ok => ok), "原选择恢复不完整。");
    }

    public object Persistent(string document, string handle)
    {
        var d = Document(document, false); var obj = Resolve(handle);
        Need(owners[handle] is null || owners[handle] == document, "对象属于其他文档。");
        var bytes = d.Extension.GetPersistReference3(obj) as byte[];
        Need(bytes is { Length: > 0 }, "此对象不支持持久引用。");
        return new { base64 = Convert.ToBase64String(bytes!), documentPath = d.GetPathName(), handle };
    }

    public object ResolvePersistent(string document, string base64)
    {
        var d = Document(document, false); int error;
        var obj = d.Extension.GetObjectByPersistReference3(Convert.FromBase64String(base64), out error);
        Need(error == 0 && obj != null, $"持久引用无法解析，error={error}；拓扑可能已变化，请重新查询。");
        return new { entity = Pack(obj, document), error };
    }

    public object SketchBegin(string document, string? support, int planeIndex, bool threeD = false)
    {
        var d = Document(document); Need(d.SketchManager.ActiveSketch == null, "已有草图处于编辑状态。");
        if (threeD)
        {
            Need(support == null && planeIndex == 0, "三维草图使用模型坐标，请省略 support 和 planeIndex。");
            d.ClearSelection2(true);
            d.SketchManager.Insert3DSketch(true);
            var spatial = Required<ISketch>(d.SketchManager.ActiveSketch, "进入三维草图");
            Need(spatial.Is3D(), "未进入三维草图。");
            return new { sketch = Pack(spatial, document), feature = Pack(Required<IFeature>(spatial, "三维草图特征"), document),
                threeD, coordinates = "模型坐标 [x,y,z]，输入单位 mm。" };
        }
        if (support == null)
        {
            Need(planeIndex is >= 0 and <= 2, "planeIndex=0/1/2，对应默认前三个基准面；请用特征树核实。");
            var planes = Features(d).Where(f => f.GetTypeName2() == "RefPlane").Take(3).ToArray();
            Need(planes.Length > planeIndex, "未找到目标基准面。"); support = Ref(planes[planeIndex], document);
        }
        Exception? primaryError = null;
        try
        {
            Select(document, [support], 0, false);
            d.SketchManager.InsertSketch(true);
            var s = Required<ISketch>(d.SketchManager.ActiveSketch, "进入草图");
            return new { sketch = Pack(s, document), feature = Pack(Required<IFeature>(s, "草图特征"), document), coordinates = "草图局部坐标，输入单位 mm；非默认平面需查询 ModelToSketchTransform。" };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            if (primaryError != null)
                RunCleanup(primaryError, () => d.ClearSelection2(true), "进入草图失败后清除选择失败");
        }
    }

    public object SketchEntities(string document, JsonElement entities, bool inferRelations = true)
    {
        var d = Document(document); var sm = d.SketchManager;
        var sketch = sm.ActiveSketch ?? throw new InvalidOperationException("请先进入草图。");
        Need(entities.ValueKind == JsonValueKind.Array && entities.GetArrayLength() is > 0 and <= 1000, "entities 必须是 1..1000 个对象的数组。");
        // 在创建任何几何之前完成输入验证，避免语法错误造成半个草图。
        bool spatial = sketch.Is3D();
        var parsed = entities.EnumerateArray().Select(e =>
        {
            var kind = e.GetProperty("kind").GetString()!;
            Need(!spatial || kind is "point" or "line" or "centerline", "三维草图当前支持 point/line/centerline。");
            double[] Point(string name)
            {
                var a = e.GetProperty(name).EnumerateArray().Select(v => Mm(v.GetDouble())).ToArray();
                Need(a.Length == 3 || (!spatial && a.Length == 2), "点必须为 [x,y,z]，二维草图也支持 [x,y]。"); return a.Length == 2 ? [a[0], a[1], 0] : a;
            }
            return kind switch
            {
                "point" => (kind, a: Point("position"), b: Array.Empty<double>(), c: Array.Empty<double>(), r: 0d),
                "line" or "rectangle" or "centerline" => (kind, a: Point("start"), b: Point("end"), c: Array.Empty<double>(), r: 0d),
                "circle" => (kind, a: Point("center"), b: Array.Empty<double>(), c: Array.Empty<double>(), r: Positive(e.GetProperty("radiusMm").GetDouble())),
                "arc" => (kind, a: Point("center"), b: Point("start"), c: Point("end"), r: e.TryGetProperty("clockwise", out var cw) && cw.GetBoolean() ? -1d : 1d),
                _ => throw new ArgumentException("kind 支持 point/line/centerline/rectangle/circle/arc；样条等通过 API 调用。")
            };
        }).ToArray();
        // SW 2026 can reject a small rectangle at the current zoom. Never replay a
        // write on a populated sketch or after a partial native creation.
        bool EmptySketch() => sketch.GetSketchPointsCount2() == 0 && !Items(sketch.GetSketchSegments()).Any()
            && App.IsSame(sm.ActiveSketch, sketch) == (int)swObjectEquality.swObjectSame;
        var result = new List<object>();
        bool oldAddToDb = sm.AddToDB;
        bool suppressDisplay = parsed.Length > 1;
        bool oldDisplay = suppressDisplay && sm.DisplayWhenAdded;
        Exception? primaryError = null;
        sm.AddToDB = !inferRelations;
        if (suppressDisplay && oldDisplay)
            sm.DisplayWhenAdded = false;
        try
        {
            foreach (var (kind, a, b, c, r) in parsed)
            {
                bool firstRectangle = kind == "rectangle" && result.Count == 0 && EmptySketch();
                bool retried = false;
                object? value = kind switch
                {
                    "point" => sm.CreatePoint(a[0], a[1], a[2]),
                    "line" => sm.CreateLine(a[0], a[1], a[2], b[0], b[1], b[2]),
                    "centerline" => sm.CreateCenterLine(a[0], a[1], a[2], b[0], b[1], b[2]),
                    "rectangle" => sm.CreateCornerRectangle(a[0], a[1], a[2], b[0], b[1], b[2]),
                    "circle" => sm.CreateCircleByRadius(a[0], a[1], a[2], r),
                    "arc" => sm.CreateArc(a[0], a[1], a[2], b[0], b[1], b[2], c[0], c[1], c[2], (short)r),
                    _ => null
                };
                if (value == null && firstRectangle && inferRelations && EmptySketch())
                {
                    sm.AddToDB = true;
                    value = sm.CreateCornerRectangle(a[0], a[1], a[2], b[0], b[1], b[2]);
                    sm.AddToDB = false; // Restore inference for subsequent entities in this batch.
                    Need(value != null, "关闭自动推断后矩形仍创建失败，请读取草图后处理。");
                    retried = true;
                }
                Need(value != null, $"第 {result.Count + 1} 个元素 {kind} 创建失败。之前成功的元素仍保留，请读取草图后处理。");
                bool corrected = kind == "rectangle" && CheckNewRectangle(App, sketch, value!, a, b, firstRectangle);
                var entry = new Dictionary<string, object?> { ["kind"] = kind, ["objects"] = Pack(value, document) };
                if (retried) entry["retriedWithoutInference"] = true;
                if (corrected) entry["correctedEqualLength"] = true;
                result.Add(entry);
            }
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
                sm.AddToDB = oldAddToDb;
                if (suppressDisplay && oldDisplay)
                {
                    sm.DisplayWhenAdded = oldDisplay;
                    try { d.GraphicsRedraw2(); } catch { }
                }
            }, "批量创建草图实体后恢复草图状态失败");
        }
        return new { entities = result, constrainedStatus = sm.ActiveSketch!.GetConstrainedStatus() };
    }

    public object SketchEnd(string document)
    {
        var d = Document(document); var s = Required<ISketch>(d.SketchManager.ActiveSketch, "当前草图");
        var f = Required<IFeature>(s, "草图特征"); int status = s.GetConstrainedStatus();
        bool threeD = s.Is3D();
        if (threeD) d.SketchManager.Insert3DSketch(true); else d.SketchManager.InsertSketch(true);
        Need(d.SketchManager.ActiveSketch == null, "未能退出草图。");
        return new { feature = Pack(f, document), constrainedStatus = status, threeD, name = f.Name };
    }

    public object Relation(string document, string[] entities, string relation)
    {
        var d = Document(document); Need(d.SketchManager.ActiveSketch != null, "需要编辑中的草图。");
        if (relation == "sgVERTPOINTS2D") relation = "sgVERTICALPOINTS2D"; // 兼容旧工具拼写；SW 不识别旧字符串且会静默忽略。
        var allowed = new[] { "sgCOINCIDENT", "sgATPIERCE", "sgHORIZONTAL2D", "sgVERTICAL2D", "sgHORIZONTALPOINTS2D", "sgVERTICALPOINTS2D", "sgPARALLEL", "sgPERPENDICULAR", "sgTANGENT", "sgCONCENTRIC", "sgSAMELENGTH", "sgSYMMETRIC", "sgFIXED" };
        Need(allowed.Contains(relation), "不支持的关系标识；通过 API 获取 RelationManager 可扩展其他关系。");
        Exception? primaryError = null;
        try
        {
            Select(document, entities, 0, false);
            d.SketchAddConstraints(relation);
            return new { relation, constrainedStatus = d.SketchManager.ActiveSketch!.GetConstrainedStatus(), note = "请检查约束状态和几何；返回状态不单独证明关系创建成功。" };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "添加几何关系后清除选择失败");
        }
    }

    public object DimensionAdd(string document, string[] entities, int dimensionType, double[] positionMm, double value, string unit)
    {
        var d = Document(document);
        Need(entities is { Length: > 0 }, "请指定尺寸标注实体。");
        Need(positionMm is { Length: 3 } && positionMm.All(double.IsFinite), "positionMm 需要三个有限坐标。");
        double si = Unit(value, unit);
        double px = Mm(positionMm[0]), py = Mm(positionMm[1]), pz = Mm(positionMm[2]);
        if (dimensionType >= 0)
        {
            bool isAngularUnit = unit is "deg" or "rad";
            if (dimensionType == (int)swDimensionType_e.swAngularDimension)
                Need(isAngularUnit, "角度尺寸仅支持 unit=deg/rad。");
            else if (dimensionType is (int)swDimensionType_e.swLinearDimension
                or (int)swDimensionType_e.swHorLinearDimension
                or (int)swDimensionType_e.swVertLinearDimension
                or (int)swDimensionType_e.swRadialDimension
                or (int)swDimensionType_e.swDiameterDimension
                or (int)swDimensionType_e.swOrdinateDimension
                or (int)swDimensionType_e.swHorOrdinateDimension
                or (int)swDimensionType_e.swVertOrdinateDimension
                or (int)swDimensionType_e.swArcLengthDimension)
                Need(!isAngularUnit, "线性/半径/直径尺寸仅支持 unit=mm/m。");
        }
        bool old = App.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
        Exception? primaryError = null;
        try
        {
            Select(document, entities, 0, false);
            App.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
            int error = 0;
            var display = Required<IDisplayDimension>(dimensionType < 0 ? d.AddDimension2(px, py, pz)
                : d.Extension.AddSpecificDimension(px, py, pz, dimensionType, ref error), "创建尺寸");
            Need(error == 0, $"创建尺寸错误码 {error}。");
            var dim = Required<IDimension>(display.GetDimension2(0), "获取尺寸");
            try
            {
                CheckDimensionUnit(dim, unit);
            }
            catch
            {
                try
                {
                    if (display.GetAnnotation() is IAnnotation ann && ann.Select3(false, null))
                        d.EditDelete();
                }
                catch { }
                throw;
            }
            int result = dim.SetSystemValue3(si, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            Need(result == 0 && Math.Abs(dim.SystemValue - si) <= 1e-9, $"尺寸写入/读回不一致，status={result}。");
            return new { dimension = Pack(dim, document), name = dim.FullName, localName = LocalDimensionName(dim), systemValue = dim.SystemValue, unit, requested = value, displayType = display.Type2 };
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
                App.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, old);
                d.ClearSelection2(true);
            }, "创建尺寸后恢复偏好与清除选择失败");
        }
    }

    static double Unit(double value, string unit) => unit switch { "mm" => Mm(value), "m" or "rad" when double.IsFinite(value) => value, "deg" when double.IsFinite(value) => value * Math.PI / 180, _ => throw new ArgumentException("unit=mm/m/rad/deg，值必须有限。") };
    static void CheckDimensionUnit(IDimension dim, string unit)
    {
        int type = dim.GetType();
        Need((type == 0 && unit is "mm" or "m") || (type == 1 && unit is "deg" or "rad"), "单位与尺寸类型不匹配。线性尺寸用 mm/m，角度尺寸用 deg/rad。");
    }

    static string LocalDimensionName(IDimension dimension)
    {
        string full = dimension.FullName;
        int separator = full.LastIndexOf('@');
        return separator > full.IndexOf('@') ? full[..separator] : full;
    }

    public object DimensionSet(string document, string name, double value, string unit)
    {
        var d = Document(document); var dim = Required<IDimension>(d.Parameter(name), "查找尺寸");
        CheckDimensionUnit(dim, unit);
        double si = Unit(value, unit); int result = dim.SetSystemValue3(si, 1, null); d.EditRebuild3();
        Need(result == 0 && Math.Abs(dim.SystemValue - si) <= 1e-9, $"尺寸修改失败或被方程覆盖，status={result}。");
        return new { name, systemValue = dim.SystemValue, validation = Validate(document) };
    }

    static string? TryRenameFeature(IFeature feature, string? requestedName)
    {
        if (string.IsNullOrWhiteSpace(requestedName)) return null;
        string target = requestedName.Trim();
        try
        {
            feature.Name = target;
        }
        catch (Exception ex)
        {
            return $"特征重命名为 \"{target}\" 失败（{ex.Message}），保留实际名称 \"{feature.Name}\"。";
        }
        string actual = feature.Name ?? "";
        if (!string.Equals(actual, target, StringComparison.Ordinal))
            return $"请求的特征名 \"{target}\" 未生效（可能重名或包含非法字符），实际名称为 \"{actual}\"。";
        return null;
    }

    public object FullyDefine(string document, string? datum = null, int relationMask = 0)
    {
        var d = Document(document);
        var sm = d.SketchManager;
        var activeSketch = sm.ActiveSketch ?? throw new InvalidOperationException("需要编辑中的草图。");
        Need(!activeSketch.Is3D(), "FullyDefineSketch 不支持三维草图，请对二维草图使用或手动添加三维草图尺寸与关系。");
        Need(relationMask is >= 0 and <= 1023, "relationMask 必须是 swSketchFullyDefineRelationType_e 的位掩码。");
        var originSketch = Features(d).FirstOrDefault(f => f.GetTypeName2() == "OriginProfileFeature")?.GetSpecificFeature2() as ISketch;
        object? origin;
        if (datum != null)
        {
            Need(!string.IsNullOrWhiteSpace(datum), "datum 句柄不能为空白。");
            var resolved = Resolve(datum);
            Need(owners.TryGetValue(datum, out var datumOwner) && datumOwner == document,
                "datum 必须属于当前活动文档，不允许跨文档基准对象。");
            bool validDatum = resolved switch
            {
                ISketchPoint sp => Same(sp.GetSketch(), activeSketch) || (originSketch != null && Same(sp.GetSketch(), originSketch)),
                ISketchSegment seg => Same(seg.GetSketch(), activeSketch),
                IFeature feat => feat.GetTypeName2() is "RefPlane" or "RefAxis" or "OriginProfileFeature" or "CoordSys" or "RefPoint",
                IEdge or IVertex or IFace2 => true,
                _ => false
            };
            Need(validDatum, "datum 必须是当前活动草图中的点/线段，或当前文档的原点、基准面、基准轴、边或顶点。");
            origin = resolved;
        }
        else
        {
            origin = Items(originSketch?.GetSketchPoints2()).FirstOrDefault();
        }
        Need(origin != null, "未找到原点，请通过 datum 指定尺寸基准实体句柄。");
        d.ClearSelection2(true);
        int result = sm.FullyDefineSketch(true, relationMask != 0, relationMask, true, 1, origin, 1, origin, 0, 0);
        return new { apiStatus = result, constrainedStatus = activeSketch.GetConstrainedStatus(), note = "以明确基准补齐尺寸；API 返回码未定义，以实际约束状态为准。设计意图需核对尺寸、关系及读回。" };
    }

    public object Extrude(string document, string sketch, double depthMm, bool cut, string endCondition, bool reverse, string? name)
    {
        var d = Document(document); Need(d.SketchManager.ActiveSketch == null, "先结束草图再拉伸。");
        int end = endCondition switch { "blind" => 0, "through_all" when cut => 1, "mid_plane" => 6, _ => throw new ArgumentException("endCondition=blind/mid_plane；切除另支持 through_all。") };
        double depth;
        if (end == 1)
        {
            Need(double.IsFinite(depthMm), "尺寸必须是有限数。");
            depth = depthMm > 0 ? Mm(depthMm) : 0.0;
        }
        else
        {
            depth = Positive(depthMm);
        }
        Exception? primaryError = null;
        try
        {
            Select(document, [sketch], 0, false);
            IFeature f = Required<IFeature>(cut
                ? d.FeatureManager.FeatureCut4(true, false, reverse, end, 0, depth, 0, false, false, false, false, 0, 0, false, false, false, false, false, true, true, false, false, false, 0, 0, false, false)
                : d.FeatureManager.FeatureExtrusion3(true, false, reverse, end, 0, depth, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false), "拉伸");
            string? renameWarning = TryRenameFeature(f, name);
            d.ClearSelection2(true);
            return new { feature = Pack(f, document), name = f.Name, renameWarning, validation = Validate(document) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "拉伸特征后清除选择失败");
        }
    }

    void ReleaseIfUnregisteredCom(object? obj)
    {
        if (obj == null || !Marshal.IsComObject(obj)) return;
        nint ptr = Marshal.GetIUnknownForObject(obj);
        bool tracked;
        try { tracked = identities.ContainsKey(ptr); }
        finally { Marshal.Release(ptr); }
        if (!tracked) SafeReleaseCom(obj);
    }

    public object Geometry(string document, string kind, int offset, int limit)
    {
        var d = Document(document, false); Need(d is IPartDoc, "sw_geometry 用于零件；装配零件通过 component/model 及对应实体 API 查询。");
        Need(offset >= 0 && limit is > 0 and <= 200, "offset >= 0，limit 1..200。");
        if (kind is not ("bodies" or "faces" or "edges"))
            throw new ArgumentException("kind=bodies/faces/edges。");

        var bodies = Items(((IPartDoc)d).GetBodies2(-1, false)).Cast<IBody2>().ToArray();
        long windowStart = offset;
        long windowEnd = (long)offset + limit;
        var items = new List<object>(Math.Min(limit, 200));

        if (kind == "bodies")
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                var body = bodies[i];
                if (i >= windowStart && i < windowEnd)
                {
                    items.Add(new
                    {
                        handle = Ref(body, document),
                        name = body.Name,
                        solid = body.GetType() == 0,
                        exactBoxMm = ExactBox(body),
                        faces = body.GetFaceCount(),
                        edges = body.GetEdgeCount()
                    });
                }
                else
                {
                    ReleaseIfUnregisteredCom(body);
                }
            }
            return new { total = bodies.Length, offset, items, lengthUnit = "mm" };
        }

        int total = 0;
        foreach (var body in bodies)
        {
            int count = kind == "faces" ? body.GetFaceCount() : body.GetEdgeCount();
            long bodyStart = total;
            bool overlapsWindow = count < 0 || (bodyStart < windowEnd && bodyStart + count > windowStart);

            if (!overlapsWindow)
            {
                total += count;
                ReleaseIfUnregisteredCom(body);
                continue;
            }

            var rawItems = Items(kind == "faces" ? body.GetFaces() : body.GetEdges());
            int actualCount = rawItems.Length;
            for (int i = 0; i < actualCount; i++)
            {
                long globalIdx = bodyStart + i;
                var raw = rawItems[i];
                if (globalIdx >= windowStart && globalIdx < windowEnd)
                {
                    if (kind == "faces" && raw is IFace2 f)
                    {
                        items.Add(new
                        {
                            handle = Ref(f, document),
                            areaMm2 = f.GetArea() * 1e6,
                            normal = Pack(f.Normal),
                            approximateBoxMm = (f.GetBox() as double[])?.Select(v => v * 1000).ToArray(),
                            surface = Pack(f.GetSurface(), document)
                        });
                    }
                    else if (kind == "edges" && raw is IEdge e)
                    {
                        items.Add(new
                        {
                            handle = Ref(e, document),
                            startMm = Point(e.GetStartVertex()),
                            endMm = Point(e.GetEndVertex()),
                            curve = Pack(e.GetCurve(), document)
                        });
                    }
                }
                else
                {
                    ReleaseIfUnregisteredCom(raw);
                }
            }
            total += actualCount;
            ReleaseIfUnregisteredCom(body);
        }

        return new { total, offset, items, lengthUnit = "mm" };
    }
    static double[]? Point(object? vertex) => (vertex as IVertex)?.GetPoint() is double[] a ? a.Select(v => v * 1000).ToArray() : null;
    static double[] ExactBox(IBody2 b)
    {
        var r = new double[6];
        for (int i = 0; i < 6; i++)
        {
            var a = new double[3]; a[i % 3] = i < 3 ? -1 : 1;
            Need(b.GetExtremePoint(a[0], a[1], a[2], out double x, out double y, out double z), "极值包围盒查询失败。");
            r[i] = new[] { x, y, z }[i % 3] * 1000;
        }
        return r;
    }

    public object Validate(string document, bool precise = true, JsonElement? expectations = null)
    {
        var d = Document(document); bool rebuild = d.ForceRebuild3(false);
        var features = Features(d).ToArray();
        var analyticGuided = CheckAnalyticContracts(d);
        var polynomialTwist = CheckTwistContracts(d);
        var problems = features.Select(f => { bool warning; int error = f.GetErrorCode2(out warning); return new { name = f.Name, type = f.GetTypeName2(), error, warning }; }).Where(x => x.error != 0)
            .Concat(analyticGuided.Where(c => !c.Valid).Select(c => new { name = c.Name + ": " + c.Error, type = "AnalyticGuidedContract", error = -1, warning = false }))
            .Concat(polynomialTwist.Where(c=>!c.Valid).Select(c=>new { name=c.Name+": "+c.Error,type="PolynomialTwistContract",error=-1,warning=false})).ToArray();
        rebuild &= analyticGuided.All(c => c.Valid)&&polynomialTwist.All(c=>c.Valid);
        var sketches = features.Where(f => f.GetTypeName2() is "ProfileFeature" or "3DProfileFeature")
            .Select(InspectSketch).ToArray();
        var driving = sketches.Where(s => s.Role is "driving" or "unknown").ToArray();
        var sketchStatus = EngineeringMath.Status(driving.Select(s => s.Status == 3 ? "pass" :
            s.Status == null || s.Role == "unknown" ? "unknown" : "fail"));
        var bodies = d is IPartDoc part ? Items(part.GetBodies2(0, false)).Cast<IBody2>().ToArray() : [];
        double? volume = d is IPartDoc ? 0 : null;
        if (bodies.Length > 0)
        {
            var extension = d.Extension;
            bool includeHidden = extension.IncludeMassPropertiesOfHiddenBodies;
            try
            {
                extension.IncludeMassPropertiesOfHiddenBodies = true;
                int massStatus;
                var mass = extension.GetMassProperties2(2, out massStatus, false) as double[];
                Need(massStatus == 0 && mass is { Length: >= 4 }, $"高精度体积计算失败，status={massStatus}。");
                volume = mass![3] * 1e9;
            }
            finally { extension.IncludeMassPropertiesOfHiddenBodies = includeHidden; }
        }
        double? nativeVolume = volume; object? volumeRefinement = null, volumeIntegration = null;
        bool volumeConverged = true;
        double? maxChangeMm3 = null;
        var axial = precise ? bodies.Select(AxisymmetricVolume).ToArray() : [];
        if (axial.Length > 0 && axial.All(x => x != null) && axial.Any(x => x!.HasCone))
        {
            volume = axial.Sum(x => x!.VolumeMm3);
            volumeIntegration = new { method = "analytic_axisymmetric_boundary", bodies = axial,
                note = "从完整同轴圆锥/圆柱面的真实圆边界作有向体积积分；不读取测试预期，不使用面积近似。局部开孔、非圆边、非同轴或斜端面不适用。" };
        }
        else if (precise && bodies.Any(NeedsRefinement))
        {
            var boundary=bodies.Select(PolynomialBoundaryVolume).ToArray();
            if(boundary.All(x=>x!=null))
            {
                volume=boundary.Sum(x=>x!.VolumeMm3);
                volumeIntegration=new { method="polynomial_brep_boundary",bodies=boundary,
                    note="由实际平面裁剪边界和参数矩形多项式曲面进行有向积分；只适用于系数及完整裁剪边界通过检查的实体，不使用设计预期体积。" };
            }
            else { var refined = RefinedVolume(bodies); volume = refined.Volume; volumeRefinement = refined.Report; volumeConverged = refined.Converged; maxChangeMm3 = refined.MaxChangeMm3; }
        }
        object? assembly = null;
        if (d is IAssemblyDoc asm)
        {
            var rows = ComponentStates(asm, document);
            var active = rows.Where(c => !c.Suppressed).ToArray();
            assembly = new { components = rows, activeComponents = active.Length,
                allActiveComponentsConstrained = active.Length > 0 && active.All(c => c.FixedComponent || c.ConstrainedStatus == 3),
                underConstrainedComponents = active.Where(c => !c.FixedComponent && c.ConstrainedStatus == 2).Select(c => c.Name).ToArray(),
                unknownConstraintComponents = active.Where(c => !c.FixedComponent && c.ConstrainedStatus is null or 1 or 7).Select(c => c.Name).ToArray() };
        }
        var exactBoxesMm = bodies.Select(ExactBox).ToArray();
        var combinedBoxMm = bodies.Length == 0 ? null : Enumerable.Range(0, 6)
            .Select(i => i < 3 ? exactBoxesMm.Min(b => b[i]) : exactBoxesMm.Max(b => b[i])).ToArray();
        var acceptance = expectations.HasValue ? VerifyPart(d, document, bodies, volume, combinedBoxMm,
            rebuild && problems.All(x => x.warning), expectations.Value, volumeConverged, maxChangeMm3) : null;
        return new { rebuild, featureIssues = problems, sketches, sketchStatus, activeConfiguration = ActiveConfig(d),
            documentUnitSystem = DocumentUnit(d), acceptance, combinedBoxMm,
            allSketchesFullyConstrained = sketchStatus == "pass", solidBodies = d is IPartDoc ? (int?)bodies.Length : null,
            volumeMm3 = volume, nativeVolumeMm3 = nativeVolume, volumeRefinement, volumeIntegration, analyticGuided, polynomialTwist,
            volumeAccuracyLevel = d is IPartDoc ? (int?)2 : null,
            volumeIsNumericalEstimate = d is IPartDoc, exactBoxesMm, assembly,
            note = "几何和重建报告不等于制造合格；请另核对设计尺寸、完全约束、装配自由度及干涉。草图状态枚举用 sw_api_search 查询。" };
    }

    public object AddComponent(string document, string path, double[] translationMm, bool fixedComponent, double[]? rotation)
    {
        var d = Document(document); var asm = Required<IAssemblyDoc>(d, "装配文档"); path = Absolute(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        Need(ext is ".sldprt" or ".sldasm", "装配体插入组件仅支持 .sldprt 或 .sldasm 文件。");
        Need(File.Exists(path), $"组件文件不存在：{path}");
        _ = ComponentTransformValues(translationMm, rotation);
        if (App.GetOpenDocumentByName(path) == null)
        {
            OpenDocumentCore(path, readOnly: false, allowExistingForCam: true);
            Activate(document);
        }
        var c = Required<IComponent2>(asm.AddComponent5(path, 0, "", false, "", 0, 0, 0), "插入组件");
        var id = Ref(c, document);
        Exception? primaryError = null;
        try
        {
            Select(document, [id], 0, false); asm.UnfixComponent();
            Transform(document, id, translationMm, rotation);
            if (fixedComponent) { Select(document, [id], 0, false); asm.FixComponent(); }
            return new { component = Pack(c, document), name = c.Name2, fixedComponent = c.IsFixed(), transform = c.Transform2 == null ? null : Pack(c.Transform2.ArrayData) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "插入组件后清除选择失败");
        }
    }

    public object Transform(string document, string component, double[] translationMm, double[]? rotation)
    {
        var d = Document(document); var c = Required<IComponent2>(Resolve(component), "组件");
        Need(owners[component] == document, "组件属于其他装配。"); Need(!c.IsFixed(), "组件已固定，请先通过装配 API 浮动组件。");
        var values = ComponentTransformValues(translationMm, rotation);
        ApplyAssemblyTransform(d, c, values);
        var actualTransform = c.Transform2 ?? throw new InvalidOperationException("组件 Transform2 不可用（可能处于轻化或抑制状态）。");
        return new { component, transform = (double[])actualTransform.ArrayData };
    }

    static double[] ComponentTransformValues(double[] translationMm, double[]? rotation)
    {
        Need(translationMm.Length == 3, "translationMm 需要三个值。"); rotation ??= [1, 0, 0, 0, 1, 0, 0, 0, 1];
        Need(rotation.Length == 9 && rotation.All(double.IsFinite), "rotation 必须为 9 个有限数。");
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) Need(Math.Abs(Enumerable.Range(0, 3).Sum(k => rotation[i * 3 + k] * rotation[j * 3 + k]) - (i == j ? 1 : 0)) < 1e-8, "rotation 必须为正交矩阵。");
        double det = rotation[0]*(rotation[4]*rotation[8]-rotation[5]*rotation[7])-rotation[1]*(rotation[3]*rotation[8]-rotation[5]*rotation[6])+rotation[2]*(rotation[3]*rotation[7]-rotation[4]*rotation[6]);
        Need(Math.Abs(det-1) < 1e-8, "rotation 必须为右手旋转矩阵，行列式 +1。");
        var values = new double[16]; Array.Copy(rotation, values, 9); for (int i = 0; i < 3; i++) values[i + 9] = Mm(translationMm[i]); values[12] = 1;
        return values;
    }

    void ApplyAssemblyTransform(IModelDoc2 d, IComponent2 c, double[] values)
    {
        c.Transform2 = (MathTransform)((IMathUtility)App.GetMathUtility()).CreateTransform(values);
        d.EditRebuild3();
        var transformObj = c.Transform2 ?? throw new InvalidOperationException("组件变换后 Transform2 为空，请检查组件解析状态。");
        var actual = (double[])transformObj.ArrayData;
        Need(actual.Take(13).Zip(values.Take(13)).All(x => Math.Abs(x.First - x.Second) < 1e-9), "组件变换未保持，可能被配合约束覆盖。");
    }

    public object Components(string document)
    {
        var d = Document(document, false); var a = Required<IAssemblyDoc>(d, "装配文档");
        return ComponentStates(a, document);
    }

    sealed record ComponentState(string Handle, string Name, string Path, bool FixedComponent, bool Suppressed,
        int? ConstrainedStatus, string? ConstrainedStatusName, string? ConstraintQueryError, object? Transform, object? Model);

    ComponentState[] ComponentStates(IAssemblyDoc a, string document) => Items(a.GetComponents(false)).Cast<IComponent2>().Select(c =>
    {
        bool suppressed = IsSuppressedComponent(c); int? status = null; string? error = null;
        if (!suppressed)
        {
            try { status = c.GetConstrainedStatus(); }
            catch (System.Runtime.InteropServices.COMException e) { error = $"0x{e.HResult:X8}"; }
        }
        return new ComponentState(Ref(c, document), c.Name2, c.GetPathName(), c.IsFixed(), suppressed, status,
            status.HasValue ? Enum.GetName(typeof(swConstrainedStatus_e), status.Value) : null, error,
            c.Transform2 == null ? null : Pack(c.Transform2.ArrayData), Pack(c.GetModelDoc2()));
    }).ToArray();

    static void AssignMateEntities(Action<object> setter, object[] rawEntities)
    {
        try
        {
            setter(rawEntities.Select(e => new DispatchWrapper(e)).ToArray());
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException)
        {
            setter(rawEntities.Select(e => (object)new DispatchWrapper(e)).ToArray());
        }
    }

    object? CreateAssemblyMate(IModelDoc2 doc, IAssemblyDoc assembly, object[] rawEntities, int mateType,
        int alignment, double distanceSi, double angleRad, bool lockRotation, bool flip, out int error)
    {
        var mateData = Required<IMateFeatureData>(assembly.CreateMateData(mateType), "创建配合定义");
        switch ((swMateType_e)mateType)
        {
            case swMateType_e.swMateCOINCIDENT:
            {
                var data = Required<ICoincidentMateFeatureData>(mateData, "重合配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                data.MateAlignment = alignment;
                break;
            }
            case swMateType_e.swMateCONCENTRIC:
            {
                var data = Required<IConcentricMateFeatureData>(mateData, "同心配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                data.MateAlignment = alignment;
                data.LockRotation = lockRotation;
                break;
            }
            case swMateType_e.swMatePERPENDICULAR:
            {
                var data = Required<IPerpendicularMateFeatureData>(mateData, "垂直配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                break;
            }
            case swMateType_e.swMatePARALLEL:
            {
                var data = Required<IParallelMateFeatureData>(mateData, "平行配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                data.MateAlignment = alignment;
                break;
            }
            case swMateType_e.swMateTANGENT:
            {
                var data = Required<ITangentMateFeatureData>(mateData, "相切配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                data.MateAlignment = alignment;
                break;
            }
            case swMateType_e.swMateDISTANCE:
            {
                var data = Required<IDistanceMateFeatureData>(mateData, "距离配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                data.MateAlignment = alignment;
                data.IsAdvancedMate = false;
                data.Distance = distanceSi;
                data.MaximumDistance = distanceSi;
                data.MinimumDistance = distanceSi;
                data.FlipDimension = flip;
                break;
            }
            case swMateType_e.swMateANGLE:
            {
                var data = Required<IAngleMateFeatureData>(mateData, "角度配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                data.MateAlignment = alignment;
                data.IsAdvancedMate = false;
                data.Angle = angleRad;
                data.MaximumAngle = angleRad;
                data.MinimumAngle = angleRad;
                data.FlipDimension = flip;
                break;
            }
            case swMateType_e.swMateLOCK:
            {
                var data = Required<ILockMateFeatureData>(mateData, "锁定配合定义");
                AssignMateEntities(v => data.EntitiesToMate = v, rawEntities);
                break;
            }
            default:
                throw new ArgumentException($"不支持的基础配合类型：{mateType}。");
        }

        doc.ClearSelection2(true);
        var created = assembly.CreateMate(mateData);
        error = mateData.ErrorStatus;
        if (created != null)
        {
            if (created is IFeature feat)
            {
                int featErr = feat.GetErrorCode2(out bool isWarn);
                if (featErr != 0 && !isWarn)
                {
                    if (error == (int)swAddMateError_e.swAddMateError_NoError || error == (int)swAddMateError_e.swAddMateError_ErrorUknown)
                        error = (int)swAddMateError_e.swAddMateError_ErrorUknown;
                    return null;
                }
            }
            if (error == (int)swAddMateError_e.swAddMateError_ErrorUknown)
                error = (int)swAddMateError_e.swAddMateError_NoError;
        }
        return created == null ? null : (created as IFeature)?.GetSpecificFeature2() ?? created;
    }

    public object Mate(string document, string[] entities, int mateType, int alignment, double distanceMm, double angleDeg, bool lockRotation, bool flip)
    {
        var d = Document(document); var a = Required<IAssemblyDoc>(d, "装配文档");
        Need(entities.Length == 2, "基础配合需要两个装配上下文实体。");
        Need(mateType is (>= 0 and <= 6) or (int)swMateType_e.swMateLOCK,
            "此工具提供基础配合（重合/同心/垂直/平行/相切/距离/角度/锁定）；其他高级或机械配合请使用 CreateMate API。");
        Need(alignment is (int)swMateAlign_e.swMateAlignALIGNED
            or (int)swMateAlign_e.swMateAlignANTI_ALIGNED
            or (int)swMateAlign_e.swMateAlignCLOSEST, "alignment 必须为 swMateAlign_e（0/1/2）。");
        Need(!lockRotation || mateType == (int)swMateType_e.swMateCONCENTRIC, "lockRotation 仅用于同心配合。");
        Need(!flip || mateType is (int)swMateType_e.swMateDISTANCE or (int)swMateType_e.swMateANGLE, "flip 仅用于距离或角度配合。");
        double distance = Mm(distanceMm), angle = Unit(angleDeg, "deg");
        var resolved = entities.Select(id =>
        {
            var obj = Resolve(id);
            Need(owners[id] == null || owners[id] == document, "配合实体属于其他文档；请先转换为装配上下文实体。");
            return obj;
        }).ToArray();
        Exception? primaryError = null;
        try
        {
            var mate = CreateAssemblyMate(d, a, resolved, mateType, alignment, distance, angle, lockRotation, flip, out int error);
            Need(mate != null && error == (int)swAddMateError_e.swAddMateError_NoError, $"配合失败，error={error}。");
            d.ClearSelection2(true);
            return new { mate = Pack(mate, document), error, validation = Validate(document) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "创建配合后清除选择失败");
        }
    }

    public object Interference(string document, bool coincidence, JsonElement? expectations = null)
    {
        var d = Document(document); var a = Required<IAssemblyDoc>(d, "装配文档");
        var spec = expectations.HasValue ? ReadSpec<AssemblySpec>(expectations.Value, "expectations") : null;
        // SOLIDWORKS persists this option. Cover manager creation through Done(),
        // including failures, and leave an already disabled option untouched.
        var target = App;
        const int progress = (int)swUserPreferenceToggle_e.swEnableInterfDetProgressDlg;
        bool enabled = target.GetUserPreferenceToggle(progress);
        Exception? failure = null;
        try
        {
            if (enabled)
            {
                target.SetUserPreferenceToggle(progress, false);
                Need(!target.GetUserPreferenceToggle(progress), "无法关闭干涉检查进度窗口，检查未开始。");
            }
            return CheckAssemblyInterference(d, a, document, coincidence, spec);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            if (enabled)
                RunCleanup(failure, () =>
                {
                    target.SetUserPreferenceToggle(progress, true);
                    Need(target.GetUserPreferenceToggle(progress), "未能恢复干涉检查进度窗口设置，请核对 SOLIDWORKS 偏好。");
                }, "恢复干涉检查进度窗口设置失败");
        }
    }

    object CheckAssemblyInterference(IModelDoc2 d, IAssemblyDoc a, string document, bool coincidence, AssemblySpec? spec)
    {
        var manager = a.InterferenceDetectionManager;
        var old = new[] { manager.TreatCoincidenceAsInterference, manager.TreatSubAssembliesAsComponents, manager.IncludeMultibodyPartInterferences, manager.IgnoreHiddenBodies, manager.MakeInterferingPartsTransparent, manager.ShowIgnoredInterferences, manager.UseTransform };
        var selections = (ISelectionMgr)d.SelectionManager;
        // The native interference manager also manages the selection list. Do not nest
        // Suspend/Resume across Done(), especially after components change suppression.
        var previous = SnapshotSelection(selections);
        Exception? outerPrimary = null;
        try
        {
            d.ClearSelection2(true);
            InterferenceRow[] rows;
            Exception? innerPrimary = null;
            try
            {
                manager.TreatCoincidenceAsInterference = coincidence; manager.TreatSubAssembliesAsComponents = false; manager.IncludeMultibodyPartInterferences = true;
                manager.IgnoreHiddenBodies = false; manager.MakeInterferingPartsTransparent = false; manager.ShowIgnoredInterferences = false; manager.UseTransform = false;
                rows = Items(manager.GetInterferences()).Cast<IInterference>().Select(i => new InterferenceRow(i.Volume * 1e9, i.IsPossibleInterference, Items(i.Components).Cast<IComponent2>().Select(c => c.Name2).ToArray())).ToArray();
            }
            catch (Exception ex)
            {
                innerPrimary = ex;
                throw;
            }
            finally
            {
                RunCleanup(innerPrimary, () =>
                {
                    manager.TreatCoincidenceAsInterference = old[0];
                    manager.TreatSubAssembliesAsComponents = old[1];
                    manager.IncludeMultibodyPartInterferences = old[2];
                    manager.IgnoreHiddenBodies = old[3];
                    manager.MakeInterferingPartsTransparent = old[4];
                    manager.ShowIgnoredInterferences = old[5];
                    manager.UseTransform = old[6];
                    manager.Done();
                }, "干涉检测管理器属性恢复/关闭失败");
            }
            var states = Items(a.GetComponents(false)).Cast<IComponent2>()
                .Select(c => (Component: c, Name: c.Name2, State: c.GetSuppression2())).ToArray();
            var active = states.Where(x => x.State != (int)swComponentSuppressionState_e.swComponentSuppressed).ToArray();
            var suppressed = states.Where(x => x.State == (int)swComponentSuppressionState_e.swComponentSuppressed)
                .Select(x => x.Name).ToArray();
            var unresolved = active.Where(x => !IsResolvedComponent(x.Component, x.State)).Select(x => x.Name).ToArray();
            var acceptance = spec == null ? null : VerifyAssembly(d, active.Select(x => x.Component).ToArray(), spec, suppressed, unresolved, document,
                (first, second) => rows.Any(row => row.Components.Contains(first) && row.Components.Contains(second)
                    && (coincidence || row.VolumeMm3 > 0 || row.Possible)));
            return new { activeConfiguration = ActiveConfig(d), acceptance,
                activeComponents = active.Select(x => x.Name).ToArray(),
                scope = "当前配置及位姿，complete 仅指没有未解析的活动组件。", count = rows.Length, interferences = rows, totalVolumeMm3 = rows.Sum(x => x.VolumeMm3),
                complete = unresolved.Length == 0, suppressedComponents = suppressed, unresolvedComponents = unresolved };
        }
        catch (Exception ex)
        {
            outerPrimary = ex;
            throw;
        }
        finally
        {
            RunCleanup(outerPrimary, () =>
            {
                if (previous.Length != 0 || selections.GetSelectedObjectCount2(-1) != 0)
                    RestoreSelection(d, selections, previous);
            }, "干涉检测后选择集恢复失败");
        }
    }

    sealed record InterferenceRow(double VolumeMm3, bool Possible, string[] Components);
}
