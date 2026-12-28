using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record Subscription(object Target, string? Document, Guid Iid, int Id, string Name, Delegate Sink);
    sealed record Notification(long Sequence, DateTime Utc, string? Document, string Name, object? Detail);
    readonly List<Subscription> subscriptions = [];
    readonly ConcurrentQueue<string> pendingDestroyedDocs = new();
    readonly Queue<Notification> eventLog = new();
    long eventSequence;
    Dictionary<string, bool?>? watchedAddIns;
    readonly List<string> eventErrors = [];

    void DrainDestroyedDocumentSubscriptions()
    {
        while (pendingDestroyedDocs.TryDequeue(out var destroyedDoc))
        {
            foreach (var s in subscriptions.Where(x => x.Document == destroyedDoc).ToArray())
            {
                try { ComEventsHelper.Remove(s.Target, s.Iid, s.Id, s.Sink); }
                catch (Exception e) when (e is COMException or InvalidComObjectException)
                {
                    if (eventErrors.Count < 16) eventErrors.Add(s.Name + " " + e.Message);
                }
                subscriptions.Remove(s);
            }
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

    int Notify(string? owner, string name, object? detail = null)
    {
        lock (eventLog)
        {
            if (eventLog.Count == 512) eventLog.Dequeue();
            eventLog.Enqueue(new(++eventSequence, DateTime.UtcNow, owner, name, detail));
        }
        return 0;
    }

    void StopEvents(string? document = null)
    {
        if (document == null)
        {
            watchedAddIns = null;
            while (pendingDestroyedDocs.TryDequeue(out _)) { }
        }
        else
        {
            DrainDestroyedDocumentSubscriptions();
        }
        foreach (var s in subscriptions.Where(x => document == null || x.Document == document).ToArray())
        {
            try { ComEventsHelper.Remove(s.Target, s.Iid, s.Id, s.Sink); }
            catch (Exception e) when (e is COMException or InvalidComObjectException)
            {
                if (eventErrors.Count < 16) eventErrors.Add(s.Name + " " + e.Message);
            }
            subscriptions.Remove(s);
        }
    }

    public object Events(string action, string? document, long after, int limit, bool trackAddIns)
    {
        Need(limit is > 0 and <= 512 && after >= 0, "limit 范围为 1..512，after 须非负。");
        Need(action is "start" or "read" or "stop", "支持 start/read/stop。");
        Need(action == "start" || document == null, "仅 start 接受 document。");
        Need(action == "start" || !trackAddIns, "仅 start 接受 trackAddIns。");
        DrainDestroyedDocumentSubscriptions();
        if (action == "stop") StopEvents();
        if (action == "start")
        {
            var doc = document == null ? null : Document(document, false);
            void Listen(object target, string? owner, Type type, string name, Delegate sink)
            {
                if (subscriptions.Any(s => s.Document == owner && s.Name == name)) return;
                var id = type.GetMethod(name)!.GetCustomAttribute<DispIdAttribute>()!.Value;
                ComEventsHelper.Combine(target, type.GUID, id, sink);
                subscriptions.Add(new(target, owner, type.GUID, id, name, sink));
            }
            // No COM calls inside event callbacks.
            void Global(string name, Delegate callback) => Listen(App, null, typeof(DSldWorksEvents), name, callback);
            Global("ActiveDocChangeNotify", (Func<int>)(() => Notify(null, "active")));
            Global("FileOpenPostNotify", (Func<string,int>)(path => Notify(null, "opened", path)));
            Global("FileNewNotify2", (Func<object,int,string,int>)((_, type, path) => Notify(null, "new", new { type, path })));
            Global("CommandCloseNotify", (Func<int,int,int>)((id, reason) => Notify(null, "commandClosed", new { id, reason })));
            if (doc != null)
            {
                var type = doc.GetType() switch { 1 => typeof(DPartDocEvents), 2 => typeof(DAssemblyDocEvents),
                    3 => typeof(DDrawingDocEvents), _ => throw new ArgumentException("不支持的文档类型。") };
                foreach (var name in new[] { "RegenPostNotify", "NewSelectionNotify", "ClearSelectionsNotify" })
                    Listen(doc, document, type, name, (Func<int>)(() => Notify(document, name)));
                Listen(doc, document, type, "FileSavePostNotify", (Func<int,string,int>)((kind, path) =>
                    Notify(document, "saved", new { kind, path })));
                Listen(doc, document, type, "DestroyNotify2", (Func<int,int>)(reason =>
                {
                    if (document != null) pendingDestroyedDocs.Enqueue(document);
                    return Notify(document, "destroyed", reason);
                }));
            }
            if (trackAddIns) watchedAddIns ??= new();
        }
        PollAddIns();
        lock (eventLog)
            return new { action, trackingAddIns = watchedAddIns != null, warnings = eventErrors.ToArray(), subscriptions = subscriptions.Select(s => new { s.Document, s.Name }).ToArray(),
                latest = eventSequence, dropped = eventLog.TryPeek(out var first) ? Math.Max(0, first.Sequence - after - 1) : 0,
                items = eventLog.Where(x => x.Sequence > after).Take(limit).ToArray() };
    }
}
