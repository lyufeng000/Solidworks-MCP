using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // SW 2026 may infer SAME LENGTH even in AddToDB mode. A fully defined
    // sketch can then have the wrong size. Never delete an existing relation
    // or move a point shared with geometry drawn before this call.
    internal static bool CheckNewRectangle(ISldWorks app, ISketch sketch, object created,
        double[] a, double[] b, bool initiallyEmpty)
    {
        const double eps = 1e-9; // metres
        const string mismatch = "矩形边长与请求不符，已停止。请检查草图中刚创建的矩形与几何关系。";
        var sides = Items(created).OfType<ISketchSegment>().ToArray();
        Need(sides.Length == 4, mismatch);
        double w = Math.Abs(b[0] - a[0]), h = Math.Abs(b[1] - a[1]);
        bool Matches(double[] lengths) =>
            Math.Abs(lengths[0] - Math.Min(w, h)) <= eps && Math.Abs(lengths[1] - Math.Min(w, h)) <= eps &&
            Math.Abs(lengths[2] - Math.Max(w, h)) <= eps && Math.Abs(lengths[3] - Math.Max(w, h)) <= eps;
        double[] Lengths() => sides.Select(s => s.GetLength()).Order().ToArray();
        var measured = Lengths();
        if (Matches(measured)) return false;
        Need(initiallyEmpty && Math.Abs(w - h) > eps && measured[3] - measured[0] <= eps, mismatch);

        // The relation's COM wrappers need not have the same IUnknown as the
        // creation result. Segment IDs are meaningful only in the same sketch.
        var ids = sides.Select(s => (int[])s.GetID()).ToArray();
        Need(ids.All(id => id.Length == 2) && ids.Select(id => (id[0], id[1])).Distinct().Count() == 4, mismatch);
        int SideIndex(object entity)
        {
            if (entity is not ISketchSegment segment ||
                app.IsSame(segment.GetSketch(), sketch) != (int)swObjectEquality.swObjectSame ||
                segment.GetID() is not int[] id || id.Length != 2) return -1;
            return Array.FindIndex(ids, other => other.SequenceEqual(id));
        }

        var equal = sides.SelectMany(s => Items(s.GetRelations())).OfType<ISketchRelation>()
            .FirstOrDefault(r => r.GetRelationType() == (int)swConstraintType_e.swConstraintType_SAMELENGTH);
        if (equal == null) throw new InvalidOperationException(mismatch);
        var pair = Items(equal.GetEntities()).Select(SideIndex).ToArray();
        Need(pair.Length == 2 && pair[0] >= 0 && pair[1] >= 0 && pair[0] != pair[1], mismatch);

        bool Horizontal(int i)
        {
            var line = (ISketchLine)sides[i];
            var start = (ISketchPoint)line.GetStartPoint2();
            var end = (ISketchPoint)line.GetEndPoint2();
            return Math.Abs(start.Y - end.Y) <= eps;
        }
        Need(Horizontal(pair[0]) != Horizontal(pair[1]), mismatch);

        var points = sides.Cast<ISketchLine>().SelectMany(line => new[] {
            (ISketchPoint)line.GetStartPoint2(), (ISketchPoint)line.GetEndPoint2() }).ToArray();
        bool At(ISketchPoint p, double x, double y) => Math.Abs(p.X - x) <= eps && Math.Abs(p.Y - y) <= eps;
        Need(points.Any(p => At(p, a[0], a[1])), mismatch);
        var far = points.Where(p => Math.Abs(p.X - a[0]) > eps && Math.Abs(p.Y - a[1]) > eps).ToArray();
        Need(far.Length == 2 && far.All(p => p.GetRelationsCount() == 0) &&
            At(far[1], far[0].X, far[0].Y), mismatch);
        Need(sketch.RelationManager.DeleteRelation((SketchRelation)equal) &&
            far[0].SetCoords(b[0], b[1], 0), mismatch);
        Need(Matches(Lengths()) && new[] { a[0], b[0] }.All(x => new[] { a[1], b[1] }.All(y =>
            points.Count(p => At(p, x, y)) == 2)), mismatch);
        return true;
    }
}
