using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swmotionstudy;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
}
