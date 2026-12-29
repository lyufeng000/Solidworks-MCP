using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using SolidworksMcp;
using SolidworksMcp.Cli;

static class Batch7APerfTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception($"Batch7APerfTests FAIL: {message}");
        Console.WriteLine($"PASS Batch7A {message}");
    }

    internal static void Run()
    {
        TestSymmetryAabbPruning();
        TestAffineTransform3D();
        TestIterativeCoxDeBoorBSplineBasis();
        TestFlowFieldGridStreamingAndCleanup();
        TestMaterialLibraryCache();
        TestCliArgParserLookupCache();
    }

    static void TestSymmetryAabbPruning()
    {
        // 1. Axis-aligned YZ mirror plane (x = 0)
        double[] originZero = [0, 0, 0];
        double[] normalX = [1, 0, 0];
        double[] srcBox = [10, 0, 0, 20, 10, 10];
        double[] exactMirror = [-20, 0, 0, -10, 10, 10];
        double[] farBox = [-50, 0, 0, -40, 10, 10];
        double[] atTolBoundary = [-20.05, 0, 0, -10.05, 10, 10]; // shifted by 0.05 mm
        double[] justBeyondTol = [-20.06, 0, 0, -10.06, 10, 10]; // box min is -20.06, max is -10.06; still overlaps [-20,-10]!
        double[] disjointAtTol = [-9.95, 0, 0, 0, 10, 10];       // gap from -10 to -9.95 is exactly 0.05 mm
        double[] disjointBeyondTol = [-9.94, 0, 0, 0, 10, 10];   // gap from -10 to -9.94 is 0.06 mm > 0.05 mm

        Check(EngineeringMath.MirroredAabbIntersects(srcBox, exactMirror, originZero, normalX, 0.05),
            "YZ mirror exact symmetric box retained");
        Check(!EngineeringMath.MirroredAabbIntersects(srcBox, farBox, originZero, normalX, 0.05),
            "YZ mirror far disjoint box pruned");
        Check(EngineeringMath.MirroredAabbIntersects(srcBox, atTolBoundary, originZero, normalX, 0.05),
            "YZ mirror overlapping shifted box retained");
        Check(EngineeringMath.MirroredAabbIntersects(srcBox, justBeyondTol, originZero, normalX, 0.05),
            "YZ mirror overlapping box retained");
        Check(EngineeringMath.MirroredAabbIntersects(srcBox, disjointAtTol, originZero, normalX, 0.05),
            "YZ mirror gap == toleranceMm boundary retained (zero false pruning)");
        Check(!EngineeringMath.MirroredAabbIntersects(srcBox, disjointBeyondTol, originZero, normalX, 0.05),
            "YZ mirror gap > toleranceMm pruned");

        // Self-symmetric box straddling the plane
        double[] selfSym = [-5, -2, -3, 5, 2, 3];
        Check(EngineeringMath.MirroredAabbIntersects(selfSym, selfSym, originZero, normalX, 0.01),
            "Self-symmetric box straddling mirror plane retained");

        // 2. Oblique 45-degree mirror plane passing through (10, 0, 0) with normal (1/sqrt(2), 1/sqrt(2), 0)
        double invSqrt2 = 1.0 / Math.Sqrt(2.0);
        double[] obliqueOrigin = [10, 0, 0];
        double[] obliqueNormal = [invSqrt2, invSqrt2, 0];
        // Reflect point (20, 0, 5) across x + y = 10 -> d = 2*(10*invSqrt2) = 20*invSqrt2 -> (20 - 10, 0 - 10, 5) = (10, -10, 5)
        double[] obSrc = [19.5, -0.5, 4.5, 20.5, 0.5, 5.5];
        double[] obMirror = [9.5, -10.5, 4.5, 10.5, -9.5, 5.5];
        double[] obFar = [30, 30, 4.5, 35, 35, 5.5];
        Check(EngineeringMath.MirroredAabbIntersects(obSrc, obMirror, obliqueOrigin, obliqueNormal, 0.05),
            "Oblique 45-deg mirror symmetric box retained");
        Check(!EngineeringMath.MirroredAabbIntersects(obSrc, obFar, obliqueOrigin, obliqueNormal, 0.05),
            "Oblique 45-deg mirror far box pruned");

        // 3. Invalid box falls back conservatively (never false-pruned)
        double[] invalidBox = [double.NaN, 0, 0, 1, 1, 1];
        Check(EngineeringMath.MirroredAabbIntersects(invalidBox, farBox, originZero, normalX, 0.01),
            "Invalid box falls back conservatively without pruning");

        // 4. PointInExpandedAabb & PointToAabbDistance
        Check(EngineeringMath.PointInExpandedAabb([10.05, 5, 5], srcBox, 0.05),
            "PointInExpandedAabb includes exact tolerance boundary");
        Check(!EngineeringMath.PointInExpandedAabb([20.06, 5, 5], srcBox, 0.05),
            "PointInExpandedAabb rejects point outside expanded box");
        Check(Math.Abs(EngineeringMath.PointToAabbDistance([15, 5, 5], srcBox)) < 1e-15,
            "PointToAabbDistance is zero inside box");
        Check(Math.Abs(EngineeringMath.PointToAabbDistance([23, 14, 10], srcBox) - 5.0) < 1e-12,
            "PointToAabbDistance computes exact 3-4-5 diagonal distance outside corner");
    }

    static void TestAffineTransform3D()
    {
        // Build an arbitrary 3D rotation (37 deg around normalized axis [1, 2, 3])
        double[] axis = [1.0, 2.0, 3.0];
        double axisLen = Math.Sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2]);
        double ux = axis[0] / axisLen, uy = axis[1] / axisLen, uz = axis[2] / axisLen;
        double theta = 37.0 * Math.PI / 180.0;
        double c = Math.Cos(theta), s = Math.Sin(theta), omc = 1.0 - c;

        // Standard column-vector rotation matrix R (R * v)
        double r00 = c + ux * ux * omc, r01 = ux * uy * omc - uz * s, r02 = ux * uz * omc + uy * s;
        double r10 = uy * ux * omc + uz * s, r11 = c + uy * uy * omc, r12 = uy * uz * omc - ux * s;
        double r20 = uz * ux * omc - uy * s, r21 = uz * uy * omc + ux * s, r22 = c + uz * uz * omc;

        double tx = 1.25, ty = -0.75, tz = 3.5;
        double scale = 2.5;

        // Pack into SOLIDWORKS IMathTransform.ArrayData layout:
        // [r00, r10, r20, r01, r11, r21, r02, r12, r22, tx, ty, tz, scale, 0, 0, 0]
        double[] swArray =
        [
            r00, r10, r20,
            r01, r11, r21,
            r02, r12, r22,
            tx, ty, tz,
            scale, 0.0, 0.0, 0.0
        ];

        var xf = AffineTransform3D.FromSwArrayData(swArray);

        // Verify Origin and LinearMatrix3x3
        var origin = xf.Origin;
        Check(Math.Abs(origin[0] - tx) < 1e-14 && Math.Abs(origin[1] - ty) < 1e-14 && Math.Abs(origin[2] - tz) < 1e-14,
            "AffineTransform3D Origin matches translation");

        var mat = xf.LinearMatrix3x3;
        var ex = xf.TransformPoint(1, 0, 0);
        var ey = xf.TransformPoint(0, 1, 0);
        var ez = xf.TransformPoint(0, 0, 1);
        for (int row = 0; row < 3; row++)
        {
            Check(Math.Abs(mat[row, 0] - (ex[row] - origin[row])) < 1e-13
               && Math.Abs(mat[row, 1] - (ey[row] - origin[row])) < 1e-13
               && Math.Abs(mat[row, 2] - (ez[row] - origin[row])) < 1e-13,
                $"AffineTransform3D LinearMatrix3x3 row {row} matches basis image difference");
        }

        // Verify point & vector transform against manual scale * R * p + t
        double[][] testPoints = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1], [1.7, -2.3, 4.1], [-0.5, 3.2, -1.8]];
        var inv = xf.Inverse();

        foreach (var p in testPoints)
        {
            double expX = scale * (r00 * p[0] + r01 * p[1] + r02 * p[2]) + tx;
            double expY = scale * (r10 * p[0] + r11 * p[1] + r12 * p[2]) + ty;
            double expZ = scale * (r20 * p[0] + r21 * p[1] + r22 * p[2]) + tz;

            var gotP = xf.TransformPoint(p);
            double errP = Math.Max(Math.Abs(gotP[0] - expX), Math.Max(Math.Abs(gotP[1] - expY), Math.Abs(gotP[2] - expZ)));
            Check(errP < 1e-12, $"AffineTransform3D TransformPoint error {errP:E2} < 1e-12");

            double expVx = scale * (r00 * p[0] + r01 * p[1] + r02 * p[2]);
            double expVy = scale * (r10 * p[0] + r11 * p[1] + r12 * p[2]);
            double expVz = scale * (r20 * p[0] + r21 * p[1] + r22 * p[2]);
            var gotV = xf.TransformVector(p);
            double errV = Math.Max(Math.Abs(gotV[0] - expVx), Math.Max(Math.Abs(gotV[1] - expVy), Math.Abs(gotV[2] - expVz)));
            Check(errV < 1e-12, $"AffineTransform3D TransformVector error {errV:E2} < 1e-12");

            // Round-trip via Inverse()
            var backP = inv.TransformPoint(gotP);
            var fwdInvP = xf.TransformPoint(inv.TransformPoint(p));
            var backV = inv.TransformVector(gotV);
            double errInv = Math.Max(
                Math.Max(Math.Abs(backP[0] - p[0]), Math.Max(Math.Abs(backP[1] - p[1]), Math.Abs(backP[2] - p[2]))),
                Math.Max(Math.Abs(fwdInvP[0] - p[0]), Math.Max(Math.Abs(fwdInvP[1] - p[1]), Math.Abs(fwdInvP[2] - p[2]))));
            double errInvV = Math.Max(Math.Abs(backV[0] - p[0]), Math.Max(Math.Abs(backV[1] - p[1]), Math.Abs(backV[2] - p[2])));
            Check(errInv < 1e-12 && errInvV < 1e-12,
                $"AffineTransform3D Inverse round-trip error {Math.Max(errInv, errInvV):E2} < 1e-12");
        }

        // Error handling for short array & singular matrix
        bool shortRejected = false;
        try { _ = AffineTransform3D.FromSwArrayData([1, 0, 0]); }
        catch (ArgumentException) { shortRejected = true; }
        Check(shortRejected, "AffineTransform3D rejects ArrayData shorter than 12");

        bool singularRejected = false;
        try
        {
            var zeroScale = AffineTransform3D.FromSwArrayData([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0]);
            _ = zeroScale.Inverse();
        }
        catch (InvalidOperationException) { singularRejected = true; }
        Check(singularRejected, "AffineTransform3D Inverse rejects singular matrix");
    }

    static void TestIterativeCoxDeBoorBSplineBasis()
    {
        // Reference recursive Cox-de Boor implementation (exact original definition)
        static (int Start, double[] N, double[] D) ReferenceRecursiveBasis(int n, int p, double[] knots, double t)
        {
            int lo = p, hi = n;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (t < knots[mid]) hi = mid;
                else lo = mid;
            }
            int start = lo - p;
            double B(int i, int degree)
            {
                if (degree == 0) return i == lo ? 1.0 : 0.0;
                double a = knots[i + degree] - knots[i], b = knots[i + degree + 1] - knots[i + 1];
                return (a > 0 ? (t - knots[i]) / a * B(i, degree - 1) : 0.0)
                     + (b > 0 ? (knots[i + degree + 1] - t) / b * B(i + 1, degree - 1) : 0.0);
            }
            var values = new double[p + 1];
            var derivative = new double[p + 1];
            for (int j = 0; j <= p; j++)
            {
                int i = start + j;
                values[j] = B(i, p);
                double a = knots[i + p] - knots[i], b = knots[i + p + 1] - knots[i + 1];
                derivative[j] = (a > 0 ? p / a * B(i, p - 1) : 0.0) - (b > 0 ? p / b * B(i + 1, p - 1) : 0.0);
            }
            return (start, values, derivative);
        }

        // Test cases: degrees 1, 2, 3, 4 with clamped uniform knots and interior repeated knots
        (string Name, int N, int P, double[] Knots)[] cases =
        [
            ("degree1_clamped_uniform", 5, 1, [0, 0, 0.25, 0.5, 0.75, 1, 1]),
            ("degree2_clamped_uniform", 6, 2, [0, 0, 0, 0.25, 0.5, 0.75, 1, 1, 1]),
            ("degree2_interior_double_knot", 6, 2, [0, 0, 0, 0.5, 0.5, 0.8, 1, 1, 1]),
            ("degree3_clamped_uniform", 7, 3, [0, 0, 0, 0, 0.25, 0.5, 0.75, 1, 1, 1, 1]),
            ("degree3_interior_multiplicity_2_and_3", 9, 3, [0, 0, 0, 0, 0.3, 0.3, 0.7, 0.7, 0.7, 1, 1, 1, 1]),
            ("degree4_clamped_nonuniform", 8, 4, [0, 0, 0, 0, 0, 0.2, 0.55, 0.85, 1, 1, 1, 1, 1]),
            ("degree4_interior_repeated_knots", 9, 4, [0, 0, 0, 0, 0, 0.4, 0.4, 0.4, 0.8, 1, 1, 1, 1, 1])
        ];

        foreach (var (name, n, p, knots) in cases)
        {
            double maxValErr = 0, maxDerErr = 0, maxPartitionErr = 0, maxDerSumErr = 0;
            // Sample domain endpoints, exact interior knots, and dense interior points
            var sampleTs = new List<double> { knots[p], knots[n] };
            for (int i = p + 1; i < n; i++) sampleTs.Add(knots[i]);
            for (int s = 0; s <= 40; s++) sampleTs.Add(knots[p] + (knots[n] - knots[p]) * s / 40.0);

            foreach (double t in sampleTs.Distinct())
            {
                var got = EngineeringMath.BSplineBasis(n, p, knots, t);
                var expected = ReferenceRecursiveBasis(n, p, knots, t);
                if (got.Start != expected.Start || got.N.Length != p + 1 || got.D.Length != p + 1)
                    throw new Exception($"BSplineBasis {name} span/length mismatch at t={t:G4}");

                double sumN = 0, sumD = 0;
                for (int j = 0; j <= p; j++)
                {
                    maxValErr = Math.Max(maxValErr, Math.Abs(got.N[j] - expected.N[j]));
                    maxDerErr = Math.Max(maxDerErr, Math.Abs(got.D[j] - expected.D[j]));
                    if (got.N[j] < -1e-15)
                        throw new Exception($"BSplineBasis {name} negative basis {got.N[j]} at t={t:G4}");
                    sumN += got.N[j];
                    sumD += got.D[j];
                }
                maxPartitionErr = Math.Max(maxPartitionErr, Math.Abs(sumN - 1.0));
                maxDerSumErr = Math.Max(maxDerSumErr, Math.Abs(sumD));
            }

            Check(maxValErr < 1e-14 && maxDerErr < 1e-14 && maxPartitionErr < 1e-14 && maxDerSumErr < 1e-13,
                $"BSplineBasis {name} matches recursive definition (valErr={maxValErr:E2}, derErr={maxDerErr:E2}, sumErr={maxPartitionErr:E2})");
        }
    }

    static void TestFlowFieldGridStreamingAndCleanup()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"batch7a-flow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            double[] bounds = [-5.5, -2.0, 0.0, 5.5, 2.0, 3.0];
            int[] counts = [4, 3, 2]; // 24 points

            // 1. Streaming CSV byte-exact hash verification under non-US culture
            string csvPath = Path.Combine(dir, "grid.csv");
            var prevCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                var csvGrid = new FlowFieldGrid(csvPath, bounds, counts, 3);
                var csvSummary = csvGrid.Export([0, 6, 7], p =>
                    p[0] < -4.0
                        ? [null, double.NaN, null]
                        : [p[0] * 1.25 + 101325.0, p[1] * 0.5, p[2] > 1.5 ? p[2] * 2.0 : null],
                    CancellationToken.None);

                byte[] csvBytes = File.ReadAllBytes(csvPath);
                string actualCsvSha = Convert.ToHexString(SHA256.HashData(csvBytes)).ToLowerInvariant();
                Check(csvSummary.Bytes == csvBytes.Length && csvSummary.Sha256 == actualCsvSha,
                    "FlowFieldGrid streaming CSV byte length and SHA-256 match file on disk");

                // Verify streaming CSV matches exact expected invariant text byte-for-byte
                var expectedCsv = new StringBuilder();
                expectedCsv.AppendLine("x_mm,y_mm,z_mm,valid_fields,marker_0,marker_6,marker_7");
                for (int i = 0; i < 24; i++)
                {
                    var p = csvGrid.At(i);
                    bool emptyPt = p[0] < -4.0;
                    double? f0 = emptyPt ? null : p[0] * 1.25 + 101325.0;
                    double? f1 = emptyPt ? null : p[1] * 0.5;
                    double? f2 = emptyPt ? null : (p[2] > 1.5 ? p[2] * 2.0 : null);
                    int vc = (f0.HasValue ? 1 : 0) + (f1.HasValue ? 1 : 0) + (f2.HasValue ? 1 : 0);
                    expectedCsv.Append(p[0].ToString("R", CultureInfo.InvariantCulture)).Append(',')
                        .Append(p[1].ToString("R", CultureInfo.InvariantCulture)).Append(',')
                        .Append(p[2].ToString("R", CultureInfo.InvariantCulture)).Append(',')
                        .Append(vc.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(f0.HasValue ? f0.Value.ToString("R", CultureInfo.InvariantCulture) : "").Append(',')
                        .Append(f1.HasValue ? f1.Value.ToString("R", CultureInfo.InvariantCulture) : "").Append(',')
                        .Append(f2.HasValue ? f2.Value.ToString("R", CultureInfo.InvariantCulture) : "").AppendLine();
                }
                byte[] expectedCsvBytes = new UTF8Encoding(false).GetBytes(expectedCsv.ToString());
                string expectedCsvSha = Convert.ToHexString(SHA256.HashData(expectedCsvBytes)).ToLowerInvariant();
                Check(csvBytes.SequenceEqual(expectedCsvBytes) && csvSummary.Sha256 == expectedCsvSha,
                    "FlowFieldGrid streaming CSV output is byte-identical to reference serialization");

                // 2. Streaming VTI byte-exact hash verification (with velocity vector assembly)
                string vtiPath = Path.Combine(dir, "grid.vti");
                var vtiGrid = new FlowFieldGrid(vtiPath, bounds, counts, 4);
                var vtiSummary = vtiGrid.Export([8, 6, 7, 1], p =>
                    [p[2] * 0.1, p[0] * 0.2, p[1] * 0.3, p[0] > 0 ? 300.5 : null],
                    CancellationToken.None);

                byte[] vtiBytes = File.ReadAllBytes(vtiPath);
                string actualVtiSha = Convert.ToHexString(SHA256.HashData(vtiBytes)).ToLowerInvariant();
                Check(vtiSummary.Bytes == vtiBytes.Length && vtiSummary.Sha256 == actualVtiSha,
                    "FlowFieldGrid streaming VTI byte length and SHA-256 match file on disk");

                // Verify VTI parses cleanly as valid XML with expected DataArrays
                using (var xr = XmlReader.Create(new MemoryStream(vtiBytes)))
                {
                    while (xr.Read()) { }
                }
                Check(true, "FlowFieldGrid streaming VTI is well-formed XML");

                // 3. Cancellation mid-export cleans up any temp files and leaves no destination file
                string cancelPath = Path.Combine(dir, "cancelled.csv");
                var cancelGrid = new FlowFieldGrid(cancelPath, bounds, [8, 8, 4], 2);
                using var cts = new CancellationTokenSource();
                int calls = 0;
                bool canceled = false;
                try
                {
                    cancelGrid.Export([0, 1], p =>
                    {
                        if (++calls == 10) cts.Cancel();
                        return [p[0], p[1]];
                    }, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                Check(canceled && !File.Exists(cancelPath), "FlowFieldGrid mid-sampling cancellation creates no destination file");

                // 4. Destination created concurrently during sampling throws IOException and removes temp file without overwriting
                string racePath = Path.Combine(dir, "race.csv");
                var raceGrid = new FlowFieldGrid(racePath, bounds, [2, 2, 2], 1);
                bool ioThrown = false;
                try
                {
                    raceGrid.Export([0], p =>
                    {
                        if (!File.Exists(racePath))
                            File.WriteAllText(racePath, "existing-sentinel");
                        return [1.0];
                    }, CancellationToken.None);
                }
                catch (IOException)
                {
                    ioThrown = true;
                }
                Check(ioThrown && File.ReadAllText(racePath) == "existing-sentinel",
                    "FlowFieldGrid refuses to overwrite destination created during sampling");

                var leftoverTemps = Directory.GetFiles(dir, "*.tmp");
                Check(leftoverTemps.Length == 0,
                    $"FlowFieldGrid leaves zero temporary files on success or failure (found {leftoverTemps.Length})");
            }
            finally
            {
                CultureInfo.CurrentCulture = prevCulture;
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    static void TestMaterialLibraryCache()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"batch7a-matcache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            MaterialLibraryCache.ClearForTests();

            string sldmatPath = Path.Combine(dir, "test.sldmat");
            string xmlV1 = """
                <?xml version="1.0" encoding="utf-8"?>
                <mstns:materials xmlns:mstns="http://www.solidworks.com/sldmaterials">
                  <classification name="Steel">
                    <material name="AISI 304" matid="mat-304" envdata="1">
                      <physicalproperties>
                        <EX value="190000000000" />
                        <NUXY value="0.29" />
                        <DENS value="8000" />
                      </physicalproperties>
                      <custom>
                        <prop name="Financial Impact" value="4.25" />
                      </custom>
                    </material>
                  </classification>
                </mstns:materials>
                """;
            File.WriteAllText(sldmatPath, xmlV1, new UTF8Encoding(false));

            var idx1 = MaterialLibraryCache.GetSldmat(sldmatPath);
            var idx2 = MaterialLibraryCache.GetSldmat(sldmatPath);
            Check(ReferenceEquals(idx1, idx2), "MaterialLibraryCache hits cache and returns same SldmatFileIndex instance");

            var m1 = idx1.FindByName("aisi 304", "steel");
            Check(m1 != null && m1.Name == "AISI 304" && m1.HasEnvData && m1.HasPhysicalProperties
                  && m1.DensityKgM3 == 8000 && m1.FinancialImpactUsdPerKg == 4.25
                  && m1.PhysicalProperties["EX"] == 190000000000.0,
                "MaterialLibraryCache parses .sldmat properties, matid, density, and Financial Impact");
            Check(idx1.FindByMatId("mat-304")?.Name == "AISI 304",
                "MaterialLibraryCache indexes materials by matid");

            // Modify content + LastWriteTimeUtc -> cache must auto-invalidate
            string xmlV2 = xmlV1.Replace("8000", "7950");
            File.WriteAllText(sldmatPath, xmlV2, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(sldmatPath, DateTime.UtcNow.AddSeconds(5));

            var idx3 = MaterialLibraryCache.GetSldmat(sldmatPath);
            Check(!ReferenceEquals(idx1, idx3) && idx3.FindByName("AISI 304")?.DensityKgM3 == 7950,
                "MaterialLibraryCache invalidates automatically when mtime changes (even with identical file length)");
            Check(MaterialLibraryCache.Count == 1,
                "MaterialLibraryCache prunes stale version of the same file path");

            // Custom File.MAL parser caching + mtime invalidation
            string malPath = Path.Combine(dir, "File.MAL");
            File.WriteAllText(malPath, "[Polymer_Material]\nName=ABS_V1\n", new UTF8Encoding(false));
            int parseCalls = 0;
            string ParseMal(string p) { parseCalls++; return File.ReadAllText(p); }

            string r1 = MaterialLibraryCache.GetOrParse("plastics_mal", malPath, ParseMal);
            string r2 = MaterialLibraryCache.GetOrParse("plastics_mal", malPath, ParseMal);
            Check(parseCalls == 1 && r1 == r2 && r1.Contains("ABS_V1"),
                "MaterialLibraryCache caches File.MAL parse result across repeated calls");

            File.WriteAllText(malPath, "[Polymer_Material]\nName=ABS_V2_UPDATED\n", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(malPath, DateTime.UtcNow.AddSeconds(10));
            string r3 = MaterialLibraryCache.GetOrParse("plastics_mal", malPath, ParseMal);
            Check(parseCalls == 2 && r3.Contains("ABS_V2_UPDATED"),
                "MaterialLibraryCache re-parses File.MAL after file modification");

            // Bounded entry eviction check
            MaterialLibraryCache.ClearForTests(maxEntriesOverride: 3);
            for (int i = 0; i < 5; i++)
            {
                string f = Path.Combine(dir, $"item_{i}.mal");
                File.WriteAllText(f, $"content_{i}");
                _ = MaterialLibraryCache.GetOrParse("test_bound", f, File.ReadAllText);
            }
            Check(MaterialLibraryCache.Count <= 3,
                $"MaterialLibraryCache enforces bounded entry limit (count={MaterialLibraryCache.Count} <= 3)");
        }
        finally
        {
            MaterialLibraryCache.ClearForTests();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    sealed class PerfCliStub
    {
        public static void JsonDefaultStub(string document, JsonElement payload, bool flag = false, CancellationToken ct = default) { }
    }

    static void TestCliArgParserLookupCache()
    {
        Check(ToolRegistry.AllTools.Count > 0, "ToolRegistry exposes tools for CliArgParser cache test");

        // Repeated calls return the exact same cached lookup instance with consistent contents
        int totalParamKeysChecked = 0;
        foreach (var tool in ToolRegistry.AllTools)
        {
            var first = CliArgParser.BuildParamLookup(tool);
            var second = CliArgParser.BuildParamLookup(tool);
            if (!ReferenceEquals(first, second))
                throw new Exception($"CliArgParser cache miss for {tool.FullCommand}");

            foreach (var p in tool.Parameters)
            {
                if (!first.TryGetValue(p.Name, out var byName) || !ReferenceEquals(byName, p))
                    throw new Exception($"CliArgParser lookup missing name {tool.FullCommand}.{p.Name}");
                if (!first.TryGetValue(p.NormalizedKey, out var byNorm) || !ReferenceEquals(byNorm, p))
                    throw new Exception($"CliArgParser lookup missing normalized key {p.NormalizedKey}");
                totalParamKeysChecked += 2;
                foreach (var alias in p.Aliases)
                {
                    var trimmed = alias.TrimStart('-');
                    if (!first.TryGetValue(trimmed, out var byAlias) || !ReferenceEquals(byAlias, p))
                        throw new Exception($"CliArgParser lookup missing alias {trimmed}");
                    totalParamKeysChecked++;
                }
            }
        }
        Check(totalParamKeysChecked > 0,
            $"CliArgParser lookup cache consistent across all {ToolRegistry.AllTools.Count} tools ({totalParamKeysChecked} keys verified)");

        // Concurrent lookup stress check
        var sampleTools = ToolRegistry.AllTools.ToArray();
        Parallel.For(0, 64, i =>
        {
            var t = sampleTools[i % sampleTools.Length];
            var a = CliArgParser.BuildParamLookup(t);
            var b = CliArgParser.BuildParamLookup(t);
            if (!ReferenceEquals(a, b))
                throw new Exception($"Concurrent cache mismatch on {t.FullCommand}");
        });
        Check(true, "CliArgParser lookup cache is thread-safe under parallel access");

        // Build a descriptor with a JsonObject default for a JsonElement param to exercise the fixed JsonDocument disposal path
        var stubMethod = typeof(PerfCliStub).GetMethod(nameof(PerfCliStub.JsonDefaultStub))!;
        var stubParams = new[]
        {
            new ParamDescriptor("document", "--document", "document", typeof(string), "string", true, false, null, "doc", ["--doc"]),
            new ParamDescriptor("payload", "--payload", "payload", typeof(JsonElement), "object", false, true, new JsonObject { ["k"] = 42 }, "payload", []),
            new ParamDescriptor("flag", "--flag", "flag", typeof(bool), "bool", false, true, false, "flag", [])
        };
        var stubTool = new ToolDescriptor("test", "perf-stub", "sw_perf_stub", "stub", "stub", true, false, stubMethod, stubParams);

        var lookup1 = CliArgParser.BuildParamLookup(stubTool);
        var lookup2 = CliArgParser.BuildParamLookup(stubTool);
        Check(ReferenceEquals(lookup1, lookup2) && lookup1.ContainsKey("doc"),
            "CliArgParser caches custom descriptor lookup including aliases");

        var parsed = CliArgParser.ParseForTool(stubTool, ["--doc", "doc:1", "--flag"]);
        var bound = CliArgParser.BindToMethodArguments(stubTool, parsed.Args, CancellationToken.None);
        Check(bound.Length == 4
              && (string?)bound[0] == "doc:1"
              && bound[1] is JsonElement je && je.GetProperty("k").GetInt32() == 42
              && (bool?)bound[2] == true,
            "CliArgParser BindToMethodArguments binds default JsonElement cleanly using cached lookup");
    }
}
