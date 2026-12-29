using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SolidworksMcp;

// Emit one isolated BatchSW task per case. Never use either machine-wide
// queue as a staging location. Copy only the inputs in the explicit list.
internal static class PlasticsBatchFiles
{
    private static readonly string[] Extensions =
        ["BC3", "BCM3", "CG3", "CPU", "exinfo3", "MAL", "MCH", "OP3", "PG3", "PRC", "PV3"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MiB = 1 << 20;
    private sealed record Input(string Extension, long Bytes, string Sha256);
    private sealed record Case(PlasticsStudyFiles Files, string Stages, string InputSha256, string ModelSha256,
        Input[] Inputs, object Preflight);

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static bool Match(string actual, string? expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static string Local(string path, bool jobField = false)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path.AsSpan(2).Contains(':') || path.IndexOfAny(['"', '|']) >= 0 ||
            path.Any(char.IsControl) || jobField && path.Contains('@'))
            throw new ArgumentException("需要本地绝对路径，任务路径不能含 @、引号、分隔符或控制字符。");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(full[..3]).DriveType != DriveType.Fixed ||
            full.Split('\\').Any(s => s.EndsWith(' ') || s.EndsWith('.')))
            throw new ArgumentException("仅支持本地固定磁盘上的规范路径。");
        for (var dir = Directory.GetParent(full); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("拒绝重定向的批处理路径。");
        return full;
    }

    private static Input Fingerprint(string path, string ext, long maxBytes)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length <= 0 || file.Length > maxBytes)
            throw new InvalidDataException($"{ext} 输入缺失、为空、为链接或超出大小限制。");
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new(ext, stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    private static Input[] Snapshot(PlasticsStudyFiles files)
    {
        // These companion meshes change the native flags or selected solver.
        // Omitting them while staging an ordinary solid PG3 would change the job.
        if (Path.Exists(files.BaseName + ".PG3H") || Path.Exists(files.BaseName + ".PG23"))
            throw new InvalidDataException("批处理仅支持普通 PG3 体网格，不支持带 PG3H 或 PG23 的算例。");
        return Extensions.Select(ext => Fingerprint(files.BaseName + "." + ext, ext,
            (ext is "PG3" or "PV3" or "CG3" or "BCM3" ? 128L : 16L) * MiB)).ToArray();
    }

    private static void Verify(Case item)
    {
        var files = item.Files;
        if (!files.IsBound || files.InputDigest() != item.InputSha256 ||
            Fingerprint(files.Model, "SLDPRT", 512L * MiB).Sha256 != item.ModelSha256 ||
            !Snapshot(files).SequenceEqual(item.Inputs))
            throw new InvalidDataException("批处理期间源零件或算例发生变化，已停止。");
    }

    private static Case Inspect(JsonElement job, string defaultStages, HashSet<string> seen, ref long total)
    {
        var args = NativeSettings.Fields(job);
        if (!args.ContainsKey("path") || !args.ContainsKey("configuration") ||
            args.Any(x => x.Key is not ("path" or "configuration" or "stages" or "inputSha256") ||
                x.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.Value.GetString())))
            throw new ArgumentException("jobs 每项需要 path、configuration，可选 stages、inputSha256，均为非空字符串。");
        string stages = args.TryGetValue("stages", out var s) ? s.GetString()! : defaultStages;
        string expected = args.TryGetValue("inputSha256", out var hash) ? hash.GetString()! : "";
        var files = new PlasticsStudyFiles(Local(args["path"].GetString()!), args["configuration"].GetString()!);
        if (!seen.Add(files.BaseName + "|" + stages))
            throw new ArgumentException("同一算例的相同阶段不能重复提交。");
        if (!files.IsBound) throw new InvalidDataException(".sync 未绑定到指定零件。");
        var model = Fingerprint(files.Model, "SLDPRT", 512L * MiB);
        var inputs = Snapshot(files);
        total += model.Bytes + inputs.Sum(f => f.Bytes);
        if (total > 2048L * MiB) throw new InvalidDataException("批处理输入总量超过 2 GiB。");
        string digest = files.InputDigest();
        if (expected.Length > 0 && !Match(digest, expected))
            throw new InvalidDataException("工况 inputSha256 不匹配。");
        var preflight = files.Preflight(stages, digest, null, requirePack: true);
        return new(files, stages, digest, model.Sha256, inputs, preflight);
    }

    private static string[] Solvers(string stages) => stages switch
    {
        "fp" => ["Packw"],
        "fpw" => ["Packw", "Warp"],
        "cfpw" => ["Cool", "Packw", "Warp"],
        _ => throw new ArgumentException("stages=fp/fpw/cfpw。")
    };

    // Observed solid-mesh protocol. LF only, a UTF-16LE BOM, two argument
    // markers, and a literal trailing double backslash inside the quoted root.
    internal static byte[] Render(string install, string stem, string stages)
    {
        var text = new StringBuilder();
        foreach (string solver in Solvers(stages))
        {
            string exe = Path.Combine(install, "Software", "E-Style", solver + ".EXE");
            text.Append($"\"{stem}\" 1@ \"{install}\\\\\" 2@|{exe}|1");
            if (solver != "Cool") text.Append(" *");
            text.Append('\n');
        }
        text.Append("----------\n");
        var encoding = new UnicodeEncoding(false, true, true);
        return [..encoding.GetPreamble(), ..encoding.GetBytes(text.ToString())];
    }

    private static void WriteNew(string path, byte[] data)
    {
        using var stream = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        stream.Write(data);
        stream.Flush(true);
        stream.Position = 0;
        if (!SHA256.HashData(stream).SequenceEqual(SHA256.HashData(data)))
            throw new IOException("批处理文件回读失败。");
    }

    private static bool Inside(string target, string folder) =>
        Match(target, folder) || target.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Destination(string path, string install, List<Case> cases)
    {
        string output = Local(path, true);
        string shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Simpoe");
        if (output.Length > 200 || install.Length > 200 || Path.Exists(output) || Directory.GetParent(output)?.Exists != true ||
            Inside(output, shared) || Inside(output, install) ||
            cases.Any(c => Inside(output, Path.GetDirectoryName(c.Files.Folder)!)))
            throw new ArgumentException("outputDirectory 必须是已有目录下的新短路径，且位于原算例、安装目录和共享任务目录之外。");
        return output;
    }

    private static void Stage(string output, string install, List<Case> cases, byte[] manifest)
    {
        string temp = Path.Combine(Path.GetDirectoryName(output)!, ".swp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            int index = 0;
            foreach (var item in cases)
            {
                string name = (++index).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
                string folder = Directory.CreateDirectory(Path.Combine(temp, name)).FullName;
                foreach (var input in item.Inputs)
                {
                    string file = Path.Combine(folder, "case." + input.Extension);
                    using (var src = File.Open(item.Files.BaseName + "." + input.Extension, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var dest = File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        if (src.Length != input.Bytes) throw new InvalidDataException($"工况 {name} 的 {input.Extension} 长度已变化。");
                        src.CopyTo(dest);
                    }
                    if (Fingerprint(file, input.Extension, input.Bytes) != input)
                        throw new InvalidDataException($"工况 {name} 的 {input.Extension} 回读失败。");
                }
                WriteNew(Path.Combine(folder, "SimpoeBatchSW.Job"),
                    Render(install, Path.Combine(output, name, "case"), item.Stages));
            }
            WriteNew(Path.Combine(temp, "batch.json"), manifest);
            foreach (var item in cases) Verify(item);
            Directory.Move(temp, output);
        }
        catch
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            throw;
        }
    }

    internal static object Prepare(JsonElement? jobs, string stages, string? inputSha256, string? outputDirectory,
        bool confirm, string install)
    {
        if (jobs is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() is < 1 or > 32)
            throw new ArgumentException("batch 需要 1 到 32 个 jobs。");
        if (confirm != (outputDirectory != null) || confirm && string.IsNullOrWhiteSpace(inputSha256))
            throw new ArgumentException("写入需同时提供 outputDirectory、confirm=true 和批次 inputSha256。");
        Solvers(stages);
        install = Local(install, true);
        var cases = new List<Case>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var job in array.EnumerateArray())
        {
            try { cases.Add(Inspect(job, stages, seen, ref total)); }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"jobs[{cases.Count}] {e.Message}", e);
            }
        }

        var ordered = cases.Select(c => new { path=c.Files.Model, configuration=c.Files.Config, c.Stages,
            c.InputSha256, c.ModelSha256, c.Inputs }).ToArray();
        string digest = Digest(JsonSerializer.SerializeToUtf8Bytes(new { version=1, install, jobs=ordered }, Json));
        if (inputSha256 != null && !Match(digest, inputSha256))
            throw new InvalidDataException("批次 inputSha256 不匹配，请核对顺序、阶段、文件与安装目录。");

        string? output = confirm ? Destination(outputDirectory!, install, cases) : null;
        var entries = cases.Select((item, i) =>
        {
            string name = (i+1).ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
            string? dir = output == null ? null : Path.Combine(output, name);
            return new { index=i, path=item.Files.Model, configuration=item.Files.Config, item.Stages,
                item.InputSha256, item.ModelSha256, item.Inputs, item.Preflight,
                layoutEvidence=item.Stages=="cfpw" ? "observedTemplate" : "staticMapping",
                solverExecutionVerified=false,
                jobPath=dir == null ? null : Path.Combine(dir, "SimpoeBatchSW.Job"),
                jobSha256=dir == null ? null : Digest(Render(install, Path.Combine(dir, "case"), item.Stages)) };
        }).ToArray();
        var manifest = new { action="batch", version=1, inputSha256=digest, count=cases.Count,
            staged=confirm, outputDirectory=output, install, jobs=entries,
            replay=new { action="batch", inputSha256=digest,
                jobs=ordered.Select(x => new { x.path, x.configuration, x.Stages, x.InputSha256 }).ToArray() },
            nativeSubmitted=false, verifiedThisRun=false };
        if (output != null)
        {
            foreach (string solver in cases.SelectMany(c => Solvers(c.Stages)).Distinct())
            {
                string path = Local(Path.Combine(install, "Software", "E-Style", solver + ".EXE"), true);
                if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"缺少本地 {solver} 求解器或文件为链接。");
            }
            Stage(output, install, cases, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        }
        else foreach (var item in cases) Verify(item);
        return manifest;
    }
}
