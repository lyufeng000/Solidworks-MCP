using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    public object SimulationStatus(string document, string? studyName = null)
    {
        EnsureSimulationInterop();
        return SimulationStatusCore(document, studyName);
    }

    public object SimulationSetup(
        string document,
        string studyName,
        string action,
        string analysisType,
        string meshType,
        JsonElement material,
        JsonElement restraints,
        JsonElement loads,
        string? itemName,
        int? modeCount,
        bool steadyState)
    {
        EnsureSimulationInterop();
        return SimulationSetupCore(document, studyName, action, analysisType, meshType, material, restraints, loads, itemName, modeCount, steadyState);
    }

    public object SimulationRun(
        string document,
        string? studyName,
        double? elementSizeMm,
        double? toleranceMm,
        string quality,
        bool remesh,
        bool solve)
    {
        EnsureSimulationInterop();
        return SimulationRunCore(document, studyName, elementSizeMm, toleranceMm, quality, remesh, solve);
    }

    public object SimulationResults(
        string document,
        string? studyName,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        string[]? reactionEntities,
        string? activatePlot)
    {
        EnsureSimulationInterop();
        return SimulationResultsCore(document, studyName, step, stressComponent, displacementComponent, fosCriterion, reactionEntities, activatePlot);
    }

    void EnsureSimulationInterop()
    {
        if (!catalog.Interfaces.ContainsKey("ICosmosWorks"))
            throw new InvalidOperationException("未加载 SolidWorks.Interop.cosworks.dll；请确认本机已安装 SOLIDWORKS Simulation 接口库。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object SimulationStatusCore(string document, string? studyName)
    {
        var doc = Document(document, active: true);
        var (cw, cwDoc, sm) = EnsureCosmosWorks(doc, document);
        var studies = new List<object>();

        if (!string.IsNullOrWhiteSpace(studyName))
        {
            if (!TryFindStudy(sm, studyName, out int idx, out var study) && optimizationRecords.TryGetValue((document, studyName), out var optRec))
                (idx, study) = FindStudy(sm, optRec.BaseStudyName);
            else if (study == null)
                (idx, study) = FindStudy(sm, studyName);
            studies.Add(DescribeStudy(doc, document, sm, idx, study!));
        }
        else
        {
            for (int i = 0; i < sm.StudyCount; i++)
            {
                var study = sm.GetStudy(i) as ICWStudy;
                if (study != null) studies.Add(DescribeStudy(doc, document, sm, i, study));
            }
        }

        return new
        {
            cosmosWorks = Pack(cw),
            versionNumber = cw.VersionNumber,
            simulationModel = Pack(cwDoc, document),
            studyManager = Pack(sm, document),
            activeStudyIndex = sm.ActiveStudy,
            studyCount = sm.StudyCount,
            studies
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object SimulationSetupCore(
        string document,
        string studyName,
        string action,
        string analysisType,
        string meshType,
        JsonElement material,
        JsonElement restraints,
        JsonElement loads,
        string? itemName,
        int? modeCount,
        bool steadyState)
    {
        var doc = Document(document, active: true);
        Need(!string.IsNullOrWhiteSpace(studyName), "必须提供 studyName。");
        var (_, _, sm) = EnsureCosmosWorks(doc, document);
        string act = action.Trim().ToLowerInvariant();

        if (act == "delete")
        {
            var (_, target) = FindStudy(sm, studyName);
            string deletedName = target.Name;
            int beforeCount = sm.StudyCount;
            sm.DeleteStudy(deletedName);
            Need(sm.StudyCount < beforeCount, $"删除算例 \"{studyName}\" 未生效。");
            ForgetSimulationStudy(document, deletedName);
            return new { action = act, deleted = studyName, studyCount = sm.StudyCount, activeStudyIndex = sm.ActiveStudy };
        }

        if (act == "activate")
        {
            var (idx, target) = FindStudy(sm, studyName);
            sm.ActiveStudy = idx;
            return new { action = act, study = DescribeStudy(doc, document, sm, idx, target) };
        }

        if (act == "delete_load_or_restraint")
        {
            Need(!string.IsNullOrWhiteSpace(itemName), "action=delete_load_or_restraint 时必须提供 itemName。");
            var (idx, target) = FindStudy(sm, studyName);
            sm.ActiveStudy = idx;
            var lrm = target.LoadsAndRestraintsManager;
            int before = lrm.Count;
            lrm.DeleteLoadsAndRestraints(itemName);
            Need(lrm.Count < before, $"未删除载荷或约束 \"{itemName}\"；请通过 sw_simulation 核对名称。");
            return new { action = act, deletedItem = itemName, study = DescribeStudy(doc, document, sm, idx, target) };
        }

        ICWStudy study;
        int studyIndex;
        if (act == "create")
        {
            Need(!TryFindStudy(sm, studyName, out _, out _), $"算例 \"{studyName}\" 已存在；请改名或使用 action=\"configure\"。");
            int typeCode = ParseAnalysisType(analysisType);
            int meshCode = ParseMeshType(meshType);
            int sErr;
            var created = meshCode == (int)swsMeshType_e.swsMeshTypeSolid
                ? sm.CreateNewStudy3(studyName, typeCode, 0, out sErr)
                : sm.CreateNewStudy(studyName, typeCode, meshCode, out sErr);
            if (sErr != 0 || created == null)
                throw new InvalidOperationException($"创建算例 \"{studyName}\" 失败：{EnumLabel<swsStudyError_e>(sErr)}。");
            (studyIndex, study) = FindStudy(sm, created.Name);
            sm.ActiveStudy = studyIndex;
        }
        else if (act == "configure")
        {
            (studyIndex, study) = FindStudy(sm, studyName);
            sm.ActiveStudy = studyIndex;
        }
        else
        {
            throw new ArgumentException("action 必须为 create/configure/activate/delete/delete_load_or_restraint。");
        }

        if (modeCount.HasValue)
        {
            Need(modeCount.Value is >= 1 and <= 200, "modeCount 范围 1..200。");
            if (study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFrequency)
                study.FrequencyStudyOptions.NoOfFrequencies = modeCount.Value;
            else if (study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeBuckling)
                study.BucklingStudyOptions.BucklingModes = modeCount.Value;
        }

        if (study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeThermal)
            study.ThermalStudyOptions.SolutionType = steadyState
                ? (int)swsThermalSolutionType_e.swsThermalSolutionTypeSteadyState
                : (int)swsThermalSolutionType_e.swsThermalSolutionTypeTransient;

        object? appliedMaterial = null;
        if (material.ValueKind == JsonValueKind.Object)
            appliedMaterial = ApplyStudyMaterial(doc, study, material);
        else if (material.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ArgumentException("material 必须是 JSON 对象。");

        var addedRestraints = new List<object>();
        if (restraints.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in restraints.EnumerateArray())
                addedRestraints.Add(AddStudyRestraint(document, study, item));
        }
        else if (restraints.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ArgumentException("restraints 必须是 JSON 数组。");

        var addedLoads = new List<object>();
        if (loads.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in loads.EnumerateArray())
                addedLoads.Add(AddStudyLoad(document, study, item));
        }
        else if (loads.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ArgumentException("loads 必须是 JSON 数组。");

        return new
        {
            action = act,
            appliedMaterial,
            addedRestraints,
            addedLoads,
            study = DescribeStudy(doc, document, sm, studyIndex, study)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object SimulationRunCore(
        string document,
        string? studyName,
        double? elementSizeMm,
        double? toleranceMm,
        string quality,
        bool remesh,
        bool solve)
    {
        var doc = Document(document, active: true);
        var (_, _, sm) = EnsureCosmosWorks(doc, document);
        if (!string.IsNullOrWhiteSpace(studyName)
            && !TryFindStudy(sm, studyName, out _, out _)
            && optimizationRecords.TryGetValue((document, studyName), out var standaloneOpt))
        {
            return solve
                ? ExecuteOptimizationIterations(doc, document, sm, standaloneOpt, elementSizeMm, toleranceMm, quality)
                : new { studyName, mode = "optimization", solved = false };
        }

        var (idx, study) = ResolveTargetStudy(sm, studyName);
        sm.ActiveStudy = idx;

        int qualityCode = quality.Trim().ToLowerInvariant() switch
        {
            "high" => (int)swsMeshQuality_e.swsMeshQualityHigh,
            "draft" => (int)swsMeshQuality_e.swsMeshQualityDraft,
            _ => throw new ArgumentException("quality 必须为 high 或 draft。")
        };

        bool requiresOwnMesh = study.AnalysisType is not ((int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel);

        var mesh = study.Mesh;
        bool meshed = false;
        double usedSizeMm = mesh != null ? MeshLengthToMm(mesh, mesh.ElementSize) : 0;
        double usedTolMm = mesh != null ? MeshLengthToMm(mesh, mesh.Tolerance) : 0;

        if (requiresOwnMesh && mesh != null)
        {
            mesh.Quality = qualityCode;
            if (remesh || mesh.ElementCount == 0 || elementSizeMm.HasValue || toleranceMm.HasValue)
            {
                mesh.GetDefaultElementSizeAndTolerance((int)swsLinearUnit_e.swsLinearUnitMillimeters, out double defSize, out double defTol);
                usedSizeMm = elementSizeMm ?? defSize;
                usedTolMm = toleranceMm ?? (elementSizeMm.HasValue ? usedSizeMm * 0.05 : defTol);
                Need(double.IsFinite(usedSizeMm) && usedSizeMm > 0, "elementSizeMm 必须大于 0。");
                Need(double.IsFinite(usedTolMm) && usedTolMm > 0, "toleranceMm 必须大于 0。");

                int meshErr = study.CreateMesh((int)swsLinearUnit_e.swsLinearUnitMillimeters, usedSizeMm, usedTolMm);
                if (meshErr != 0 || mesh.IsMeshFailed2 || mesh.ElementCount <= 0)
                {
                    var failedComps = SafeStringArray(() => mesh.GetFailedComponents(out _));
                    throw new InvalidOperationException($"网格划分失败：{EnumLabel<swsStudyMeshError_e>(meshErr)}（nodes={mesh.NodeCount}, elements={mesh.ElementCount}, failedComponents=[{string.Join(", ", failedComps)}]）。");
                }
                meshed = true;
            }
        }

        int runErr = 0;
        if (solve)
            runErr = RunStudyWithSmartFallbacks(document, sm, idx, study);

        ReadRunResults(study, solve, out var plots, out _);
        return new
        {
            studyName = study.Name,
            studyIndex = idx,
            handle = Pack(study, document),
            meshed,
            solved = solve,
            runErrorCode = runErr,
            solutionTimeSec = solve ? (int?)study.GetTotalSolutionTime() : null,
            mesh = mesh == null ? null : new
            {
                handle = Pack(mesh, document),
                meshState = mesh.MeshState,
                quality = qualityCode == (int)swsMeshQuality_e.swsMeshQualityHigh ? "high" : "draft",
                elementSizeMm = usedSizeMm,
                toleranceMm = usedTolMm,
                nodeCount = mesh.NodeCount,
                elementCount = mesh.ElementCount,
                isMeshFailed = mesh.IsMeshFailed2,
                worstJacobianRatio = SafeJacobian(mesh)
            },
            plots
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object SimulationResultsCore(
        string document,
        string? studyName,
        int step,
        string stressComponent,
        string displacementComponent,
        string fosCriterion,
        string[]? reactionEntities,
        string? activatePlot)
    {
        var doc = Document(document, active: true);
        var (_, _, sm) = EnsureCosmosWorks(doc, document);
        int idx;
        ICWStudy study;
        if (!string.IsNullOrWhiteSpace(studyName)
            && !TryFindStudy(sm, studyName, out _, out _)
            && optimizationRecords.TryGetValue((document, studyName), out var standaloneOpt))
        {
            (idx, study) = FindStudy(sm, standaloneOpt.BaseStudyName);
        }
        else
        {
            (idx, study) = ResolveTargetStudy(sm, studyName);
        }
        sm.ActiveStudy = idx;

        var res = study.Results as ICWResults
            ?? throw new InvalidOperationException($"算例 \"{study.Name}\" 尚无求解结果，请先调用 sw_simulation_run。");

        int maxSteps = SafeSteps(res);
        Need(step >= 1 && (maxSteps <= 0 || step <= maxSteps), $"step 超出可用步数范围 1..{Math.Max(1, maxSteps)}。");

        var mesh = study.Mesh;
        var plots = SafePlotNames(res);
        string? activatedPlot = null;
        if (!string.IsNullOrWhiteSpace(activatePlot))
        {
            Need(res.ActivatePlot(activatePlot), $"未找到或无法激活云图 \"{activatePlot}\"；当前可用云图：[{string.Join(", ", plots)}]。");
            activatedPlot = activatePlot;
        }

        object? stress = null;
        object? displacement = null;
        object? strain = null;
        object? factorOfSafety = null;
        object? reactionForces = null;
        object? resonantFrequencies = null;
        object? bucklingLoadFactors = null;
        object? thermal = null;

        int atype = study.AnalysisType;
        if (atype is (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel
            or (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static)
        {
            int stressCode = ParseStressComponent(stressComponent);
            int dispCode = ParseDisplacementComponent(displacementComponent);

            if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic
                && study.DynamicAnalysisSubType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom)
            {
                var stressRms = res.GetMinMaxStressRMS(stressCode, 0, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int rsErr);
                stress = ParseNodeMinMax(mesh, stressRms, rsErr, stressComponent, "MPa");
                var dispRms = res.GetMinMaxDisplacementRMS(dispCode, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int rdErr);
                displacement = ParseNodeMinMax(mesh, dispRms, rdErr, displacementComponent, "mm");
            }
            else if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic
                && study.DynamicAnalysisSubType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeHarmonic)
            {
                var hsRaw = res.GetMinMaxStressForHarmonic2(stressCode, false, true, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int hsErr);
                if (hsErr != 0) hsRaw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out hsErr);
                stress = ParseNodeMinMax(mesh, hsRaw, hsErr, stressComponent, "MPa");

                var hdRaw = res.GetMinMaxDisplacementForHarmonic(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int hdErr);
                if (hdErr != 0) hdRaw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out hdErr);
                displacement = ParseNodeMinMax(mesh, hdRaw, hdErr, displacementComponent, "mm");
            }
            else
            {
                var stressRaw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int sErr);
                stress = ParseNodeMinMax(mesh, stressRaw, sErr, stressComponent, "MPa");

                var dispRaw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr);
                displacement = ParseNodeMinMax(mesh, dispRaw, dErr, displacementComponent, "mm");
            }

            var strainRaw = res.GetMinMaxStrain((int)swsStrainComponent_e.swsStrainComponentESTRN, 0, step, null, out int eErr);
            strain = ParseElementMinMax(mesh, strainRaw, eErr, "ESTRN", "dimensionless");

            int fosCode = ParseFosCriterion(fosCriterion);
            var fosRaw = res.GetMinMaxFactorOfSafety(true, null, fosCode, 0, out int fosErr);
            if (fosErr != 0 && atype != (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic)
                fosRaw = res.GetMinMaxFactorOfSafety2(true, null, fosCode, 0, step, out fosErr);
            factorOfSafety = ParseFos(fosRaw, fosErr, fosCriterion);

            if (reactionEntities is { Length: > 0 })
            {
                var wrappers = ToDispatchArray(document, reactionEntities, "支反力实体");
                res.GetReactionForcesAndMomentsWithSelections(step, null, (int)swsUnit_e.swsUnitSI, wrappers, out object selAndModel, out object eachSel, out int rfErr);
                reactionForces = ParseReactionForces(selAndModel, eachSel, rfErr);
            }
        }
        else if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFrequency)
        {
            var freqRaw = res.GetResonantFrequencies(out int fErr);
            var massRaw = res.GetMassParticipation(out int mErr);
            resonantFrequencies = ParseFrequencies(freqRaw, fErr, massRaw, mErr);

            int dispCode = ParseDisplacementComponent(displacementComponent);
            var dispRaw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr);
            displacement = ParseNodeMinMax(mesh, dispRaw, dErr, displacementComponent, "mm");
        }
        else if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeBuckling)
        {
            var buckRaw = res.GetBucklingLoadFactors(out int bErr);
            bucklingLoadFactors = ParseBucklingFactors(buckRaw, bErr, SafeBucklingModeCount(study));

            int dispCode = ParseDisplacementComponent(displacementComponent);
            var dispRaw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int dErr);
            displacement = ParseNodeMinMax(mesh, dispRaw, dErr, displacementComponent, "mm");
        }
        else if (atype == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeThermal)
        {
            var tempRaw = res.GetMinMaxThermal((int)swsThermalResultComponentTypes_e.swsThermalResultComponentTypes_TEMP, step, null, (int)swsTemperatureUnit_e.swsTemperatureUnitCelsius, out int tErr);
            var fluxRaw = res.GetMinMaxThermal((int)swsThermalResultComponentTypes_e.swsThermalResultComponentTypes_HFLUXN, step, null, (int)swsUnit_e.swsUnitSI, out int hErr);
            thermal = new
            {
                temperatureCelsius = ParseNodeMinMax(mesh, tempRaw, tErr, "TEMP", "°C"),
                heatFluxWM2 = ParseNodeMinMax(mesh, fluxRaw, hErr, "HFLUXN", "W/m²")
            };
        }

        var precomputed = new SimulationCoreReadout(stress, displacement, strain, factorOfSafety, resonantFrequencies, stressComponent, displacementComponent, fosCriterion);
        object? advanced = ExtractAdvancedResultsForStudy(doc, document, sm, study, res, step, stressComponent, displacementComponent, fosCriterion, precomputed);
        if (advanced == null && !string.IsNullOrWhiteSpace(studyName) && optimizationRecords.TryGetValue((document, studyName!), out var optResRec) && optResRec.Executed)
            advanced = BuildOptimizationResultsObject(optResRec);

        return new
        {
            studyName = study.Name,
            studyIndex = idx,
            analysisType = study.AnalysisType,
            analysisTypeName = StudyTypeName(study.AnalysisType),
            step,
            availableSteps = maxSteps,
            activatedPlot,
            plots,
            stressMpa = stress,
            displacementMm = displacement,
            strain,
            factorOfSafety,
            reactionForces,
            resonantFrequencies,
            bucklingLoadFactors,
            thermal,
            advanced
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    (ICosmosWorks cw, ICWModelDoc cwDoc, ICWStudyManager sm) EnsureCosmosWorks(IModelDoc2 doc, string documentId)
    {
        int docType = doc.GetType();
        Need(docType is (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY,
            "Simulation 仅支持零件（part）和装配体（assembly），不支持工程图。");

        object? addInObj = TryGetSimulationAddIn();
        string? selectDiag = null;
        if (addInObj == null)
        {
            try
            {
                addInObj = TrySelectSimulationOnLoad();
            }
            catch (InvalidOperationException ex)
            {
                selectDiag = ex.Message;
                Console.Error.WriteLine($"[Simulation] TrySelectSimulationOnLoad 未立即就绪，转入 LoadOptionalAddIn 兜底：{ex.Message}");
            }
        }
        if (addInObj == null)
        {
            string swDir = ResolveSwInstallDirectory();
            string cosworksDll = Path.Combine(swDir, "Simulation", "cosworks.dll");
            Need(File.Exists(cosworksDll), $"未找到 Simulation 插件库：{cosworksDll}");
            int loadErr = LoadOptionalAddIn(ResolveSimulationClsid(), cosworksDll);
            Need(loadErr is 0 or 2,
                $"加载 SOLIDWORKS Simulation 插件失败（错误码 {loadErr}）{(selectDiag != null ? $"；前置命令诊断：{selectDiag}" : "")}；请检查安装和许可状态。");
            addInObj = TryGetSimulationAddIn();
        }

        var cb = addInObj as ICwAddincallback
            ?? throw new InvalidOperationException("未能获取 SOLIDWORKS Simulation 插件回调对象（ICwAddincallback）。");
        var cw = cb.CosmosWorks as ICosmosWorks
            ?? throw new InvalidOperationException("SOLIDWORKS Simulation 未就绪或缺少有效许可证（cb.CosmosWorks 为空）。");

        var cwDoc = cw.ActiveDoc as ICWModelDoc;
        if (cwDoc == null)
        {
            if (!App.Visible) App.Visible = true;
            Activate(documentId);
            cwDoc = cw.ActiveDoc as ICWModelDoc;
        }
        Need(cwDoc != null, "Simulation 未能绑定当前活动文档；请确认文档已在 SOLIDWORKS 窗口中打开并激活。");
        var sm = cwDoc!.StudyManager as ICWStudyManager
            ?? throw new InvalidOperationException("无法读取 Simulation StudyManager。");
        return (cw, cwDoc, sm);
    }

    const string FallbackSimulationClsid = "{C8F79410-CD71-4061-A2E4-B6BF17CCB27F}";

    static string ResolveSimulationClsid() =>
        SwCompatibility.RegisteredClass("SldWorks.Simulation.19")?.ToUpperInvariant()
        ?? SwCompatibility.RegisteredClass("CosmosWorks.CosmosWorks.19")?.ToUpperInvariant()
        ?? SwCompatibility.RegisteredClass("SldWorks.Simulation")?.ToUpperInvariant()
        ?? FallbackSimulationClsid;

    object? TryGetSimulationAddIn()
    {
        var candidates = new string?[]
        {
            "SldWorks.Simulation.19",
            "CosmosWorks.CosmosWorks.19",
            SwCompatibility.RegisteredClass("SldWorks.Simulation.19")?.ToUpperInvariant(),
            FallbackSimulationClsid,
            "SldWorks.Simulation",
            "CosmosWorks.CosmosWorks"
        }
        .Where(static id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (string? id in candidates)
        {
            try
            {
                var obj = App.GetAddInObject(id!);
                if (obj != null) return obj;
            }
            catch { }
        }
        return null;
    }

    static string ResolveSwInstallDirectory() => SwCompatibility.InstallDir;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool TryFindStudy(ICWStudyManager sm, string name, out int index, out ICWStudy? study)
    {
        for (int i = 0; i < sm.StudyCount; i++)
        {
            if (sm.GetStudy(i) is ICWStudy s && string.Equals(s.Name, name, StringComparison.Ordinal))
            {
                index = i;
                study = s;
                return true;
            }
        }
        index = -1;
        study = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (int index, ICWStudy study) FindStudy(ICWStudyManager sm, string name)
    {
        if (TryFindStudy(sm, name, out int index, out var study) && study != null)
            return (index, study);
        var existing = Enumerable.Range(0, sm.StudyCount)
            .Select(i => (sm.GetStudy(i) as ICWStudy)?.Name)
            .Where(n => !string.IsNullOrEmpty(n));
        throw new ArgumentException($"未找到算例 \"{name}\"；当前已有算例：[{string.Join(", ", existing)}]。");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (int index, ICWStudy study) ResolveTargetStudy(ICWStudyManager sm, string? studyName)
    {
        Need(sm.StudyCount > 0, "当前文档没有任何 Simulation 算例；请先调用 sw_simulation_setup 创建。");
        if (!string.IsNullOrWhiteSpace(studyName)) return FindStudy(sm, studyName);
        int activeIdx = sm.ActiveStudy;
        if (activeIdx >= 0 && activeIdx < sm.StudyCount && sm.GetStudy(activeIdx) is ICWStudy active)
            return (activeIdx, active);
        var first = sm.GetStudy(0) as ICWStudy ?? throw new InvalidOperationException("无法读取第 0 个算例。");
        return (0, first);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object DescribeStudy(IModelDoc2 doc, string documentId, ICWStudyManager sm, int index, ICWStudy study)
    {
        var bodies = new List<object>();
        var solidMgr = study.SolidManager;
        if (solidMgr != null)
        {
            for (int c = 0; c < solidMgr.ComponentCount; c++)
            {
                var comp = solidMgr.GetComponentAt(c, out _);
                if (comp == null) continue;
                for (int b = 0; b < comp.SolidBodyCount; b++)
                {
                    var cwBody = comp.GetSolidBodyAt(b, out _);
                    if (cwBody == null) continue;
                    CWMaterial? mat = null;
                    try { mat = cwBody.GetSolidBodyMaterial(); } catch { }
                    bodies.Add(new
                    {
                        component = comp.ComponentName,
                        body = cwBody.SolidBodyName,
                        material = mat?.MaterialName ?? "",
                        materialSource = mat?.Source,
                        handle = Pack(cwBody, documentId)
                    });
                }
            }
        }

        var items = new List<object>();
        var lrm = study.LoadsAndRestraintsManager;
        if (lrm != null)
        {
            for (int i = 0; i < lrm.Count; i++)
            {
                var lr = lrm.GetLoadsAndRestraints(i, out _);
                if (lr == null) continue;
                items.Add(new
                {
                    index = i,
                    name = lr.Name,
                    type = lr.Type,
                    typeName = EnumLabel<swsLoadsAndRestraintsType_e>(lr.Type),
                    state = lr.State,
                    entityCount = lr.EntityCount,
                    handle = Pack(lr, documentId)
                });
            }
        }

        var mesh = study.Mesh;
        var meshSummary = mesh == null ? null : new
        {
            handle = Pack(mesh, documentId),
            meshState = mesh.MeshState,
            quality = mesh.Quality == (int)swsMeshQuality_e.swsMeshQualityHigh ? "high" : "draft",
            elementSizeMm = MeshLengthToMm(mesh, mesh.ElementSize),
            toleranceMm = MeshLengthToMm(mesh, mesh.Tolerance),
            nodeCount = mesh.NodeCount,
            elementCount = mesh.ElementCount,
            isMeshFailed = mesh.IsMeshFailed2
        };

        var results = study.Results;
        var plots = SafePlotNames(results);
        int steps = SafeSteps(results);

        return new
        {
            index,
            name = study.Name,
            active = sm.ActiveStudy == index,
            handle = Pack(study, documentId),
            analysisType = study.AnalysisType,
            analysisTypeName = StudyTypeName(study.AnalysisType),
            meshType = study.MeshType,
            meshTypeName = EnumLabel<swsMeshType_e>(study.MeshType),
            configuration = study.ConfigurationName,
            bodies,
            loadsAndRestraints = items,
            mesh = meshSummary,
            hasResults = HasAdvancedStudyResults(study, results, steps),
            availableSteps = steps,
            plots,
            advancedOptions = DescribeAdvancedStudyOptions(doc, documentId, study)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object ApplyStudyMaterial(IModelDoc2 doc, ICWStudy study, JsonElement material)
    {
        bool custom = material.TryGetProperty("custom", out var cProp) && cProp.ValueKind == JsonValueKind.True;
        string? bodyFilter = material.TryGetProperty("body", out var bProp) && bProp.ValueKind == JsonValueKind.String ? bProp.GetString() : null;

        if (custom)
        {
            var targets = CollectTargetBodies(study, bodyFilter);
            Need(targets.Count > 0, string.IsNullOrWhiteSpace(bodyFilter)
                ? "算例中未找到可赋材料的实体。"
                : $"算例中未找到名称匹配 \"{bodyFilter}\" 的实体。");

            string customName = material.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nProp.GetString())
                ? nProp.GetString()!
                : "CustomMaterial";
            double exMpa = OptionalDouble(material, "youngsModulusMpa")
                ?? (OptionalDouble(material, "elasticModulusGpa") is double egpa ? egpa * 1000.0 : RequiredDouble(material, "youngsModulusMpa"));
            double nu = RequiredDouble(material, "poissonsRatio");
            double dens = OptionalDouble(material, "densityKgM3")
                ?? OptionalDouble(material, "massDensityKgM3")
                ?? RequiredDouble(material, "densityKgM3");
            Need(exMpa > 0, "youngsModulusMpa 必须大于 0。");
            Need(nu > -1.0 && nu < 0.5, "poissonsRatio 必须在 (-1, 0.5) 之间。");
            Need(dens > 0, "densityKgM3 必须大于 0。");

            double? yieldMpa = OptionalDouble(material, "yieldStrengthMpa");
            double? tensileMpa = OptionalDouble(material, "tensileStrengthMpa");
            double? kx = OptionalDouble(material, "thermalConductivityWMK");
            double? specHeat = OptionalDouble(material, "specificHeatJGK");
            double? alpha = OptionalDouble(material, "thermalExpansionPerK");

            bool isNonlinearCustom = study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear;
            int? requestedModelType = material.TryGetProperty("modelType", out var mtProp) && mtProp.ValueKind == JsonValueKind.Number
                ? mtProp.GetInt32() : null;
            var applied = new List<object>();
            foreach (var (compName, cwBody) in targets)
            {
                CWMaterial? existingMat = null;
                try { existingMat = cwBody.GetSolidBodyMaterial(); } catch { }
                var cwMat = (isNonlinearCustom && existingMat != null && existingMat.ModelType != 0 && !requestedModelType.HasValue)
                    ? existingMat
                    : cwBody.GetDefaultMaterial();
                if (requestedModelType.HasValue)
                    cwMat.ModelType = requestedModelType.Value;
                else if (!isNonlinearCustom || cwMat.ModelType == 0)
                    cwMat.ModelType = 0; // Linear Elastic Isotropic
                cwMat.MaterialUnits = (int)swsUnit_e.swsUnitSI;
                cwMat.MaterialName = customName;
                cwMat.SetPropertyByName("EX", exMpa * 1e6, 0);
                cwMat.SetPropertyByName("NUXY", nu, 0);
                cwMat.SetPropertyByName("DENS", dens, 0);
                if (yieldMpa.HasValue) cwMat.SetPropertyByName("SIGYLD", yieldMpa.Value * 1e6, 0);
                if (tensileMpa.HasValue) cwMat.SetPropertyByName("SIGXT", tensileMpa.Value * 1e6, 0);
                if (kx.HasValue) cwMat.SetPropertyByName("KX", kx.Value, 0);
                if (specHeat.HasValue) cwMat.SetPropertyByName("C", specHeat.Value, 0);
                if (alpha.HasValue) cwMat.SetPropertyByName("ALPX", alpha.Value, 0);

                int mErr = cwBody.SetSolidBodyMaterial(cwMat);
                Need(mErr == 0, $"设置自定义材料失败：{EnumLabel<swsMaterialErrorWarning_e>(mErr)}。");
                var readback = cwBody.GetSolidBodyMaterial();
                applied.Add(new { component = compName, body = cwBody.SolidBodyName, material = readback?.MaterialName ?? customName, modelType = readback?.ModelType ?? cwMat.ModelType });
            }
            return new { custom = true, name = customName, bodies = applied };
        }
        else
        {
            string matName = material.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                ? nProp.GetString() ?? ""
                : "";
            Need(!string.IsNullOrWhiteSpace(matName), "库材料模式必须提供 material.name（或设 custom=true 并提供力学参数）。");
            string? libArg = material.TryGetProperty("library", out var lProp) && lProp.ValueKind == JsonValueKind.String ? lProp.GetString() : null;
            var (dbPath, resolvedName) = ResolveMaterialDatabase(libArg, matName);

            bool isNonlinear = study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear;
            if (doc is IPartDoc partDoc && string.IsNullOrWhiteSpace(bodyFilter))
            {
                partDoc.SetMaterialPropertyName2("", dbPath, resolvedName);
                try { study.UpdateAllComponents(); } catch { }
            }

            var targets = CollectTargetBodies(study, bodyFilter);
            Need(targets.Count > 0, string.IsNullOrWhiteSpace(bodyFilter)
                ? "算例中未找到可赋材料的实体。"
                : $"算例中未找到名称匹配 \"{bodyFilter}\" 的实体。");

            var applied = new List<object>();
            foreach (var (compName, cwBody) in targets)
            {
                // Nonlinear 算例中 CWSolidBody.SetLibraryMaterial 在 cosworks.dll 存在空指针故障 (0x80010105)。
                // 若实体已通过零件材料更新同步到目标材料，或用户已为其配置非线性本构模型（ModelType != 0），
                // 保留已有材料定义，不再强制覆盖为线弹性各向同性材料。
                if (isNonlinear)
                {
                    CWMaterial? existing = null;
                    try { existing = cwBody.GetSolidBodyMaterial(); } catch { }
                    bool alreadyMatches = existing != null && !string.IsNullOrWhiteSpace(existing.MaterialName)
                        && string.Equals(existing.MaterialName, resolvedName, StringComparison.OrdinalIgnoreCase);
                    bool hasNonlinearModel = existing != null && existing.ModelType != 0;
                    if (alreadyMatches || hasNonlinearModel)
                    {
                        applied.Add(new { component = compName, body = cwBody.SolidBodyName, material = existing!.MaterialName, modelType = existing.ModelType, preservedExisting = true });
                        continue;
                    }
                    string matLabel = ApplySldmatMaterialViaSolidBody(cwBody, dbPath, resolvedName, preserveNonlinearModelType: true);
                    applied.Add(new { component = compName, body = cwBody.SolidBodyName, material = matLabel });
                    continue;
                }

                int ret = 0;
                try
                {
                    ret = cwBody.SetLibraryMaterial(dbPath, resolvedName);
                }
                catch (COMException)
                {
                    ret = 0;
                }

                var readback = cwBody.GetSolidBodyMaterial();
                if (ret == 0 || string.IsNullOrWhiteSpace(readback?.MaterialName))
                {
                    string matLabel = ApplySldmatMaterialViaSolidBody(cwBody, dbPath, resolvedName, preserveNonlinearModelType: false);
                    applied.Add(new { component = compName, body = cwBody.SolidBodyName, material = matLabel });
                }
                else
                {
                    applied.Add(new { component = compName, body = cwBody.SolidBodyName, material = readback!.MaterialName });
                }
            }
            return new { custom = false, name = resolvedName, library = dbPath, bodies = applied };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string ApplySldmatMaterialViaSolidBody(ICWSolidBody cwBody, string dbPath, string materialName, bool preserveNonlinearModelType = false)
    {
        var xdoc = SafeXml.LoadFile(dbPath);
        var matElem = xdoc.Descendants("material")
            .FirstOrDefault(e => string.Equals(e.Attribute("name")?.Value, materialName, StringComparison.Ordinal))
            ?? xdoc.Descendants("material")
                .FirstOrDefault(e => string.Equals(e.Attribute("name")?.Value, materialName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"在材料库 \"{dbPath}\" 中未找到材料节点 \"{materialName}\"。");

        var phys = matElem.Element("physicalproperties")
            ?? throw new InvalidOperationException($"材料 \"{materialName}\" 缺少 physicalproperties 力学属性定义。");

        CWMaterial? existing = null;
        if (preserveNonlinearModelType)
        {
            try { existing = cwBody.GetSolidBodyMaterial(); } catch { }
        }
        var cwMat = (preserveNonlinearModelType && existing != null && existing.ModelType != 0)
            ? existing
            : (cwBody.GetDefaultMaterial()
                ?? throw new InvalidOperationException($"无法从实体 \"{cwBody.SolidBodyName}\" 获取默认 ICWMaterial 模板。"));
        if (!preserveNonlinearModelType || cwMat.ModelType == 0)
            cwMat.ModelType = 0; // swsMaterialModelTypeLinearElasticIsotropic
        cwMat.MaterialUnits = (int)swsUnit_e.swsUnitSI;
        cwMat.MaterialName = materialName;

        // .sldmat XML 中物理属性统一采用 SI 单位（Pa、kg/m^3、1/K、W/(m·K)、J/(kg·K)）
        string[] isotropicProps = ["EX", "NUXY", "DENS", "SIGYLD", "SIGXT", "ALPX", "KX", "C"];
        foreach (var propName in isotropicProps)
        {
            string? rawVal = phys.Element(propName)?.Attribute("value")?.Value;
            if (!string.IsNullOrWhiteSpace(rawVal)
                && double.TryParse(rawVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val)
                && double.IsFinite(val))
            {
                cwMat.SetPropertyByName(propName, val, 0);
            }
        }

        int mErr = cwBody.SetSolidBodyMaterial(cwMat);
        Need(mErr == 0, $"为实体 \"{cwBody.SolidBodyName}\" 写入库材料 \"{materialName}\" 力学参数失败：{EnumLabel<swsMaterialErrorWarning_e>(mErr)}。");
        var readback = cwBody.GetSolidBodyMaterial();
        return !string.IsNullOrWhiteSpace(readback?.MaterialName) ? readback!.MaterialName : materialName;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<(string componentName, ICWSolidBody body)> CollectTargetBodies(ICWStudy study, string? bodyFilter)
    {
        var list = new List<(string, ICWSolidBody)>();
        var solidMgr = study.SolidManager;
        if (solidMgr == null) return list;

        for (int c = 0; c < solidMgr.ComponentCount; c++)
        {
            var comp = solidMgr.GetComponentAt(c, out _);
            if (comp == null) continue;
            for (int b = 0; b < comp.SolidBodyCount; b++)
            {
                var body = comp.GetSolidBodyAt(b, out _);
                if (body == null) continue;
                if (string.IsNullOrWhiteSpace(bodyFilter)
                    || string.Equals(body.SolidBodyName, bodyFilter, StringComparison.OrdinalIgnoreCase)
                    || body.SolidBodyName.Contains($"({bodyFilter})", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(comp.ComponentName, bodyFilter, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add((comp.ComponentName, body));
                }
            }
        }
        return list;
    }

    (string dbPath, string materialName) ResolveMaterialDatabase(string? explicitLibrary, string requestedName)
    {
        if (!string.IsNullOrWhiteSpace(explicitLibrary))
        {
            string abs = Absolute(explicitLibrary);
            Need(File.Exists(abs), $"材料库文件不存在：{abs}");
            string? found = FindMaterialNameInSldmat(abs, requestedName);
            return (abs, found ?? requestedName);
        }

        string swDir = ResolveSwInstallDirectory();
        string lang = "";
        try { lang = App.GetCurrentLanguage() ?? ""; } catch { }

        var candidates = new List<string>();
        foreach (var l in new[] { lang, "english", "chinese-simplified" }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string dir = Path.Combine(swDir, "lang", l, "sldmaterials");
            if (!Directory.Exists(dir)) continue;
            string primary = Path.Combine(dir, "solidworks materials.sldmat");
            if (File.Exists(primary)) candidates.Add(primary);
            foreach (var f in Directory.GetFiles(dir, "*.sldmat"))
                if (!string.Equals(f, primary, StringComparison.OrdinalIgnoreCase)) candidates.Add(f);
        }

        foreach (var file in candidates)
        {
            var found = FindMaterialNameInSldmat(file, requestedName);
            if (found != null) return (file, found);
        }

        throw new ArgumentException($"未在 SOLIDWORKS 材料库（{string.Join(", ", candidates.Select(Path.GetFileName).Distinct())}）中找到材料 \"{requestedName}\"；请核对材料名称或改用 custom=true 自定义参数。");
    }

    static string? FindMaterialNameInSldmat(string path, string requestedName)
    {
        try
        {
            var xdoc = SafeXml.LoadFile(path);
            var names = xdoc.Descendants("material")
                .Select(e => e.Attribute("name")?.Value)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
            return names.FirstOrDefault(n => string.Equals(n, requestedName, StringComparison.Ordinal))
                ?? names.FirstOrDefault(n => string.Equals(n, requestedName, StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object AddStudyRestraint(string documentId, ICWStudy study, JsonElement item)
    {
        string kind = item.TryGetProperty("kind", out var kProp) && kProp.ValueKind == JsonValueKind.String
            ? kProp.GetString()!.Trim().ToLowerInvariant()
            : "fixed";
        int rType = kind switch
        {
            "fixed" => (int)swsRestraintType_e.swsRestraintTypeFixed,
            "immovable" => (int)swsRestraintType_e.swsRestraintTypeImmovable,
            "symmetric" => (int)swsRestraintType_e.swsRestraintTypeSymmetric,
            "roller" => (int)swsRestraintType_e.swsRestraintTypeRoller,
            "hinge" => (int)swsRestraintType_e.swsRestraintTypeHinge,
            "reference" => (int)swsRestraintType_e.swsRestraintTypeReferenceGeometry,
            _ => throw new ArgumentException($"不支持的约束类型 \"{kind}\"；支持 fixed/immovable/symmetric/roller/hinge/reference。")
        };

        var wrappers = ToDispatchArray(documentId, ReadStringArray(item, "entities"), "约束实体");
        object? refObj = null;
        if (item.TryGetProperty("reference", out var rProp) && rProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rProp.GetString()))
            refObj = ResolveLocalRawEntity(documentId, rProp.GetString()!, "约束参考几何");
        if (rType == (int)swsRestraintType_e.swsRestraintTypeReferenceGeometry)
            Need(refObj != null, "kind=\"reference\" 的位移约束必须提供 reference（基准面/平面/边/轴句柄）。");

        var lrm = study.LoadsAndRestraintsManager;
        var rest = lrm.AddRestraint(rType, wrappers, refObj, out int err);
        if (err != 0 || rest == null)
            throw new InvalidOperationException($"添加 {kind} 约束失败：{EnumLabel<swsRestraintError_e>(err)}。");

        if (rType == (int)swsRestraintType_e.swsRestraintTypeReferenceGeometry)
        {
            bool[] ct = ReadBoolArray3(item, "constrainTranslations", [true, true, true]);
            double[] tr = ReadDoubleArray3(item, "translationsMm", [0, 0, 0]);
            bool[] cr = ReadBoolArray3(item, "constrainRotations", [false, false, false]);
            double[] ro = ReadDoubleArray3(item, "rotationsRad", [0, 0, 0]);

            rest.RestraintBeginEdit();
            rest.Unit = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
            rest.SetTranslationComponentsValues2(ct[0], ct[1], ct[2], tr[0], tr[1], tr[2]);
            rest.SetRotationComponentsValues2(cr[0], cr[1], cr[2], ro[0], ro[1], ro[2]);
            int endErr = rest.RestraintEndEdit();
            if (endErr != 0)
            {
                try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)rest).Name); } catch { }
                throw new InvalidOperationException($"写入参考几何位移约束参数失败：{EnumLabel<swsRestraintEndEditError_e>(endErr)}。");
            }
        }

        var lr = (ICWLoadsAndRestraints)rest;
        return new { kind, name = lr.Name, entityCount = lr.EntityCount, handle = Pack(rest, documentId) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object AddStudyLoad(string documentId, ICWStudy study, JsonElement item)
    {
        string kind = item.TryGetProperty("kind", out var kProp) && kProp.ValueKind == JsonValueKind.String
            ? kProp.GetString()!.Trim().ToLowerInvariant()
            : throw new ArgumentException("载荷项必须指定 kind（force/torque/pressure/gravity/temperature/convection）。");
        var lrm = study.LoadsAndRestraintsManager;
        TryReadCurveData(item, out double[]? explicitCurve);
        double[]? effectiveCurve = explicitCurve ?? BuildDefaultDynamicLoadCurveIfNeeded(study);
        double? phaseDeg = OptionalDouble(item, "phaseAngleDeg");

        switch (kind)
        {
            case "force":
            {
                var wrappers = ToDispatchArray(documentId, ReadStringArray(item, "entities"), "载荷作用实体");
                bool hasDir = item.TryGetProperty("direction", out var dProp) && dProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dProp.GetString());
                if (hasDir)
                {
                    var refObj = ResolveLocalRawEntity(documentId, dProp.GetString()!, "力参考方向");
                    double[] comps = ReadDoubleArray3(item, "componentsN", null);
                    Need(comps.Any(v => Math.Abs(v) > 0), "定向力 componentsN 不能全为 0。");

                    var force = lrm.AddForce((int)swsForceType_e.swsForceTypeForceOrMoment, wrappers, refObj, out int err);
                    if (err != 0 || force == null)
                        throw new InvalidOperationException($"添加定向力失败：{EnumLabel<swsForceError_e>(err)}。");
                    force.ForceBeginEdit();
                    force.Unit = (int)swsForceUnit_e.swsForceUnitNOrNm;
                    force.SetForceComponentValues2(Math.Abs(comps[0]) > 0, Math.Abs(comps[1]) > 0, Math.Abs(comps[2]) > 0, comps[0], comps[1], comps[2]);
                    if (phaseDeg.HasValue)
                    {
                        force.PhaseAngleUnit = (int)swsPhaseAngleUnit_e.swsPhaseAngleUnit_Deg;
                        force.PhaseAngle = phaseDeg.Value;
                    }
                    if (effectiveCurve != null)
                        force.SetTimeCurve2(effectiveCurve, out _);
                    int endErr = force.ForceEndEdit();
                    if (endErr != 0)
                    {
                        try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)force).Name); } catch { }
                        throw new InvalidOperationException($"写入定向力参数失败：{EnumLabel<swsForceEndEditError_e>(endErr)}。");
                    }
                    var lr = (ICWLoadsAndRestraints)force;
                    return new { kind, mode = "directional", name = lr.Name, componentsN = comps, handle = Pack(force, documentId) };
                }
                else
                {
                    double val = RequiredDouble(item, "valueN");
                    Need(val != 0, "法向力 valueN 不能为 0。");
                    bool reverse = item.TryGetProperty("reverse", out var rProp) && rProp.ValueKind == JsonValueKind.True;
                    double signedVal = reverse ? -val : val;

                    var force = lrm.AddForce((int)swsForceType_e.swsForceTypeNormal, wrappers, null, out int err);
                    if (err != 0 || force == null)
                        throw new InvalidOperationException($"添加法向力失败：{EnumLabel<swsForceError_e>(err)}。");
                    force.ForceBeginEdit();
                    force.Unit = (int)swsForceUnit_e.swsForceUnitNOrNm;
                    force.NormalForceOrTorqueValue = signedVal;
                    if (phaseDeg.HasValue)
                    {
                        force.PhaseAngleUnit = (int)swsPhaseAngleUnit_e.swsPhaseAngleUnit_Deg;
                        force.PhaseAngle = phaseDeg.Value;
                    }
                    if (effectiveCurve != null)
                        force.SetTimeCurve2(effectiveCurve, out _);
                    int endErr = force.ForceEndEdit();
                    if (endErr != 0)
                    {
                        try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)force).Name); } catch { }
                        throw new InvalidOperationException($"写入法向力参数失败：{EnumLabel<swsForceEndEditError_e>(endErr)}。");
                    }
                    var lr = (ICWLoadsAndRestraints)force;
                    return new { kind, mode = "normal", name = lr.Name, valueN = signedVal, handle = Pack(force, documentId) };
                }
            }
            case "torque":
            {
                var wrappers = ToDispatchArray(documentId, ReadStringArray(item, "entities"), "扭矩作用面");
                string axisHandle = item.TryGetProperty("axis", out var aProp) && aProp.ValueKind == JsonValueKind.String
                    ? aProp.GetString() ?? "" : "";
                Need(!string.IsNullOrWhiteSpace(axisHandle), "扭矩必须提供 axis（基准轴/圆柱面/直边句柄）。");
                var axisObj = ResolveLocalRawEntity(documentId, axisHandle, "扭矩参考轴");
                double val = RequiredDouble(item, "valueNm");
                Need(val != 0, "扭矩 valueNm 不能为 0。");
                bool reverse = item.TryGetProperty("reverse", out var rProp) && rProp.ValueKind == JsonValueKind.True;
                double signedVal = reverse ? -val : val;

                var force = lrm.AddForce((int)swsForceType_e.swsForceTypeTorque, wrappers, axisObj, out int err);
                if (err != 0 || force == null)
                    throw new InvalidOperationException($"添加扭矩失败：{EnumLabel<swsForceError_e>(err)}。");
                force.ForceBeginEdit();
                force.Unit = (int)swsForceUnit_e.swsForceUnitNOrNm;
                force.NormalForceOrTorqueValue = signedVal;
                if (effectiveCurve != null)
                    force.SetTimeCurve2(effectiveCurve, out _);
                int endErr = force.ForceEndEdit();
                if (endErr != 0)
                {
                    try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)force).Name); } catch { }
                    throw new InvalidOperationException($"写入扭矩参数失败：{EnumLabel<swsForceEndEditError_e>(endErr)}。");
                }
                var lr = (ICWLoadsAndRestraints)force;
                return new { kind, name = lr.Name, valueNm = signedVal, handle = Pack(force, documentId) };
            }
            case "pressure":
            {
                var wrappers = ToDispatchArray(documentId, ReadStringArray(item, "entities"), "压强作用面");
                double valMpa = RequiredDouble(item, "valueMpa");
                Need(valMpa > 0, "压强 valueMpa 必须大于 0（方向翻转请用 reverse=true）。");
                bool reverse = item.TryGetProperty("reverse", out var rProp) && rProp.ValueKind == JsonValueKind.True;

                var pres = lrm.AddPressure((int)swsPressureType_e.swsPressureTypeNormal, wrappers, null, out int err);
                if (err != 0 || pres == null)
                    throw new InvalidOperationException($"添加压强失败：{EnumLabel<swsPressureError_e>(err)}。");
                pres.PressureBeginEdit();
                pres.Unit = (int)swsPressureUnit_e.swsPressureUnit_NewtonsPerMillimeterSquared;
                pres.Value = valMpa;
                pres.ReverseDirection2 = reverse;
                if (phaseDeg.HasValue)
                {
                    pres.PhaseAngleUnit = (int)swsPhaseAngleUnit_e.swsPhaseAngleUnit_Deg;
                    pres.PhaseAngle = phaseDeg.Value;
                }
                if (effectiveCurve != null)
                    pres.SetTimeCurve2(effectiveCurve, out _);
                int endErr = pres.PressureEndEdit();
                if (endErr != 0)
                {
                    try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)pres).Name); } catch { }
                    throw new InvalidOperationException($"写入压强参数失败：{EnumLabel<swsPressureEndEditError_e>(endErr)}。");
                }
                var lr = (ICWLoadsAndRestraints)pres;
                return new { kind, name = lr.Name, valueMpa = valMpa, reverse, handle = Pack(pres, documentId) };
            }
            case "gravity":
            {
                string refHandle = item.TryGetProperty("reference", out var rProp) && rProp.ValueKind == JsonValueKind.String
                    ? rProp.GetString() ?? "" : "";
                Need(!string.IsNullOrWhiteSpace(refHandle), "重力载荷必须提供 reference（基准面/平面/直边句柄）。");
                var refObj = ResolveLocalRawEntity(documentId, refHandle, "重力参考方向");
                double[] accel = ReadDoubleArray3(item, "accelerationMS2", [0, 0, 9.81]);
                bool reverse = item.TryGetProperty("reverse", out var rvProp) && rvProp.ValueKind == JsonValueKind.True;

                var grav = lrm.AddGravity(refObj, out int err);
                if (err != 0 || grav == null)
                    throw new InvalidOperationException($"添加重力失败（错误码 {err}）。");
                grav.GravityBeginEdit();
                grav.Unit = (int)swsUnit_e.swsUnitSI;
                grav.SetGravitationalAcclerationValues(accel[0], accel[1], accel[2]);
                grav.ReverseDirectionNormalToPlane2 = reverse;
                if (effectiveCurve != null)
                    grav.SetTimeCurve2(effectiveCurve, out _);
                int endErr = grav.GravityEndEdit();
                if (endErr != 0)
                {
                    try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)grav).Name); } catch { }
                    throw new InvalidOperationException($"写入重力参数失败（错误码 {endErr}）。");
                }
                var lr = (ICWLoadsAndRestraints)grav;
                return new { kind, name = lr.Name, accelerationMS2 = accel, reverse, handle = Pack(grav, documentId) };
            }
            case "temperature":
            {
                var wrappers = ToDispatchArray(documentId, ReadStringArray(item, "entities"), "温度载荷实体");
                double celsius = RequiredDouble(item, "celsius");

                var temp = lrm.AddTemperature(wrappers, out int err);
                if (err != 0 || temp == null)
                    throw new InvalidOperationException($"添加温度载荷失败：{EnumLabel<swsTemperatureError_e>(err)}。");
                temp.TemperatureBeginEdit();
                temp.Unit = (int)swsTemperatureUnit_e.swsTemperatureUnitCelsius;
                temp.TemperatureValue = celsius;
                if (explicitCurve != null)
                {
                    temp.UseTimeCurve2 = true;
                    temp.SetTimeCurve2(explicitCurve, out _);
                }
                int endErr = temp.TemperatureEndEdit();
                if (endErr != 0)
                {
                    try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)temp).Name); } catch { }
                    throw new InvalidOperationException($"写入温度参数失败：{EnumLabel<swsTemperatureEndEditError_e>(endErr)}。");
                }
                var lr = (ICWLoadsAndRestraints)temp;
                return new { kind, name = lr.Name, celsius, handle = Pack(temp, documentId) };
            }
            case "convection":
            {
                var wrappers = ToDispatchArray(documentId, ReadStringArray(item, "entities"), "对流作用面");
                double coeff = RequiredDouble(item, "coefficientWM2K");
                double ambientC = RequiredDouble(item, "ambientTemperatureCelsius");
                Need(coeff > 0, "对流换热系数 coefficientWM2K 必须大于 0。");

                var conv = lrm.AddConvection(wrappers, out int err);
                if (err != 0 || conv == null)
                    throw new InvalidOperationException($"添加对流载荷失败：{EnumLabel<swsConvectionError_e>(err)}。");
                conv.ConvectionBeginEdit();
                conv.Unit = (int)swsUnit_e.swsUnitSI;
                conv.ConvectionCoefficient = coeff;
                conv.BulkAmbientTemperature = ambientC + 273.15;
                if (explicitCurve != null)
                {
                    conv.UseTimeCurve2 = true;
                    conv.SetTimeCurve2(explicitCurve, out _);
                }
                int endErr = conv.ConvectionEndEdit();
                if (endErr != 0)
                {
                    try { lrm.DeleteLoadsAndRestraints(((ICWLoadsAndRestraints)conv).Name); } catch { }
                    throw new InvalidOperationException($"写入对流参数失败：{EnumLabel<swsConvectionEndEditError_e>(endErr)}。");
                }
                var lr = (ICWLoadsAndRestraints)conv;
                return new { kind, name = lr.Name, coefficientWM2K = coeff, ambientTemperatureCelsius = ambientC, handle = Pack(conv, documentId) };
            }
            default:
                throw new ArgumentException($"不支持的载荷类型 \"{kind}\"；支持 force/torque/pressure/gravity/temperature/convection。");
        }
    }

    object[] ToDispatchArray(string documentId, string[] handles, string role)
    {
        Need(handles.Length > 0, $"{role}不能为空。");
        var list = new object[handles.Length];
        for (int i = 0; i < handles.Length; i++)
            list[i] = new DispatchWrapper(ResolveLocalRawEntity(documentId, handles[i], role));
        return list;
    }

    object ResolveLocalRawEntity(string documentId, string handle, string role)
    {
        var obj = Resolve(handle);
        Need(owners.TryGetValue(handle, out var owner) && owner == documentId, $"{role}（{handle}）必须属于当前目标文档。");
        Need(Marshal.IsComObject(obj), $"{role}（{handle}）不是有效的 SOLIDWORKS COM 实体。");
        return obj;
    }

    static string[] ReadStringArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"缺少字符串数组 {prop}。");
        return arr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
    }

    static double RequiredDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.Number)
            throw new ArgumentException($"缺少数值参数 {prop}。");
        double v = el.GetDouble();
        Need(double.IsFinite(v), $"{prop} 必须是有限数值。");
        return v;
    }

    static double? OptionalDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        Need(el.ValueKind == JsonValueKind.Number, $"{prop} 必须是数值。");
        double v = el.GetDouble();
        Need(double.IsFinite(v), $"{prop} 必须是有限数值。");
        return v;
    }

    static bool[] ReadBoolArray3(JsonElement obj, string prop, bool[] fallback)
    {
        if (!obj.TryGetProperty(prop, out var arr) || arr.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return fallback;
        Need(arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() == 3, $"{prop} 必须是长度为 3 的布尔数组。");
        return arr.EnumerateArray().Select(e => e.GetBoolean()).ToArray();
    }

    static double[] ReadDoubleArray3(JsonElement obj, string prop, double[]? fallback)
    {
        if (!obj.TryGetProperty(prop, out var arr) || arr.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            if (fallback != null) return fallback;
            throw new ArgumentException($"缺少长度为 3 的数值数组 {prop}。");
        }
        Need(arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() == 3, $"{prop} 必须是长度为 3 的数值数组。");
        var vals = arr.EnumerateArray().Select(e => e.GetDouble()).ToArray();
        Need(vals.All(double.IsFinite), $"{prop} 元素必须是有限数值。");
        return vals;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? ParseNodeMinMax(ICWMesh? mesh, object? raw, int err, string component, string unit)
    {
        if (err != 0 || raw is not Array arr || arr.Length < 4)
            return new { available = false, component, unit, errorCode = err, errorName = EnumLabel<swsResultsError_e>(err) };
        int minId = Convert.ToInt32(arr.GetValue(0));
        double minVal = Convert.ToDouble(arr.GetValue(1));
        int maxId = Convert.ToInt32(arr.GetValue(2));
        double maxVal = Convert.ToDouble(arr.GetValue(3));
        return new
        {
            available = true,
            component,
            unit,
            min = minVal,
            minNodeId = minId,
            minPositionMm = NodePositionMm(mesh, minId),
            max = maxVal,
            maxNodeId = maxId,
            maxPositionMm = NodePositionMm(mesh, maxId)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object? ParseElementMinMax(ICWMesh? mesh, object? raw, int err, string component, string unit)
    {
        if (err != 0 || raw is not Array arr || arr.Length < 4)
            return new { available = false, component, unit, errorCode = err, errorName = EnumLabel<swsResultsError_e>(err) };
        int minId = Convert.ToInt32(arr.GetValue(0));
        double minVal = Convert.ToDouble(arr.GetValue(1));
        int maxId = Convert.ToInt32(arr.GetValue(2));
        double maxVal = Convert.ToDouble(arr.GetValue(3));
        return new
        {
            available = true,
            component,
            unit,
            min = minVal,
            minElementId = minId,
            minPositionMm = ElementPositionMm(mesh, minId),
            max = maxVal,
            maxElementId = maxId,
            maxPositionMm = ElementPositionMm(mesh, maxId)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double[]? NodePositionMm(ICWMesh? mesh, int nodeId)
    {
        if (mesh == null || nodeId <= 0) return null;
        try
        {
            if (mesh.GetNodeLocation(nodeId, out double x, out double y, out double z) == 0)
                return [x * 1000.0, y * 1000.0, z * 1000.0];
        }
        catch { }
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double[]? ElementPositionMm(ICWMesh? mesh, int elemId)
    {
        if (mesh == null || elemId <= 0) return null;
        try
        {
            if (mesh.GetElementLocation(elemId, out double x, out double y, out double z) == 0)
                return [x * 1000.0, y * 1000.0, z * 1000.0];
        }
        catch { }
        return null;
    }

    static object ParseFos(object? raw, int err, string criterion)
    {
        if (err != 0 || raw is not Array arr)
            return new { available = false, criterion, errorCode = err, errorName = EnumLabel<swsResultsError_e>(err) };
        if (arr.Length == 2)
            return new { available = true, criterion, min = Convert.ToDouble(arr.GetValue(0)), max = Convert.ToDouble(arr.GetValue(1)) };
        if (arr.Length >= 4)
            return new { available = true, criterion, min = Convert.ToDouble(arr.GetValue(1)), max = Convert.ToDouble(arr.GetValue(3)) };
        return new { available = false, criterion, errorCode = err };
    }

    static object ParseReactionForces(object? selAndModelRaw, object? eachSelRaw, int err)
    {
        if (err != 0 || selAndModelRaw is not Array sam || sam.Length < 16)
            return new { available = false, errorCode = err, errorName = EnumLabel<swsResultsError_e>(err) };
        static object Slice(Array a, int offset) => new
        {
            fxN = Convert.ToDouble(a.GetValue(offset)),
            fyN = Convert.ToDouble(a.GetValue(offset + 1)),
            fzN = Convert.ToDouble(a.GetValue(offset + 2)),
            resultantForceN = Convert.ToDouble(a.GetValue(offset + 3)),
            mxNm = Convert.ToDouble(a.GetValue(offset + 4)),
            myNm = Convert.ToDouble(a.GetValue(offset + 5)),
            mzNm = Convert.ToDouble(a.GetValue(offset + 6)),
            resultantMomentNm = Convert.ToDouble(a.GetValue(offset + 7))
        };

        var perEntity = new List<object>();
        if (eachSelRaw is Array es)
        {
            for (int i = 0; i + 7 < es.Length; i += 8)
                perEntity.Add(Slice(es, i));
        }

        return new
        {
            available = true,
            selectedTotal = Slice(sam, 0),
            entireModelTotal = Slice(sam, 8),
            perSelectedEntity = perEntity
        };
    }

    static object ParseFrequencies(object? freqRaw, int fErr, object? massRaw, int mErr)
    {
        if (fErr != 0 || freqRaw is not Array fa)
            return new { available = false, errorCode = fErr, errorName = EnumLabel<swsResultsError_e>(fErr) };

        var massMap = new Dictionary<int, (double x, double y, double z)>();
        if (mErr == 0 && massRaw is Array ma)
        {
            for (int i = 0; i + 3 < ma.Length; i += 4)
            {
                int m = Convert.ToInt32(ma.GetValue(i));
                massMap[m] = (Convert.ToDouble(ma.GetValue(i + 1)), Convert.ToDouble(ma.GetValue(i + 2)), Convert.ToDouble(ma.GetValue(i + 3)));
            }
        }

        var modes = new List<object>();
        for (int i = 0; i + 3 < fa.Length; i += 4)
        {
            int mode = Convert.ToInt32(fa.GetValue(i));
            massMap.TryGetValue(mode, out var mp);
            modes.Add(new
            {
                mode,
                radPerSec = Convert.ToDouble(fa.GetValue(i + 1)),
                frequencyHz = Convert.ToDouble(fa.GetValue(i + 2)),
                periodSec = Convert.ToDouble(fa.GetValue(i + 3)),
                massParticipation = massMap.ContainsKey(mode) ? new { x = mp.x, y = mp.y, z = mp.z } : null
            });
        }
        return new { available = true, modeCount = modes.Count, modes };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int? SafeBucklingModeCount(ICWStudy? study)
    {
        if (study == null) return null;
        try
        {
            int count = study.BucklingStudyOptions?.BucklingModes ?? 0;
            return count > 0 ? count : null;
        }
        catch { return null; }
    }

    static object ParseBucklingFactors(object? buckRaw, int err, int? expectedModeCount = null)
    {
        if (err != 0 || buckRaw is not Array ba)
            return new { available = false, errorCode = err, errorName = EnumLabel<swsResultsError_e>(err) };
        var items = new List<object>();
        if (ba.Rank == 1 && ba.Length > 0)
        {
            var vals = new double[ba.Length];
            for (int i = 0; i < ba.Length; i++) vals[i] = Convert.ToDouble(ba.GetValue(i));
            bool paired = EngineeringMath.IsBucklingFactorArrayPaired(vals, expectedModeCount);
            if (paired)
            {
                for (int i = 0; i + 1 < vals.Length; i += 2)
                    items.Add(new { mode = (int)Math.Round(vals[i]), loadFactor = vals[i + 1] });
            }
            else
            {
                for (int i = 0; i < vals.Length; i++)
                    items.Add(new { mode = i + 1, loadFactor = vals[i] });
            }
        }
        return new { available = true, modeCount = items.Count, modes = items };
    }

    static int ParseAnalysisType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "static" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeStatic,
        "frequency" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFrequency,
        "buckling" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeBuckling,
        "thermal" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeThermal,
        "optimization" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeOptimization,
        "nonlinear" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeNonlinear,
        "droptest" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDropTest,
        "fatigue" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeFatigue,
        "dynamic" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeDynamic,
        "pressure_vessel" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypePressureVessel,
        "topology" => (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static,
        _ => throw new ArgumentException($"不支持的 analysisType \"{value}\"；支持 static/frequency/buckling/thermal/nonlinear/droptest/fatigue/dynamic/pressure_vessel/optimization/topology。")
    };

    static int ParseMeshType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "solid" => (int)swsMeshType_e.swsMeshTypeSolid,
        "shell_mid" => (int)swsMeshType_e.swsMeshTypeMidSurface,
        "shell_surface" => (int)swsMeshType_e.swsMeshTypeSurfaces,
        "mixed" => (int)swsMeshType_e.swsMeshTypeMixed,
        "beam" => (int)swsMeshType_e.swsMeshTypeBeam,
        _ => throw new ArgumentException($"不支持的 meshType \"{value}\"；支持 solid/shell_mid/shell_surface/mixed/beam。")
    };

    static int ParseStressComponent(string value) => value.Trim().ToLowerInvariant() switch
    {
        "von_mises" or "von" => (int)swsStressComponent_e.swsStressComponentVON,
        "sx" => (int)swsStressComponent_e.swsStressComponentSX,
        "sy" => (int)swsStressComponent_e.swsStressComponentSY,
        "sz" => (int)swsStressComponent_e.swsStressComponentSZ,
        "txy" => (int)swsStressComponent_e.swsStressComponentTXY,
        "txz" => (int)swsStressComponent_e.swsStressComponentTXZ,
        "tyz" => (int)swsStressComponent_e.swsStressComponentTYZ,
        "p1" => (int)swsStressComponent_e.swsStressComponentP1,
        "p2" => (int)swsStressComponent_e.swsStressComponentP2,
        "p3" => (int)swsStressComponent_e.swsStressComponentP3,
        "intensity" or "int" => (int)swsStressComponent_e.swsStressComponentINT,
        "triaxial" or "tri" => (int)swsStressComponent_e.swsStressComponentTRI,
        "contact_pressure" or "cp" => (int)swsStressComponent_e.swsStressComponentCP,
        _ => throw new ArgumentException($"不支持的 stressComponent \"{value}\"。")
    };

    static int ParseDisplacementComponent(string value) => value.Trim().ToLowerInvariant() switch
    {
        "ures" => (int)swsDisplacementComponent_e.swsDisplacementComponentURES,
        "ux" => (int)swsDisplacementComponent_e.swsDisplacementComponentUX,
        "uy" => (int)swsDisplacementComponent_e.swsDisplacementComponentUY,
        "uz" => (int)swsDisplacementComponent_e.swsDisplacementComponentUZ,
        "rx" => (int)swsDisplacementComponent_e.swsDisplacementComponentRX,
        "ry" => (int)swsDisplacementComponent_e.swsDisplacementComponentRY,
        "rz" => (int)swsDisplacementComponent_e.swsDisplacementComponentRZ,
        _ => throw new ArgumentException($"不支持的 displacementComponent \"{value}\"。")
    };

    static int ParseFosCriterion(string value) => value.Trim().ToLowerInvariant() switch
    {
        "von_mises" => (int)swsFOS_NonCompositeCriterion_e.swsFOSNonCompositeCriterion_VonMisesHencky,
        "tresca" => (int)swsFOS_NonCompositeCriterion_e.swsFOSNonCompositeCriterion_Tresca,
        "mohr_coulomb" => (int)swsFOS_NonCompositeCriterion_e.swsFOSNonCompositeCriterion_MohrCoulomb,
        "max_normal" => (int)swsFOS_NonCompositeCriterion_e.swsFOSNonCompositeCriterion_Coulomb,
        "automatic" => (int)swsFOS_NonCompositeCriterion_e.swsFOSNonCompositeCriterion_Automatic,
        _ => throw new ArgumentException($"不支持的 fosCriterion \"{value}\"；支持 von_mises/tresca/mohr_coulomb/max_normal/automatic。")
    };

    static string StudyTypeName(int code) => code switch
    {
        0 => "static",
        1 => "frequency",
        2 => "buckling",
        3 => "thermal",
        4 => "optimization",
        5 => "nonlinear",
        6 => "droptest",
        7 => "fatigue",
        8 => "dynamic",
        9 => "pressure_vessel",
        13 => "topology",
        _ => EnumLabel<swsAnalysisStudyType_e>(code)
    };

    static string DescribeRunError(int code)
    {
        string label = EnumLabel<swsRunAnalysisError_e>(code);
        string hint = code switch
        {
            5 => "跌落测试算例尚未配置跌落高度/速度与目标平面，请通过 sw_simulation_advanced(mode=\"droptest\") 配置。",
            6 => "压力容器算例至少需要组合两个已求解的静力算例。",
            7 => "疲劳算例尚未添加疲劳事件。",
            8 => "线性动力学算例中的载荷或基础激励缺少时间/频率/PSD 曲线。",
            9 => "疲劳算例材料缺少 S-N 曲线定义。",
            11 => "组合算例所引用的静力算例网格不一致，需使用相同网格。",
            19 or 20 or 18 => "存在未定义材料的实体或壳体，请通过 sw_simulation_setup.material 指定材料。",
            22 => "Simulation 许可验证失败。用 sw doc addins 查看可选级别，按实际许可通过 sw doc addins --action simulation --license premium 等命令选择。确认原算例状态后再决定是否求解。",
            23 => "算例尚未生成有效网格。",
            24 => "求解失败，常见原因包括缺少固定约束导致刚体位移、接触未定义或载荷不平衡。",
            _ => ""
        };
        return string.IsNullOrEmpty(hint) ? label : $"{label}（{hint}）";
    }

    static string EnumLabel<TEnum>(int code) where TEnum : struct, Enum
        => Enum.IsDefined(typeof(TEnum), code) ? $"{Enum.GetName(typeof(TEnum), code)} ({code})" : code.ToString();

    // A zero RunAnalysis code alone does not establish that a topology solution exists.
    // Some studies expose plots without a step count, so accept either form of evidence.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ICWResults? ReadRunResults(ICWStudy study, bool solve, out string[] plots, out int steps)
    {
        var results = study.Results as ICWResults;
        plots = SafePlotNames(results);
        steps = SafeSteps(results);
        if (solve && study.AnalysisType == (int)swsAnalysisStudyType_e.swsAnalysisStudyTypeTopology_Static
            && (results == null || (steps <= 0 && plots.Length == 0)))
            throw new InvalidOperationException(
                $"拓扑算例“{study.Name}” RunAnalysis 返回 0，但没有可读的求解结果" +
                $"（resultsAvailable={results != null}, availableSteps={steps}, plots={plots.Length}）。" +
                "请先检查求解器状态、Simulation 许可级别并通过 results 重新读取，不要重复提交。");
        return results;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string[] SafePlotNames(ICWResults? results)
    {
        if (results == null) return [];
        try { return results.GetPlotNames() is Array a ? a.Cast<object?>().Select(x => x?.ToString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToArray() : []; }
        catch { return []; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SafeSteps(ICWResults? results)
    {
        if (results == null) return 0;
        try { return results.GetMaximumAvailableSteps(); }
        catch { return 0; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? SafeJacobian(ICWMesh mesh)
    {
        try
        {
            double j = mesh.GetWorstJacobianRatio();
            return double.IsFinite(j) ? j : null;
        }
        catch { return null; }
    }

    static string[] SafeStringArray(Func<object?> getter)
    {
        try { return getter() is Array a ? a.Cast<object?>().Select(x => x?.ToString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToArray() : []; }
        catch { return []; }
    }

    // ICWMesh.ElementSize / Tolerance 读回属性始终以 SI 米返回，不受 Mesh.Unit 影响
    static double MeshLengthToMm(ICWMesh _, double raw) => raw == 0 ? 0 : raw * 1000.0;
}
