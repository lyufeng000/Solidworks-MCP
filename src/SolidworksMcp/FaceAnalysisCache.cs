using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

/// <summary>
/// Per-call transient cache for B-rep face geometry metadata (surface type, area, tessellation,
/// sampled points/normals, axial spans, curvature reports) used within a single DfmCheck/UndercutCheck
/// invocation and immediately discarded when the call returns so COM references never leak across calls.
/// </summary>
internal sealed class FaceAnalysisCache
{
    internal sealed class FaceEntry
    {
        public IFace2 Face { get; }
        public string Handle { get; }

        bool surfaceLoaded;
        ISurface? surface;
        int surfaceIdentity;
        string? surfaceType;
        bool isPlane, isCylinder, isCone;

        bool areaLoaded;
        double areaMm2;

        bool featureLoaded;
        string? featureName;

        bool boxLoaded;
        double[]? boxM;
        double[]? boxMm;

        bool planarNormalLoaded;
        bool hasPlanarNormal;
        double[]? planarNormal;

        bool cylParamsLoaded;
        double[]? cylinderParams;
        bool coneParamsLoaded;
        double[]? coneParams;

        bool tessLoaded;
        float[]? tessTriangles;

        bool edgesLoaded;
        IEdge[]? edges;

        bool loopsLoaded;
        ILoop2[]? loops;

        List<double[]>? boundarySampleNormals;

        readonly Dictionary<int, List<(double[] PointM, double WeightAreaMm2)>> areaSamples = new();
        readonly Dictionary<int, List<(double[] PointM, double WeightAreaMm2, double[]? NormalOut)>> areaSamplesWithNormals = new();
        readonly Dictionary<(int Min, int Max), List<(double[] PointM, double WeightAreaMm2, double[]? NormalOut)>> denseSamplesWithNormals = new();
        readonly List<(double[] OriginM, double[] AxisUnit, double SMinM, double SMaxM, bool[] Sectors, bool HasFullCircle, double MeanRadiusM)> axialSpans = new();
        readonly Dictionary<(int Samples, double MinAllowedR, bool ConcaveOnly), SwWorker.FaceCurvatureReport> curvatureReports = new();

        public FaceEntry(IFace2 face, string handle)
        {
            Face = face;
            Handle = handle;
        }

        void EnsureSurface()
        {
            if (surfaceLoaded) return;
            surfaceLoaded = true;
            surface = Face.GetSurface() as ISurface;
            surfaceIdentity = surface?.Identity() ?? 0;
            surfaceType = InspGeo.SurfaceTypeName(surfaceIdentity);
            isPlane = surface != null && surface.IsPlane();
            isCylinder = surface != null && !isPlane && surface.IsCylinder();
            isCone = surface != null && !isPlane && !isCylinder && surface.IsCone();
        }

        public ISurface? Surface { get { EnsureSurface(); return surface; } }
        public int SurfaceIdentity { get { EnsureSurface(); return surfaceIdentity; } }
        public string SurfaceType { get { EnsureSurface(); return surfaceType!; } }
        public bool IsPlane { get { EnsureSurface(); return isPlane; } }
        public bool IsCylinder { get { EnsureSurface(); return isCylinder; } }
        public bool IsCone { get { EnsureSurface(); return isCone; } }

        public double[]? CylinderParams
        {
            get
            {
                if (!cylParamsLoaded)
                {
                    cylParamsLoaded = true;
                    cylinderParams = IsCylinder ? Surface?.CylinderParams as double[] : null;
                }
                return cylinderParams;
            }
        }

        public double[]? ConeParams
        {
            get
            {
                if (!coneParamsLoaded)
                {
                    coneParamsLoaded = true;
                    coneParams = IsCone ? Surface?.ConeParams as double[] : null;
                }
                return coneParams;
            }
        }

        public double AreaMm2
        {
            get
            {
                if (!areaLoaded)
                {
                    areaLoaded = true;
                    areaMm2 = Math.Max(0, Face.GetArea() * 1e6);
                }
                return areaMm2;
            }
        }

        public string? FeatureName
        {
            get
            {
                if (!featureLoaded)
                {
                    featureLoaded = true;
                    featureName = (Face.GetFeature() as IFeature)?.Name;
                }
                return featureName;
            }
        }

        void EnsureBox()
        {
            if (boxLoaded) return;
            boxLoaded = true;
            if (Face.GetBox() is double[] b && b.Length >= 6)
            {
                boxM = b;
                boxMm = [b[0] * 1000.0, b[1] * 1000.0, b[2] * 1000.0, b[3] * 1000.0, b[4] * 1000.0, b[5] * 1000.0];
            }
        }

        public double[]? BoxM { get { EnsureBox(); return boxM; } }
        public double[]? BoxMm { get { EnsureBox(); return boxMm; } }

        public bool TryGetPlanarOutwardNormal(out double[]? nOut)
        {
            if (!planarNormalLoaded)
            {
                planarNormalLoaded = true;
                if (IsPlane && Surface != null && InspGeo.TryGetPlanarFaceOutwardNormal(Face, Surface, out var n))
                {
                    hasPlanarNormal = true;
                    planarNormal = n;
                }
            }
            nOut = planarNormal;
            return hasPlanarNormal;
        }

        public float[]? TessTriangles
        {
            get
            {
                if (!tessLoaded)
                {
                    tessLoaded = true;
                    try { tessTriangles = Face.GetTessTriangles(true) as float[]; }
                    catch { tessTriangles = null; }
                }
                return tessTriangles;
            }
        }

        public IEdge[] Edges
        {
            get
            {
                if (!edgesLoaded)
                {
                    edgesLoaded = true;
                    edges = SwWorker.Items(Face.GetEdges()).OfType<IEdge>().ToArray();
                }
                return edges!;
            }
        }

        public ILoop2[] Loops
        {
            get
            {
                if (!loopsLoaded)
                {
                    loopsLoaded = true;
                    loops = SwWorker.Items(Face.GetLoops()).OfType<ILoop2>().ToArray();
                }
                return loops!;
            }
        }

        public List<(double[] PointM, double WeightAreaMm2)> GetAreaSamples(int maxSamples)
        {
            if (!areaSamples.TryGetValue(maxSamples, out var list))
            {
                list = InspGeo.SampleFacePointsWithAreaWeights(Face, AreaMm2, maxSamples, TessTriangles);
                areaSamples[maxSamples] = list;
            }
            return list;
        }

        public List<(double[] PointM, double WeightAreaMm2, double[]? NormalOut)> GetAreaSamplesWithNormals(int maxSamples)
        {
            if (!areaSamplesWithNormals.TryGetValue(maxSamples, out var list))
            {
                var pts = GetAreaSamples(maxSamples);
                list = new List<(double[] PointM, double WeightAreaMm2, double[]? NormalOut)>(pts.Count);
                bool planarOk = TryGetPlanarOutwardNormal(out var planeN);
                foreach (var (ptM, w) in pts)
                {
                    double[]? nOut = planarOk
                        ? planeN
                        : (InspGeo.TryEvaluateFaceOutwardNormal(Face, ptM[0], ptM[1], ptM[2], out var n) ? n : null);
                    list.Add((ptM, w, nOut));
                }
                areaSamplesWithNormals[maxSamples] = list;
            }
            return list;
        }

        public List<(double[] PointM, double WeightAreaMm2, double[]? NormalOut)> GetOrComputeDenseSamplesWithNormals(
            int minSamples,
            int maxSamples,
            Func<FaceEntry, int, int, List<(double[] PointM, double WeightAreaMm2)>> sampler)
        {
            var key = (minSamples, maxSamples);
            if (!denseSamplesWithNormals.TryGetValue(key, out var list))
            {
                var pts = sampler(this, minSamples, maxSamples);
                list = new List<(double[] PointM, double WeightAreaMm2, double[]? NormalOut)>(pts.Count);
                bool planarOk = TryGetPlanarOutwardNormal(out var planeN);
                foreach (var (ptM, w) in pts)
                {
                    double[]? nOut = planarOk
                        ? planeN
                        : (InspGeo.TryEvaluateFaceOutwardNormal(Face, ptM[0], ptM[1], ptM[2], out var n) ? n : null);
                    list.Add((ptM, w, nOut));
                }
                denseSamplesWithNormals[key] = list;
            }
            return list;
        }

        public List<double[]> GetBoundarySampleNormals()
        {
            if (boundarySampleNormals != null) return boundarySampleNormals;
            boundarySampleNormals = [];
            foreach (ILoop2 loop in Loops)
            {
                foreach (ICoEdge ce in SwWorker.Items(loop.GetCoEdges()).OfType<ICoEdge>())
                {
                    if (ce.GetCurveParams() is double[] cp && cp.Length >= 8)
                    {
                        double t0 = cp[6], t1 = cp[7];
                        foreach (double frac in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
                        {
                            double t = t0 + frac * (t1 - t0);
                            if (ce.Evaluate2(t, 0) is double[] ev && ev.Length >= 3)
                            {
                                var ptM = InspGeo.ProjectOntoTrimmedFace(Face, [ev[0], ev[1], ev[2]]);
                                if (InspGeo.TryEvaluateFaceOutwardNormal(Face, ptM[0], ptM[1], ptM[2], out double[] nOut))
                                    boundarySampleNormals.Add(nOut);
                            }
                        }
                    }
                }
            }
            return boundarySampleNormals;
        }

        public void GetOrComputeAxialSpan(
            double[] originM,
            double[] axisUnit,
            out double sMinM,
            out double sMaxM,
            out bool[] coveredSectors,
            out bool hasFullCircleEdge,
            out double meanRadiusM)
        {
            foreach (var entry in axialSpans)
            {
                if (Math.Abs(entry.OriginM[0] - originM[0]) <= 1e-12
                    && Math.Abs(entry.OriginM[1] - originM[1]) <= 1e-12
                    && Math.Abs(entry.OriginM[2] - originM[2]) <= 1e-12
                    && Math.Abs(entry.AxisUnit[0] - axisUnit[0]) <= 1e-12
                    && Math.Abs(entry.AxisUnit[1] - axisUnit[1]) <= 1e-12
                    && Math.Abs(entry.AxisUnit[2] - axisUnit[2]) <= 1e-12)
                {
                    sMinM = entry.SMinM;
                    sMaxM = entry.SMaxM;
                    coveredSectors = entry.Sectors;
                    hasFullCircleEdge = entry.HasFullCircle;
                    meanRadiusM = entry.MeanRadiusM;
                    return;
                }
            }

            InspGeo.ComputeAxialSpanAndAzimuthSectors(
                Face, originM, axisUnit,
                out sMinM, out sMaxM, out coveredSectors, out hasFullCircleEdge, out meanRadiusM,
                Edges, TessTriangles);

            axialSpans.Add(([originM[0], originM[1], originM[2]], [axisUnit[0], axisUnit[1], axisUnit[2]],
                sMinM, sMaxM, coveredSectors, hasFullCircleEdge, meanRadiusM));
        }

        public bool TryGetCurvatureReport(int samplesPerFace, double minAllowedRadiusMm, bool concaveOnly, out SwWorker.FaceCurvatureReport report) =>
            curvatureReports.TryGetValue((samplesPerFace, minAllowedRadiusMm, concaveOnly), out report!);

        public void SetCurvatureReport(int samplesPerFace, double minAllowedRadiusMm, bool concaveOnly, SwWorker.FaceCurvatureReport report) =>
            curvatureReports[(samplesPerFace, minAllowedRadiusMm, concaveOnly)] = report;
    }

    readonly Dictionary<string, IFace2[]> bodyFacesByHandle = new(StringComparer.Ordinal);
    readonly Dictionary<string, FaceEntry> facesByHandle = new(StringComparer.Ordinal);
    readonly Func<object, string> refHandle;

    public FaceAnalysisCache(Func<object, string> refHandle)
    {
        this.refHandle = refHandle;
    }

    public IFace2[] GetBodyFaces(IBody2 body)
    {
        string bh = refHandle(body);
        if (!bodyFacesByHandle.TryGetValue(bh, out var faces))
        {
            faces = SwWorker.Items(body.GetFaces()).OfType<IFace2>().ToArray();
            bodyFacesByHandle[bh] = faces;
        }
        return faces;
    }

    public FaceEntry GetFace(IFace2 face, string? handle = null)
    {
        string fh = handle ?? refHandle(face);
        if (!facesByHandle.TryGetValue(fh, out var entry))
        {
            entry = new FaceEntry(face, fh);
            facesByHandle[fh] = entry;
        }
        return entry;
    }
}
