using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SolidworksMcp.Cli;

internal sealed record SkillHostSpec(string Key, string DisplayName, string ParentRelativePath, string SkillRelativePath);

internal sealed record SkillHostStatus(
    string Host,
    string DisplayName,
    string Path,
    string ResolvedPath,
    bool ParentExists,
    bool Exists,
    bool IsLink,
    bool HasSkillMd,
    bool InSync,
    int FileCount,
    string? Digest);

internal static class CliSkillManager
{
    public const string SkillFolderName = "solidworks";

    public static readonly SkillHostSpec[] KnownHosts =
    [
        new("antigravity", "Antigravity / Gemini CLI", Path.Combine(".gemini", "config", "skills"), Path.Combine(".gemini", "config", "skills", SkillFolderName)),
        new("claude", "Claude Code", Path.Combine(".claude", "skills"), Path.Combine(".claude", "skills", SkillFolderName)),
        new("codex", "Codex CLI", Path.Combine(".codex", "skills"), Path.Combine(".codex", "skills", SkillFolderName)),
        new("agents", "Agent Skills (通用 .agents)", Path.Combine(".agents", "skills"), Path.Combine(".agents", "skills", SkillFolderName)),
        new("cursor", "Cursor", Path.Combine(".cursor", "skills"), Path.Combine(".cursor", "skills", SkillFolderName)),
    ];

    internal sealed record SkillCommandOptions(
        string SubCommand,
        string TargetSpec,
        string? SourceOverride,
        bool Pretty,
        bool Adopt,
        bool ShowHelp);

    internal static SkillCommandOptions ParseCommandArgs(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
            return new("", "auto", null, false, false, ShowHelp: true);

        string sub = rest[0].ToLowerInvariant();
        if (sub is not ("status" or "install" or "sync" or "dedupe" or "uninstall"))
            return new(rest[0], "auto", null, false, false, ShowHelp: false);

        string targetSpec = "auto";
        string? sourceOverride = null;
        bool pretty = false, adopt = false;

        for (int i = 1; i < rest.Length; i++)
        {
            var tok = rest[i];
            if (tok is "--help" or "-h")
                return new(sub, targetSpec, sourceOverride, pretty, adopt, ShowHelp: true);
            if (tok == "--pretty") { pretty = true; continue; }

            if (sub == "dedupe")
                throw new CliArgumentException("dedupe 仅支持 --pretty。");

            if (tok == "--adopt" && sub is "install" or "sync") { adopt = true; continue; }
            if (tok == "--target")
            {
                if (i + 1 >= rest.Length) throw new CliArgumentException("--target 缺少目标值。");
                targetSpec = rest[++i];
                continue;
            }
            if (tok.StartsWith("--target=", StringComparison.Ordinal))
            {
                targetSpec = tok["--target=".Length..];
                continue;
            }
            if (tok == "--source")
            {
                if (sub == "uninstall")
                    throw new CliArgumentException("--source 不适用于 sw skill uninstall。", "用法: sw skill uninstall [--target <spec>] [--pretty]");
                if (i + 1 >= rest.Length) throw new CliArgumentException("--source 缺少源目录路径。");
                sourceOverride = rest[++i];
                continue;
            }
            if (tok.StartsWith("--source=", StringComparison.Ordinal))
            {
                if (sub == "uninstall")
                    throw new CliArgumentException("--source 不适用于 sw skill uninstall。", "用法: sw skill uninstall [--target <spec>] [--pretty]");
                sourceOverride = tok["--source=".Length..];
                continue;
            }
            throw new CliArgumentException($"未知参数 \"{tok}\"。", "运行 sw skill --help 查看用法。");
        }

        return new(sub, targetSpec, sourceOverride, pretty, adopt, ShowHelp: false);
    }

#if !OFFLINE_TESTS
    public static int HandleCommand(string[] rest)
    {
        var opts = ParseCommandArgs(rest);
        if (opts.ShowHelp)
        {
            CliHelp.PrintSkillHelp();
            return CliExitCodes.Ok;
        }

        string sub = opts.SubCommand;
        if (sub is not ("status" or "install" or "sync" or "dedupe" or "uninstall"))
        {
            CliJson.WriteErrorJson(
                $"未知 skill 子命令 \"{rest[0]}\"。",
                CliExitCodes.ArgumentError,
                "unknown_action",
                "可用子命令: status / install / sync / dedupe / uninstall");
            return CliExitCodes.ArgumentError;
        }

        string targetSpec = opts.TargetSpec;
        string? sourceOverride = opts.SourceOverride;
        bool pretty = opts.Pretty, adopt = opts.Adopt;

        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? sourceDir = ResolveBundledSkillSource(sourceOverride);

        switch (sub)
        {
            case "status":
            {
                var report = BuildStatusJson(userHome, sourceDir);
                CliJson.WriteStdout(new JsonObject { ["ok"] = true, ["data"] = report }, pretty);
                return CliExitCodes.Ok;
            }

            case "install":
            case "sync":
            {
                if (string.IsNullOrWhiteSpace(sourceDir) || !IsValidSkillDir(sourceDir))
                {
                    CliJson.WriteErrorJson(
                        "未找到内置的 solidworks Skill 源目录。",
                        CliExitCodes.ExecutionError,
                        "skill_source_missing",
                        "请通过 --source <dir> 指定包含 SKILL.md 的目录，或重新安装完整发行包。");
                    return CliExitCodes.ExecutionError;
                }

                if (adopt && targetSpec.Split(',').Any(t => t.Trim().ToLowerInvariant() is "auto" or "all" or ""))
                    throw new CliArgumentException("--adopt 需要显式指定单个或多个宿主。");
                var targets = ResolveTargetDirectories(userHome, targetSpec, forUninstall: false);
                var pluginSkills = targetSpec.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
                    ? FindAntigravityPluginSkills(userHome)
                    : [];
                if (targets.Count == 0 && pluginSkills.Count == 0)
                {
                    CliJson.WriteErrorJson(
                        $"未解析到任何可安装的 Skill 目标目录（target={targetSpec}）。",
                        CliExitCodes.ArgumentError,
                        "no_skill_target",
                        "可使用 --target antigravity|claude|codex|agents|cursor|all 或传入自定义目录路径。");
                    return CliExitCodes.ArgumentError;
                }

                var synced = new JsonArray();
                var skipped = new JsonArray();
                if (pluginSkills.Count > 0)
                {
                    foreach (var p in pluginSkills)
                    {
                        var resolved = ResolveLinkDestination(p);
                        skipped.Add(new JsonObject
                        {
                            ["host"] = "antigravity-plugin",
                            ["path"] = p,
                            ["resolvedPath"] = resolved,
                            ["deduplicated"] = false,
                            ["action"] = "plugin",
                            ["fileCount"] = EnumerateRelativeFiles(resolved).Count
                        });
                    }
                }
                var seenCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var target in targets)
                {
                    string resolved = ResolveLinkDestination(target.Path);
                    var deduplicated = seenCanonical.Contains(resolved);
                    var action = deduplicated ? "shared" : SyncDirectory(sourceDir, target.Path, adopt);
                    var item = new JsonObject
                    {
                        ["host"] = target.Host,
                        ["path"] = target.Path,
                        ["resolvedPath"] = resolved,
                        ["deduplicated"] = deduplicated,
                        ["action"] = action,
                        ["fileCount"] = action is "external" or "linked" or "overlap" ? null : EnumerateRelativeFiles(resolved).Count
                    };
                    if (action is "installed" or "updated" or "unchanged" or "adopted" or "shared")
                    {
                        seenCanonical.Add(resolved);
                        synced.Add(item);
                    }
                    else
                        skipped.Add(item);
                }

                var postStatus = BuildStatusJson(userHome, sourceDir);
                CliJson.WriteStdout(new JsonObject
                {
                    ["ok"] = true,
                    ["data"] = new JsonObject
                    {
                        ["action"] = sub,
                        ["source"] = sourceDir,
                        ["targetSpec"] = targetSpec,
                        ["synced"] = synced,
                        ["skipped"] = skipped,
                        ["status"] = postStatus
                    }
                }, pretty);
                return CliExitCodes.Ok;
            }

            case "dedupe":
            {
                var (action, codexAction, antigravityAction) = DeduplicateAll(userHome);
                CliJson.WriteStdout(new JsonObject { ["ok"] = true, ["data"] = new JsonObject
                {
                    ["action"] = action,
                    ["codexAction"] = codexAction,
                    ["antigravityAction"] = antigravityAction,
                    ["status"] = BuildStatusJson(userHome, sourceDir)
                } }, pretty);
                return CliExitCodes.Ok;
            }

            case "uninstall":
            {
                var targets = ResolveTargetDirectories(userHome, targetSpec, forUninstall: true);
                var removed = new JsonArray();
                foreach (var target in targets)
                {
                    if (!Directory.Exists(target.Path)) continue;
                    var result = RemoveManaged(target.Path);
                    removed.Add(new JsonObject
                    {
                        ["host"] = target.Host,
                        ["path"] = target.Path,
                        ["removed"] = result == "removed",
                        ["skippedReason"] = result == "removed" ? null : result
                    });
                }

                CliJson.WriteStdout(new JsonObject
                {
                    ["ok"] = true,
                    ["data"] = new JsonObject
                    {
                        ["action"] = "uninstall",
                        ["targetSpec"] = targetSpec,
                        ["removed"] = removed
                    }
                }, pretty);
                return CliExitCodes.Ok;
            }

            default:
                return CliExitCodes.ArgumentError;
        }
    }
#endif

    public static string? ResolveBundledSkillSource(string? explicitSource = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitSource))
        {
            var full = Path.GetFullPath(explicitSource);
            return IsValidSkillDir(full) ? full : null;
        }

        var candidates = new List<string>();
        var appDirEnv = Environment.GetEnvironmentVariable("SW_CLI_APP_DIR");
        if (!string.IsNullOrWhiteSpace(appDirEnv))
            candidates.Add(Path.Combine(appDirEnv, "skills", SkillFolderName));

        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        candidates.Add(Path.Combine(baseDir, "skills", SkillFolderName));

        var parent = Directory.GetParent(baseDir)?.FullName;
        if (!string.IsNullOrWhiteSpace(parent))
        {
            candidates.Add(Path.Combine(parent, "skills", SkillFolderName));
            var grandParent = Directory.GetParent(parent)?.FullName;
            if (!string.IsNullOrWhiteSpace(grandParent))
                candidates.Add(Path.Combine(grandParent, "skills", SkillFolderName));
            var greatGrand = Directory.GetParent(grandParent ?? "")?.FullName;
            if (!string.IsNullOrWhiteSpace(greatGrand))
                candidates.Add(Path.Combine(greatGrand, "skills", SkillFolderName));
        }

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome))
            candidates.Add(Path.Combine(userHome, ".local", "apps", "solidworks", "skills", SkillFolderName));

        foreach (var dir in candidates)
        {
            try
            {
                var full = Path.GetFullPath(dir);
                if (IsValidSkillDir(full)) return full;
            }
            catch { }
        }

        return null;
    }

    public static bool IsValidSkillDir(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) &&
        Directory.Exists(dir) &&
        File.Exists(Path.Combine(dir, "SKILL.md"));

    public static List<(string Host, string Path)> ResolveTargetDirectories(string userHome, string targetSpec, bool forUninstall)
    {
        var result = new List<(string Host, string Path)>();
        var tokens = targetSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) tokens = ["auto"];

        foreach (var raw in tokens)
        {
            var token = raw.Trim();
            if (token.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var host in KnownHosts)
                    result.Add((host.Key, Path.Combine(userHome, host.SkillRelativePath)));
                continue;
            }

            if (token.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                // Codex and Antigravity scan ~/.agents/skills too. Reuse legacy/plugin installs without creating duplicates.
                // When Antigravity plugin/legacy suppresses ~/.agents, still install ~/.codex if Codex host is present.
                bool hasAgents = IsValidSkillDir(Path.Combine(userHome, ".agents", "skills", SkillFolderName));
                bool codexLegacyOnly = !hasAgents && IsValidSkillDir(Path.Combine(userHome, ".codex", "skills", SkillFolderName));
                bool agyLegacyOnly = !hasAgents && IsValidSkillDir(Path.Combine(userHome, ".gemini", "config", "skills", SkillFolderName));
                bool hasAgyPlugin = FindAntigravityPluginSkills(userHome).Count > 0;
                bool hasCodexHost = Directory.Exists(Path.Combine(userHome, ".codex"));
                bool agentsSuppressedByAgy = !hasAgents && (agyLegacyOnly || hasAgyPlugin);
                foreach (var host in KnownHosts.OrderBy(h => h.Key == "agents" ? 0 : 1))
                {
                    var skillPath = Path.Combine(userHome, host.SkillRelativePath);
                    var hostRoot = Path.GetDirectoryName(Path.Combine(userHome, host.ParentRelativePath));
                    bool include = forUninstall ? Directory.Exists(skillPath) : host.Key switch
                    {
                        "agents" => hasAgents || (!codexLegacyOnly && !agyLegacyOnly && !hasAgyPlugin),
                        "codex" => codexLegacyOnly || (agentsSuppressedByAgy && hasCodexHost),
                        "antigravity" => agyLegacyOnly,
                        _ => Directory.Exists(hostRoot)
                    };
                    if (include) result.Add((host.Key, skillPath));
                }
                continue;
            }

            var known = KnownHosts.FirstOrDefault(h => h.Key.Equals(token, StringComparison.OrdinalIgnoreCase));
            if (known != null)
            {
                result.Add((known.Key, Path.Combine(userHome, known.SkillRelativePath)));
                continue;
            }

            // Custom directory path: if user passed parent skills dir without trailing "solidworks", preserve exact path if it already has SKILL.md or ends with solidworks, else append "solidworks" if it's an existing skills container.
            string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(token));
            if (!Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    .Equals(SkillFolderName, StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(full, "SKILL.md")))
            {
                // Keep exact path when user explicitly names a folder; only auto-append if folder name is "skills"
                if (Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    .Equals("skills", StringComparison.OrdinalIgnoreCase))
                {
                    full = Path.Combine(full, SkillFolderName);
                }
            }
            result.Add(("custom", full));
        }

        return result
            .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    public static string ResolveLinkDestination(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(full)) return path;

        // Walk from root down so both ancestor junctions (e.g. ~/.claude/skills -> CloudDrive/skills)
        // and leaf symlinks (e.g. ~/.codex/skills/solidworks -> CloudDrive/skills/solidworks) resolve cleanly.
        try
        {
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return full;
            var remainder = full[root.Length..];
            var parts = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            string current = root;
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                if (Directory.Exists(current))
                {
                    var info = new DirectoryInfo(current);
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null)
                        current = Path.GetFullPath(target.FullName);
                }
            }
            return Path.GetFullPath(current);
        }
        catch
        {
            return full;
        }
    }

    // A receipt travels with the managed copy. A matching payload alone never implies ownership.
    const string Receipt = ".sw-managed.sha256";

    // Only treat real symlinks/junctions/mount points as links (LinkTarget != null),
    // not OneDrive cloud placeholder files which also carry FileAttributes.ReparsePoint.
    internal static bool IsReparseLink(FileSystemInfo entry) =>
        entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget != null;

    static bool IsLink(string path)
    {
        if (Directory.Exists(path)) return IsReparseLink(new DirectoryInfo(path));
        if (File.Exists(path)) return IsReparseLink(new FileInfo(path));
        return false;
    }

    static bool HasNestedLink(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (IsReparseLink(entry)) return true;
            if (entry is DirectoryInfo child && HasNestedLink(child.FullName)) return true;
        }
        return false;
    }

    static string Ownership(string dir, string? digest)
    {
        if (IsLink(dir)) return "linked";
        if (!Directory.Exists(dir)) return File.Exists(dir) ? "occupied" : "absent";
        if (HasNestedLink(dir)) return "linked";
        var receipt = Path.Combine(dir, Receipt);
        if (!File.Exists(receipt)) return Directory.EnumerateFileSystemEntries(dir).Any() ? "external" : "empty";
        return digest != null && File.ReadAllText(receipt).Trim() == digest ? "managed" : "modified";
    }

    public static string? ReadVersion(string? dir)
    {
        if (!IsValidSkillDir(dir)) return null;
        var match = Regex.Match(File.ReadAllText(Path.Combine(dir!, "SKILL.md")),
            """(?m)^ +version: *["']?(\d+\.\d+\.\d+)["']? *\r?$""");
        return match.Success ? match.Groups[1].Value : null;
    }

    static void WriteReceipt(string receipt, string digest)
    {
        using var stream = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.ASCII.GetBytes(digest));
    }

    static void WriteReceiptAtomic(string receipt, string digest)
    {
        string dir = Path.GetDirectoryName(receipt)!;
        string staging = Path.Combine(dir, $".sw-receipt-{Path.GetRandomFileName()}");
        try
        {
            WriteReceipt(staging, digest);
            File.Move(staging, receipt, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); } catch { }
        }
    }

    static void ReplaceDirectoryAtomicallyOrInPlace(string src, string dst, string expectedDigest, bool hadExistingDir)
    {
        string? parent = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        string stagingDir = Path.Combine(parent ?? Path.GetTempPath(), $".{SkillFolderName}.staging-{Guid.NewGuid():N}");
        string backupDir = Path.Combine(parent ?? Path.GetTempPath(), $".{SkillFolderName}.backup-{Guid.NewGuid():N}");
        bool movedToBackup = false;
        try
        {
            MirrorSkillDirectory(src, stagingDir);
            if (ComputeDirectoryDigest(stagingDir) != expectedDigest)
                throw new IOException("Skill 暂存目录校验失败。");
            WriteReceipt(Path.Combine(stagingDir, Receipt), expectedDigest);

            if (!hadExistingDir)
            {
                Directory.Move(stagingDir, dst);
                return;
            }

            try
            {
                Directory.Move(dst, backupDir);
                movedToBackup = true;
                Directory.Move(stagingDir, dst);
                movedToBackup = false;
                try { Directory.Delete(backupDir, recursive: true); } catch { }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (movedToBackup && !Directory.Exists(dst) && Directory.Exists(backupDir))
                {
                    try { Directory.Move(backupDir, dst); } catch { }
                    movedToBackup = false;
                }
            }
        }
        finally
        {
            if (!movedToBackup && Directory.Exists(stagingDir))
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }

        // Fallback when dst directory handle is locked (e.g. open shell CWD inside dst):
        // update files in-place WITHOUT deleting the existing .sw-managed.sha256 beforehand,
        // then atomically replace the receipt file.
        MirrorSkillDirectory(src, dst);
        if (ComputeDirectoryDigest(dst) != expectedDigest)
            throw new IOException("Skill 写入后校验失败。");
        WriteReceiptAtomic(Path.Combine(dst, Receipt), expectedDigest);
    }

    public static string SyncDirectory(string source, string path, bool adopt = false)
    {
        string src = ResolveLinkDestination(source), dst = ResolveLinkDestination(path);
        if (!IsValidSkillDir(src) || HasNestedLink(src) || !Regex.IsMatch(File.ReadAllText(Path.Combine(src, "SKILL.md")), @"(?m)^name: solidworks\s*$")) throw new InvalidOperationException("无效的 Skill 源。");
        if (src.Equals(dst, StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith(dst + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            dst.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "overlap";
        if (IsLink(path) || !dst.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase)) return "linked";
        if (!adopt && Directory.Exists(dst) && !File.Exists(Path.Combine(dst, Receipt)) &&
            Directory.EnumerateFileSystemEntries(dst).Any()) return "external";
        var digest = ComputeDirectoryDigest(dst);
        var state = Ownership(path, digest);
        var expected = ComputeDirectoryDigest(src)!;
        var receipt = Path.Combine(dst, Receipt);
        if (adopt && (state != "external" || digest != expected)) return "adopt_mismatch";
        if (adopt)
        {
            WriteReceiptAtomic(receipt, expected);
            return "adopted";
        }
        if (state is not ("absent" or "empty" or "managed")) return state;
        if (state == "managed" && digest == expected) return "unchanged";
        if (Version.TryParse(ReadVersion(dst), out var current) &&
            (!Version.TryParse(ReadVersion(src), out var next) || next < current)) return "newer";

        ReplaceDirectoryAtomicallyOrInPlace(src, dst, expected, hadExistingDir: Directory.Exists(dst));
        return state == "managed" ? "updated" : "installed";
    }

    // Explicit cleanup only. Neither path may be a link or contain local changes.
    public static string DeduplicateCodex(string userHome)
    {
        var hosts = InspectHosts(userHome, null);
        var primary = hosts.Single(h => h.Host == "agents");
        var legacy = hosts.Single(h => h.Host == "codex");
        if (!primary.HasSkillMd || !legacy.HasSkillMd) return "no_duplicate";
        if (hosts.Any(h => h.Host != "codex" && h.ResolvedPath.Equals(legacy.ResolvedPath, StringComparison.OrdinalIgnoreCase)))
            return "shared";
        if (primary.IsLink || legacy.IsLink || Ownership(primary.Path, primary.Digest) != "managed" ||
            Ownership(legacy.Path, legacy.Digest) != "managed") return "protected";
        if (primary.Digest != legacy.Digest) return "different";
        return RemoveManaged(legacy.Path);
    }

    // Safely cleans a redundant managed loose ~/.gemini/config/skills/solidworks copy when an
    // identical Antigravity plugin copy (or managed ~/.agents copy) already provides the skill.
    // Never modifies or removes plugin copies, links, external installs, or locally modified copies.
    public static string DeduplicateAntigravity(string userHome)
    {
        var hosts = InspectHosts(userHome, null);
        var loose = hosts.Single(h => h.Host == "antigravity");
        var plugins = hosts.Where(h => h.Host == "antigravity-plugin" && h.HasSkillMd).ToArray();
        var agents = hosts.Single(h => h.Host == "agents");

        if (!loose.HasSkillMd || (plugins.Length == 0 && !agents.HasSkillMd))
            return "no_duplicate";

        if (hosts.Any(h => h.Host != "antigravity" && h.ResolvedPath.Equals(loose.ResolvedPath, StringComparison.OrdinalIgnoreCase)))
            return "shared";

        if (loose.IsLink || Ownership(loose.Path, loose.Digest) != "managed")
            return "protected";

        if (plugins.Length > 0)
        {
            if (plugins.Any(p => !p.IsLink && p.Digest != null && string.Equals(p.Digest, loose.Digest, StringComparison.OrdinalIgnoreCase)))
                return RemoveManaged(loose.Path);

            if (agents.HasSkillMd && !agents.IsLink && Ownership(agents.Path, agents.Digest) == "managed"
                && string.Equals(agents.Digest, loose.Digest, StringComparison.OrdinalIgnoreCase))
                return RemoveManaged(loose.Path);

            return "different";
        }

        if (agents.IsLink || Ownership(agents.Path, agents.Digest) != "managed")
            return "protected";
        if (!string.Equals(agents.Digest, loose.Digest, StringComparison.OrdinalIgnoreCase))
            return "different";
        return RemoveManaged(loose.Path);
    }

    public static (string Action, string CodexAction, string AntigravityAction) DeduplicateAll(string userHome)
    {
        string codex = DeduplicateCodex(userHome);
        string antigravity = DeduplicateAntigravity(userHome);
        string combined = CombineDedupeActions(codex, antigravity);
        return (combined, codex, antigravity);
    }

    static string CombineDedupeActions(string first, string second)
    {
        static int Priority(string action) => action switch
        {
            "removed" => 4,
            "protected" => 3,
            "different" => 2,
            "shared" => 1,
            _ => 0
        };
        return Priority(first) >= Priority(second) ? first : second;
    }

    public static string RemoveManaged(string path)
    {
        if (IsLink(path) || !ResolveLinkDestination(path).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                StringComparison.OrdinalIgnoreCase)) return "linked";
        if (!File.Exists(Path.Combine(path, Receipt))) return "external";
        var state = Ownership(path, ComputeDirectoryDigest(path));
        if (state != "managed" || !IsValidSkillDir(path)) return state;
        Directory.Delete(path, recursive: true);
        return "removed";
    }

    public static int MirrorSkillDirectory(string sourceDir, string destinationDir)
    {
        if (!IsValidSkillDir(sourceDir))
            throw new InvalidOperationException($"源目录不是有效的 Skill 目录（缺少 SKILL.md）：{sourceDir}");

        string fullSrc = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullDst = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
            return EnumerateRelativeFiles(fullSrc).Count;

        Directory.CreateDirectory(fullDst);
        var srcFiles = EnumerateRelativeFiles(fullSrc);
        var srcSet = new HashSet<string>(srcFiles, StringComparer.OrdinalIgnoreCase);

        foreach (var rel in srcFiles)
        {
            var srcFile = Path.Combine(fullSrc, rel);
            var dstFile = Path.Combine(fullDst, rel);
            var parent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            // Replace the directory entry, never write through a hard link.
            var staging = Path.Combine(parent!, Path.GetRandomFileName());
            try
            {
                File.Copy(srcFile, staging);
                File.Move(staging, dstFile, overwrite: true);
            }
            finally { File.Delete(staging); }
        }

        // Remove stale files not in source
        foreach (var existingRel in EnumerateRelativeFiles(fullDst))
        {
            if (!srcSet.Contains(existingRel))
            {
                File.Delete(Path.Combine(fullDst, existingRel));
            }
        }

        // Remove empty subdirectories left behind
        foreach (var subDir in Directory.GetDirectories(fullDst, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                Directory.Delete(subDir, recursive: false);
        }

        return srcFiles.Count;
    }

    public static string? ComputeDirectoryDigest(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        if (HasNestedLink(dir)) return null;
        var files = EnumerateRelativeFiles(dir);
        if (files.Count == 0) return null;

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var rel in files)
        {
            var normalized = rel.Replace('\\', '/');
            var nameBytes = System.Text.Encoding.UTF8.GetBytes(normalized + "\n");
            sha.AppendData(nameBytes);
            var fileBytes = File.ReadAllBytes(Path.Combine(dir, rel));
            sha.AppendData(fileBytes);
            sha.AppendData("\n"u8);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static List<string> FindAntigravityPluginSkills(string userHome)
    {
        var list = new List<string>();
        var pluginsRoot = Path.Combine(userHome, ".gemini", "config", "plugins");
        if (!Directory.Exists(pluginsRoot)) return list;
        try
        {
            foreach (var pluginDir in Directory.GetDirectories(pluginsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var skillDir = Path.Combine(pluginDir, "skills", SkillFolderName);
                if (IsValidSkillDir(skillDir)) list.Add(skillDir);
            }
        }
        catch { }
        return list;
    }

    public static List<SkillHostStatus> InspectHosts(string userHome, string? bundledDigest)
    {
        var list = new List<SkillHostStatus>();
        foreach (var host in KnownHosts)
        {
            string skillPath = Path.Combine(userHome, host.SkillRelativePath);
            string parentPath = Path.Combine(userHome, host.ParentRelativePath);
            bool exists = Directory.Exists(skillPath);
            string resolved = exists ? ResolveLinkDestination(skillPath) : skillPath;
            bool isLink = IsLink(skillPath) || !resolved.Equals(skillPath, StringComparison.OrdinalIgnoreCase);
            bool hasSkillMd = exists && File.Exists(Path.Combine(resolved, "SKILL.md"));
            int fileCount = exists ? EnumerateRelativeFiles(resolved).Count : 0;
            string? digest = hasSkillMd ? ComputeDirectoryDigest(resolved) : null;
            bool inSync = hasSkillMd && bundledDigest != null && string.Equals(digest, bundledDigest, StringComparison.OrdinalIgnoreCase);

            list.Add(new SkillHostStatus(
                host.Key,
                host.DisplayName,
                skillPath,
                resolved,
                Directory.Exists(parentPath),
                exists,
                isLink,
                hasSkillMd,
                inSync,
                fileCount,
                digest));
        }

        foreach (var pluginSkill in FindAntigravityPluginSkills(userHome))
        {
            string resolved = ResolveLinkDestination(pluginSkill);
            bool isLink = IsLink(pluginSkill) || !resolved.Equals(pluginSkill, StringComparison.OrdinalIgnoreCase);
            int fileCount = EnumerateRelativeFiles(resolved).Count;
            string? digest = ComputeDirectoryDigest(resolved);
            bool inSync = bundledDigest != null && string.Equals(digest, bundledDigest, StringComparison.OrdinalIgnoreCase);
            list.Add(new SkillHostStatus(
                "antigravity-plugin",
                "Antigravity Plugin",
                pluginSkill,
                resolved,
                true,
                true,
                isLink,
                true,
                inSync,
                fileCount,
                digest));
        }
        return list;
    }

    public static JsonObject BuildStatusJson(string userHome, string? sourceDir)
    {
        string? bundledDigest = ComputeDirectoryDigest(sourceDir);
        int bundledFiles = sourceDir != null ? EnumerateRelativeFiles(sourceDir).Count : 0;
        var hosts = InspectHosts(userHome, bundledDigest);

        var hostsJson = new JsonArray();
        foreach (var h in hosts)
        {
            hostsJson.Add(new JsonObject
            {
                ["host"] = h.Host,
                ["displayName"] = h.DisplayName,
                ["path"] = h.Path,
                ["resolvedPath"] = h.ResolvedPath,
                ["parentExists"] = h.ParentExists,
                ["installed"] = h.Exists && h.HasSkillMd,
                ["isLink"] = h.IsLink,
                ["inSync"] = h.InSync,
                ["ownership"] = h.Host == "antigravity-plugin" ? "plugin" : (h.IsLink ? "linked" : Ownership(h.Path, h.Digest)),
                ["version"] = ReadVersion(h.ResolvedPath),
                ["fileCount"] = h.FileCount,
                ["digest"] = h.Digest
            });
        }

        int installedCount = hosts.Count(h => h.Exists && h.HasSkillMd);
        int outOfSyncCount = hosts.Count(h => h.Exists && h.HasSkillMd && !h.InSync);
        bool codexDuplicate = hosts
            .Where(h => h.Host is "codex" or "agents" && h.HasSkillMd)
            .Select(h => h.ResolvedPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() >= 2;
        bool antigravityDuplicate = hosts
            .Where(h => h.Host is "antigravity" or "agents" or "antigravity-plugin" && h.HasSkillMd)
            .Select(h => h.ResolvedPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() >= 2;

        return new JsonObject
        {
            ["bundledSource"] = sourceDir,
            ["bundledVersion"] = ReadVersion(sourceDir),
            ["codexDuplicate"] = codexDuplicate,
            ["antigravityDuplicate"] = antigravityDuplicate,
            ["bundledAvailable"] = sourceDir != null,
            ["bundledFileCount"] = bundledFiles,
            ["bundledDigest"] = bundledDigest,
            ["installedHostCount"] = installedCount,
            ["outOfSyncHostCount"] = outOfSyncCount,
            ["hosts"] = hostsJson
        };
    }

    static List<string> EnumerateRelativeFiles(string root)
    {
        if (!Directory.Exists(root)) return [];
        var list = new List<string>();
        void Walk(DirectoryInfo current)
        {
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                if (IsReparseLink(entry)) continue;
                if (entry is DirectoryInfo sub)
                {
                    Walk(sub);
                }
                else if (entry is FileInfo)
                {
                    string rel = Path.GetRelativePath(root, entry.FullName);
                    if (!rel.Equals(Receipt, StringComparison.OrdinalIgnoreCase))
                        list.Add(rel);
                }
            }
        }
        Walk(new DirectoryInfo(root));
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }
}
