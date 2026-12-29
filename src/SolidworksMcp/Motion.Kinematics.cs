using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swmotionstudy;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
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
                try
                {
                    if (xf.ArrayData is double[] xfData && xfData.Length >= 12)
                    {
                        var affine = AffineTransform3D.FromSwArrayData(xfData);
                        origAll[c][k] = affine.Origin;
                        cmAll[c][k] = affine.TransformPoint(localCoM[c]);
                        rotAll[c][k] = affine.LinearMatrix3x3;
                    }
                    else
                    {
                        origAll[c][k] = [0, 0, 0];
                        cmAll[c][k] = [0, 0, 0];
                        rotAll[c][k] = MotionUtil.Identity3();
                    }
                }
                finally
                {
                    SafeReleaseCom(xf);
                }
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
}

internal static partial class MotionUtil
{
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
