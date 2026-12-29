namespace SolidworksMcp.Cli;

internal sealed partial class SwDaemonServer
{
    internal static string ResolveCapturePngPath(string? requestedOut, string? cwd, int view)
    {
        string autoName = $"capture-{DateTime.Now:yyyyMMdd-HHmmss-fff}-v{view}-{Guid.NewGuid().ToString("N")[..6]}.png";

        if (string.IsNullOrWhiteSpace(requestedOut))
        {
            string dir = ResolveDefaultCaptureDir();
            return Path.Combine(dir, autoName);
        }

        string trimmed = requestedOut.Trim();
        bool hadTrailingSeparator = trimmed.EndsWith('\\') || trimmed.EndsWith('/');
        string candidate = trimmed;
        if (!Path.IsPathFullyQualified(candidate))
        {
            string baseDir = !string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd)
                ? cwd
                : Environment.CurrentDirectory;
            candidate = Path.Combine(baseDir, candidate);
        }
        candidate = Path.GetFullPath(candidate);

        bool looksLikeDir = hadTrailingSeparator
            || Directory.Exists(candidate)
            || string.IsNullOrEmpty(Path.GetFileName(candidate));
        if (looksLikeDir)
        {
            Directory.CreateDirectory(candidate);
            return Path.Combine(candidate, autoName);
        }

        string ext = Path.GetExtension(candidate);
        if (string.IsNullOrEmpty(ext) || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            candidate = Path.ChangeExtension(candidate, ".png");

        if (!Path.GetExtension(candidate).Equals(".png", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(candidate).Contains(':'))
            throw new CliArgumentException("截图仅可输出到 PNG 文件或目录。");
        if (File.Exists(candidate))
            throw new CliArgumentException("截图目标已存在，拒绝覆盖。请指定新的 PNG 文件或目录。");
        return candidate;
    }

    internal static string ResolveCaptureTempDirPath(
        string? tempDirEnv = null,
        string? systemTempPath = null)
    {
        string? explicitTemp = tempDirEnv ?? Environment.GetEnvironmentVariable("SW_TEMP_DIR");
        if (!string.IsNullOrWhiteSpace(explicitTemp))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitTemp.Trim()));

        return string.IsNullOrWhiteSpace(systemTempPath) ? Path.GetTempPath() : systemTempPath;
    }

    internal static string CreateCaptureTempBmpPath(
        string? tempDirEnv = null,
        string? systemTempPath = null)
    {
        string dir = ResolveCaptureTempDirPath(tempDirEnv, systemTempPath);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"sw-cap-{Guid.NewGuid():N}.bmp");
    }

    internal static string ResolveDefaultCaptureDirPath(
        string? captureDirEnv = null,
        string? tempDirEnv = null,
        string? systemTempPath = null)
    {
        string? explicitCapture = captureDirEnv ?? Environment.GetEnvironmentVariable("SW_CAPTURE_DIR");
        if (!string.IsNullOrWhiteSpace(explicitCapture))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitCapture.Trim()));

        string? explicitTemp = tempDirEnv ?? Environment.GetEnvironmentVariable("SW_TEMP_DIR");
        if (!string.IsNullOrWhiteSpace(explicitTemp))
            return Path.Combine(Path.GetFullPath(Environment.ExpandEnvironmentVariables(explicitTemp.Trim())), "sw-captures");

        string baseTemp = string.IsNullOrWhiteSpace(systemTempPath) ? Path.GetTempPath() : systemTempPath;
        return Path.Combine(baseTemp, "sw-captures");
    }

    static string ResolveDefaultCaptureDir()
    {
        string dir = ResolveDefaultCaptureDirPath();
        Directory.CreateDirectory(dir);
        return dir;
    }
}
