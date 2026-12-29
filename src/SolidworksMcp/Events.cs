using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
#if !OFFLINE_TESTS
using SolidWorks.Interop.sldworks;
#endif

namespace SolidworksMcp;

internal static class SwEventPolicy
{
    internal const long IdleThrottleMs = 1000;
    internal const long ViewChangeThrottleMs = 500;
    internal const int MaxLogCapacity = 512;

    // Default DSldWorksEvents subscribed on start (11 events)
    internal static readonly string[] DefaultAppEvents =
    [
        "ActiveDocChangeNotify",
        "FileOpenPostNotify",
        "FileNewNotify2",
        "CommandCloseNotify",
        "CommandOpenPreNotify",
        "ActiveModelDocChangeNotify",
        "FileCloseNotify",
        "DocumentLoadNotify2",
        "BackgroundProcessingStartNotify",
        "BackgroundProcessingEndNotify",
        "DestroyNotify"
    ];

    // Opt-in DSldWorksEvents (only subscribed when trackIdle=true)
    internal static readonly string[] OptInAppEvents =
    [
        "OnIdleNotify"
    ];

    // Common document events across DPartDocEvents, DAssemblyDocEvents and DDrawingDocEvents (14 events)
    internal static readonly string[] CommonDocumentEvents =
    [
        "RegenPostNotify",
        "NewSelectionNotify",
        "ClearSelectionsNotify",
        "FileSavePostNotify",
        "DestroyNotify2",
        "ActiveConfigChangePostNotify",
        "AddItemNotify",
        "DeleteItemNotify",
        "RenameItemNotify",
        "UndoPostNotify",
        "RedoPostNotify",
        "AddCustomPropertyNotify",
        "ChangeCustomPropertyNotify",
        "DeleteCustomPropertyNotify"
    ];

    // Assembly-specific DAssemblyDocEvents (4 events)
    internal static readonly string[] AssemblyOnlyEvents =
    [
        "AddMatePostNotify",
        "ComponentConfigurationChangeNotify",
        "BeginInContextEditNotify",
        "EndInContextEditNotify"
    ];

    // Drawing-specific DDrawingDocEvents (3 events)
    internal static readonly string[] DrawingOnlyEvents =
    [
        "ActivateSheetPostNotify",
        "ViewNewNotify",
        "ViewPositionChangeNotify"
    ];

    // Opt-in DModelViewEvents (only subscribed when trackView=true)
    internal static readonly string[] OptInModelViewEvents =
    [
        "DisplayModeChangePostNotify",
        "UserClearSelectionsNotify",
        "DestroyNotify2",
        "ViewChangeNotify"
    ];

    // Per-frame rendering events that must NEVER be subscribed.
    internal static readonly string[] ForbiddenModelViewEvents =
    [
        "RepaintNotify",
        "RepaintPostNotify",
        "BufferSwapNotify",
        "RenderLayer0Notify",
        "GraphicsRenderPostNotify"
    ];

    internal sealed class EventThrottle
    {
        readonly long minIntervalMs;
        long lastAcceptedTick = long.MinValue;

        public EventThrottle(long minIntervalMs)
        {
            if (minIntervalMs <= 0)
                throw new ArgumentOutOfRangeException(nameof(minIntervalMs), "节流间隔必须大于 0 ms。");
            this.minIntervalMs = minIntervalMs;
        }

        public long MinIntervalMs => minIntervalMs;

        public bool TryAcquire(long nowTickMs)
        {
            while (true)
            {
                long previous = Volatile.Read(ref lastAcceptedTick);
                if (previous != long.MinValue && nowTickMs - previous < minIntervalMs)
                    return false;
                if (Interlocked.CompareExchange(ref lastAcceptedTick, nowTickMs, previous) == previous)
                    return true;
            }
        }

        public void Reset() => Volatile.Write(ref lastAcceptedTick, long.MinValue);
    }

    /// <summary>
    /// Executes a throttled event sink and ALWAYS returns 0 so SOLIDWORKS never cancels a user action.
    /// </summary>
    internal static int EmitThrottledZero(EventThrottle throttle, long nowTickMs, Action emit)
    {
        if (throttle.TryAcquire(nowTickMs))
            emit();
        return 0;
    }
}

#if !OFFLINE_TESTS
public sealed partial class SwWorker
{
    sealed record Subscription(object Target, string? Document, string Source, Guid Iid, int Id, string Name, Delegate Sink);
    sealed record Notification(long Sequence, DateTime Utc, string? Document, string Name, object? Detail);

    readonly List<Subscription> subscriptions = [];
    readonly ConcurrentQueue<string> pendingDestroyedDocs = new();
    readonly ConcurrentQueue<string> pendingDestroyedViews = new();
    readonly Queue<Notification> eventLog = new();
    readonly SwEventPolicy.EventThrottle idleThrottle = new(SwEventPolicy.IdleThrottleMs);
    readonly ConcurrentDictionary<string, SwEventPolicy.EventThrottle> viewThrottles = new(StringComparer.Ordinal);
    long eventSequence;
    long eventSessionStart;
    Dictionary<string, bool?>? watchedAddIns;
    readonly List<string> eventErrors = [];

    void RemoveSubscription(Subscription s)
    {
        try { ComEventsHelper.Remove(s.Target, s.Iid, s.Id, s.Sink); }
        catch (Exception e) when (e is COMException or InvalidComObjectException)
        {
            if (eventErrors.Count < 16) eventErrors.Add(s.Name + " " + e.Message);
        }
        subscriptions.Remove(s);
    }

    void DrainDestroyedDocumentSubscriptions()
    {
        while (pendingDestroyedDocs.TryDequeue(out var destroyedDoc))
        {
            viewThrottles.TryRemove(destroyedDoc, out _);
            foreach (var s in subscriptions.Where(x => x.Document == destroyedDoc).ToArray())
                RemoveSubscription(s);
            ForgetDocumentHandles(destroyedDoc);
        }
        while (pendingDestroyedViews.TryDequeue(out var destroyedViewDoc))
        {
            viewThrottles.TryRemove(destroyedViewDoc, out _);
            foreach (var s in subscriptions.Where(x => x.Document == destroyedViewDoc && x.Source == "view").ToArray())
                RemoveSubscription(s);
        }
    }

    void PollAddIns()
    {
        DrainDestroyedDocumentSubscriptions();
        if (watchedAddIns == null) return;
        foreach (var entry in RegisteredAddIns())
        {
            bool? current;
            try
            {
                current = (App.GetAddInObject(entry.Clsid.ToUpperInvariant()) ??
                    (entry.ProgId == null ? null : App.GetAddInObject(entry.ProgId))) != null;
            }
            catch (COMException) { current = null; }
            if (watchedAddIns.TryGetValue(entry.Clsid, out var previous) && current != previous)
                Notify(null, "addInCallbackChanged", new { source = "poll", entry.Clsid, entry.Title, previous, current });
            watchedAddIns[entry.Clsid] = current;
        }
    }

    // Event callback invariant: zero COM calls, zero retained COM objects, always returns 0.
    int Notify(string? owner, string name, object? detail = null)
    {
        lock (eventLog)
        {
            if (eventLog.Count == SwEventPolicy.MaxLogCapacity) eventLog.Dequeue();
            eventLog.Enqueue(new(++eventSequence, DateTime.UtcNow, owner, name, detail));
        }
        return 0;
    }

    void StopEvents(string? document = null)
    {
        if (document == null)
        {
            watchedAddIns = null;
            idleThrottle.Reset();
            viewThrottles.Clear();
            while (pendingDestroyedDocs.TryDequeue(out _)) { }
            while (pendingDestroyedViews.TryDequeue(out _)) { }
        }
        else
        {
            DrainDestroyedDocumentSubscriptions();
            viewThrottles.TryRemove(document, out _);
        }
        foreach (var s in subscriptions.Where(x => document == null || x.Document == document).ToArray())
            RemoveSubscription(s);
    }

    public object Events(string action, string? document, long after, int limit, bool trackAddIns,
        bool trackIdle = false, bool trackView = false)
    {
        Need(limit is > 0 and <= SwEventPolicy.MaxLogCapacity && after >= 0, "limit 范围为 1..512，after 须非负。");
        Need(action is "start" or "read" or "stop", "支持 start/read/stop。");
        Need(action == "start" || document == null, "仅 start 接受 document。");
        Need(action == "start" || !trackAddIns, "仅 start 接受 trackAddIns。");
        Need(action == "start" || !trackIdle, "仅 start 接受 trackIdle。");
        Need(action == "start" || !trackView, "仅 start 接受 trackView。");
        Need(!trackView || document != null, "trackView=true 必须同时指定 document。");
        DrainDestroyedDocumentSubscriptions();
        if (action == "stop") StopEvents();
        if (action == "start")
        {
            var doc = document == null ? null : Document(document, false);
            void Listen(object target, string? owner, string source, Type type, string name, Delegate sink)
            {
                if (subscriptions.Any(s => s.Document == owner && s.Source == source && s.Name == name)) return;
                var id = type.GetMethod(name)!.GetCustomAttribute<DispIdAttribute>()!.Value;
                ComEventsHelper.Combine(target, type.GUID, id, sink);
                subscriptions.Add(new(target, owner, source, type.GUID, id, name, sink));
            }

            // No COM calls inside event callbacks; drop COM object arguments; always return 0.
            void Global(string name, Delegate callback) => Listen(App, null, "app", typeof(DSldWorksEvents), name, callback);
            Global("ActiveDocChangeNotify", (Func<int>)(() => Notify(null, "active")));
            Global("FileOpenPostNotify", (Func<string, int>)(path => Notify(null, "opened", path)));
            Global("FileNewNotify2", (Func<object, int, string, int>)((_, type, path) => Notify(null, "new", new { type, path })));
            Global("CommandCloseNotify", (Func<int, int, int>)((id, reason) => Notify(null, "commandClosed", new { id, reason })));
            Global("CommandOpenPreNotify", (Func<int, int, int>)((id, userCommand) => Notify(null, "commandOpening", new { id, userCommand })));
            Global("ActiveModelDocChangeNotify", (Func<int>)(() => Notify(null, "activeModelDocChanged")));
            Global("FileCloseNotify", (Func<string, int, int>)((fileName, reason) => Notify(null, "fileClosing", new { fileName, reason })));
            Global("DocumentLoadNotify2", (Func<string, string, int>)((title, path) => Notify(null, "documentLoaded", new { title, path })));
            Global("BackgroundProcessingStartNotify", (Func<string, int>)(fileName => Notify(null, "backgroundProcessingStart", fileName)));
            Global("BackgroundProcessingEndNotify", (Func<string, int>)(fileName => Notify(null, "backgroundProcessingEnd", fileName)));
            Global("DestroyNotify", (Func<int>)(() => Notify(null, "appDestroy")));

            if (trackIdle)
            {
                Global("OnIdleNotify", (Func<int>)(() =>
                    SwEventPolicy.EmitThrottledZero(idleThrottle, System.Environment.TickCount64, () => Notify(null, "idle"))));
            }

            if (doc != null)
            {
                int docType = doc.GetType();
                var type = docType switch
                {
                    1 => typeof(DPartDocEvents),
                    2 => typeof(DAssemblyDocEvents),
                    3 => typeof(DDrawingDocEvents),
                    _ => throw new ArgumentException("不支持的文档类型。")
                };
                void DocListen(string name, Delegate callback) => Listen(doc, document, "doc", type, name, callback);

                foreach (var name in new[]
                {
                    "RegenPostNotify", "NewSelectionNotify", "ClearSelectionsNotify",
                    "ActiveConfigChangePostNotify", "UndoPostNotify", "RedoPostNotify"
                })
                    DocListen(name, (Func<int>)(() => Notify(document, name)));

                DocListen("FileSavePostNotify", (Func<int, string, int>)((kind, path) =>
                    Notify(document, "saved", new { kind, path })));
                DocListen("DestroyNotify2", (Func<int, int>)(reason =>
                {
                    if (document != null) pendingDestroyedDocs.Enqueue(document);
                    return Notify(document, "destroyed", reason);
                }));
                DocListen("AddItemNotify", (Func<int, string, int>)((entityType, itemName) =>
                    Notify(document, "itemAdded", new { entityType, itemName })));
                DocListen("DeleteItemNotify", (Func<int, string, int>)((entityType, itemName) =>
                    Notify(document, "itemDeleted", new { entityType, itemName })));
                DocListen("RenameItemNotify", (Func<int, string, string, int>)((entityType, oldName, newName) =>
                    Notify(document, "itemRenamed", new { entityType, oldName, newName })));
                DocListen("AddCustomPropertyNotify", (Func<string, string, string, int, int>)((propName, configuration, value, valueType) =>
                    Notify(document, "customPropertyAdded", new { propName, configuration, value, valueType })));
                DocListen("ChangeCustomPropertyNotify", (Func<string, string, string, string, int, int>)((propName, configuration, oldValue, newValue, valueType) =>
                    Notify(document, "customPropertyChanged", new { propName, configuration, oldValue, newValue, valueType })));
                DocListen("DeleteCustomPropertyNotify", (Func<string, string, string, int, int>)((propName, configuration, value, valueType) =>
                    Notify(document, "customPropertyDeleted", new { propName, configuration, value, valueType })));

                if (docType == 2)
                {
                    DocListen("AddMatePostNotify", (Func<int>)(() => Notify(document, "mateAdded")));
                    DocListen("ComponentConfigurationChangeNotify", (Func<string, string, string, int>)((componentName, oldConfiguration, newConfiguration) =>
                        Notify(document, "componentConfigChanged", new { componentName, oldConfiguration, newConfiguration })));
                    DocListen("BeginInContextEditNotify", (Func<object, int, int>)((_, editedDocType) =>
                        Notify(document, "inContextEditBegin", new { docType = editedDocType })));
                    DocListen("EndInContextEditNotify", (Func<object, int, int>)((_, editedDocType) =>
                        Notify(document, "inContextEditEnd", new { docType = editedDocType })));
                }
                else if (docType == 3)
                {
                    DocListen("ActivateSheetPostNotify", (Func<string, int>)(sheetName =>
                        Notify(document, "sheetActivated", sheetName)));
                    DocListen("ViewNewNotify", (Func<int>)(() => Notify(document, "viewAdded")));
                    DocListen("ViewPositionChangeNotify", (Func<string, int>)(viewName =>
                        Notify(document, "viewPositionChanged", viewName)));
                }

                if (trackView)
                {
                    var activeView = doc.ActiveView;
                    Need(activeView != null, "目标文档当前没有活动模型视图（ActiveView 为空），无法订阅 DModelViewEvents。");
                    var throttle = viewThrottles.GetOrAdd(document!, static _ => new SwEventPolicy.EventThrottle(SwEventPolicy.ViewChangeThrottleMs));
                    void ViewListen(string name, Delegate callback) => Listen(activeView!, document, "view", typeof(DModelViewEvents), name, callback);

                    ViewListen("DisplayModeChangePostNotify", (Func<int>)(() => Notify(document, "viewDisplayModeChanged")));
                    ViewListen("UserClearSelectionsNotify", (Func<int>)(() => Notify(document, "viewSelectionsCleared")));
                    ViewListen("DestroyNotify2", (Func<int, int>)(reason =>
                    {
                        if (document != null) pendingDestroyedViews.Enqueue(document);
                        return Notify(document, "viewDestroyed", reason);
                    }));
                    ViewListen("ViewChangeNotify", (Func<object, int>)(_ =>
                        SwEventPolicy.EmitThrottledZero(throttle, System.Environment.TickCount64, () => Notify(document, "viewChanged"))));
                }
            }
            if (trackAddIns) watchedAddIns ??= new();
        }
        PollAddIns();
        bool trackingIdleNow = subscriptions.Any(s => s.Source == "app" && s.Name == "OnIdleNotify");
        bool trackingViewNow = subscriptions.Any(s => s.Source == "view");
        lock (eventLog)
            return new
            {
                action,
                trackingAddIns = watchedAddIns != null,
                trackingIdle = trackingIdleNow,
                trackingView = trackingViewNow,
                warnings = eventErrors.ToArray(),
                subscriptions = subscriptions.Select(s => new { s.Document, s.Source, s.Name }).ToArray(),
                latest = eventSequence,
                dropped = eventLog.TryPeek(out var first) ? Math.Max(0, first.Sequence - Math.Max(after, eventSessionStart) - 1) : 0,
                items = eventLog.Where(x => x.Sequence > after).Take(limit).ToArray()
            };
    }
}
#endif
