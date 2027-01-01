using System.Diagnostics;
using System.Text.Json;
using SolidworksMcp.Cli;

namespace SolidworksMcp;

// Tests the production lifecycle and ledger against real disposable OS processes.
// Only the CAD/desktop boundary and input clock are simulated. No SW references.
sealed class SessionSafetyException(string message) : InvalidOperationException(message);
public enum SessionAccessLevel { Diagnostic, ReadOnlyTarget, Interactive, ProcessRelease }

public sealed partial class SwWorker
{
    const int OwnedProcessExitTimeoutMs = 150;
    bool launchedBySession, sessionPaused, externalDocumentObserved, competingProcess, blocked, unexpected;
    int connectedProcessId;
    nint connectedFrame = 1;
    uint? input = 1;
    uint? LastInputTick() => input;
    bool OtherSwProcesses(int _) => competingProcess;
    bool IsWindowEnabled(nint _) => !blocked;
    void VerifyCurrentSession(SessionAccessLevel access = SessionAccessLevel.Interactive)
    {
        if (unexpected || (access == SessionAccessLevel.ProcessRelease && externalDocumentObserved))
        {
            externalDocumentObserved = true;
            sessionPaused = true;
            DetachLaunch("userTakeover");
            throw new SessionSafetyException("takeover");
        }
    }

    sealed class Cad
    {
        public int Count, Calls;
        public bool CommandInProgress;
        public Action? Request;
        public object? ActiveDoc => Count == 0 ? null : this;
        public int GetDocumentCount() => Count;
        public object[] GetDocuments() => new object[Count];
        public void GetRunningCommandInfo(out int id, out string title, out bool editing)
        { id = 0; title = ""; editing = false; }
        public void ExitApp() { Calls++; Request?.Invoke(); }
    }

    Cad? app = new();
    Cad App => app!;
    static object[] Items(object[] values) => values;
    static void RestoreEventSounds(Cad _) { }
    static void StopEvents() { }
    static int CaptureStartupBeforeExit(List<string> _) => 0;
    static void RestoreStartupAfterExit(int _, List<string> warnings) => warnings.Add("restored");
    static void UnloadTemporaryAddIns(List<string> _) { }
    Action? duringUnload;
    void UnloadResidentBridgeOnExit(List<string> _) => duringUnload?.Invoke();
    static void ResetSessionState() { }

    SwWorker(ProcessLedger store) => ledger = store;

    static void Check(bool passed, string label)
    {
        if (!passed) throw new Exception(label);
        Console.WriteLine($"PASS {label}");
    }

    void Reject(string label, bool automatic = true)
    {
        try { ExitOwnedInstance([], automatic, out _); }
        catch (SessionSafetyException) { Check(App.Calls == 0, label); return; }
        throw new Exception($"unsafe exit: {label}");
    }

    static async Task<int> Main(string[] args)
    {
        if (args is ["child"]) { Console.ReadLine(); return 0; }
        var root = Path.Combine(Path.GetTempPath(), "sw-ledger-" + Guid.NewGuid().ToString("N"));
        var store = new ProcessLedger(root);
        store.Prepare();
        ProcessLedger.Observation Only() => store.Inspect().Records.Single();
        async Task WaitEmpty()
        {
            for (int i = 0; i < 100 && store.Inspect().Records.Count != 0; i++) await Task.Delay(30);
            var report = store.Inspect();
            Check(report.Records.Count == 0 && report.Warnings.Count == 0, "verified exit retired record");
        }
        foreach (var scenario in new[] { "automatic", "blocked", "timeout", "startup", "takeover", "lostOwner" })
        {
            var w = new SwWorker(store);
            var start = new ProcessStartInfo(Environment.ProcessPath!, "child")
                { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true };
            var process = w.LaunchTracked(start);
            var input = process.StandardInput;
            using var observer = Process.GetProcessById(process.Id);
            var entry = w.launchRecord!;
            var cad = w.App;
            void End() { input.WriteLine(); input.Flush(); }
            try
            {
                Check(Only().Record.Phase == "starting" && Only().Status == "active", scenario + " registered");
                if (scenario == "startup")
                {
                    w.DetachLaunch("startupUnconfirmed");
                    Check(Only().Status == "unconfirmed" && !observer.HasExited, "startup timeout preserved");
                    End();
                }
                else if (scenario == "lostOwner")
                {
                    var path = Directory.GetFiles(root, "*.json").Single();
                    void Put(ProcessLedger.Entry item) => File.WriteAllText(path, JsonSerializer.Serialize(item, CliJson.Compact));
                    Put(entry with { OwnerPid = int.MaxValue });
                    Check(Only().Owner == "exited" && Only().Status == "possibleOrphan", "missing host");
                    Put(entry with { OwnerStartedUtcTicks = entry.OwnerStartedUtcTicks + 1 });
                    Check(Only().Status == "possibleOrphan", "host PID reused");
                    store.CheckOnStartup();
                    Check(!observer.HasExited && Only().Status == "possibleOrphan", "startup never reclaims by record");
                    Put(entry with { StartedUtcTicks = entry.StartedUtcTicks + 1 });
                    Check(Only().Status == "pidReused" && !observer.HasExited, "target PID reused");
                    store.CheckOnStartup();
                    Check(!observer.HasExited && !File.Exists(path), "prune stale metadata only");
                    End();
                    process.Dispose();
                }
                else
                {
                    w.connectedProcessId = process.Id;
                    w.launchedBySession = true;
                    store.Mark(entry, "connected");
                    var warnings = new List<string>();
                    if (scenario == "blocked")
                    {
                        w.launchedBySession = false; w.Reject("borrowed"); w.launchedBySession = true;
                        w.sessionPaused = true; w.Reject("paused"); w.sessionPaused = false;
                        w.externalDocumentObserved = true; w.Reject("external document observed"); w.externalDocumentObserved = false;
                        w.launchRecord = entry with { StartedUtcTicks = entry.StartedUtcTicks + 1 };
                        w.Reject("wrong birth"); w.launchRecord = entry;
                        w.input = null; w.Reject("unknown input"); w.input = 2; w.Reject("new input"); w.input = 1;
                        w.blocked = true; w.Reject("blocked frame"); w.blocked = false;
                        w.competingProcess = true; w.Reject("another instance"); w.competingProcess = false;
                        cad.CommandInProgress = true; w.Reject("command"); cad.CommandInProgress = false;
                        cad.Count = 1; w.Reject("documents"); cad.Count = 0;
                        using (AttachClient(process.Id))
                        {
                            w.Reject("other attached client at shutdown");
                            w.Reject("other attached client at explicit exit", false);
                        }
                        w.duringUnload = () => w.input = 2;
                        w.Reject("input during unload");
                        w.input = 1;
                        w.duringUnload = () => cad.Count = 1;
                        w.Reject("document arrived while unloading");
                        w.DetachLaunch("preserved");
                        Check(Only().Status == "preserved", "preservation remains visible");
                        End();
                    }
                    if (scenario == "takeover")
                    {
                        w.unexpected = true;
                        w.Reject("user takeover");
                        Check(!w.launchedBySession && Only().Record.Phase == "userTakeover", "revoked ownership");
                        End();
                    }
                    if (scenario == "timeout")
                    {
                        Check(!w.ExitOwnedInstance(warnings, false, out var message) && message != null &&
                            warnings.Count == 0 && !observer.HasExited && Only().Record.Phase == "exitPending",
                            "exit timeout cannot report success");
                        Check(cad.Calls == 1 && !w.launchedBySession, "no repeat exit request");
                        End();
                    }
                    if (scenario == "automatic")
                    {
                        cad.Request = End;
                        Check(w.ExitOwnedInstance(warnings, true, out var message) && message == null &&
                            observer.HasExited && cad.Calls == 1 && warnings.Contains("restored"), "clean shutdown");
                    }
                }
                await WaitEmpty();
            }
            finally
            {
                if (!observer.HasExited) input.Dispose();
                if (!observer.WaitForExit(5000)) throw new Exception("fixture did not exit");
            }
        }
        var bad = Path.Combine(root, "bad.json");
        File.WriteAllText(bad, "{");
        Check(store.Inspect(true).Warnings.Count == 1 && File.Exists(bad), "corrupt record retained");
        File.Delete(bad);
        Directory.Delete(root);
        return 0;
    }
}
