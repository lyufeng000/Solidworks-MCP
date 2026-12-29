using System.Globalization;
using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record RoutePoint(int Id, int[] NativeId, double[] PositionMm);
    sealed record RouteSegment(int Kind, int[] Id, double LengthMm);
    sealed record RouteWire(string Name, string From, string PinFrom, string To, string PinTo, double CuttingLengthMm,
        int[] SegmentIds, int[] Errors);
    sealed record RouteReport(string Name, string Component, string Path, bool Electrical, int[] SegmentIds,
        RoutePoint[] Points, RouteSegment[] Geometry, RouteWire[] Wires, int CableCount, double LengthMm, int PartCount);
    sealed record RouteChoice(string Name, IModelDoc2 Sub, string Component, string Selection);
    sealed record RouteConnection(string Name, string Component, string Selection);

    static IFeature[] RouteFeatures(IModelDoc2 d) => Items(d.FeatureManager.GetFeatures(true)).OfType<IFeature>().ToArray();

    // Avoid retaining route COM objects across EditRoute / ExitRoute. A manager from the
    // inactive subassembly can be invalid while the top-level route is being edited.
    static RouteChoice[] Routes(IModelDoc2 document)
    {
        var result = new List<RouteChoice>();
        void Add(IModelDoc2? model, string name, string key)
        {
            if (model is not IAssemblyDoc assembly || !assembly.IsRouteAssembly()) return;
            foreach (var f in RouteFeatures(model).Where(f => f.GetTypeName2() == "FabricatedRoute"))
                result.Add(new(name == "" ? f.Name : f.Name + "@" + key, model, name, key));
        }
        Add(document, "", Path.GetFileName(document.GetPathName()));
        foreach (var c in Items(((IAssemblyDoc)document).GetComponents(false)).OfType<IComponent2>())
        {
            if (c.GetPathName().EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) && !c.IsSuppressed())
                Add(c.GetModelDoc2() as IModelDoc2, c.Name2, c.GetSelectByIDString());
        }
        return result.ToArray();
    }

    static RouteConnection[] RoutePorts(IAssemblyDoc assembly) =>
        Items(assembly.GetComponents(false)).OfType<IComponent2>().Where(c => !c.IsSuppressed())
        .SelectMany(c => c.GetModelDoc2() is IModelDoc2 model
            ? RouteFeatures(model).Where(f => f.GetTypeName2() == "ConnectionPoint")
                .Select(f => new RouteConnection(f.Name + "@" + c.GetSelectByIDString(), c.Name2, c.GetSelectByIDString()))
            : []).ToArray();

    static int[] RouteIDs(object? value) => Items(value).Select(Convert.ToInt32).ToArray();

    static RoutePoint PointReport(ISketchPoint p)
    {
        int[] id = RouteIDs(p.GetID());
        return new(id.First(), id, [p.X * 1000, p.Y * 1000, p.Z * 1000]);
    }

    static RouteSegment[] RouteGeometry(ISketch sketch) => Items(sketch.GetSketchSegments()).Cast<ISketchSegment>()
        .Where(s => !s.ConstructionGeometry).Select(s => new RouteSegment(s.GetType(), RouteIDs(s.GetID()), s.GetLength()*1000))
        .ToArray();

    static RouteWire WireReport(object wire)
    {
        string Text(string name) => Convert.ToString(Dispatch(wire, name), CultureInfo.InvariantCulture) ?? "";
        return new(Text("UserName"), Text("FromComponentReference"), Text("FromPinReference"),
            Text("ToComponentReference"), Text("ToPinReference"), Convert.ToDouble(ReadMember(wire, "GetCuttingLength")) * 1000,
            RouteIDs(Dispatch(wire, "GetRouteSegmentIDs")), RouteIDs(Dispatch(wire, "GetRouteErrors")));
    }

    static RouteReport RouteInfo(RouteChoice route)
    {
        var assembly = (IAssemblyDoc)route.Sub;
        var rm = Required<object>(assembly.GetRouteManager(), "步路管理器");
        var ids = RouteIDs(Dispatch(rm, "GetAllRouteSegmentIDs"));
        var electrical = Dispatch(rm, "GetElectricalRoute");
        var wires = electrical == null ? [] : Items(Dispatch(electrical, "GetWires")).Select(WireReport).ToArray();
        int cables = electrical == null ? 0 : Items(Dispatch(electrical, "GetCables")).Length;
        var sketches = RouteFeatures(route.Sub).Where(f => f.GetTypeName2() == "3DProfileFeature")
            .Select(f => f.GetSpecificFeature2()).OfType<ISketch>().ToArray();
        var points = sketches.SelectMany(s => Items(s.GetSketchPoints2()).OfType<ISketchPoint>()).Select(PointReport).ToArray();
        var segments = sketches.SelectMany(RouteGeometry).ToArray();
        // The model can include free (unrouted) splines. Use the native segment mapping for harness length.
        double length = electrical == null ? segments.Sum(s => s.LengthMm) : ids.SelectMany(i =>
            Items(Dispatch(electrical, "GetSketchSegments", i)).OfType<ISketchSegment>()).Sum(s => s.GetLength()*1000);
        return new(route.Name, route.Component, route.Sub.GetPathName(), electrical != null, ids, points, segments, wires,
            cables, length, assembly.GetComponentCount(true));
    }

    static void SelectRouteItem(IModelDoc2 model, string name, string kind, bool append = false)
    {
        Need(!string.IsNullOrEmpty(name) && model.Extension.SelectByID2(name, kind, 0, 0, 0, append, 0, null, 0),
            $"无法选中 {kind} {name}。");
    }

    static string LengthUnitLabel(int swLengthUnit) => swLengthUnit switch
    {
        0 => "mm",
        1 => "cm",
        2 => "m",
        3 => "inch",
        4 => "ft",
        5 => "ft-in",
        6 => "angstrom",
        7 => "nm",
        8 => "um",
        9 => "mil",
        10 => "uin",
        _ => $"unknown({swLengthUnit})"
    };

    static object ExportPcf(IModelDoc2 model, object manager, RouteChoice route, string? outputDirectory)
    {
        var folder = Absolute(outputDirectory ?? throw new ArgumentException("请给出新建的 outputDirectory。"));
        Need(Path.GetPathRoot(folder)?.Length == 3 && new DriveInfo(Path.GetPathRoot(folder)!).DriveType == DriveType.Fixed &&
            !Directory.Exists(folder) && !File.Exists(folder), "需要新的本地目录，避免覆盖既有 PCF。");
        string routeDocUnit = LengthUnitLabel(route.Sub.LengthUnit);
        string topDocUnit = LengthUnitLabel(model.LengthUnit);
        model.ClearSelection2(true);
        bool createdFolder = false;
        Exception? primaryError = null;
        try
        {
            SelectRouteItem(model, route.Selection, "COMPONENT");
            Directory.CreateDirectory(folder);
            createdFolder = true;
            var code = Convert.ToInt32(ReadMember(manager, "ExportPipeData", folder + Path.DirectorySeparatorChar, 0, 0));
            var paths = Directory.GetFiles(folder, "*.pcf");
            Need(code == 0 && paths.Length == 1, $"ExportPipeData 返回 {code}，目录中有 {paths.Length} 个 PCF 文件。");
            var path = paths[0];
            var lines = File.ReadAllLines(path);
            int pipes = lines.Count(line => line.Trim() == "PIPE"), elbows = lines.Count(line => line.Trim() == "ELBOW");
            var unitLine = lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("UNITS-CO-ORDS ", StringComparison.OrdinalIgnoreCase));
            Need(!string.IsNullOrEmpty(unitLine) && pipes > 0 && lines.Count(l => l.TrimStart().StartsWith("END-POINT ")) >= pipes * 2,
                 "未读回包含坐标单位声明、管段与端点的有效 PCF 文件。");
            string pcfRawUnit = unitLine!["UNITS-CO-ORDS ".Length..].Trim();
            string pcfUnit = pcfRawUnit.Equals("MM", StringComparison.OrdinalIgnoreCase) ? "mm"
                : pcfRawUnit.Equals("INCH", StringComparison.OrdinalIgnoreCase) ? "inch"
                : pcfRawUnit.ToLowerInvariant();
            string? unitWarning = !string.Equals(pcfUnit, routeDocUnit, StringComparison.OrdinalIgnoreCase)
                ? $"PCF 坐标单位为 {pcfRawUnit}，而步路子装配文档长度为 {routeDocUnit}（顶层装配为 {topDocUnit}），请核对导出坐标比例。"
                : null;
            using var stream = File.OpenRead(path);
            return new { path, code, unit = pcfUnit, pcfUnitsHeader = unitLine, documentUnit = routeDocUnit, topAssemblyUnit = topDocUnit,
                unitWarning, pipes, elbows, bytes = stream.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            if (createdFolder && Directory.Exists(folder))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder, false);
                }
                catch { }
            }
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => model.ClearSelection2(true), "导出 PCF 后清除选择失败");
        }
    }

    static string? FindRegisteredAddInClsidForFile(string fullFilePath)
    {
        string targetName = Path.GetFileName(fullFilePath);
        foreach (var entry in RegisteredAddIns())
        {
            try
            {
                using var inproc = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($@"CLSID\{entry.Clsid}\InprocServer32");
                var raw = (inproc?.GetValue("") as string)?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string resolved = ResolveComPath(raw);
                if (string.Equals(resolved, fullFilePath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(resolved), targetName, StringComparison.OrdinalIgnoreCase))
                    return entry.Clsid.ToUpperInvariant();
            }
            catch { }
        }
        return null;
    }

    internal void LoadNativeTool(string name)
    {
        var file = Path.Combine(SwCompatibility.InstallDir, name);
        Need(name == Path.GetFileName(name) && File.Exists(file), $"本机未安装 {name}。");
        string? clsid = FindRegisteredAddInClsidForFile(file);
        int result;
        if (clsid != null)
        {
            result = LoadOptionalAddIn(clsid, file);
        }
        else
        {
            result = App.LoadAddIn(file);
            // Classic InitUserDLL3 modules have no per-CLSID AddInsStartup entry.
            if (result == 0 && launchedBySession) temporaryAddIns.TryAdd("native:" + name, (file, null));
        }
        Need(result is 0 or 2, $"未能加载 {name}。LoadAddIn 返回 {result}。");
    }

    static void SetRouteWire(object manager, string? name, int[]? ids)
    {
        var all = RouteIDs(Dispatch(manager, "GetAllRouteSegmentIDs"));
        var path = ids ?? [];
        Need(!string.IsNullOrWhiteSpace(name) && path.Length > 0 && path.Distinct().Count() == path.Length &&
            path.All(all.Contains), "请提供导线名和不重复的现有路线段 ID。");
        object Wire() => Items(Dispatch(ReadMember(manager, "GetElectricalRoute"), "GetWires"))
            .SingleOrDefault(w => (string)ReadMember(w, "UserName") == name) ?? throw new ArgumentException("没有指定导线。");
        var wire = Wire();
        int[] previous = RouteIDs(Dispatch(wire, "GetRouteSegmentIDs"));
        int rc = Convert.ToInt32(ReadMember(wire, "SetRoutePathForWire", path));
        Need(rc == 0, $"SetRoutePathForWire 返回 {rc}。");
        Thread.Sleep(320);
        var after = WireReport(Wire());
        if (after.Errors.Length == 0 && after.SegmentIds.SequenceEqual(path)) return;
        var state = "未还原，请检查装配体";
        if (previous.Length > 0 && Convert.ToInt32(ReadMember(Wire(), "SetRoutePathForWire", previous)) == 0)
        {
            Thread.Sleep(320);
            if (WireReport(Wire()).SegmentIds.SequenceEqual(previous)) state = "已还原原路径";
        }
        throw new InvalidOperationException($"导线路径验证失败，错误码 [{string.Join(",", after.Errors)}]，{state}。");
    }

    static void AutoRoute(object manager, ISketch sketch, int[] ids, string mode)
    {
        var valid = Items(sketch.GetSketchPoints2()).OfType<ISketchPoint>().ToDictionary(p => PointReport(p).Id);
        Need(ids.Length is >= 2 and <= 64 && ids.Distinct().Count() == ids.Length && ids.All(valid.ContainsKey),
            "pointIds 应包含当前路线草图内 2–64 个不同点的 ID。");

        var auto = ReadMember(manager, "GetAutoRoute");
        int code = Convert.ToInt32(ReadMember(auto, "CreateRouteThroughSketchEntities",
            mode == "orthogonal" ? 2 : 1, 1, new int[ids.Length], ids));
        Need(code == 0, $"自动步路返回 {code}。");
    }

    static ISketchLine[] RouteLines(ISketch sketch) => Items(sketch.GetSketchSegments()).OfType<ISketchSegment>()
        .Where(s => !s.ConstructionGeometry).OfType<ISketchLine>().ToArray();

    static int EndPoint(ISketchLine line) => PointReport((ISketchPoint)line.GetEndPoint2()).Id;

    static void ExtendRoute(object manager, ISketch sketch, int id, double[][] steps)
    {
        var p = Items(sketch.GetSketchPoints2()).OfType<ISketchPoint>().Select(PointReport).Single(x => x.Id == id);
        var xyz = p.PositionMm;
        foreach (var delta in steps)
        {
            var next = xyz.Zip(delta, (a,b) => a + b).ToArray();
            var segment = ReadMember(manager, "CreateRouteLine", Mm(xyz[0]), Mm(xyz[1]), Mm(xyz[2]),
                Mm(next[0]), Mm(next[1]), Mm(next[2]));
            Need(segment is ISketchSegment, "新路线直线未被接受。");
            xyz = next;
        }
        Need(Items(sketch.GetSketchPoints2()).OfType<ISketchPoint>().Select(PointReport).Any(endpoint =>
            endpoint.PositionMm.Zip(xyz, (a,b) => Math.Abs(a-b)).All(diff => diff < .001)), "新路线终点与请求不符。");
    }

    internal sealed record RouteAction(string? Route, string[]? Connections, string? Component, string Mode, int[]? Points,
        double[][]? Steps, string? Wire, int[]? Segments, string? Directory, bool SaveNew);

    internal object Routing(string document, string action, RouteAction args, bool confirm)
    {
        var model = Document(document);
        var assembly = Required<IAssemblyDoc>(model, "活动装配体");
        var manager = assembly.GetRouteManager();
        if (action == "load")
        {
            if (manager == null) LoadNativeTool("sldrtadd.dll");
            Need(assembly.GetRouteManager() != null, "Routing 未能向当前装配体提供 RouteManager。");
            return new { action, document, loaded = true };
        }
        Need(manager != null, "请先 load 加载 Routing。");
        Need(model.GetActiveSketch2() == null && Same(model, assembly.GetEditTarget()) &&
            string.IsNullOrEmpty(model.Extension.GetActivePropertyManagerPage()), "请先退出编辑并激活顶层装配体。");
        var routes = Routes(model);
        if (action == "read")
            return new { action, document, routes = routes.Select(RouteInfo).ToArray(), connections = RoutePorts(assembly),
                coordinates = "路线草图的局部毫米坐标，pointIds 使用 id。管路的 geometry 包含三维草图辅助线以外的全部段。" };
        var choice = routes.SingleOrDefault(r => r.Name == args.Route);
        if (action != "start" && choice == null) throw new ArgumentException("用 read 返回的 route 名称指定唯一目标。");
        if (action == "export-pcf") return ExportPcf(model, manager!, choice!, args.Directory);

        bool start = action == "start";
        var connections = args.Connections ?? [];
        var steps = args.Steps ?? [];
        var ids = args.Points ?? [];
        Need(action is "start" or "add" or "connect" or "extend" or "set-wire" or "route-wires", "未知步路操作。");
        Need(confirm && !model.IsOpenedReadOnly() && (choice == null || !choice.Sub.IsOpenedReadOnly()) &&
            !string.IsNullOrEmpty(model.GetPathName()), "写入需要已有路径、可写的装配体及 confirm=true。");
        Need(args.Mode is "orthogonal" or "flexible", "mode=orthogonal/flexible。");
        Need(!args.SaveNew || start, "仅新建的路线允许 saveNewRoute。");
        Need(steps.Length <= 64 && steps.All(v => v is { Length: 3 } && v.All(double.IsFinite) &&
            v.Sum(x => x*x) is > .000001 and <= 1e12), "stepsMm 需要非零的局部位移向量数组。");
        if (start) Need(args.Route == null && args.Component == null && connections.Length is 1 or 2 &&
            (steps.Length == 0 || connections.Length == 1), "start 需要一个连接点和可选的 stepsMm，或两个待连连接点。");
        if (action == "extend") Need(ids.Length == 1 && steps.Length > 0, "extend 需要一个 pointIds 起点及 stepsMm。");
        if (action == "add") Need((args.Component != null && connections.Length == 0) ||
            (args.Component == null && connections.Length is > 0 and <= 64), "用 component 或 connections 指定新增管件或连接点。");
        var ports = (start || action == "add") ? RoutePorts(assembly) : [];
        Need(connections.Distinct().Count() == connections.Length &&
            connections.All(name => ports.Count(c => c.Name == name) == 1), "连接点不属于此装配或选取重复。");
        string? component = args.Component == null ? null : ports.FirstOrDefault(c => c.Component == args.Component)?.Selection
            ?? throw new ArgumentException("组件没有可用连接点。");

        var before = choice == null ? null : RouteInfo(choice);
        if (action is "set-wire" or "route-wires")
            Need(before is { Electrical: true, Wires.Length: > 0 }, "请先导入电气导线定义，空线束没有可分配的电线。");
        var parent = Path.GetDirectoryName(model.GetPathName())!;
        var existing = start ? Directory.GetFiles(parent, "*.sldasm").ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        bool editing = false;
        IModelDoc2? edited = null;
        Exception? primaryError = null;
        try
        {
            model.ClearSelection2(true);
            if (start)
            {
                SelectRouteItem(model, connections[0], "CONNECTIONPOINT");
                Need(Convert.ToBoolean(ReadMember(manager!, "StartRoute", "", "")), "无法从选定连接点新建步路。");
            }
            else
            {
                SelectRouteItem(model, choice!.Name, "ROUTEFABRICATED");
                Dispatch(manager!, "EditRoute");
            }
            var sketch = Required<ISketch>(model.GetActiveSketch2(), "进入步路草图");
            editing = true;
            edited = Required<IModelDoc2>(assembly.GetEditTarget(), "步路编辑目标");
            Need(edited is IAssemblyDoc routed && routed.IsRouteAssembly() &&
                (start ? routes.All(r => !Same(edited, r.Sub)) : Same(edited, choice!.Sub)), "实际编辑的步路装配体不匹配。");
            if (start && model.Extension.GetActivePropertyManagerPage() is "RouteExtendDlg" or "uiRouteExtendDlg_c")
                Need(Same(model, App.ActiveDoc) && Same(edited, assembly.GetEditTarget()) &&
                    RunKnownCommand(model, SwKnownCommand.PmOK, allowActiveCommand: true, requireEnabled: false),
                    "无法结束新线束的交互式延伸。");
            model.ClearSelection2(true);
            if (action == "add" || (start && connections.Length == 2))
            {
                if (component != null) SelectRouteItem(model, component, "COMPONENT");
                else foreach (var name in connections.Skip(start ? 1 : 0)) SelectRouteItem(model, name, "CONNECTIONPOINT", true);
                Need(Convert.ToBoolean(ReadMember(manager!, "AddToRoute")), "AddToRoute 未接收管件或连接点。");
                model.ClearSelection2(true);
            }
            if (start && connections.Length == 2)
            {
                var stubs = RouteLines(sketch);
                Need(stubs.Length == 2, "需要恰好两个原生连接短段才能自动连线。");
                // In a freshly started harness, IDs alone may leave both stubs disconnected.
                // Existing routes, however, reject the extra selection in SW 2026.
                var selection = (ISelectionMgr)model.SelectionManager;
                foreach (var line in stubs)
                    Need(((ISketchPoint)line.GetEndPoint2()).Select4(true, selection.CreateSelectData()), "无法选中连接短段端点。");
                Need(selection.GetSelectedObjectCount2(-1) == stubs.Length, "选择的连接短段端点数量不匹配。");
                AutoRoute(manager!, sketch, stubs.Select(EndPoint).ToArray(), args.Mode);
                Need(RouteGeometry(sketch).Length > 2 && RouteIDs(Dispatch(manager!, "GetAllRouteSegmentIDs")).Length == 1, "未在两个连接短段之间读到新路径。");
            }
            else if (action == "connect") AutoRoute(manager!, sketch, ids, args.Mode);
            else if (action == "extend" || (start && steps.Length > 0))
            {
                int id = start ? EndPoint(RouteLines(sketch).Single()) : ids[0];
                ExtendRoute(manager!, sketch, id, steps);
            }
            else if (action == "set-wire") SetRouteWire(manager!, args.Wire, args.Segments);
            else if (action == "route-wires")
                Need(Convert.ToBoolean(ReadMember(ReadMember(manager!, "GetElectricalRoute"), "RouteWires")), "自动分配导线路径失败。");
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () =>
            {
                if (editing && Same(model, App.ActiveDoc) && Same(edited, assembly.GetEditTarget()))
                {
                    model.ClearSelection2(true);
                    if (model.GetActiveSketch2() != null) Dispatch(manager!, "ExitRoute");
                    if (model.GetActiveSketch2() == null && !Same(assembly.GetEditTarget(), model)) assembly.EditAssembly();
                }
            }, "步路编辑退出/恢复顶层装配体失败");
        }
        Need(Same(model, App.ActiveDoc) && model.GetActiveSketch2() == null && Same(assembly.GetEditTarget(), model) &&
            model.EditRebuild3(), "请检查步路装配及重建状态。");
        var updated = Routes(model).Single(r => Same(r.Sub, edited) && (start || r.Name == choice!.Name));
        var after = RouteInfo(updated);
        Need(after.SegmentIds.Length > 0 && after.Geometry.Length > 0 && after.LengthMm > 0, "未读回有效路线。");
        if (before != null && action is "extend" or "connect" or "add")
            Need(after.Geometry.Length > before.Geometry.Length || Math.Abs(after.LengthMm - before.LengthMm) > .001,
                "原生方法已返回，但步路几何没有变化。请核对端点和布线路径。");
        if (action is "route-wires" or "set-wire")
        {
            var check = after.Wires.Where(w => action == "route-wires" || w.Name == args.Wire).ToArray();
            Need(check.Length == (action == "route-wires" ? before!.Wires.Length : 1) &&
                check.All(w => w.Errors.Length == 0 && w.SegmentIds.Length > 0 && w.CuttingLengthMm > 0) &&
                (action != "set-wire" || check[0].SegmentIds.SequenceEqual(args.Segments!)), "导线或端点仍有错误。请 read 查看各导线。");
        }
        bool savedNewRoute = false;
        if (args.SaveNew && updated.Sub.GetPathName() is { Length: > 0 } path &&
            string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase) && !existing.Contains(path))
        {
            int error = 0, warnings = 0;
            savedNewRoute = updated.Sub.Save3(1, ref error, ref warnings);
            Need(savedNewRoute && error == 0 && warnings == 0 && File.Exists(path),
                $"保存新步路失败或有警告 {error}/{warnings}，请检查子装配。");
        }
        return new { action, document, before, after, savedNewRoute, parentSaved = false };
    }
}
