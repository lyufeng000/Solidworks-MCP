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
}
