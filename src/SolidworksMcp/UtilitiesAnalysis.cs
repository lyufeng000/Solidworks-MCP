using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.gtswutilities;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    public object GeometryAnalysis(
        string document,
        double shortEdgeMm = 0.5,
        double smallFaceMm2 = 1.0,
        double sliverFaceMm = 0.5,
        double knifeAngleDeg = 5.0,
        string? reportPath = null,
        bool requireAddIn = false)
    {
        Need(double.IsFinite(shortEdgeMm) && shortEdgeMm > 0, "shortEdgeMm 必须为大于 0 的有限数。");
        Need(double.IsFinite(smallFaceMm2) && smallFaceMm2 > 0, "smallFaceMm2 必须为大于 0 的有限数。");
        Need(double.IsFinite(sliverFaceMm) && sliverFaceMm > 0, "sliverFaceMm 必须为大于 0 的有限数。");
        Need(double.IsFinite(knifeAngleDeg) && knifeAngleDeg is > 0 and < 90, "knifeAngleDeg 范围必须在 (0, 90) 度之间。");

        var doc = Document(document, active: false);
        Need(doc is IPartDoc, "sw_geometry_analysis 仅支持零件文档（IPartDoc）。");
        var part = (IPartDoc)doc;

        object? utilitiesReport = null;
        bool addInLoaded = false;
        string diagnostic = "未加载 SolidWorks.Interop.gtswutilities.dll。";

        if (HasUtilitiesInterop())
        {
            utilitiesReport = TryRunUtilitiesGeometryAnalysis(
                doc, document, shortEdgeMm, smallFaceMm2, sliverFaceMm, knifeAngleDeg, reportPath, requireAddIn,
                out addInLoaded, out diagnostic);
        }
        else if (requireAddIn)
        {
            throw new InvalidOperationException(diagnostic);
        }

        var brep = ScanBrepGeometryDefects(part, document, shortEdgeMm, smallFaceMm2, sliverFaceMm, knifeAngleDeg);

        return new
        {
            engine = addInLoaded && utilitiesReport != null ? "utilities_addin" : "brep_native",
            utilitiesInteropLoaded = HasUtilitiesInterop(),
            utilitiesAddInLoaded = addInLoaded,
            utilitiesDiagnostic = addInLoaded && utilitiesReport != null ? null : diagnostic,
            utilitiesCounts = utilitiesReport,
            thresholds = new
            {
                shortEdgeMm,
                smallFaceMm2,
                sliverFaceMm,
                knifeAngleDeg
            },
            bodyCount = brep.BodyCount,
            totalFaces = brep.TotalFaces,
            totalEdges = brep.TotalEdges,
            totalVertices = brep.TotalVertices,
            hasDefects = brep.TotalDefectCount > 0,
            totalDefectCount = brep.TotalDefectCount,
            counts = new
            {
                shortEdges = brep.ShortEdges.Count,
                smallFaces = brep.SmallFaces.Count,
                sliverFaces = brep.SliverFaces.Count,
                knifeEdges = brep.KnifeEdges.Count,
                knifeVertices = brep.KnifeVertices.Count,
                kernelFaults = brep.KernelFaults.Count
            },
            shortEdgeHandles = brep.ShortEdges.Select(x => x.Handle).ToArray(),
            smallFaceHandles = brep.SmallFaces.Select(x => x.Handle).ToArray(),
            sliverFaceHandles = brep.SliverFaces.Select(x => x.Handle).ToArray(),
            knifeEdgeHandles = brep.KnifeEdges.Select(x => x.Handle).ToArray(),
            knifeVertexHandles = brep.KnifeVertices.Select(x => x.Handle).ToArray(),
            shortEdges = brep.ShortEdges,
            smallFaces = brep.SmallFaces,
            sliverFaces = brep.SliverFaces,
            knifeEdges = brep.KnifeEdges,
            knifeVertices = brep.KnifeVertices,
            kernelFaults = brep.KernelFaults
        };
    }

    public object ThicknessAnalysis(
        string document,
        double targetThicknessMm,
        string mode = "thin",
        double? thickLimitMm = null,
        string resolution = "medium",
        string? bodyHandle = null,
        string? reportPath = null,
        bool requireAddIn = false)
    {
        Need(double.IsFinite(targetThicknessMm) && targetThicknessMm > 0, "targetThicknessMm 必须为大于 0 的有限数。");
        string normMode = string.IsNullOrWhiteSpace(mode) ? "thin" : mode.Trim().ToLowerInvariant();
        Need(normMode is "thin" or "thick" or "both", "mode 必须为 thin、thick 或 both。");
        double effectiveThickLimitMm = thickLimitMm ?? (targetThicknessMm * 1.5);
        Need(double.IsFinite(effectiveThickLimitMm) && effectiveThickLimitMm > 0, "thickLimitMm 必须为大于 0 的有限数。");
        if (normMode is "thick" or "both")
            Need(effectiveThickLimitMm >= targetThicknessMm, "thickLimitMm 必须大于或等于 targetThicknessMm。");

        string normRes = string.IsNullOrWhiteSpace(resolution) ? "medium" : resolution.Trim().ToLowerInvariant();
        Need(normRes is "low" or "medium" or "high", "resolution 必须为 low、medium 或 high。");

        var doc = Document(document, active: false);
        Need(doc is IPartDoc, "sw_thickness_analysis 仅支持零件文档（IPartDoc）。");
        var part = (IPartDoc)doc;

        IBody2[] targetBodies;
        if (!string.IsNullOrWhiteSpace(bodyHandle))
        {
            var resolved = Required<IBody2>(LocalEntity(document, bodyHandle!), "实体句柄");
            Need(resolved.GetType() == (int)swBodyType_e.swSolidBody, "bodyHandle 必须是实体（SolidBody）。");
            targetBodies = [resolved];
        }
        else
        {
            targetBodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
            Need(targetBodies.Length > 0, "零件中没有可分析的实体（SolidBody）。");
        }

        object? utilitiesResult = null;
        string nativeStatus = "unavailable";
        bool addInLoaded = false;
        string diagnostic = "未加载 SolidWorks.Interop.gtswutilities.dll。";

        if (HasUtilitiesInterop())
        {
            utilitiesResult = TryRunUtilitiesThicknessAnalysis(
                doc, document, targetBodies, targetThicknessMm, effectiveThickLimitMm, normMode, normRes, reportPath, requireAddIn,
                out addInLoaded, out diagnostic, out nativeStatus);
        }
        else if (requireAddIn)
        {
            throw new InvalidOperationException(diagnostic);
        }

        var rayResult = RunRayCastThicknessAnalysis(doc, document, targetBodies, targetThicknessMm, effectiveThickLimitMm, normMode, normRes);

        return new
        {
            engine = nativeStatus is "verified" or "recovered" ? "utilities_addin" : "brep_native",
            nativeStatus,
            utilitiesInteropLoaded = HasUtilitiesInterop(),
            utilitiesAddInLoaded = addInLoaded,
            utilitiesDiagnostic = string.IsNullOrEmpty(diagnostic) ? null : diagnostic,
            mode = normMode,
            resolution = normRes,
            targetThicknessMm,
            thickLimitMm = effectiveThickLimitMm,
            bodyCount = targetBodies.Length,
            bodyHandles = targetBodies.Select(b => Ref(b, document)).ToArray(),
            totalSurfaceAreaMm2 = rayResult.TotalSurfaceAreaMm2,
            analyzedRayCount = rayResult.TotalRays,
            hitRayCount = rayResult.HitRays,
            minThicknessMm = rayResult.MinThicknessMm,
            maxThicknessMm = rayResult.MaxThicknessMm,
            avgWeightedThicknessMm = rayResult.AvgWeightedThicknessMm,
            maxDeviationFromTargetMm = rayResult.MaxDeviationFromTargetMm,
            criticalFaceCount = rayResult.CriticalFaceHandles.Length,
            criticalSurfaceAreaMm2 = rayResult.CriticalSurfaceAreaMm2,
            criticalFaceHandles = rayResult.CriticalFaceHandles,
            criticalFeatureNames = rayResult.CriticalFeatureNames,
            thinWallRisk = rayResult.ThinWallRisk,
            thickWallRisk = rayResult.ThickWallRisk,
            intervals = rayResult.Intervals,
            faces = rayResult.FaceSummaries,
            utilitiesReport = utilitiesResult
        };
    }

    public object CompareDocuments(
        string document1,
        string document2,
        string? reportDir = null,
        double toleranceMm3 = 1e-3,
        bool requireAddIn = false)
    {
        Need(double.IsFinite(toleranceMm3) && toleranceMm3 >= 0, "toleranceMm3 必须为非负有限数。");
        var doc1 = Document(document1, active: false);
        var doc2 = Document(document2, active: false);
        Need(doc1 is IPartDoc && doc2 is IPartDoc, "sw_compare_documents 要求 document1 与 document2 均为已打开的零件文档（IPartDoc）。");
        Need(!Same(doc1, doc2), "document1 与 document2 指向同一个打开文档；请提供两个不同的零件文档进行对比。");

        object? utilitiesCompare = null;
        bool nativePassed = false;
        bool addInLoaded = false;
        string diagnostic = "未加载 SolidWorks.Interop.gtswutilities.dll。";

        if (HasUtilitiesInterop())
        {
            utilitiesCompare = TryRunUtilitiesCompare(
                doc1, doc2, reportDir, requireAddIn,
                out addInLoaded, out diagnostic, out nativePassed);
        }
        else if (requireAddIn)
        {
            throw new InvalidOperationException(diagnostic);
        }

        var featDiff = ComparePartFeatures(doc1, document1, doc2, document2);
        var geomDiff = ComparePartSolidGeometry((IPartDoc)doc1, (IPartDoc)doc2, toleranceMm3);

        return new
        {
            engine = nativePassed ? "utilities_addin" : "brep_native",
            utilitiesInteropLoaded = HasUtilitiesInterop(),
            utilitiesAddInLoaded = addInLoaded,
            utilitiesDiagnostic = nativePassed ? null : diagnostic,
            document1 = new { handle = document1, title = doc1.GetTitle(), path = doc1.GetPathName() },
            document2 = new { handle = document2, title = doc2.GetTitle(), path = doc2.GetPathName() },
            identicalFeatures = featDiff.Identical,
            identicalGeometry = geomDiff.Identical,
            features = featDiff,
            geometry = geomDiff,
            utilitiesReport = utilitiesCompare
        };
    }

    bool HasUtilitiesInterop() => catalog.Interfaces.ContainsKey("IUtilities");

    const string FallbackUtilitiesClsid = "{F80FA0F1-B13D-11D4-944A-000629992CFE}";

    static string ResolveUtilitiesClsid() =>
        SwCompatibility.RegisteredClass("Utilities.UtilitiesApp")?.ToUpperInvariant()
        ?? FallbackUtilitiesClsid;

    [MethodImpl(MethodImplOptions.NoInlining)]
    IUtilities? TryGetOrLoadUtilitiesAddIn(out string? loadedDllPath, out string diagnostic)
    {
        loadedDllPath = null;
        try
        {
            if (App.GetAddInObject("Utilities.UtilitiesApp") is IUtilities existing)
            {
                diagnostic = "已连接 SOLIDWORKS Utilities 插件。";
                return existing;
            }
        }
        catch { }

        string swDir = InspGeo.ResolveSwInstallDirectory();
        string expectedDll = Path.Combine(swDir, "sldutils", "SwLoaderSw.dll");
        string[] candidates =
        [
            expectedDll,
            Path.Combine(swDir, "sldutils", "gtswutilities.dll"),
            Path.Combine(swDir, "gtswutilities.dll")
        ];

        string? foundDll = candidates.FirstOrDefault(File.Exists);
        if (foundDll == null)
        {
            diagnostic = $"本机未安装 SOLIDWORKS Utilities 运行时组件（缺少 {expectedDll}，MSI 特性 SolidWorksUtilities 未勾选）；已自动启用基于 SOLIDWORKS 原生 B-rep 内核的精确分析引擎。";
            return null;
        }

        loadedDllPath = foundDll;
        int loadErr = LoadOptionalAddIn(ResolveUtilitiesClsid(), foundDll);
        if (loadErr is not (0 or 2))
        {
            diagnostic = $"尝试加载 SOLIDWORKS Utilities 插件失败（DLL={foundDll}, LoadAddIn 返回码={loadErr}）；已启用原生 B-rep 引擎。";
            return null;
        }

        try
        {
            if (App.GetAddInObject("Utilities.UtilitiesApp") is IUtilities loaded)
            {
                diagnostic = "已通过 LoadAddIn 加载 SOLIDWORKS Utilities 插件。";
                return loaded;
            }
        }
        catch (Exception ex)
        {
            diagnostic = $"加载 {foundDll} 后调用 GetAddInObject(\"Utilities.UtilitiesApp\") 异常：{ex.Message}；已启用原生 B-rep 引擎。";
            return null;
        }

        diagnostic = $"加载 {foundDll} 后 GetAddInObject(\"Utilities.UtilitiesApp\") 返回空；已启用原生 B-rep 引擎。";
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? TryRunUtilitiesGeometryAnalysis(
        IModelDoc2 doc,
        string documentId,
        double shortEdgeMm,
        double smallFaceMm2,
        double sliverFaceMm,
        double knifeAngleDeg,
        string? reportPath,
        bool requireAddIn,
        out bool addInLoaded,
        out string diagnostic)
    {
        var util = TryGetOrLoadUtilitiesAddIn(out string? dllPath, out diagnostic);
        if (util == null)
        {
            addInLoaded = false;
            if (requireAddIn) throw new InvalidOperationException(diagnostic);
            return null;
        }

        addInLoaded = true;
        string? prevActiveTitle = (App.ActiveDoc as IModelDoc2)?.GetTitle();
        bool switchedActive = false;
        if (!Same(doc, App.ActiveDoc))
        {
            Activate(documentId);
            switchedActive = true;
        }

        int toolErr = 0;
        var ga = util.GetToolInterface((int)gtSwTools_e.gtSwToolGeomCheck, out toolErr) as IGeometryAnalysis
            ?? util.GeometryAnalysis;
        if (ga == null)
        {
            diagnostic = $"获取 IGeometryAnalysis 失败（gtError={toolErr}）；已回退原生 B-rep 几何分析引擎。";
            if (switchedActive && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
            }
            if (requireAddIn) throw new InvalidOperationException(diagnostic);
            return null;
        }

        int initErr = ga.Init();
        if (initErr != 0)
        {
            diagnostic = $"SOLIDWORKS Utilities IGeometryAnalysis.Init() 初始化失败（返回码={initErr}）；已回退原生 B-rep 几何分析引擎。";
            if (switchedActive && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
            }
            if (requireAddIn) throw new InvalidOperationException(diagnostic);
            return null;
        }

        try
        {
            int shortEdges = ga.GetShortEdgesCount(shortEdgeMm / 1000.0, out int eShort);
            int smallFaces = ga.GetSmallFacesCount(Math.Sqrt(smallFaceMm2) / 1000.0, out int eSmall);
            int sliverFaces = ga.GetSliverFacesCount(sliverFaceMm / 1000.0, out int eSliver);
            int knifeEdges = ga.GetKnifeEdgesCount(knifeAngleDeg, out int eKnifeE);
            int knifeVertices = ga.GetKnifeVerticesCount(knifeAngleDeg, out int eKnifeV);
            int discontEdges = ga.GetDiscontinuousEdgesCount(out int eDiscE);
            int discontFaces = ga.GetDiscontinuousFacesCount(out int eDiscF);

            int? reportStatus = null;
            string? savedReport = null;
            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                savedReport = Absolute(reportPath!);
                Directory.CreateDirectory(Path.GetDirectoryName(savedReport)!);
                reportStatus = ga.SaveReport2(savedReport, false, true);
            }

            return new
            {
                dllPath,
                initStatus = initErr,
                shortEdges,
                smallFaces,
                sliverFaces,
                knifeEdges,
                knifeVertices,
                discontinuousEdges = discontEdges,
                discontinuousFaces = discontFaces,
                errorCodes = new { eShort, eSmall, eSliver, eKnifeE, eKnifeV, eDiscE, eDiscF },
                savedReport,
                reportStatus
            };
        }
        finally
        {
            try { ga.Close(); } catch { }
            if (switchedActive && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? TryRunUtilitiesThicknessAnalysis(
        IModelDoc2 doc,
        string documentId,
        IBody2[] targetBodies,
        double targetThicknessMm,
        double thickLimitMm,
        string mode,
        string resolution,
        string? reportPath,
        bool requireAddIn,
        out bool addInLoaded,
        out string diagnostic,
        out string nativeStatus)
    {
        nativeStatus = "unavailable";
        var util = TryGetOrLoadUtilitiesAddIn(out string? dllPath, out diagnostic);
        addInLoaded = util != null;
        if (util == null)
        {
            if (requireAddIn) throw new InvalidOperationException(diagnostic);
            return null;
        }

        string? root = string.IsNullOrWhiteSpace(reportPath) ? null : Absolute(reportPath!);
        int resCode = resolution switch
        {
            "low" => (int)gttckResolutionOptions_e.gttckLowResolution,
            "high" => (int)gttckResolutionOptions_e.gttckHighResolution,
            _ => (int)gttckResolutionOptions_e.gttckMediumResolution
        };
        string? prevActiveTitle = (App.ActiveDoc as IModelDoc2)?.GetTitle();
        bool switchedActive = !Same(doc, App.ActiveDoc);
        if (switchedActive) Activate(documentId);
        try
        {
            WallReport RunBodyMode(IBody2 body, string kind, string? bodyRoot) => WallReport.Run(kind, dllPath, (report, attempt) =>
            {
                string? path = bodyRoot == null ? null : mode == "both" ? Path.Combine(bodyRoot, kind) : bodyRoot;
                RunWallAttempt(util, body, targetThicknessMm, thickLimitMm, resCode, path, report, attempt);
            });

            if (targetBodies.Length == 1)
            {
                var singleBody = targetBodies[0];
                var reports = mode == "both"
                    ? new[] { RunBodyMode(singleBody, "thin", root), RunBodyMode(singleBody, "thick", root) }
                    : new[] { RunBodyMode(singleBody, mode, root) };
                var summary = WallReport.Finish(requireAddIn, reports);
                nativeStatus = summary.Status;
                diagnostic = summary.Diagnostic;
                return summary.Report;
            }

            // 多实体零件：逐实体执行原生壁厚分析并汇总结果
            var allReports = new List<WallReport>();
            var perBodyEntries = new List<object>(targetBodies.Length);
            var perBodyDiagnostics = new List<string>();
            for (int bIdx = 0; bIdx < targetBodies.Length; bIdx++)
            {
                var body = targetBodies[bIdx];
                string? bodyRoot = root == null ? null : Path.Combine(root, $"body_{bIdx + 1}");
                var bodyReports = mode == "both"
                    ? new[] { RunBodyMode(body, "thin", bodyRoot), RunBodyMode(body, "thick", bodyRoot) }
                    : new[] { RunBodyMode(body, mode, bodyRoot) };
                allReports.AddRange(bodyReports);

                bool bPassed = bodyReports.All(r => r.Passed);
                string bStatus = !bPassed ? "unverified" : bodyReports.Any(r => r.Attempts.Count > 1) ? "recovered" : "verified";
                bool bExhausted = bodyReports.Any(r => r.RetryExhausted);
                object bPayload = bodyReports.Length == 1 ? bodyReports[0] :
                    new { passed = bPassed, status = bStatus, retryExhausted = bExhausted, thin = bodyReports[0], thick = bodyReports[1] };

                string bodyLabel = string.IsNullOrWhiteSpace(body.Name) ? $"Body_{bIdx + 1}" : body.Name;
                if (!bPassed || bodyReports.Any(r => r.Attempts.Count > 1))
                {
                    perBodyDiagnostics.Add($"{bodyLabel}({string.Join(" | ", bodyReports.Where(r => !r.Passed || r.Attempts.Count > 1).Select(r => $"{r.Mode}: {(r.Passed ? r.Attempts[0] : r.Attempts[^1]).Describe()}"))})");
                }
                perBodyEntries.Add(new
                {
                    bodyIndex = bIdx + 1,
                    bodyName = bodyLabel,
                    bodyHandle = Ref(body, documentId),
                    passed = bPassed,
                    status = bStatus,
                    retryExhausted = bExhausted,
                    report = bPayload
                });
            }

            bool allPassed = allReports.All(r => r.Passed);
            var exhaustedReports = allReports.Where(r => r.RetryExhausted).ToArray();
            nativeStatus = !allPassed ? "unverified" : allReports.Any(r => r.Attempts.Count > 1) ? "recovered" : "verified";

            var primaryModeReports = mode == "both"
                ? allReports.Where(r => r.Mode == "thin" && r.Passed).ToArray()
                : allReports.Where(r => r.Passed).ToArray();

            object aggregated = new
            {
                passed = allPassed,
                status = nativeStatus,
                retryExhausted = exhaustedReports.Length > 0,
                bodyCount = targetBodies.Length,
                totalSurfaceAreaMm2 = primaryModeReports.Length > 0 && primaryModeReports.All(r => r.TotalSurfaceAreaMm2.HasValue)
                    ? (double?)Math.Round(primaryModeReports.Sum(r => r.TotalSurfaceAreaMm2!.Value), 6) : null,
                criticalSurfaceAreaMm2 = primaryModeReports.Length > 0 && primaryModeReports.All(r => r.CriticalSurfaceAreaMm2.HasValue)
                    ? (double?)Math.Round(primaryModeReports.Sum(r => r.CriticalSurfaceAreaMm2!.Value), 6) : null,
                minThicknessMm = primaryModeReports.Any(r => r.MinThicknessMm.HasValue)
                    ? (double?)primaryModeReports.Where(r => r.MinThicknessMm.HasValue).Min(r => r.MinThicknessMm!.Value) : null,
                maxThicknessMm = primaryModeReports.Any(r => r.MaxThicknessMm.HasValue)
                    ? (double?)primaryModeReports.Where(r => r.MaxThicknessMm.HasValue).Max(r => r.MaxThicknessMm!.Value) : null,
                criticalFaceCount = primaryModeReports.Length > 0 && primaryModeReports.All(r => r.CriticalFaceCount.HasValue)
                    ? (int?)primaryModeReports.Sum(r => r.CriticalFaceCount!.Value) : null,
                criticalFeatureNames = primaryModeReports.SelectMany(r => r.CriticalFeatureNames).Distinct(StringComparer.Ordinal).OrderBy(n => n).ToArray(),
                bodies = perBodyEntries.ToArray()
            };

            if (nativeStatus == "verified")
            {
                diagnostic = "";
                return aggregated;
            }

            diagnostic = (allPassed ? "多实体原生壁厚检查重试通过。" : "多实体原生壁厚检查失败。")
                + string.Join(" ; ", perBodyDiagnostics);
            if (!allPassed && (requireAddIn || exhaustedReports.Length > 0))
                throw new UtilitiesException(diagnostic, aggregated);
            return aggregated;
        }
        finally
        {
            if (switchedActive && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
            }
        }
    }

    static void RunWallAttempt(IUtilities util, IBody2 body, double targetMm, double limitMm, int resolution,
        string? requested, WallReport report, WallAttempt attempt)
    {
        IThicknessAnalysis? ta = null;
        DirectoryInfo? scratch = null;
        try
        {
            ta = util.GetToolInterface((int)gtSwTools_e.gtSWThickChk, out int toolErr) as IThicknessAnalysis;
            attempt.ToolStatus = toolErr;
            if (toolErr != 0) return;
            ta ??= util.ThicknessAnalysis;
            if (ta == null) { attempt.Error = "无法取得 IThicknessAnalysis。"; return; }
            attempt.InitStatus = ta.Init();
            if (attempt.InitStatus != 0) return;
            attempt.BodyStatus = ta.SetThicknessAnalysisBody((Body2)body);
            if (attempt.BodyStatus != 0) return;

            // SW 2025 can return gtErrIncorrectReportPath even with gtResultNoUI.
            // Supply a private destination for thin mode and discard it after Close.
            string path = "";
            if (requested != null) path = UtilitiesFiles.Fresh(requested);
            else if (report.Mode == "thin")
            {
                scratch = Directory.CreateTempSubdirectory("sw-thickness-");
                path = Path.Combine(scratch.FullName, "report");
            }
            int option = (int)(path.Length > 0 ? gtResultOptions_e.gtResultSaveReport : gtResultOptions_e.gtResultNoUI);
            attempt.RunStatus = report.Mode == "thick"
                ? ta.RunThickAnalysis2(targetMm / 1000, limitMm / 1000, false, resolution, option, path, false, false, false)
                : ta.RunThinAnalysis2(targetMm / 1000, resolution, option, path, false, false, false);

            if (path.Length > 0)
            {
                string? entry = UtilitiesFiles.Entry(path);
                if (entry == null) attempt.DataError = "本次未生成有效的原生报告入口。";
                if (requested != null && entry != null)
                {
                    report.SavedReport = path;
                    attempt.ReportEntry = entry;
                }
            }
            if (attempt.RunStatus is 0 or 12015) ReadWallResults(ta, report, attempt);
        }
        catch (InvalidDataException ex)
        {
            attempt.DataError = ex.Message;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            attempt.Error = ex.Message;
        }
        finally
        {
            if (ta != null && attempt.InitStatus == 0)
            {
                try { attempt.CloseStatus = ta.Close(); }
                catch (COMException ex) { attempt.Error += $" Close: {ex.Message}"; }
            }
            if (scratch != null)
            {
                try { scratch.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { attempt.Error += $" 临时报告清理失败: {ex.Message}"; }
            }
        }
    }

    static void ReadWallResults(IThicknessAnalysis ta, WallReport report, WallAttempt attempt)
    {
        double? Read(string name, double value, int status)
        {
            attempt.CheckRead(name, status);
            if (status != 0) return null;
            if (!double.IsFinite(value)) throw new InvalidDataException($"{name} 返回非有限数值。");
            return InspGeo.CleanDouble(value);
        }

        report.TotalSurfaceAreaMm2 = Read(nameof(ta.GetTotalSurfaceAreaAnalyzed), ta.GetTotalSurfaceAreaAnalyzed(out int err) * 1e6, err);
        report.CriticalSurfaceAreaMm2 = Read(nameof(ta.GetCriticalSurfaceArea), ta.GetCriticalSurfaceArea(out err) * 1e6, err);
        report.MaxDeviationFromTargetMm = Read(nameof(ta.GetMaxDeviationfromTargetThickness), ta.GetMaxDeviationfromTargetThickness(out err) * 1000, err);
        report.AvgWeightedCriticalThicknessMm = Read(nameof(ta.GetAvgWeightedTckOnCritArea), ta.GetAvgWeightedTckOnCritArea(out err) * 1000, err);
        report.AvgWeightedThicknessMm = Read(nameof(ta.GetAvgWeightedTckOnAnalArea), ta.GetAvgWeightedTckOnAnalArea(out err) * 1000, err);
        report.MinThicknessMm = Read(nameof(ta.GetMinTckOnAnalArea), ta.GetMinTckOnAnalArea(out err) * 1000, err);
        report.MaxThicknessMm = Read(nameof(ta.GetMaxTckOnAnalArea), ta.GetMaxTckOnAnalArea(out err) * 1000, err);
        int faces = ta.GetNumCriticalFaces(out err);
        attempt.CheckRead(nameof(ta.GetNumCriticalFaces), err);
        if (err == 0) report.CriticalFaceCount = faces;
        int features = ta.GetNumCriticalFeatures(out err);
        attempt.CheckRead(nameof(ta.GetNumCriticalFeatures), err);
        if (err == 0) report.CriticalFeatureCount = features;
        var names = ta.GetCriticalFeatureNames(out err);
        attempt.CheckRead(nameof(ta.GetCriticalFeatureNames), err);
        if (err == 0) report.CriticalFeatureNames = Items(names).OfType<string>().ToArray();
        int count = ta.GetIntervalCount(out err);
        attempt.CheckRead(nameof(ta.GetIntervalCount), err);
        if (err != 0) return;
        if (count < 0) throw new InvalidDataException("原生壁厚分析返回的分段数无效。");
        for (int r = 1; r <= count; r++)
        {
            int st = ta.GetAnalysisDetails(r, out double min, out double max, out int n, out double area, out double pct);
            attempt.CheckRead($"GetAnalysisDetails[{r}]", st);
            if (st != 0) continue;
            if (!double.IsFinite(min * 1000) || !double.IsFinite(max * 1000) || !double.IsFinite(area * 1e6) || !double.IsFinite(pct))
                throw new InvalidDataException("原生壁厚区间包含非有限数值。");
            if (min > max || n < 0 || area < 0 || pct < 0 || pct > 100.000001)
                throw new InvalidDataException("原生壁厚区间的范围、计数或面积无效。");
            report.Intervals.Add(new { index = r, minThicknessMm = min * 1000, maxThicknessMm = max * 1000,
                faceCount = n, areaMm2 = area * 1e6, percentArea = pct });
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object? TryRunUtilitiesCompare(
        IModelDoc2 doc1,
        IModelDoc2 doc2,
        string? reportDir,
        bool requireAddIn,
        out bool addInLoaded,
        out string diagnostic,
        out bool nativePassed)
    {
        nativePassed = false;
        var util = TryGetOrLoadUtilitiesAddIn(out string? dllPath, out diagnostic);
        if (util == null)
        {
            addInLoaded = false;
            if (requireAddIn) throw new InvalidOperationException(diagnostic);
            return null;
        }

        string path1 = doc1.GetPathName() ?? "";
        string path2 = doc2.GetPathName() ?? "";
        if (string.IsNullOrWhiteSpace(path1) || string.IsNullOrWhiteSpace(path2) || !File.Exists(path1) || !File.Exists(path2))
        {
            addInLoaded = true;
            diagnostic = "原生对比需要两个已保存的文档。";
            if (requireAddIn) throw new InvalidOperationException(diagnostic);
            return new
            {
                dllPath,
                skippedFileCompare = true,
                note = "Utilities ICompareGeometry/ICompareFeature 需要磁盘已保存路径；当前存在内存未保存文档，已由 B-rep 与特征树直接完成对比。"
            };
        }

        addInLoaded = true;
        string cfg1 = (doc1.ConfigurationManager?.ActiveConfiguration as IConfiguration)?.Name ?? "Default";
        string cfg2 = (doc2.ConfigurationManager?.ActiveConfiguration as IConfiguration)?.Name ?? "Default";

        string outDir;
        if (!string.IsNullOrWhiteSpace(reportDir))
        {
            outDir = Absolute(reportDir!);
            Directory.CreateDirectory(outDir);
        }
        else
        {
            string? envTemp = System.Environment.GetEnvironmentVariable("SW_TEMP_DIR");
            string baseTemp = !string.IsNullOrWhiteSpace(envTemp) ? Path.GetFullPath(envTemp.Trim()) : Path.GetTempPath();
            outDir = Path.Combine(baseTemp, "swmcp-compare", Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(outDir);
        }

        string featReport = UtilitiesFiles.Fresh(Path.Combine(outDir, "feature_compare.htm"));
        string geomReport = UtilitiesFiles.Fresh(Path.Combine(outDir, "geometry_compare.htm"));

        int featStatus = -1, geomStatus = -1, volDiffStatus = -1, faceDiffStatus = -1;
        var cf = util.GetToolInterface((int)gtSwTools_e.gtSwToolFeatDiff, out _) as ICompareFeature ?? util.CompareFeature;
        if (cf != null)
        {
            try
            {
                featStatus = cf.CompareFeatures2(path1, cfg1, path2, cfg2, (int)gtResultOptions_e.gtResultSaveReport, featReport, false, false);
            }
            finally { try { cf.Close(); } catch { } }
        }

        var cg = util.GetToolInterface((int)gtSwTools_e.gtSwToolGeomDiff, out _) as ICompareGeometry ?? util.CompareGeometry;
        if (cg != null)
        {
            try
            {
                geomStatus = cg.CompareGeometry3(
                    path1, cfg1, path2, cfg2,
                    (int)gtGdfOperationOption_e.gtGdfFaceAndVolumeCompare,
                    (int)gtResultOptions_e.gtResultSaveReport,
                    geomReport, false, false,
                    ref volDiffStatus, ref faceDiffStatus);
            }
            finally { try { cg.Close(); } catch { } }
        }

        var result = new
        {
            dllPath,
            featureCompareStatus = featStatus,
            geometryCompareStatus = geomStatus,
            volumeDiffStatus = volDiffStatus,
            volumeDiffStatusName = Enum.GetName(typeof(gtVolDiffStatusOptionType_e), volDiffStatus),
            faceDiffStatus,
            featureReportPath = UtilitiesFiles.Entry(featReport),
            geometryReportPath = UtilitiesFiles.Entry(geomReport)
        };
        nativePassed = featStatus == 0 && geomStatus == 0 && volDiffStatus == 0 && faceDiffStatus == 0
            && result.featureReportPath != null && result.geometryReportPath != null;
        if (!nativePassed)
        {
            diagnostic = $"原生对比状态或报告异常。feature={featStatus}, geometry={geomStatus}, volume={volDiffStatus}, face={faceDiffStatus}";
            if (requireAddIn) throw new UtilitiesException(diagnostic, result);
        }
        return result;
    }

    // ======================== B-rep Native Geometry Defect Analysis ========================

    internal sealed record ShortEdgeInfo(string Handle, double LengthMm, string CurveType, double[]? StartMm, double[]? EndMm);
    internal sealed record SmallFaceInfo(string Handle, double AreaMm2, string SurfaceType);
    internal sealed record SliverFaceInfo(string Handle, double AreaMm2, double EstimatedWidthMm, double EstimatedLengthMm, double AspectRatio, string SurfaceType);
    internal sealed record KnifeEdgeInfo(string Handle, double DihedralAngleDeg, double LengthMm, string Face1Handle, string Face2Handle);
    internal sealed record KnifeVertexInfo(string Handle, double MinCornerAngleDeg, double[]? PointMm);
    internal sealed record KernelFaultInfo(string BodyHandle, int ErrorCode, string? EntityHandle);

    internal sealed record BrepDefectScanResult(
        int BodyCount,
        int TotalFaces,
        int TotalEdges,
        int TotalVertices,
        int TotalDefectCount,
        List<ShortEdgeInfo> ShortEdges,
        List<SmallFaceInfo> SmallFaces,
        List<SliverFaceInfo> SliverFaces,
        List<KnifeEdgeInfo> KnifeEdges,
        List<KnifeVertexInfo> KnifeVertices,
        List<KernelFaultInfo> KernelFaults);

    BrepDefectScanResult ScanBrepGeometryDefects(
        IPartDoc part,
        string document,
        double shortEdgeMm,
        double smallFaceMm2,
        double sliverFaceMm,
        double knifeAngleDeg)
    {
        var bodies = Items(part.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
        if (bodies.Length == 0)
            bodies = Items(part.GetBodies2((int)swBodyType_e.swSheetBody, false)).Cast<IBody2>().ToArray();
        Need(bodies.Length > 0, "零件中没有实体或片体可供几何缺陷检查。");

        var shortEdges = new List<ShortEdgeInfo>();
        var smallFaces = new List<SmallFaceInfo>();
        var sliverFaces = new List<SliverFaceInfo>();
        var knifeEdges = new List<KnifeEdgeInfo>();
        var knifeVertices = new List<KnifeVertexInfo>();
        var kernelFaults = new List<KernelFaultInfo>();

        var seenFaces = new HashSet<string>(StringComparer.Ordinal);
        var seenEdges = new HashSet<string>(StringComparer.Ordinal);
        var seenVertices = new HashSet<string>(StringComparer.Ordinal);
        var edgeLengthCacheMm = new Dictionary<string, double>(StringComparer.Ordinal);
        var vertexMinAngle = new Dictionary<string, (IVertex Vertex, double AngleDeg)>(StringComparer.Ordinal);

        double MeasureEdgeLengthMm(IEdge edge, string edgeHandle)
        {
            if (edgeLengthCacheMm.TryGetValue(edgeHandle, out double cached))
                return cached;

            double lenMm = 0;
            try
            {
                var curve = edge.GetCurve() as ICurve;
                var cp = edge.GetCurveParams3() as ICurveParamData;
                if (curve != null && cp != null)
                {
                    double uMin = Math.Min(cp.UMinValue, cp.UMaxValue);
                    double uMax = Math.Max(cp.UMinValue, cp.UMaxValue);
                    double rawM = curve.GetLength3(uMin, uMax);
                    if (double.IsFinite(rawM) && rawM >= 0)
                        lenMm = rawM * 1000.0;
                }
            }
            catch { }

            if (lenMm <= 0)
            {
                var s = Point(edge.GetStartVertex());
                var e = Point(edge.GetEndVertex());
                if (s != null && e != null)
                {
                    double dx = e[0] - s[0], dy = e[1] - s[1], dz = e[2] - s[2];
                    lenMm = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                }
            }

            edgeLengthCacheMm[edgeHandle] = lenMm;
            return lenMm;
        }

        foreach (var body in bodies)
        {
            string bodyHandle = Ref(body, document);
            try
            {
                if (body.Check3 is IFaultEntity fault && fault.Count > 0)
                {
                    for (int i = 0; i < fault.Count; i++)
                    {
                        var ent = fault.Entity2[i];
                        int code = fault.ErrorCode[i];
                        kernelFaults.Add(new KernelFaultInfo(bodyHandle, code, ent != null && Marshal.IsComObject(ent) ? Ref(ent, document) : null));
                    }
                }
            }
            catch { }

            foreach (IVertex vtx in Items(body.GetVertices()).OfType<IVertex>())
                seenVertices.Add(Ref(vtx, document));

            // 1. Scan Edges (short edges + knife edges)
            foreach (IEdge edge in Items(body.GetEdges()).OfType<IEdge>())
            {
                string eh = Ref(edge, document);
                if (!seenEdges.Add(eh)) continue;

                double lenMm = MeasureEdgeLengthMm(edge, eh);
                var curve = edge.GetCurve() as ICurve;
                string cType = InspGeo.CurveTypeName(curve?.Identity() ?? 0);

                if (lenMm < shortEdgeMm)
                {
                    shortEdges.Add(new ShortEdgeInfo(
                        eh,
                        Math.Round(lenMm, 6),
                        cType,
                        Point(edge.GetStartVertex()),
                        Point(edge.GetEndVertex())));
                }

                // Knife edge dihedral angle check via directed coedges
                if (TryComputeEdgeDihedralAngleDeg(edge, out double dihedralDeg, out IFace2? f1, out IFace2? f2)
                    && dihedralDeg < knifeAngleDeg
                    && f1 != null && f2 != null)
                {
                    knifeEdges.Add(new KnifeEdgeInfo(
                        eh,
                        Math.Round(dihedralDeg, 6),
                        Math.Round(lenMm, 6),
                        Ref(f1, document),
                        Ref(f2, document)));
                }
            }

            // 2. Scan Faces (small faces + sliver faces + loop corner angles for knife vertices)
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                string fh = Ref(face, document);
                if (!seenFaces.Add(fh)) continue;

                var surface = face.GetSurface() as ISurface;
                string sType = InspGeo.SurfaceTypeName(surface?.Identity() ?? 0);
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);

                if (areaMm2 < smallFaceMm2)
                {
                    smallFaces.Add(new SmallFaceInfo(fh, Math.Round(areaMm2, 6), sType));
                }

                // Sliver face check: compute outer-loop perimeter & max edge length
                double perimeterMm = 0;
                double maxEdgeMm = 0;
                var faceEdges = Items(face.GetEdges()).OfType<IEdge>().ToArray();
                foreach (var fe in faceEdges)
                {
                    string feh = Ref(fe, document);
                    double el = MeasureEdgeLengthMm(fe, feh);
                    perimeterMm += el;
                    if (el > maxEdgeMm) maxEdgeMm = el;
                }

                if (areaMm2 > 0 && perimeterMm > 0)
                {
                    double semiP = perimeterMm * 0.5;
                    double disc = semiP * semiP - 4.0 * areaMm2;
                    double estWidthMm, estLengthMm;
                    if (disc >= 0)
                    {
                        double root = Math.Sqrt(disc);
                        estWidthMm = (semiP - root) * 0.5;
                        estLengthMm = (semiP + root) * 0.5;
                    }
                    else
                    {
                        estLengthMm = Math.Max(maxEdgeMm, Math.Sqrt(areaMm2));
                        estWidthMm = estLengthMm > 1e-12 ? areaMm2 / estLengthMm : 0;
                    }

                    if (maxEdgeMm > estLengthMm && maxEdgeMm > 1e-9)
                    {
                        double altWidth = areaMm2 / maxEdgeMm;
                        if (altWidth < estWidthMm)
                        {
                            estWidthMm = altWidth;
                            estLengthMm = maxEdgeMm;
                        }
                    }

                    double aspect = estWidthMm > 1e-12 ? estLengthMm / estWidthMm : double.PositiveInfinity;
                    if (estWidthMm > 0 && estWidthMm < sliverFaceMm && aspect >= 3.0)
                    {
                        sliverFaces.Add(new SliverFaceInfo(
                            fh,
                            Math.Round(areaMm2, 6),
                            Math.Round(estWidthMm, 6),
                            Math.Round(estLengthMm, 6),
                            Math.Round(Math.Min(aspect, 1e9), 4),
                            sType));
                    }
                }

                // Knife vertices: check interior corner angles between consecutive coedges on each loop
                foreach (ILoop2 loop in Items(face.GetLoops()).OfType<ILoop2>())
                {
                    var coedges = Items(loop.GetCoEdges()).OfType<ICoEdge>().ToArray();
                    if (coedges.Length < 2) continue;

                    for (int i = 0; i < coedges.Length; i++)
                    {
                        var cePrev = coedges[i];
                        var ceNext = coedges[(i + 1) % coedges.Length];
                        var ePrev = cePrev.GetEdge() as IEdge;
                        var eNext = ceNext.GetEdge() as IEdge;
                        if (ePrev == null || eNext == null || Same(ePrev, eNext)) continue;

                        if (!TryGetCoEdgeEndpointTangent(cePrev, atEnd: true, out double[] pEnd, out double[] tIn))
                            continue;
                        if (!TryGetCoEdgeEndpointTangent(ceNext, atEnd: false, out double[] pStart, out double[] tOut))
                            continue;

                        double gap = InspGeo.VecDist(pEnd, pStart);
                        if (gap > 1e-4) continue;

                        // Outgoing edge vectors from the shared corner vertex: -tIn and +tOut
                        double dot = -(tIn[0] * tOut[0] + tIn[1] * tOut[1] + tIn[2] * tOut[2]);
                        double cornerDeg = Math.Acos(Math.Clamp(dot, -1.0, 1.0)) * (180.0 / Math.PI);
                        if (cornerDeg < knifeAngleDeg && cornerDeg > 1e-5)
                        {
                            var vtx = FindSharedVertex(ePrev, eNext, pEnd);
                            if (vtx != null)
                            {
                                string vh = Ref(vtx, document);
                                if (!vertexMinAngle.TryGetValue(vh, out var prev) || cornerDeg < prev.AngleDeg)
                                    vertexMinAngle[vh] = (vtx, cornerDeg);
                            }
                        }
                    }
                }
            }
        }

        foreach (var (vh, info) in vertexMinAngle.OrderBy(x => x.Value.AngleDeg))
        {
            knifeVertices.Add(new KnifeVertexInfo(vh, Math.Round(info.AngleDeg, 6), Point(info.Vertex)));
        }

        var uniqueDefectEntities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var x in shortEdges) uniqueDefectEntities.Add(x.Handle);
        foreach (var x in smallFaces) uniqueDefectEntities.Add(x.Handle);
        foreach (var x in sliverFaces) uniqueDefectEntities.Add(x.Handle);
        foreach (var x in knifeEdges) uniqueDefectEntities.Add(x.Handle);
        foreach (var x in knifeVertices) uniqueDefectEntities.Add(x.Handle);
        int totalDefects = uniqueDefectEntities.Count + kernelFaults.Count;

        return new BrepDefectScanResult(
            bodies.Length,
            seenFaces.Count,
            seenEdges.Count,
            seenVertices.Count,
            totalDefects,
            shortEdges,
            smallFaces,
            sliverFaces,
            knifeEdges,
            knifeVertices,
            kernelFaults);
    }

    static bool TryComputeEdgeDihedralAngleDeg(IEdge edge, out double dihedralDeg, out IFace2? face1, out IFace2? face2)
    {
        dihedralDeg = 180.0;
        face1 = null;
        face2 = null;

        try
        {
            var coedges = Items(edge.GetCoEdges()).OfType<ICoEdge>().ToArray();
            if (coedges.Length != 2) return false;

            var f0 = (coedges[0].GetLoop() as ILoop2)?.GetFace() as IFace2;
            var f1 = (coedges[1].GetLoop() as ILoop2)?.GetFace() as IFace2;
            if (f0 == null || f1 == null || Same(f0, f1)) return false;

            if (!TryGetCoEdgeMidInwardTangent(coedges[0], f0, out double[] u0)) return false;
            if (!TryGetCoEdgeMidInwardTangent(coedges[1], f1, out double[] u1)) return false;

            double dot = Math.Clamp(u0[0] * u1[0] + u0[1] * u1[1] + u0[2] * u1[2], -1.0, 1.0);
            dihedralDeg = Math.Acos(dot) * (180.0 / Math.PI);
            face1 = f0;
            face2 = f1;
            return double.IsFinite(dihedralDeg);
        }
        catch
        {
            return false;
        }
    }

    static bool TryGetCoEdgeMidInwardTangent(ICoEdge coedge, IFace2 face, out double[] inward)
    {
        inward = [0, 0, 0];
        if (coedge.GetCurveParams() is not double[] cp || cp.Length < 8) return false;
        double tMid = (cp[6] + cp[7]) * 0.5;
        if (coedge.Evaluate2(tMid, 1) is not double[] ev || ev.Length < 6) return false;

        double[] pt = [ev[0], ev[1], ev[2]];
        if (!InspGeo.TryNormalize([ev[3], ev[4], ev[5]], out double[] tangent)) return false;
        if (!InspGeo.TryEvaluateFaceOutwardNormal(face, pt[0], pt[1], pt[2], out double[] nOut)) return false;

        // Outward normal × directed coedge tangent points strictly into the interior of the trimmed face
        return InspGeo.TryNormalize(InspGeo.VecCross(nOut, tangent), out inward);
    }

    static bool TryGetCoEdgeEndpointTangent(ICoEdge coedge, bool atEnd, out double[] point, out double[] unitTangent)
    {
        point = [0, 0, 0];
        unitTangent = [0, 0, 0];
        if (coedge.GetCurveParams() is not double[] cp || cp.Length < 8) return false;
        double tStart = cp[6], tEnd = cp[7];
        double tEval = atEnd ? tEnd : tStart;
        if (coedge.Evaluate2(tEval, 1) is not double[] ev || ev.Length < 6) return false;
        point = [ev[0], ev[1], ev[2]];
        double sign = tEnd >= tStart ? 1.0 : -1.0;
        // Note: ICoEdge.Evaluate2 derivative follows increasing parameter or coedge sense; verify with chord direction
        if (coedge.Evaluate2((tStart + tEnd) * 0.5, 0) is double[] mid && mid.Length >= 3)
        {
            double[] expectedDir = atEnd
                ? [point[0] - mid[0], point[1] - mid[1], point[2] - mid[2]]
                : [mid[0] - point[0], mid[1] - point[1], mid[2] - point[2]];
            if (ev[3] * expectedDir[0] + ev[4] * expectedDir[1] + ev[5] * expectedDir[2] < 0)
                sign = -1.0;
            else
                sign = 1.0;
        }
        return InspGeo.TryNormalize([ev[3] * sign, ev[4] * sign, ev[5] * sign], out unitTangent);
    }

    static IVertex? FindSharedVertex(IEdge e1, IEdge e2, double[] targetPtM)
    {
        var candidates = new[] { e1.GetStartVertex() as IVertex, e1.GetEndVertex() as IVertex, e2.GetStartVertex() as IVertex, e2.GetEndVertex() as IVertex };
        IVertex? best = null;
        double bestDist = double.MaxValue;
        foreach (var v in candidates)
        {
            if (v?.GetPoint() is double[] vp && vp.Length >= 3)
            {
                double d = InspGeo.VecDist(vp, targetPtM);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = v;
                }
            }
        }
        return bestDist < 1e-3 ? best : null;
    }

    // ======================== Ray-Cast Wall Thickness Engine ========================

    internal sealed record RaySample(int FaceIndex, double WeightAreaMm2, double[] PointM, double[] InwardDir);
    internal sealed record FaceThicknessSummary(
        string Handle,
        string SurfaceType,
        string? FeatureName,
        double AreaMm2,
        int SampleCount,
        double? MinThicknessMm,
        double? MaxThicknessMm,
        double? AvgThicknessMm,
        bool IsThinRisk,
        bool IsThickRisk);

    internal sealed record RayThicknessResult(
        double TotalSurfaceAreaMm2,
        int TotalRays,
        int HitRays,
        double? MinThicknessMm,
        double? MaxThicknessMm,
        double? AvgWeightedThicknessMm,
        double? MaxDeviationFromTargetMm,
        double CriticalSurfaceAreaMm2,
        string[] CriticalFaceHandles,
        string[] CriticalFeatureNames,
        object ThinWallRisk,
        object ThickWallRisk,
        object[] Intervals,
        FaceThicknessSummary[] FaceSummaries);

    RayThicknessResult RunRayCastThicknessAnalysis(
        IModelDoc2 doc,
        string document,
        IBody2[] bodies,
        double targetThicknessMm,
        double thickLimitMm,
        string mode,
        string resolution)
    {
        int maxSamplesPerFace = resolution switch
        {
            "low" => 9,
            "high" => 64,
            _ => 25
        };

        var allFaces = new List<(IFace2 Face, string Handle, string SurfaceType, string? FeatureName, double AreaMm2)>();
        var samples = new List<RaySample>();
        double totalAreaMm2 = 0;

        foreach (var body in bodies)
        {
            foreach (IFace2 face in Items(body.GetFaces()).OfType<IFace2>())
            {
                string fh = Ref(face, document);
                var surf = face.GetSurface() as ISurface;
                string sType = InspGeo.SurfaceTypeName(surf?.Identity() ?? 0);
                string? featName = (face.GetFeature() as IFeature)?.Name;
                double areaMm2 = Math.Max(0, face.GetArea() * 1e6);
                int fIdx = allFaces.Count;
                allFaces.Add((face, fh, sType, featName, areaMm2));
                totalAreaMm2 += areaMm2;

                var faceSamples = InspGeo.SampleFacePointsWithAreaWeights(face, areaMm2, maxSamplesPerFace);
                foreach (var (ptM, weightMm2) in faceSamples)
                {
                    if (InspGeo.TryEvaluateFaceOutwardNormal(face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                    {
                        samples.Add(new RaySample(fIdx, weightMm2, ptM, [-nOut[0], -nOut[1], -nOut[2]]));
                    }
                }
            }
        }

        double?[] rayThicknessMm = new double?[samples.Count];
        if (samples.Count > 0)
        {
            const double inwardOffsetM = 1e-6; // 0.001 mm inside solid to avoid self-hit at t=0
            var basePoints = new double[samples.Count * 3];
            var vectors = new double[samples.Count * 3];
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                basePoints[i * 3] = s.PointM[0] + inwardOffsetM * s.InwardDir[0];
                basePoints[i * 3 + 1] = s.PointM[1] + inwardOffsetM * s.InwardDir[1];
                basePoints[i * 3 + 2] = s.PointM[2] + inwardOffsetM * s.InwardDir[2];
                vectors[i * 3] = s.InwardDir[0];
                vectors[i * 3 + 1] = s.InwardDir[1];
                vectors[i * 3 + 2] = s.InwardDir[2];
            }

            string? prevActiveTitle = (App.ActiveDoc as IModelDoc2)?.GetTitle();
            bool switched = false;
            if (!Same(doc, App.ActiveDoc))
            {
                Activate(document);
                switched = true;
            }

            try
            {
                int options = (int)swRayPtsOpts_e.swRayPtsOptsNORMALS | (int)swRayPtsOpts_e.swRayPtsOptsENTRY_EXIT;
                int hitCount = InvokeRayIntersections(doc, bodies, basePoints, vectors, options);
                if (hitCount > 0 && doc.GetRayIntersectionsPoints() is double[] rawHits && rawHits.Length >= hitCount * 6)
                {
                    int stride = rawHits.Length % hitCount == 0 ? rawHits.Length / hitCount : 9;
                    for (int h = 0; h < hitCount; h++)
                    {
                        int baseIdx = h * stride;
                        if (baseIdx + 5 >= rawHits.Length) break;
                        int rIdx = (int)Math.Round(rawHits[baseIdx + 1]);
                        if ((uint)rIdx >= (uint)samples.Count) continue;

                        var s = samples[rIdx];
                        double hx = rawHits[baseIdx + 3];
                        double hy = rawHits[baseIdx + 4];
                        double hz = rawHits[baseIdx + 5];
                        double projM = (hx - s.PointM[0]) * s.InwardDir[0]
                                     + (hy - s.PointM[1]) * s.InwardDir[1]
                                     + (hz - s.PointM[2]) * s.InwardDir[2];

                        // Ignore numerical self-intersection near origin (< 2 um)
                        if (projM <= 2e-6) continue;
                        double tMm = projM * 1000.0;
                        if (!rayThicknessMm[rIdx].HasValue || tMm < rayThicknessMm[rIdx]!.Value)
                            rayThicknessMm[rIdx] = tMm;
                    }
                }
            }
            finally
            {
                if (switched && !string.IsNullOrEmpty(prevActiveTitle))
                {
                    int actErr = 0;
                    try { App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); } catch { }
                }
            }
        }

        // Aggregate per face & whole model
        var perFaceHits = new List<(double ThicknessMm, double WeightMm2)>[allFaces.Count];
        for (int i = 0; i < allFaces.Count; i++) perFaceHits[i] = [];

        int hitRays = 0;
        double globalMin = double.PositiveInfinity;
        double globalMax = double.NegativeInfinity;
        double weightedSum = 0;
        double totalHitWeight = 0;

        for (int i = 0; i < samples.Count; i++)
        {
            if (rayThicknessMm[i] is double tMm && double.IsFinite(tMm))
            {
                hitRays++;
                double w = samples[i].WeightAreaMm2;
                perFaceHits[samples[i].FaceIndex].Add((tMm, w));
                if (tMm < globalMin) globalMin = tMm;
                if (tMm > globalMax) globalMax = tMm;
                weightedSum += tMm * w;
                totalHitWeight += w;
            }
        }

        var faceSummaries = new FaceThicknessSummary[allFaces.Count];
        var thinHandles = new List<string>();
        var thickHandles = new List<string>();
        var thinFeatures = new HashSet<string>(StringComparer.Ordinal);
        var thickFeatures = new HashSet<string>(StringComparer.Ordinal);
        double thinAreaMm2 = 0, thinWeightedSum = 0;
        double thickAreaMm2 = 0, thickWeightedSum = 0;

        for (int i = 0; i < allFaces.Count; i++)
        {
            var meta = allFaces[i];
            var hits = perFaceHits[i];
            double? fMin = null, fMax = null, fAvg = null;
            bool isThin = false, isThick = false;

            if (hits.Count > 0)
            {
                fMin = Math.Round(hits.Min(x => x.ThicknessMm), 6);
                fMax = Math.Round(hits.Max(x => x.ThicknessMm), 6);
                double fw = hits.Sum(x => x.WeightMm2);
                double rawAvg = fw > 0 ? hits.Sum(x => x.ThicknessMm * x.WeightMm2) / fw : hits.Average(x => x.ThicknessMm);
                fAvg = Math.Round(rawAvg, 6);

                isThin = fMin.Value < targetThicknessMm - 1e-5;
                isThick = fMax.Value > thickLimitMm + 1e-5;

                if (isThin)
                {
                    thinHandles.Add(meta.Handle);
                    thinAreaMm2 += meta.AreaMm2;
                    thinWeightedSum += rawAvg * meta.AreaMm2;
                    if (!string.IsNullOrWhiteSpace(meta.FeatureName)) thinFeatures.Add(meta.FeatureName!);
                }

                if (isThick)
                {
                    thickHandles.Add(meta.Handle);
                    thickAreaMm2 += meta.AreaMm2;
                    thickWeightedSum += rawAvg * meta.AreaMm2;
                    if (!string.IsNullOrWhiteSpace(meta.FeatureName)) thickFeatures.Add(meta.FeatureName!);
                }
            }

            faceSummaries[i] = new FaceThicknessSummary(
                meta.Handle,
                meta.SurfaceType,
                meta.FeatureName,
                Math.Round(meta.AreaMm2, 6),
                hits.Count,
                fMin,
                fMax,
                fAvg,
                isThin,
                isThick);
        }

        string[] critHandles = mode switch
        {
            "thick" => thickHandles.ToArray(),
            "both" => thinHandles.Concat(thickHandles).Distinct(StringComparer.Ordinal).ToArray(),
            _ => thinHandles.ToArray()
        };
        string[] critFeatures = mode switch
        {
            "thick" => thickFeatures.OrderBy(x => x).ToArray(),
            "both" => thinFeatures.Concat(thickFeatures).Distinct(StringComparer.Ordinal).OrderBy(x => x).ToArray(),
            _ => thinFeatures.OrderBy(x => x).ToArray()
        };
        double critArea = mode switch
        {
            "thick" => thickAreaMm2,
            "both" => faceSummaries.Where(f => f.IsThinRisk || f.IsThickRisk).Sum(f => f.AreaMm2),
            _ => thinAreaMm2
        };

        double? minOut = hitRays > 0 ? Math.Round(globalMin, 6) : null;
        double? maxOut = hitRays > 0 ? Math.Round(globalMax, 6) : null;
        double? avgOut = hitRays > 0 && totalHitWeight > 0 ? Math.Round(weightedSum / totalHitWeight, 6) : null;
        double? maxDevOut = hitRays > 0
            ? Math.Round(Math.Max(Math.Abs(globalMin - targetThicknessMm), Math.Abs(globalMax - targetThicknessMm)), 6)
            : null;

        var intervals = BuildThicknessHistogram(faceSummaries, globalMin, globalMax, totalAreaMm2, hitRays);

        return new RayThicknessResult(
            Math.Round(totalAreaMm2, 6),
            samples.Count,
            hitRays,
            minOut,
            maxOut,
            avgOut,
            maxDevOut,
            Math.Round(critArea, 6),
            critHandles,
            critFeatures,
            new
            {
                thresholdMm = targetThicknessMm,
                hasRisk = thinHandles.Count > 0,
                criticalFaceCount = thinHandles.Count,
                criticalAreaMm2 = Math.Round(thinAreaMm2, 6),
                avgCriticalThicknessMm = thinAreaMm2 > 0 ? (double?)Math.Round(thinWeightedSum / thinAreaMm2, 6) : null,
                faceHandles = thinHandles.ToArray(),
                featureNames = thinFeatures.OrderBy(x => x).ToArray()
            },
            new
            {
                thresholdMm = thickLimitMm,
                hasRisk = thickHandles.Count > 0,
                criticalFaceCount = thickHandles.Count,
                criticalAreaMm2 = Math.Round(thickAreaMm2, 6),
                avgCriticalThicknessMm = thickAreaMm2 > 0 ? (double?)Math.Round(thickWeightedSum / thickAreaMm2, 6) : null,
                faceHandles = thickHandles.ToArray(),
                featureNames = thickFeatures.OrderBy(x => x).ToArray()
            },
            intervals,
            faceSummaries);
    }

    static int InvokeRayIntersections(IModelDoc2 doc, IBody2[] bodies, double[] basePoints, double[] vectors, int options)
    {
        try
        {
            var wrappers = bodies.Select(b => new DispatchWrapper(b)).ToArray();
            return doc.Extension.RayIntersections(wrappers, basePoints, vectors, options, 0.0, 1e-6, true);
        }
        catch
        {
            object[] objBodies = bodies.Cast<object>().ToArray();
            return doc.Extension.RayIntersections(objBodies, basePoints, vectors, options, 0.0, 1e-6, true);
        }
    }

    static object[] BuildThicknessHistogram(
        FaceThicknessSummary[] faces,
        double minMm,
        double maxMm,
        double totalAreaMm2,
        int hitRays)
    {
        if (hitRays == 0 || !double.IsFinite(minMm) || !double.IsFinite(maxMm)) return [];
        const int binCount = 5;
        double span = Math.Max(maxMm - minMm, 1e-3);
        double step = span / binCount;
        var list = new List<object>(binCount);
        for (int b = 0; b < binCount; b++)
        {
            double lo = minMm + b * step;
            double hi = b == binCount - 1 ? maxMm + 1e-9 : minMm + (b + 1) * step;
            var inBin = faces.Where(f => f.AvgThicknessMm is double avg && avg >= lo - (b == 0 ? 1e-9 : 0) && avg < hi).ToArray();
            double area = inBin.Sum(f => f.AreaMm2);
            list.Add(new
            {
                index = b + 1,
                minThicknessMm = Math.Round(lo, 6),
                maxThicknessMm = Math.Round(b == binCount - 1 ? maxMm : hi, 6),
                faceCount = inBin.Length,
                areaMm2 = Math.Round(area, 6),
                percentArea = totalAreaMm2 > 0 ? Math.Round(area / totalAreaMm2 * 100.0, 4) : 0.0
            });
        }
        return list.ToArray();
    }

    // ======================== Document Feature & Boolean Volume Comparison ========================

    internal sealed record FeatureSnapshot(
        string Handle,
        string Name,
        string Type,
        bool Suppressed,
        int ErrorCode,
        Dictionary<string, (double SystemValue, int DimType)> Dimensions);

    internal sealed record FeatureCompareResult(
        bool Identical,
        int Document1FeatureCount,
        int Document2FeatureCount,
        int AddedCount,
        int DeletedCount,
        int ModifiedCount,
        int UnchangedCount,
        object[] AddedFeatures,
        object[] DeletedFeatures,
        object[] ModifiedFeatures,
        string[] UnchangedFeatureNames);

    FeatureCompareResult ComparePartFeatures(IModelDoc2 doc1, string doc1Id, IModelDoc2 doc2, string doc2Id)
    {
        var list1 = ExtractUserFeatures(doc1, doc1Id);
        var list2 = ExtractUserFeatures(doc2, doc2Id);

        var map1 = new Dictionary<string, FeatureSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in list1) map1.TryAdd(f.Name, f);

        var map2 = new Dictionary<string, FeatureSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in list2) map2.TryAdd(f.Name, f);

        var added = new List<object>();
        var deleted = new List<object>();
        var modified = new List<object>();
        var unchanged = new List<string>();

        foreach (var f2 in list2)
        {
            if (!map1.TryGetValue(f2.Name, out var f1))
            {
                added.Add(new
                {
                    handle = f2.Handle,
                    name = f2.Name,
                    type = f2.Type,
                    suppressed = f2.Suppressed,
                    dimensions = FormatDimensions(f2.Dimensions)
                });
                continue;
            }

            var diffs = DiffFeaturePair(f1, f2);
            if (diffs.Count > 0)
            {
                modified.Add(new
                {
                    name = f2.Name,
                    type1 = f1.Type,
                    type2 = f2.Type,
                    handle1 = f1.Handle,
                    handle2 = f2.Handle,
                    changes = diffs
                });
            }
            else
            {
                unchanged.Add(f2.Name);
            }
        }

        foreach (var f1 in list1)
        {
            if (!map2.ContainsKey(f1.Name))
            {
                deleted.Add(new
                {
                    handle = f1.Handle,
                    name = f1.Name,
                    type = f1.Type,
                    suppressed = f1.Suppressed,
                    dimensions = FormatDimensions(f1.Dimensions)
                });
            }
        }

        bool identical = added.Count == 0 && deleted.Count == 0 && modified.Count == 0;
        return new FeatureCompareResult(
            identical,
            list1.Count,
            list2.Count,
            added.Count,
            deleted.Count,
            modified.Count,
            unchanged.Count,
            added.ToArray(),
            deleted.ToArray(),
            modified.ToArray(),
            unchanged.ToArray());
    }

    List<FeatureSnapshot> ExtractUserFeatures(IModelDoc2 doc, string docId)
    {
        var result = new List<FeatureSnapshot>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool pastOrigin = false;

        for (var f = doc.FirstFeature() as IFeature; f != null; f = f.GetNextFeature() as IFeature)
        {
            string fh = Ref(f, docId);
            if (!seen.Add(fh)) continue;
            string type = f.GetTypeName2() ?? "";
            if (type == "OriginProfileFeature")
            {
                pastOrigin = true;
                continue;
            }
            if (!pastOrigin) continue;
            if (IsSystemFolderFeatureType(type)) continue;

            result.Add(ReadFeatureSnapshot(f, fh));
            for (var sub = f.GetFirstSubFeature() as IFeature; sub != null; sub = sub.GetNextSubFeature() as IFeature)
            {
                string sh = Ref(sub, docId);
                if (!seen.Add(sh)) continue;
                string st = sub.GetTypeName2() ?? "";
                if (IsSystemFolderFeatureType(st)) continue;
                result.Add(ReadFeatureSnapshot(sub, sh));
            }
        }
        return result;
    }

    static bool IsSystemFolderFeatureType(string type) => type is
        "HistoryFolder" or "SelectionSetFolder" or "SensorFolder" or "DocsFolder" or
        "CommentsFolder" or "FavoriteFolder" or "MaterialFolder" or "EnvFolder" or
        "SolidBodyFolder" or "SurfaceBodyFolder" or "DetailCabinet" or "EqnFolder";

    static FeatureSnapshot ReadFeatureSnapshot(IFeature f, string handle)
    {
        bool suppressed = false;
        try { suppressed = IsFeatureSuppressed(f); } catch { }
        int err = f.GetErrorCode2(out _);
        var dims = new Dictionary<string, (double SystemValue, int DimType)>(StringComparer.OrdinalIgnoreCase);

        for (var dd = f.GetFirstDisplayDimension() as IDisplayDimension; dd != null; dd = f.GetNextDisplayDimension(dd) as IDisplayDimension)
        {
            if (dd.GetDimension2(0) is IDimension dim)
            {
                string key = LocalDimensionName(dim);
                dims[key] = (dim.SystemValue, dim.GetType());
            }
        }

        return new FeatureSnapshot(handle, f.Name ?? "", f.GetTypeName2() ?? "", suppressed, err, dims);
    }

    static object[] FormatDimensions(Dictionary<string, (double SystemValue, int DimType)> dims) =>
        UtilitiesDimensionFormatter.FormatDimensions(dims);

    static List<object> DiffFeaturePair(FeatureSnapshot f1, FeatureSnapshot f2)
    {
        var diffs = new List<object>();
        if (!string.Equals(f1.Type, f2.Type, StringComparison.Ordinal))
            diffs.Add(new { kind = "featureType", before = f1.Type, after = f2.Type });
        if (f1.Suppressed != f2.Suppressed)
            diffs.Add(new { kind = "suppressed", before = f1.Suppressed, after = f2.Suppressed });

        diffs.AddRange(UtilitiesDimensionFormatter.DiffDimensions(f1.Dimensions, f2.Dimensions));
        return diffs;
    }

    internal sealed record GeometryCompareResult(
        bool Identical,
        int BodyCount1,
        int BodyCount2,
        double Volume1Mm3,
        double Volume2Mm3,
        double VolumeDeltaMm3,
        double CommonVolumeMm3,
        double AddedVolumeMm3,
        double RemovedVolumeMm3,
        int? AddedPieceCount,
        int? RemovedPieceCount,
        double SurfaceArea1Mm2,
        double SurfaceArea2Mm2,
        double SurfaceAreaDeltaMm2,
        double[]? CenterOfMass1Mm,
        double[]? CenterOfMass2Mm);

    GeometryCompareResult ComparePartSolidGeometry(IPartDoc part1, IPartDoc part2, double toleranceMm3)
    {
        var bodies1 = Items(part1.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();
        var bodies2 = Items(part2.GetBodies2((int)swBodyType_e.swSolidBody, false)).Cast<IBody2>().ToArray();

        var (vol1, area1, cm1) = SumBodiesMassProperties(bodies1);
        var (vol2, area2, cm2) = SumBodiesMassProperties(bodies2);

        double commonVol = 0;
        int? addedPieces = null;
        int? removedPieces = null;

        if (bodies1.Length > 0 && bodies2.Length > 0)
        {
            commonVol = ComputePairwiseIntersectionVolumeMm3(bodies1, bodies2, vol1, vol2);
            addedPieces = CountCutPiecesHelper(bodies2, bodies1, out _);
            removedPieces = CountCutPiecesHelper(bodies1, bodies2, out _);
        }
        else if (bodies1.Length == 0 && bodies2.Length > 0)
        {
            addedPieces = bodies2.Length;
            removedPieces = 0;
        }
        else if (bodies1.Length > 0 && bodies2.Length == 0)
        {
            addedPieces = 0;
            removedPieces = bodies1.Length;
        }

        commonVol = Math.Clamp(commonVol, 0, Math.Min(vol1, vol2));
        double addedVol = Math.Max(0, vol2 - commonVol);
        double removedVol = Math.Max(0, vol1 - commonVol);
        double volDelta = vol2 - vol1;
        double areaDelta = area2 - area1;
        bool identical = addedVol <= toleranceMm3 && removedVol <= toleranceMm3 && Math.Abs(areaDelta) <= Math.Max(1e-2, toleranceMm3);

        return new GeometryCompareResult(
            identical,
            bodies1.Length,
            bodies2.Length,
            Math.Round(vol1, 6),
            Math.Round(vol2, 6),
            Math.Round(volDelta, 6),
            Math.Round(commonVol, 6),
            Math.Round(addedVol, 6),
            Math.Round(removedVol, 6),
            addedPieces,
            removedPieces,
            Math.Round(area1, 6),
            Math.Round(area2, 6),
            Math.Round(areaDelta, 6),
            cm1,
            cm2);
    }

    static (double VolumeMm3, double AreaMm2, double[]? CenterMm) SumBodiesMassProperties(IBody2[] bodies)
    {
        if (bodies.Length == 0) return (0, 0, null);
        double totalVolMm3 = 0, totalAreaMm2 = 0;
        double wx = 0, wy = 0, wz = 0;
        foreach (var b in bodies)
        {
            if (b.GetMassProperties(1.0) is double[] mp && mp.Length >= 5)
            {
                double v = Math.Max(0, mp[3] * 1e9);
                double a = Math.Max(0, mp[4] * 1e6);
                totalVolMm3 += v;
                totalAreaMm2 += a;
                wx += mp[0] * 1000.0 * v;
                wy += mp[1] * 1000.0 * v;
                wz += mp[2] * 1000.0 * v;
            }
        }
        double[]? cm = totalVolMm3 > 0
            ? [Math.Round(wx / totalVolMm3, 6), Math.Round(wy / totalVolMm3, 6), Math.Round(wz / totalVolMm3, 6)]
            : null;
        return (totalVolMm3, totalAreaMm2, cm);
    }

    static double ComputePairwiseIntersectionVolumeMm3(IBody2[] set1, IBody2[] set2, double vol1Mm3, double vol2Mm3)
    {
        double sumMm3 = 0;
        foreach (var b1 in set1)
        {
            double b1Vol = b1.GetMassProperties(1.0) is double[] mp1 && mp1.Length >= 4 ? mp1[3] * 1e9 : 0;
            foreach (var b2 in set2)
            {
                IBody2? c1 = null;
                IBody2? c2 = null;
                var results = new List<IBody2>();
                try
                {
                    c1 = b1.Copy2(false) as IBody2;
                    c2 = b2.Copy2(false) as IBody2;
                    if (c1 == null || c2 == null) continue;

                    var resObj = c1.Operations2((int)swBodyOperationType_e.SWBODYINTERSECT, c2, out int err);
                    if (err == 545) // swBodyOperationSameToolAndTarget -> identical bodies
                    {
                        sumMm3 += b1Vol;
                    }
                    else if (err == 0)
                    {
                        foreach (var piece in Items(resObj).OfType<IBody2>())
                        {
                            results.Add(piece);
                            if (piece.GetMassProperties(1.0) is double[] mp && mp.Length >= 4 && double.IsFinite(mp[3]) && mp[3] > 0)
                                sumMm3 += mp[3] * 1e9;
                        }
                    }
                }
                catch { }
                finally
                {
                    foreach (var r in results) SafeReleaseTempBody(r, b1, b2);
                    SafeReleaseTempBody(c1, b1, b2);
                    SafeReleaseTempBody(c2, b1, b2);
                }
            }
        }
        return Math.Min(sumMm3, Math.Min(vol1Mm3, vol2Mm3));
    }

    static int? CountCutPiecesHelper(IBody2[] targets, IBody2[] tools, out double totalCutVolumeMm3)
    {
        totalCutVolumeMm3 = -1;
        var working = new List<IBody2?>();
        List<IBody2?>? nextWorking = null;
        try
        {
            foreach (var t in targets)
            {
                var copy = t.Copy2(false) as IBody2;
                if (copy == null) return null;
                working.Add(copy);
            }

            foreach (var tool in tools)
            {
                nextWorking = new List<IBody2?>();
                for (int i = 0; i < working.Count; i++)
                {
                    var piece = working[i];
                    if (piece == null) continue;
                    IBody2? toolCopy = null;
                    IBody2? backupPiece = null;
                    try
                    {
                        backupPiece = piece.Copy2(false) as IBody2;
                        toolCopy = tool.Copy2(false) as IBody2;
                        if (toolCopy == null)
                        {
                            nextWorking.Add(piece);
                            working[i] = null;
                            continue;
                        }
                        var resObj = piece.Operations2((int)swBodyOperationType_e.SWBODYCUT, toolCopy, out int err);
                        working[i] = null;
                        UtilSafeReleaseCom(piece);
                        if (err == 545)
                        {
                            // Target equals tool -> completely removed
                        }
                        else if (err == 1067)
                        {
                            // Disjoint -> original piece unchanged, keep intact backupPiece
                            if (backupPiece != null)
                            {
                                nextWorking.Add(backupPiece);
                                backupPiece = null;
                            }
                        }
                        else if (err == 0)
                        {
                            foreach (var outBody in Items(resObj).OfType<IBody2>())
                                nextWorking.Add(outBody);
                        }
                        else
                        {
                            return null;
                        }
                    }
                    finally
                    {
                        UtilSafeReleaseCom(toolCopy);
                        UtilSafeReleaseCom(backupPiece);
                    }
                }
                working = nextWorking;
                nextWorking = null;
            }

            double vol = 0;
            int validPieces = 0;
            foreach (var w in working)
            {
                if (w != null && w.GetMassProperties(1.0) is double[] mp && mp.Length >= 4 && mp[3] * 1e9 > 1e-6)
                {
                    vol += mp[3] * 1e9;
                    validPieces++;
                }
            }
            totalCutVolumeMm3 = vol;
            return validPieces;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (nextWorking != null)
            {
                for (int i = 0; i < nextWorking.Count; i++)
                {
                    UtilSafeReleaseCom(nextWorking[i]);
                    nextWorking[i] = null;
                }
            }
            for (int i = 0; i < working.Count; i++)
            {
                UtilSafeReleaseCom(working[i]);
                working[i] = null;
            }
        }
    }

    static void SafeReleaseTempBody(IBody2? temp, IBody2 orig1, IBody2 orig2)
    {
        if (temp != null && !Same(temp, orig1) && !Same(temp, orig2))
            UtilSafeReleaseCom(temp);
    }

    static void UtilSafeReleaseCom(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }
}
