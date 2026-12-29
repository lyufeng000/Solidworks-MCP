using System.Runtime.CompilerServices;
using System.Text.Json;
using SolidWorks.Interop.cosworks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // =========================================================================
    // 1. 跌落测试 (Drop Test)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureDropTestStudy(IModelDoc2 doc, string documentId, ICWStudy study, JsonElement options)
    {
        object gravEntity = ResolveGravityOrReferenceEntity(
            doc,
            documentId,
            options.ValueKind == JsonValueKind.Object
                ? OptString(options, "gravityReference") ?? OptString(options, "gravityDirection")
                : null,
            preferredPlaneIndex: 1);

        ICWDropTestSetup? setup = null;
        try { setup = study.DropTestSetup; } catch { }
        if (setup == null)
        {
            setup = study.AddDropTestSetup(gravEntity, out int addErr);
            if (addErr == (int)swsDropTestSetUpError_e.swsDropTestSetUpError_SetUpAlreadyAdded)
                setup = study.DropTestSetup;
            else if (addErr != 0 || setup == null)
                throw new InvalidOperationException($"初始化跌落测试设置失败：{EnumLabel<swsDropTestSetUpError_e>(addErr)}。");
        }

        double? reqHeightMm = options.ValueKind == JsonValueKind.Object
            ? OptionalDouble(options, "dropHeightMm") ?? OptionalDouble(options, "heightMm")
            : null;
        double? reqVelMS = options.ValueKind == JsonValueKind.Object
            ? OptionalDouble(options, "impactVelocityMS") ?? OptionalDouble(options, "velocityMS")
            : null;
        string dropTypeStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "dropType") ?? (reqVelMS.HasValue && !reqHeightMm.HasValue ? "velocity" : "height"))
            : "height";

        int dropTypeCode = dropTypeStr.Trim().ToLowerInvariant() switch
        {
            "height" or "drop_height" => (int)swsDropType_e.swsDropType_DropHeight,
            "velocity" or "impact_velocity" or "velocity_at_impact" => (int)swsDropType_e.swsDropType_VelocityAtImpact,
            _ => throw new ArgumentException($"不支持的 dropType \"{dropTypeStr}\"；支持 height/velocity。")
        };

        string heightFromStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "dropHeightFrom") ?? "lowest_point")
            : "lowest_point";
        int heightFromCode = heightFromStr.Trim().ToLowerInvariant() switch
        {
            "centroid" or "from_centroid" => (int)swsDropHeightType_e.swsDropHeightType_FromCentroid,
            "lowest_point" or "from_lowest_point" => (int)swsDropHeightType_e.swsDropHeightType_FromLowestPoint,
            _ => throw new ArgumentException($"不支持的 dropHeightFrom \"{heightFromStr}\"；支持 lowest_point/centroid。")
        };

        double gravityMS2 = options.ValueKind == JsonValueKind.Object
            ? (OptionalDouble(options, "gravityMS2") ?? 9.81)
            : 9.81;
        Need(gravityMS2 > 0, "gravityMS2 必须大于 0。");

        bool flipGravity = options.ValueKind == JsonValueKind.Object && OptBool(options, "flipGravity", false);
        bool flipVelocity = options.ValueKind == JsonValueKind.Object && OptBool(options, "flipVelocity", false);

        double friction = options.ValueKind == JsonValueKind.Object
            ? (OptionalDouble(options, "frictionCoefficient") ?? 0.0)
            : 0.0;
        Need(friction is >= 0.0 and <= 1.0, "frictionCoefficient 必须在 [0, 1] 范围内。");

        string targetOriStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "targetOrientation") ?? "normal_to_gravity")
            : "normal_to_gravity";
        string? inlineTargetPlane = null;
        int targetOriCode;
        if (targetOriStr.Trim().StartsWith("sw:", StringComparison.OrdinalIgnoreCase))
        {
            inlineTargetPlane = targetOriStr.Trim();
            targetOriCode = (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_ParallelToRefPlane;
        }
        else
        {
            targetOriCode = targetOriStr.Trim().ToLowerInvariant() switch
            {
                "normal_to_gravity" or "parallel_to_gravity" or "normal" => (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_NormalToGravity,
                "parallel_to_plane" or "parallel_to_ref_plane" or "parallel" => (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_ParallelToRefPlane,
                _ => throw new ArgumentException($"不支持的 targetOrientation \"{targetOriStr}\"；支持 normal_to_gravity（或 parallel_to_gravity）/parallel_to_plane。")
            };
        }

        string targetStiffStr = options.ValueKind == JsonValueKind.Object
            ? (OptString(options, "targetStiffness") ?? OptString(options, "targetType") ?? "rigid")
            : "rigid";
        int targetStiffCode = targetStiffStr.Trim().ToLowerInvariant() switch
        {
            "rigid" or "rigid_target" => (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_RigidTarget,
            "flexible" or "flexible_target" => (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_FlexibleTarget,
            _ => throw new ArgumentException($"不支持的 targetStiffness \"{targetStiffStr}\"；支持 rigid/flexible。")
        };

        setup!.DropTestSetupBeginEdit();
        setup.SetEntityForGravityDirection2(gravEntity);
        setup.GravityUnit = (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec;
        setup.Gravity = gravityMS2;
        setup.FlipGravityDirection2 = flipGravity;
        setup.DropType = dropTypeCode;

        double appliedHeightMm = reqHeightMm ?? 1000.0;
        double appliedVelocityMS = reqVelMS ?? Math.Sqrt(2.0 * gravityMS2 * (appliedHeightMm / 1000.0));

        if (dropTypeCode == (int)swsDropType_e.swsDropType_DropHeight)
        {
            Need(appliedHeightMm > 0, "dropHeightMm 必须大于 0。");
            setup.DropHeightType = heightFromCode;
            setup.DropHeightUnit = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
            setup.DropHeight = appliedHeightMm;
        }
        else
        {
            Need(appliedVelocityMS > 0, "impactVelocityMS 必须大于 0。");
            string? velRef = options.ValueKind == JsonValueKind.Object ? OptString(options, "velocityDirection") : null;
            object velEntity = !string.IsNullOrWhiteSpace(velRef)
                ? ResolveLocalRawEntity(documentId, velRef!, "碰撞速度方向参考几何")
                : gravEntity;
            setup.SetEntityForVelocityDirection2(velEntity);
            setup.VelocityUnit = (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec;
            setup.Velocity = appliedVelocityMS;
            setup.FlipVelocityDirection2 = flipVelocity;
        }

        setup.TargetOrientationType = targetOriCode;
        if (targetOriCode == (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_ParallelToRefPlane)
        {
            string? planeHandle = inlineTargetPlane ?? (options.ValueKind == JsonValueKind.Object
                ? OptString(options, "targetPlane") ?? OptString(options, "targetReference")
                : null);
            Need(!string.IsNullOrWhiteSpace(planeHandle), "targetOrientation=\"parallel_to_plane\" 时必须提供 targetPlane。");
            var planeObj = ResolveLocalRawEntity(documentId, planeHandle!, "跌落目标参考平面");
            setup.SetEntityForTargetOrientation2(planeObj);
        }

        setup.TargetStiffnessType = targetStiffCode;
        if (targetStiffCode == (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_FlexibleTarget && options.ValueKind == JsonValueKind.Object)
        {
            setup.StiffnessUnit = (int)swsUnit_e.swsUnitSI;
            if (OptionalDouble(options, "normalStiffnessNM3") is double ns && ns > 0) setup.NormalStiffness = ns;
            if (OptionalDouble(options, "tangentialStiffnessNM3") is double ts && ts >= 0) setup.TangentialStiffness = ts;
            if (OptionalDouble(options, "targetDensityKgM3") is double td && td > 0) setup.MassDensity = td;
            if (OptionalDouble(options, "targetThicknessMm") is double tt && tt > 0)
            {
                setup.ThicknessUnit = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
                setup.TargetThickness = tt;
            }
        }

        setup.FrictionCoefficient = friction;
        if (options.ValueKind == JsonValueKind.Object && (OptionalDouble(options, "dampingRatio") ?? OptionalDouble(options, "criticalDampingRatio")) is double dr && dr >= 0)
            setup.CriticalDampingRatio = dr;

        int endErr = setup.DropTestSetupEndEdit();
        if (endErr != 0)
            throw new InvalidOperationException($"保存跌落测试设置失败：{EnumLabel<swsDropTestSetUpError_e>(endErr)}。");

        var dtStudyOpts = study.DropTestStudyOptions;
        if (dtStudyOpts != null && options.ValueKind == JsonValueKind.Object && options.TryGetProperty("largeDisplacement", out var ldProp) && ldProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            dtStudyOpts.LargeDisplacement2 = ldProp.GetBoolean();

        var dtResOpts = study.DropTestResultOptions;
        if (dtResOpts != null && options.ValueKind == JsonValueKind.Object)
        {
            if (OptionalDouble(options, "solutionTimeAfterImpactMicrosec") is double us && us > 0)
                dtResOpts.SolutionTimeAfterImpact = us;
            if ((OptionalInt(options, "noOfPlots") ?? OptionalInt(options, "saveStepsCount")) is int np && np >= 1)
                dtResOpts.NoOfPlots = np;
            if (OptionalInt(options, "noOfGraphSteps") is int ng && ng >= 1)
                dtResOpts.NoOfGraphSteps = ng;
            if (OptionalDouble(options, "saveResultsStartingTimeMicrosec") is double st && st >= 0)
                dtResOpts.SaveResultsStartingTime = st;
        }

        return DescribeDropTestOptions(study);
    }

    // =========================================================================
    // 2. 非线性分析 (Nonlinear)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureNonlinearStudy(string documentId, ICWStudy study, JsonElement options)
    {
        var nl = study.NonLinearStudyOptions
            ?? throw new InvalidOperationException("当前算例不支持 NonLinearStudyOptions。");

        if (options.ValueKind == JsonValueKind.Object)
        {
            double? endTime = OptionalDouble(options, "endTime") ?? OptionalDouble(options, "pseudoEndTime");
            if (endTime.HasValue)
            {
                Need(endTime.Value > 0, "非线性伪时间 endTime 必须大于 0。");
                nl.EndTime = endTime.Value;
            }

            string? stepMode = OptString(options, "steppingMode") ?? OptString(options, "timeStepping");
            double? fixedStep = OptionalDouble(options, "fixedStep") ?? OptionalDouble(options, "fixedTimeIncrement");
            if (string.Equals(stepMode, "fixed", StringComparison.OrdinalIgnoreCase) || (fixedStep.HasValue && stepMode == null))
            {
                nl.TimeIncrement = 1; // Fixed stepping
                if (fixedStep.HasValue)
                {
                    Need(fixedStep.Value > 0, "fixedTimeIncrement 必须大于 0。");
                    nl.FixedTimeIncrement = fixedStep.Value;
                }
            }
            else if (stepMode != null || options.TryGetProperty("initialStep", out _) || options.TryGetProperty("minStep", out _) || options.TryGetProperty("maxStep", out _))
            {
                nl.TimeIncrement = 0; // Automatic stepping
                nl.GetAutomaticTimeIncrement(out double curInit, out double curMin, out double curMax, out int curAdj);
                double et = nl.EndTime > 0 ? nl.EndTime : 1.0;
                double initVal = OptionalDouble(options, "initialStep") ?? (curInit > 0 ? curInit : et * 0.01);
                double minVal = OptionalDouble(options, "minStep") ?? (curMin > 0 ? curMin : 1e-8);
                double maxVal = OptionalDouble(options, "maxStep") ?? (curMax > 0 ? curMax : et * 0.1);
                int maxAdj = OptionalInt(options, "maxStepAdjustments") ?? (curAdj > 0 ? curAdj : 5);
                Need(minVal > 0 && maxVal >= minVal && initVal >= minVal && initVal <= maxVal,
                    "非线性自动步长必须满足 0 < minStep <= initialStep <= maxStep。");
                nl.SetAutomaticTimeIncrement(initVal, minVal, maxVal, maxAdj);
            }

            if (options.TryGetProperty("largeDisplacement", out var ld) && ld.ValueKind is JsonValueKind.True or JsonValueKind.False)
                nl.UseLargeDisplacement2 = ld.GetBoolean();
            if (options.TryGetProperty("largeStrain", out var ls) && ls.ValueKind is JsonValueKind.True or JsonValueKind.False)
                nl.UseLargeStrain2 = ls.GetBoolean();
            if (options.TryGetProperty("updateLoadDirection", out var uld) && uld.ValueKind is JsonValueKind.True or JsonValueKind.False)
                nl.UseUpdateLoadDirection2 = uld.GetBoolean();

            if (OptString(options, "controlMethod") is string cm)
            {
                nl.ControlMethodType = cm.Trim().ToLowerInvariant() switch
                {
                    "force" => (int)swsNonLinearOptionControlMethodType_e.swsNonLinearControl_Force,
                    "displacement" => (int)swsNonLinearOptionControlMethodType_e.swsNonLinearControl_Displacement,
                    "arc_length" or "arclength" => (int)swsNonLinearOptionControlMethodType_e.swsNonLinearControl_ArcLength,
                    _ => throw new ArgumentException($"不支持的非线性 controlMethod \"{cm}\"；支持 force/displacement/arc_length。")
                };
            }

            if (OptString(options, "iterativeMethod") is string im)
            {
                nl.IterativeMethodType = im.Trim().ToLowerInvariant() switch
                {
                    "modified_newton_raphson" or "mnr" => (int)swsNonLinearOptionIterativeMethodType_e.swsNonLinearIterative_ModifiedNewtonRaphson,
                    "newton_raphson" or "nr" => (int)swsNonLinearOptionIterativeMethodType_e.swsNonLinearIterative_NewtonRaphson,
                    _ => throw new ArgumentException($"不支持的非线性 iterativeMethod \"{im}\"；支持 modified_newton_raphson/newton_raphson。")
                };
            }

            if (OptString(options, "integrationMethod") is string intm)
            {
                nl.IntegrationMethodType = intm.Trim().ToLowerInvariant() switch
                {
                    "newmark" => (int)swsNonLinearOptionIntegrationMethodType_e.swsNonLinearIntegration_Newmark,
                    "wilson_theta" or "wilson" => (int)swsNonLinearOptionIntegrationMethodType_e.swsNonLinearIntegration_WilsonTheta,
                    "central_difference" => (int)swsNonLinearOptionIntegrationMethodType_e.swsNonLinearIntegration_CentralDifference,
                    _ => throw new ArgumentException($"不支持的非线性 integrationMethod \"{intm}\"；支持 newmark/wilson_theta/central_difference。")
                };
            }

            if (OptString(options, "solver") is string solverStr)
                nl.SolverType = ParseSolverType(solverStr);

            if (TryReadCurveData(options, out double[]? globalCurve))
                nl.SetTimeCurve2(globalCurve, out _);

            int setErr = study.SetNonLinearStudyOptions(nl);
            if (setErr != 0)
                throw new InvalidOperationException($"提交非线性算例选项失败：{EnumLabel<swsNonLinearStudyOptionsError_e>(setErr)}。");

            bool saveAllSteps = OptBool(options, "saveAllSteps", true);
            if (saveAllSteps && study.StudyResultOptions is ICWStudyResultOptions resOpts)
            {
                try
                {
                    resOpts.SaveResultsForSolutionStepsOption = (int)swsSaveResultsOption_e.swsSaveResultsOption_ForAllSolutionSteps;
                    resOpts.SaveStresses2 = true;
                }
                catch { }
            }
        }

        return DescribeNonlinearOptions(study);
    }

    // =========================================================================
    // 3. 线性动力学 (Linear Dynamic: Modal Time History / Harmonic / Random)
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    object ConfigureDynamicStudy(IModelDoc2 doc, string documentId, ICWStudy study, JsonElement options)
    {
        var dyn = study.DynamicStudyOptions
            ?? throw new InvalidOperationException("当前算例不支持 DynamicStudyOptions。");
        int subType = study.DynamicAnalysisSubType;

        int modeCount = options.ValueKind == JsonValueKind.Object
            ? (OptionalInt(options, "modeCount") ?? OptionalInt(options, "numberOfModes") ?? 5)
            : 5;
        Need(modeCount is >= 1 and <= 200, "线性动力学 modeCount 范围 1..200。");
        dyn.SetFrequencyOption2((int)swsFrequencyStudyOption_e.swsFrequencyStudyOptionNumberFrequencies, modeCount);

        double rangeStart = 0.0;
        double rangeEnd = 1.0;

        if (subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeTransient)
        {
            dyn.GetTimeHistoryTimeRangeValues2(out double curStart, out double curEnd, out double curInc);
            double tStart = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "startTimeSec") ?? (curStart >= 0 ? curStart : 0.0)) : 0.0;
            double tEnd = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "endTimeSec") ?? (curEnd > tStart ? curEnd : 0.1)) : 0.1;
            double tInc = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "timeIncrementSec") ?? (curInc > 0 ? curInc : (tEnd - tStart) / 20.0)) : (tEnd - tStart) / 20.0;
            Need(tStart >= 0 && tEnd > tStart && tInc > 0 && tInc <= (tEnd - tStart),
                "模态时间历史必须满足 0 <= startTimeSec < endTimeSec 且 0 < timeIncrementSec <= (endTimeSec - startTimeSec)。");
            dyn.SetTimeHistoryTimeRangeValues2(tStart, tEnd, tInc);

            if (options.ValueKind == JsonValueKind.Object && OptString(options, "integrationMethod") is string im)
            {
                int code = im.Trim().ToLowerInvariant() switch
                {
                    "newmark" => (int)swsTimeIntegrationMethod_e.swsTimeIntegrationMethod_Newmark,
                    "wilson_theta" or "wilson" => (int)swsTimeIntegrationMethod_e.swsTimeIntegrationMethod_WilsonTheta,
                    _ => throw new ArgumentException($"模态时间历史不支持 integrationMethod \"{im}\"；支持 newmark/wilson_theta。")
                };
                dyn.SetTimeHistoryIntegrationMethod2(code);
            }

            if (study.StudyResultOptions is ICWStudyResultOptions resOpts)
            {
                try
                {
                    resOpts.SaveResultsForSolutionStepsOption = (int)swsSaveResultsOption_e.swsSaveResultsOption_ForAllSolutionSteps;
                    resOpts.SaveStresses2 = true;
                }
                catch { }
            }
            rangeStart = tStart;
            rangeEnd = tEnd;
        }
        else if (subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeHarmonic)
        {
            dyn.SetHarmonicFrequencyUnits2((int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec);
            try { dyn.HarmonicFrequencyUnits = (int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec; } catch { }

            dyn.GetHarmonicFrequencyLowerLimit2(out double curLow);
            dyn.GetHarmonicFrequencyUpperLimit2(out double curHigh);
            double lowHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "lowerFrequencyHz") ?? OptionalDouble(options, "minFrequencyHz") ?? (curLow >= 0 ? curLow : 0.0))
                : 0.0;
            double highHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "upperFrequencyHz") ?? OptionalDouble(options, "maxFrequencyHz") ?? (curHigh > lowHz ? curHigh : Math.Max(1000.0, lowHz + 500.0)))
                : Math.Max(1000.0, lowHz + 500.0);
            Need(lowHz >= 0 && highHz > lowHz, "谐波分析频率范围必须满足 0 <= lowerFrequencyHz < upperFrequencyHz。");

            if (lowHz >= curHigh)
            {
                dyn.SetHarmonicFrequencyUpperLimit2(highHz);
                dyn.SetHarmonicFrequencyLowerLimit2(lowHz);
            }
            else
            {
                dyn.SetHarmonicFrequencyLowerLimit2(lowHz);
                dyn.SetHarmonicFrequencyUpperLimit2(highHz);
            }

            if (options.ValueKind == JsonValueKind.Object && (OptionalInt(options, "frequencyPoints") ?? OptionalInt(options, "noOfPoints")) is int pts && pts >= 2)
                dyn.SetHarmonicNoOfPoints2(pts);

            rangeStart = lowHz;
            rangeEnd = highHz;
        }
        else if (subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom)
        {
            dyn.SetRandomVibrationFrequencyUnits2((int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec);
            try { dyn.RandomVibrationFrequencyUnits = (int)swsFrequencyUnit_e.swsFrequencyUnit_CyclesPerSec; } catch { }

            dyn.GetRandomVibrationFrequencyLowerLimit2(out double curLow);
            dyn.GetRandomVibrationFrequencyUpperLimit2(out double curHigh);
            double lowHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "lowerFrequencyHz") ?? OptionalDouble(options, "minFrequencyHz") ?? (curLow > 0 ? curLow : 10.0))
                : 10.0;
            double highHz = options.ValueKind == JsonValueKind.Object
                ? (OptionalDouble(options, "upperFrequencyHz") ?? OptionalDouble(options, "maxFrequencyHz") ?? (curHigh > lowHz ? curHigh : Math.Max(2000.0, lowHz + 500.0)))
                : Math.Max(2000.0, lowHz + 500.0);
            Need(lowHz > 0 && highHz > lowHz, "随机振动频率范围必须满足 0 < lowerFrequencyHz < upperFrequencyHz。");

            if (lowHz >= curHigh)
            {
                dyn.SetRandomVibrationFrequencyUpperLimit2(highHz);
                dyn.SetRandomVibrationFrequencyLowerLimit2(lowHz);
            }
            else
            {
                dyn.SetRandomVibrationFrequencyLowerLimit2(lowHz);
                dyn.SetRandomVibrationFrequencyUpperLimit2(highHz);
            }

            if (options.ValueKind == JsonValueKind.Object && (OptionalInt(options, "frequencyPoints") ?? OptionalInt(options, "noOfPoints")) is int pts && pts >= 2)
                dyn.SetRandomVibrationNoOfFrequencyPoints2(pts);

            rangeStart = lowHz;
            rangeEnd = highHz;
        }

        if (options.ValueKind == JsonValueKind.Object && OptString(options, "solver") is string solverStr)
            dyn.SolverType = ParseSolverType(solverStr);

        // 配置阻尼选项 (ICWDampingOptions)
        var damp = study.DampingOptions;
        if (damp != null)
        {
            string dampType = options.ValueKind == JsonValueKind.Object
                ? (OptString(options, "dampingType") ?? "modal")
                : "modal";
            if (string.Equals(dampType, "rayleigh", StringComparison.OrdinalIgnoreCase))
            {
                double alpha = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "rayleighAlpha") ?? 0.0) : 0.0;
                double beta = options.ValueKind == JsonValueKind.Object ? (OptionalDouble(options, "rayleighBeta") ?? 0.001) : 0.001;
                damp.DampingType = (int)swsDampingType_e.swsDampingType_Rayleigh;
                damp.ComputeFromMaterialDamping = 0;
                try { damp.ComputeFromMaterialDamping2 = false; } catch { }
                damp.SetRayleighDampingCoefficients(alpha, beta);
            }
            else
            {
                double ratio = options.ValueKind == JsonValueKind.Object
                    ? (OptionalDouble(options, "dampingRatio") ?? 0.02)
                    : 0.02;
                Need(ratio is >= 0.0 and < 1.0, "模态阻尼比 dampingRatio 必须在 [0, 1) 范围内（例如 0.02 表示 2%）。");
                damp.DampingType = (int)swsDampingType_e.swsDampingType_Modal;
                damp.ComputeFromMaterialDamping = 0;
                try { damp.ComputeFromMaterialDamping2 = false; } catch { }
                damp.ClearAllDampingRatios();

                int dErr = damp.SetDampingRatios(1, new double[] { 1.0, modeCount, ratio });
                if (dErr != 0)
                    dErr = damp.SetDampingRatios(1, new object[] { 1, modeCount, ratio });
                if (dErr != 0)
                    throw new InvalidOperationException($"设置模态阻尼比失败：{EnumLabel<swsSetDampingRatiosError_e>(dErr)}。");
            }
        }

        // 可选统一基础激励 (Uniform Base Excitation)
        object? addedExcitation = null;
        if (options.ValueKind == JsonValueKind.Object
            && (options.TryGetProperty("baseExcitation", out var excEl) || options.TryGetProperty("excitation", out excEl))
            && excEl.ValueKind == JsonValueKind.Object)
        {
            addedExcitation = AddDynamicBaseExcitation(doc, documentId, study, excEl, subType, rangeStart, rangeEnd);
        }

        return new
        {
            options = DescribeDynamicOptions(study),
            addedBaseExcitation = addedExcitation
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    object AddDynamicBaseExcitation(
        IModelDoc2 doc,
        string documentId,
        ICWStudy study,
        JsonElement excEl,
        int subType,
        double rangeStart,
        double rangeEnd)
    {
        string kind = (OptString(excEl, "kind") ?? OptString(excEl, "type") ?? "acceleration").Trim().ToLowerInvariant();
        int excType;
        int unitCode;
        double value;

        switch (kind)
        {
            case "acceleration":
            {
                excType = (int)swsBaseExcitationType_e.swsBaseExcitationType_Acceleration;
                if (OptionalDouble(excEl, "valueG") is double gVal)
                {
                    unitCode = (int)swsAccelerationUnit_e.swsAccelerationUnit_g;
                    value = gVal;
                }
                else
                {
                    unitCode = (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec;
                    value = OptionalDouble(excEl, "valueMS2") ?? OptionalDouble(excEl, "value") ?? 9.81;
                }
                break;
            }
            case "velocity":
                excType = (int)swsBaseExcitationType_e.swsBaseExcitationType_Velocity;
                unitCode = (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec;
                value = OptionalDouble(excEl, "valueMS") ?? OptionalDouble(excEl, "value") ?? 1.0;
                break;
            case "displacement":
                excType = (int)swsBaseExcitationType_e.swsBaseExcitationType_Displacement;
                unitCode = (int)swsLinearUnit_e.swsLinearUnitMillimeters;
                value = OptionalDouble(excEl, "valueMm") ?? OptionalDouble(excEl, "value") ?? 1.0;
                break;
            default:
                throw new ArgumentException($"不支持的 baseExcitation.kind \"{kind}\"；支持 acceleration/velocity/displacement。");
        }

        object dirEntity = ResolveGravityOrReferenceEntity(
            doc,
            documentId,
            OptString(excEl, "direction") ?? OptString(excEl, "reference"),
            preferredPlaneIndex: 1);

        var lrm = study.LoadsAndRestraintsManager;
        // 平面/基准面法向在 SOLIDWORKS BaseExcitation 中为第 3 分量 (Dir3)，直边/基准轴为第 1 分量 (Dir1)
        var exc = lrm.AddUniformBaseExcitation2(excType, dirEntity, unitCode, false, 0.0, false, 0.0, true, value, out int err);
        if (err != 0 || exc == null)
            exc = lrm.AddUniformBaseExcitation2(excType, dirEntity, unitCode, true, value, false, 0.0, false, 0.0, out err);
        if (err != 0 || exc == null)
            throw new InvalidOperationException($"添加基础激励失败：{EnumLabel<swsBaseExcitationEndEditError_e>(err)}。");

        double[]? curveData = null;
        if (!TryReadCurveData(excEl, out curveData))
        {
            double x0 = subType == (int)swsDynamicAnalysisSubType_e.swsDynamicAnalysisSubTypeRandom
                ? Math.Max(1.0, rangeStart)
                : Math.Max(0.0, rangeStart);
            double x1 = Math.Max(x0 + 1e-3, rangeEnd);
            curveData = [2.0, x0, 1.0, x1, 1.0];
        }

        exc.BaseExcitationBeginEdit();
        if (OptBool(excEl, "reverse", false))
            exc.SetExcitationReverseDirections2(true, true, true, false);
        exc.SetTimeOrFrequencyCurve2(curveData, out int curveErr);
        int endErr = exc.BaseExcitationEndEdit();
        if (endErr != 0)
            throw new InvalidOperationException($"提交基础激励曲线失败：{EnumLabel<swsBaseExcitationEndEditError_e>(endErr)} (curveErr={curveErr})。");

        var lr = (ICWLoadsAndRestraints)exc;
        return new { kind, value, unitCode, name = lr.Name, handle = Pack(exc, documentId) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DescribeDropTestOptions(ICWStudy study)
    {
        ICWDropTestSetup? s = null;
        try { s = study.DropTestSetup; } catch { }
        var dtOpts = study.DropTestStudyOptions;
        var resOpts = study.DropTestResultOptions;
        if (s == null) return new { mode = "droptest", configured = false };

        return new
        {
            mode = "droptest",
            configured = true,
            dropType = s.DropType == (int)swsDropType_e.swsDropType_DropHeight ? "height" : "velocity",
            dropHeightMm = LinearValueToMm(s.DropHeightUnit, s.DropHeight),
            dropHeightFrom = s.DropHeightType == (int)swsDropHeightType_e.swsDropHeightType_FromCentroid ? "centroid" : "lowest_point",
            impactVelocityMS = VelocityValueToMS(s.VelocityUnit, s.Velocity),
            gravityMS2 = s.Gravity,
            flipGravity = s.FlipGravityDirection2,
            targetOrientation = s.TargetOrientationType == (int)swsDropTargetOrientationType_e.swsDropTargetOrientationType_NormalToGravity
                ? "normal_to_gravity"
                : "parallel_to_plane",
            targetStiffness = s.TargetStiffnessType == (int)swsDropTargetStiffnessType_e.swsDropTargetStiffnessType_RigidTarget
                ? "rigid"
                : "flexible",
            frictionCoefficient = s.FrictionCoefficient,
            criticalDampingRatio = s.CriticalDampingRatio,
            largeDisplacement = dtOpts?.LargeDisplacement2,
            solutionTimeAfterImpactMicrosec = resOpts?.SolutionTimeAfterImpact,
            noOfPlots = resOpts?.NoOfPlots,
            noOfGraphSteps = resOpts?.NoOfGraphSteps
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DescribeNonlinearOptions(ICWStudy study)
    {
        var nl = study.NonLinearStudyOptions;
        if (nl == null) return new { mode = "nonlinear", configured = false };
        nl.GetAutomaticTimeIncrement(out double initStep, out double minStep, out double maxStep, out int maxAdj);
        return new
        {
            mode = "nonlinear",
            subType = study.NonlinearAnalysisSubType == (int)swsNonlinearAnalysisSubType_e.swsNonlinearAnalysisSubTypeDynamic ? "dynamic" : "static",
            startTime = nl.StartTime,
            endTime = nl.EndTime,
            steppingMode = nl.TimeIncrement == 1 ? "fixed" : "automatic",
            fixedTimeIncrement = nl.FixedTimeIncrement,
            automaticStepping = new { initialStep = initStep, minStep, maxStep, maxStepAdjustments = maxAdj },
            largeDisplacement = nl.UseLargeDisplacement2,
            largeStrain = nl.UseLargeStrain2,
            updateLoadDirection = nl.UseUpdateLoadDirection2,
            controlMethod = EnumLabel<swsNonLinearOptionControlMethodType_e>(nl.ControlMethodType),
            iterativeMethod = EnumLabel<swsNonLinearOptionIterativeMethodType_e>(nl.IterativeMethodType),
            integrationMethod = EnumLabel<swsNonLinearOptionIntegrationMethodType_e>(nl.IntegrationMethodType),
            solver = EnumLabel<swsSolverType_e>(nl.SolverType)
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object DescribeDynamicOptions(ICWStudy study)
    {
        var dyn = study.DynamicStudyOptions;
        int sub = study.DynamicAnalysisSubType;
        if (dyn == null) return new { mode = "dynamic", subType = DynamicSubTypeName(sub) };

        dyn.GetFrequencyOption2(out int freqOpt, out double freqVal);
        dyn.GetTimeHistoryTimeRangeValues2(out double tStart, out double tEnd, out double tInc);
        dyn.GetHarmonicFrequencyLowerLimit2(out double hLow);
        dyn.GetHarmonicFrequencyUpperLimit2(out double hHigh);
        dyn.GetHarmonicNoOfPoints2(out int hPts);
        dyn.GetRandomVibrationFrequencyLowerLimit2(out double rLow);
        dyn.GetRandomVibrationFrequencyUpperLimit2(out double rHigh);
        dyn.GetRandomVibrationNoOfFrequencyPoints2(out int rPts);

        var damp = study.DampingOptions;
        object? dampSummary = null;
        if (damp != null)
        {
            damp.GetRayleighDampingCoefficients(out double alpha, out double beta);
            var rawRatios = damp.GetDampingRatios() as Array;
            double[]? modalTable = rawRatios?.Cast<object>().Select(Convert.ToDouble).ToArray();
            dampSummary = new
            {
                dampingType = damp.DampingType == (int)swsDampingType_e.swsDampingType_Rayleigh ? "rayleigh" : "modal",
                modalDampingTable = modalTable,
                rayleighAlpha = alpha,
                rayleighBeta = beta
            };
        }

        return new
        {
            mode = "dynamic",
            subTypeCode = sub,
            subType = DynamicSubTypeName(sub),
            frequencyOption = freqOpt,
            modeCount = (int)Math.Round(freqVal),
            timeHistory = sub == 0 ? new { startTimeSec = tStart, endTimeSec = tEnd, timeIncrementSec = tInc } : null,
            harmonic = sub == 1 ? new { lowerFrequencyHz = hLow, upperFrequencyHz = hHigh, frequencyPoints = hPts } : null,
            randomVibration = sub == 2 ? new { lowerFrequencyHz = rLow, upperFrequencyHz = rHigh, frequencyPoints = rPts } : null,
            damping = dampSummary,
            solver = EnumLabel<swsSolverType_e>(dyn.SolverType)
        };
    }

    // =========================================================================
    // 辅助解析方法
    // =========================================================================
    [MethodImpl(MethodImplOptions.NoInlining)]
    static (object[] history, object peaks) CollectMultiStepEnvelope(
        ICWResults res,
        int maxSteps,
        double[] stepX,
        int stressCode,
        int dispCode,
        bool includeKinematics,
        bool harmonic)
    {
        int total = Math.Max(1, maxSteps);
        // 超过 30 步时均匀采样并确保包含第 1 步与最后一步，防止超大步数导致 COM 往返耗时过长
        var stepIndices = new List<int>();
        if (total <= 30)
        {
            for (int s = 1; s <= total; s++) stepIndices.Add(s);
        }
        else
        {
            for (int i = 0; i < 30; i++)
            {
                int s = 1 + (int)Math.Round(i * (total - 1.0) / 29.0);
                if (!stepIndices.Contains(s)) stepIndices.Add(s);
            }
        }

        double peakStress = double.NegativeInfinity;
        int peakStressStep = 1;
        double? peakStressX = null;

        double peakDisp = double.NegativeInfinity;
        int peakDispStep = 1;
        double? peakDispX = null;

        double peakVel = double.NegativeInfinity;
        int peakVelStep = 1;

        double peakAcc = double.NegativeInfinity;
        int peakAccStep = 1;

        var rows = new List<object>(stepIndices.Count);
        foreach (int s in stepIndices)
        {
            double? xVal = s >= 1 && s <= stepX.Length ? stepX[s - 1] : null;
            double? sMax = harmonic
                ? TryReadHarmonicMaxStressMpa(res, stressCode, s)
                : TryReadScalarMaxStressMpa(res, stressCode, s);
            double? dMax = harmonic
                ? TryReadHarmonicMaxDispMm(res, dispCode, s)
                : TryReadScalarMaxDisplacementMm(res, dispCode, s);
            double? vMax = includeKinematics ? TryReadScalarMaxVelocityMS(res, s) : null;
            double? aMax = includeKinematics ? TryReadScalarMaxAccelerationMS2(res, s) : null;

            if (sMax.HasValue && sMax.Value > peakStress)
            {
                peakStress = sMax.Value;
                peakStressStep = s;
                peakStressX = xVal;
            }
            if (dMax.HasValue && dMax.Value > peakDisp)
            {
                peakDisp = dMax.Value;
                peakDispStep = s;
                peakDispX = xVal;
            }
            if (vMax.HasValue && vMax.Value > peakVel)
            {
                peakVel = vMax.Value;
                peakVelStep = s;
            }
            if (aMax.HasValue && aMax.Value > peakAcc)
            {
                peakAcc = aMax.Value;
                peakAccStep = s;
            }

            rows.Add(new
            {
                step = s,
                timeOrFrequency = xVal,
                maxStressMpa = sMax,
                maxDisplacementMm = dMax,
                maxVelocityMS = vMax,
                maxAccelerationMS2 = aMax
            });
        }

        var peaks = new
        {
            sampledSteps = stepIndices.Count,
            totalSteps = maxSteps,
            maxStressMpa = double.IsFinite(peakStress) ? (double?)peakStress : null,
            maxStressStep = double.IsFinite(peakStress) ? (int?)peakStressStep : null,
            maxStressTimeOrFrequency = peakStressX,
            maxDisplacementMm = double.IsFinite(peakDisp) ? (double?)peakDisp : null,
            maxDisplacementStep = double.IsFinite(peakDisp) ? (int?)peakDispStep : null,
            maxDisplacementTimeOrFrequency = peakDispX,
            maxVelocityMS = includeKinematics && double.IsFinite(peakVel) ? (double?)peakVel : null,
            maxVelocityStep = includeKinematics && double.IsFinite(peakVel) ? (int?)peakVelStep : null,
            maxAccelerationMS2 = includeKinematics && double.IsFinite(peakAcc) ? (double?)peakAcc : null,
            maxAccelerationStep = includeKinematics && double.IsFinite(peakAcc) ? (int?)peakAccStep : null
        };

        return (rows.ToArray(), peaks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double[] ReadStepTimesOrFrequencies(ICWResults res, int maxSteps)
    {
        try
        {
            var raw = res.GetTimeOrFrequencyAtEachStep2(true, out int err) as Array;
            if ((err != 0 || raw == null || raw.Length == 0))
                raw = res.GetTimeOrFrequencyAtEachStep2(false, out err) as Array;
            if (err != 0 || raw == null || raw.Length == 0) return [];

            if (maxSteps > 0 && raw.Length == maxSteps * 2
                && Math.Abs(Convert.ToDouble(raw.GetValue(0)) - 1.0) < 1e-9
                && (maxSteps < 2 || Math.Abs(Convert.ToDouble(raw.GetValue(2)) - 2.0) < 1e-9))
            {
                var paired = new double[maxSteps];
                for (int i = 0; i < maxSteps; i++)
                    paired[i] = Convert.ToDouble(raw.GetValue(i * 2 + 1));
                return paired;
            }

            return raw.Cast<object>().Select(Convert.ToDouble).ToArray();
        }
        catch
        {
            return [];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxStressMpa(ICWResults res, int stressCode, int step)
    {
        var raw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadHarmonicMaxStressMpa(ICWResults res, int stressCode, int step)
    {
        var raw = res.GetMinMaxStressForHarmonic2(stressCode, false, true, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out int err);
        if (err != 0) raw = res.GetMinMaxStress(stressCode, 0, step, null, (int)swsStrengthUnit_e.swsStrengthUnitNewtonPerSquareMillimeter, out err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxDisplacementMm(ICWResults res, int dispCode, int step)
    {
        var raw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false, absMax: dispCode != (int)swsDisplacementComponent_e.swsDisplacementComponentURES);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadHarmonicMaxDispMm(ICWResults res, int dispCode, int step)
    {
        var raw = res.GetMinMaxDisplacementForHarmonic(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out int err);
        if (err != 0) raw = res.GetMinMaxDisplacement(dispCode, step, null, (int)swsLinearUnit_e.swsLinearUnitMillimeters, out err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxVelocityMS(ICWResults res, int step)
    {
        var raw = res.GetMinMaxVelocity((int)swsVelocityComponent_e.swsVelocityComponentVRES, step, null, (int)swsVelocityUnit_e.swsVelocityUnit_MetersPerSec, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMaxAccelerationMS2(ICWResults res, int step)
    {
        var raw = res.GetMinMaxAcceleration((int)swsAccelerationComponent_e.swsAccelerationComponentARES, step, null, (int)swsAccelerationUnit_e.swsAccelerationUnit_MetersPerSquareSec, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadScalarMinFos(ICWResults res, int fosCode, int step)
    {
        var raw = res.GetMinMaxFactorOfSafety(true, null, fosCode, 0, out int err);
        if (err != 0) raw = res.GetMinMaxFactorOfSafety2(true, null, fosCode, 0, step, out err);
        if (err != 0 || raw is not Array arr) return null;
        if (arr.Length == 2) return Convert.ToDouble(arr.GetValue(0));
        if (arr.Length >= 4) return Convert.ToDouble(arr.GetValue(1));
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadFirstFrequencyHz(ICWResults res)
    {
        var raw = res.GetResonantFrequencies(out int err);
        if (err != 0 || raw is not Array arr || arr.Length < 4) return null;
        return Convert.ToDouble(arr.GetValue(2));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadFirstBucklingFactor(ICWResults res, int? expectedModeCount = null)
    {
        var raw = res.GetBucklingLoadFactors(out int err);
        if (err != 0 || raw is not Array arr || arr.Length < 1) return null;
        var vals = new double[arr.Length];
        for (int i = 0; i < arr.Length; i++) vals[i] = Convert.ToDouble(arr.GetValue(i));
        return EngineeringMath.IsBucklingFactorArrayPaired(vals, expectedModeCount) ? vals[1] : vals[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static double? TryReadMaxTemperatureC(ICWResults res, int step)
    {
        var raw = res.GetMinMaxThermal((int)swsThermalResultComponentTypes_e.swsThermalResultComponentTypes_TEMP, step, null, (int)swsTemperatureUnit_e.swsTemperatureUnitCelsius, out int err);
        return ExtractArrayScalar(raw, err, takeMin: false);
    }

    static double? ExtractArrayScalar(object? raw, int err, bool takeMin, bool absMax = false)
    {
        if (err != 0 || raw is not Array arr || arr.Length < 4) return null;
        double vMin = Convert.ToDouble(arr.GetValue(1));
        double vMax = Convert.ToDouble(arr.GetValue(3));
        if (absMax) return Math.Max(Math.Abs(vMin), Math.Abs(vMax));
        return takeMin ? vMin : vMax;
    }
}
