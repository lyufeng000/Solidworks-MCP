using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using static SolidworksMcp.InspGeo;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed class ComIdentityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ComIdentityComparer<T> Instance = new();

        public bool Equals(T? x, T? y) => Same(x, y);

        public int GetHashCode(T obj)
        {
            if (!Marshal.IsComObject(obj))
                return RuntimeHelpers.GetHashCode(obj);
            var ptr = Marshal.GetIUnknownForObject(obj);
            try { return ptr.GetHashCode(); }
            finally { Marshal.Release(ptr); }
        }
    }

    static double[] IdentityTransformData() =>
        [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

    static double[] ReadComponentTotalTransform(IComponent2 component, string role)
    {
        var transform = component.GetTotalTransform(false) ?? component.Transform2;
        if (transform == null)
        {
            if (component.IsSuppressed() || component.GetModelDoc2() == null)
                throw new InvalidOperationException($"{role}处于抑制或未解析状态，无法读取装配变换矩阵。");
            return IdentityTransformData();
        }
        var data = transform.ArrayData as double[]
            ?? throw new InvalidOperationException($"{role}装配变换矩阵数据无效。");
        Need(data.Length >= 13, $"{role}装配变换矩阵长度无效。");
        return data;
    }

    sealed record FastenerSeat(IFace2 Barrel, IFace2 Plane, double[] Center, double[] Normal, double Radius);
    static double[] Difference(double[] a, double[] b) => a.Zip(b, (x,y) => x-y).ToArray();

    static double[] AxisPoint(IFace2 plane, double[] axis)
    {
        var values = (double[])((ISurface)plane.GetSurface()).PlaneParams;
        var n = (double[])plane.Normal;
        double t = VecDot(Difference(values[3..6], axis[..3]), n) / VecDot(axis[3..6], n);
        return Enumerable.Range(0,3).Select(i => axis[i] + t*axis[i+3]).ToArray();
    }

    static double[] Rotated(double[] point, double[] rotation) => Enumerable.Range(0,3)
        .Select(i => point[0]*rotation[i] + point[1]*rotation[i+3] + point[2]*rotation[i+6]).ToArray();

    static double[] SeatRotation(double[] source, double[] target)
    {
        static double[][] Basis(double[] axis)
        {
            var side = Math.Abs(axis[0]) < .9 ? new[] { 1d,0,0 } : new[] { 0d,1,0 };
            Need(TryNormalize(VecCross(axis, side), out var y), "配合方向无效。");
            return [axis,y,VecCross(axis,y)];
        }
        var a = Basis(source);
        var b = Basis(target);
        return Enumerable.Range(0,9).Select(i => Enumerable.Range(0,3).Sum(k => a[k][i/3] * b[k][i%3])).ToArray();
    }

    static FastenerSeat[] MountingHoles(IComponent2 host, bool shaft = false)
    {
        var result = new List<FastenerSeat>();
        var xf = ReadComponentTotalTransform(host, "宿主组件");
        Need(Math.Abs(xf[12]-1) < 1e-8, "不支持缩放零件。");
        foreach (var body in Items(host.GetBodies2(0)).OfType<IBody2>())
        foreach (var hole in Items(body.GetFaces()).OfType<IFace2>())
        {
            var surface = (ISurface)hole.GetSurface();
            if (!surface.IsCylinder() || hole.FaceInSurfaceSense() == shaft) continue;
            var axis = (double[])surface.CylinderParams;
            var seats = Items(hole.GetEdges()).OfType<IEdge>().Where(e => e.GetCurve() is ICurve cr && cr.IsCircle())
                .SelectMany(e => Items(e.GetTwoAdjacentFaces2()).OfType<IFace2>())
                .Where(f => ((ISurface)f.GetSurface()).IsPlane()).Distinct(ComIdentityComparer<IFace2>.Instance);
            foreach (var seat in seats)
            {
                var normal = (double[])seat.Normal;
                if (Math.Abs(VecDot(axis[3..6],normal)) < .999999) continue;
                var point = Rotated(AxisPoint(seat, axis), xf).Zip(xf[9..12], (a,b) => a+b).ToArray();
                result.Add(new(hole, seat, point, Rotated(normal, xf), axis[6]));
            }
        }
        return result.ToArray();
    }

    static FastenerSeat FastenerFaces(IPartDoc part, double holeRadius)
    {
        var body = Items(part.GetBodies2(0, false)).OfType<IBody2>().Single();
        var faces = Items(body.GetFaces()).Cast<IFace2>().ToArray();
        var cylinders = faces.Where(f => ((ISurface)f.GetSurface()).IsCylinder()).ToArray();
        var bore = cylinders.Where(f => f.FaceInSurfaceSense()).OrderByDescending(f => f.GetArea()).FirstOrDefault();
        var cylinder = bore ?? cylinders.Where(f => ((double[])((ISurface)f.GetSurface()).CylinderParams)[6] <= holeRadius + 1e-8)
            .OrderByDescending(f => f.GetArea()).FirstOrDefault();
        if (cylinder == null) throw new ArgumentException("标准件杆径大于孔径或不存在同心面。");
        var axis = (double[])((ISurface)cylinder.GetSurface()).CylinderParams;
        var box = (double[])cylinder.GetBox();
        var center = Enumerable.Range(0,3).Select(i => (box[i]+box[i+3])*.5).ToArray();
        var seats = new List<FastenerSeat>();
        foreach (var f in faces.Where(f => ((ISurface)f.GetSurface()).IsPlane()))
        {
            var n = (double[])f.Normal;
            if (Math.Abs(VecDot(n,axis[3..6])) < .999999) continue;
            var point = AxisPoint(f, axis);
            // The bearing face on a screw faces along the shank. For a nut/washer,
            // choose the outward annular surface nearest the part's reference origin.
            if (bore == null && VecDot(n, Difference(center, point)) <= 0) continue;
            seats.Add(new(cylinder, f, point, n, axis[6]));
        }
        return (bore == null ? seats.OrderByDescending(s => s.Plane.GetArea()) :
            seats.OrderBy(s => VecLen(s.Center))).FirstOrDefault() ?? throw new InvalidOperationException("未识别承压面。");
    }

    // Flush fits are explicit. Use the outside race for a housing and the
    // innermost bore for a shaft, and choose an end plane on the same solid.
    static FastenerSeat RingFaces(IPartDoc part, double radius, bool inner)
    {
        var races = Items(part.GetBodies2(0, false)).OfType<IBody2>()
            .SelectMany(body => Items(body.GetFaces()).Cast<IFace2>())
            .Where(face => face.FaceInSurfaceSense() == inner && ((ISurface)face.GetSurface()).IsCylinder())
            .Select(face => (face, axis: (double[])((ISurface)face.GetSurface()).CylinderParams))
            .Where(x => Math.Abs(x.axis[6] - radius) <= 1e-7)
            .OrderByDescending(x => x.face.GetArea()).ToArray();
        Need(races.Length > 0, "要求轴承、衬套与宿主的配合直径一致。");
        var (barrel, axis) = races[0];
        var planes = Items(((IBody2)barrel.GetBody()).GetFaces()).Cast<IFace2>()
            .Where(f => ((ISurface)f.GetSurface()).IsPlane() && Math.Abs(VecDot((double[])f.Normal,axis[3..6])) > .999999)
            .Select(f => new FastenerSeat(barrel, f, AxisPoint(f,axis), (double[])f.Normal, radius)).ToArray();
        Need(planes.Length >= 2, "未能确定轴承的两个端面。");
        var normal = planes.OrderByDescending(p => p.Plane.GetArea()).First().Normal;
        return planes.Where(p => VecDot(p.Normal, normal) > .999999)
            .OrderByDescending(p => VecDot(p.Center, normal)).ThenByDescending(p => p.Plane.GetArea()).First();
    }

    object ToolboxAssembly(string action, ToolboxArgs args)
    {
        string document = args.Document ?? throw new ArgumentException("需要 document 装配句柄。");
        var model = Document(document);
        var assembly = Required<IAssemblyDoc>(model, "活动装配体");
        Need(args.Component != null && owners.GetValueOrDefault(args.Component) == document, "需要当前装配体的宿主 component 句柄。");
        var host = Required<IComponent2>(Resolve(args.Component!), "宿主零件");
        Need(!host.IsSuppressed() && host.GetModelDoc2() is IPartDoc, "需要已解析的宿主零件。");
        Need(args.MountMode is "fastener" or "outer" or "inner", "mountMode 需要 fastener、outer 或 inner。");
        bool shaft = args.MountMode == "inner";
        bool flush = args.MountMode != "fastener";
        var seats = MountingHoles(host, shaft);
        if (action == "holes")
            return new { document, args.Component, holes = MountingHoles(host).Select(s => new {
                hole = Ref(s.Barrel, document), seat = Ref(s.Plane, document), diameterMm = s.Radius*2000,
                centerMm = s.Center.Select(x => x*1000).ToArray(), normal = s.Normal }).ToArray(),
                shafts = MountingHoles(host, true).Select(s => new {
                    shaft = Ref(s.Barrel, document), seat = Ref(s.Plane, document), diameterMm = s.Radius*2000,
                    centerMm = s.Center.Select(x => x*1000).ToArray(), normal = s.Normal }).ToArray() };

        Need(args.Confirm && !model.IsOpenedReadOnly(), "自动装配需要可写装配体和 confirm=true。");
        Need(shaft ? args.Hole == null && args.Shaft != null : args.Hole != null && args.Shaft == null,
            "inner 需要轴面 shaft。fastener 或 outer 需要孔面 hole。");
        var target = seats.SingleOrDefault(s => Ref(s.Barrel, document) == (shaft ? args.Shaft : args.Hole) && Ref(s.Plane, document) == args.Seat)
            ?? throw new ArgumentException("hole/shaft 和 seat 必须同属当前组件，使用 holes 列出的配对。");
        var part = Document(args.Part ?? throw new ArgumentException("需要已打开的标准件文档句柄 part。"), false);
        Need(part is IPartDoc && part.Extension.ToolboxPartType == 2 && File.Exists(part.GetPathName()) &&
            !part.GetSaveFlag(), "请选择已保存的 Toolbox 独立配置零件。");
        var source = flush ? RingFaces((IPartDoc)part, target.Radius, shaft) : FastenerFaces((IPartDoc)part, target.Radius);
        string config = part.ConfigurationManager.ActiveConfiguration.Name;
        double[] facing = flush ? target.Normal : target.Normal.Select(v => -v).ToArray();
        var rotation = SeatRotation(source.Normal, facing);
        var position = Difference(target.Center, Rotated(source.Center, rotation));
        var added = Required<IComponent2>(assembly.AddComponent5(part.GetPathName(), 0, "", true, config,
            position[0], position[1], position[2]), "插入标准件");
        var id = Ref(added, document);
        Need(added.ReferencedConfiguration == config && Same(added.GetModelDoc2(), part), "插入件引用的标准件或配置不匹配。");
        if (added.IsFixed())
        {
            Select(document, [id], 0, false);
            assembly.UnfixComponent();
        }
        model.ClearSelection2(true);
        Transform(document, id, position.Select(v => v*1000).ToArray(), rotation);
        object MateFaces(IFace2 hostFace, IFace2 partFace, int type, int align, bool locked)
        {
            var face = Required<IFace2>(added.GetCorresponding(partFace), "装配上下文标准件面");
            var mate = CreateAssemblyMate(model, assembly, [hostFace, face], type, align, 0, 0, locked, false, out int rc);
            model.ClearSelection2(true);
            Need(mate != null && rc == (int)swAddMateError_e.swAddMateError_NoError,
                $"配合 {type} 失败，返回 {rc}。标准件 {added.Name2} 已插入，请先检查。");
            return Pack(mate!, document)!;
        }
        var concentric = MateFaces(target.Barrel, source.Barrel, 1, 2, true);
        var coincident = MateFaces(target.Plane, source.Plane, 0, flush ? 0 : 1, false);
        Need(model.EditRebuild3(), "标准件装配后重建失败。");
        var actual = ReadComponentTotalTransform(added, "已插入标准件");
        var center = Rotated(source.Center, actual).Zip(actual[9..12], (a,b) => a+b).ToArray();
        Need(VecDist(center, target.Center) < 1e-6 && VecDot(Rotated(source.Normal,actual), facing) > .999999,
            "配合后标准件中心或朝向超出误差。");
        return new { document, component = id, args.MountMode, name = added.Name2, configuration = config, concentric, coincident,
            centerMm = center.Select(v => v*1000).ToArray(), constrainedStatus = added.GetConstrainedStatus(),
            diameterMm = source.Radius*2000, holeDiameterMm = shaft ? (double?)null : target.Radius*2000,
            shaftDiameterMm = shaft ? target.Radius*2000 : (double?)null, transform = actual };
    }
}
