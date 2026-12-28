using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const string ScanId = "{FA413F01-8AFF-4C14-9784-3E6A8CA9A4ED}";

    object ScanPlugin(bool load)
    {
        var plugin = App.GetAddInObject(ScanId);
        if (plugin != null) return plugin;
        Need(load && App.GetDocumentCount() == 0, "请在空白实例中先加载 ScanTo3D，再打开零件。");
        var file = Path.Combine(SwCompatibility.InstallDir,"ScanTo3D","Addin","swngre.dll");
        Need(File.Exists(file), "本机未安装 ScanTo3D。");
        int code = LoadOptionalAddIn(ScanId, file);
        return App.GetAddInObject(ScanId) ?? throw new InvalidOperationException($"未取得 ScanTo3D 回调，加载返回 {code}。");
    }

    sealed record ScanCounts(int Mesh, int Vertices, int Facets);
    static ScanCounts[] MeshCounts(IModelDoc2 model)
    {
        var scan = model.Extension.GetScanto3D() ?? throw new InvalidOperationException("未取得 IScanto3D。");
        int count = Convert.ToInt32(ReadMember(scan,"GetMeshCount"));
        Need(count is >= 0 and <= 4096, "无效网格数。");
        var mod = new ParameterModifier(3);
        mod[1] = mod[2] = true;
        // On 34.5.2 index 0 can report success with zero counts. Mesh numbering starts at 1.
        return Enumerable.Range(1,count).Select(index => {
            object[] args = [index,0,0];
            var ok = scan.GetType().InvokeMember("GetMeshDataCountAtIndex", BindingFlags.InvokeMethod,
                null, scan, args, [mod], CultureInfo.InvariantCulture, null);
            Need(ok is true && args[1] is > 0 && args[2] is > 0, $"网格 {index} 没有有效的点和面。");
            return new ScanCounts(index,(int)args[1],(int)args[2]);
        }).ToArray();
    }

    ScanMesh ReadNativeMesh(IModelDoc2 doc, int index)
    {
        var n = MeshCounts(doc).SingleOrDefault(x => x.Mesh == index)
            ?? throw new ArgumentException("mesh 必须是有效的网格编号，从 1 开始。");
        ScanMesh.Size(n.Vertices, n.Facets);
        var points = new ScanPoint[n.Vertices];
        var indices = new int[n.Facets*3];
        int bytes = checked(24*n.Vertices+12*n.Facets+65536);
        RunCompanion(false, bytes, writer => {
            writer.Write("scan");
            writer.Write(doc.GetTitle());
            writer.Write(doc.GetPathName() ?? "");
            writer.Write(index);
            writer.Write(n.Vertices);
            writer.Write(n.Facets);
        }, reader => {
            Need(reader.ReadInt32() == n.Vertices && reader.ReadInt32() == n.Facets, "桥接返回网格规模不符。");
            var coordinates = new double[n.Vertices*3];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(coordinates.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(indices.AsSpan()));
            for (int i = 0; i < points.Length; i++) points[i] = ScanPoint.At(coordinates,3*i)*1000;
        });
        Need(Same(App.ActiveDoc,doc), "读取时活动零件发生变化。");
        return new(points, indices);
    }

    object ImportScan(string action, string path, double scale, int? region)
    {
        path = Absolute(path);
        var raw = ScanFiles.Read(path,scale);
        var regions = raw.Regions();
        if (action == "file") return new { action, path, mmPerUnit = scale, input = raw.Inspect(),
            regions = regions.Select((ids,i) => new { region = i+1, geometry = raw.Region(ids).Inspect() }).ToArray() };
        int selected = region ?? (regions.Length == 1 ? 1 : 0);
        Need(selected >= 1 && selected <= regions.Length,
            $"网格包含 {regions.Length} 个独立区域。请先用 file 查看，并通过 region 从 1 开始逐一导入。");
        var mesh = raw.Region(regions[selected-1]);
        var input = mesh.Inspect();
        Need(input.DegenerateFacets == 0 && input.NonManifoldEdges == 0 && input.AreaMm2 > 0,
            "网格含有退化面或非流形边，请修复后再导入。");
        return WithCamGuard(() =>
        {
            var plugin = ScanPlugin(true);
            var prior = Items(App.GetDocuments());
            bool indexed = !path.EndsWith(".stl", StringComparison.OrdinalIgnoreCase);
            string file = Path.Combine(Path.GetTempPath(), $"sw-scan-{Guid.NewGuid():N}"+(indexed ? ".obj" : ".stl"));
            Exception? primaryError = null;
            try
            {
                if (indexed) ScanFiles.WriteObj(mesh,file);
                else ScanFiles.WriteStl(mesh,file);
                Dispatch(plugin, "OpenFile", file);
                var model = Required<IModelDoc2>(App.ActiveDoc, "ScanTo3D 导入");
                Need(model is IPartDoc && !prior.Any(x => Same(x, model)) && string.IsNullOrEmpty(model.GetPathName()),
                    "未生成新的 ScanTo3D 工作零件。");
                string id = Ref(model);
                ownedDocuments.Add(id);
                var counts = MeshCounts(model);
                Need(counts.Length == 1, $"未生成单一网格，请检查 {id}。");
                var native = ReadNativeMesh(model,1).Inspect();
                double deltaMm = input.BoxMm.Zip(native.BoxMm,(a,b) => Math.Abs(a-b)).Max();
                bool verified = input.Vertices == native.Vertices && input.Facets == native.Facets &&
                    input.BoundaryEdges == native.BoundaryEdges && input.NonManifoldEdges == native.NonManifoldEdges &&
                    native.DegenerateFacets == 0 && deltaMm <= 0.001 &&
                    Math.Abs(input.AreaMm2-native.AreaMm2) <= input.AreaMm2*1e-5;
                return new { action = "import", document = id, path, mmPerUnit = scale,
                    regions = regions.Length, region = selected, geometryOnly = true, saved = false, input, native, maxBoxDifferenceMm = deltaMm,
                    engine = "ScanTo3D", verified, revisionWarning = RevisionBaselineWarning() };
            }
            catch (Exception ex)
            {
                primaryError = ex;
                throw;
            }
            finally
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch (Exception delError)
                {
                    if (primaryError == null)
                        Console.Error.WriteLine($"[scan-to-3d] 清理临时文件 {file} 失败：{delError.Message}");
                    else
                        Console.Error.WriteLine($"[scan-to-3d] 导入失败后清理临时文件 {file} 亦失败：{delError.Message}");
                }
            }
        });
    }

    public object ScanTo3D(string action, string? document, string? path, double mmPerUnit, int? region, int mesh, int offset, int limit,
        string shape, string output, double[]? axis, int[]? facetIndices, double? toleranceMm, int? detail, bool confirm)
    {
        if (action == "file")
        {
            Need(!string.IsNullOrWhiteSpace(path) && document == null, "file 需要 path 且不能传 document。");
            return ImportScan(action, path!, mmPerUnit, region);
        }
        Need(SwCompatibility.BuildMajor == 34 && App.Visible && RunningCommandInfo() == null, "需要可见且空闲的 SOLIDWORKS 2026。");
        var revisionWarning = RevisionBaselineWarning();
        if (action == "load")
        {
            ScanPlugin(true);
            return new { action, loaded = true, revisionWarning };
        }
        if (action == "import")
        {
            Need(confirm && !string.IsNullOrWhiteSpace(path) && document == null, "需要 path，import 另需 confirm=true。");
            return ImportScan(action, path!, mmPerUnit, region);
        }
        var model = Document(document ?? "");
        Need(model is IPartDoc && model.SketchManager.ActiveSketch == null, "需激活零件并退出草图。");
        var plugin = ScanPlugin(false);
        if (action == "read") return new { action, document, meshes = MeshCounts(model), revisionWarning };
        Need(action is "mesh" or "fit" or "surface", "支持 load、import、read、mesh、fit、surface。");
        Need(offset >= 0 && limit is >= 1 and <= 1000, "offset >= 0，limit 为 1..1000。");
        if (action == "surface" || (action == "fit" && output != "report"))
            Need(confirm && !model.IsOpenedReadOnly(), "写入几何需要可写零件与 confirm=true。");
        var data = ReadNativeMesh(model,mesh);
        var summary = data.Inspect();
        if (action == "mesh")
        {
            var verticesMm = data.Points.Skip(offset).Take(limit).Select(p => p.Values()).ToArray();
            var facets = Enumerable.Range(0,data.FacetCount).Skip(offset).Take(limit)
                .Select(i => data.Indices[(i*3)..(i*3+3)]).ToArray();
            return new { action, document, mesh, summary, offset, verticesMm, facets, indexBase = 0, revisionWarning };
        }
        if (action == "surface") return SurfaceWizard(model,plugin,summary,detail);
        return FitScan(model,data.Subset(facetIndices),shape,output,axis,toleranceMm);
    }
}
