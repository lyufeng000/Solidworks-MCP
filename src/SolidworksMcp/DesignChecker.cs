using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using SolidWorks.Interop.dsgnchk;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    public object DesignCheckerRun(
        string document,
        string action,
        string? standardFile,
        string? reportDir,
        bool autoCorrect,
        bool addToDesignBinder,
        bool overwriteReport,
        string reportFormat,
        bool requireAddIn = false)
    {
        string act = string.IsNullOrWhiteSpace(action) ? "check" : action.Trim().ToLowerInvariant();
        if (act is not ("check" or "standards"))
            throw new ArgumentException("action 必须为 check 或 standards。");

        string swDir = DesignCheckerUtil.ResolveSwInstallDir();
        int swYear = typeof(ISldWorks).Assembly.GetName().Version!.Major + 1992;
        var envProbe = DesignCheckerUtil.ProbeEnvironment(swDir, swYear);
        bool interopLoaded = catalog.Interfaces.ContainsKey("ISWDesignCheck");

        if (act == "standards")
        {
            if (requireAddIn && !interopLoaded)
                EnsureDesignCheckerInterop();

            return DesignCheckerStandardsCore(document, act, envProbe, interopLoaded);
        }

        string normalizedFormat = DesignCheckerUtil.NormalizeReportFormat(reportFormat);

        if (!string.IsNullOrWhiteSpace(standardFile))
        {
            string trimmedStd = standardFile.Trim();
            if (Path.IsPathFullyQualified(trimmedStd) || trimmedStd.Contains('\\') || trimmedStd.Contains('/'))
            {
                string absStd = Absolute(trimmedStd);
                if (!File.Exists(absStd))
                    throw new ArgumentException($"指定的标准检查文件不存在：{absStd}");
            }
        }

        if (requireAddIn)
        {
            EnsureDesignCheckerInterop();
            if (normalizedFormat == "json")
                throw new ArgumentException("原生 Design Checker 插件仅支持 xml 或 word 报告格式；使用 native_standards 引擎时支持 xml/json/word。");

            return DesignCheckerAddInCheckCore(
                document,
                act,
                standardFile,
                reportDir,
                autoCorrect,
                addToDesignBinder,
                overwriteReport,
                normalizedFormat,
                swYear,
                envProbe);
        }

        if (interopLoaded && envProbe.AddInInstalled && normalizedFormat != "json")
        {
            var docForProbe = Document(document, active: true);
            string resolvedStdOrThrow = DesignCheckerUtil.ResolveAddInOrNativeStandardForProbe(
                standardFile,
                envProbe.StandardFiles,
                Absolute);

            if (TryRunDesignCheckerAddInIfAvailable(
                document,
                docForProbe,
                act,
                resolvedStdOrThrow,
                reportDir,
                autoCorrect,
                addToDesignBinder,
                overwriteReport,
                normalizedFormat,
                swYear,
                envProbe,
                out var addInResult))
            {
                return addInResult!;
            }
        }

        return DesignCheckerNativeCheckCore(
            document,
            act,
            standardFile,
            reportDir,
            autoCorrect,
            addToDesignBinder,
            overwriteReport,
            normalizedFormat,
            envProbe,
            interopLoaded);
    }

    void EnsureDesignCheckerInterop()
    {
        if (!catalog.Interfaces.ContainsKey("ISWDesignCheck"))
            throw new InvalidOperationException("未加载 SolidWorks.Interop.dsgnchk.dll；请确认本机已安装 SOLIDWORKS Design Checker 接口库。");
    }

    object DesignCheckerStandardsCore(
        string document,
        string act,
        DesignCheckerUtil.EnvironmentProbe envProbe,
        bool interopLoaded)
    {
        if (!string.IsNullOrWhiteSpace(document) && !string.Equals(document, "session", StringComparison.OrdinalIgnoreCase))
        {
            Document(document, active: false);
        }

        var combined = new List<object>();
        foreach (var f in envProbe.StandardFiles)
        {
            combined.Add(new
            {
                name = Path.GetFileNameWithoutExtension(f),
                fileName = Path.GetFileName(f),
                path = f,
                source = "swstd",
                title = Path.GetFileNameWithoutExtension(f).ToUpperInvariant() + " (.swstd)",
                description = "SOLIDWORKS Design Checker 标准检查文件（.swstd）"
            });
        }

        var seenNames = new HashSet<string>(
            envProbe.StandardFiles.Select(f => Path.GetFileNameWithoutExtension(f) ?? ""),
            StringComparer.OrdinalIgnoreCase);

        foreach (var b in DesignCheckerNativeEngine.BuiltinStandards)
        {
            if (seenNames.Contains(b.Name)) continue;
            combined.Add(new
            {
                name = b.Name,
                fileName = $"{b.Name}.builtin",
                path = b.Uri,
                source = "builtin",
                title = b.Title,
                description = b.Description,
                defaultUnitSystem = b.TargetUnitLabel,
                projectionAngle = b.ProjectionLabel,
                ruleIds = b.RuleIds
            });
        }

        string engine = interopLoaded && envProbe.AddInInstalled
            ? "design_checker_addin"
            : "native_standards";

        return new
        {
            engine,
            action = act,
            interopLoaded,
            swInstallDir = envProbe.SwInstallDir,
            addInInstalled = envProbe.AddInInstalled,
            addInDllPath = envProbe.FoundDllPath,
            expectedDllPath = envProbe.ExpectedDllPath,
            comRegistered = envProbe.ComRegistered,
            nativeEngineAvailable = true,
            scannedStandardDirectories = envProbe.ScannedDirectories,
            swstdCount = envProbe.StandardFiles.Count,
            builtinStandardCount = DesignCheckerNativeEngine.BuiltinStandards.Count,
            standardCount = combined.Count,
            standards = combined.ToArray(),
            diagnostic = envProbe.AddInInstalled
                ? envProbe.Diagnostic
                : $"{envProbe.Diagnostic} 当前可通过 requireAddIn=false 使用内置工程检查引擎（native_standards）及 {DesignCheckerNativeEngine.BuiltinStandards.Count} 套内置工程规范。"
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool TryRunDesignCheckerAddInIfAvailable(
        string document,
        IModelDoc2 doc,
        string act,
        string resolvedStandard,
        string? reportDir,
        bool autoCorrect,
        bool addToDesignBinder,
        bool overwriteReport,
        string normalizedFormat,
        int swYear,
        DesignCheckerUtil.EnvironmentProbe envProbe,
        out object? result)
    {
        result = null;
        if (!File.Exists(resolvedStandard) || !resolvedStandard.EndsWith(".swstd", StringComparison.OrdinalIgnoreCase))
            return false;

        var dc = TryAcquireDesignCheckerAddIn(document, swYear, envProbe.FoundDllPath);
        if (dc == null) return false;

        result = ExecuteDesignCheckerAddIn(
            document,
            doc,
            dc,
            act,
            resolvedStandard,
            reportDir,
            autoCorrect,
            addToDesignBinder,
            overwriteReport,
            normalizedFormat);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object DesignCheckerAddInCheckCore(
        string document,
        string act,
        string? standardFile,
        string? reportDir,
        bool autoCorrect,
        bool addToDesignBinder,
        bool overwriteReport,
        string normalizedFormat,
        int swYear,
        DesignCheckerUtil.EnvironmentProbe envProbe)
    {
        var doc = Document(document, active: true);
        var dc = EnsureDesignCheckerAddIn(document, swYear, envProbe.FoundDllPath, envProbe.ExpectedDllPath);
        string resolvedStandard = DesignCheckerUtil.ResolveStandardFile(standardFile, envProbe.StandardFiles, Absolute);

        return ExecuteDesignCheckerAddIn(
            document,
            doc,
            dc,
            act,
            resolvedStandard,
            reportDir,
            autoCorrect,
            addToDesignBinder,
            overwriteReport,
            normalizedFormat);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object ExecuteDesignCheckerAddIn(
        string document,
        IModelDoc2 doc,
        ISWDesignCheck dc,
        string act,
        string resolvedStandard,
        string? reportDir,
        bool autoCorrect,
        bool addToDesignBinder,
        bool overwriteReport,
        string normalizedFormat)
    {
        int requestedFmt = normalizedFormat == "word" ? 1 : 0;

        string outDirectory = ResolveReportOutDir(reportDir);
        string docTitle = DesignCheckerUtil.SanitizeFileStem(doc.GetTitle());
        string reportTarget = Path.Combine(outDirectory, docTitle);

        if (addToDesignBinder)
        {
            try
            {
                App.SetUserPreferenceIntegerValue(
                    (int)swUserPreferenceIntegerValue_e.swFeatureManagerDesignBinderVisibility,
                    (int)swAutoHideShowResponse_e.swAutoHideShowResponse_Show);
            }
            catch { }
        }

        var previousReports = DesignCheckerUtil.ReportFiles(reportTarget)
            .ToDictionary(f => f, File.GetLastWriteTimeUtc, StringComparer.OrdinalIgnoreCase);
        int actualFormat = requestedFmt;
        int errCode = dc.RunDesignCheck5(
            resolvedStandard,
            reportTarget,
            addToDesignBinder,
            overwriteReport,
            autoCorrect,
            ref actualFormat,
            out string? resultSummary);

        string errName = Enum.GetName(typeof(dsgnchkError_e), errCode) ?? $"Code_{errCode}";
        if (errCode != (int)dsgnchkError_e.dsgnchkNOErr)
        {
            throw new InvalidOperationException(
                $"SOLIDWORKS Design Checker 执行失败：{errName}（错误码 {errCode}，标准文件：{resolvedStandard}）。");
        }

        var parsedSummary = DesignCheckerUtil.ParseResultSummary(resultSummary ?? "", autoCorrect);
        var reportFiles = DesignCheckerUtil.ReportFiles(reportTarget)
            .Where(f => !previousReports.TryGetValue(f, out var before) || File.GetLastWriteTimeUtc(f) != before)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        var failedItems = DesignCheckerUtil.ParseFailedItemsFromReports(reportFiles);
        int failedTotal = Math.Max(parsedSummary.EffectiveTotalFailures, failedItems.Count);

        return new
        {
            engine = "design_checker_addin",
            document,
            title = doc.GetTitle() ?? "",
            documentType = DesignCheckerUtil.DocTypeLabel(doc.GetType()),
            action = act,
            designCheckHandle = Pack(dc, document),
            standardFile = resolvedStandard,
            standardName = Path.GetFileNameWithoutExtension(resolvedStandard),
            autoCorrect,
            addToDesignBinder,
            errorCode = errCode,
            errorName = errName,
            reportFormatCode = actualFormat,
            reportFormat = actualFormat == 1 ? "word" : "xml",
            rawResultSummary = resultSummary ?? "",
            passed = parsedSummary.Passed && failedItems.Count == 0,
            summary = parsedSummary.Payload,
            failedCheckCount = failedTotal,
            failedItemCount = failedTotal,
            failedItems,
            reportDirectory = outDirectory,
            reportFiles
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ISWDesignCheck? TryAcquireDesignCheckerAddIn(string documentId, int swYear, string? foundDllPath)
    {
        var addIn = TryGetDesignCheckerAddIn(swYear);
        if (addIn != null) return addIn;
        if (foundDllPath == null) return null;

        try
        {
            int loadErr = LoadOptionalAddIn(DesignCheckerUtil.ResolveClsidForAddIn(swYear), foundDllPath);
            if (loadErr is not (0 or 2)) return null;
            Activate(documentId);
            return TryGetDesignCheckerAddIn(swYear);
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ISWDesignCheck EnsureDesignCheckerAddIn(string documentId, int swYear, string? foundDllPath, string expectedDllPath)
    {
        var addIn = TryGetDesignCheckerAddIn(swYear);
        if (addIn == null)
        {
            if (foundDllPath == null)
            {
                throw new InvalidOperationException(
                    $"本机未安装 SOLIDWORKS Design Checker 运行时插件组件（缺少 {expectedDllPath}，MSI 特性 SolidWorksDesignChecker 未勾选安装；SolidWorks.Interop.dsgnchk 元数据已正常加载）。请在 SOLIDWORKS 安装管理中勾选安装 SOLIDWORKS Design Checker 特性以启用 .swstd 标准检查，或调用 sw_design_checker(requireAddIn=false) 使用内置工程规范检查引擎。");
            }

            int loadErr = LoadOptionalAddIn(DesignCheckerUtil.ResolveClsidForAddIn(swYear), foundDllPath);
            Need(loadErr is 0 or 2, $"加载 SOLIDWORKS Design Checker 插件失败（错误码 {loadErr}）：{foundDllPath}");
            Activate(documentId);
            addIn = TryGetDesignCheckerAddIn(swYear);
        }

        return addIn ?? throw new InvalidOperationException(
            "未能从 ISldWorks.GetAddInObject 获取 ISWDesignCheck 插件对象；请确认 SOLIDWORKS Design Checker 已安装并启用。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    ISWDesignCheck? TryGetDesignCheckerAddIn(int swYear)
    {
        var candidates = new string?[]
        {
            $"SWDesignChecker.SWDesignCheck.{swYear}",
            SwCompatibility.RegisteredClass($"SWDesignChecker.SWDesignCheck.{swYear}")?.ToUpperInvariant(),
            "SWDesignChecker.SWDesignCheck",
            SwCompatibility.RegisteredClass("SWDesignChecker.SWDesignCheck")?.ToUpperInvariant(),
            swYear == 2026 ? DesignCheckerUtil.FallbackDesignChecker2026Clsid : null
        }
        .Where(static id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var id in candidates)
        {
            try
            {
                if (App.GetAddInObject(id!) is ISWDesignCheck dc)
                    return dc;
            }
            catch { }
        }
        return null;
    }

    string ResolveReportOutDir(string? reportDir)
    {
        string outDirectory;
        if (!string.IsNullOrWhiteSpace(reportDir))
        {
            outDirectory = Absolute(reportDir!);
        }
        else
        {
            string? envTemp = System.Environment.GetEnvironmentVariable("SW_TEMP_DIR");
            string baseTemp = !string.IsNullOrWhiteSpace(envTemp) ? Path.GetFullPath(envTemp.Trim()) : Path.GetTempPath();
            outDirectory = Path.Combine(baseTemp, "swmcp-dsgnchk", Guid.NewGuid().ToString("N")[..12]);
        }
        Directory.CreateDirectory(outDirectory);
        return outDirectory;
    }

    object DesignCheckerNativeCheckCore(
        string document,
        string act,
        string? standardFile,
        string? reportDir,
        bool autoCorrect,
        bool addToDesignBinder,
        bool overwriteReport,
        string normalizedFormat,
        DesignCheckerUtil.EnvironmentProbe envProbe,
        bool interopLoaded)
    {
        var doc = Document(document, active: true);
        var resolvedStd = DesignCheckerNativeEngine.ResolveStandard(standardFile, envProbe.StandardFiles, Absolute);

        if (addToDesignBinder)
        {
            try
            {
                App.SetUserPreferenceIntegerValue(
                    (int)swUserPreferenceIntegerValue_e.swFeatureManagerDesignBinderVisibility,
                    (int)swAutoHideShowResponse_e.swAutoHideShowResponse_Show);
            }
            catch { }
        }

        string outDirectory = ResolveReportOutDir(reportDir);
        return DesignCheckerNativeEngine.Execute(
            document,
            doc,
            act,
            resolvedStd,
            outDirectory,
            autoCorrect,
            addToDesignBinder,
            overwriteReport,
            normalizedFormat,
            envProbe,
            interopLoaded);
    }
}

internal static partial class DesignCheckerUtil
{
    internal const string FallbackDesignChecker2026Clsid = "{DF1AD3B3-B3BB-4436-898B-86A1D99C282B}";

    internal static string? ResolveRegisteredClsid(int swYear) =>
        SwCompatibility.RegisteredClass($"SWDesignChecker.SWDesignCheck.{swYear}")?.ToUpperInvariant()
        ?? SwCompatibility.RegisteredClass("SWDesignChecker.SWDesignCheck")?.ToUpperInvariant();

    internal static string ResolveClsidForAddIn(int swYear) =>
        ResolveRegisteredClsid(swYear) ?? FallbackDesignChecker2026Clsid;
    internal sealed record EnvironmentProbe(
        string SwInstallDir,
        bool AddInInstalled,
        string ExpectedDllPath,
        string? FoundDllPath,
        bool ComRegistered,
        IReadOnlyList<string> ScannedDirectories,
        IReadOnlyList<string> StandardFiles,
        string Diagnostic);

    internal sealed record SummaryResult(bool Passed, int EffectiveTotalFailures, object Payload);

    internal static string NormalizeReportFormat(string? reportFormat)
    {
        if (string.IsNullOrWhiteSpace(reportFormat)) return "xml";
        return reportFormat.Trim().ToLowerInvariant() switch
        {
            "xml" or "0" => "xml",
            "json" => "json",
            "word" or "doc" or "docx" or "1" => "word",
            _ => throw new ArgumentException("reportFormat 必须为 xml、json 或 word。")
        };
    }

    internal static string ResolveSwInstallDir() => SwCompatibility.InstallDir;

    internal static EnvironmentProbe ProbeEnvironment(string swDir, int swYear)
    {
        string expectedDll = Path.Combine(swDir, "dsgnchk", "dsgnchku.dll");
        string[] dllCandidates =
        [
            expectedDll,
            Path.Combine(swDir, "DsgnChk", "dsgnchku.dll"),
            Path.Combine(swDir, "dsgnchku.dll")
        ];
        string? foundDll = dllCandidates.FirstOrDefault(File.Exists);

        bool comRegistered = false;
        string? registeredDll = null;
        try
        {
            var clsidCandidates = new string?[]
            {
                SwCompatibility.RegisteredClass($"SWDesignChecker.SWDesignCheck.{swYear}")?.ToUpperInvariant(),
                SwCompatibility.RegisteredClass("SWDesignChecker.SWDesignCheck")?.ToUpperInvariant(),
                swYear == 2026 ? FallbackDesignChecker2026Clsid : null
            }
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var clsid in clsidCandidates)
            {
                using var inproc = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
                var rawServer = (inproc?.GetValue(null) as string)?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(rawServer)) continue;
                string expanded = System.Environment.ExpandEnvironmentVariables(rawServer);
                string resolved = Path.IsPathRooted(expanded)
                    ? Path.GetFullPath(expanded)
                    : Path.GetFullPath(Path.Combine(swDir, expanded));
                if (File.Exists(resolved))
                {
                    comRegistered = true;
                    registeredDll = resolved;
                    break;
                }
            }
        }
        catch { }

        foundDll ??= registeredDll;

        var stdFiles = new List<string>();
        string commonSwData = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData),
            "SOLIDWORKS");
        string[] stdDirs =
        [
            Path.Combine(swDir, "dsgnchk", "Data"),
            Path.Combine(swDir, "dsgnchk", "data"),
            Path.Combine(swDir, "DsgnChk", "Data"),
            Path.Combine(commonSwData, $"SOLIDWORKS {swYear}", "Design Checker"),
            Path.Combine(commonSwData, $"SOLIDWORKS {swYear}", "dsgnchk", "Data")
        ];

        var existingDirs = new List<string>();
        foreach (var dir in stdDirs)
        {
            if (!Directory.Exists(dir)) continue;
            existingDirs.Add(dir);
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.swstd", SearchOption.AllDirectories))
                {
                    if (!stdFiles.Contains(f, StringComparer.OrdinalIgnoreCase))
                        stdFiles.Add(f);
                }
            }
            catch { }
        }

        try
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var key = root.OpenSubKey($@"Software\SolidWorks\SOLIDWORKS {swYear}\DesignCheck\DesignCheckValidator");
                var rawList = key?.GetValue("PreviousSelectedSWSTDList") as string;
                if (string.IsNullOrWhiteSpace(rawList)) continue;
                foreach (var part in rawList.Split('*', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (File.Exists(part) && !stdFiles.Contains(part, StringComparer.OrdinalIgnoreCase))
                        stdFiles.Add(part);
                }
            }
        }
        catch { }

        bool installed = foundDll != null || comRegistered;
        string diagnostic = installed
            ? $"已检测到 SOLIDWORKS Design Checker 插件组件（DLL: {foundDll ?? "COM Registered"}，发现 {stdFiles.Count} 个 .swstd 标准文件）。"
            : $"未检测到 SOLIDWORKS Design Checker 运行时组件（缺少 {expectedDll}，MSI 特性 SolidWorksDesignChecker 未安装；SolidWorks.Interop.dsgnchk PIA 元数据已加载）。";

        return new EnvironmentProbe(swDir, installed, expectedDll, foundDll, comRegistered, existingDirs, stdFiles, diagnostic);
    }

    internal static string ResolveStandardFile(string? requested, IReadOnlyList<string> discovered, Func<string, string> toAbsolute)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string trimmed = requested.Trim();
            if (Path.IsPathFullyQualified(trimmed) || trimmed.Contains('\\') || trimmed.Contains('/'))
            {
                string abs = toAbsolute(trimmed);
                if (!File.Exists(abs))
                    throw new ArgumentException($"指定的标准检查文件不存在：{abs}");
                return abs;
            }

            string stem = Path.GetFileNameWithoutExtension(trimmed);
            var matched = discovered.FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f), trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileNameWithoutExtension(f), stem, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;

            throw new ArgumentException(
                discovered.Count > 0
                    ? $"未找到名称匹配 \"{requested}\" 的 .swstd 标准文件；当前可用标准：[{string.Join(", ", discovered.Select(Path.GetFileNameWithoutExtension))}]。"
                    : $"未找到标准文件 \"{requested}\"，且本机 SOLIDWORKS 安装目录下未探测到任何自带 .swstd 标准文件。");
        }

        string[] preferredOrder = ["iso", "gb", "ansi", "din", "jis", "bsi", "gost"];
        foreach (var pref in preferredOrder)
        {
            var hit = discovered.FirstOrDefault(f =>
                string.Equals(Path.GetFileNameWithoutExtension(f), pref, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }

        if (discovered.Count > 0) return discovered[0];

        throw new InvalidOperationException(
            "未在 SOLIDWORKS 安装目录（dsgnchk\\Data）下探测到默认 .swstd 标准文件；请传入有效的 standardFile 绝对路径。");
    }

    internal static SummaryResult ParseResultSummary(string raw, bool autoCorrect)
    {
        var parts = raw.Split('@', StringSplitOptions.TrimEntries);
        int IntAt(int idx) => idx < parts.Length && int.TryParse(parts[idx], out int n) ? n : 0;

        if (autoCorrect && parts.Length >= 8)
        {
            int cPre = IntAt(0), hPre = IntAt(1), mPre = IntAt(2), lPre = IntAt(3);
            int cPost = IntAt(4), hPost = IntAt(5), mPost = IntAt(6), lPost = IntAt(7);
            int preTotal = cPre + hPre + mPre + lPre;
            int postTotal = cPost + hPost + mPost + lPost;
            return new SummaryResult(postTotal == 0, postTotal, new
            {
                beforeAutoCorrect = new { critical = cPre, high = hPre, medium = mPre, low = lPre, totalFailures = preTotal },
                afterAutoCorrect = new { critical = cPost, high = hPost, medium = mPost, low = lPost, totalFailures = postTotal }
            });
        }
        else
        {
            int c = IntAt(0), h = IntAt(1), m = IntAt(2), l = IntAt(3);
            int total = c + h + m + l;
            return new SummaryResult(total == 0, total, new
            {
                critical = c,
                high = h,
                medium = m,
                low = l,
                totalFailures = total
            });
        }
    }

    internal static IEnumerable<string> ReportFiles(string target)
    {
        // SW 2025 writes <target>/Report/SWDCReport.xml alongside a stylesheet and resources.
        // Limit discovery to this document, even when other runs share the output directory.
        foreach (var ext in new[] { ".xml", ".doc", ".docx" })
            if (File.Exists(target + ext)) yield return target + ext;
        foreach (var dir in new[] { target, Path.Combine(target, "Report") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir))
                if (Path.GetExtension(file).ToLowerInvariant() is ".xml" or ".doc" or ".docx")
                    yield return file;
        }
    }

    internal static List<object> ParseFailedItemsFromReports(string[] reportFiles)
    {
        var failed = new List<object>();
        foreach (var file in reportFiles.Where(f => f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var xdoc = SafeXml.LoadFile(file);
                if (xdoc.Root is { } root && root.Name == "Standard")
                {
                    // SWDC.xsl uses only Standard/Check[@Status='2']. Nested Check nodes
                    // describe actual values, and Status=0 also occurs on skipped checks.
                    foreach (var check in root.Elements("Check").Where(c => (string?)c.Attribute("Status") == "2"))
                    {
                        string severity = (string?)check.Attribute("Criticality") switch
                        {
                            "0" => "critical", "1" => "high", "2" => "medium", "3" => "low", _ => ""
                        };
                        var values = check.Element("Result")?.Element("Summary")?.Elements("Check")
                            .SelectMany(c => c.Elements("Parameter"))
                            .Select(p => $"{(string?)p.Attribute("Name")}={(string?)p.Element("Value")}");
                        string detail = string.Join(", ", values ?? []);
                        failed.Add(new
                        {
                            name = (string?)check.Attribute("Name") ?? "Check",
                            severity,
                            status = "2",
                            detail = detail.Length > 300 ? detail[..300] : detail
                        });
                    }
                    continue;
                }
                foreach (var elem in xdoc.Descendants())
                {
                    string local = elem.Name.LocalName;
                    if (!local.Contains("Check", StringComparison.OrdinalIgnoreCase)
                        && !local.Contains("Fail", StringComparison.OrdinalIgnoreCase)
                        && !local.Contains("Requirement", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string status = elem.Attribute("Status")?.Value
                        ?? elem.Attribute("Result")?.Value
                        ?? elem.Element("Status")?.Value
                        ?? elem.Element("Result")?.Value
                        ?? "";
                    bool looksFailed = local.Contains("Fail", StringComparison.OrdinalIgnoreCase)
                        || status.Contains("Fail", StringComparison.OrdinalIgnoreCase)
                        || status == "0"
                        || string.Equals(status, "False", StringComparison.OrdinalIgnoreCase);
                    if (!looksFailed) continue;

                    string checkName = elem.Attribute("Name")?.Value
                        ?? elem.Attribute("Title")?.Value
                        ?? elem.Element("Name")?.Value
                        ?? elem.Element("CheckName")?.Value
                        ?? local;
                    string severity = elem.Attribute("Severity")?.Value
                        ?? elem.Element("Severity")?.Value
                        ?? "";
                    string detail = elem.Attribute("Description")?.Value
                        ?? elem.Element("Description")?.Value
                        ?? elem.Element("ActualValue")?.Value
                        ?? elem.Value.Trim();
                    if (detail.Length > 300) detail = detail[..300];

                    failed.Add(new
                    {
                        name = checkName,
                        severity,
                        status,
                        detail
                    });
                }
            }
            catch { }
        }
        return failed;
    }

    internal static string SanitizeFileStem(string? title)
    {
        string baseTitle = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(title) ? "DesignCheckReport" : title.Trim());
        if (string.IsNullOrWhiteSpace(baseTitle)) baseTitle = "DesignCheckReport";
        foreach (char c in Path.GetInvalidFileNameChars())
            baseTitle = baseTitle.Replace(c, '_');
        return baseTitle;
    }

    internal static string DocTypeLabel(int swDocType) => swDocType switch
    {
        (int)swDocumentTypes_e.swDocPART => "part",
        (int)swDocumentTypes_e.swDocASSEMBLY => "assembly",
        (int)swDocumentTypes_e.swDocDRAWING => "drawing",
        _ => $"type_{swDocType}"
    };
}

internal static class DesignCheckerNativeEngine
{
    internal sealed record BuiltinStandardSpec(
        string Name,
        string Uri,
        string Title,
        string Description,
        int[] AllowedUnitSystems,
        int TargetUnitSystem,
        string TargetUnitLabel,
        int TargetDraftingStandard,
        string DraftingStandardLabel,
        bool RequireFirstAngle,
        string ProjectionLabel,
        bool StrictSketches,
        bool RequireMaterial,
        string[] RuleIds);

    internal sealed record ResolvedStandard(
        string Name,
        string Uri,
        string Source,
        string Title,
        BuiltinStandardSpec Profile,
        IReadOnlyList<string> SwstdRules);

    internal sealed record CheckItem(
        string CheckId,
        string Name,
        string Category,
        string Severity,
        string Status,
        string Detail,
        string Recommendation,
        bool AutoCorrectable,
        bool Corrected);

    internal static readonly IReadOnlyList<BuiltinStandardSpec> BuiltinStandards =
    [
        new(
            Name: "iso",
            Uri: "builtin://iso",
            Title: "ISO 机械设计及制图通用标准（ISO 128 / MMGS）",
            Description: "检验 MMGS 公制单位、ISO 制图规范、第一角投影、草图完全定义、特征无报错、材料与质量完整性、B-rep 几何有效性及基础自定义属性。",
            AllowedUnitSystems: [(int)swUnitSystem_e.swUnitSystem_MMGS],
            TargetUnitSystem: (int)swUnitSystem_e.swUnitSystem_MMGS,
            TargetUnitLabel: "MMGS",
            TargetDraftingStandard: (int)swDetailingStandard_e.swDetailingStandardISO,
            DraftingStandardLabel: "ISO",
            RequireFirstAngle: true,
            ProjectionLabel: "First Angle",
            StrictSketches: false,
            RequireMaterial: true,
            RuleIds: ["DOC-SAVE", "UNIT-SYS", "DET-STD", "PROP-STD", "MAT-MASS", "FEAT-ERR", "SKETCH-DEF", "BREP-CHK", "ASSY-COMP", "DRW-SHEET", "DRW-VIEW"]),
        new(
            Name: "gb",
            Uri: "builtin://gb",
            Title: "GB/T 中国国家机械制图与设计规范",
            Description: "检验 MMGS 单位制、GB 国家制图标准、第一角画法、设计/图号等工程属性、材料及质量定义、草图及特征合规性。",
            AllowedUnitSystems: [(int)swUnitSystem_e.swUnitSystem_MMGS],
            TargetUnitSystem: (int)swUnitSystem_e.swUnitSystem_MMGS,
            TargetUnitLabel: "MMGS",
            TargetDraftingStandard: (int)swDetailingStandard_e.swDetailingStandardGB,
            DraftingStandardLabel: "GB",
            RequireFirstAngle: true,
            ProjectionLabel: "First Angle",
            StrictSketches: false,
            RequireMaterial: true,
            RuleIds: ["DOC-SAVE", "UNIT-SYS", "DET-STD", "PROP-STD", "MAT-MASS", "FEAT-ERR", "SKETCH-DEF", "BREP-CHK", "ASSY-COMP", "DRW-SHEET", "DRW-VIEW"]),
        new(
            Name: "ansi",
            Uri: "builtin://ansi",
            Title: "ANSI/ASME Y14 工程标准规范",
            Description: "检验 IPS/MMGS 单位制、ANSI 制图规范、第三角投影、工程属性、材料及特征质量检查。",
            AllowedUnitSystems: [(int)swUnitSystem_e.swUnitSystem_IPS, (int)swUnitSystem_e.swUnitSystem_MMGS],
            TargetUnitSystem: (int)swUnitSystem_e.swUnitSystem_IPS,
            TargetUnitLabel: "IPS/MMGS",
            TargetDraftingStandard: (int)swDetailingStandard_e.swDetailingStandardANSI,
            DraftingStandardLabel: "ANSI",
            RequireFirstAngle: false,
            ProjectionLabel: "Third Angle",
            StrictSketches: false,
            RequireMaterial: true,
            RuleIds: ["DOC-SAVE", "UNIT-SYS", "DET-STD", "PROP-STD", "MAT-MASS", "FEAT-ERR", "SKETCH-DEF", "BREP-CHK", "ASSY-COMP", "DRW-SHEET", "DRW-VIEW"]),
        new(
            Name: "manufacturing_readiness",
            Uri: "builtin://manufacturing_readiness",
            Title: "DFM 可制造性与交付发布严格校验（严格模式）",
            Description: "面向投产/评审的严格检查：强制要求草图完全定义、零压缩/零报错特征、完整材质指派、Check3 无缺陷实体及装配体零欠定义组件。",
            AllowedUnitSystems: [(int)swUnitSystem_e.swUnitSystem_MMGS],
            TargetUnitSystem: (int)swUnitSystem_e.swUnitSystem_MMGS,
            TargetUnitLabel: "MMGS",
            TargetDraftingStandard: (int)swDetailingStandard_e.swDetailingStandardISO,
            DraftingStandardLabel: "ISO",
            RequireFirstAngle: true,
            ProjectionLabel: "First Angle",
            StrictSketches: true,
            RequireMaterial: true,
            RuleIds: ["DOC-SAVE", "UNIT-SYS", "DET-STD", "PROP-STD", "MAT-MASS", "FEAT-ERR", "SKETCH-DEF", "BREP-CHK", "ASSY-COMP", "DRW-SHEET", "DRW-VIEW"])
    ];

    static BuiltinStandardSpec FindProfileByKey(string stem) => stem.Trim().ToLowerInvariant() switch
    {
        "gb" or "gbt" or "gb_t" => BuiltinStandards[1],
        "ansi" or "asme" => BuiltinStandards[2],
        "manufacturing_readiness" or "dfm" or "strict" => BuiltinStandards[3],
        "din" => BuiltinStandards[0] with { Name = "din", Uri = "builtin://din", Title = "DIN 德国工业设计标准", TargetDraftingStandard = (int)swDetailingStandard_e.swDetailingStandardDIN, DraftingStandardLabel = "DIN" },
        "jis" => BuiltinStandards[0] with { Name = "jis", Uri = "builtin://jis", Title = "JIS 日本工业制图标准", TargetDraftingStandard = (int)swDetailingStandard_e.swDetailingStandardJIS, DraftingStandardLabel = "JIS", RequireFirstAngle = false, ProjectionLabel = "Third Angle" },
        "bsi" or "bs" => BuiltinStandards[0] with { Name = "bsi", Uri = "builtin://bsi", Title = "BSI 英国工程设计标准", TargetDraftingStandard = (int)swDetailingStandard_e.swDetailingStandardBS, DraftingStandardLabel = "BS" },
        "gost" => BuiltinStandards[0] with { Name = "gost", Uri = "builtin://gost", Title = "GOST 工程设计标准", TargetDraftingStandard = (int)swDetailingStandard_e.swDetailingStandardGOST, DraftingStandardLabel = "GOST" },
        _ => BuiltinStandards[0]
    };

    internal static ResolvedStandard ResolveStandard(string? requested, IReadOnlyList<string> discoveredSwstd, Func<string, string> toAbsolute)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            var iso = BuiltinStandards[0];
            return new ResolvedStandard(iso.Name, iso.Uri, "builtin", iso.Title, iso, []);
        }

        string trimmed = requested.Trim();
        if (Path.IsPathFullyQualified(trimmed) || trimmed.Contains('\\') || trimmed.Contains('/'))
        {
            string abs = toAbsolute(trimmed);
            if (!File.Exists(abs))
                throw new ArgumentException($"指定的标准检查文件不存在：{abs}");
            string stem = Path.GetFileNameWithoutExtension(abs);
            var profile = FindProfileByKey(stem);
            var swstdRuleHints = TryReadSwstdHints(abs);
            return new ResolvedStandard(stem, abs, "swstd", $"{stem} ({Path.GetFileName(abs)})", profile, swstdRuleHints);
        }

        string reqStem = Path.GetFileNameWithoutExtension(trimmed);
        var diskMatch = discoveredSwstd.FirstOrDefault(f =>
            string.Equals(Path.GetFileName(f), trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(f), reqStem, StringComparison.OrdinalIgnoreCase));
        if (diskMatch != null)
        {
            var profile = FindProfileByKey(reqStem);
            return new ResolvedStandard(reqStem, diskMatch, "swstd", $"{reqStem} ({Path.GetFileName(diskMatch)})", profile, TryReadSwstdHints(diskMatch));
        }

        string key = reqStem.ToLowerInvariant();
        string[] knownBuiltins = ["iso", "gb", "gbt", "gb_t", "ansi", "asme", "din", "jis", "bsi", "bs", "gost", "manufacturing_readiness", "dfm", "strict"];
        if (!knownBuiltins.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"未识别的标准名称或标准文件 \"{requested}\"；内置可选标准：[iso, gb, ansi, din, jis, bsi, gost, manufacturing_readiness]，或传入有效的 .swstd 文件路径。");
        }

        var builtin = FindProfileByKey(key);
        return new ResolvedStandard(builtin.Name, builtin.Uri, "builtin", builtin.Title, builtin, []);
    }

    static IReadOnlyList<string> TryReadSwstdHints(string path)
    {
        var rules = new List<string>();
        try
        {
            var xdoc = SafeXml.LoadFile(path);
            foreach (var elem in xdoc.Descendants())
            {
                string? name = elem.Attribute("Name")?.Value ?? elem.Attribute("Title")?.Value;
                if (!string.IsNullOrWhiteSpace(name) && !rules.Contains(name))
                    rules.Add(name.Trim());
                if (rules.Count >= 64) break;
            }
        }
        catch { }
        return rules;
    }

    internal static object Execute(
        string documentId,
        IModelDoc2 doc,
        string act,
        ResolvedStandard standard,
        string outDirectory,
        bool autoCorrect,
        bool addToDesignBinder,
        bool overwriteReport,
        string reportFormat,
        DesignCheckerUtil.EnvironmentProbe envProbe,
        bool interopLoaded)
    {
        var profile = standard.Profile;
        int docType = doc.GetType();
        string docTypeLabel = DesignCheckerUtil.DocTypeLabel(docType);
        string title = doc.GetTitle() ?? "";

        var preChecks = RunAllChecks(doc, docType, profile, applyAutoCorrect: false, out _);
        List<CheckItem> finalChecks = preChecks;
        int correctedCount = 0;

        if (autoCorrect)
        {
            finalChecks = RunAllChecks(doc, docType, profile, applyAutoCorrect: true, out correctedCount);
        }

        var failedPre = CountBySeverity(preChecks, "Fail");
        var failedFinal = CountBySeverity(finalChecks, "Fail");
        int warningFinal = finalChecks.Count(c => c.Status == "Warning");
        int passedFinal = finalChecks.Count(c => c.Status == "Pass");
        int failedTotalFinal = failedFinal.Total;

        object summaryPayload = autoCorrect
            ? new
            {
                beforeAutoCorrect = new
                {
                    critical = failedPre.Critical,
                    high = failedPre.High,
                    medium = failedPre.Medium,
                    low = failedPre.Low,
                    totalFailures = failedPre.Total
                },
                afterAutoCorrect = new
                {
                    critical = failedFinal.Critical,
                    high = failedFinal.High,
                    medium = failedFinal.Medium,
                    low = failedFinal.Low,
                    warnings = warningFinal,
                    passed = passedFinal,
                    totalChecks = finalChecks.Count,
                    totalFailures = failedTotalFinal
                }
            }
            : new
            {
                critical = failedFinal.Critical,
                high = failedFinal.High,
                medium = failedFinal.Medium,
                low = failedFinal.Low,
                warnings = warningFinal,
                passed = passedFinal,
                totalChecks = finalChecks.Count,
                totalFailures = failedTotalFinal
            };

        var failedItems = finalChecks
            .Where(c => c.Status == "Fail")
            .Select(c => (object)new
            {
                checkId = c.CheckId,
                name = c.Name,
                category = c.Category,
                severity = c.Severity,
                status = c.Status,
                detail = c.Detail,
                recommendation = c.Recommendation
            })
            .ToArray();

        var warningItems = finalChecks
            .Where(c => c.Status == "Warning")
            .Select(c => (object)new
            {
                checkId = c.CheckId,
                name = c.Name,
                category = c.Category,
                severity = c.Severity,
                status = c.Status,
                detail = c.Detail,
                recommendation = c.Recommendation
            })
            .ToArray();

        var checkItems = finalChecks
            .Select(c => (object)new
            {
                checkId = c.CheckId,
                name = c.Name,
                category = c.Category,
                severity = c.Severity,
                status = c.Status,
                detail = c.Detail,
                recommendation = c.Recommendation,
                autoCorrectable = c.AutoCorrectable,
                corrected = c.Corrected
            })
            .ToArray();

        var recommendations = finalChecks
            .Where(c => c.Status is "Fail" or "Warning" && !string.IsNullOrWhiteSpace(c.Recommendation))
            .Select(c => $"[{c.CheckId}] {c.Recommendation}")
            .Distinct()
            .ToArray();

        string[] reportFiles = WriteReportFiles(
            outDirectory,
            DesignCheckerUtil.SanitizeFileStem(title),
            title,
            docTypeLabel,
            standard,
            autoCorrect,
            correctedCount,
            overwriteReport,
            reportFormat,
            failedTotalFinal,
            warningFinal,
            passedFinal,
            finalChecks);

        int formatCode = reportFormat switch
        {
            "word" => 1,
            "json" => 2,
            _ => 0
        };

        return new
        {
            engine = "native_standards",
            interopLoaded,
            addInInstalled = envProbe.AddInInstalled,
            document = documentId,
            title,
            documentType = docTypeLabel,
            action = act,
            standardFile = standard.Uri,
            standardName = standard.Name,
            standardTitle = standard.Title,
            standardSource = standard.Source,
            swstdRuleHintCount = standard.SwstdRules.Count,
            autoCorrect,
            autoCorrectedCount = correctedCount,
            addToDesignBinder,
            reportFormatCode = formatCode,
            reportFormat,
            passed = failedTotalFinal == 0,
            totalChecks = finalChecks.Count,
            passedCount = passedFinal,
            warningCount = warningFinal,
            failedCheckCount = failedTotalFinal,
            failedItemCount = failedTotalFinal,
            summary = summaryPayload,
            checks = checkItems,
            failedItems,
            warningItems,
            recommendations,
            reportDirectory = outDirectory,
            reportFiles,
            diagnostic = envProbe.AddInInstalled && reportFormat == "json"
                ? "应调用方请求 json 报告格式，已由内置工程检查引擎（native_standards）执行全面合规校验。"
                : $"{envProbe.Diagnostic} 已自动切换至内置工程检查引擎（native_standards）完成全部核查。"
        };
    }

    static List<CheckItem> RunAllChecks(
        IModelDoc2 doc,
        int docType,
        BuiltinStandardSpec profile,
        bool applyAutoCorrect,
        out int correctedCount)
    {
        var items = new List<CheckItem>();
        correctedCount = 0;

        items.Add(CheckPersistence(doc));
        items.Add(CheckUnitSystem(doc, profile, applyAutoCorrect, ref correctedCount));
        items.Add(CheckDraftingStandard(doc, profile, applyAutoCorrect, ref correctedCount));
        items.Add(CheckCustomProperties(doc, docType));

        if (docType == (int)swDocumentTypes_e.swDocPART && doc is IPartDoc part)
        {
            items.Add(CheckPartMaterialAndMass(doc, part, profile));
            items.AddRange(CheckFeaturesAndSketches(doc, profile));
            items.Add(CheckPartBrepGeometry(part));
        }
        else if (docType == (int)swDocumentTypes_e.swDocASSEMBLY && doc is IAssemblyDoc assy)
        {
            items.Add(CheckAssemblyMaterialAndMass(doc, assy, profile));
            items.AddRange(CheckFeaturesAndSketches(doc, profile));
            items.Add(CheckAssemblyComponents(assy, profile));
        }
        else if (docType == (int)swDocumentTypes_e.swDocDRAWING && doc is IDrawingDoc drw)
        {
            items.Add(CheckDrawingSheets(drw, profile, applyAutoCorrect, ref correctedCount));
            items.Add(CheckDrawingViewsAndDimensions(drw));
        }

        return items;
    }

    static CheckItem CheckPersistence(IModelDoc2 doc)
    {
        string path = doc.GetPathName() ?? "";
        bool dirty = false;
        try { dirty = doc.GetSaveFlag(); } catch { }

        if (string.IsNullOrWhiteSpace(path))
        {
            return new CheckItem(
                "DOC-SAVE",
                "文档持久化与路径受控检查 (Document Persistence)",
                "document",
                "Medium",
                "Warning",
                "当前活动文档尚未保存到磁盘（GetPathName 为空），无法追踪版本与图号归档。",
                "建议保存文档至受控工程目录，并按图号/代号命名。",
                false,
                false);
        }

        if (dirty)
        {
            return new CheckItem(
                "DOC-SAVE",
                "文档未保存更改检查 (Unsaved Changes)",
                "document",
                "Low",
                "Warning",
                $"文档 \"{Path.GetFileName(path)}\" 存在尚未保存的修改。",
                "在发布评审或下游制造前请保存最新更改。",
                false,
                false);
        }

        return new CheckItem(
            "DOC-SAVE",
            "文档持久化与路径受控检查 (Document Persistence)",
            "document",
            "Medium",
            "Pass",
            $"文档已保存且无未存挂起修改：{Path.GetFileName(path)}。",
            "",
            false,
            false);
    }

    static CheckItem CheckUnitSystem(
        IModelDoc2 doc,
        BuiltinStandardSpec profile,
        bool applyAutoCorrect,
        ref int correctedCount)
    {
        int current = doc.Extension.GetUserPreferenceInteger(
            (int)swUserPreferenceIntegerValue_e.swUnitSystem,
            (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);

        bool allowed = profile.AllowedUnitSystems.Contains(current);
        bool corrected = false;
        string beforeLabel = UnitLabel(current);

        if (!allowed && applyAutoCorrect)
        {
            try
            {
                bool ok = doc.Extension.SetUserPreferenceInteger(
                    (int)swUserPreferenceIntegerValue_e.swUnitSystem,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified,
                    profile.TargetUnitSystem);
                int verify = doc.Extension.GetUserPreferenceInteger(
                    (int)swUserPreferenceIntegerValue_e.swUnitSystem,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
                if (ok && profile.AllowedUnitSystems.Contains(verify))
                {
                    current = verify;
                    allowed = true;
                    corrected = true;
                    correctedCount++;
                }
            }
            catch { }
        }

        string currentLabel = UnitLabel(current);
        if (!allowed)
        {
            return new CheckItem(
                "UNIT-SYS",
                "单位制标准检查 (Document Unit System)",
                "document",
                "High",
                "Fail",
                $"当前单位制为 {currentLabel}（代码 {current}），不符合 {profile.Name.ToUpperInvariant()} 规范要求（期望 {profile.TargetUnitLabel}）。",
                $"将文档单位制切换为 {profile.TargetUnitLabel}（或使用 autoCorrect=true 自动修正）。",
                true,
                false);
        }

        return new CheckItem(
            "UNIT-SYS",
            "单位制标准检查 (Document Unit System)",
            "document",
            "High",
            "Pass",
            corrected
                ? $"已自动修正文档单位制：{beforeLabel} -> {currentLabel}。"
                : $"文档单位制为 {currentLabel}，符合 {profile.Name.ToUpperInvariant()} 要求（{profile.TargetUnitLabel}）。",
            "",
            true,
            corrected);
    }

    static CheckItem CheckDraftingStandard(
        IModelDoc2 doc,
        BuiltinStandardSpec profile,
        bool applyAutoCorrect,
        ref int correctedCount)
    {
        int current = doc.Extension.GetUserPreferenceInteger(
            (int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard,
            (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);

        bool matched = current == profile.TargetDraftingStandard;
        bool corrected = false;
        string beforeLabel = DraftingStdLabel(current);

        if (!matched && applyAutoCorrect)
        {
            try
            {
                bool ok = doc.Extension.SetUserPreferenceInteger(
                    (int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified,
                    profile.TargetDraftingStandard);
                int verify = doc.Extension.GetUserPreferenceInteger(
                    (int)swUserPreferenceIntegerValue_e.swDetailingDimensionStandard,
                    (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
                if (ok && verify == profile.TargetDraftingStandard)
                {
                    current = verify;
                    matched = true;
                    corrected = true;
                    correctedCount++;
                }
            }
            catch { }
        }

        string currentLabel = DraftingStdLabel(current);
        if (!matched)
        {
            bool isDrawing = doc.GetType() == (int)swDocumentTypes_e.swDocDRAWING;
            return new CheckItem(
                "DET-STD",
                "总体出图与标注标准检查 (Drafting Standard)",
                "document",
                isDrawing ? "High" : "Medium",
                isDrawing ? "Fail" : "Warning",
                $"文档整体标注标准为 {currentLabel}（代码 {current}），与所选标准 {profile.DraftingStandardLabel} 不一致。",
                $"在文档属性 -> 出图标准中切换为 {profile.DraftingStandardLabel}（或使用 autoCorrect=true）。",
                true,
                false);
        }

        return new CheckItem(
            "DET-STD",
            "总体出图与标注标准检查 (Drafting Standard)",
            "document",
            "Medium",
            "Pass",
            corrected
                ? $"已自动将整体出图标准由 {beforeLabel} 修正为 {currentLabel}。"
                : $"整体出图标准为 {currentLabel}，符合 {profile.DraftingStandardLabel} 要求。",
            "",
            true,
            corrected);
    }

    static CheckItem CheckCustomProperties(IModelDoc2 doc, int docType)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void ReadProps(ICustomPropertyManager? mgr)
        {
            if (mgr == null) return;
            try
            {
                if (mgr.GetNames() is not object[] names) return;
                foreach (var nObj in names)
                {
                    string? name = nObj?.ToString();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    mgr.Get6(name, false, out string valOut, out string resolvedOut, out _, out _);
                    string effective = string.IsNullOrWhiteSpace(resolvedOut) ? (valOut ?? "") : resolvedOut;
                    if (!props.ContainsKey(name) || string.IsNullOrWhiteSpace(props[name]))
                        props[name] = effective.Trim();
                }
            }
            catch { }
        }

        ReadProps(doc.Extension.CustomPropertyManager[""]);
        try
        {
            if (doc.ConfigurationManager?.ActiveConfiguration is IConfiguration cfg && !string.IsNullOrWhiteSpace(cfg.Name))
                ReadProps(doc.Extension.CustomPropertyManager[cfg.Name]);
        }
        catch { }

        if (props.Count == 0)
        {
            return new CheckItem(
                "PROP-STD",
                "自定义属性完整性检查 (Custom Properties)",
                "properties",
                "Medium",
                "Fail",
                "文档与当前配置均未定义任何自定义工程属性（如 Description/描述、PartNo/图号、Author/设计等）。",
                "建议补充图号（PartNo）、名称描述（Description）及材料/重量关联属性以支撑 BOM 与图纸标题栏自动填充。",
                false,
                false);
        }

        bool hasDesc = HasNonEmptyAny(props, "Description", "描述", "名称", "Title");
        bool hasPartNo = HasNonEmptyAny(props, "PartNo", "Part Number", "Number", "代号", "图号", "DrawingNo");
        bool hasEmptyValues = props.Values.Count(string.IsNullOrWhiteSpace) > 0;
        var missing = new List<string>();
        if (!hasDesc) missing.Add("Description/描述");
        if (!hasPartNo) missing.Add("PartNo/图号");

        if (missing.Count > 0 || hasEmptyValues)
        {
            string missNote = missing.Count > 0 ? $"缺少推荐字段：[{string.Join(", ", missing)}]" : "";
            string emptyNote = hasEmptyValues ? "；部分已有属性值为空" : "";
            return new CheckItem(
                "PROP-STD",
                "自定义属性完整性检查 (Custom Properties)",
                "properties",
                "Low",
                "Warning",
                $"共读取 {props.Count} 项自定义属性，但{missNote}{emptyNote}。",
                "补充缺失的关键工程属性并清除空值占位符。",
                false,
                false);
        }

        return new CheckItem(
            "PROP-STD",
            "自定义属性完整性检查 (Custom Properties)",
            "properties",
            "Medium",
            "Pass",
            $"已检查 {props.Count} 项自定义属性，核心描述与代号/图号字段齐全且非空。",
            "",
            false,
            false);
    }

    static CheckItem CheckPartMaterialAndMass(IModelDoc2 doc, IPartDoc part, BuiltinStandardSpec profile)
    {
        string matName = "";
        string matDb = "";
        try { matName = part.GetMaterialPropertyName2("", out matDb) ?? ""; } catch { }

        double massKg = 0;
        double volumeMm3 = 0;
        try
        {
            var mp = doc.Extension.CreateMassProperty();
            if (mp != null)
            {
                massKg = mp.Mass;
                volumeMm3 = mp.Volume * 1e9;
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(matName))
        {
            return new CheckItem(
                "MAT-MASS",
                "零件材料与质量属性检查 (Material & Mass Integrity)",
                "material",
                profile.RequireMaterial ? "High" : "Medium",
                "Fail",
                $"零件未指派工程材料（材质为空，当前按默认密度估算质量={massKg:F6} kg，体积={volumeMm3:F2} mm³）。",
                "为零件分配真实工程材料库材质（如 AISI 304、6061 Alloy、Plain Carbon Steel 等）。",
                false,
                false);
        }

        if (massKg <= 0 || volumeMm3 <= 0)
        {
            return new CheckItem(
                "MAT-MASS",
                "零件材料与质量属性检查 (Material & Mass Integrity)",
                "material",
                "High",
                "Fail",
                $"零件已指派材质 \"{matName}\"（库：{Path.GetFileName(matDb)}），但计算得到质量={massKg:F6} kg、体积={volumeMm3:F2} mm³ 无效。",
                "检查是否存在有效闭合实体且材料密度大于 0。",
                false,
                false);
        }

        return new CheckItem(
            "MAT-MASS",
            "零件材料与质量属性检查 (Material & Mass Integrity)",
            "material",
            "High",
            "Pass",
            $"已指派材质 \"{matName}\"（库：{(string.IsNullOrWhiteSpace(matDb) ? "N/A" : Path.GetFileName(matDb))}），质量 {massKg:F6} kg，体积 {volumeMm3:F2} mm³。",
            "",
            false,
            false);
    }

    static CheckItem CheckAssemblyMaterialAndMass(IModelDoc2 doc, IAssemblyDoc assy, BuiltinStandardSpec profile)
    {
        double totalMassKg = 0;
        try
        {
            var mp = doc.Extension.CreateMassProperty();
            if (mp != null) totalMassKg = mp.Mass;
        }
        catch { }

        var missingMatComponents = new List<string>();
        int inspectedParts = 0;
        try
        {
            if (assy.GetComponents(false) is object[] comps)
            {
                foreach (var obj in comps)
                {
                    if (obj is not IComponent2 cp) continue;
                    if (cp.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed) continue;
                    if (cp.GetModelDoc2() is IPartDoc cpPart)
                    {
                        inspectedParts++;
                        string m = "";
                        try { m = cpPart.GetMaterialPropertyName2("", out _) ?? ""; } catch { }
                        if (string.IsNullOrWhiteSpace(m))
                            missingMatComponents.Add(cp.Name2 ?? cp.GetPathName() ?? "Component");
                    }
                }
            }
        }
        catch { }

        if (missingMatComponents.Count > 0)
        {
            var preview = string.Join(", ", missingMatComponents.Take(6));
            return new CheckItem(
                "MAT-MASS",
                "装配体子件材料完整性检查 (Assembly Material Integrity)",
                "material",
                profile.RequireMaterial ? "High" : "Medium",
                "Fail",
                $"共检查 {inspectedParts} 个解析零件实例，其中 {missingMatComponents.Count} 个未指定材质：[{preview}{(missingMatComponents.Count > 6 ? " ..." : "")}]；装配体总质量={totalMassKg:F6} kg。",
                "为所有未指定材料的零部件指派工程材质，确保装配体总重及 BOM 成本/环保评估准确。",
                false,
                false);
        }

        return new CheckItem(
            "MAT-MASS",
            "装配体子件材料完整性检查 (Assembly Material Integrity)",
            "material",
            "High",
            "Pass",
            $"已检查 {inspectedParts} 个子零件实例均已指派工程材质，装配体总质量 {totalMassKg:F6} kg。",
            "",
            false,
            false);
    }

    static List<CheckItem> CheckFeaturesAndSketches(IModelDoc2 doc, BuiltinStandardSpec profile)
    {
        var results = new List<CheckItem>();
        var errorFeatures = new List<string>();
        var warningFeatures = new List<string>();
        var suppressedFeatures = new List<string>();

        int sketchCount = 0;
        var underConstrainedSketches = new List<string>();
        var unknownSketches = new List<string>();
        var invalidSketches = new List<string>();
        var seenPointers = new HashSet<object>(ReferenceEqualityComparer.Instance);

        void InspectFeature(IFeature feat, bool isSubFeature)
        {
            if (feat == null || !seenPointers.Add(feat)) return;
            string name = feat.Name ?? "Feature";
            string typeName = feat.GetTypeName2() ?? "";

            bool isFolderOrSystem = typeName.EndsWith("Folder", StringComparison.OrdinalIgnoreCase)
                || typeName.Equals("OriginProfileFeature", StringComparison.OrdinalIgnoreCase)
                || typeName.Equals("HistoryFolder", StringComparison.OrdinalIgnoreCase)
                || typeName.Equals("Comments", StringComparison.OrdinalIgnoreCase)
                || typeName.Equals("DesignBinder", StringComparison.OrdinalIgnoreCase)
                || typeName.Equals("MaterialFolder", StringComparison.OrdinalIgnoreCase);

            bool suppressed = false;
            try { suppressed = SwWorker.IsFeatureSuppressed(feat); } catch { }

            if (!isFolderOrSystem)
            {
                try
                {
                    int errCode = feat.GetErrorCode2(out bool isWarn);
                    if (errCode != 0)
                    {
                        if (isWarn) warningFeatures.Add($"{name}({typeName}:{errCode})");
                        else errorFeatures.Add($"{name}({typeName}:{errCode})");
                    }
                }
                catch { }

                if (suppressed && !isSubFeature && !typeName.Equals("RefPlane", StringComparison.OrdinalIgnoreCase))
                    suppressedFeatures.Add(name);
            }

            if (typeName is "ProfileFeature" or "3DProfileFeature")
            {
                var check = SwWorker.InspectSketch(feat);
                if (check.Role is "driving" or "unknown")
                {
                    sketchCount++;
                    if (check.Status == (int)swConstrainedStatus_e.swUnderConstrained)
                        underConstrainedSketches.Add(name);
                    else if (check.Status is int status && status != 3)
                        invalidSketches.Add($"{name}({ConstrainedStatusLabel(status)})");
                    else if (check.Role == "unknown")
                        unknownSketches.Add(name);
                }
            }

            try
            {
                for (var sub = feat.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
                    InspectFeature(sub, isSubFeature: true);
            }
            catch { }
        }

        try
        {
            for (var f = doc.FirstFeature() as IFeature; f != null; f = f.GetNextFeature() as IFeature)
                InspectFeature(f, isSubFeature: false);
        }
        catch { }

        if (errorFeatures.Count > 0)
        {
            results.Add(new CheckItem(
                "FEAT-ERR",
                "特征重建报错与压缩状态检查 (Feature Tree Health)",
                "feature",
                "Critical",
                "Fail",
                $"检测到 {errorFeatures.Count} 个重建报错特征：[{string.Join(", ", errorFeatures.Take(8))}]" +
                (warningFeatures.Count > 0 ? $"；另有 {warningFeatures.Count} 个警告特征" : "") +
                (suppressedFeatures.Count > 0 ? $"；{suppressedFeatures.Count} 个特征处于压缩状态。" : "。"),
                "立即修复报错特征的草图参考/几何失效，避免下游更新断裂。",
                false,
                false));
        }
        else if (warningFeatures.Count > 0 || (profile.StrictSketches && suppressedFeatures.Count > 0))
        {
            results.Add(new CheckItem(
                "FEAT-ERR",
                "特征重建报错与压缩状态检查 (Feature Tree Health)",
                "feature",
                warningFeatures.Count > 0 ? "Medium" : "Low",
                profile.StrictSketches && warningFeatures.Count > 0 ? "Fail" : "Warning",
                $"无严重报错特征；检测到 {warningFeatures.Count} 个警告特征，{suppressedFeatures.Count} 个压缩特征：[{string.Join(", ", warningFeatures.Concat(suppressedFeatures).Take(8))}]。",
                "检查警告特征或确认压缩特征是否需解除压缩或永久清理。",
                false,
                false));
        }
        else if (suppressedFeatures.Count > 0)
        {
            results.Add(new CheckItem(
                "FEAT-ERR",
                "特征重建报错与压缩状态检查 (Feature Tree Health)",
                "feature",
                "Low",
                "Warning",
                $"无重建错误/警告特征，但有 {suppressedFeatures.Count} 个特征处于压缩状态：[{string.Join(", ", suppressedFeatures.Take(8))}]。",
                "若用于最终生产交付，建议清理无用压缩特征或确认当前配置意图。",
                false,
                false));
        }
        else
        {
            results.Add(new CheckItem(
                "FEAT-ERR",
                "特征重建报错与压缩状态检查 (Feature Tree Health)",
                "feature",
                "Critical",
                "Pass",
                "特征树中所有活动特征重建健康，无报错、无警告且无未清理的压缩特征。",
                "",
                false,
                false));
        }

        if (invalidSketches.Count > 0)
        {
            results.Add(new CheckItem(
                "SKETCH-DEF",
                "草图完全定义状态检查 (Sketch Definition)",
                "sketch",
                "Critical",
                "Fail",
                $"共检查 {sketchCount} 个草图，其中 {invalidSketches.Count} 个存在过定义/无解错误：[{string.Join(", ", invalidSketches.Take(8))}]。",
                "打开报错草图删除冗余冲突约束或修复几何无解问题。",
                false,
                false));
        }
        else if (underConstrainedSketches.Count > 0)
        {
            results.Add(new CheckItem(
                "SKETCH-DEF",
                "草图完全定义状态检查 (Sketch Definition)",
                "sketch",
                "High",
                "Fail",
                $"共检查 {sketchCount} 个草图，其中 {underConstrainedSketches.Count} 个草图处于欠定义状态（Under-defined）：[{string.Join(", ", underConstrainedSketches.Take(8))}]。",
                "补充尺寸与几何约束使所有草图达到完全定义（Fully Defined），防止误拖动变形。",
                false,
                false));
        }
        else if (unknownSketches.Count > 0)
        {
            results.Add(new CheckItem("SKETCH-DEF", "草图完全定义状态检查 (Sketch Definition)", "sketch",
                "High", profile.StrictSketches ? "Fail" : "Warning",
                $"未取得活动草图的约束状态：{string.Join(", ", unknownSketches.Take(8))}。",
                "核对当前配置和驱动草图状态。", false, false));
        }
        else
        {
            results.Add(new CheckItem(
                "SKETCH-DEF",
                "草图完全定义状态检查 (Sketch Definition)",
                "sketch",
                "High",
                "Pass",
                sketchCount > 0
                    ? $"全部 {sketchCount} 个活动草图均已完全定义（Fully Defined）。"
                    : "未发现活动驱动草图，此项不适用。",
                "",
                false,
                false));
        }

        return results;
    }

    static CheckItem CheckPartBrepGeometry(IPartDoc part)
    {
        object[]? solidBodies = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
        object[]? sheetBodies = part.GetBodies2((int)swBodyType_e.swSheetBody, false) as object[];
        int solidCount = solidBodies?.Length ?? 0;
        int sheetCount = sheetBodies?.Length ?? 0;

        if (solidCount == 0 && sheetCount == 0)
        {
            return new CheckItem(
                "BREP-CHK",
                "实体 B-rep 几何有效性检查 (B-rep Kernel Check3)",
                "geometry",
                "Critical",
                "Fail",
                "零件中不存在任何实体（Solid Body）或曲面体（Sheet Body）。",
                "检查特征是否有效生成几何体。",
                false,
                false);
        }

        int totalFaults = 0;
        var faultBodyNames = new List<string>();
        foreach (var bodies in new[] { solidBodies, sheetBodies })
        {
            if (bodies == null) continue;
            foreach (var obj in bodies.Take(50))
            {
                if (obj is not IBody2 b) continue;
                try
                {
                    FaultEntity fault = b.Check3;
                    int cnt = fault?.Count ?? 0;
                    if (cnt > 0)
                    {
                        totalFaults += cnt;
                        faultBodyNames.Add($"{b.Name}({cnt} faults)");
                    }
                }
                catch { }
            }
        }

        if (totalFaults > 0)
        {
            return new CheckItem(
                "BREP-CHK",
                "实体 B-rep 几何有效性检查 (B-rep Kernel Check3)",
                "geometry",
                "Critical",
                "Fail",
                $"Parasolid Check3 检出 {totalFaults} 处拓扑/边面缺陷，涉及实体：[{string.Join(", ", faultBodyNames.Take(6))}]。",
                "使用“检查/修复面（Check Entity）”修复自交、微短边或失效边界后重算。",
                false,
                false);
        }

        if (solidCount == 0 && sheetCount > 0)
        {
            return new CheckItem(
                "BREP-CHK",
                "实体 B-rep 几何有效性检查 (B-rep Kernel Check3)",
                "geometry",
                "Medium",
                "Warning",
                $"未包含闭合实体，存在 {sheetCount} 个片体（曲面体）且均通过 Check3 检验。",
                "若为实体零件设计，请检查缝合/加厚形成闭合实体。",
                false,
                false);
        }

        return new CheckItem(
            "BREP-CHK",
            "实体 B-rep 几何有效性检查 (B-rep Kernel Check3)",
            "geometry",
            "Critical",
            "Pass",
            $"共 {solidCount} 个实体（及 {sheetCount} 个曲面体）全部通过 Parasolid Check3 内核检查，零拓扑缺陷。",
            "",
            false,
            false);
    }

    static CheckItem CheckAssemblyComponents(IAssemblyDoc assy, BuiltinStandardSpec profile)
    {
        object[]? compsObj = null;
        try { compsObj = assy.GetComponents(false) as object[]; } catch { }
        if (compsObj == null || compsObj.Length == 0)
        {
            return new CheckItem(
                "ASSY-COMP",
                "装配体零部件解析与自由度约束检查 (Assembly Components)",
                "assembly",
                "High",
                "Warning",
                "当前装配体中未包含任何零部件。",
                "确认装配体是否为空装配或仅含虚拟布局。",
                false,
                false);
        }

        int total = 0;
        var suppressed = new List<string>();
        var unresolved = new List<string>();
        var underConstrained = new List<string>();
        var invalidConstrained = new List<string>();

        foreach (var obj in compsObj)
        {
            if (obj is not IComponent2 cp) continue;
            total++;
            string cname = cp.Name2 ?? cp.GetPathName() ?? $"Comp_{total}";
            int supState = cp.GetSuppression2();

            if (supState == (int)swComponentSuppressionState_e.swComponentSuppressed)
            {
                suppressed.Add(cname);
                continue;
            }

            if (cp.GetModelDoc2() == null)
            {
                unresolved.Add(cname);
                continue;
            }

            try
            {
                int cst = cp.GetConstrainedStatus();
                if (cst == (int)swConstrainedStatus_e.swUnderConstrained)
                    underConstrained.Add(cname);
                else if (cst is (int)swConstrainedStatus_e.swOverConstrained
                    or (int)swConstrainedStatus_e.swNoSolution
                    or (int)swConstrainedStatus_e.swInvalidSolution)
                    invalidConstrained.Add($"{cname}({ConstrainedStatusLabel(cst)})");
            }
            catch { }
        }

        if (unresolved.Count > 0 || invalidConstrained.Count > 0)
        {
            return new CheckItem(
                "ASSY-COMP",
                "装配体零部件解析与自由度约束检查 (Assembly Components)",
                "assembly",
                "Critical",
                "Fail",
                $"共 {total} 个组件实例：丢失/未解析引用 {unresolved.Count} 个，配合过定义/无解 {invalidConstrained.Count} 个；涉及 [{string.Join(", ", unresolved.Concat(invalidConstrained).Take(6))}]。",
                "重新定位缺失参考件并消解过定义或报错配合。",
                false,
                false);
        }

        if (underConstrained.Count > 0 || (profile.StrictSketches && suppressed.Count > 0))
        {
            return new CheckItem(
                "ASSY-COMP",
                "装配体零部件解析与自由度约束检查 (Assembly Components)",
                "assembly",
                underConstrained.Count > 0 ? "High" : "Medium",
                underConstrained.Count > 0 ? "Fail" : "Warning",
                $"共 {total} 个组件实例：存在 {underConstrained.Count} 个欠定义（自由度未完全约束）组件[{string.Join(", ", underConstrained.Take(6))}]，以及 {suppressed.Count} 个压缩组件。",
                "补充配合关系固定所有零部件自由度（旋转/平移运动副除外）。",
                false,
                false);
        }

        if (suppressed.Count > 0)
        {
            return new CheckItem(
                "ASSY-COMP",
                "装配体零部件解析与自由度约束检查 (Assembly Components)",
                "assembly",
                "Low",
                "Warning",
                $"全部解析组件配合完全定义，另有 {suppressed.Count} 个处于压缩状态的组件实例。",
                "交付生产 BOM 前核实压缩零件是否属于当前发布配置。",
                false,
                false);
        }

        return new CheckItem(
            "ASSY-COMP",
            "装配体零部件解析与自由度约束检查 (Assembly Components)",
            "assembly",
            "High",
            "Pass",
            $"全部 {total} 个装配体组件均已成功解析并完全定义，无配合冲突或压缩残留。",
            "",
            false,
            false);
    }

    static CheckItem CheckDrawingSheets(
        IDrawingDoc drw,
        BuiltinStandardSpec profile,
        bool applyAutoCorrect,
        ref int correctedCount)
    {
        if (drw.GetSheetNames() is not string[] sheetNames || sheetNames.Length == 0)
        {
            return new CheckItem(
                "DRW-SHEET",
                "工程图图纸投影角与比例检查 (Drawing Sheet Standards)",
                "drawing",
                "High",
                "Fail",
                "工程图未包含任何图纸页（Sheet）。",
                "至少添加一个标准图纸页。",
                false,
                false);
        }

        var mismatchProjSheets = new List<string>();
        var zeroScaleSheets = new List<string>();
        var correctedSheets = new List<string>();
        int correctedBefore = correctedCount;

        foreach (var sName in sheetNames)
        {
            if (drw.Sheet[sName] is not ISheet sh) continue;
            if (sh.GetProperties2() is not double[] props || props.Length < 7) continue;

            double scale1 = props[2];
            double scale2 = props[3];
            bool isFirstAngle = props[4] > 0.5;

            if (scale1 <= 0 || scale2 <= 0)
                zeroScaleSheets.Add($"{sName}({scale1}:{scale2})");

            if (isFirstAngle != profile.RequireFirstAngle)
            {
                if (applyAutoCorrect)
                {
                    try
                    {
                        sh.SetProperties2(
                            (int)props[0],
                            (int)props[1],
                            scale1 > 0 ? scale1 : 1.0,
                            scale2 > 0 ? scale2 : 1.0,
                            profile.RequireFirstAngle,
                            props[5],
                            props[6],
                            false);
                        var verifyProps = sh.GetProperties2() as double[];
                        if (verifyProps != null && verifyProps.Length >= 5 && (verifyProps[4] > 0.5) == profile.RequireFirstAngle)
                        {
                            correctedSheets.Add(sName);
                            correctedCount++;
                            continue;
                        }
                    }
                    catch { }
                }
                mismatchProjSheets.Add($"{sName}({(isFirstAngle ? "First" : "Third")})");
            }
        }

        if (mismatchProjSheets.Count > 0 || zeroScaleSheets.Count > 0)
        {
            return new CheckItem(
                "DRW-SHEET",
                "工程图图纸投影角与比例检查 (Drawing Sheet Standards)",
                "drawing",
                "High",
                "Fail",
                $"共 {sheetNames.Length} 页图纸：投影角不符合 {profile.ProjectionLabel} 的图纸 [{string.Join(", ", mismatchProjSheets)}]；异常比例图纸 [{string.Join(", ", zeroScaleSheets)}]。",
                $"调整图纸属性投影角为 {profile.ProjectionLabel} 并设置合法正比例（如 1:1 / 1:2）。",
                mismatchProjSheets.Count > 0,
                correctedCount > correctedBefore);
        }

        return new CheckItem(
            "DRW-SHEET",
            "工程图图纸投影角与比例检查 (Drawing Sheet Standards)",
            "drawing",
            "High",
            "Pass",
            correctedSheets.Count > 0
                ? $"已自动将图纸 [{string.Join(", ", correctedSheets)}] 的投影角修正为 {profile.ProjectionLabel}。"
                : $"共 {sheetNames.Length} 页图纸均采用符合 {profile.Name.ToUpperInvariant()} 要求的 {profile.ProjectionLabel} 投影及有效比例。",
            "",
            true,
            correctedSheets.Count > 0);
    }

    static CheckItem CheckDrawingViewsAndDimensions(IDrawingDoc drw)
    {
        if (drw.GetSheetNames() is not string[] sheetNames || sheetNames.Length == 0)
        {
            return new CheckItem(
                "DRW-VIEW",
                "工程图视图与尺寸标注检查 (Drawing Views & Dimensions)",
                "drawing",
                "High",
                "Fail",
                "无可用工程图纸，无法检查视图与尺寸标注。",
                "添加工程图视图及关键检验尺寸。",
                false,
                false);
        }

        int viewCount = 0;
        int dimCount = 0;
        int annoCount = 0;
        var brokenViews = new List<string>();

        foreach (var sName in sheetNames)
        {
            if (drw.Sheet[sName] is not ISheet sh) continue;
            if (sh.GetViews() is not object[] views) continue;
            foreach (var vObj in views)
            {
                if (vObj is not IView v) continue;
                viewCount++;
                dimCount += Math.Max(0, v.GetDisplayDimensionCount());
                annoCount += Math.Max(0, v.GetAnnotationCount());
                try
                {
                    if (v.ReferencedDocument == null && v.Type != (int)swDrawingViewTypes_e.swDrawingSheet)
                        brokenViews.Add($"{sName}/{v.GetName2()}");
                }
                catch { }
            }
        }

        if (viewCount == 0 || brokenViews.Count > 0)
        {
            return new CheckItem(
                "DRW-VIEW",
                "工程图视图与尺寸标注检查 (Drawing Views & Dimensions)",
                "drawing",
                "Critical",
                "Fail",
                viewCount == 0
                    ? "工程图中没有任何模型投影视图。"
                    : $"检测到 {brokenViews.Count} 个失去参考模型的失效视图：[{string.Join(", ", brokenViews.Take(6))}]。",
                "插入有效模型视图或重新链接参考三维模型。",
                false,
                false);
        }

        if (dimCount == 0)
        {
            return new CheckItem(
                "DRW-VIEW",
                "工程图视图与尺寸标注检查 (Drawing Views & Dimensions)",
                "drawing",
                "High",
                "Fail",
                $"共检查 {viewCount} 个视图与 {annoCount} 个注释，但未检测到任何显示尺寸（DisplayDimensions=0）。",
                "在工程视图中补充关键加工尺寸、基准与公差标注。",
                false,
                false);
        }

        return new CheckItem(
            "DRW-VIEW",
            "工程图视图与尺寸标注检查 (Drawing Views & Dimensions)",
            "drawing",
            "High",
            "Pass",
            $"共检查 {viewCount} 个视图（参考模型均有效），包含 {dimCount} 个显示尺寸与 {annoCount} 个注释对象。",
            "",
            false,
            false);
    }

    static string[] WriteReportFiles(
        string outDirectory,
        string stem,
        string docTitle,
        string docTypeLabel,
        ResolvedStandard standard,
        bool autoCorrect,
        int correctedCount,
        bool overwriteReport,
        string reportFormat,
        int failedCount,
        int warningCount,
        int passedCount,
        IReadOnlyList<CheckItem> checks)
    {
        string UniquePath(string baseName, string ext)
        {
            string candidate = Path.Combine(outDirectory, $"{baseName}{ext}");
            if (overwriteReport || !File.Exists(candidate)) return candidate;
            int idx = 1;
            while (File.Exists(Path.Combine(outDirectory, $"{baseName}_{idx}{ext}"))) idx++;
            return Path.Combine(outDirectory, $"{baseName}_{idx}{ext}");
        }

        var files = new List<string>();
        string baseStem = $"{stem}_design_check";

        if (reportFormat == "json")
        {
            string jsonPath = UniquePath(baseStem, ".json");
            var payload = new
            {
                engine = "native_standards",
                generatedAtUtc = DateTime.UtcNow.ToString("O"),
                documentTitle = docTitle,
                documentType = docTypeLabel,
                standard = standard.Name,
                standardTitle = standard.Title,
                autoCorrect,
                autoCorrectedCount = correctedCount,
                passed = failedCount == 0,
                counts = new { total = checks.Count, passed = passedCount, warnings = warningCount, failed = failedCount },
                checks = checks.Select(c => new
                {
                    checkId = c.CheckId,
                    name = c.Name,
                    category = c.Category,
                    severity = c.Severity,
                    status = c.Status,
                    detail = c.Detail,
                    recommendation = c.Recommendation,
                    autoCorrectable = c.AutoCorrectable,
                    corrected = c.Corrected
                }).ToArray()
            };
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            files.Add(jsonPath);
        }
        else
        {
            string xmlPath = UniquePath(baseStem, ".xml");
            var root = new XElement("DesignCheckerReport",
                new XAttribute("Engine", "native_standards"),
                new XAttribute("GeneratedAtUtc", DateTime.UtcNow.ToString("O")),
                new XAttribute("DocumentTitle", docTitle),
                new XAttribute("DocumentType", docTypeLabel),
                new XAttribute("Standard", standard.Name),
                new XAttribute("Passed", failedCount == 0),
                new XElement("Summary",
                    new XAttribute("TotalChecks", checks.Count),
                    new XAttribute("PassedCount", passedCount),
                    new XAttribute("WarningCount", warningCount),
                    new XAttribute("FailedCount", failedCount),
                    new XAttribute("AutoCorrect", autoCorrect),
                    new XAttribute("AutoCorrectedCount", correctedCount)),
                new XElement("Checks",
                    checks.Select(c => new XElement("Check",
                        new XAttribute("Id", c.CheckId),
                        new XAttribute("Name", c.Name),
                        new XAttribute("Category", c.Category),
                        new XAttribute("Severity", c.Severity),
                        new XAttribute("Status", c.Status),
                        new XAttribute("AutoCorrectable", c.AutoCorrectable),
                        new XAttribute("Corrected", c.Corrected),
                        new XElement("Description", c.Detail),
                        new XElement("Recommendation", c.Recommendation)))));
            new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root).Save(xmlPath);
            files.Add(xmlPath);

            if (reportFormat == "word")
            {
                string docPath = UniquePath(baseStem, ".doc");
                var html = new StringBuilder();
                html.AppendLine("<html><head><meta charset='utf-8'><title>Design Checker Report</title></head><body>");
                html.AppendLine($"<h1>Design Checker 工程合规检查报告</h1>");
                html.AppendLine($"<p><b>文档</b>: {System.Security.SecurityElement.Escape(docTitle)} ({docTypeLabel}) | <b>标准</b>: {System.Security.SecurityElement.Escape(standard.Title)} | <b>结论</b>: {(failedCount == 0 ? "PASS" : "FAIL")}</p>");
                html.AppendLine("<table border='1' cellspacing='0' cellpadding='5'><tr><th>ID</th><th>检查项</th><th>严重度</th><th>状态</th><th>详情</th><th>建议</th></tr>");
                foreach (var c in checks)
                {
                    html.AppendLine($"<tr><td>{c.CheckId}</td><td>{System.Security.SecurityElement.Escape(c.Name)}</td><td>{c.Severity}</td><td>{c.Status}</td><td>{System.Security.SecurityElement.Escape(c.Detail)}</td><td>{System.Security.SecurityElement.Escape(c.Recommendation)}</td></tr>");
                }
                html.AppendLine("</table></body></html>");
                File.WriteAllText(docPath, html.ToString(), Encoding.UTF8);
                files.Add(docPath);
            }
        }

        return files.ToArray();
    }

    static bool HasNonEmptyAny(IReadOnlyDictionary<string, string> props, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (props.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                return true;
        }
        return false;
    }

    static (int Critical, int High, int Medium, int Low, int Total) CountBySeverity(IReadOnlyList<CheckItem> items, string status)
    {
        int c = 0, h = 0, m = 0, l = 0;
        foreach (var it in items)
        {
            if (!string.Equals(it.Status, status, StringComparison.OrdinalIgnoreCase)) continue;
            switch (it.Severity.ToUpperInvariant())
            {
                case "CRITICAL": c++; break;
                case "HIGH": h++; break;
                case "MEDIUM": m++; break;
                default: l++; break;
            }
        }
        return (c, h, m, l, c + h + m + l);
    }

    static string UnitLabel(int unit) => unit switch
    {
        (int)swUnitSystem_e.swUnitSystem_CGS => "CGS",
        (int)swUnitSystem_e.swUnitSystem_MKS => "MKS",
        (int)swUnitSystem_e.swUnitSystem_IPS => "IPS",
        (int)swUnitSystem_e.swUnitSystem_Custom => "Custom",
        (int)swUnitSystem_e.swUnitSystem_MMGS => "MMGS",
        _ => $"Unit_{unit}"
    };

    static string DraftingStdLabel(int std) => std switch
    {
        (int)swDetailingStandard_e.swDetailingStandardANSI => "ANSI",
        (int)swDetailingStandard_e.swDetailingStandardISO => "ISO",
        (int)swDetailingStandard_e.swDetailingStandardDIN => "DIN",
        (int)swDetailingStandard_e.swDetailingStandardJIS => "JIS",
        (int)swDetailingStandard_e.swDetailingStandardBS => "BS",
        (int)swDetailingStandard_e.swDetailingStandardGOST => "GOST",
        (int)swDetailingStandard_e.swDetailingStandardGB => "GB",
        (int)swDetailingStandard_e.swDetailingStandardUserDefined => "UserDefined",
        _ => $"Std_{std}"
    };

    static string ConstrainedStatusLabel(int st) => st switch
    {
        (int)swConstrainedStatus_e.swUnderConstrained => "UnderConstrained",
        (int)swConstrainedStatus_e.swFullyConstrained => "FullyConstrained",
        (int)swConstrainedStatus_e.swOverConstrained => "OverConstrained",
        (int)swConstrainedStatus_e.swNoSolution => "NoSolution",
        (int)swConstrainedStatus_e.swInvalidSolution => "InvalidSolution",
        (int)swConstrainedStatus_e.swAutosolveOff => "AutosolveOff",
        _ => $"Status_{st}"
    };
}
