using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker : IDisposable
{
    readonly BlockingCollection<Action> queue = new();
    readonly Thread thread;
    readonly ApiCatalog catalog;
    readonly Dictionary<string, object> objects = new();
    readonly Dictionary<string, string?> owners = new();
    readonly Dictionary<nint, string> identities = new();
    readonly HashSet<string> ownedDocuments = new();
    readonly HashSet<string> sessionOpenedDocuments = new();
    // A daemon restart must never recycle a live client's document or array handle.
    readonly string handleScope = Guid.NewGuid().ToString("N");
    long sequence;
    string NextHandle(string kind) => $"{kind}:{handleScope}:{++sequence}";
    ISldWorks? app;
    int connectedProcessId;
    string? connectedRevision;
    bool launchedBySession;
    EventWaitHandle? attachedClient;
    long operationStarted;

    internal sealed record SwRotInstance(
        int ProcessId,
        ISldWorks? Sw,
        bool InRot,
        bool Visible,
        int DocumentCount,
        string? ActiveTitle,
        string? ActivePath,
        string[] DocumentTitles,
        string[] DocumentPaths,
        SwProcessWindowInfo? WindowInfo,
        bool SkippedBecauseBlocked,
        string? ProbeError);

    public SwWorker(ApiCatalog catalog)
    {
        this.catalog = catalog;
        thread = new Thread(Loop) { IsBackground = true, Name = "SOLIDWORKS COM STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    static void SafeReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    void Loop()
    {
        var filter = new MessageFilter();
        CoRegisterMessageFilter(filter, out var old);
        try
        {
            while (!queue.IsCompleted)
            {
                if (queue.TryTake(out var action, 20)) action();
                System.Windows.Forms.Application.DoEvents();
            }
        }
        finally
        {
            try { FinishWorker(); }
            catch (Exception e) { Console.Error.WriteLine($"[sw-worker] 退出清理未完成，{e.Message}"); }
            finally
            {
                DetachLaunch("preserved");
                attachedClient?.Dispose();
            }

            // COM wrappers can also be held by live subscriptions and other consumers.

            objects.Clear();
            owners.Clear();
            identities.Clear();
            temporaryAddIns.Clear();
            companionStartup.Clear();
            ResetResidentBridgeState();
            app = null;
            CoRegisterMessageFilter(old, out _);
        }
    }

    void FinishWorker()
    {
        if (app == null) return;
        using var mutex = new Mutex(false, @"Local\SolidworksMcp.ComOperation");
        try
        {
            if (!mutex.WaitOne(0)) return;
        }
        catch (AbandonedMutexException) { }
        try
        {
            bool mayCleanUp = false;
            try
            {
                if (app != null)
                {
                    VerifyCurrentSession(SessionAccessLevel.ProcessRelease);
                    if (launchedBySession && app.GetDocumentCount() == 0)
                    {
                        var warnings = new List<string>();
                        if (!ExitOwnedInstance(warnings, true, out var warning)) warnings.Add(warning!);
                        foreach (var w in warnings) Console.Error.WriteLine($"[sw-worker] {w}");
                        return;
                    }
                    mayCleanUp = true;
                    RestoreEventSounds(app);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"退出前未完成清理，保留现场。{ex.Message}"); }
            try { StopEvents(); }
            catch (Exception ex) { Console.Error.WriteLine($"[sw-worker] 退出时停止事件订阅异常: {ex.Message}"); }

            if (mayCleanUp)
            {
                try
                {
                    var warnings = new List<string>();
                    UnloadTemporaryAddIns(warnings);
                    UnloadResidentBridgeOnExit(warnings);
                    foreach (var w in warnings)
                        Console.Error.WriteLine($"[sw-worker] 退出时卸载临时插件警告: {w}");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[sw-worker] 退出时卸载临时插件异常: {ex.Message}");
                }

                try
                {
                    var camWarning = RestoreCamIfEmpty();
                    if (!string.IsNullOrWhiteSpace(camWarning))
                        Console.Error.WriteLine($"[sw-worker] 退出时恢复 CAM 警告: {camWarning}");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[sw-worker] 退出时恢复 CAM 异常: {ex.Message}");
                }
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    public Task<T> Run<T>(
        Func<SwWorker, T> action,
        CancellationToken ct = default,
        bool quietEvents = false,
        bool connecting = false,
        SessionAccessLevel access = SessionAccessLevel.Interactive,
        string? targetDocument = null)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(() =>
        {
            if (ct.IsCancellationRequested) { result.TrySetCanceled(ct); return; }
            // 同一台电脑上的多个本服务进程共享锁；锁覆盖完整操作，不能跨 STA 线程调用 COM。
            using var mutex = new Mutex(false, @"Local\SolidworksMcp.ComOperation");
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new InvalidOperationException("另一 MCP 会话仍在操作 SOLIDWORKS，请稍后读取状态。");
                if (ct.IsCancellationRequested) { result.TrySetCanceled(ct); return; }
                Interlocked.Exchange(ref operationStarted, System.Environment.TickCount64);
                if (app != null && !connecting) VerifyCurrentSession(access, targetDocument);
                result.TrySetResult(quietEvents ? WithoutEventSounds(() => action(this)) : action(this));
            }
            catch (TargetInvocationException e) { result.TrySetException(e.InnerException ?? e); }
            catch (Exception e) { result.TrySetException(e); }
            finally { Interlocked.Exchange(ref operationStarted, 0); if (acquired) mutex.ReleaseMutex(); }
        }, ct);
        return result.Task;
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        if (!thread.Join(OwnedProcessExitTimeoutMs + 5000))
            Console.Error.WriteLine("[sw-worker] 清理尚未完成。请用 sw daemon orphans 核对进程。");
    }

    void PrepareSessionSwitch(List<string> warnings)
    {
        RestoreEventSounds(App);
        StopEvents();
        UnloadTemporaryAddIns(warnings);
        UnloadResidentBridgeOnExit(warnings);
    }

    void ResetSessionState()
    {
        attachedClient?.Dispose();
        attachedClient = null;
        Volatile.Write(ref connectedRevision, null);
        StopEvents();
        lock (eventLog) { eventLog.Clear(); eventSessionStart = eventSequence; }
        eventErrors.Clear();
        temporaryAddIns.Clear();
        companionStartup.Clear();
        ResetResidentBridgeState();
        requestedSimulationEdition = null;
        camPausedForOpen = false;
        _flowDocs.Clear();
        nativeCostingCache.Clear();
        ClearSimulationAdvancedState();
        objects.Clear();
        owners.Clear();
        identities.Clear();
        ownedDocuments.Clear();
        sessionOpenedDocuments.Clear();
        baselineDocuments.Clear();
        authorizedIdentities.Clear();
        connectedFrame = 0;
        sessionPaused = false;
        externalDocumentObserved = false;
        lastSessionObservation = null;
    }

    internal List<SwRotInstance> DiscoverRotInstances(IReadOnlyDictionary<int, SwProcessWindowInfo> winMap, int? requestedPid)
    {
        var swByPid = new Dictionary<int, ISldWorks>();
        var skippedBlocked = new HashSet<int>();
        RequireInteractiveDesktop();
        // A CLSID moniker has no verifiable process identity before binding.
        // Only use a named PID with an eligible top-level window on this desktop.
        var candidates = winMap.Values.Where(w => w.FrameCandidates.Any(h => UsableFrame(h, w.ProcessId)))
            .Select(w => w.ProcessId).ToHashSet();

        IBindCtx? bindCtx = null;
        IRunningObjectTable? rot = null;
        IEnumMoniker? enumMoniker = null;
        try
        {
            if ((requestedPid is int target ? candidates.Contains(target) : candidates.Count > 0) &&
                CreateBindCtx(0, out bindCtx) == 0 && GetRunningObjectTable(0, out rot) == 0 && bindCtx != null && rot != null)
            {
                rot.EnumRunning(out enumMoniker);
                if (enumMoniker != null)
                {
                    enumMoniker.Reset();
                    var fetched = new IMoniker[1];
                    while (enumMoniker.Next(1, fetched, IntPtr.Zero) == 0)
                    {
                        var moniker = fetched[0];
                        if (moniker == null) continue;
                        try
                        {
                            string? displayName = null;
                            try { moniker.GetDisplayName(bindCtx, null, out displayName); }
                            catch { continue; }
                            if (string.IsNullOrEmpty(displayName)) continue;

                            var trimmed = displayName.TrimStart('!');
                            if (trimmed.StartsWith("SolidWorks_PID_", StringComparison.OrdinalIgnoreCase)
                                && int.TryParse(trimmed["SolidWorks_PID_".Length..], out int pid))
                            {
                                if (!candidates.Contains(pid) || (requestedPid.HasValue && requestedPid != pid)) continue;
                                if (winMap[pid].IsHung || winMap[pid].PotentiallyBlocked)
                                {
                                    skippedBlocked.Add(pid);
                                    continue;
                                }
                                try
                                {
                                    if (rot.GetObject(moniker, out var raw) == 0)
                                    {
                                        if (raw is ISldWorks sw)
                                        {
                                            if (!swByPid.TryAdd(pid, sw)) SafeReleaseCom(sw);
                                        }
                                        else
                                        {
                                            SafeReleaseCom(raw);
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                        finally { Marshal.ReleaseComObject(moniker); }
                    }
                }
            }
        }
        finally
        {
            if (enumMoniker != null) Marshal.ReleaseComObject(enumMoniker);
            if (rot != null) Marshal.ReleaseComObject(rot);
            if (bindCtx != null) Marshal.ReleaseComObject(bindCtx);
        }

        var allPids = new SortedSet<int>(swByPid.Keys);
        foreach (var pid in skippedBlocked) allPids.Add(pid);
        foreach (var pid in winMap.Keys) allPids.Add(pid);

        var result = new List<SwRotInstance>(allPids.Count);
        foreach (var pid in allPids)
        {
            winMap.TryGetValue(pid, out var wi);
            if (swByPid.TryGetValue(pid, out var sw))
            {
                bool vis = false;
                string? activeTitle = null;
                string? activePath = null;
                string[] docTitles = [];
                string[] docPaths = [];
                string? probeErr = null;
                try
                {
                    var frame = RequireFrame(sw, pid);
                    vis = true;
                    var docs = WorkingDocuments(sw, frame);
                    docTitles = docs.Select(d => d.GetTitle() ?? "").ToArray();
                    docPaths = docs.Select(d => d.GetPathName() ?? "").ToArray();
                    if (sw.ActiveDoc is IModelDoc2 act)
                    {
                        activeTitle = act.GetTitle();
                        activePath = act.GetPathName();
                    }
                }
                catch (Exception ex)
                {
                    probeErr = ex.Message;
                    if (!Same(app, sw)) SafeReleaseCom(sw);
                }

                result.Add(new SwRotInstance(pid, probeErr == null ? sw : null, true, vis, docTitles.Length, activeTitle, activePath, docTitles, docPaths, wi, false, probeErr));
            }
            else
            {
                bool blocked = skippedBlocked.Contains(pid);
                result.Add(new SwRotInstance(pid, null, false, candidates.Contains(pid), 0, null, null, [], [], wi, blocked,
                    !candidates.Contains(pid) ? InteractiveSessionPolicy.Hidden : null));
            }
        }
        return result;
    }

    static int MatchDocumentScore(SwRotInstance inst, string query)
    {
        if (inst.Sw == null || inst.DocumentCount == 0) return 0;
        string? fullQuery = null;
        try { if (Path.IsPathFullyQualified(query)) fullQuery = Path.GetFullPath(query); }
        catch { }

        int best = 0;
        for (int i = 0; i < inst.DocumentTitles.Length; i++)
        {
            var path = i < inst.DocumentPaths.Length ? inst.DocumentPaths[i] : "";
            var title = inst.DocumentTitles[i] ?? "";
            if (!string.IsNullOrEmpty(fullQuery))
            {
                try
                {
                    if (!string.IsNullOrEmpty(path) && string.Equals(Path.GetFullPath(path), fullQuery, StringComparison.OrdinalIgnoreCase))
                        best = Math.Max(best, 4);
                }
                catch { }
                continue;
            }
            if (!string.IsNullOrEmpty(path))
            {
                if (string.Equals(Path.GetFileName(path), query, StringComparison.OrdinalIgnoreCase))
                    best = Math.Max(best, 3);
                else if (path.Contains(query, StringComparison.OrdinalIgnoreCase))
                    best = Math.Max(best, 2);
            }
            if (string.Equals(title, query, StringComparison.OrdinalIgnoreCase))
                best = Math.Max(best, 3);
            else if (title.Contains(query, StringComparison.OrdinalIgnoreCase))
                best = Math.Max(best, 1);
        }
        return best;
    }

    static int MatchSingleDocumentScore(IModelDoc2 doc, string query)
    {
        string? fullQuery = null;
        try { if (Path.IsPathFullyQualified(query)) fullQuery = Path.GetFullPath(query); }
        catch { }

        string path = doc.GetPathName() ?? "";
        string title = doc.GetTitle() ?? "";
        if (!string.IsNullOrEmpty(fullQuery))
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && string.Equals(Path.GetFullPath(path), fullQuery, StringComparison.OrdinalIgnoreCase))
                    return 4;
            }
            catch { }
            return 0;
        }
        int score = 0;
        if (!string.IsNullOrEmpty(path))
        {
            if (string.Equals(Path.GetFileName(path), query, StringComparison.OrdinalIgnoreCase))
                score = Math.Max(score, 3);
            else if (path.Contains(query, StringComparison.OrdinalIgnoreCase))
                score = Math.Max(score, 2);
        }
        if (string.Equals(title, query, StringComparison.OrdinalIgnoreCase))
            score = Math.Max(score, 3);
        else if (title.Contains(query, StringComparison.OrdinalIgnoreCase))
            score = Math.Max(score, 1);
        return score;
    }

    public ISldWorks App => app ?? throw new InvalidOperationException("尚未连接，请调用 sw_connect。");

    public object Connect(bool launch = false, bool visible = true, int? processId = null, string? targetDocument = null, bool closeEmptyInstances = false)
    {
        if (!visible) throw new SessionSafetyException(InteractiveSessionPolicy.Hidden);
        RequireInteractiveDesktop();
        var switchWarnings = new List<string>();
        int previousPid = Volatile.Read(ref connectedProcessId);
        var winMap = InspectSwProcesses(0);
        if (app != null && !winMap.ContainsKey(previousPid))
        {
            // The previous process exited. Do not send cleanup calls to a stale object.
            if (Interlocked.Exchange(ref eventSoundsSuppressed, 0) != 0)
                switchWarnings.Add($"旧实例 PID={previousPid} 已失联，无法确认事件声音恢复。");
            app = null;
            previousPid = 0;
            Volatile.Write(ref connectedProcessId, 0);
            DetachLaunch("disconnected");
            ResetSessionState();
        }
        if (app != null) VerifyCurrentSession(SessionAccessLevel.Diagnostic);
        var instances = DiscoverRotInstances(winMap, processId);

        ISldWorks? chosenSw = null;
        int chosenPid = 0;
        bool spawnedNew = false;
        bool adoptedChosen = false;

        try
        {
            var available = instances.Where(i => i.Sw != null).ToArray();
            if (processId.HasValue && available.Length == 0)
            {
                if (!winMap.ContainsKey(processId.Value))
                    throw new ArgumentException($"未找到运行中的 SOLIDWORKS 进程 PID={processId.Value}。");
                var reason = instances.FirstOrDefault(i => i.ProcessId == processId)?.ProbeError
                    ?? "主窗口尚未就绪、被阻塞或无法通过 PID 连接。";
                throw new SessionSafetyException($"拒绝连接 PID={processId}。{reason}");
            }
            SwRotInstance? selected;
            if (!string.IsNullOrWhiteSpace(targetDocument))
            {
                var matches = available.Select(i => (Instance: i, Score: MatchDocumentScore(i, targetDocument)))
                    .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ToArray();
                if (matches.Length == 0 || (matches.Length > 1 && matches[0].Score == matches[1].Score))
                    throw new SessionSafetyException("没有唯一匹配的可见实例，请核对 processId 和 targetDocument。");
                selected = matches[0].Instance;
            }
            else if (app != null && !processId.HasValue)
            {
                selected = available.SingleOrDefault(i => i.ProcessId == previousPid)
                    ?? throw new SessionSafetyException("当前实例不可用，拒绝自动切换进程。");
            }
            else if (available.Length > 1)
                throw new SessionSafetyException("有多个可见实例，请通过 processId 或 targetDocument 明确选择。");
            else selected = available.SingleOrDefault();

            if (selected == null)
            {
                if (winMap.Count != 0)
                    throw new SessionSafetyException("已有 SOLIDWORKS 进程但没有可确认的可见实例。请检查主窗口、桌面和阻塞状态，不重复启动。");
                if (!launch) throw new InvalidOperationException("SOLIDWORKS 未运行。使用 launch=true 启动。");
                selected = StartVisibleInstance();
                instances.Add(selected);
                spawnedNew = true;
            }

            chosenSw = selected.Sw!;
            chosenPid = selected.ProcessId;
            var frame = RequireFrame(chosenSw, chosenPid);
            var visibleDocs = WorkingDocuments(chosenSw, frame);
            if (!spawnedNew && launch && !processId.HasValue && string.IsNullOrWhiteSpace(targetDocument) &&
                app == null && visibleDocs.Length != 0)
                throw new SessionSafetyException("已有文档正在使用，请核对会话并指定 processId 或 targetDocument。");
            string revision = chosenSw.RevisionNumber();
            SwCompatibility.Verify(revision);
            bool switchedInstance = app != null && !Same(app, chosenSw);
            if (switchedInstance)
            {
                VerifyCurrentSession();
                var warning = RestoreCamIfEmpty();
                Need(!camPausedForOpen, warning ?? "请先关闭本会话打开的文档并恢复 CAM，再切换实例。");
                if (launchedBySession)
                {
                    if (!ExitOwnedInstance(switchWarnings, false, out var exitWarning))
                        throw new SessionSafetyException(exitWarning!);
                }
                else
                {
                    PrepareSessionSwitch(switchWarnings);
                    ResetSessionState();
                }
            }
            if (spawnedNew)
            {
                launchedBySession = true;
                ledger.Mark(launchRecord!, "connected");
            }
            else if (!launchedBySession)
                attachedClient ??= AttachClient(chosenPid);

            app = chosenSw;
            adoptedChosen = true;
            connectedFrame = (nint)frame.GetHWndx64();
            Volatile.Write(ref connectedProcessId, chosenPid);
            Volatile.Write(ref connectedRevision, revision);

            // Repeating an unqualified connect must not absorb new user documents.
            bool hasExplicitTarget = !string.IsNullOrWhiteSpace(targetDocument);
            if (previousPid == 0 || switchedInstance)
            {
                baselineDocuments.Clear();
                authorizedIdentities.Clear();
                // A new process must start empty. A document arriving during startup
                // belongs to the user and remains outside the authorized set.
                if (!spawnedNew)
                {
                    if (hasExplicitTarget)
                    {
                        var docMatches = visibleDocs
                            .Select(doc => (Doc: doc, Score: MatchSingleDocumentScore(doc, targetDocument!)))
                            .Where(x => x.Score > 0)
                            .OrderByDescending(x => x.Score)
                            .ToArray();
                        if (docMatches.Length == 0 || (docMatches.Length > 1 && docMatches[0].Score == docMatches[1].Score))
                            throw new SessionSafetyException("在所选实例中没有唯一匹配 targetDocument 的可见文档，请核对文档路径或标题。");
                        var matched = docMatches[0].Doc;
                        var matchedId = Ref(matched);
                        baselineDocuments.Add(matchedId);
                        TrackAuthorizedDocument(matched, matchedId);
                    }
                    else
                    {
                        foreach (var doc in visibleDocs)
                        {
                            var id = Ref(doc);
                            baselineDocuments.Add(id);
                            TrackAuthorizedDocument(doc, id);
                        }
                    }
                }
                sessionPaused = false;
            }
            else if (hasExplicitTarget)
            {
                var docMatches = visibleDocs
                    .Select(doc => (Doc: doc, Score: MatchSingleDocumentScore(doc, targetDocument!)))
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .ToArray();
                if (docMatches.Length == 0 || (docMatches.Length > 1 && docMatches[0].Score == docMatches[1].Score))
                    throw new SessionSafetyException("在所选实例中没有唯一匹配 targetDocument 的可见文档，请核对文档路径或标题。");
                var matched = docMatches[0].Doc;
                var matchedId = Ref(matched);
                baselineDocuments.Add(matchedId);
                TrackAuthorizedDocument(matched, matchedId);
            }
            VerifyCurrentSession(SessionAccessLevel.Diagnostic);
            var closedEmptyProcessIds = Array.Empty<int>();
            var docInfos = Documents();
            bool hasUserOpenedDocs = visibleDocs.Any(doc =>
            {
                var id = Ref(doc);
                return !ownedDocuments.Contains(id) && !sessionOpenedDocuments.Contains(id);
            });
            string collaborationMode = hasUserOpenedDocs
                ? "live_user_session"
                : "standalone_session";

            var instanceSummaries = instances
                .Where(i => !closedEmptyProcessIds.Contains(i.ProcessId))
                .Select(i => new
                {
                    processId = i.ProcessId,
                    connected = i.ProcessId == chosenPid,
                    inRot = i.InRot,
                    visible = i.Visible,
                    documentCount = i.DocumentCount,
                    activeTitle = i.ActiveTitle,
                    mainWindowTitle = i.WindowInfo?.MainWindowTitle ?? "",
                    isForeground = i.WindowInfo?.IsForeground ?? false,
                    potentiallyBlocked = i.WindowInfo?.PotentiallyBlocked ?? false,
                    skippedBecauseBlocked = i.SkippedBecauseBlocked,
                    eligible = i.Sw != null,
                    probeError = i.ProbeError
                })
                .ToArray();

            return new
            {
                application = Pack(app),
                processId = chosenPid,
                revision,
                compatibility = SwCompatibility.Describe(revision),
                cleanupWarning = closeEmptyInstances ? "已保留其他实例。仅允许释放本会话创建且已清空的实例。" : null,
                documents = docInfos,
                switchedInstance,
                addInWarnings = switchWarnings,
                launchedBySession,
                launchTaskId = launchRecord?.TaskId,
                visible = true,
                desktop = @"WinSta0\Default",
                collaborationMode,
                runningCommand = RunningCommandInfo(),
                closedEmptyProcessIds,
                instances = instanceSummaries
            };
        }
        finally
        {
            if (!adoptedChosen && !launchedBySession && launchRecord != null)
                DetachLaunch("startupUnconfirmed");
            foreach (var inst in instances)
            {
                if (inst.Sw != null && !Same(inst.Sw, chosenSw) && !Same(inst.Sw, app))
                    SafeReleaseCom(inst.Sw);
            }
            if (!adoptedChosen && chosenSw != null && !Same(chosenSw, app))
                SafeReleaseCom(chosenSw);
        }
    }

    object? RunningCommandInfo() => RunningCommandInfo(app);

    internal static object? RunningCommandInfo(ISldWorks? sw)
    {
        if (sw == null) return null;
        try
        {
            sw.GetRunningCommandInfo(out int commandId, out string pmTitle, out bool isUiActive);
            if (isUiActive || !string.IsNullOrEmpty(pmTitle))
                return new { commandId, title = pmTitle ?? "", uiActive = isUiActive };
        }
        catch { }
        return null;
    }

    internal string? CurrentRevision => Volatile.Read(ref connectedRevision);

    internal string? RevisionBaselineWarning() => SwCompatibility.Profile.RevisionWarning(CurrentRevision);

    public object Documents()
    {
        DrainDestroyedDocumentSubscriptions();
        return Items(App.GetDocuments()).Cast<IModelDoc2>().Select(DocInfo).ToArray();
    }

    public object DocInfo(IModelDoc2 doc)
    {
        var docId = Ref(doc);
        bool readOnly = false;
        try { readOnly = doc.IsOpenedReadOnly(); } catch { }
        int selectionCount = 0;
        try { if (doc.SelectionManager is ISelectionMgr selMgr) selectionCount = selMgr.GetSelectedObjectCount2(-1); } catch { }
        object? activeSketch = null;
        try
        {
            if (doc.SketchManager?.ActiveSketch is ISketch sk)
            {
                var skFeat = sk as IFeature;
                activeSketch = new
                {
                    sketch = Ref(sk, docId),
                    feature = skFeat != null ? Ref(skFeat, docId) : null,
                    name = skFeat?.Name,
                    segmentCount = Items(sk.GetSketchSegments()).Length,
                    constrainedStatus = sk.GetConstrainedStatus()
                };
            }
        }
        catch { }

        var workingDocs = TryGetWorkingDocuments();
        bool isTopLevel = workingDocs.Any(w => Same(w, doc));
        bool authorized = IsAuthorizedDocument(docId, doc, workingDocs, allowReferencedComponent: true);
        bool external = isTopLevel && !IsAuthorizedTopLevelId(docId);

        return new
        {
            document = docId,
            camPausedForOpen,
            title = doc.GetTitle(),
            path = doc.GetPathName(),
            type = doc.GetType(),
            dirty = doc.GetSaveFlag(),
            active = Same(doc, App.ActiveDoc),
            visible = doc.Visible,
            createdBySession = ownedDocuments.Contains(docId),
            openedBySession = sessionOpenedDocuments.Contains(docId),
            authorized,
            external,
            configuration = TryReadConfigurationName(doc),
            readOnly,
            selectionCount,
            activeSketch
        };
    }

    public IModelDoc2 Document(string id, bool active = true, bool allowReferencedComponent = false)
    {
        var doc = Resolve(id) as IModelDoc2 ?? throw new ArgumentException("document 必须是 IModelDoc2 句柄。");
        if (!Items(App.GetDocuments()).Any(o => Same(o, doc)))
        {
            ForgetDocumentHandles(id);
            throw new InvalidOperationException("文档已关闭，句柄失效。");
        }
        var workingDocs = TryGetWorkingDocuments();
        bool isTopLevel = workingDocs.Any(w => Same(w, doc));
        if (!IsAuthorizedDocument(id, doc, workingDocs, allowReferencedComponent))
            throw DenyUnauthorizedDocument(doc.GetTitle());
        if (!allowReferencedComponent || isTopLevel)
            RequireVisibleDocument(doc);
        if (active && !Same(doc, App.ActiveDoc)) throw new InvalidOperationException("目标文档当前未激活；先调用 sw_document_activate，防止修改错误文档。");
        return doc;
    }

    public string Ref(object obj, string? owner = null) => RegisterReference(obj, owner, false);

    string RegisterReference(object obj, string? owner, bool sketchSegment)
    {
        if (Marshal.IsComObject(obj))
        {
            var ptr = Marshal.GetIUnknownForObject(obj);
            try
            {
                bool application = !sketchSegment && obj is ISldWorks;
                bool model = !sketchSegment && !application && obj is IModelDoc2;
                if (application) owner = null;
                if (identities.TryGetValue(ptr, out var previous))
                {
                    if (application) owners[previous] = null;
                    else if (model) owners[previous] = previous;
                    return previous;
                }
                var id = NextHandle("sw");
                identities[ptr] = id; objects[id] = obj; owners[id] = owner;
                if (model) owners[id] = id;
                return id;
            }
            finally { Marshal.Release(ptr); }
        }
        var aid = NextHandle("array"); objects[aid] = obj; owners[aid] = owner; return aid;
    }

    public object Resolve(string id) => objects.TryGetValue(id, out var value) ? value
        : throw new ArgumentException($"句柄 {id} 不存在或已失效；请重新读取对象。");

    public object? Pack(object? value, string? owner = null)
    {
        if (value == null) return null;
        if (value is string || value is bool || value.GetType().IsPrimitive || value is decimal) return value;
        if (value is byte[] bytes) return new { encoding = "base64", value = Convert.ToBase64String(bytes) };
        if (value is Array array)
            return ComArrayPacking.Pack(array, item => Pack(item, owner), () => Ref(array, owner));
        if (Marshal.IsComObject(value))
        {
            // Sketch segments have one public interface in the advertised set. Avoid
            // querying every unrelated add-in interface per element across processes.
            if (value is ISketchSegment)
                return new { @ref = RegisterReference(value, owner, true), interfaces = new[] { nameof(ISketchSegment) } };
            var supported = new List<string>();
            foreach (var name in new[] { "IModelDoc2", "IPartDoc", "IAssemblyDoc", "IDrawingDoc", "IView", "ISheet", "IAnnotation", "IInspectionProject", "IInspectionProjectData", "IFeature", "ISketch", "ISketchPoint", "IBody2", "IFace2", "IEdge", "IVertex", "IEntity", "IComponent2", "IDimension", "IDisplayDimension", "ISldWorks", "IFeatureWorksApp", "IInspectionAddinMgr", "IRouteManager", "IToolboxConfiguratorAddin", "ISw3DPrinter", "ICwAddincallback", "ICosmosWorks", "ICWModelDoc", "ICWStudyManager", "ICWStudy", "ICWSolidManager", "ICWSolidComponent", "ICWSolidBody", "ICWMaterial", "ICWLoadsAndRestraintsManager", "ICWLoadsAndRestraints", "ICWRestraint", "ICWForce", "ICWPressure", "ICWGravity", "ICWTemperature", "ICWConvection", "ICWMesh", "ICWMeshControl", "ICWResults", "ICWPlot", "ICWContactManager", "ICWFrequencyStudyOptions", "ICWBucklingStudyOptions", "ICWThermalStudyOptions", "ICWTopologyStudyManager" })
                if (catalog.Interfaces.TryGetValue(name, out var t) && t.IsInstanceOfType(value)) supported.Add(name);
            return new { @ref = Ref(value, owner), interfaces = supported };
        }
        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public object ArrayPage(string handle, int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 500) throw new ArgumentException("offset >= 0，limit 1..500。");
        var a = Resolve(handle) as Array ?? throw new ArgumentException("不是数组句柄。");
        return new { count = a.Length, offset, items = a.Cast<object?>().Skip(offset).Take(limit).Select(x => Pack(x, owners[handle])).ToArray() };
    }

    public static bool Same(object? a, object? b)
    {
        if (ReferenceEquals(a,b)) return true;
        if (a == null || b == null || !Marshal.IsComObject(a) || !Marshal.IsComObject(b)) return false;
        nint x = 0, y = 0;
        try
        {
            x = Marshal.GetIUnknownForObject(a);
            y = Marshal.GetIUnknownForObject(b);
            return x == y;
        }
        catch (Exception ex) when (ex is InvalidComObjectException or COMException) { return false; }
        finally
        {
            if (x != 0) Marshal.Release(x);
            if (y != 0) Marshal.Release(y);
        }
    }
    public static object[] Items(object? value) => value is Array a ? a.Cast<object>().ToArray() : [];

    public object Invoke(string handle, string interfaceName, string member, string operation, JsonElement arguments, string? expectedDocument)
    {
        if (ApiInvocationPolicy.Blocked(interfaceName, member, operation))
            throw new ArgumentException(ApiInvocationPolicy.Reason);
        bool safeReadOnly = ApiInvocationPolicy.IsSafeReadOnlyCall(interfaceName, member, operation);
        var obj = Resolve(handle);
        if (owners[handle] is { } documentOwner) Document(documentOwner, false, allowReferencedComponent: safeReadOnly);
        var t = catalog.Interface(interfaceName);
        if (ApiCatalog.MetadataOnly(t.Assembly)) throw new ArgumentException("此库仅供查询元数据，不支持直接调用。");
        if (!t.IsInstanceOfType(obj)) throw new ArgumentException($"对象不支持 {interfaceName}。");
        if (operation is not ("call" or "get" or "set")) throw new ArgumentException("operation 必须为 call/get/set。");
        if (operation != "get")
        {
            if (expectedDocument == null) throw new ArgumentException("call/set 必须提供 expectedDocument；无文档的应用级调用使用 session。");
            if (expectedDocument != "session") Document(expectedDocument, active: !safeReadOnly, allowReferencedComponent: safeReadOnly);
            else if (owners[handle] != null) throw new ArgumentException("文档对象必须提供实际 expectedDocument，不能使用 session。");
            if (owners[handle] is { } owner && expectedDocument != owner) throw new ArgumentException("对象属于其他文档。");
        }
        var method = operation == "call" ? t.GetMethods().SingleOrDefault(m => m.Name == member && !m.IsSpecialName)
            : operation == "get" ? t.GetProperty(member)?.GetMethod : t.GetProperty(member)?.SetMethod;
        if (method == null) throw new ArgumentException("成员不存在或不可读写，请先 sw_api_describe。");
        if (ApiCatalog.NativeOnly(method)) throw new ArgumentException("该成员使用原生 I 接口/指针；请选择对应 Automation/SAFEARRAY 版本。");
        if (arguments.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)) throw new ArgumentException("arguments 必须是参数名到值的对象。");
        var pars = method.GetParameters();
        var valid = pars.Select(p => p.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (operation == "set") valid.Add("value");
        if (arguments.ValueKind == JsonValueKind.Object)
            foreach (var p in arguments.EnumerateObject()) if (!valid.Contains(p.Name)) throw new ArgumentException($"未知参数 {p.Name}。");
        var values = new object?[pars.Length];
        for (int i = 0; i < pars.Length; i++)
        {
            var p = pars[i]; var pt = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
            var matches = arguments.ValueKind == JsonValueKind.Object ? arguments.EnumerateObject().Where(x =>
                string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase) || (operation == "set" && i == pars.Length - 1 && x.Name.Equals("value", StringComparison.OrdinalIgnoreCase))).ToArray() : [];
            if (matches.Length > 1) throw new ArgumentException($"参数 {p.Name} 重复；属性赋值统一使用 value。");
            var found = matches.FirstOrDefault();
            if (found.Value.ValueKind != JsonValueKind.Undefined) values[i] = Decode(found.Value, pt, safeReadOnly);
            else if (p.IsOut && !p.IsIn) values[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
            else if (p.IsOptional) values[i] = Type.Missing;
            else throw new ArgumentException($"缺少参数 {p.Name} ({ApiCatalog.TypeName(pt)})。");
        }
        var result = method.Invoke(obj, values);
        var ownerId = expectedDocument is null or "session" ? owners[handle] : expectedDocument;
        var outputs = pars.Select((p, i) => (p, i)).Where(x => x.p.ParameterType.IsByRef)
            .ToDictionary(x => x.p.Name!, x => Pack(values[x.i], ownerId));
        return new { value = Pack(result, ownerId), outParameters = outputs, note = "返回值仅表示 API 调用结果；建模完成后必须 sw_validate。" };
    }

    object? Decode(JsonElement e, Type type, bool allowReferencedComponent = false)
    {
        if (e.ValueKind == JsonValueKind.Null)
        {
            if (type.IsValueType) throw new ArgumentException($"{type.Name} 不接受 null。");
            return null;
        }
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("$ref", out var reference))
            {
                var id = reference.GetString()!;
                var resolved = Resolve(id);
                if (owners[id] is { } owner) Document(owner, false, allowReferencedComponent: allowReferencedComponent);
                return resolved;
            }
            if (e.TryGetProperty("$enum", out var en))
            {
                var full = en.GetString()!; int dot = full.LastIndexOf('.');
                if (dot < 1 || !catalog.Enums.TryGetValue(full[..dot], out var enumType)) throw new ArgumentException("枚举格式为 swXXX_e.member。");
                var value = Enum.Parse(enumType, full[(dot + 1)..]);
                if (type.IsEnum && type != enumType) throw new ArgumentException("枚举类型不匹配。");
                return type.IsEnum ? value : Convert.ChangeType(value, type == typeof(object) ? Enum.GetUnderlyingType(enumType) : type);
            }
            if (e.TryGetProperty("$bytes", out var bs)) return Convert.FromBase64String(bs.GetString()!);
            if (e.TryGetProperty("$array", out var at))
            {
                var element = at.GetString() switch { "Double" => typeof(double), "Single" => typeof(float), "Boolean" => typeof(bool), "Int16" => typeof(short), "Int64" => typeof(long), "Int32" => typeof(int), "String" => typeof(string), "Object" => typeof(object), "Dispatch" => typeof(DispatchWrapper), "Byte" => typeof(byte), _ => throw new ArgumentException("$array 支持 Double/Single/Boolean/Int16/Int32/Int64/String/Object/Dispatch/Byte。") };
                var items = e.GetProperty("items").EnumerateArray().ToArray();
                var a = Array.CreateInstance(element, items.Length);
                for (int i = 0; i < items.Length; i++) a.SetValue(element == typeof(DispatchWrapper) ? new DispatchWrapper(Decode(items[i], typeof(object), allowReferencedComponent)) : Decode(items[i], element, allowReferencedComponent), i);
                return a;
            }
            throw new ArgumentException("COM 对象请使用 {$ref:句柄}，数组使用 {$array:类型,items:[]}。");
        }
        if (e.ValueKind == JsonValueKind.Array)
        {
            var element = type.IsArray ? type.GetElementType()! : typeof(object);
            var items = e.EnumerateArray().ToArray(); var array = Array.CreateInstance(element, items.Length);
            for (int i = 0; i < items.Length; i++) array.SetValue(Decode(items[i], element, allowReferencedComponent), i);
            return array;
        }
        if (type == typeof(object)) return e.ValueKind switch { JsonValueKind.String => e.GetString(), JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number => e.TryGetInt32(out var n) ? (object)n : e.GetDouble(), _ => throw new ArgumentException("不支持的 JSON 值。") };
        return JsonSerializer.Deserialize(e.GetRawText(), type);
    }

    static void RunCleanup(Exception? primaryError, Action cleanup, string cleanupContext)
    {
        try
        {
            cleanup();
        }
        catch (Exception cleanupError)
        {
            if (primaryError != null)
                throw new AggregateException($"{cleanupContext}：{cleanupError.Message}", primaryError, cleanupError);
            throw;
        }
    }

    [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable prot);
    [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);
    [DllImport("ole32.dll")] static extern int CoRegisterMessageFilter(IOleMessageFilter? filter, out IOleMessageFilter? previous);
    [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleMessageFilter
    {
        [PreserveSig] int HandleInComingCall(int type, nint task, int tick, nint info);
        [PreserveSig] int RetryRejectedCall(nint task, int tick, int reject);
        [PreserveSig] int MessagePending(nint task, int tick, int pending);
    }
    sealed class MessageFilter : IOleMessageFilter
    {
        public int HandleInComingCall(int type, nint task, int tick, nint info) => 0;
        public int RetryRejectedCall(nint task, int tick, int reject) => reject == 2 && tick < 10000 ? 100 : -1;
        public int MessagePending(nint task, int tick, int pending) => 2;
    }
}
