using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record BoreWall(double[] AxisPointMm, double[] Start, double[] End, bool Cone);
    sealed record BoredPlate(ExtrusionSection Section, TurningProfile[] Cuts);

    // On a polygonal extrusion the successive wall segments of a countersink
    // or counterbore can be represented by one revolved cut. Full rings, a
    // contiguous interval and an actual opening on a cap are all required.
    static BoredPlate? RecognizeBoredPlate(IBody2 body, BodyMetrics metrics)
    {
        if (metrics.Faces is < 6 or > 256) return null;
        var groups = new List<List<BoreWall>>();
        var planes = new List<(IFace2 Face,double[] Plane)>();
        int axis = -1;
        bool SameCenter(double[] a, double[] b) =>
            Enumerable.Range(0,3).All(i => i == axis || Math.Abs(a[i]-b[i]) < MeridianGeometry.JoinMm);
        foreach (IFace2 face in Items(body.GetFaces()))
        {
            var surface = (ISurface)face.GetSurface();
            if (surface.IsPlane())
            {
                planes.Add((face,(double[])surface.PlaneParams));
                continue;
            }
            bool cone = surface.IsCone();
            if (!cone && !surface.IsCylinder()) return null;
            var circles = new List<(double[] CenterMm,double RadiusMm)>();
            foreach (IEdge edge in Items(face.GetEdges()))
            {
                var curve = (ICurve)edge.GetCurve();
                if (curve.IsLine()) continue;
                if (!curve.IsCircle()) return null;
                var span = (ICurveParamData)edge.GetCurveParams3();
                if (Math.Abs(Math.Abs(span.UMaxValue-span.UMinValue)-2*Math.PI) > 1e-8) return null;
                var ring = (double[])curve.CircleParams;
                if (ring.Length < 7 || !ring.All(double.IsFinite)) return null;
                if (axis < 0) axis = Array.FindIndex(ring,3,3,v => Math.Abs(v) > 1-1e-12)-3;
                if (axis < 0 || Math.Abs(ring[axis+3]) < 1-1e-12 || ring[6]*1000 < MeridianGeometry.MinLengthMm ||
                    Enumerable.Range(0,3).Any(i => i != axis && Math.Abs(ring[i+3]) > 1e-10)) return null;
                circles.Add((ring[..3].Select(v => v*1000).ToArray(),ring[6]*1000));
            }
            if (circles.Count != 2 || !SameCenter(circles[0].CenterMm,circles[1].CenterMm)) return null;
            var ends = circles.OrderBy(c => c.CenterMm[axis]).Select(c => new[] {c.CenterMm[axis],c.RadiusMm}).ToArray();
            double depth = ends[1][0]-ends[0][0];
            double area = Math.PI*(ends[0][1]+ends[1][1])*double.Hypot(depth,ends[0][1]-ends[1][1]);
            if (depth < MeridianGeometry.MinLengthMm || Math.Abs(face.GetArea()*1e6-area) > Math.Max(1e-6,area*1e-7))
                return null;
            var point = circles[0].CenterMm;
            point[axis] = 0;
            var group = groups.FirstOrDefault(g => SameCenter(g[0].AxisPointMm,point));
            if (group == null) groups.Add(group = []);
            group.Add(new(point,ends[0],ends[1],cone));
        }
        if (groups.Count is 0 or > 16 || groups.All(g => g.Count == 1 && !g[0].Cone)) return null;
        if (planes.Any(p => Math.Abs(p.Plane[axis]) is > 1e-9 and < .9999999999)) return null;
        var cuts = new List<TurningProfile>();
        double low = metrics.BoxMm[axis], high = metrics.BoxMm[axis+3];
        foreach (var group in groups.OrderBy(g => g[0].AxisPointMm[0])
                     .ThenBy(g => g[0].AxisPointMm[1]).ThenBy(g => g[0].AxisPointMm[2]))
        {
            var walls = group.OrderBy(w => w.Start[0]).ToArray();
            double start = walls[0].Start[0], end = walls[^1].End[0];
            bool bottom = Math.Abs(start-low)<1e-6, top = Math.Abs(end-high)<1e-6;
            if (!bottom && !top) return null;
            var profile = new List<double[]> { new[] {start,0d}, walls[0].Start };
            foreach (var wall in walls)
            {
                if (Math.Abs(profile[^1][0]-wall.Start[0]) > MeridianGeometry.JoinMm) return null;
                double step = Math.Abs(profile[^1][1]-wall.Start[1]);
                if (step is > MeridianGeometry.JoinMm and < MeridianGeometry.MinLengthMm) return null;
                if (step >= MeridianGeometry.MinLengthMm) profile.Add(wall.Start);
                profile.Add(wall.End);
            }
            profile.Add([end,0]);
            var points = profile.ToArray();
            cuts.Add(new(axis,walls[0].AxisPointMm,points,walls.Any(w => w.Cone),bottom && top,MeridianGeometry.VolumeMm3(points)));
        }

        ExtrusionSection? plate = null;
        foreach (double z in new[] {low,high})
        {
            var caps = planes.Where(p => Math.Abs(p.Plane[axis]) > .9999999999 &&
                Math.Abs(p.Plane[axis+3]*1000-z)<1e-6).ToArray();
            if (caps.Length != 1) return null;
            var cap = caps[0].Face;
            var loops = Items(cap.GetLoops()).Cast<ILoop2>().Select(ReadSectionLoop).ToArray();
            if (loops.Count(l => l.Outer) != 1) return null;
            var outer = loops.Single(l => l.Outer);
            if (outer.Edges.Length > 1000 || outer.Edges.Any(e => e.Radius != 0)) return null;
            var section = new ExtrusionSection(axis,low,high,[outer]);
            if (plate != null && !SameOuter(plate,section)) return null;
            plate = section;

            var mouths = cuts.Select(c => (c.AxisPointMm, Ring:c.ProfileMm[z==low ? 1 : c.ProfileMm.Length-2]))
                .Where(r => Math.Abs(r.Ring[0]-z)<1e-6).ToArray();
            if (mouths.Length != loops.Length-1) return null;
            foreach (var hole in loops.Where(l => !l.Outer))
            {
                if (hole.Edges.Length != 1 || hole.Edges[0].End != null) return null;
                var circle = hole.Edges[0];
                var center = circle.Start.Select(v => v*1000).ToArray();
                if (mouths.Count(m => SameCenter(m.AxisPointMm,center) &&
                    Math.Abs(m.Ring[1]-circle.Radius*1000)<1e-6) != 1) return null;
            }
            double area = cap.GetArea()*1e6 + mouths.Sum(m => Math.PI*m.Ring[1]*m.Ring[1]);
            double volume = area*(high-low)-cuts.Sum(c => c.VolumeMm3);
            if (Math.Abs(volume-metrics.VolumeMm3) > Math.Max(1e-6,metrics.VolumeMm3*1e-7)) return null;
        }
        return new(plate!,cuts.ToArray());
    }
}
