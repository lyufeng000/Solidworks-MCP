using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swmotionstudy;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    static readonly string[] MotionPackExtraInterfaces =
    [
        "IMotionStudyManager",
        "IMotionStudy",
        "IMotionStudyProperties",
        "IPhysicalSimulationMotionStudyProperties",
        "ICosmosMotionStudyProperties",
        "IMotionStudyResults",
        "ICosmosMotionStudyResults",
        "IMotionPlotFeatureOutput",
        "IAVIParameter",
        "IMotionPlotFeatureData",
        "IMotionPlotAxisFeatureData",
        "ISimulation",
        "ISimulationMotorFeatureData",
        "ISimulationGravityFeatureData",
        "ISimulationSpringFeatureData",
        "ISimulationLinearSpringFeatureData",
        "ISimulationDamperFeatureData",
        "ISimulation3DContactFeatureData",
        "ISimulationForceFeatureData",
        "IMate2"
    ];

    public object MotionStatus(string document, string? studyName = null)
    {
        EnsureMotionInterop();
        return MotionStatusCore(document, studyName);
    }

    public object MotionSetup(
        string document,
        string? studyName,
        string action,
        string? studyType,
        double? durationSec,
        int? fps,
        bool? usePreciseContact,
        int? contactAccuracy,
        JsonElement options,
        JsonElement motors,
        JsonElement gravity,
        JsonElement springs,
        JsonElement dampers,
        JsonElement contacts,
        JsonElement forces,
        string? itemName)
    {
        EnsureMotionInterop();
        return MotionSetupCore(
            document,
            studyName,
            action,
            studyType,
            durationSec,
            fps,
            usePreciseContact,
            contactAccuracy,
            options,
            motors,
            gravity,
            springs,
            dampers,
            contacts,
            forces,
            itemName);
    }

    public object MotionRun(
        string document,
        string? studyName,
        bool solve,
        int sampleCount,
        double? startTimeSec,
        double? endTimeSec,
        string[]? components,
        string[]? motors,
        string[]? mates,
        bool includeMateReactions,
        double? atTimeSec)
    {
        EnsureMotionInterop();
        return MotionRunCore(
            document,
            studyName,
            solve,
            sampleCount,
            startTimeSec,
            endTimeSec,
            components,
            motors,
            mates,
            includeMateReactions,
            atTimeSec);
    }

    void EnsureMotionInterop()
    {
        if (!catalog.Interfaces.ContainsKey("IMotionStudyManager"))
            throw new InvalidOperationException("未加载 SolidWorks.Interop.swmotionstudy.dll；请确认本机已安装 SOLIDWORKS Motion 接口库。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionStatusCore(string documentId, string? studyName)
    {
        var (doc, _, mgr) = MotionEnsureManager(documentId, requireMotionAnalysisAddIn: false);
        var names = MotionGetStudyNames(mgr);
        var studies = new List<object>();
        string? activeStudyName = null;
        int supportedMask = 0;

        foreach (var n in names)
        {
            if (mgr.GetMotionStudy(n) is IMotionStudy st)
            {
                if (st.IsActive) activeStudyName = st.Name;
                if (supportedMask == 0)
                {
                    try { st.GetSupportedStudyTypes(out supportedMask); } catch { }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(studyName))
        {
            var target = MotionFindStudy(mgr, studyName!);
            studies.Add(MotionDescribeStudy(doc, documentId, target));
        }
        else
        {
            foreach (var n in names)
            {
                if (mgr.GetMotionStudy(n) is IMotionStudy st)
                    studies.Add(MotionDescribeStudy(doc, documentId, st));
            }
        }

        bool motionAnalysisAvailable = (supportedMask & ((int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion | (int)swMotionStudyType_e.swMotionStudyTypeNewCosmosMotion)) != 0;
        return new
        {
            motionStudyManager = MotionPackCom(mgr, documentId),
            motionAnalysisAvailable,
            supportedStudyTypesMask = supportedMask,
            supportedStudyTypes = MotionUtil.SupportedTypeNames(supportedMask),
            studyCount = names.Length,
            studyNames = names,
            activeStudyName,
            studies
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionSetupCore(
        string documentId,
        string? studyName,
        string action,
        string? studyType,
        double? durationSec,
        int? fps,
        bool? usePreciseContact,
        int? contactAccuracy,
        JsonElement options,
        JsonElement motors,
        JsonElement gravity,
        JsonElement springs,
        JsonElement dampers,
        JsonElement contacts,
        JsonElement forces,
        string? itemName)
    {
        string act = (action ?? "create").Trim().ToLowerInvariant();
        bool hasDampers = MotionUtil.HasItems(dampers);
        bool hasForces = MotionUtil.HasItems(forces);
        bool hasGravity = MotionUtil.HasItems(gravity);
        bool hasSprings = MotionUtil.HasItems(springs);
        bool hasContacts = MotionUtil.HasItems(contacts);

        int? requestedType = string.IsNullOrWhiteSpace(studyType) ? null : MotionUtil.ParseStudyType(studyType!);
        if (act is "create" or "create_or_configure" && requestedType == null)
        {
            if (hasDampers || hasForces || usePreciseContact.HasValue)
                requestedType = (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion;
            else
                requestedType = null;
        }
        else if (act == "configure" && requestedType == null && (hasDampers || hasForces || usePreciseContact.HasValue))
        {
            requestedType = (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion;
        }

        bool needMotionAddIn = requestedType == (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion
            || hasDampers || hasForces || usePreciseContact.HasValue;

        var (doc, asm, mgr) = MotionEnsureManager(documentId, requireMotionAnalysisAddIn: needMotionAddIn);

        if (act == "delete")
        {
            Need(!string.IsNullOrWhiteSpace(studyName), "action=delete 时必须提供 studyName。");
            var target = MotionFindStudy(mgr, studyName!);
            int beforeCount = mgr.GetMotionStudyCount();
            Need(beforeCount > 1, "装配体至少需要保留一个运动算例，无法删除仅剩的最后一个算例。");
            string delName = target.Name;
            bool deleted = mgr.DeleteMotionStudy(delName);
            Need(deleted && mgr.GetMotionStudyCount() < beforeCount, $"删除运动算例 \"{delName}\" 失败。");
            var remaining = MotionGetStudyNames(mgr);
            return new
            {
                action = act,
                deleted = delName,
                studyCount = remaining.Length,
                studyNames = remaining
            };
        }

        if (act == "activate")
        {
            var target = string.IsNullOrWhiteSpace(studyName)
                ? MotionResolveTargetStudy(mgr, null)
                : MotionFindStudy(mgr, studyName!);
            MotionActivateStudy(mgr, target);
            return new
            {
                action = act,
                study = MotionDescribeStudy(doc, documentId, target)
            };
        }

        if (act == "delete_feature")
        {
            Need(!string.IsNullOrWhiteSpace(itemName), "action=delete_feature 时必须提供 itemName（运动特征名称）。");
            var target = MotionResolveTargetStudy(mgr, studyName);
            MotionActivateStudy(mgr, target);
            var feats = MotionGetFeatures(target);
            var match = feats.FirstOrDefault(f => string.Equals(f.Name, itemName, StringComparison.Ordinal))
                ?? feats.FirstOrDefault(f => string.Equals(f.Name, itemName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"未在运动算例 \"{target.Name}\" 中找到特征 \"{itemName}\"；当前已有：[{string.Join(", ", feats.Select(f => f.Name))}]。");

            int beforeFeatCount = feats.Length;
            string matchedName = match.Name;
            doc.ClearSelection2(true);
            bool selOk = match.Select2(false, 0)
                || doc.Extension.SelectByID2(matchedName, "SIMULATION_ELEMENT", 0, 0, 0, false, 0, null, 0);
            Need(selOk, $"无法选中运动特征 \"{matchedName}\"。");
            bool delOk = doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
            if (!delOk)
            {
                doc.EditDelete();
                delOk = MotionGetFeatures(target).Length < beforeFeatCount;
            }
            doc.ClearSelection2(true);
            Need(delOk && MotionGetFeatures(target).Length < beforeFeatCount, $"删除运动特征 \"{matchedName}\" 未生效。");
            return new
            {
                action = act,
                deletedItem = matchedName,
                study = MotionDescribeStudy(doc, documentId, target)
            };
        }

        IMotionStudy study;
        if (act == "create")
        {
            if (!string.IsNullOrWhiteSpace(studyName) && MotionTryFindStudy(mgr, studyName!, out _))
                throw new InvalidOperationException($"运动算例 \"{studyName}\" 已存在；请改名或使用 action=\"configure\" / \"create_or_configure\"。");
            study = mgr.CreateMotionStudy() as IMotionStudy
                ?? throw new InvalidOperationException("CreateMotionStudy 未返回有效运动算例对象。");
            MotionActivateStudy(mgr, study);
            if (!string.IsNullOrWhiteSpace(studyName))
            {
                study.Name = studyName!;
                MotionActivateStudy(mgr, study);
            }
        }
        else if (act == "create_or_configure")
        {
            if (!string.IsNullOrWhiteSpace(studyName) && MotionTryFindStudy(mgr, studyName!, out var existing) && existing != null)
            {
                study = existing;
                MotionActivateStudy(mgr, study);
            }
            else if (string.IsNullOrWhiteSpace(studyName))
            {
                study = MotionResolveTargetStudy(mgr, null);
                MotionActivateStudy(mgr, study);
            }
            else
            {
                study = mgr.CreateMotionStudy() as IMotionStudy
                    ?? throw new InvalidOperationException("CreateMotionStudy 未返回有效运动算例对象。");
                MotionActivateStudy(mgr, study);
                study.Name = studyName!;
                MotionActivateStudy(mgr, study);
            }
        }
        else if (act == "configure")
        {
            study = MotionResolveTargetStudy(mgr, studyName);
            MotionActivateStudy(mgr, study);
        }
        else
        {
            throw new ArgumentException("action 必须为 create/configure/create_or_configure/activate/delete/delete_feature。");
        }

        // 若未显式指定 studyType，但当前为 Animation (1) 且添加了物理载荷（引力/弹簧/接触），自动升级到至少 Basic Motion (2) 或 Motion Analysis (4)
        if (requestedType == null && study.StudyType == (int)swMotionStudyType_e.swMotionStudyTypeAssembly && (hasGravity || hasSprings || hasContacts))
        {
            study.GetSupportedStudyTypes(out int sup);
            requestedType = (sup & ((int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion | (int)swMotionStudyType_e.swMotionStudyTypeNewCosmosMotion)) != 0
                ? (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion
                : (int)swMotionStudyType_e.swMotionStudyTypePhysicalSimulation;
        }

        if (requestedType.HasValue)
        {
            int targetCode = requestedType.Value;
            if (targetCode == (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion)
            {
                MotionEnsureAddInLoaded(doc, ref mgr);
                study = mgr.GetMotionStudy(study.Name) as IMotionStudy ?? study;
                MotionActivateStudy(mgr, study);
            }

            study.GetSupportedStudyTypes(out int supMask);
            if (targetCode == (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion)
            {
                if ((supMask & (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion) != 0)
                    targetCode = (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion;
                else if ((supMask & (int)swMotionStudyType_e.swMotionStudyTypeNewCosmosMotion) != 0)
                    targetCode = (int)swMotionStudyType_e.swMotionStudyTypeNewCosmosMotion;
                else if (string.IsNullOrWhiteSpace(studyType) && !hasDampers && !hasForces && !usePreciseContact.HasValue)
                    targetCode = (int)swMotionStudyType_e.swMotionStudyTypePhysicalSimulation;
                else
                    throw new InvalidOperationException($"当前 SOLIDWORKS 环境不支持 Motion Analysis 多体动力学算例（supportedTypesMask={supMask}）；请检查 SOLIDWORKS Motion 许可证与插件状态。");
            }

            study.StudyType = targetCode;
            MotionActivateStudy(mgr, study);
            Need(study.StudyType == targetCode
                || (targetCode == (int)swMotionStudyType_e.swMotionStudyTypeCosmosMotion && MotionUtil.IsCosmosMotion(study.StudyType)),
                $"切换运动算例类型至 {MotionUtil.StudyTypeName(targetCode)} 未生效（当前类型：{MotionUtil.StudyTypeName(study.StudyType)}）。");
        }
        else if (MotionUtil.IsCosmosMotion(study.StudyType))
        {
            MotionEnsureAddInLoaded(doc, ref mgr);
            study = mgr.GetMotionStudy(study.Name) as IMotionStudy ?? study;
            MotionActivateStudy(mgr, study);
        }

        if (durationSec.HasValue)
        {
            Need(double.IsFinite(durationSec.Value) && durationSec.Value > 0, "durationSec 必须为大于 0 的有限秒数。");
            Need(study.SetDuration(durationSec.Value), $"设置运动算例时长 {durationSec.Value}s 失败。");
        }

        MotionApplyProperties(study, fps, usePreciseContact, contactAccuracy, options);

        var addedMotors = new List<object>();
        foreach (var item in MotionUtil.EnumerateObjects(motors, "motors"))
            addedMotors.Add(MotionAddMotor(doc, asm, documentId, study, item));

        var addedGravity = new List<object>();
        foreach (var item in MotionUtil.EnumerateObjects(gravity, "gravity"))
            addedGravity.Add(MotionAddOrUpdateGravity(doc, asm, documentId, study, item));

        var addedSprings = new List<object>();
        foreach (var item in MotionUtil.EnumerateObjects(springs, "springs"))
            addedSprings.Add(MotionAddSpring(doc, asm, documentId, study, item));

        var addedDampers = new List<object>();
        foreach (var item in MotionUtil.EnumerateObjects(dampers, "dampers"))
            addedDampers.Add(MotionAddDamper(doc, asm, documentId, study, item));

        var addedContacts = new List<object>();
        foreach (var item in MotionUtil.EnumerateObjects(contacts, "contacts"))
            addedContacts.Add(MotionAdd3DContact(doc, asm, documentId, study, item));

        var addedForces = new List<object>();
        foreach (var item in MotionUtil.EnumerateObjects(forces, "forces"))
            addedForces.Add(MotionAddForceOrTorque(doc, asm, documentId, study, item));

        doc.ClearSelection2(true);
        return new
        {
            action = act,
            addedMotors,
            addedGravity,
            addedSprings,
            addedDampers,
            addedContacts,
            addedForces,
            study = MotionDescribeStudy(doc, documentId, study)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionRunCore(
        string documentId,
        string? studyName,
        bool solve,
        int sampleCount,
        double? startTimeSec,
        double? endTimeSec,
        string[]? components,
        string[]? motors,
        string[]? mates,
        bool includeMateReactions,
        double? atTimeSec)
    {
        Need(sampleCount is >= 2 and <= 500, "sampleCount 必须在 2..500 之间。");
        var (doc, asm, mgr) = MotionEnsureManager(documentId, requireMotionAnalysisAddIn: false);
        var study = MotionResolveTargetStudy(mgr, studyName);
        if (MotionUtil.IsCosmosMotion(study.StudyType))
        {
            MotionEnsureAddInLoaded(doc, ref mgr);
            study = mgr.GetMotionStudy(study.Name) as IMotionStudy ?? study;
        }
        MotionActivateStudy(mgr, study);

        double duration = study.GetDuration();
        Need(duration > 0, $"运动算例 \"{study.Name}\" 的总时长必须大于 0。");

        double tStart = startTimeSec ?? 0.0;
        double tEnd = endTimeSec ?? duration;
        Need(double.IsFinite(tStart) && double.IsFinite(tEnd) && tStart >= 0 && tEnd <= duration + 1e-9 && tEnd > tStart,
            $"采样时间区间 [{tStart}, {tEnd}] 无效；须满足 0 <= startTimeSec < endTimeSec <= {duration}。");
        tEnd = Math.Min(tEnd, duration);

        long? solveElapsedMs = null;
        if (solve)
        {
            if (study.IsPlaying) { try { study.Stop(); } catch { } }
            study.SetTime(0.0);
            var sw = Stopwatch.StartNew();
            bool calcOk = study.Calculate();
            sw.Stop();
            solveElapsedMs = sw.ElapsedMilliseconds;
            Need(calcOk, $"运动算例 \"{study.Name}\"（类型：{MotionUtil.StudyTypeName(study.StudyType)}）求解 Calculate() 失败；请检查装配体配合是否过约束、是否存在至少一个固定基准件，以及 Motion 载荷定义是否完整。");
        }

        var times = new double[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            times[i] = tStart + (tEnd - tStart) * i / (sampleCount - 1);

        var targetComps = MotionResolveQueryComponents(asm, documentId, components);
        var targetMotors = MotionResolveQueryMotors(study, documentId, motors);
        var targetMates = (mates is { Length: > 0 } || (includeMateReactions && MotionUtil.IsCosmosMotion(study.StudyType)))
            ? MotionResolveQueryMates(doc, documentId, mates)
            : [];

        object? rawResultsObj = null;
        try { rawResultsObj = study.GetResults(study.StudyType); } catch { }
        var motionRes = rawResultsObj as IMotionStudyResults;
        var cosmosRes = rawResultsObj as ICosmosMotionStudyResults;
        bool isOutOfDate = false;
        if (motionRes != null)
        {
            try { isOutOfDate = motionRes.IsOutOfDate(); } catch { }
        }

        // 先对所有目标组件做一次时间步 SetTime + Transform2 精确采样，既作为 Animation/Basic Motion 的精确读回，也作为 Motion Analysis 的单位与累计转角交叉核验基准
        var sampledPoseByComp = MotionSampleComponentTransforms(study, targetComps, times);

        var componentResults = new List<object>(targetComps.Length);
        foreach (var comp in targetComps)
        {
            sampledPoseByComp.TryGetValue(comp.Name2, out var poseSamples);
            componentResults.Add(MotionExtractComponentKinematics(documentId, comp, times, motionRes, poseSamples));
        }

        var motorResults = new List<object>(targetMotors.Length);
        foreach (var motorFeat in targetMotors)
        {
            motorResults.Add(MotionExtractMotorResults(doc, documentId, motorFeat, times, cosmosRes, sampledPoseByComp));
        }

        var mateReactionResults = new List<object>(targetMates.Length);
        foreach (var (mateFeat, mateObj) in targetMates)
        {
            mateReactionResults.Add(MotionExtractMateReactionResults(documentId, mateFeat, mateObj, times, motionRes, cosmosRes));
        }

        double parkTime = atTimeSec ?? tEnd;
        if (parkTime >= 0 && parkTime <= duration)
        {
            try { study.SetTime(parkTime); doc.GraphicsRedraw2(); } catch { }
        }

        int? fps = null;
        try { fps = (study.GetProperties(study.StudyType) as IMotionStudyProperties)?.GetFrameRate(); } catch { }

        return new
        {
            studyName = study.Name,
            handle = MotionPackCom(study, documentId),
            studyType = study.StudyType,
            studyTypeName = MotionUtil.StudyTypeName(study.StudyType),
            durationSec = duration,
            fps,
            solved = solve,
            solveElapsedMs,
            isOutOfDate,
            resultsHandle = rawResultsObj != null ? MotionPackCom(rawResultsObj, documentId) : null,
            sampleCount,
            startTimeSec = tStart,
            endTimeSec = tEnd,
            currentTimeSec = study.GetTime(),
            timesSec = times,
            units = new
            {
                time = "s",
                length = "mm",
                linearVelocity = "mm/s",
                linearAcceleration = "mm/s^2",
                angle = "deg",
                angularVelocity = "deg/s",
                rotationalSpeed = "RPM",
                angularAcceleration = "deg/s^2",
                force = "N",
                torque = "Nm",
                power = "W"
            },
            components = componentResults,
            motors = motorResults,
            mateReactionCount = mateReactionResults.Count,
            mateReactions = mateReactionResults
        };
    }

    // ---------------- Add-In & Study Manager Helpers ----------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    (IModelDoc2 doc, IAssemblyDoc asm, IMotionStudyManager mgr) MotionEnsureManager(string documentId, bool requireMotionAnalysisAddIn)
    {
        var docCheck = Document(documentId, active: false);
        Need(docCheck.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY,
            "SOLIDWORKS Motion 运动算例分析仅支持装配体（assembly）文档。");

        var doc = Document(documentId, active: true);
        var asm = doc as IAssemblyDoc ?? throw new InvalidOperationException("当前文档不是有效的装配体接口 IAssemblyDoc。");

        if (requireMotionAnalysisAddIn)
            MotionLoadAddInDll();

        var mgr = doc.Extension.GetMotionStudyManager() as IMotionStudyManager;
        if (mgr == null)
        {
            if (!App.Visible) App.Visible = true;
            Activate(documentId);
            mgr = doc.Extension.GetMotionStudyManager() as IMotionStudyManager;
        }
        Need(mgr != null, "无法获取 IMotionStudyManager；请确认装配体文档已在 SOLIDWORKS 窗口中打开并处于激活状态。");
        return (doc, asm, mgr!);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void MotionEnsureAddInLoaded(IModelDoc2 doc, ref IMotionStudyManager mgr)
    {
        MotionLoadAddInDll();
        if (doc.Extension.GetMotionStudyManager() is IMotionStudyManager refreshed)
            mgr = refreshed;
    }

    const string FallbackMotionClsid = "{AAA617DC-B47F-4C15-94D4-268597EF8534}";

    static string ResolveMotionClsid()
    {
        string? byProgId = SwCompatibility.RegisteredClass("SolidWorks.Motion")?.ToUpperInvariant()
            ?? SwCompatibility.RegisteredClass("COSMOSMotion.Addin")?.ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(byProgId)) return byProgId;

        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{FallbackMotionClsid}\InprocServer32");
            if (key != null) return FallbackMotionClsid;
        }
        catch { }

        return FallbackMotionClsid;
    }

    void MotionLoadAddInDll()
    {
        string swDir = MotionResolveSwInstallDir();
        string cmotionDll = Path.Combine(swDir, "cmotionsw.dll");
        Need(File.Exists(cmotionDll), $"未找到 SOLIDWORKS Motion 插件库：{cmotionDll}");

        // cmotionswapi.dll is managed by cmotionsw.dll, not a separate user add-in.
        int loadErr = LoadOptionalAddIn(ResolveMotionClsid(), cmotionDll);
        Need(loadErr is (int)swLoadAddinError_e.swSuccess or (int)swLoadAddinError_e.swAddinAlreadyLoaded,
            $"加载 SOLIDWORKS Motion 插件（cmotionsw.dll）失败：{MotionUtil.EnumName<swLoadAddinError_e>(loadErr)}；请检查安装和 COSMOSMotion 许可状态。");
    }

    static string MotionResolveSwInstallDir() => SwCompatibility.InstallDir;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string[] MotionGetStudyNames(IMotionStudyManager mgr)
    {
        try
        {
            if (mgr.GetMotionStudyNames() is Array a)
                return a.Cast<object?>().Select(x => x?.ToString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToArray();
        }
        catch { }
        return [];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool MotionTryFindStudy(IMotionStudyManager mgr, string name, out IMotionStudy? study)
    {
        var direct = mgr.GetMotionStudy(name) as IMotionStudy;
        if (direct != null) { study = direct; return true; }
        foreach (var existing in MotionGetStudyNames(mgr))
        {
            if (string.Equals(existing, name, StringComparison.OrdinalIgnoreCase) && mgr.GetMotionStudy(existing) is IMotionStudy s)
            {
                study = s;
                return true;
            }
        }
        study = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IMotionStudy MotionFindStudy(IMotionStudyManager mgr, string name)
    {
        if (MotionTryFindStudy(mgr, name, out var study) && study != null)
            return study;
        var existing = MotionGetStudyNames(mgr);
        throw new ArgumentException($"未找到运动算例 \"{name}\"；当前已有算例：[{string.Join(", ", existing)}]。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IMotionStudy MotionResolveTargetStudy(IMotionStudyManager mgr, string? studyName)
    {
        if (!string.IsNullOrWhiteSpace(studyName))
            return MotionFindStudy(mgr, studyName!);

        var names = MotionGetStudyNames(mgr);
        Need(names.Length > 0, "当前装配体没有任何运动算例；请先调用 sw_motion_setup(action=\"create\") 创建。");
        foreach (var n in names)
        {
            if (mgr.GetMotionStudy(n) is IMotionStudy s && s.IsActive)
                return s;
        }
        return mgr.GetMotionStudy(names[0]) as IMotionStudy
            ?? throw new InvalidOperationException($"无法读取运动算例 \"{names[0]}\"。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MotionActivateStudy(IMotionStudyManager mgr, IMotionStudy study)
    {
        if (!study.IsActive)
        {
            if (!study.Activate())
                mgr.ActivateMotionStudy(study.Name);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IFeature[] MotionGetFeatures(IMotionStudy study)
    {
        try
        {
            if (study.GetMotionFeatures() is Array a)
                return a.OfType<IFeature>().ToArray();
        }
        catch { }
        return [];
    }

    object? MotionPackCom(object? value, string? owner = null)
    {
        if (value == null) return null;
        if (!Marshal.IsComObject(value)) return Pack(value, owner);
        var basePacked = Pack(value, owner);
        var supported = new List<string>();
        foreach (var name in MotionPackExtraInterfaces)
        {
            if (catalog.Interfaces.TryGetValue(name, out var t) && t.IsInstanceOfType(value) && !supported.Contains(name))
                supported.Add(name);
        }
        foreach (var (name, t) in catalog.Interfaces)
        {
            if (supported.Count >= 12) break;
            if (!supported.Contains(name) && (name is "IFeature" or "IComponent2" or "IEntity" or "IFace2" or "IEdge" or "IVertex") && t.IsInstanceOfType(value))
                supported.Add(name);
        }
        _ = basePacked;
        return new { @ref = Ref(value, owner), interfaces = supported };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MotionApplyProperties(
        IMotionStudy study,
        int? fps,
        bool? usePreciseContact,
        int? contactAccuracy,
        JsonElement options)
    {
        int stype = study.StudyType;
        var rawProps = study.GetProperties(stype);
        if (rawProps == null) return;

        int? effectiveFps = fps ?? (options.ValueKind == JsonValueKind.Object ? MotionUtil.OptionalInt(options, "fps") : null);
        if (effectiveFps.HasValue && rawProps is IMotionStudyProperties mp)
        {
            Need(effectiveFps.Value is >= 1 and <= 10000, "fps 必须在 1..10000 之间。");
            Need(mp.SetFrameRate(effectiveFps.Value), $"设置帧率 {effectiveFps.Value} FPS 失败。");
        }

        if (rawProps is ICosmosMotionStudyProperties cp && MotionUtil.IsCosmosMotion(stype))
        {
            bool? precise = usePreciseContact ?? (options.ValueKind == JsonValueKind.Object ? MotionUtil.OptionalBool(options, "usePreciseContact") : null);
            if (precise.HasValue) cp.UsePreciseContact = precise.Value;

            int? contactRes = contactAccuracy ?? (options.ValueKind == JsonValueKind.Object ? MotionUtil.OptionalInt(options, "contactResolution3D") : null);
            if (contactRes.HasValue) cp.ContactResolution3D = contactRes.Value;

            if (options.ValueKind == JsonValueKind.Object)
            {
                if (MotionUtil.OptionalBool(options, "animateDuringSimulation") is { } anim) cp.AnimateDuringSimulation = anim;
                if (MotionUtil.OptionalBool(options, "deleteRedundantConstraints") is { } delRed) cp.DeleteRedundantConstraints = delRed;
                if (MotionUtil.OptionalBool(options, "makeAllMatesFlexible") is { } flex) cp.MakeAllMatesFlexible = flex;
                if (MotionUtil.OptionalString(options, "integratorType") is { } intg) cp.IntegratorType = MotionUtil.ParseIntegratorType(intg);
                if (MotionUtil.OptionalInt(options, "maxIterations") is { } maxIt && maxIt > 0) cp.MaxIterations = maxIt;
                if (MotionUtil.OptionalDouble(options, "errorTolerance") is { } errTol && errTol > 0) cp.ErrorTolerance = errTol;
                if (MotionUtil.OptionalDouble(options, "minStepSize") is { } minStep && minStep > 0) cp.MinStepSize = minStep;
                if (MotionUtil.OptionalDouble(options, "maxStepSize") is { } maxStep && maxStep > 0) cp.MaxStepSize = maxStep;
                if (MotionUtil.OptionalInt(options, "jacobianEval") is { } jac && jac >= 0) cp.JacobianEval = jac;
            }
        }
        else if (rawProps is IPhysicalSimulationMotionStudyProperties pp && stype == (int)swMotionStudyType_e.swMotionStudyTypePhysicalSimulation)
        {
            int? geoAcc = contactAccuracy ?? (options.ValueKind == JsonValueKind.Object ? MotionUtil.OptionalInt(options, "geometricAccuracy") : null);
            if (geoAcc.HasValue) pp.GeometricAccuracy = geoAcc.Value;
            if (options.ValueKind == JsonValueKind.Object && MotionUtil.OptionalInt(options, "mateAccuracy") is { } mateAcc)
                pp.MateAccuracy = mateAcc;
        }
    }
}

internal static partial class MotionUtil
{
    public static bool IsCosmosMotion(int studyType)
        => (studyType & (4 | 8 | 16)) != 0;

    public static int ParseStudyType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "animation" or "assembly" => 1, // swMotionStudyTypeAssembly
        "basic_motion" or "basic" or "physical_simulation" => 2, // swMotionStudyTypePhysicalSimulation
        "motion_analysis" or "cosmos_motion" or "analysis" => 4, // swMotionStudyTypeCosmosMotion
        _ => throw new ArgumentException($"不支持的 studyType \"{value}\"；支持 animation / basic_motion / motion_analysis。")
    };

    public static string StudyTypeName(int code) => code switch
    {
        1 => "animation",
        2 => "basic_motion",
        4 or 8 or 16 => "motion_analysis",
        _ => $"unknown({code})"
    };

    public static string[] SupportedTypeNames(int mask)
    {
        var list = new List<string>(3);
        if ((mask & 1) != 0) list.Add("animation");
        if ((mask & 2) != 0) list.Add("basic_motion");
        if ((mask & (4 | 8 | 16)) != 0) list.Add("motion_analysis");
        return list.ToArray();
    }

    public static int ParseIntegratorType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "gstiff" => 1,
        "wstiff" => 2,
        "si2_gstiff" or "si2" => 3,
        _ => throw new ArgumentException($"不支持的 integratorType \"{value}\"；支持 gstiff / wstiff / si2_gstiff。")
    };

    public static int ParseContactMaterial(string value) => value.Trim().ToLowerInvariant() switch
    {
        "none" => (int)swMotionMat_e.swMotionMatNone,
        "acrylic" => (int)swMotionMat_e.swMotionMatAcrylic,
        "aluminum" or "aluminum_dry" => (int)swMotionMat_e.swMotionMatAluminumDry,
        "aluminum_greasy" => (int)swMotionMat_e.swMotionMatAluminumGreasy,
        "nylon" => (int)swMotionMat_e.swMotionMatNylon,
        "rubber" or "rubber_dry" => (int)swMotionMat_e.swMotionMatRubberDry,
        "rubber_greasy" => (int)swMotionMat_e.swMotionMatRubberGreasy,
        "steel_dry" or "steel" => (int)swMotionMat_e.swMotionMatSteelDry,
        "steel_greasy" => (int)swMotionMat_e.swMotionMatSteelGreasy,
        _ => throw new ArgumentException($"不支持的接触材料 \"{value}\"；支持 steel_dry/steel_greasy/aluminum_dry/aluminum_greasy/acrylic/nylon/rubber_dry/rubber_greasy/none。")
    };

    public static int ToBasicMotionMaterial(int motionMatId) => motionMatId switch
    {
        (int)swMotionMat_e.swMotionMatAcrylic => (int)swCosmosWorksMat.swCosmosWorksMatAcrylic,
        (int)swMotionMat_e.swMotionMatAluminumDry or (int)swMotionMat_e.swMotionMatAluminumGreasy => (int)swCosmosWorksMat.swCosmosWorksMatAluminum,
        (int)swMotionMat_e.swMotionMatNylon => (int)swCosmosWorksMat.swCosmosWorksMatNylon,
        (int)swMotionMat_e.swMotionMatRubberDry or (int)swMotionMat_e.swMotionMatRubberGreasy => (int)swCosmosWorksMat.swCosmosWorksMatRubber,
        (int)swMotionMat_e.swMotionMatSteelDry or (int)swMotionMat_e.swMotionMatSteelGreasy => (int)swCosmosWorksMat.swCosmosWorksMatSteel,
        _ => (int)swCosmosWorksMat.swCosmosWorksMatNone
    };

    public static string FormatContactMaterial(int id) => id >= 1000
        ? EnumName<swMotionMat_e>(id)
        : EnumName<swCosmosWorksMat>(id);

    public static bool HasItems(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Object => true,
        JsonValueKind.Array => el.GetArrayLength() > 0,
        _ => false
    };

    public static IEnumerable<JsonElement> EnumerateObjects(JsonElement el, string paramName)
    {
        if (el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            yield break;
        if (el.ValueKind == JsonValueKind.Object)
        {
            yield return el;
            yield break;
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"{paramName} 数组元素必须是 JSON 对象。");
                yield return item;
            }
            yield break;
        }
        throw new ArgumentException($"{paramName} 必须是 JSON 对象或对象数组。");
    }

    public static string? OptionalString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    public static bool? OptionalBool(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;

    public static int? OptionalInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int v))
            throw new ArgumentException($"{prop} 必须是整数。");
        return v;
    }

    public static double? OptionalDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number)
            throw new ArgumentException($"{prop} 必须是数值。");
        double v = el.GetDouble();
        if (!double.IsFinite(v))
            throw new ArgumentException($"{prop} 必须是有限数值。");
        return v;
    }

    public static double RequiredDouble(JsonElement obj, string prop)
        => OptionalDouble(obj, prop) ?? throw new ArgumentException($"缺少必需数值参数 {prop}。");

    public static string[] ReadStringArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"缺少字符串数组参数 {prop}。");
        return el.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
    }

    public static string EnumName<TEnum>(int code) where TEnum : struct, Enum
        => Enum.IsDefined(typeof(TEnum), code) ? $"{Enum.GetName(typeof(TEnum), code)} ({code})" : code.ToString();

    public static T? SafeGet<T>(Func<T> getter)
    {
        try { return getter(); }
        catch { return default; }
    }
}
