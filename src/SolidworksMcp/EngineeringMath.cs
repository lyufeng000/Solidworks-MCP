namespace SolidworksMcp;

internal static class EngineeringMath
{
    // Each independent link has one sign for ALL axes. A convex norm attains a maximum at a box vertex.
    internal static double? MaxOffset(IReadOnlyList<double[]> offsets)
    {
        var varying = offsets.Where(v => v.Any(x => x != 0)).ToArray();
        if (varying.Length > 16) return null;
        double maxSquared = 0;
        void Visit(int i, double x, double y, double z)
        {
            if (i == varying.Length)
            {
                maxSquared = Math.Max(maxSquared, x*x + y*y + z*z);
                return;
            }
            var v = varying[i];
            Visit(i + 1, x + v[0], y + v[1], z + v[2]);
            Visit(i + 1, x - v[0], y - v[1], z - v[2]);
        }
        Visit(0, 0, 0, 0);
        return Math.Sqrt(maxSquared);
    }

    // A single symmetric bounded variate projected onto the analysis axis.
    internal static double BoundedCdf(string distribution, double x)
    {
        if (x <= -1) return 0;
        if (x >= 1) return 1;
        return distribution switch
        {
            "uniform" => (x + 1) / 2,
            "triangular" => x <= 0 ? (1+x)*(1+x)/2 : 1 - (1-x)*(1-x)/2,
            _ => throw new ArgumentException("需要均匀或三角分布。")
        };
    }

    internal static double PointSegmentDistance(double[] p, double[] a, double[] b)
    {
        double dot = 0, lengthSquared = 0;
        for (int i = 0; i < 3; i++)
        {
            double v = b[i] - a[i];
            dot += (p[i] - a[i]) * v;
            lengthSquared += v * v;
        }
        double t = lengthSquared == 0 ? 0 : Math.Clamp(dot / lengthSquared, 0, 1);
        double sum = 0;
        for (int i = 0; i < 3; i++)
        {
            double delta = p[i] - (a[i] + t * (b[i] - a[i]));
            sum += delta * delta;
        }
        return Math.Sqrt(sum);
    }

    internal static string VolumeStatus(double? actual, double target, double? tolerance, bool converged)
    {
        if (!converged || !actual.HasValue || !tolerance.HasValue || !double.IsFinite(actual.Value)) return "unknown";
        return Math.Abs(actual.Value - target) <= tolerance.Value ? "pass" : "fail";
    }

    internal static string Status(IEnumerable<string> statuses)
    {
        var items = statuses.ToHashSet();
        return items.Contains("fail") ? "fail" : items.Contains("unknown") ? "unknown" :
            items.Contains("warning") ? "warning" : items.Contains("pass") ? "pass" : "notApplicable";
    }

    internal const int SwTolValidForType = 0; // swDimensionToleranceWarning_e.swDimensionTolerance_ValidForType
    internal const int SwTolBilateral = 2;    // swTolType_e.swTolBILAT
    internal const int SwTolLimit = 3;        // swTolType_e.swTolLIMIT
    internal const int SwTolSymmetric = 4;    // swTolType_e.swTolSYMMETRIC
    internal const int SwTolMin = 5;          // swTolType_e.swTolMIN
    internal const int SwTolMax = 6;          // swTolType_e.swTolMAX
    internal const int SwTolFitWithTol = 8;   // swTolType_e.swTolFITWITHTOL
    internal const int SwTolFitTolOnly = 9;   // swTolType_e.swTolFITTOLONLY
    internal const int SwTolBlock = 10;       // swTolType_e.swTolBLOCK
    internal const int SwTolGeneral = 11;     // swTolType_e.swTolGeneral

    internal static bool ComputeSwToleranceOffsets(
        int tolType,
        double nomSi,
        int minStatus,
        double minVal,
        int maxStatus,
        double maxVal,
        out double plusSi,
        out double minusSi,
        Func<double>? fallbackMin = null,
        Func<double>? fallbackMax = null)
    {
        plusSi = 0;
        minusSi = 0;

        bool minValid = minStatus == SwTolValidForType && double.IsFinite(minVal);
        bool maxValid = maxStatus == SwTolValidForType && double.IsFinite(maxVal);

        static bool TryFallback(Func<double>? getter, out double value)
        {
            value = 0;
            if (getter == null) return false;
            try
            {
                double v = getter();
                if (!double.IsFinite(v)) return false;
                value = v;
                return true;
            }
            catch
            {
                return false;
            }
        }

        switch (tolType)
        {
            case SwTolMin:
                if (!minValid && TryFallback(fallbackMin, out var fbMin))
                {
                    minVal = fbMin;
                    minValid = true;
                }
                if (!minValid) return false;
                plusSi = 0;
                minusSi = minVal <= 0 ? minVal : 0;
                return true;

            case SwTolMax:
                if (!maxValid && TryFallback(fallbackMax, out var fbMax))
                {
                    maxVal = fbMax;
                    maxValid = true;
                }
                if (!maxValid) return false;
                plusSi = maxVal >= 0 ? maxVal : 0;
                minusSi = 0;
                return true;

            case SwTolSymmetric:
                if (!maxValid && !minValid)
                {
                    if (TryFallback(fallbackMax, out var fbSymMax))
                    {
                        maxVal = fbSymMax;
                        maxValid = true;
                    }
                    if (TryFallback(fallbackMin, out var fbSymMin))
                    {
                        minVal = fbSymMin;
                        minValid = true;
                    }
                }
                if (!maxValid && !minValid) return false;
                double sym = (maxValid, minValid) switch
                {
                    (true, true) => Math.Max(Math.Abs(maxVal), Math.Abs(minVal)),
                    (true, false) => Math.Abs(maxVal),
                    _ => Math.Abs(minVal)
                };
                plusSi = sym;
                minusSi = -sym;
                return sym > 0;

            case SwTolBilateral:
            case SwTolFitWithTol:
            case SwTolFitTolOnly:
            case SwTolBlock:
            case SwTolGeneral:
                if (!minValid && TryFallback(fallbackMin, out var fbBilatMin))
                {
                    minVal = fbBilatMin;
                    minValid = true;
                }
                if (!maxValid && TryFallback(fallbackMax, out var fbBilatMax))
                {
                    maxVal = fbBilatMax;
                    maxValid = true;
                }
                if (!(minValid && maxValid)) return false;
                minusSi = minVal;
                plusSi = maxVal;
                return plusSi >= minusSi;

            case SwTolLimit:
                if (!minValid && TryFallback(fallbackMin, out var fbLimMin))
                {
                    minVal = fbLimMin;
                    minValid = true;
                }
                if (!maxValid && TryFallback(fallbackMax, out var fbLimMax))
                {
                    maxVal = fbLimMax;
                    maxValid = true;
                }
                if (!(minValid && maxValid)) return false;
                plusSi = maxVal - nomSi;
                minusSi = minVal - nomSi;
                return plusSi >= minusSi;

            default:
                return false;
        }
    }

    internal static double[] UnwrapAnglesDeg(IReadOnlyList<double> anglesDeg)
    {
        if (anglesDeg.Count == 0) return [];
        var result = new double[anglesDeg.Count];
        result[0] = anglesDeg[0];
        double offset = 0.0;
        for (int i = 1; i < anglesDeg.Count; i++)
        {
            double delta = anglesDeg[i] - anglesDeg[i - 1];
            while (delta > 180.0) { delta -= 360.0; offset -= 360.0; }
            while (delta < -180.0) { delta += 360.0; offset += 360.0; }
            result[i] = anglesDeg[i] + offset;
        }
        return result;
    }

    internal static double[][] UnwrapAngleVectorsDeg(double[][] vectorsDeg)
    {
        int n = vectorsDeg.Length;
        if (n == 0) return [];
        var result = new double[n][];
        for (int k = 0; k < n; k++)
            result[k] = new double[3];
        for (int axis = 0; axis < 3; axis++)
        {
            var col = new double[n];
            for (int k = 0; k < n; k++) col[k] = vectorsDeg[k][axis];
            var unwrapped = UnwrapAnglesDeg(col);
            for (int k = 0; k < n; k++) result[k][axis] = unwrapped[k];
        }
        return result;
    }

    internal static double[] DifferentiateAnglesDeg(double[] times, double[] anglesDeg)
    {
        int n = times.Length;
        if (n == 0) return [];
        if (n != anglesDeg.Length)
            throw new ArgumentException("times 与 anglesDeg 长度必须一致。");
        var unwrapped = UnwrapAnglesDeg(anglesDeg);
        var deriv = new double[n];
        for (int k = 0; k < n; k++)
        {
            int i0 = k == 0 ? 0 : k - 1;
            int i1 = k == n - 1 ? n - 1 : k + 1;
            double dt = times[i1] - times[i0];
            deriv[k] = dt <= 1e-12 ? 0.0 : (unwrapped[i1] - unwrapped[i0]) / dt;
        }
        return deriv;
    }

    internal static double ResolveCustomCostOverrideManufacturing(
        double customCostOverride,
        double materialCost,
        double setupCostPerPart,
        double toolingCostPerPart)
    {
        if (!double.IsFinite(customCostOverride) || customCostOverride < 0)
            throw new ArgumentOutOfRangeException(nameof(customCostOverride), "customCostOverride 必须为非负有限数值。");
        double fixedFloor = materialCost + setupCostPerPart + toolingCostPerPart;
        if (customCostOverride + 1e-6 < fixedFloor)
        {
            throw new ArgumentException(
                $"customCostOverride ({customCostOverride:F4}) 低于已计算的固定成本下限（材料 {materialCost:F4} + 装夹 {setupCostPerPart:F4} + 模具分摊 {toolingCostPerPart:F4} = {fixedFloor:F4}），无法使分项之和与覆盖总价一致。");
        }
        return Math.Max(0.0, customCostOverride - fixedFloor);
    }

    internal static bool IsBucklingFactorArrayPaired(double[] values, int? expectedModeCount = null)
    {
        int n = values.Length;
        if (n < 2 || n % 2 != 0) return false;
        int pairs = n / 2;
        if (expectedModeCount is > 0)
        {
            if (n == expectedModeCount.Value) return false;
            if (n != expectedModeCount.Value * 2) return false;
        }
        else if (pairs == 1)
        {
            // When mode count is unknown, a 2-element array [1.0, x] is ambiguous because
            // mode 1 can legitimately have a buckling load factor equal to 1.0.
            return false;
        }
        for (int i = 0; i < pairs; i++)
        {
            double idxVal = values[i * 2];
            if (!double.IsFinite(idxVal) || Math.Abs(idxVal - (i + 1)) > 1e-9)
                return false;
        }
        return true;
    }

    // ======================== Batch 7A: AABB Pruning, Affine Transform & Iterative Cox-de Boor ========================

    internal static bool IsValidAabb(double[]? box) =>
        box is { Length: >= 6 }
        && double.IsFinite(box[0]) && double.IsFinite(box[1]) && double.IsFinite(box[2])
        && double.IsFinite(box[3]) && double.IsFinite(box[4]) && double.IsFinite(box[5])
        && box[0] <= box[3] && box[1] <= box[4] && box[2] <= box[5];

    internal static double[] ReflectAabb(double[] box, double[] planeOrigin, double[] planeNormalUnit)
    {
        double ox = planeOrigin[0], oy = planeOrigin[1], oz = planeOrigin[2];
        double nx = planeNormalUnit[0], ny = planeNormalUnit[1], nz = planeNormalUnit[2];
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

        for (int ix = 0; ix < 2; ix++)
        {
            double x = box[ix == 0 ? 0 : 3];
            for (int iy = 0; iy < 2; iy++)
            {
                double y = box[iy == 0 ? 1 : 4];
                for (int iz = 0; iz < 2; iz++)
                {
                    double z = box[iz == 0 ? 2 : 5];
                    double d = 2.0 * ((x - ox) * nx + (y - oy) * ny + (z - oz) * nz);
                    double rx = x - d * nx;
                    double ry = y - d * ny;
                    double rz = z - d * nz;
                    if (rx < minX) minX = rx;
                    if (rx > maxX) maxX = rx;
                    if (ry < minY) minY = ry;
                    if (ry > maxY) maxY = ry;
                    if (rz < minZ) minZ = rz;
                    if (rz > maxZ) maxZ = rz;
                }
            }
        }
        return [minX, minY, minZ, maxX, maxY, maxZ];
    }

    internal static double[] TransformAabb(double[] box, Func<double[], double[]> transformPoint)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        double[] corner = new double[3];

        for (int ix = 0; ix < 2; ix++)
        {
            corner[0] = box[ix == 0 ? 0 : 3];
            for (int iy = 0; iy < 2; iy++)
            {
                corner[1] = box[iy == 0 ? 1 : 4];
                for (int iz = 0; iz < 2; iz++)
                {
                    corner[2] = box[iz == 0 ? 2 : 5];
                    var tp = transformPoint(corner);
                    if (tp[0] < minX) minX = tp[0];
                    if (tp[0] > maxX) maxX = tp[0];
                    if (tp[1] < minY) minY = tp[1];
                    if (tp[1] > maxY) maxY = tp[1];
                    if (tp[2] < minZ) minZ = tp[2];
                    if (tp[2] > maxZ) maxZ = tp[2];
                }
            }
        }
        return [minX, minY, minZ, maxX, maxY, maxZ];
    }

    internal static bool AabbIntersectsExpanded(double[] boxA, double[] boxB, double expand)
    {
        if (!IsValidAabb(boxA) || !IsValidAabb(boxB)) return true;
        if (!double.IsFinite(expand) || expand < 0) expand = 0;
        return boxA[0] - expand <= boxB[3] && boxA[3] + expand >= boxB[0]
            && boxA[1] - expand <= boxB[4] && boxA[4] + expand >= boxB[1]
            && boxA[2] - expand <= boxB[5] && boxA[5] + expand >= boxB[2];
    }

    internal static bool PointInExpandedAabb(double[] point, double[] box, double expand)
    {
        if (!IsValidAabb(box)) return true;
        if (!double.IsFinite(expand) || expand < 0) expand = 0;
        return point[0] >= box[0] - expand && point[0] <= box[3] + expand
            && point[1] >= box[1] - expand && point[1] <= box[4] + expand
            && point[2] >= box[2] - expand && point[2] <= box[5] + expand;
    }

    internal static bool MirroredAabbIntersects(
        double[] srcBoxMm,
        double[] candBoxMm,
        double[] planeOriginMm,
        double[] planeNormalUnit,
        double toleranceMm)
    {
        if (!IsValidAabb(srcBoxMm) || !IsValidAabb(candBoxMm)) return true;
        var reflectedSrc = ReflectAabb(srcBoxMm, planeOriginMm, planeNormalUnit);
        if (!AabbIntersectsExpanded(reflectedSrc, candBoxMm, toleranceMm))
            return false;
        var reflectedCand = ReflectAabb(candBoxMm, planeOriginMm, planeNormalUnit);
        return AabbIntersectsExpanded(srcBoxMm, reflectedCand, toleranceMm);
    }

    internal static double PointToAabbDistance(double[] point, double[] box)
    {
        double dx = point[0] < box[0] ? box[0] - point[0] : (point[0] > box[3] ? point[0] - box[3] : 0.0);
        double dy = point[1] < box[1] ? box[1] - point[1] : (point[1] > box[4] ? point[1] - box[4] : 0.0);
        double dz = point[2] < box[2] ? box[2] - point[2] : (point[2] > box[5] ? point[2] - box[5] : 0.0);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <summary>
    /// Iterative Cox-de Boor B-spline basis values and first derivatives in O(p^2) time.
    /// Matches Piegl &amp; Tiller Algorithm A2.2/A2.3 with zero-denominator guard for repeated knots.
    /// </summary>
    internal static (int Start, double[] N, double[] D) BSplineBasis(int n, int p, double[] knots, double t)
    {
        int lo = p, hi = n;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (t < knots[mid]) hi = mid;
            else lo = mid;
        }
        int start = lo - p;
        if (p == 0)
            return (start, [1.0], [0.0]);

        var prev = new double[p + 1];
        var curr = new double[p + 1];
        prev[0] = 1.0;

        for (int k = 1; k < p; k++)
        {
            double saved = 0.0;
            for (int r = 0; r < k; r++)
            {
                int idx = lo - k + 1 + r;
                double denom = knots[idx + k] - knots[idx];
                if (denom > 0.0)
                {
                    double temp = prev[r] / denom;
                    curr[r] = saved + (knots[idx + k] - t) * temp;
                    saved = (t - knots[idx]) * temp;
                }
                else
                {
                    curr[r] = saved;
                    saved = 0.0;
                }
            }
            curr[k] = saved;
            (prev, curr) = (curr, prev);
        }

        // Now prev[0..p-1] holds degree (p - 1) basis values B(start + 1 + r, p - 1).
        var values = new double[p + 1];
        var derivative = new double[p + 1];

        double savedFinal = 0.0;
        for (int r = 0; r < p; r++)
        {
            int idx = lo - p + 1 + r;
            double denom = knots[idx + p] - knots[idx];
            if (denom > 0.0)
            {
                double temp = prev[r] / denom;
                values[r] = savedFinal + (knots[idx + p] - t) * temp;
                savedFinal = (t - knots[idx]) * temp;
            }
            else
            {
                values[r] = savedFinal;
                savedFinal = 0.0;
            }
        }
        values[p] = savedFinal;

        for (int j = 0; j <= p; j++)
        {
            int i = start + j;
            double a = knots[i + p] - knots[i];
            double b = knots[i + p + 1] - knots[i + 1];
            double left = j > 0 && a > 0.0 ? p / a * prev[j - 1] : 0.0;
            double right = j < p && b > 0.0 ? p / b * prev[j] : 0.0;
            derivative[j] = left - right;
        }

        return (start, values, derivative);
    }
}

/// <summary>
/// Pure-C# 3D affine transform compatible with SOLIDWORKS IMathTransform.ArrayData layout:
/// [r00, r10, r20, r01, r11, r21, r02, r12, r22, tx, ty, tz, scale, ...].
/// Evaluates p' = scale * R * p + t without allocating COM IMathPoint / IMathVector objects.
/// </summary>
internal readonly struct AffineTransform3D
{
    public readonly double M00, M01, M02;
    public readonly double M10, M11, M12;
    public readonly double M20, M21, M22;
    public readonly double Tx, Ty, Tz;
    public readonly double Scale;

    public AffineTransform3D(
        double m00, double m01, double m02,
        double m10, double m11, double m12,
        double m20, double m21, double m22,
        double tx, double ty, double tz,
        double scale = 1.0)
    {
        M00 = m00; M01 = m01; M02 = m02;
        M10 = m10; M11 = m11; M12 = m12;
        M20 = m20; M21 = m21; M22 = m22;
        Tx = tx; Ty = ty; Tz = tz;
        Scale = scale;
    }

    public static AffineTransform3D FromSwArrayData(double[] data)
    {
        if (data == null || data.Length < 12)
            throw new ArgumentException("SOLIDWORKS IMathTransform ArrayData 长度必须至少为 12。", nameof(data));
        double s = data.Length >= 13 ? data[12] : 1.0;
        return new AffineTransform3D(
            s * data[0], s * data[3], s * data[6],
            s * data[1], s * data[4], s * data[7],
            s * data[2], s * data[5], s * data[8],
            data[9], data[10], data[11],
            s);
    }

    public double[] Origin => [Tx, Ty, Tz];

    public double[,] LinearMatrix3x3 => new double[,]
    {
        { M00, M01, M02 },
        { M10, M11, M12 },
        { M20, M21, M22 }
    };

    public double[] TransformPoint(double x, double y, double z) =>
    [
        M00 * x + M01 * y + M02 * z + Tx,
        M10 * x + M11 * y + M12 * z + Ty,
        M20 * x + M21 * y + M22 * z + Tz
    ];

    public double[] TransformPoint(double[] p) => TransformPoint(p[0], p[1], p[2]);

    public double[] TransformVector(double x, double y, double z) =>
    [
        M00 * x + M01 * y + M02 * z,
        M10 * x + M11 * y + M12 * z,
        M20 * x + M21 * y + M22 * z
    ];

    public double[] TransformVector(double[] v) => TransformVector(v[0], v[1], v[2]);

    public AffineTransform3D Inverse()
    {
        double c00 = M11 * M22 - M12 * M21;
        double c01 = -(M10 * M22 - M12 * M20);
        double c02 = M10 * M21 - M11 * M20;
        double c10 = -(M01 * M22 - M02 * M21);
        double c11 = M00 * M22 - M02 * M20;
        double c12 = -(M00 * M21 - M01 * M20);
        double c20 = M01 * M12 - M02 * M11;
        double c21 = -(M00 * M12 - M02 * M10);
        double c22 = M00 * M11 - M01 * M10;

        double det = M00 * c00 + M01 * c01 + M02 * c02;
        if (!double.IsFinite(det) || Math.Abs(det) <= 1e-18)
            throw new InvalidOperationException("仿射变换矩阵奇异，无法求逆。");

        double invDet = 1.0 / det;
        double i00 = c00 * invDet, i01 = c10 * invDet, i02 = c20 * invDet;
        double i10 = c01 * invDet, i11 = c11 * invDet, i12 = c21 * invDet;
        double i20 = c02 * invDet, i21 = c12 * invDet, i22 = c22 * invDet;
        double itx = -(i00 * Tx + i01 * Ty + i02 * Tz);
        double ity = -(i10 * Tx + i11 * Ty + i12 * Tz);
        double itz = -(i20 * Tx + i21 * Ty + i22 * Tz);
        double invScale = Math.Abs(Scale) > 1e-18 ? 1.0 / Scale : 1.0;
        return new AffineTransform3D(i00, i01, i02, i10, i11, i12, i20, i21, i22, itx, ity, itz, invScale);
    }
}
