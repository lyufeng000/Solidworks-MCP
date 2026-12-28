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

    // ---------------- Study Description & Properties ----------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionDescribeStudy(IModelDoc2 doc, string documentId, IMotionStudy study)
    {
        int stype = study.StudyType;
        study.GetSupportedStudyTypes(out int supMask);

        object? rawProps = null;
        try { rawProps = study.GetProperties(stype); } catch { }
        var baseProps = rawProps as IMotionStudyProperties;
        int? fps = null;
        try { fps = baseProps?.GetFrameRate(); } catch { }

        object? typeProperties = null;
        if (rawProps is ICosmosMotionStudyProperties cp && MotionUtil.IsCosmosMotion(stype))
        {
            typeProperties = new
            {
                handle = MotionPackCom(cp, documentId),
                usePreciseContact = MotionUtil.SafeGet(() => cp.UsePreciseContact),
                contactResolution3D = MotionUtil.SafeGet(() => cp.ContactResolution3D),
                integratorType = MotionUtil.SafeGet(() => cp.IntegratorType),
                integratorTypeName = MotionUtil.EnumName<swMotionIntegratorType_e>(MotionUtil.SafeGet(() => cp.IntegratorType)),
                maxIterations = MotionUtil.SafeGet(() => cp.MaxIterations),
                errorTolerance = MotionUtil.SafeGet(() => cp.ErrorTolerance),
                minStepSize = MotionUtil.SafeGet(() => cp.MinStepSize),
                maxStepSize = MotionUtil.SafeGet(() => cp.MaxStepSize),
                animateDuringSimulation = MotionUtil.SafeGet(() => cp.AnimateDuringSimulation),
                deleteRedundantConstraints = MotionUtil.SafeGet(() => cp.DeleteRedundantConstraints),
                makeAllMatesFlexible = MotionUtil.SafeGet(() => cp.MakeAllMatesFlexible)
            };
        }
        else if (rawProps is IPhysicalSimulationMotionStudyProperties pp && stype == (int)swMotionStudyType_e.swMotionStudyTypePhysicalSimulation)
        {
            typeProperties = new
            {
                handle = MotionPackCom(pp, documentId),
                geometricAccuracy = MotionUtil.SafeGet(() => pp.GeometricAccuracy),
                mateAccuracy = MotionUtil.SafeGet(() => pp.MateAccuracy)
            };
        }
        else if (rawProps != null)
        {
            typeProperties = new { handle = MotionPackCom(rawProps, documentId) };
        }

        bool? isOutOfDate = null;
        try
        {
            if (study.GetResults(stype) is IMotionStudyResults res)
                isOutOfDate = res.IsOutOfDate();
        }
        catch { }

        var features = MotionGetFeatures(study)
            .Select((f, idx) => MotionDescribeFeature(documentId, idx, f))
            .ToArray();

        _ = doc;
        return new
        {
            name = study.Name,
            active = study.IsActive,
            isPlaying = study.IsPlaying,
            handle = MotionPackCom(study, documentId),
            studyType = stype,
            studyTypeName = MotionUtil.StudyTypeName(stype),
            supportedStudyTypes = MotionUtil.SupportedTypeNames(supMask),
            durationSec = study.GetDuration(),
            currentTimeSec = study.GetTime(),
            fps,
            playMode = study.PlayMode,
            playModeName = MotionUtil.EnumName<swAnimationPlayMode_e>(study.PlayMode),
            isOutOfDate,
            externalMotorsCount = MotionUtil.SafeGet(() => study.GetNumOfExternalMotors()),
            externalForcesCount = MotionUtil.SafeGet(() => study.GetNumOfExternalForces()),
            properties = typeProperties,
            motionFeatureCount = features.Length,
            motionFeatures = features
        };
    }

    object MotionDescribeFeature(string documentId, int index, IFeature feat)
    {
        string typeName = "";
        try { typeName = feat.GetTypeName2() ?? ""; } catch { }
        bool suppressed = false;
        try { suppressed = IsFeatureSuppressed(feat); } catch { }

        object? def = null;
        try { def = feat.GetDefinition(); } catch { }

        object? details = def switch
        {
            ISimulationMotorFeatureData m => new
            {
                category = "motor",
                motorType = m.MotorType,
                motorTypeName = m.MotorType == (int)swSimulationMotorType_e.swSimulationRotaryMotor ? "rotary" : "linear",
                motionType = m.MotionType,
                motionTypeName = MotionUtil.EnumName<swSimulationMotorMotionType_e>(m.MotionType),
                driveType = m.DriveType,
                driveTypeName = MotionUtil.EnumName<swSimulationMotorDriveType_e>(m.DriveType),
                reverse = m.ReverseDirection,
                speedRpm = m.MotorType == (int)swSimulationMotorType_e.swSimulationRotaryMotor && MotionUtil.SafeGet(() => (double?)m.Velocity) is { } rvRpm ? (double?)(rvRpm * 30.0 / Math.PI) : null,
                speedDegPerSec = m.MotorType == (int)swSimulationMotorType_e.swSimulationRotaryMotor && MotionUtil.SafeGet(() => (double?)m.Velocity) is { } rvDeg ? (double?)(rvDeg * 180.0 / Math.PI) : null,
                speedMmPerSec = m.MotorType != (int)swSimulationMotorType_e.swSimulationRotaryMotor && MotionUtil.SafeGet(() => (double?)m.Velocity) is { } lvMm ? (double?)(lvMm * 1000.0) : null,
                displacementDeg = m.MotorType == (int)swSimulationMotorType_e.swSimulationRotaryMotor && MotionUtil.SafeGet(() => (double?)m.Magnitude) is { } rmDeg ? (double?)(rmDeg * 180.0 / Math.PI) : null,
                displacementMm = m.MotorType != (int)swSimulationMotorType_e.swSimulationRotaryMotor && MotionUtil.SafeGet(() => (double?)m.Magnitude) is { } lmMm ? (double?)(lmMm * 1000.0) : null,
                rawVelocitySi = MotionUtil.SafeGet(() => m.Velocity),
                rawMagnitudeSi = MotionUtil.SafeGet(() => m.Magnitude),
                rawVelocity = MotionUtil.SafeGet(() => m.Velocity),
                rawMagnitude = MotionUtil.SafeGet(() => m.Magnitude),
                expression = MotionUtil.SafeGet(() => m.Expression),
                definitionHandle = MotionPackCom(m, documentId)
            },
            ISimulationGravityFeatureData g => new
            {
                category = "gravity",
                axis = g.Axis,
                axisName = MotionUtil.EnumName<swSimulationGravityAxisName_e>(g.Axis),
                reverse = g.ReverseDirection,
                strengthMS2 = g.Strength,
                strengthMmPerSec2 = g.Strength * 1000.0,
                definitionHandle = MotionPackCom(g, documentId)
            },
            ISimulationSpringFeatureData sp => new
            {
                category = "spring",
                springType = sp.Type,
                springTypeName = sp.Type == (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? "torsional" : "linear",
                stiffnessNPerMm = sp.Type == (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? (double?)null : sp.SpringConstant / 1000.0,
                stiffnessNmPerDeg = sp.Type == (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? (double?)(sp.SpringConstant * Math.PI / 180.0) : null,
                freeLengthMm = sp.Type == (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? (double?)null : sp.FreeLength * 1000.0,
                freeAngleDeg = sp.Type == (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? (double?)(sp.FreeAngle * 180.0 / Math.PI) : null,
                hasDamper = sp.HasDamper,
                dampingNPerMmPerSec = sp.HasDamper && sp.Type != (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? (double?)(sp.DampingConstant / 1000.0) : null,
                dampingNmPerDegPerSec = sp.HasDamper && sp.Type == (int)swSimulationSpringType_e.swSimulationSpring_Torsional ? (double?)(sp.DampingConstant * Math.PI / 180.0) : null,
                definitionHandle = MotionPackCom(sp, documentId)
            },
            ISimulationLinearSpringFeatureData lsp => new
            {
                category = "spring",
                springTypeName = "linear",
                stiffnessNPerMm = lsp.SpringConstant / 1000.0,
                freeLengthMm = lsp.FreeLength * 1000.0,
                definitionHandle = MotionPackCom(lsp, documentId)
            },
            ISimulationDamperFeatureData dm => new
            {
                category = "damper",
                damperType = dm.Type,
                damperTypeName = dm.Type == (int)swSimulationDamperType_e.swSimulationDamper_Torsional ? "torsional" : "linear",
                dampingNPerMmPerSec = dm.Type == (int)swSimulationDamperType_e.swSimulationDamper_Torsional ? (double?)null : dm.DampingConstant / 1000.0,
                dampingNmPerDegPerSec = dm.Type == (int)swSimulationDamperType_e.swSimulationDamper_Torsional ? (double?)(dm.DampingConstant * Math.PI / 180.0) : null,
                exponent = dm.ExponentOfDamperForceExpression,
                definitionHandle = MotionPackCom(dm, documentId)
            },
            ISimulation3DContactFeatureData ct => new
            {
                category = "contact_3d",
                specifyMaterial = ct.SpecifyMaterial,
                materialId0 = ct.SpecifyMaterial ? MotionUtil.SafeGet(() => (int?)ct.MaterialID[0]) : null,
                materialId1 = ct.SpecifyMaterial ? MotionUtil.SafeGet(() => (int?)ct.MaterialID[1]) : null,
                materialName0 = ct.SpecifyMaterial && MotionUtil.SafeGet(() => (int?)ct.MaterialID[0]) is { } m0 ? MotionUtil.FormatContactMaterial(m0) : null,
                materialName1 = ct.SpecifyMaterial && MotionUtil.SafeGet(() => (int?)ct.MaterialID[1]) is { } m1 ? MotionUtil.FormatContactMaterial(m1) : null,
                frictionOption = ct.FrictionOption,
                frictionOptionName = MotionUtil.EnumName<swMotionContactFrictionType_e>(ct.FrictionOption),
                staticFrictionCoeff = ct.StaticFrictionCoefficient,
                dynamicFrictionCoeff = ct.DynamicFrictionCoefficient,
                useRestitution = ct.UseRestitutionCoefficient,
                restitutionCoeff = ct.RestitutionCoefficient,
                stiffnessNPerMm = ct.Stiffness / 1000.0,
                definitionHandle = MotionPackCom(ct, documentId)
            },
            ISimulationForceFeatureData fc => new
            {
                category = fc.ForceType == (int)swSimulationForceType_e.swSimulationForce_Torque ? "torque" : "force",
                forceType = fc.ForceType,
                actionType = fc.ActionType,
                functionType = fc.ForceFunctionType,
                functionTypeName = MotionUtil.EnumName<swSimulationForceFunctionType_e>(fc.ForceFunctionType),
                constantValue = fc.FunctionConstantValue,
                unit = fc.ForceType == (int)swSimulationForceType_e.swSimulationForce_Torque ? "Nm" : "N",
                reverse = fc.ReverseDirection,
                definitionHandle = MotionPackCom(fc, documentId)
            },
            _ => def != null ? new { definitionHandle = MotionPackCom(def, documentId) } : null
        };

        return new
        {
            index,
            name = feat.Name,
            type = typeName,
            suppressed,
            handle = MotionPackCom(feat, documentId),
            details
        };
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

    // ---------------- Feature Creation Helpers ----------------

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionAddMotor(IModelDoc2 doc, IAssemblyDoc asm, string documentId, IMotionStudy study, JsonElement item)
    {
        string kind = (MotionUtil.OptionalString(item, "kind") ?? MotionUtil.OptionalString(item, "type") ?? "rotary").Trim().ToLowerInvariant();
        bool isRotary = kind switch
        {
            "rotary" or "rotational" or "rotary_motor" => true,
            "linear" or "translational" or "linear_motor" => false,
            _ => throw new ArgumentException($"不支持的马达类型 \"{kind}\"；支持 rotary / linear。")
        };

        string? entityHandle = MotionUtil.OptionalString(item, "entity");
        string? locationHandle = MotionUtil.OptionalString(item, "location");
        string? directionHandle = MotionUtil.OptionalString(item, "direction");
        string? primaryHandle = entityHandle ?? locationHandle ?? directionHandle;
        Need(!string.IsNullOrWhiteSpace(primaryHandle), "马达必须提供 entity（圆柱面/圆边/直边/平面等句柄）。");

        var (primaryObj, primarySelectHandle) = MotionResolveAssemblyEntity(asm, documentId, primaryHandle!, "马达驱动实体");
        object? locationObj = !string.IsNullOrWhiteSpace(locationHandle)
            ? MotionResolveAssemblyEntity(asm, documentId, locationHandle!, "马达作用位置").raw
            : null;
        object? dirObj = !string.IsNullOrWhiteSpace(directionHandle)
            ? MotionResolveAssemblyEntity(asm, documentId, directionHandle!, "马达方向参考").raw
            : null;

        doc.ClearSelection2(true);
        if (primarySelectHandle != null)
            Select(documentId, [primarySelectHandle], 0, false);

        int featType = isRotary
            ? (int)swFeatureNameID_e.swFmAEMRotationalMotor
            : (int)swFeatureNameID_e.swFmAEMLinearMotor;

        var motorData = study.CreateDefinition(featType) as ISimulationMotorFeatureData
            ?? throw new InvalidOperationException("CreateDefinition 未能创建马达特征数据对象；请确认目标运动算例处于激活状态。");

        if (locationObj != null)
        {
            try { motorData.Location = locationObj; } catch { }
        }
        else if (motorData.Location == null)
        {
            try { motorData.Location = primaryObj; } catch { }
        }

        object effectiveDir = dirObj ?? primaryObj;
        try { motorData.DirectionReference = effectiveDir; } catch { }

        if (MotionUtil.OptionalString(item, "relativeComponent") is { } relHandle)
        {
            var relComp = Resolve(relHandle) as IComponent2
                ?? throw new ArgumentException($"relativeComponent（{relHandle}）必须是 IComponent2 组件句柄。");
            motorData.RelativeComponent = (Component2)relComp;
        }

        bool reverse = MotionUtil.OptionalBool(item, "reverse") ?? false;
        motorData.ReverseDirection = reverse;

        string profile = (MotionUtil.OptionalString(item, "profile") ?? MotionUtil.OptionalString(item, "motionType") ?? "constant").Trim().ToLowerInvariant();
        object profileSummary;
        switch (profile)
        {
            case "constant":
            {
                if (isRotary)
                {
                    double rpm = MotionUtil.OptionalDouble(item, "speedRpm")
                        ?? (MotionUtil.OptionalDouble(item, "speedDegPerSec") is { } dps ? dps / 6.0
                            : (MotionUtil.OptionalDouble(item, "speedRadPerSec") is { } rps ? rps * 30.0 / Math.PI
                                : throw new ArgumentException("旋转恒速马达必须提供 speedRpm（或 speedDegPerSec / speedRadPerSec）。")));
                    Need(double.IsFinite(rpm), "speedRpm 必须是有限数值。");
                    double omegaRadPerSec = rpm * (Math.PI / 30.0); // SI: rad/s
                    motorData.ConstantSpeedMotor(omegaRadPerSec);
                    profileSummary = new { profile = "constant", speedRpm = rpm, speedDegPerSec = rpm * 6.0, speedRadPerSec = omegaRadPerSec };
                }
                else
                {
                    double mmPerSec = MotionUtil.OptionalDouble(item, "speedMmPerSec")
                        ?? (MotionUtil.OptionalDouble(item, "speedMS") is { } ms ? ms * 1000.0
                            : throw new ArgumentException("线性恒速马达必须提供 speedMmPerSec。"));
                    Need(double.IsFinite(mmPerSec), "speedMmPerSec 必须是有限数值。");
                    double velMS = mmPerSec / 1000.0; // SI: m/s
                    motorData.ConstantSpeedMotor(velMS);
                    profileSummary = new { profile = "constant", speedMmPerSec = mmPerSec, speedMS = velMS };
                }
                break;
            }
            case "oscillating" or "harmonic":
            {
                double freqHz = MotionUtil.RequiredDouble(item, "frequencyHz");
                Need(freqHz > 0, "振荡马达 frequencyHz 必须大于 0。");
                if (isRotary)
                {
                    double ampDeg = MotionUtil.OptionalDouble(item, "amplitudeDeg")
                        ?? (MotionUtil.OptionalDouble(item, "amplitudeRad") is { } ar ? ar * 180.0 / Math.PI
                            : throw new ArgumentException("旋转振荡马达必须提供 amplitudeDeg。"));
                    double ampRad = ampDeg * (Math.PI / 180.0); // SI: rad
                    motorData.OscillatingMotor(ampRad, freqHz);
                    profileSummary = new { profile = "oscillating", amplitudeDeg = ampDeg, amplitudeRad = ampRad, frequencyHz = freqHz };
                }
                else
                {
                    double ampMm = MotionUtil.OptionalDouble(item, "amplitudeMm")
                        ?? (MotionUtil.OptionalDouble(item, "amplitudeM") is { } am ? am * 1000.0
                            : throw new ArgumentException("线性振荡马达必须提供 amplitudeMm。"));
                    double ampM = ampMm / 1000.0; // SI: m
                    motorData.OscillatingMotor(ampM, freqHz);
                    profileSummary = new { profile = "oscillating", amplitudeMm = ampMm, amplitudeM = ampM, frequencyHz = freqHz };
                }
                break;
            }
            case "distance" or "step":
            {
                double startSec = MotionUtil.OptionalDouble(item, "startTimeSec") ?? 0.0;
                double stepDurSec = MotionUtil.OptionalDouble(item, "durationSec")
                    ?? MotionUtil.OptionalDouble(item, "stepDurationSec")
                    ?? study.GetDuration();
                Need(startSec >= 0 && stepDurSec > 0, "步进/位移马达需满足 startTimeSec >= 0 且 durationSec > 0。");
                if (isRotary)
                {
                    double dispDeg = MotionUtil.OptionalDouble(item, "displacementDeg")
                        ?? (MotionUtil.OptionalDouble(item, "displacementRad") is { } dr ? dr * 180.0 / Math.PI
                            : throw new ArgumentException("旋转位移马达必须提供 displacementDeg。"));
                    double dispRad = dispDeg * (Math.PI / 180.0); // SI: rad
                    motorData.DistanceMotor(dispRad, startSec, stepDurSec);
                    profileSummary = new { profile = "distance", displacementDeg = dispDeg, displacementRad = dispRad, startTimeSec = startSec, durationSec = stepDurSec };
                }
                else
                {
                    double dispMm = MotionUtil.OptionalDouble(item, "displacementMm")
                        ?? (MotionUtil.OptionalDouble(item, "displacementM") is { } dm ? dm * 1000.0
                            : throw new ArgumentException("线性位移马达必须提供 displacementMm。"));
                    double dispM = dispMm / 1000.0; // SI: m
                    motorData.DistanceMotor(dispM, startSec, stepDurSec);
                    profileSummary = new { profile = "distance", displacementMm = dispMm, displacementM = dispM, startTimeSec = startSec, durationSec = stepDurSec };
                }
                break;
            }
            case "expression" or "function":
            {
                string expr = MotionUtil.OptionalString(item, "expression")
                    ?? throw new ArgumentException("profile=expression 时必须提供 expression 字符串。");
                string driveStr = (MotionUtil.OptionalString(item, "driveType") ?? "velocity").Trim().ToLowerInvariant();
                int driveCode = driveStr switch
                {
                    "displacement" => (int)swSimulationMotorDriveType_e.swSimulationMotorDrive_Displacement,
                    "velocity" => (int)swSimulationMotorDriveType_e.swSimulationMotorDrive_Velocity,
                    "acceleration" => (int)swSimulationMotorDriveType_e.swSimulationMotorDrive_Acceleration,
                    _ => throw new ArgumentException($"不支持的 driveType \"{driveStr}\"；支持 displacement/velocity/acceleration。")
                };
                motorData.MotionType = (int)swSimulationMotorMotionType_e.swSimulationMotorMotion_Function;
                motorData.DriveType = driveCode;
                motorData.Expression = expr;
                profileSummary = new { profile = "expression", driveType = driveStr, expression = expr };
                break;
            }
            default:
                throw new ArgumentException($"不支持的马达运动规律 \"{profile}\"；支持 constant/oscillating/distance/expression。");
        }

        var feat = study.CreateFeature(motorData) as IFeature;
        if (feat == null)
        {
            // 若首次仅绑定了 DirectionReference 导致失败，尝试显式补齐 LoadReferences 重试
            try { motorData.LoadReferences = new object[] { new DispatchWrapper(primaryObj) }; } catch { }
            feat = study.CreateFeature(motorData) as IFeature;
        }
        Need(feat != null, $"创建 {(isRotary ? "旋转" : "线性")}马达失败；请确认驱动几何（如浮动转子上的装配上下文圆柱面/圆边/直边）有效且对应组件未被固定。");

        if (MotionUtil.OptionalString(item, "name") is { } customName && !string.IsNullOrWhiteSpace(customName))
            feat!.Name = customName;

        return new
        {
            kind = isRotary ? "rotary" : "linear",
            name = feat!.Name,
            reverse,
            profile = profileSummary,
            handle = MotionPackCom(feat, documentId),
            definitionHandle = MotionPackCom(motorData, documentId)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionAddOrUpdateGravity(IModelDoc2 doc, IAssemblyDoc asm, string documentId, IMotionStudy study, JsonElement item)
    {
        double strengthMS2 = MotionUtil.OptionalDouble(item, "strengthMS2")
            ?? (MotionUtil.OptionalDouble(item, "strengthMmPerSec2") is { } mmS2 ? mmS2 / 1000.0 : 9.80665);
        Need(double.IsFinite(strengthMS2) && strengthMS2 > 0, "引力强度必须大于 0（方向翻转请用 reverse=true）。");

        bool reverse = MotionUtil.OptionalBool(item, "reverse") ?? false;
        string? refHandle = MotionUtil.OptionalString(item, "reference");
        string? axisText = MotionUtil.OptionalString(item, "axis");

        // 一个算例仅允许一个 Gravity 特征：若已存在则更新其定义
        var existingFeat = MotionGetFeatures(study)
            .FirstOrDefault(f => string.Equals(MotionUtil.SafeGet(() => f.GetTypeName2()), "AEMGravity", StringComparison.OrdinalIgnoreCase)
                              || f.GetDefinition() is ISimulationGravityFeatureData);

        ISimulationGravityFeatureData gravData;
        if (existingFeat != null && existingFeat.GetDefinition() is ISimulationGravityFeatureData existingDef)
        {
            gravData = existingDef;
        }
        else
        {
            doc.ClearSelection2(true);
            gravData = study.CreateDefinition((int)swFeatureNameID_e.swFmAEMGravity) as ISimulationGravityFeatureData
                ?? throw new InvalidOperationException("CreateDefinition(swFmAEMGravity) 失败；请确认算例非纯 Animation 模式或处于激活状态。");
        }

        string directionDesc;
        if (!string.IsNullOrWhiteSpace(refHandle))
        {
            var (refObj, _) = MotionResolveAssemblyEntity(asm, documentId, refHandle!, "引力方向参考几何");
            gravData.DirectionReference = refObj;
            directionDesc = $"reference:{refHandle}";
        }
        else
        {
            string ax = (axisText ?? "Y").Trim().ToUpperInvariant();
            if (ax.StartsWith('-'))
            {
                if (!item.TryGetProperty("reverse", out _)) reverse = true;
                ax = ax[1..];
            }
            else if (ax.StartsWith('+'))
            {
                ax = ax[1..];
            }
            int axisCode = ax switch
            {
                "X" => (int)swSimulationGravityAxisName_e.swSimulationGravityAxis_X,
                "Y" => (int)swSimulationGravityAxisName_e.swSimulationGravityAxis_Y,
                "Z" => (int)swSimulationGravityAxisName_e.swSimulationGravityAxis_Z,
                _ => throw new ArgumentException($"不支持的引力轴 \"{axisText}\"；支持 X / Y / Z（或通过 reference 指定参考面/边）。")
            };
            gravData.Axis = axisCode;
            directionDesc = ax;
        }

        gravData.ReverseDirection = reverse;
        gravData.Strength = strengthMS2;

        IFeature feat;
        if (existingFeat != null)
        {
            Need(existingFeat.ModifyDefinition(gravData, doc, null), "更新已有引力特征参数失败。");
            feat = existingFeat;
        }
        else
        {
            feat = study.CreateFeature(gravData) as IFeature
                ?? throw new InvalidOperationException("创建引力特征 CreateFeature(Gravity) 失败。");
        }

        return new
        {
            name = feat.Name,
            updatedExisting = existingFeat != null,
            direction = directionDesc,
            reverse,
            strengthMS2,
            strengthMmPerSec2 = strengthMS2 * 1000.0,
            handle = MotionPackCom(feat, documentId),
            definitionHandle = MotionPackCom(gravData, documentId)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionAddSpring(IModelDoc2 doc, IAssemblyDoc asm, string documentId, IMotionStudy study, JsonElement item)
    {
        string kind = (MotionUtil.OptionalString(item, "kind") ?? MotionUtil.OptionalString(item, "type") ?? "linear").Trim().ToLowerInvariant();
        bool isTorsional = kind switch
        {
            "linear" => false,
            "torsional" or "torsion" => true,
            _ => throw new ArgumentException($"不支持的弹簧类型 \"{kind}\"；支持 linear / torsional。")
        };

        var epHandles = MotionUtil.ReadStringArray(item, "endpoints");
        Need(epHandles.Length is >= 1 and <= 2 && (isTorsional || epHandles.Length == 2),
            isTorsional ? "扭转弹簧需在 endpoints 中提供 1..2 个实体句柄。" : "线性弹簧必须在 endpoints 中提供 2 个端点实体句柄（面/点/顶点/边）。");

        var resolvedEps = epHandles.Select(h => MotionResolveAssemblyEntity(asm, documentId, h, "弹簧端点实体")).ToArray();
        doc.ClearSelection2(true);
        var selHandles = resolvedEps.Select(x => x.selectHandle).Where(s => s != null).Cast<string>().ToArray();
        if (selHandles.Length > 0) Select(documentId, selHandles, 0, false);

        int primaryTypeId = isTorsional
            ? (int)swFeatureNameID_e.swFmAEMTorsionalMotionSpring
            : (int)swFeatureNameID_e.swFmAEMLinearMotionSpring;
        int fallbackTypeId = isTorsional
            ? (int)swFeatureNameID_e.swFmAEMTorsionalSpring
            : (int)swFeatureNameID_e.swFmAEMLinearSpring;

        var rawDef = study.CreateDefinition(primaryTypeId) ?? study.CreateDefinition(fallbackTypeId);
        Need(rawDef != null, "CreateDefinition 未能创建弹簧特征定义；请确认算例类型支持弹簧（Basic Motion 或 Motion Analysis）。");

        if (rawDef is ISimulationSpringFeatureData sp)
        {
            if (resolvedEps.Length == 2)
                sp.SetEndPoints(resolvedEps[0].raw, resolvedEps[1].raw);
            else
                sp.LoadReferences = new object[] { new DispatchWrapper(resolvedEps[0].raw) };

            if (MotionUtil.OptionalString(item, "baseComponent") is { } baseCompH)
            {
                var bc = Resolve(baseCompH) as IComponent2
                    ?? throw new ArgumentException($"baseComponent（{baseCompH}）必须是 IComponent2 句柄。");
                sp.BaseComponent = (Component2)bc;
            }

            if (MotionUtil.OptionalInt(item, "exponent") is { } exp && exp >= 1)
                sp.ExponentOfSpringForceExpression = exp;

            if (isTorsional)
            {
                double kNmPerDeg = MotionUtil.OptionalDouble(item, "stiffnessNmPerDeg")
                    ?? (MotionUtil.OptionalDouble(item, "stiffnessNmPerRad") is { } kr ? kr * Math.PI / 180.0
                        : throw new ArgumentException("扭转弹簧必须提供 stiffnessNmPerDeg（N·m/deg）。"));
                Need(kNmPerDeg > 0, "弹簧刚度 stiffnessNmPerDeg 必须大于 0。");
                sp.SpringConstant = kNmPerDeg * (180.0 / Math.PI); // N·m/rad

                if (MotionUtil.OptionalDouble(item, "freeAngleDeg") is { } freeDeg)
                {
                    sp.UpdateToModelChanges = false;
                    sp.FreeAngle = freeDeg * (Math.PI / 180.0);
                }
                if (MotionUtil.OptionalBool(item, "reverse") is { } rev)
                    sp.ReverseDirection = rev;
                if (MotionUtil.OptionalDouble(item, "dampingNmPerDegPerSec") is { } dmp && dmp > 0)
                {
                    sp.HasDamper = true;
                    sp.DampingConstant = dmp * (180.0 / Math.PI);
                }
            }
            else
            {
                double kNPerMm = MotionUtil.OptionalDouble(item, "stiffnessNPerMm")
                    ?? (MotionUtil.OptionalDouble(item, "stiffnessNPerM") is { } km ? km / 1000.0
                        : throw new ArgumentException("线性弹簧必须提供 stiffnessNPerMm（N/mm）。"));
                Need(kNPerMm > 0, "弹簧刚度 stiffnessNPerMm 必须大于 0。");
                sp.SpringConstant = kNPerMm * 1000.0; // N/m

                if (MotionUtil.OptionalDouble(item, "freeLengthMm") is { } freeMm)
                {
                    Need(freeMm >= 0, "freeLengthMm 不能为负数。");
                    sp.UpdateToModelChanges = false;
                    sp.FreeLength = freeMm / 1000.0;
                }
                if (MotionUtil.OptionalDouble(item, "coilDiameterMm") is { } coilMm && coilMm > 0)
                    sp.CoilDiameter = coilMm / 1000.0;
                if (MotionUtil.OptionalDouble(item, "wireDiameterMm") is { } wireMm && wireMm > 0)
                    sp.WireDiameter = wireMm / 1000.0;
                if (MotionUtil.OptionalInt(item, "coils") is { } coils && coils > 0)
                    sp.NumberOfCoils = coils;
                if (MotionUtil.OptionalDouble(item, "dampingNPerMmPerSec") is { } dmp && dmp > 0)
                {
                    sp.HasDamper = true;
                    sp.DampingConstant = dmp * 1000.0;
                }
            }

            var feat = study.CreateFeature(sp) as IFeature
                ?? throw new InvalidOperationException("创建弹簧特征 CreateFeature(Spring) 失败；请确认两个端点分别位于不同活动组件（或活动组件与固定基准之间）。");
            if (MotionUtil.OptionalString(item, "name") is { } cname && !string.IsNullOrWhiteSpace(cname))
                feat.Name = cname;

            return new
            {
                kind = isTorsional ? "torsional" : "linear",
                name = feat.Name,
                stiffnessNPerMm = isTorsional ? (double?)null : sp.SpringConstant / 1000.0,
                stiffnessNmPerDeg = isTorsional ? (double?)(sp.SpringConstant * Math.PI / 180.0) : null,
                freeLengthMm = isTorsional ? (double?)null : sp.FreeLength * 1000.0,
                freeAngleDeg = isTorsional ? (double?)(sp.FreeAngle * 180.0 / Math.PI) : null,
                hasDamper = sp.HasDamper,
                dampingNPerMmPerSec = sp.HasDamper && !isTorsional ? (double?)(sp.DampingConstant / 1000.0) : null,
                dampingNmPerDegPerSec = sp.HasDamper && isTorsional ? (double?)(sp.DampingConstant * Math.PI / 180.0) : null,
                handle = MotionPackCom(feat, documentId),
                definitionHandle = MotionPackCom(sp, documentId)
            };
        }

        if (rawDef is ISimulationLinearSpringFeatureData legacySp)
        {
            double kNPerMm = MotionUtil.RequiredDouble(item, "stiffnessNPerMm");
            legacySp.SetEndPoints(resolvedEps[0].raw, resolvedEps[1].raw);
            legacySp.SpringConstant = kNPerMm * 1000.0;
            if (MotionUtil.OptionalDouble(item, "freeLengthMm") is { } freeMm)
                legacySp.FreeLength = freeMm / 1000.0;
            var feat = study.CreateFeature(legacySp) as IFeature
                ?? throw new InvalidOperationException("创建线性弹簧特征失败。");
            return new
            {
                kind = "linear",
                name = feat.Name,
                stiffnessNPerMm = kNPerMm,
                freeLengthMm = legacySp.FreeLength * 1000.0,
                handle = MotionPackCom(feat, documentId)
            };
        }

        throw new InvalidOperationException("不支持的弹簧特征定义返回类型。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionAddDamper(IModelDoc2 doc, IAssemblyDoc asm, string documentId, IMotionStudy study, JsonElement item)
    {
        Need(MotionUtil.IsCosmosMotion(study.StudyType),
            "阻尼器（Damper）仅在 Motion Analysis 多体动力学模式下受支持；请将 studyType 设为 \"motion_analysis\"。");

        string kind = (MotionUtil.OptionalString(item, "kind") ?? MotionUtil.OptionalString(item, "type") ?? "linear").Trim().ToLowerInvariant();
        bool isTorsional = kind switch
        {
            "linear" => false,
            "torsional" or "torsion" => true,
            _ => throw new ArgumentException($"不支持的阻尼器类型 \"{kind}\"；支持 linear / torsional。")
        };

        var epHandles = MotionUtil.ReadStringArray(item, "endpoints");
        Need(epHandles.Length is >= 1 and <= 2 && (isTorsional || epHandles.Length == 2),
            isTorsional ? "扭转阻尼器需在 endpoints 中提供 1..2 个实体句柄。" : "线性阻尼器必须在 endpoints 中提供 2 个端点实体句柄。");

        var resolvedEps = epHandles.Select(h => MotionResolveAssemblyEntity(asm, documentId, h, "阻尼器端点实体")).ToArray();
        doc.ClearSelection2(true);
        var selHandles = resolvedEps.Select(x => x.selectHandle).Where(s => s != null).Cast<string>().ToArray();
        if (selHandles.Length > 0) Select(documentId, selHandles, 0, false);

        int featTypeId = isTorsional
            ? (int)swFeatureNameID_e.swFmAEMTorsionalDamper
            : (int)swFeatureNameID_e.swFmAEMLinearDamper;

        var dm = study.CreateDefinition(featTypeId) as ISimulationDamperFeatureData
            ?? throw new InvalidOperationException("CreateDefinition 未能创建阻尼器定义；请确认 Motion Analysis 插件已加载且算例处于激活状态。");

        if (resolvedEps.Length == 2)
            dm.SetEndPoints(resolvedEps[0].raw, resolvedEps[1].raw);
        else
            dm.LoadReferences = new object[] { new DispatchWrapper(resolvedEps[0].raw) };

        if (MotionUtil.OptionalString(item, "baseComponent") is { } baseCompH)
        {
            var bc = Resolve(baseCompH) as IComponent2
                ?? throw new ArgumentException($"baseComponent（{baseCompH}）必须是 IComponent2 句柄。");
            dm.BaseComponent = (Component2)bc;
        }

        if (MotionUtil.OptionalInt(item, "exponent") is { } exp && exp >= 1)
            dm.ExponentOfDamperForceExpression = exp;

        if (isTorsional)
        {
            double cNmPerDegSec = MotionUtil.OptionalDouble(item, "dampingNmPerDegPerSec")
                ?? (MotionUtil.OptionalDouble(item, "dampingNmPerRadPerSec") is { } cr ? cr * Math.PI / 180.0
                    : throw new ArgumentException("扭转阻尼器必须提供 dampingNmPerDegPerSec（N·m·s/deg）。"));
            Need(cNmPerDegSec > 0, "阻尼系数 dampingNmPerDegPerSec 必须大于 0。");
            dm.DampingConstant = cNmPerDegSec * (180.0 / Math.PI);
        }
        else
        {
            double cNPerMmSec = MotionUtil.OptionalDouble(item, "dampingNPerMmPerSec")
                ?? (MotionUtil.OptionalDouble(item, "dampingNPerMPerSec") is { } cm ? cm / 1000.0
                    : throw new ArgumentException("线性阻尼器必须提供 dampingNPerMmPerSec（N·s/mm）。"));
            Need(cNPerMmSec > 0, "阻尼系数 dampingNPerMmPerSec 必须大于 0。");
            dm.DampingConstant = cNPerMmSec * 1000.0;
        }

        var feat = study.CreateFeature(dm) as IFeature
            ?? throw new InvalidOperationException("创建阻尼器特征 CreateFeature(Damper) 失败；请检查端点几何关联的不同组件。");
        if (MotionUtil.OptionalString(item, "name") is { } cname && !string.IsNullOrWhiteSpace(cname))
            feat.Name = cname;

        return new
        {
            kind = isTorsional ? "torsional" : "linear",
            name = feat.Name,
            dampingNPerMmPerSec = isTorsional ? (double?)null : dm.DampingConstant / 1000.0,
            dampingNmPerDegPerSec = isTorsional ? (double?)(dm.DampingConstant * Math.PI / 180.0) : null,
            exponent = dm.ExponentOfDamperForceExpression,
            handle = MotionPackCom(feat, documentId),
            definitionHandle = MotionPackCom(dm, documentId)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionAdd3DContact(IModelDoc2 doc, IAssemblyDoc asm, string documentId, IMotionStudy study, JsonElement item)
    {
        Need(study.StudyType != (int)swMotionStudyType_e.swMotionStudyTypeAssembly,
            "3D 实体接触（Contact）要求算例类型为 Basic Motion 或 Motion Analysis，不支持纯 Animation 模式。");

        IComponent2[] compObjs;
        string[] compHandles;
        if (item.TryGetProperty("components", out var compProp) && compProp.ValueKind == JsonValueKind.Array && compProp.GetArrayLength() > 0)
        {
            var rawTokens = compProp.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            compObjs = MotionResolveQueryComponents(asm, documentId, rawTokens);
            compHandles = compObjs.Select(c => Ref(c, documentId)).ToArray();
        }
        else
        {
            compObjs = Items(asm.GetComponents(true)).OfType<IComponent2>().Where(c => !c.IsSuppressed()).ToArray();
            compHandles = compObjs.Select(c => Ref(c, documentId)).ToArray();
        }
        Need(compObjs.Length >= 2, $"3D 实体接触至少需要 2 个未抑制的装配组件（当前找到 {compObjs.Length} 个）。");

        var ct = study.CreateDefinition((int)swFeatureNameID_e.swFmAEM3DContact) as ISimulation3DContactFeatureData
            ?? throw new InvalidOperationException("CreateDefinition(swFmAEM3DContact) 失败；请确认运动算例处于激活状态。");

        doc.ClearSelection2(true);
        Select(documentId, compHandles, 0, false);

        try { ct.ContactComponents = compObjs.Select(c => new DispatchWrapper(c)).ToArray(); }
        catch
        {
            try { ct.ContactComponents = compObjs.Select(c => (object)new DispatchWrapper(c)).ToArray(); }
            catch { ct.ContactComponents = compObjs.Cast<Component2>().ToArray(); }
        }

        if (MotionUtil.OptionalString(item, "material") is { } matStr && !string.IsNullOrWhiteSpace(matStr))
        {
            int matId0 = MotionUtil.ParseContactMaterial(matStr);
            int matId1 = MotionUtil.OptionalString(item, "material2") is { } mat2Str && !string.IsNullOrWhiteSpace(mat2Str)
                ? MotionUtil.ParseContactMaterial(mat2Str)
                : matId0;
            ct.SpecifyMaterial = matId0 != (int)swMotionMat_e.swMotionMatNone;
            if (ct.SpecifyMaterial)
            {
                try
                {
                    ct.MaterialID[0] = matId0;
                    ct.MaterialID[1] = matId1;
                    if (!MotionUtil.IsCosmosMotion(study.StudyType) && ct.MaterialID[0] != matId0)
                    {
                        ct.MaterialID[0] = MotionUtil.ToBasicMotionMaterial(matId0);
                        ct.MaterialID[1] = MotionUtil.ToBasicMotionMaterial(matId1);
                    }
                }
                catch
                {
                    ct.MaterialID[0] = MotionUtil.ToBasicMotionMaterial(matId0);
                    ct.MaterialID[1] = MotionUtil.ToBasicMotionMaterial(matId1);
                }
            }
        }

        if (MotionUtil.OptionalString(item, "friction") is { } fricStr)
        {
            ct.FrictionOption = fricStr.Trim().ToLowerInvariant() switch
            {
                "off" or "none" => (int)swMotionContactFrictionType_e.swMotionContactFrictionOff,
                "full" or "static_and_dynamic" or "coulomb" => (int)swMotionContactFrictionType_e.swMotionContactFrictionFull,
                "dynamic" or "dynamic_only" => (int)swMotionContactFrictionType_e.swMotionContactFrictionDynamic,
                _ => throw new ArgumentException($"不支持的接触摩擦模式 \"{fricStr}\"；支持 off / full / dynamic。")
            };
        }

        if (MotionUtil.OptionalDouble(item, "staticFrictionCoeff") is { } muS && muS >= 0)
            ct.StaticFrictionCoefficient = muS;
        if (MotionUtil.OptionalDouble(item, "dynamicFrictionCoeff") is { } muD && muD >= 0)
            ct.DynamicFrictionCoefficient = muD;
        if (MotionUtil.OptionalDouble(item, "staticFrictionVelMmPerSec") is { } vS && vS > 0)
            ct.StaticFrictionVelocity = vS / 1000.0;
        if (MotionUtil.OptionalDouble(item, "dynamicFrictionVelMmPerSec") is { } vD && vD > 0)
            ct.DynamicFrictionVelocity = vD / 1000.0;

        if (MotionUtil.OptionalDouble(item, "restitutionCoeff") is { } restVal)
        {
            Need(restVal is >= 0.0 and <= 1.0, "恢复系数 restitutionCoeff 必须在 [0, 1] 范围内。");
            ct.SpecifyMaterial = false;
            ct.UseRestitutionCoefficient = true;
            ct.RestitutionCoefficient = restVal;
        }
        else if (MotionUtil.OptionalDouble(item, "stiffnessNPerMm") is { } stiffNPerMm)
        {
            Need(stiffNPerMm > 0, "接触刚度 stiffnessNPerMm 必须大于 0。");
            ct.SpecifyMaterial = false;
            ct.UseRestitutionCoefficient = false;
            ct.Stiffness = stiffNPerMm * 1000.0;
            if (MotionUtil.OptionalDouble(item, "maxDampingNPerMmPerSec") is { } maxDmp && maxDmp >= 0)
                ct.MaxDamping = maxDmp * 1000.0;
            if (MotionUtil.OptionalDouble(item, "penetrationMm") is { } penMm && penMm > 0)
                ct.Penetration = penMm / 1000.0;
            if (MotionUtil.OptionalDouble(item, "exponent") is { } exp && exp > 0)
                ct.Exponent = exp;
        }

        var feat = study.CreateFeature(ct) as IFeature
            ?? throw new InvalidOperationException("创建 3D 实体接触特征 CreateFeature(3DContact) 失败。");
        if (MotionUtil.OptionalString(item, "name") is { } cname && !string.IsNullOrWhiteSpace(cname))
            feat.Name = cname;

        return new
        {
            name = feat.Name,
            components = compObjs.Select(c => c.Name2).ToArray(),
            specifyMaterial = ct.SpecifyMaterial,
            materialName0 = ct.SpecifyMaterial && MotionUtil.SafeGet(() => (int?)ct.MaterialID[0]) is { } cm0 ? MotionUtil.FormatContactMaterial(cm0) : null,
            materialName1 = ct.SpecifyMaterial && MotionUtil.SafeGet(() => (int?)ct.MaterialID[1]) is { } cm1 ? MotionUtil.FormatContactMaterial(cm1) : null,
            frictionOptionName = MotionUtil.EnumName<swMotionContactFrictionType_e>(ct.FrictionOption),
            handle = MotionPackCom(feat, documentId),
            definitionHandle = MotionPackCom(ct, documentId)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionAddForceOrTorque(IModelDoc2 doc, IAssemblyDoc asm, string documentId, IMotionStudy study, JsonElement item)
    {
        Need(MotionUtil.IsCosmosMotion(study.StudyType),
            "Motion 外力/扭矩载荷（Force/Torque）仅在 Motion Analysis 模式下受支持；请将 studyType 设为 \"motion_analysis\"。");

        string kind = (MotionUtil.OptionalString(item, "kind") ?? MotionUtil.OptionalString(item, "type") ?? "force").Trim().ToLowerInvariant();
        bool isTorque = kind switch
        {
            "force" or "linear_force" => false,
            "torque" or "moment" => true,
            _ => throw new ArgumentException($"不支持的载荷类型 \"{kind}\"；支持 force / torque。")
        };

        string entityHandle = MotionUtil.OptionalString(item, "entity")
            ?? MotionUtil.OptionalString(item, "location")
            ?? throw new ArgumentException("力/扭矩载荷必须提供 entity（作用面/边/顶点句柄）。");
        var (locObj, locSel) = MotionResolveAssemblyEntity(asm, documentId, entityHandle, "载荷作用位置");
        var dirObj = MotionUtil.OptionalString(item, "direction") is { } dirH
            ? MotionResolveAssemblyEntity(asm, documentId, dirH, "载荷方向参考").raw
            : locObj;

        doc.ClearSelection2(true);
        if (locSel != null) Select(documentId, [locSel], 0, false);

        int featTypeId = isTorque ? (int)swFeatureNameID_e.swFmAEMTorque : (int)swFeatureNameID_e.swFmAEMLinearForce;
        var fc = study.CreateDefinition(featTypeId) as ISimulationForceFeatureData
            ?? throw new InvalidOperationException("CreateDefinition 未能创建力/扭矩特征定义。");

        fc.ActionLocation = locObj;
        fc.ActionDirection = dirObj;

        if (MotionUtil.OptionalString(item, "reactionEntity") is { } reactH)
        {
            var (reactObj, _) = MotionResolveAssemblyEntity(asm, documentId, reactH, "反作用力位置");
            fc.ActionType = (int)swSimulationForceActionType_e.swSimulationForceAction_ActionAndRecation;
            fc.ReactionLocation = reactObj;
        }
        else
        {
            fc.ActionType = (int)swSimulationForceActionType_e.swSimulationForceAction_ActionOnly;
        }

        if (MotionUtil.OptionalString(item, "referenceComponent") is { } refCompH)
        {
            var rc = Resolve(refCompH) as IComponent2
                ?? throw new ArgumentException($"referenceComponent（{refCompH}）必须是 IComponent2 句柄。");
            fc.ReferenceComponent = (Component2)rc;
        }

        fc.ReverseDirection = MotionUtil.OptionalBool(item, "reverse") ?? false;

        string profile = (MotionUtil.OptionalString(item, "profile") ?? "constant").Trim().ToLowerInvariant();
        switch (profile)
        {
            case "constant":
            {
                double val = isTorque
                    ? (MotionUtil.OptionalDouble(item, "valueNm") ?? MotionUtil.RequiredDouble(item, "value"))
                    : (MotionUtil.OptionalDouble(item, "valueN") ?? MotionUtil.RequiredDouble(item, "value"));
                fc.ForceFunctionType = (int)swSimulationForceFunctionType_e.swSimulationForceFunction_Constant;
                fc.FunctionConstantValue = val;
                break;
            }
            case "step":
            {
                double f1 = MotionUtil.RequiredDouble(item, "initialValue");
                double t1 = MotionUtil.OptionalDouble(item, "startTimeSec") ?? 0.0;
                double f2 = MotionUtil.RequiredDouble(item, "finalValue");
                double t2 = MotionUtil.OptionalDouble(item, "endTimeSec") ?? study.GetDuration();
                fc.ForceFunctionType = (int)swSimulationForceFunctionType_e.swSimulationForceFunction_Step;
                fc.SetFunctionStepValues(f1, t1, f2, t2);
                break;
            }
            case "harmonic" or "oscillating":
            {
                double amp = MotionUtil.RequiredDouble(item, "amplitude");
                double freq = MotionUtil.RequiredDouble(item, "frequencyHz");
                double avg = MotionUtil.OptionalDouble(item, "average") ?? 0.0;
                double phaseRad = (MotionUtil.OptionalDouble(item, "phaseDeg") ?? 0.0) * Math.PI / 180.0;
                fc.ForceFunctionType = (int)swSimulationForceFunctionType_e.swSimulationForceFunction_Harmonic;
                fc.SetFunctionHarmonicValues(amp, freq, avg, phaseRad);
                break;
            }
            case "expression" or "function":
            {
                string expr = MotionUtil.OptionalString(item, "expression")
                    ?? throw new ArgumentException("profile=expression 时必须提供 expression。");
                fc.ForceFunctionType = (int)swSimulationForceFunctionType_e.swSimulationForceFunction_Function;
                fc.FunctionExpression = expr;
                break;
            }
            default:
                throw new ArgumentException($"不支持的载荷函数类型 \"{profile}\"；支持 constant/step/harmonic/expression。");
        }

        var feat = study.CreateFeature(fc) as IFeature
            ?? throw new InvalidOperationException($"创建 {(isTorque ? "扭矩" : "外力")}特征失败。");
        if (MotionUtil.OptionalString(item, "name") is { } cname && !string.IsNullOrWhiteSpace(cname))
            feat.Name = cname;

        return new
        {
            kind = isTorque ? "torque" : "force",
            name = feat.Name,
            profile,
            constantValue = fc.FunctionConstantValue,
            unit = isTorque ? "Nm" : "N",
            reverse = fc.ReverseDirection,
            handle = MotionPackCom(feat, documentId),
            definitionHandle = MotionPackCom(fc, documentId)
        };
    }

    // ---------------- Entity & Query Resolution Helpers ----------------

    (object raw, string? selectHandle) MotionResolveAssemblyEntity(IAssemblyDoc asm, string documentId, string handle, string role)
    {
        var obj = Resolve(handle);
        Need(Marshal.IsComObject(obj), $"{role}（{handle}）不是有效的 SOLIDWORKS COM 实体。");
        owners.TryGetValue(handle, out var owner);
        if (owner == null || owner == documentId)
            return (obj, handle);

        // 若传入的是单实例零件文档内的面/边/顶点句柄，自动映射为装配上下文实体
        var matchingComps = Items(asm.GetComponents(false))
            .OfType<IComponent2>()
            .Where(c => !c.IsSuppressed() && c.GetModelDoc2() is IModelDoc2 md && Ref(md) == owner)
            .ToArray();
        if (matchingComps.Length == 1)
        {
            var mapped = matchingComps[0].GetCorrespondingEntity(obj) ?? matchingComps[0].GetCorresponding(obj);
            if (mapped != null)
                return (mapped, Ref(mapped, documentId));
        }
        else if (matchingComps.Length > 1)
        {
            throw new ArgumentException($"{role}（{handle}）属于被多次实例化的零件文档；请先通过 sw_component_entity 转换为目标组件的装配上下文实体句柄。");
        }

        throw new ArgumentException($"{role}（{handle}）不属于当前装配体文档（{documentId}）。");
    }

    IComponent2[] MotionResolveQueryComponents(IAssemblyDoc asm, string documentId, string[]? tokens)
    {
        var allComps = Items(asm.GetComponents(false)).OfType<IComponent2>().Where(c => !c.IsSuppressed()).ToArray();
        if (tokens is not { Length: > 0 })
        {
            var movable = allComps.Where(c => !c.IsFixed()).ToArray();
            return movable.Length > 0 ? movable : allComps;
        }

        var result = new List<IComponent2>(tokens.Length);
        foreach (var raw in tokens)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (string.Equals(t, "all", StringComparison.OrdinalIgnoreCase))
                return allComps;

            IComponent2? comp = null;
            if (objects.TryGetValue(t, out var resolved))
                comp = resolved as IComponent2;
            comp ??= allComps.FirstOrDefault(c => string.Equals(c.Name2, t, StringComparison.OrdinalIgnoreCase))
                  ?? allComps.FirstOrDefault(c => c.Name2.Contains(t, StringComparison.OrdinalIgnoreCase));

            Need(comp != null, $"未找到组件 \"{t}\"；当前装配组件：[{string.Join(", ", allComps.Select(c => c.Name2))}]。");
            _ = Ref(comp!, documentId);
            if (!result.Any(x => Same(x, comp))) result.Add(comp!);
        }
        return result.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    IFeature[] MotionResolveQueryMotors(IMotionStudy study, string documentId, string[]? tokens)
    {
        var allFeats = MotionGetFeatures(study);
        var motorFeats = allFeats.Where(f => !MotionUtil.SafeGet(() => IsFeatureSuppressed(f)) &&
            (MotionUtil.SafeGet(() => f.GetTypeName2()) is "AEMRotationalMotor" or "AEMLinearMotor"
             || MotionUtil.SafeGet(() => f.GetDefinition()) is ISimulationMotorFeatureData)).ToArray();

        if (tokens is not { Length: > 0 })
            return motorFeats;

        var result = new List<IFeature>(tokens.Length);
        foreach (var raw in tokens)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;
            IFeature? feat = null;
            if (objects.TryGetValue(t, out var resolved))
                feat = resolved as IFeature;
            feat ??= motorFeats.FirstOrDefault(f => string.Equals(f.Name, t, StringComparison.OrdinalIgnoreCase))
                  ?? allFeats.FirstOrDefault(f => string.Equals(f.Name, t, StringComparison.OrdinalIgnoreCase));

            Need(feat != null, $"未找到马达特征 \"{t}\"；当前运动算例马达：[{string.Join(", ", motorFeats.Select(f => f.Name))}]。");
            _ = Ref(feat!, documentId);
            if (!result.Any(x => Same(x, feat))) result.Add(feat!);
        }
        return result.ToArray();
    }

    (IFeature feat, IMate2 mate)[] MotionResolveQueryMates(IModelDoc2 doc, string documentId, string[]? tokens)
    {
        var allMates = Features(doc)
            .Where(f => !MotionUtil.SafeGet(() => IsFeatureSuppressed(f)))
            .Select(f => (feat: f, mate: MotionUtil.SafeGet(() => f.GetSpecificFeature2()) as IMate2))
            .Where(x => x.mate != null)
            .Select(x => (feat: x.feat, mate: x.mate!))
            .ToArray();

        if (tokens is not { Length: > 0 })
            return allMates;

        var result = new List<(IFeature, IMate2)>();
        foreach (var raw in tokens)
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;
            (IFeature feat, IMate2 mate)? found = null;
            if (objects.TryGetValue(t, out var resolved))
            {
                if (resolved is IFeature rf && rf.GetSpecificFeature2() is IMate2 rm)
                    found = (rf, rm);
                else if (resolved is IMate2 dm)
                {
                    var hit = allMates.FirstOrDefault(m => Same(m.mate, dm));
                    if (hit.feat != null && hit.mate != null) found = hit;
                }
            }
            if (found == null)
            {
                var byName = allMates.FirstOrDefault(m => string.Equals(m.feat.Name, t, StringComparison.OrdinalIgnoreCase));
                if (byName.feat != null && byName.mate != null) found = byName;
            }
            Need(found != null, $"未找到配合 \"{t}\"；当前配合：[{string.Join(", ", allMates.Select(m => m.feat.Name))}]。");
            var matched = found!.Value;
            _ = Ref(matched.feat, documentId);
            result.Add(matched);
        }
        return result.ToArray();
    }

    // ---------------- Time-Series Kinematics & Dynamics Extraction ----------------

    sealed record MotionComponentPoseSeries(
        double[][] CmMeters,
        double[][] OriginMeters,
        double[][,] Rotations,
        double[] CumulativeRotationDeg,
        double[][] LinearVelMS,
        double[][] LinearAccMS2,
        double[][] AngularVelRadS,
        double[][] AngularAccRadS2,
        double[][] EulerDeg);

    [MethodImpl(MethodImplOptions.NoInlining)]
    Dictionary<string, MotionComponentPoseSeries> MotionSampleComponentTransforms(
        IMotionStudy study,
        IComponent2[] comps,
        double[] times)
    {
        var map = new Dictionary<string, MotionComponentPoseSeries>(StringComparer.OrdinalIgnoreCase);
        if (comps.Length == 0) return map;

        int n = times.Length;
        var math = (IMathUtility)App.GetMathUtility();

        // 读取各组件零件局部坐标系下的真实质心（米），不可用时退回局部原点 (0,0,0)
        var localCoM = new double[comps.Length][];
        for (int c = 0; c < comps.Length; c++)
        {
            localCoM[c] = [0.0, 0.0, 0.0];
            try
            {
                if (comps[c].GetModelDoc2() is IModelDoc2 partDoc)
                {
                    var mp = partDoc.Extension.GetMassProperties2(1, out int st, false) as double[];
                    if (st == 0 && mp is { Length: >= 3 })
                        localCoM[c] = [mp[0], mp[1], mp[2]];
                }
            }
            catch { }
        }

        var cmAll = comps.Select(_ => new double[n][]).ToArray();
        var origAll = comps.Select(_ => new double[n][]).ToArray();
        var rotAll = comps.Select(_ => new double[n][,]).ToArray();

        for (int k = 0; k < n; k++)
        {
            study.SetTime(times[k]);
            for (int c = 0; c < comps.Length; c++)
            {
                var xf = comps[c].Transform2;
                if (xf == null)
                {
                    origAll[c][k] = [0, 0, 0];
                    cmAll[c][k] = [0, 0, 0];
                    rotAll[c][k] = MotionUtil.Identity3();
                    continue;
                }
                origAll[c][k] = MotionTransformPoint(math, [0, 0, 0], xf);
                cmAll[c][k] = MotionTransformPoint(math, localCoM[c], xf);
                var ex = MotionTransformPoint(math, [1, 0, 0], xf);
                var ey = MotionTransformPoint(math, [0, 1, 0], xf);
                var ez = MotionTransformPoint(math, [0, 0, 1], xf);
                var o = origAll[c][k];
                var r = new double[3, 3];
                for (int row = 0; row < 3; row++)
                {
                    r[row, 0] = ex[row] - o[row];
                    r[row, 1] = ey[row] - o[row];
                    r[row, 2] = ez[row] - o[row];
                }
                rotAll[c][k] = r;
            }
        }

        for (int c = 0; c < comps.Length; c++)
        {
            var vLin = MotionUtil.DifferentiateVectors(times, cmAll[c]);
            var aLin = MotionUtil.DifferentiateVectors(times, vLin);
            var (omegaRad, cumDeg) = MotionUtil.ComputeAngularVelocityAndCumulativeAngle(times, rotAll[c]);
            var alphaRad = MotionUtil.DifferentiateVectors(times, omegaRad);
            var eulerDeg = EngineeringMath.UnwrapAngleVectorsDeg(rotAll[c].Select(MotionUtil.RotationToBryantAnglesDeg).ToArray());
            map[comps[c].Name2] = new MotionComponentPoseSeries(
                cmAll[c], origAll[c], rotAll[c], cumDeg, vLin, aLin, omegaRad, alphaRad, eulerDeg);
        }
        return map;
    }

    static double[] MotionTransformPoint(IMathUtility math, double[] pt, IMathTransform xf)
    {
        var mp = (IMathPoint)math.CreatePoint(pt);
        var res = (double[])((IMathPoint)mp.MultiplyTransform(xf)).ArrayData;
        return [res[0], res[1], res[2]];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionExtractComponentKinematics(
        string documentId,
        IComponent2 comp,
        double[] times,
        IMotionStudyResults? motionRes,
        MotionComponentPoseSeries? poseSamples)
    {
        int n = times.Length;
        double[][]? rawCm = null, rawVel = null, rawAcc = null, rawOmega = null, rawAlpha = null, rawEuler = null;
        bool hasSolverResults = false;

        if (motionRes != null)
        {
            rawCm = new double[n][];
            rawVel = new double[n][];
            rawAcc = new double[n][];
            rawOmega = new double[n][];
            rawAlpha = new double[n][];
            rawEuler = new double[n][];
            int validCm = 0;
            for (int k = 0; k < n; k++)
            {
                double t = times[k];
                var p = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetCMPosition(t, comp)));
                var v = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetLinearVelocity(t, comp)));
                var a = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetLinearAcceleration(t, comp)));
                var w = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetAngularVelocity(t, comp)));
                var al = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetAngularAcceleration(t, comp)));
                var eu = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetEulerAngles(t, comp)));
                if (p != null) validCm++;
                rawCm[k] = p ?? [0, 0, 0];
                rawVel[k] = v ?? [0, 0, 0];
                rawAcc[k] = a ?? [0, 0, 0];
                rawOmega[k] = w ?? [0, 0, 0];
                rawAlpha[k] = al ?? [0, 0, 0];
                rawEuler[k] = eu ?? [0, 0, 0];
            }
            hasSolverResults = validCm == n;
        }

        string dataSource;
        double[][] cmMm, linVelMmS, linAccMmS2, angVelDegS, angAccDegS2, eulerDeg;
        double[] cumRotDeg;

        if (hasSolverResults && rawCm != null && rawVel != null && rawAcc != null && rawOmega != null && rawAlpha != null && rawEuler != null)
        {
            dataSource = "IMotionStudyResults";
            // 自适应核验单位：SOLIDWORKS API 默认返回 SI（m, m/s, rad/s）；若个别环境下返回文档单位（mm, deg/s），通过与 Transform2 真值比对自动校正
            double lenToMm = 1000.0;
            double angToDeg = 180.0 / Math.PI;
            if (poseSamples != null)
            {
                double maxTrueVelM = poseSamples.LinearVelMS.Max(MotionUtil.Norm);
                double maxRawVel = rawVel.Max(MotionUtil.Norm);
                if (maxTrueVelM > 1e-5 && maxRawVel > 1e-5)
                {
                    double ratio = maxRawVel / maxTrueVelM;
                    if (ratio is > 500.0 and < 2000.0) lenToMm = 1.0;
                }
                double maxTrueOmegaRad = poseSamples.AngularVelRadS.Max(MotionUtil.Norm);
                double maxRawOmega = rawOmega.Max(MotionUtil.Norm);
                if (maxTrueOmegaRad > 1e-4 && maxRawOmega > 1e-4)
                {
                    double ratio = maxRawOmega / maxTrueOmegaRad;
                    if (ratio is > 30.0 and < 90.0) angToDeg = 1.0;
                }
            }

            cmMm = rawCm.Select(v => MotionUtil.Scale(v, lenToMm)).ToArray();
            linVelMmS = rawVel.Select(v => MotionUtil.Scale(v, lenToMm)).ToArray();
            linAccMmS2 = rawAcc.Select(v => MotionUtil.Scale(v, lenToMm)).ToArray();
            angVelDegS = rawOmega.Select(v => MotionUtil.Scale(v, angToDeg)).ToArray();
            angAccDegS2 = rawAlpha.Select(v => MotionUtil.Scale(v, angToDeg)).ToArray();
            eulerDeg = EngineeringMath.UnwrapAngleVectorsDeg(rawEuler.Select(v => MotionUtil.Scale(v, angToDeg)).ToArray());
            cumRotDeg = poseSamples?.CumulativeRotationDeg ?? MotionUtil.IntegrateScalarSpeed(times, angVelDegS.Select(MotionUtil.Norm).ToArray());
        }
        else if (poseSamples != null)
        {
            dataSource = "SetTimeTransformSampling";
            cmMm = poseSamples.CmMeters.Select(v => MotionUtil.Scale(v, 1000.0)).ToArray();
            linVelMmS = poseSamples.LinearVelMS.Select(v => MotionUtil.Scale(v, 1000.0)).ToArray();
            linAccMmS2 = poseSamples.LinearAccMS2.Select(v => MotionUtil.Scale(v, 1000.0)).ToArray();
            angVelDegS = poseSamples.AngularVelRadS.Select(v => MotionUtil.Scale(v, 180.0 / Math.PI)).ToArray();
            angAccDegS2 = poseSamples.AngularAccRadS2.Select(v => MotionUtil.Scale(v, 180.0 / Math.PI)).ToArray();
            eulerDeg = poseSamples.EulerDeg;
            cumRotDeg = poseSamples.CumulativeRotationDeg;
        }
        else
        {
            throw new InvalidOperationException($"无法提取组件 \"{comp.Name2}\" 的运动结果。");
        }

        var cm0 = cmMm[0];
        var dispVecMm = cmMm.Select(p => new[] { p[0] - cm0[0], p[1] - cm0[1], p[2] - cm0[2] }).ToArray();
        var dispMagMm = dispVecMm.Select(MotionUtil.Norm).ToArray();
        var linSpeedMmS = linVelMmS.Select(MotionUtil.Norm).ToArray();
        var linAccMagMmS2 = linAccMmS2.Select(MotionUtil.Norm).ToArray();
        var angSpeedDegS = angVelDegS.Select(MotionUtil.Norm).ToArray();
        var angSpeedRpm = angSpeedDegS.Select(w => w / 6.0).ToArray();
        var angAccMagDegS2 = angAccDegS2.Select(MotionUtil.Norm).ToArray();

        return new
        {
            name = comp.Name2,
            handle = MotionPackCom(comp, documentId),
            fixedComponent = comp.IsFixed(),
            source = dataSource,
            summary = new
            {
                displacementMm = MotionUtil.SummarizeScalar(times, dispMagMm),
                cmXMm = MotionUtil.SummarizeScalar(times, cmMm.Select(p => p[0]).ToArray()),
                cmYMm = MotionUtil.SummarizeScalar(times, cmMm.Select(p => p[1]).ToArray()),
                cmZMm = MotionUtil.SummarizeScalar(times, cmMm.Select(p => p[2]).ToArray()),
                linearSpeedMmPerSec = MotionUtil.SummarizeScalar(times, linSpeedMmS),
                linearAccelerationMmPerSec2 = MotionUtil.SummarizeScalar(times, linAccMagMmS2),
                cumulativeRotationDeg = MotionUtil.SummarizeScalar(times, cumRotDeg),
                angularSpeedDegPerSec = MotionUtil.SummarizeScalar(times, angSpeedDegS),
                angularSpeedRpm = MotionUtil.SummarizeScalar(times, angSpeedRpm),
                angularAccelerationDegPerSec2 = MotionUtil.SummarizeScalar(times, angAccMagDegS2)
            },
            series = new
            {
                cmPositionMm = cmMm,
                displacementVectorMm = dispVecMm,
                displacementMagnitudeMm = dispMagMm,
                linearVelocityMmPerSec = linVelMmS,
                linearSpeedMmPerSec = linSpeedMmS,
                linearAccelerationMmPerSec2 = linAccMmS2,
                eulerAnglesDeg = eulerDeg,
                cumulativeRotationDeg = cumRotDeg,
                angularVelocityDegPerSec = angVelDegS,
                angularSpeedDegPerSec = angSpeedDegS,
                angularSpeedRpm = angSpeedRpm,
                angularAccelerationDegPerSec2 = angAccDegS2
            }
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionExtractMotorResults(
        IModelDoc2 doc,
        string documentId,
        IFeature motorFeat,
        double[] sampleTimes,
        ICosmosMotionStudyResults? cosmosRes,
        Dictionary<string, MotionComponentPoseSeries> poseByComp)
    {
        var motorDef = MotionUtil.SafeGet(() => motorFeat.GetDefinition()) as ISimulationMotorFeatureData;
        bool isRotary = motorDef != null
            ? motorDef.MotorType == (int)swSimulationMotorType_e.swSimulationRotaryMotor
            : string.Equals(MotionUtil.SafeGet(() => motorFeat.GetTypeName2()), "AEMRotationalMotor", StringComparison.OrdinalIgnoreCase);

        IComponent2? drivenComp = null;
        if (motorDef != null)
        {
            var refEnt = (MotionUtil.SafeGet(() => motorDef.Location) ?? MotionUtil.SafeGet(() => motorDef.DirectionReference)) as IEntity;
            drivenComp = MotionUtil.SafeGet(() => refEnt?.GetComponent()) as IComponent2;
        }

        double[]? loadSeries = null;
        double[]? loadTimes = null;
        double[]? powerSeries = null;
        double[]? powerTimes = null;

        if (cosmosRes != null)
        {
            int primaryLoadAxis = isRotary
                ? (int)swMotionPlotAxisType_e.swMotionPlotAxisType_MOTION_APPLIED_TORQUE
                : (int)swMotionPlotAxisType_e.swMotionPlotAxisType_MOTION_APPLIED_FORCE;
            int fallbackLoadAxis = isRotary
                ? (int)swMotionPlotAxisType_e.swMotionPlotAxisType_REACTION_TORQUE
                : (int)swMotionPlotAxisType_e.swMotionPlotAxisType_REACTION_FORCE;

            (loadTimes, loadSeries) = MotionTryQueryCosmosPlot(cosmosRes, motorFeat, primaryLoadAxis, (int)swMotionPlotAxisComponent_e.swMotionPlotAxisComponent_MAGNITUDE);
            if (loadSeries == null)
                (loadTimes, loadSeries) = MotionTryQueryCosmosPlot(cosmosRes, motorFeat, fallbackLoadAxis, (int)swMotionPlotAxisComponent_e.swMotionPlotAxisComponent_MAGNITUDE);

            (powerTimes, powerSeries) = MotionTryQueryCosmosPlot(cosmosRes, motorFeat, (int)swMotionPlotAxisType_e.swMotionPlotAxisType_POWER_CONSUMPTION, (int)swMotionPlotAxisComponent_e.swMotionPlotAxisComponent_MAGNITUDE);

            // SOLIDWORKS Motion API 默认返回 SI 单位（N·m, W）；仅当功率 P = T * omega 自检确证返回了 N·mm（ratio ≈ 0.001）时才做 /1000 校正
            if (isRotary && loadSeries is { Length: > 0 } && powerSeries is { Length: > 0 } && drivenComp != null && poseByComp.TryGetValue(drivenComp.Name2, out var pose))
            {
                double maxP = powerSeries.Max(Math.Abs);
                double maxT = loadSeries.Max(Math.Abs);
                double maxW = pose.AngularVelRadS.Max(MotionUtil.Norm);
                if (maxP > 1e-6 && maxT > 1e-6 && maxW > 1e-3)
                {
                    double ratio = maxP / (maxT * maxW);
                    if (ratio is > 0.0005 and < 0.002)
                        loadSeries = loadSeries.Select(v => v / 1000.0).ToArray();
                }
            }
        }

        double[]? resampledLoad = loadSeries != null && loadTimes != null
            ? MotionUtil.ResampleLinear(loadTimes, loadSeries, sampleTimes)
            : null;
        double[]? resampledPower = powerSeries != null && powerTimes != null
            ? MotionUtil.ResampleLinear(powerTimes, powerSeries, sampleTimes)
            : null;

        object? drivenKinematics = null;
        if (drivenComp != null && poseByComp.TryGetValue(drivenComp.Name2, out var dp))
        {
            if (isRotary)
            {
                var rpm = dp.AngularVelRadS.Select(w => MotionUtil.Norm(w) * 30.0 / Math.PI).ToArray();
                drivenKinematics = new
                {
                    component = drivenComp.Name2,
                    angularSpeedRpm = MotionUtil.SummarizeScalar(sampleTimes, rpm),
                    cumulativeRotationDeg = MotionUtil.SummarizeScalar(sampleTimes, dp.CumulativeRotationDeg)
                };
            }
            else
            {
                var speedMmS = dp.LinearVelMS.Select(v => MotionUtil.Norm(v) * 1000.0).ToArray();
                var dispMm = dp.CmMeters.Select(p => MotionUtil.Norm([
                    (p[0] - dp.CmMeters[0][0]) * 1000.0,
                    (p[1] - dp.CmMeters[0][1]) * 1000.0,
                    (p[2] - dp.CmMeters[0][2]) * 1000.0
                ])).ToArray();
                drivenKinematics = new
                {
                    component = drivenComp.Name2,
                    linearSpeedMmPerSec = MotionUtil.SummarizeScalar(sampleTimes, speedMmS),
                    displacementMm = MotionUtil.SummarizeScalar(sampleTimes, dispMm)
                };
            }
        }

        return new
        {
            name = motorFeat.Name,
            kind = isRotary ? "rotary" : "linear",
            handle = MotionPackCom(motorFeat, documentId),
            drivenComponent = drivenComp?.Name2,
            drivenKinematics,
            torqueNm = isRotary
                ? (resampledLoad != null ? (object)new { available = true, summary = MotionUtil.SummarizeScalar(sampleTimes, resampledLoad), series = resampledLoad } : new { available = false, note = "马达力矩需要 Motion Analysis 算例求解结果。" })
                : null,
            forceN = !isRotary
                ? (resampledLoad != null ? (object)new { available = true, summary = MotionUtil.SummarizeScalar(sampleTimes, resampledLoad), series = resampledLoad } : new { available = false, note = "马达推力需要 Motion Analysis 算例求解结果。" })
                : null,
            powerWatts = resampledPower != null
                ? (object)new { available = true, summary = MotionUtil.SummarizeScalar(sampleTimes, resampledPower), series = resampledPower }
                : new { available = false, note = "马达功率需要 Motion Analysis 算例求解结果。" }
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object MotionExtractMateReactionResults(
        string documentId,
        IFeature mateFeat,
        IMate2 mateObj,
        double[] times,
        IMotionStudyResults? motionRes,
        ICosmosMotionStudyResults? cosmosRes)
    {
        int n = times.Length;
        double[][]? forceVecs = null;
        double[][]? torqueVecs = null;
        double[]? forceMags = null;
        double[]? torqueMags = null;
        string? source = null;

        if (motionRes != null)
        {
            var fv = new double[n][];
            var tv = new double[n][];
            int okF = 0, okT = 0;
            for (int k = 0; k < n; k++)
            {
                var f = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetForceFromMate(times[k], mateObj)))
                     ?? MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetForceFromMate(times[k], mateFeat)));
                var tq = MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetTorqueFromMate(times[k], mateObj)))
                      ?? MotionUtil.ToVec3(MotionUtil.SafeGet(() => motionRes.GetTorqueFromMate(times[k], mateFeat)));
                if (f != null) okF++;
                if (tq != null) okT++;
                fv[k] = f ?? [0, 0, 0];
                tv[k] = tq ?? [0, 0, 0];
            }
            if (okF == n)
            {
                forceVecs = fv;
                forceMags = fv.Select(MotionUtil.Norm).ToArray();
                source = "IMotionStudyResults";
            }
            if (okT == n)
            {
                torqueVecs = tv;
                torqueMags = tv.Select(MotionUtil.Norm).ToArray();
                source ??= "IMotionStudyResults";
            }
        }

        if (forceMags == null && cosmosRes != null)
        {
            var (ft, fs) = MotionTryQueryCosmosPlot(cosmosRes, mateFeat, (int)swMotionPlotAxisType_e.swMotionPlotAxisType_REACTION_FORCE, (int)swMotionPlotAxisComponent_e.swMotionPlotAxisComponent_MAGNITUDE);
            if (fs != null && ft != null)
            {
                forceMags = MotionUtil.ResampleLinear(ft, fs, times);
                source = "ICosmosMotionStudyResults";
            }
        }

        if (torqueMags == null && cosmosRes != null)
        {
            var (tt, ts) = MotionTryQueryCosmosPlot(cosmosRes, mateFeat, (int)swMotionPlotAxisType_e.swMotionPlotAxisType_REACTION_TORQUE, (int)swMotionPlotAxisComponent_e.swMotionPlotAxisComponent_MAGNITUDE);
            if (ts != null && tt != null)
            {
                torqueMags = MotionUtil.ResampleLinear(tt, ts, times);
                source ??= "ICosmosMotionStudyResults";
            }
        }

        return new
        {
            name = mateFeat.Name,
            mateType = mateObj.Type,
            mateTypeName = MotionUtil.EnumName<swMateType_e>(mateObj.Type),
            handle = MotionPackCom(mateFeat, documentId),
            available = forceMags != null || torqueMags != null,
            source,
            reactionForceN = forceMags != null
                ? (object)new { available = true, summary = MotionUtil.SummarizeScalar(times, forceMags), magnitudeSeries = forceMags, vectorSeries = forceVecs }
                : new { available = false },
            reactionTorqueNm = torqueMags != null
                ? (object)new { available = true, summary = MotionUtil.SummarizeScalar(times, torqueMags), magnitudeSeries = torqueMags, vectorSeries = torqueVecs }
                : new { available = false }
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (double[]? times, double[]? values) MotionTryQueryCosmosPlot(
        ICosmosMotionStudyResults cosmosRes,
        object targetEntity,
        int axisType,
        int axisComponent)
    {
        try
        {
            var plotData = cosmosRes.CreatePlotFeatureData() as IMotionPlotFeatureData;
            var xAxis = cosmosRes.CreatePlotXAxisFeatureData() as IMotionPlotAxisFeatureData;
            var yAxis = cosmosRes.CreatePlotYAxisFeatureData() as IMotionPlotAxisFeatureData;
            if (plotData == null || xAxis == null || yAxis == null) return (null, null);

            xAxis.Type = (int)swMotionPlotAxisType_e.swMotionPlotAxisType_XAXISTIME;
            yAxis.Type = axisType;
            yAxis.Component = axisComponent;

            try { yAxis.Entities = new DispatchWrapper[] { new DispatchWrapper(targetEntity) }; }
            catch
            {
                try { yAxis.Entities = new object[] { new DispatchWrapper(targetEntity) }; }
                catch { yAxis.Entities = new object[] { targetEntity }; }
            }

            try { plotData.AddYAxis((MotionPlotAxisFeatureData)yAxis); } catch { }

            object? rawOut = null;
            try { rawOut = cosmosRes.GetValues(plotData, xAxis, new DispatchWrapper[] { new DispatchWrapper(yAxis) }); } catch { }
            rawOut ??= MotionUtil.SafeGet(() => cosmosRes.GetValues(plotData, xAxis, new object[] { new DispatchWrapper(yAxis) }));
            rawOut ??= MotionUtil.SafeGet(() => cosmosRes.GetValues(plotData, xAxis, new MotionPlotAxisFeatureData[] { (MotionPlotAxisFeatureData)yAxis }));

            if (rawOut is not IMotionPlotFeatureOutput outObj) return (null, null);
            var xs = MotionUtil.ToDoubleArray(outObj.GetXAxis());
            var ys = MotionUtil.ToDoubleArray(outObj.GetYAxis(yAxis));
            if (xs is { Length: >= 2 } && ys is { Length: >= 2 } && xs.Length == ys.Length)
                return (xs, ys);
        }
        catch { }
        return (null, null);
    }
}

file static class MotionUtil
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

    public static double[,] Identity3()
    {
        var r = new double[3, 3];
        r[0, 0] = r[1, 1] = r[2, 2] = 1.0;
        return r;
    }

    public static double[]? ToVec3(object? raw)
    {
        if (raw is not Array a || a.Length < 3) return null;
        var v = new double[3];
        for (int i = 0; i < 3; i++)
        {
            v[i] = Convert.ToDouble(a.GetValue(i));
            if (!double.IsFinite(v[i])) return null;
        }
        return v;
    }

    public static double[]? ToDoubleArray(object? raw)
    {
        if (raw is not Array a || a.Length == 0) return null;
        var res = new double[a.Length];
        for (int i = 0; i < a.Length; i++)
            res[i] = Convert.ToDouble(a.GetValue(i));
        return res;
    }

    public static double Norm(double[] v)
        => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

    public static double[] Scale(double[] v, double factor)
        => [v[0] * factor, v[1] * factor, v[2] * factor];

    public static double[][] DifferentiateVectors(double[] times, double[][] values)
    {
        int n = times.Length;
        var deriv = new double[n][];
        for (int k = 0; k < n; k++)
        {
            int i0 = k == 0 ? 0 : k - 1;
            int i1 = k == n - 1 ? n - 1 : k + 1;
            double dt = times[i1] - times[i0];
            if (dt <= 1e-12) { deriv[k] = [0, 0, 0]; continue; }
            deriv[k] = [
                (values[i1][0] - values[i0][0]) / dt,
                (values[i1][1] - values[i0][1]) / dt,
                (values[i1][2] - values[i0][2]) / dt
            ];
        }
        return deriv;
    }

    public static (double[][] omegaRadS, double[] cumulativeDeg) ComputeAngularVelocityAndCumulativeAngle(
        double[] times,
        double[][,] rotations)
    {
        int n = times.Length;
        var stepAxis = new double[Math.Max(0, n - 1)][];
        var stepAngleRad = new double[Math.Max(0, n - 1)];
        var cumulativeDeg = new double[n];
        double[]? refAxis = null;
        double[]? prevAxis = null;
        double accumRad = 0.0;

        for (int k = 0; k < n - 1; k++)
        {
            // dR = R[k+1] * R[k]^T
            var r0 = rotations[k];
            var r1 = rotations[k + 1];
            var dr = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    dr[i, j] = r1[i, 0] * r0[j, 0] + r1[i, 1] * r0[j, 1] + r1[i, 2] * r0[j, 2];

            double trace = dr[0, 0] + dr[1, 1] + dr[2, 2];
            double cosTheta = Math.Clamp((trace - 1.0) * 0.5, -1.0, 1.0);
            double theta = Math.Acos(cosTheta);
            double[] axis = [0.0, 0.0, 0.0];
            if (theta > 1e-9)
            {
                double rx = dr[2, 1] - dr[1, 2];
                double ry = dr[0, 2] - dr[2, 0];
                double rz = dr[1, 0] - dr[0, 1];
                double norm = Math.Sqrt(rx * rx + ry * ry + rz * rz);
                if (norm > 1e-10)
                {
                    axis = [rx / norm, ry / norm, rz / norm];
                }
                else if (theta > Math.PI - 1e-5)
                {
                    // Near 180° step rotation: extract unit axis from the largest column of (dR + I)
                    int bestCol = 0;
                    if (dr[1, 1] > dr[bestCol, bestCol]) bestCol = 1;
                    if (dr[2, 2] > dr[bestCol, bestCol]) bestCol = 2;
                    double ax = dr[0, bestCol] + (bestCol == 0 ? 1.0 : 0.0);
                    double ay = dr[1, bestCol] + (bestCol == 1 ? 1.0 : 0.0);
                    double az = dr[2, bestCol] + (bestCol == 2 ? 1.0 : 0.0);
                    double aNorm = Math.Sqrt(ax * ax + ay * ay + az * az);
                    if (aNorm > 1e-12)
                        axis = [ax / aNorm, ay / aNorm, az / aNorm];
                    else if (prevAxis != null)
                        axis = [prevAxis[0], prevAxis[1], prevAxis[2]];
                    if (prevAxis != null && (axis[0] * prevAxis[0] + axis[1] * prevAxis[1] + axis[2] * prevAxis[2]) < 0)
                        axis = [-axis[0], -axis[1], -axis[2]];
                }
                if (Norm(axis) > 0.5)
                {
                    refAxis ??= axis;
                    prevAxis = axis;
                }
            }
            stepAxis[k] = axis;
            stepAngleRad[k] = theta;

            double sign = 1.0;
            if (refAxis != null && theta > 1e-9 && Norm(axis) > 0.5)
            {
                double dot = axis[0] * refAxis[0] + axis[1] * refAxis[1] + axis[2] * refAxis[2];
                if (dot < 0) sign = -1.0;
            }
            accumRad += sign * theta;
            cumulativeDeg[k + 1] = accumRad * 180.0 / Math.PI;
        }

        var omega = new double[n][];
        for (int k = 0; k < n; k++)
        {
            if (n == 1) { omega[k] = [0, 0, 0]; continue; }
            if (k == 0)
            {
                double dt = Math.Max(1e-12, times[1] - times[0]);
                omega[k] = Scale(stepAxis[0], stepAngleRad[0] / dt);
            }
            else if (k == n - 1)
            {
                double dt = Math.Max(1e-12, times[n - 1] - times[n - 2]);
                omega[k] = Scale(stepAxis[n - 2], stepAngleRad[n - 2] / dt);
            }
            else
            {
                double dt0 = Math.Max(1e-12, times[k] - times[k - 1]);
                double dt1 = Math.Max(1e-12, times[k + 1] - times[k]);
                var w0 = Scale(stepAxis[k - 1], stepAngleRad[k - 1] / dt0);
                var w1 = Scale(stepAxis[k], stepAngleRad[k] / dt1);
                omega[k] = [(w0[0] + w1[0]) * 0.5, (w0[1] + w1[1]) * 0.5, (w0[2] + w1[2]) * 0.5];
            }
        }
        return (omega, cumulativeDeg);
    }

    public static double[] RotationToBryantAnglesDeg(double[,] r)
    {
        double sy = Math.Clamp(r[0, 2], -1.0, 1.0);
        double ry = Math.Asin(sy);
        double rx, rz;
        if (Math.Abs(sy) < 0.999999)
        {
            rx = Math.Atan2(-r[1, 2], r[2, 2]);
            rz = Math.Atan2(-r[0, 1], r[0, 0]);
        }
        else
        {
            rx = Math.Atan2(r[2, 1], r[1, 1]);
            rz = 0.0;
        }
        const double rad2Deg = 180.0 / Math.PI;
        return [rx * rad2Deg, ry * rad2Deg, rz * rad2Deg];
    }

    public static double[] IntegrateScalarSpeed(double[] times, double[] speeds)
    {
        var acc = new double[times.Length];
        for (int i = 1; i < times.Length; i++)
            acc[i] = acc[i - 1] + 0.5 * (speeds[i - 1] + speeds[i]) * (times[i] - times[i - 1]);
        return acc;
    }

    public static double[] ResampleLinear(double[] srcTimes, double[] srcValues, double[] dstTimes)
    {
        var dst = new double[dstTimes.Length];
        for (int i = 0; i < dstTimes.Length; i++)
        {
            double t = dstTimes[i];
            if (t <= srcTimes[0]) { dst[i] = srcValues[0]; continue; }
            if (t >= srcTimes[^1]) { dst[i] = srcValues[^1]; continue; }
            int hi = Array.BinarySearch(srcTimes, t);
            if (hi >= 0) { dst[i] = srcValues[hi]; continue; }
            hi = ~hi;
            int lo = Math.Max(0, hi - 1);
            double span = srcTimes[hi] - srcTimes[lo];
            double frac = span > 1e-12 ? (t - srcTimes[lo]) / span : 0.0;
            dst[i] = srcValues[lo] + frac * (srcValues[hi] - srcValues[lo]);
        }
        return dst;
    }

    public static object SummarizeScalar(double[] times, double[] values)
    {
        if (values.Length == 0)
            return new { min = 0.0, max = 0.0, maxAbs = 0.0, initial = 0.0, final = 0.0, delta = 0.0 };

        int minIdx = 0, maxIdx = 0, absIdx = 0;
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < values[minIdx]) minIdx = i;
            if (values[i] > values[maxIdx]) maxIdx = i;
            if (Math.Abs(values[i]) > Math.Abs(values[absIdx])) absIdx = i;
        }
        return new
        {
            initial = values[0],
            final = values[^1],
            delta = values[^1] - values[0],
            min = values[minIdx],
            minTimeSec = times[minIdx],
            max = values[maxIdx],
            maxTimeSec = times[maxIdx],
            maxAbs = Math.Abs(values[absIdx]),
            peakTimeSec = times[absIdx]
        };
    }
}
