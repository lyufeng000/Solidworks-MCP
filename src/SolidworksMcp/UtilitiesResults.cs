namespace SolidworksMcp;

internal sealed class UtilitiesException(string message, object report) : InvalidOperationException(message)
{
    public object Report { get; } = report;
}

internal static class UtilitiesFiles
{
    // Utilities can produce either a file or a directory named *.htm.
    public static string? Entry(string path)
    {
        string entry = Directory.Exists(path) ? Path.Combine(path, "gtReportIndex.htm") : path;
        return File.Exists(entry) && new FileInfo(entry).Length > 0 ? entry : null;
    }

    public static string Fresh(string requested)
    {
        string path = Path.TrimEndingDirectorySeparator(requested);
        if (string.IsNullOrEmpty(Path.GetFileName(path)))
            throw new ArgumentException("报告路径不能是卷根目录。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A pre-existing index cannot prove that this run wrote a report.
        if (!Path.Exists(path)) return path;
        return Path.Combine(Path.GetDirectoryName(path)!,
            $"{Path.GetFileNameWithoutExtension(path)}-{Guid.NewGuid():N}{Path.GetExtension(path)}");
    }
}

internal sealed class WallAttempt
{
    public int? ToolStatus { get; set; }
    public int? InitStatus { get; set; }
    public int? BodyStatus { get; set; }
    public int? RunStatus { get; set; }
    public int? CloseStatus { get; set; }
    public Dictionary<string, int> ReadErrors { get; } = new();
    public string? ReportEntry { get; set; }
    public string? DataError { get; set; }
    public string? Error { get; set; }

    public void CheckRead(string name, int status)
    {
        if (status != 0) ReadErrors[name] = status;
    }

    private bool SessionOk => ToolStatus == 0 && InitStatus == 0 && BodyStatus == 0 && CloseStatus == 0 && Error == null;
    private bool DataOk => DataError == null && ReadErrors.Count == 0;
    public bool Passed => SessionOk && RunStatus == 0 && DataOk;
    // Never replay a failed setup, an unrelated native error or an unclosed session.
    internal bool CanRetry => SessionOk && (RunStatus == 12015 || (RunStatus == 0 && !DataOk));

    public string Describe() => $"tool={ToolStatus}, init={InitStatus}, body={BodyStatus}, run={RunStatus}, close={CloseStatus}"
        + (ReadErrors.Count == 0 ? "" : ", read=" + string.Join(", ", ReadErrors.Select(p => $"{p.Key}={p.Value}")))
        + (DataError == null ? "" : ", " + DataError)
        + (Error == null ? "" : ", " + Error);
}

internal sealed class WallReport(string mode, string? dllPath)
{
    internal const int MaxAttempts = 8; // Includes the first call, independently for thin and thick.
    public string Mode { get; } = mode;
    public string? DllPath { get; } = dllPath;
    public List<WallAttempt> Attempts { get; } = new();
    public int? InitStatus => Attempts[^1].InitStatus;
    public int? RunStatus => Attempts[^1].RunStatus;
    public bool Passed => Attempts[^1].Passed;
    public bool RetryExhausted => !Passed && Attempts.Count >= MaxAttempts;
    public string Status => !Passed ? "unverified" : Attempts.Count > 1 ? "recovered" : "verified";
    public string? SavedReport { get; set; }
    public string? ReportEntry => Attempts[^1].ReportEntry;
    public double? TotalSurfaceAreaMm2 { get; set; }
    public double? CriticalSurfaceAreaMm2 { get; set; }
    public double? MaxDeviationFromTargetMm { get; set; }
    public double? AvgWeightedCriticalThicknessMm { get; set; }
    public double? AvgWeightedThicknessMm { get; set; }
    public double? MinThicknessMm { get; set; }
    public double? MaxThicknessMm { get; set; }
    public int? CriticalFaceCount { get; set; }
    public int? CriticalFeatureCount { get; set; }
    public string[] CriticalFeatureNames { get; set; } = [];
    public List<object> Intervals { get; } = [];

    public static WallReport Run(string mode, string? dllPath, Action<WallReport, WallAttempt> execute)
    {
        var history = new List<WallAttempt>();
        while (true)
        {
            // Never reuse a previous attempt's measurements or report.
            var report = new WallReport(mode, dllPath);
            var attempt = new WallAttempt();
            history.Add(attempt);
            report.Attempts.AddRange(history);
            execute(report, attempt);
            if (attempt.RunStatus is 0 or 12015 && attempt.ReadErrors.Count == 0 && attempt.Error == null)
            {
                if (report.TotalSurfaceAreaMm2 is null or <= 0 || report.CriticalSurfaceAreaMm2 is null or < 0 ||
                    report.CriticalSurfaceAreaMm2 > report.TotalSurfaceAreaMm2 || report.MinThicknessMm is null or < 0 ||
                    report.MaxThicknessMm is null or <= 0 || report.MinThicknessMm > report.MaxThicknessMm ||
                    report.CriticalFaceCount < 0 || report.CriticalFeatureCount < 0)
                    attempt.DataError ??= "原生壁厚分析返回的面积、厚度范围或计数无效。";
            }
            if (!attempt.CanRetry || report.RetryExhausted) return report;
        }
    }

    public static (object Report, string Status, string Diagnostic) Finish(bool requireAddIn, params WallReport[] reports)
    {
        bool passed = reports.All(r => r.Passed);
        string status = !passed ? "unverified" : reports.Any(r => r.Attempts.Count > 1) ? "recovered" : "verified";
        var exhausted = reports.Where(r => r.RetryExhausted).ToArray();
        object result = reports.Length == 1 ? reports[0] :
            new { passed, status, retryExhausted = exhausted.Length > 0, thin = reports[0], thick = reports[1] };
        if (status == "verified") return (result, status, "");
        string message = passed ? "原生壁厚检查重试通过。" : "原生壁厚检查失败。";
        if (exhausted.Length > 0)
        {
            string modes = string.Join("、", exhausted.Select(r => r.Mode == "thin" ? "薄壁" : "厚壁"));
            message += $"{modes}检查已达到 {MaxAttempts} 次调用上限（含 {MaxAttempts - 1} 次重试）。";
        }
        message += string.Join(" | ", reports.Where(r => !r.Passed || r.Attempts.Count > 1).Select(r =>
            $"{r.Mode}: {(r.Passed ? r.Attempts[0] : r.Attempts[^1]).Describe()}"));
        if (!passed && (requireAddIn || exhausted.Length > 0)) throw new UtilitiesException(message, result);
        return (result, status, message);
    }
}

internal static class UtilitiesDimensionFormatter
{
    internal static (double Value, string Unit) ConvertSystemValue(double systemValue, int dimType) => dimType switch
    {
        1 => (Math.Round(systemValue * (180.0 / Math.PI), 6), "deg"),
        2 => (Math.Round(systemValue, 6), "count"),
        _ => (Math.Round(systemValue * 1000.0, 6), "mm")
    };

    internal static object[] FormatDimensions(IReadOnlyDictionary<string, (double SystemValue, int DimType)> dims) =>
        dims.Select(kv =>
        {
            var (value, unit) = ConvertSystemValue(kv.Value.SystemValue, kv.Value.DimType);
            return (object)new { name = kv.Key, value, unit };
        }).ToArray();

    internal static List<object> DiffDimensions(
        IReadOnlyDictionary<string, (double SystemValue, int DimType)> dims1,
        IReadOnlyDictionary<string, (double SystemValue, int DimType)> dims2)
    {
        var diffs = new List<object>();
        var allDimKeys = dims1.Keys.Union(dims2.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k);
        foreach (var key in allDimKeys)
        {
            bool in1 = dims1.TryGetValue(key, out var d1);
            bool in2 = dims2.TryGetValue(key, out var d2);
            if (in1 && in2)
            {
                if (Math.Abs(d1.SystemValue - d2.SystemValue) > 1e-8)
                {
                    int effectiveType = d1.DimType == d2.DimType
                        ? d1.DimType
                        : (d1.DimType == 2 || d2.DimType == 2 ? 2 : (d1.DimType == 1 || d2.DimType == 1 ? 1 : 0));
                    var (beforeVal, unit) = ConvertSystemValue(d1.SystemValue, effectiveType);
                    var (afterVal, _) = ConvertSystemValue(d2.SystemValue, effectiveType);
                    var (deltaVal, _) = ConvertSystemValue(d2.SystemValue - d1.SystemValue, effectiveType);
                    diffs.Add(new
                    {
                        kind = "dimensionChanged",
                        dimension = key,
                        before = beforeVal,
                        after = afterVal,
                        delta = deltaVal,
                        unit
                    });
                }
            }
            else if (in2)
            {
                var (afterVal, unit) = ConvertSystemValue(d2.SystemValue, d2.DimType);
                diffs.Add(new { kind = "dimensionAdded", dimension = key, after = afterVal, unit });
            }
            else if (in1)
            {
                var (beforeVal, unit) = ConvertSystemValue(d1.SystemValue, d1.DimType);
                diffs.Add(new { kind = "dimensionDeleted", dimension = key, before = beforeVal, unit });
            }
        }
        return diffs;
    }
}
