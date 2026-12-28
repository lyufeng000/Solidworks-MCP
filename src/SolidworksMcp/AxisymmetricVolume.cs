using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record AxialSection(int SurfaceType, double Radius1Mm, double Radius2Mm, double HeightMm, int Orientation, double SignedVolumeMm3);
    sealed record AxialVolume(double VolumeMm3, bool HasCone, AxialSection[] Sections);

    // 识别由完整同轴圆柱/圆锥面和垂直端面组成的实体。从真实圆边界积分，
    // 避免 GetArea/GetMassProperties 对放样端面裁剪区域的数值误差。
    // 任一局部开口、斜端面、非同轴孔、非圆边或不完整圆周都会退出此通道。
    static AxialVolume? AxisymmetricVolume(IBody2 body)
    {
        var faces = Items(body.GetFaces()).OfType<IFace2>().ToArray();
        if (faces.Length == 0) return null;
        double[]? origin = null, axis = null; bool hasCone = false;
        double Dot(double[] a, double[] b) => a.Zip(b, (x, y) => x * y).Sum();
        double[] Sub(double[] a, double[] b) => a.Zip(b, (x, y) => x - y).ToArray();
        double Length(double[] a) => Math.Sqrt(Dot(a, a));
        double[] Unit(double[] a) => a.Select(x => x / Length(a)).ToArray();
        bool SameAxis(double[] p, double[] a)
        {
            if (p.Length != 3 || a.Length != 3 || p.Concat(a).Any(x => !double.IsFinite(x)) || Length(a) < 1e-12) return false;
            if (Math.Abs(Math.Abs(Dot(Unit(a), axis!)) - 1) > 1e-10) return false;
            var delta = Sub(p, origin!); double along = Dot(delta, axis!);
            return Length(delta.Select((v, i) => v - along * axis![i]).ToArray()) < 1e-10;
        }
        foreach (var face in faces)
        {
            if (face.GetSurface() is not ISurface surface) return null;
            if (surface.IsPlane()) continue;
            if (!surface.IsCylinder() && !surface.IsCone()) return null;
            if ((surface.IsCone() ? surface.ConeParams : surface.CylinderParams) is not double[] parameters
                || parameters.Length < 7 || parameters.Any(x => !double.IsFinite(x))) return null;
            var p = parameters.Take(3).ToArray(); var a = parameters.Skip(3).Take(3).ToArray();
            if (Length(a) < .99) return null;
            if (axis == null) { origin = p; axis = Unit(a); }
            else if (!SameAxis(p, a)) return null;
            hasCone |= surface.IsCone();
        }
        if (axis == null || origin == null) return null;
        var sections = new List<AxialSection>();
        foreach (var face in faces)
        {
            if (face.GetSurface() is not ISurface surface) return null;
            if (face.GetUVBounds() is not double[] uv || uv.Length < 4 || uv.Any(x => !double.IsFinite(x))) return null;
            if (surface.Evaluate((uv[0] + uv[1]) / 2, (uv[2] + uv[3]) / 2, 0, 0) is not double[] evaluated
                || evaluated.Length < 6 || evaluated.Any(x => !double.IsFinite(x))
                || Length(evaluated.Skip(3).Take(3).ToArray()) < 1e-12) return null;
            var point = evaluated.Take(3).ToArray(); var normal = Unit(evaluated.Skip(3).Take(3).ToArray());
            bool planar = surface.IsPlane();
            if (planar && Math.Abs(Math.Abs(Dot(normal, axis)) - 1) > 1e-10) return null;
            var circles = new List<(double Radius, double Z)>();
            foreach (IEdge edge in Items(face.GetEdges()).OfType<IEdge>())
            {
                if (edge.GetCurve() is not ICurve curve) return null;
                if (curve.IsLine()) { if (planar) return null; continue; } // 侧面的周期缝线
                if (!curve.IsCircle()) return null;
                if (curve.CircleParams is not double[] cp || cp.Length < 7 || cp.Any(x => !double.IsFinite(x))) return null;
                if (!SameAxis(cp.Take(3).ToArray(), cp.Skip(3).Take(3).ToArray())) return null;
                if (edge.GetCurveParams3() is not ICurveParamData range
                    || !double.IsFinite(range.UMaxValue) || !double.IsFinite(range.UMinValue)
                    || Math.Abs(Math.Abs(range.UMaxValue - range.UMinValue) - 2 * Math.PI) > 1e-8) return null;
                circles.Add((cp[6], Dot(Sub(cp.Take(3).ToArray(), origin), axis)));
            }
            if (planar) { if (circles.Count is < 1 or > 2) return null; continue; }
            if (circles.Count != 2 || Math.Abs(Math.Abs(uv[1] - uv[0]) - 2 * Math.PI) > 1e-8) return null;
            var radial = Sub(point, origin); double axial = Dot(radial, axis);
            radial = radial.Select((x, i) => x - axial * axis[i]).ToArray();
            double orientation = Dot(radial, normal) * (face.FaceInSurfaceSense() ? -1 : 1);
            if (!double.IsFinite(orientation) || Math.Abs(orientation) < 1e-12) return null;
            double r1 = circles[0].Radius, r2 = circles[1].Radius, height = Math.Abs(circles[0].Z - circles[1].Z);
            if (height <= 1e-12 || r1 <= 0 || r2 <= 0) return null;
            int sign = Math.Sign(orientation);
            double volume = sign * Math.PI * height * (r1 * r1 + r1 * r2 + r2 * r2) / 3 * 1e9;
            sections.Add(new(surface.Identity(), r1 * 1000, r2 * 1000, height * 1000, sign, volume));
        }
        double total = sections.Sum(s => s.SignedVolumeMm3);
        return double.IsFinite(total) && total > 0 ? new(total, hasCone, sections.ToArray()) : null;
    }
}
