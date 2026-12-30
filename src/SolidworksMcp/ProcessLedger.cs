using System.Diagnostics;
using System.Text.Json;
using SolidworksMcp.Cli;

namespace SolidworksMcp;

// This journal is evidence only. No data read from disk ever grants ownership.
internal sealed class ProcessLedger(string root)
{
    internal static readonly ProcessLedger Local = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SolidworksMcp", "processes-v1"));

    internal sealed record Entry(Guid TaskId, int ProcessId, long StartedUtcTicks, int OwnerPid,
        long OwnerStartedUtcTicks, string Source, string Phase, DateTime UpdatedUtc);

    internal sealed record Observation(Entry Record, string Target, string Owner, string Status);
    internal sealed record Report(List<Observation> Records, List<int> UntrackedProcessIds, List<string> Warnings)
    {
        public int NeedsReview => Records.Count(r => r.Status is not ("active" or "exited" or "pidReused"));
    }

    string FileName(Guid task) => Path.Combine(root, task.ToString("N") + ".json");
    internal static long Birth(Process p) => p.StartTime.ToUniversalTime().Ticks;

    internal void Prepare()
    {
        Directory.CreateDirectory(root);
        using var probe = new FileStream(Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal Entry Register(Process child, string source)
    {
        using var host = Process.GetCurrentProcess();
        var entry = new Entry(Guid.NewGuid(), child.Id, Birth(child), host.Id, Birth(host),
            source, "starting", DateTime.UtcNow);
        Save(entry);
        return entry;
    }

    void Save(Entry entry)
    {
        string file = FileName(entry.TaskId);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entry, CliJson.Compact);
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    internal void Mark(Entry entry, string phase)
    {
        try { Save(entry with { Phase = phase, UpdatedUtc = DateTime.UtcNow }); }
        catch (Exception e) { Console.Error.WriteLine($"[sw] PID={entry.ProcessId} 无法记录 {phase}，{e.Message}"); }
    }

    internal void Forget(Entry entry)
    {
        try { File.Delete(FileName(entry.TaskId)); }
        catch (Exception e) { Console.Error.WriteLine($"[sw] 无法清除已退出进程记录，{e.Message}"); }
    }

    // Keep watching the original handle after timeouts. Never send another exit request.
    internal async Task ObserveUntilExit(Process child, Entry entry)
    {
        using (child)
        {
            try
            {
                if (child.Id != entry.ProcessId || Birth(child) != entry.StartedUtcTicks) return;
                await child.WaitForExitAsync().ConfigureAwait(false);
                Forget(entry);
            }
            catch (Exception e) { Console.Error.WriteLine($"[sw] 无法确认 PID={entry.ProcessId} 已退出，{e.Message}"); }
        }
    }

    internal static string Probe(int pid, long started)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return "exited";
            return Birth(p) == started ? "alive" : "pidReused";
        }
        catch (ArgumentException) { return "exited"; }
        catch { return "unknown"; }
    }

    internal static string Classify(string target, string owner, string phase)
    {
        if (target != "alive") return target;
        if (phase is "preserved" or "userTakeover") return "preserved";
        if (owner == "unknown") return "unknown";
        if (owner != "alive") return "possibleOrphan";
        return phase is "connected" or "starting" ? "active" : "unconfirmed";
    }

    internal Report Inspect(bool prune = false)
    {
        var report = new Report([], [], []);
        var accounted = new HashSet<int>();
        try
        {
            var files = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.json") : [];
            foreach (var file in files)
            {
                try
                {
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (input.Length > 8192) throw new InvalidDataException("记录过大");
                    var item = JsonSerializer.Deserialize<Entry>(input, CliJson.Compact);
                    if (item == null || item.TaskId == Guid.Empty || file != FileName(item.TaskId) ||
                        item.ProcessId <= 0 || item.StartedUtcTicks <= 0 || item.OwnerPid <= 0 ||
                        item.OwnerStartedUtcTicks <= 0 || string.IsNullOrWhiteSpace(item.Phase) ||
                        item.Source is not ("daemon" or "mcp")) throw new InvalidDataException("记录格式无效");
                    var target = Probe(item.ProcessId, item.StartedUtcTicks);
                    var owner = Probe(item.OwnerPid, item.OwnerStartedUtcTicks);
                    if (target == "alive") accounted.Add(item.ProcessId);
                    if (prune && target is ("exited" or "pidReused")) Forget(item);
                    report.Records.Add(new(item, target, owner, Classify(target, owner, item.Phase)));
                }
                catch (FileNotFoundException) { } // concurrent confirmed exit
                catch (Exception e) { report.Warnings.Add($"{Path.GetFileName(file)} {e.Message}"); }
            }
            foreach (var process in Process.GetProcessesByName("SLDWORKS"))
            {
                using (process)
                    if (!accounted.Contains(process.Id)) report.UntrackedProcessIds.Add(process.Id);
            }
        }
        catch (Exception e) { report.Warnings.Add(e.Message); }
        return report;
    }

    internal Report CheckOnStartup()
    {
        var result = Inspect(prune: true);
        if (result.NeedsReview != 0 || result.Warnings.Count != 0)
            Console.Error.WriteLine($"[sw] {result.NeedsReview} 项进程记录待核对，{result.Warnings.Count} 条读取警告。请运行 sw daemon orphans。");
        return result;
    }
}
