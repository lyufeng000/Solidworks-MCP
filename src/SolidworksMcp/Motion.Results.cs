using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swmotionstudy;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
