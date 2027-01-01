using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal string LaunchSource { get; init; } = "mcp";
    Process? ownedProcess;
    ProcessLedger.Entry? launchRecord;
    uint? initialInput;

    readonly ProcessLedger ledger = ProcessLedger.Local;

    // A borrowed connection holds a kernel handle until it disconnects or dies.
    // The COM operation mutex serializes acquisition with every exit check.
    internal static string ClientName(int pid, long birth) => $@"Local\SolidworksMcp.Client.{pid}.{birth}";
    static EventWaitHandle AttachClient(int pid)
    {
        using var p = Process.GetProcessById(pid);
        return new EventWaitHandle(false, EventResetMode.ManualReset, ClientName(pid, ProcessLedger.Birth(p)));
    }

    internal static bool HasOtherClient(ProcessLedger.Entry entry)
    {
        if (!EventWaitHandle.TryOpenExisting(ClientName(entry.ProcessId, entry.StartedUtcTicks), out var handle))
            return false;
        handle.Dispose();
        return true;
    }

    Process LaunchTracked(ProcessStartInfo start)
    {
        ledger.Prepare();
        initialInput = LastInputTick();
        var process = Process.Start(start) ?? throw new InvalidOperationException("SOLIDWORKS 启动失败。");
        try
        {
            launchRecord = ledger.Register(process, LaunchSource);
            ownedProcess = process;
            return process;
        }
        catch (Exception e)
        {
            var pid = process.Id;
            process.Dispose();
            throw new SessionSafetyException($"无法登记新启动的 SOLIDWORKS PID={pid}，保留进程。{e.Message}");
        }
    }

    void DetachLaunch(string phase)
    {
        launchedBySession = false;
        if (ownedProcess is not { } process || launchRecord is not { } entry) return;
        ownedProcess = null;
        launchRecord = null;
        ledger.Mark(entry, phase);
        _ = ledger.ObserveUntilExit(process, entry);
    }

    // Never infer ownership from a PID file, an empty frame, or a prior worker.
    void RequireOwnedIdle(bool automatic)
    {
        if (!launchedBySession || sessionPaused || externalDocumentObserved || launchRecord is not { } entry || ownedProcess is not { } process ||
            connectedProcessId != entry.ProcessId || process.Id != entry.ProcessId || process.HasExited ||
            ProcessLedger.Birth(process) != entry.StartedUtcTicks || HasOtherClient(entry))
            throw new SessionSafetyException("无法确认独占本会话启动的实例，保留进程。");
        VerifyCurrentSession(SessionAccessLevel.ProcessRelease);
        if (!IsWindowEnabled(connectedFrame) || App.GetDocumentCount() != 0 || App.ActiveDoc != null ||
            Items(App.GetDocuments()).Length != 0)
            throw new SessionSafetyException("实例有文档、弹窗或正在处理命令，保留进程。");
        App.GetRunningCommandInfo(out _, out var title, out var editing);
        if (editing || !string.IsNullOrEmpty(title) || App.CommandInProgress)
            throw new SessionSafetyException("实例仍有活动命令，保留进程。");
        if (automatic && (initialInput == null || initialInput != LastInputTick() || OtherSwProcesses(entry.ProcessId)))
            throw new SessionSafetyException("启动后有用户输入、其他实例或无法确认独占，取消自动退出。");
    }

    // Explicit release, switching and graceful shutdown use the same confirmation boundary.
    bool ExitOwnedInstance(List<string> warnings, bool automatic, out string? warning)
    {
        warning = null;
        RequireOwnedIdle(automatic);
        var process = ownedProcess!;
        var entry = launchRecord!;
        var sw = App;
        RestoreEventSounds(sw);
        StopEvents();
        var companions = CaptureStartupBeforeExit(warnings);
        UnloadTemporaryAddIns(warnings);
        UnloadResidentBridgeOnExit(warnings);
        // Persist before the final guard so slow disk I/O cannot widen the gap
        // between the last document check and the exit request.
        ledger.Mark(entry, "exitRequested");
        try { RequireOwnedIdle(automatic); }
        catch
        {
            if (launchRecord != null) ledger.Mark(entry, "preserved");
            throw;
        }
        // ExitApp can block or disconnect COM before returning. Never repeat it.
        try
        {
            try { sw.ExitApp(); }
            catch (Exception e) { warnings.Add($"PID={entry.ProcessId} 退出调用异常，{e.Message}"); }
            app = null;
            launchedBySession = false;
            Volatile.Write(ref connectedProcessId, 0);
            ResetSessionState();
            if (Marshal.IsComObject(sw))
                try { Marshal.FinalReleaseComObject(sw); } catch (InvalidComObjectException) { }
            if (!process.WaitForExit(OwnedProcessExitTimeoutMs))
            {
                warning = $"PID={entry.ProcessId} 退出请求后仍在运行。用 sw daemon orphans 核对，禁止强杀。";
                return false;
            }
            ownedProcess = null;
            launchRecord = null;
            process.Dispose();
            ledger.Forget(entry);
            RestoreStartupAfterExit(companions, warnings);
            return true;
        }
        finally { if (launchRecord != null) DetachLaunch("exitPending"); }
    }
}
