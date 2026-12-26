using System.Security.Cryptography;
using System.Text.Json.Nodes;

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

#if !OFFLINE_TESTS
    public static int HandleCommand(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h")
        {
            CliHelp.PrintSkillHelp();
            return CliExitCodes.Ok;
        }

        string sub = rest[0].ToLowerInvariant();
        if (sub is not ("status" or "install" or "sync" or "uninstall"))
        {
            CliJson.WriteErrorJson(
                $"未知 skill 子命令 \"{rest[0]}\"。",
                CliExitCodes.ArgumentError,
                "unknown_action",
                "可用子命令: status / install / sync / uninstall");
            return CliExitCodes.ArgumentError;
        }

        string targetSpec = "auto";
        string? sourceOverride = null;
        bool pretty = false;

        for (int i = 1; i < rest.Length; i++)
        {
            var tok = rest[i];
            if (tok is "--help" or "-h")
            {
                CliHelp.PrintSkillHelp();
                return CliExitCodes.Ok;
            }
            if (tok == "--pretty") { pretty = true; continue; }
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
                if (i + 1 >= rest.Length) throw new CliArgumentException("--source 缺少源目录路径。");
                sourceOverride = rest[++i];
                continue;
            }
            if (tok.StartsWith("--source=", StringComparison.Ordinal))
            {
                sourceOverride = tok["--source=".Length..];
                continue;
            }
            throw new CliArgumentException($"未知参数 \"{tok}\"。", "运行 sw skill --help 查看用法。");
        }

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

                var targets = ResolveTargetDirectories(userHome, targetSpec, forUninstall: false);
                if (targets.Count == 0)
                {
                    CliJson.WriteErrorJson(
                        $"未解析到任何可安装的 Skill 目标目录（target={targetSpec}）。",
                        CliExitCodes.ArgumentError,
                        "no_skill_target",
                        "可使用 --target antigravity|claude|codex|agents|cursor|all 或传入自定义目录路径。");
                    return CliExitCodes.ArgumentError;
                }

                var synced = new JsonArray();
                var seenCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var target in targets)
                {
                    string resolved = ResolveLinkDestination(target.Path);
                    bool deduplicated = !seenCanonical.Add(resolved);
                    int fileCount = 0;
                    if (!deduplicated)
                    {
                        fileCount = MirrorSkillDirectory(sourceDir, resolved);
                    }
                    else
                    {
                        fileCount = EnumerateRelativeFiles(resolved).Count;
                    }

                    synced.Add(new JsonObject
                    {
                        ["host"] = target.Host,
                        ["path"] = target.Path,
                        ["resolvedPath"] = resolved,
                        ["deduplicated"] = deduplicated,
                        ["fileCount"] = fileCount
                    });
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
                        ["status"] = postStatus
                    }
                }, pretty);
                return CliExitCodes.Ok;
            }

            case "uninstall":
            {
                var targets = ResolveTargetDirectories(userHome, targetSpec, forUninstall: true);
                var removed = new JsonArray();
                var seenCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var target in targets)
                {
                    if (!Directory.Exists(target.Path) && !File.Exists(target.Path))
                        continue;

                    var dirInfo = new DirectoryInfo(target.Path);
                    bool isLink = (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0;
                    string resolved = ResolveLinkDestination(target.Path);

                    if (!IsValidSkillDir(resolved))
                    {
                        removed.Add(new JsonObject
                        {
                            ["host"] = target.Host,
                            ["path"] = target.Path,
                            ["resolvedPath"] = resolved,
                            ["removed"] = false,
                            ["skippedReason"] = "目标目录不含 SKILL.md，出于安全拒绝删除。"
                        });
                        continue;
                    }

                    if (isLink)
                    {
                        // Only remove the link entry itself; do not wipe shared cloud-drive backing folders unless explicitly targeted.
                        Directory.Delete(target.Path, recursive: false);
                        removed.Add(new JsonObject
                        {
                            ["host"] = target.Host,
                            ["path"] = target.Path,
                            ["resolvedPath"] = resolved,
                            ["removed"] = true,
                            ["removedLinkOnly"] = true
                        });
                    }
                    else if (seenCanonical.Add(resolved))
                    {
                        Directory.Delete(resolved, recursive: true);
                        removed.Add(new JsonObject
                        {
                            ["host"] = target.Host,
                            ["path"] = target.Path,
                            ["resolvedPath"] = resolved,
                            ["removed"] = true,
                            ["removedLinkOnly"] = false
                        });
                    }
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
                var detected = new List<(string Host, string Path)>();
                foreach (var host in KnownHosts)
                {
                    var skillPath = Path.Combine(userHome, host.SkillRelativePath);
                    var parentPath = Path.Combine(userHome, host.ParentRelativePath);
                    var hostRoot = Path.GetDirectoryName(parentPath);
                    bool shouldInclude = forUninstall
                        ? Directory.Exists(skillPath)
                        : Directory.Exists(skillPath) || Directory.Exists(parentPath) || (!string.IsNullOrEmpty(hostRoot) && Directory.Exists(hostRoot));
                    if (shouldInclude)
                        detected.Add((host.Key, skillPath));
                }

                if (detected.Count == 0 && !forUninstall)
                {
                    // Default fallback when no host folders exist yet on a fresh machine
                    detected.Add(("antigravity", Path.Combine(userHome, KnownHosts[0].SkillRelativePath)));
                    detected.Add(("agents", Path.Combine(userHome, KnownHosts[3].SkillRelativePath)));
                }

                result.AddRange(detected);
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
            File.Copy(srcFile, dstFile, overwrite: true);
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

    public static List<SkillHostStatus> InspectHosts(string userHome, string? bundledDigest)
    {
        var list = new List<SkillHostStatus>();
        foreach (var host in KnownHosts)
        {
            string skillPath = Path.Combine(userHome, host.SkillRelativePath);
            string parentPath = Path.Combine(userHome, host.ParentRelativePath);
            bool exists = Directory.Exists(skillPath);
            bool isLink = exists && (new DirectoryInfo(skillPath).Attributes & FileAttributes.ReparsePoint) != 0;
            string resolved = exists ? ResolveLinkDestination(skillPath) : skillPath;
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
                ["fileCount"] = h.FileCount,
                ["digest"] = h.Digest
            });
        }

        int installedCount = hosts.Count(h => h.Exists && h.HasSkillMd);
        int outOfSyncCount = hosts.Count(h => h.Exists && h.HasSkillMd && !h.InSync);

        return new JsonObject
        {
            ["bundledSource"] = sourceDir,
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
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f))
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
