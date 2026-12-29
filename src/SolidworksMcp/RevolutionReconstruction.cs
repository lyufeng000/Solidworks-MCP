using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // A vertex is [absolute axial position, distance from axis] in mm.
    // Each disk, annulus or complete cylindrical/conical wall contributes
    // one meridian segment. The order in GetFaces() is not a machining order.
    sealed record TurningProfile(int Axis, double[] AxisPointMm, double[][] ProfileMm,
        bool HasCone, bool ThroughBore, double VolumeMm3);

    static TurningProfile? RecognizeTurning(IBody2 body, BodyMetrics metrics)
    {
        if (metrics.Faces is < 3 or > 256) return null;
        var faces = Items(body.GetFaces()).Cast<IFace2>().ToArray();
        var surface = faces.Select(f => (ISurface)f.GetSurface()).FirstOrDefault(s => !s.IsPlane());
        if (surface == null || (!surface.IsCylinder() && !surface.IsCone())) return null;
        var p = (double[])(surface.IsCylinder() ? surface.CylinderParams : surface.ConeParams);
        if (p.Length < 7 || !p.All(double.IsFinite)) return null;
        int axis = Array.FindIndex(p,3,3,v => Math.Abs(v) > 1-1e-12)-3;
        if (axis < 0 || Enumerable.Range(0,3).Any(i => i != axis && Math.Abs(p[3+i]) > 1e-10)) return null;

        // This independent integral already checks every face for coaxiality,
        // 360 degree span, full circular trims and perpendicular end planes.
        var axial = AxisymmetricVolume(body);
        if (axial == null || (!axial.HasCone && metrics.Faces <= 4)) return null;
        if (Math.Abs(axial.VolumeMm3-metrics.VolumeMm3) > Math.Max(1e-6,metrics.VolumeMm3*1e-7)) return null;
        var axisPoint = p[..3].Select(x => x*1000).ToArray();
        axisPoint[axis] = 0;
        var segments = new List<(double[] A,double[] B)>();
        var ends = new List<double[]>();
        foreach (var face in faces)
        {
            var rings = Items(face.GetEdges()).Cast<IEdge>().Select(e => (ICurve)e.GetCurve())
                .Where(c => c.IsCircle()).Select(c => (double[])c.CircleParams)
                .Select(c => new[] { c[axis]*1000,c[6]*1000 }).ToArray();
            if (rings.Length == 1 && ((ISurface)face.GetSurface()).IsPlane())
            {
                ends.Add([rings[0][0],0]);
                segments.Add((rings[0],ends[^1]));
            }
            else if (rings.Length == 2) segments.Add((rings[0],rings[1]));
            else return null;
        }
        if (ends.Count == 2) segments.Add((ends[0],ends[1]));
        else if (ends.Count != 0) return null;
        var profile = MeridianGeometry.Close(segments);
        if (profile == null || Math.Abs(MeridianGeometry.VolumeMm3(profile)-metrics.VolumeMm3) >
            Math.Max(1e-6,metrics.VolumeMm3*1e-7)) return null;
        return new(axis,axisPoint,profile,axial.HasCone,ends.Count==0,axial.VolumeMm3);
    }

    void RebuildTurning(IModelDoc2 doc, string id, TurningProfile turning, bool cut = false)
    {
        int axis = turning.Axis;
        int normal = new[] {2,0,1}.Where(i => i != axis).MinBy(i => Math.Abs(turning.AxisPointMm[i]));
        int radial = 3-axis-normal;
        int plane = 2-normal;
        string? support = null;
        if (Math.Abs(turning.AxisPointMm[normal]) > MeridianGeometry.JoinMm)
        {
            var reference = Features(doc).Where(f => f.GetTypeName2() == "RefPlane").ElementAt(plane);
            var direction = ExtractRefPlaneNormal((IRefPlane)reference.GetSpecificFeature2());
            Need(Math.Abs(direction[normal]) > .999999999,"回转截面基准面方向不一致。");
            double offset = turning.AxisPointMm[normal];
            ReferencePlane(id,Ref(reference,id),Math.Abs(offset),offset*direction[normal] < 0,null);
            support = Ref(Features(doc).Last(f => f.GetTypeName2() == "RefPlane"),id);
        }
        SketchBegin(id,support,plane);
        var sm = doc.SketchManager;
        var sketch = (ISketch)sm.ActiveSketch;
        var transform = ReadAffineTransform(sketch.ModelToSketchTransform);
        double[] ToSketch(double z,double r)
        {
            var point = (double[])turning.AxisPointMm.Clone();
            point[axis] = z;
            point[radial] += r;
            var local = transform.TransformPoint(Mm(point[0]),Mm(point[1]),Mm(point[2]));
            Need(Math.Abs(local[2]) < 1e-9,"回转截面偏离草图面。");
            return local;
        }
        ISketchSegment centerline;
        bool prior = sm.AddToDB;
        try
        {
            sm.AddToDB = true;
            var vertices = turning.ProfileMm.Select(p => ToSketch(p[0],p[1])).ToArray();
            for (int i=0; i<vertices.Length; i++)
            {
                var a = vertices[i]; var b = vertices[(i+1)%vertices.Length];
                Need(sm.CreateLine(a[0],a[1],0,b[0],b[1],0) != null,"回转截面重建失败。");
            }
            var low = ToSketch(turning.ProfileMm.Min(p => p[0])-1,0);
            var high = ToSketch(turning.ProfileMm.Max(p => p[0])+1,0);
            centerline = Required<ISketchSegment>(sm.CreateCenterLine(low[0],low[1],0,high[0],high[1],0),"重建回转轴");
        }
        finally { sm.AddToDB = prior; }
        SketchEnd(id);
        Revolve(id,Ref((IFeature)sketch,id),Ref(centerline,id),360,cut,null);
        Need(doc.ForceRebuild3(false),"回转特征重建失败。");
    }
}
