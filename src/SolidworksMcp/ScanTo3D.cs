using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
        var file = Path.Combine(SwCompatibility.InstallDir, "ScanTo3D", "Addin", "swngre.dll");
        Need(File.Exists(file), "本机未安装 ScanTo3D。");
        int code = LoadOptionalAddIn(ScanId, file);
        return App.GetAddInObject(ScanId) ?? throw new InvalidOperationException($"未取得 ScanTo3D 回调，加载返回 {code}。");
    }

    static object ReadRevengWizardStatus(object plugin)
    {
        object Query(string method)
        {
            try
            {
                int code = Convert.ToInt32(ReadMember(plugin, method));
                return new { code, available = code == 1 };
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or TargetInvocationException)
            {
                return new { code = (int?)null, available = false, error = ex.GetBaseException().Message };
            }
        }
        return new
        {
            surfaceWizard = Query("SurfaceWizardUpdate"),
            meshPrepWizard = Query("MeshPrepWizardUpdate"),
            curveWizard = Query("CurveWizardUpdate"),
            deviationAnalysis = Query("DeviationAnalysisUpdate")
        };
    }

    object ExportScanMesh(IModelDoc2 model, string? document, string? path, bool confirm, string? revisionWarning)
    {
        Need(confirm && !string.IsNullOrWhiteSpace(path), "export 需要 path 与 confirm=true。");
        string targetPath = Absolute(path!);
        string ext = Path.GetExtension(targetPath).ToLowerInvariant();
        Need(ext is ".stl" or ".obj" or ".xyz" or ".wrl" or ".3ds",
            "ScanTo3D export 仅支持 .stl/.obj/.xyz/.wrl/.3ds 文件扩展名。");
        Need(!File.Exists(targetPath) && !Directory.Exists(targetPath),
            "目标文件已存在，ScanTo3D export 拒绝覆盖已有文件。");
        string? parentDir = Path.GetDirectoryName(targetPath);
        Need(!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir),
            "导出目标目录不存在，请先创建目录。");

        var meshes = MeshCounts(model);
        Need(meshes.Length > 0, "当前零件不含可导出的 ScanTo3D 网格。");

        int vertices = meshes.Sum(m => m.Vertices), facets = meshes.Sum(m => m.Facets);
        ScanMesh.Size(vertices, facets);
        var points = new ScanPoint[vertices];
        var indices = new int[3 * facets];
        int offset = 0, next = 0;
        int stamp = model.GetUpdateStamp();
        foreach (var item in meshes)
        {
            var data = ReadNativeMesh(model, item.Mesh);
            Need(data.Points.Length == item.Vertices && data.FacetCount == item.Facets &&
                data.Indices.All(i => i >= 0 && i < item.Vertices), "网格数量或索引发生变化。");
            data.Points.CopyTo(points, offset);
            foreach (int index in data.Indices) indices[next++] = offset + index;
            offset += item.Vertices;
        }
        Need(stamp == model.GetUpdateStamp(), "读取期间模型已变化。");
        ScanFiles.Export(new ScanMesh(points, indices), targetPath);
        using var stream = File.OpenRead(targetPath);
        string sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return new
        {
            action = "export",
            document,
            path = targetPath,
            format = ext.TrimStart('.'),
            engine = "scanto3d_mesh",
            unit = ext == ".wrl" ? "m" : "mm",
            vertices,
            facets = ext == ".xyz" ? 0 : facets,
            meshes = meshes.Length,
            bytes = stream.Length,
            sha256,
            revisionWarning
        };
    }

    sealed record ScanCounts(int Mesh, int Vertices, int Facets);
    static ScanCounts[] MeshCounts(IModelDoc2 model)
    {
        var scan = model.Extension.GetScanto3D() ?? throw new InvalidOperationException("未取得 IScanto3D。");
        int count = Convert.ToInt32(ReadMember(scan, "GetMeshCount"));
        Need(count is >= 0 and <= 4096, "无效网格数。");
        var mod = new ParameterModifier(3);
        mod[1] = mod[2] = true;
        // On 34.5.2 index 0 can report success with zero counts. Mesh numbering starts at 1.
        return Enumerable.Range(1, count).Select(index =>
        {
            object[] args = [index, 0, 0];
            var ok = scan.GetType().InvokeMember("GetMeshDataCountAtIndex", BindingFlags.InvokeMethod,
                null, scan, args, [mod], CultureInfo.InvariantCulture, null);
            Need(ok is true && args[1] is > 0 && args[2] is > 0, $"网格 {index} 没有有效的点和面。");
            return new ScanCounts(index, (int)args[1], (int)args[2]);
        }).ToArray();
    }

    ScanMesh ReadNativeMesh(IModelDoc2 doc, int index)
    {
        var n = MeshCounts(doc).SingleOrDefault(x => x.Mesh == index)
            ?? throw new ArgumentException("mesh 必须是有效的网格编号，从 1 开始。");
        ScanMesh.Size(n.Vertices, n.Facets);
        var points = new ScanPoint[n.Vertices];
        var indices = new int[n.Facets * 3];
        int bytes = checked(24 * n.Vertices + 12 * n.Facets + 65536);
        if (HasUnifiedBridgeDll())
        {
            InvokeBridgeBinary("scan_mesh", bytes, writer =>
            {
                writer.Write(doc.GetTitle());
                writer.Write(doc.GetPathName() ?? "");
                writer.Write(index);
                writer.Write(n.Vertices);
                writer.Write(n.Facets);
            }, reader =>
            {
                Need(reader.ReadInt32() == n.Vertices && reader.ReadInt32() == n.Facets, "桥接返回网格规模不符。");
                var coordinates = new double[n.Vertices * 3];
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(coordinates.AsSpan()));
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(indices.AsSpan()));
                for (int i = 0; i < points.Length; i++) points[i] = ScanPoint.At(coordinates, 3 * i) * 1000;
            });
        }
        else
        {
            RunCompanion(false, bytes, writer =>
            {
                writer.Write("scan");
                writer.Write(doc.GetTitle());
                writer.Write(doc.GetPathName() ?? "");
                writer.Write(index);
                writer.Write(n.Vertices);
                writer.Write(n.Facets);
            }, reader =>
            {
                Need(reader.ReadInt32() == n.Vertices && reader.ReadInt32() == n.Facets, "桥接返回网格规模不符。");
                var coordinates = new double[n.Vertices * 3];
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(coordinates.AsSpan()));
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(indices.AsSpan()));
                for (int i = 0; i < points.Length; i++) points[i] = ScanPoint.At(coordinates, 3 * i) * 1000;
            });
        }
        Need(Same(App.ActiveDoc, doc), "读取时活动零件发生变化。");
        return new(points, indices);
    }

    object ImportScan(string action, string path, double scale, int? region)
    {
        path = Absolute(path);
        var raw = ScanFiles.Read(path, scale);
        var regions = raw.Regions();
        if (action == "file") return new
        {
            action,
            path,
            mmPerUnit = scale,
            input = raw.Inspect(),
            regions = regions.Select((ids, i) => new { region = i + 1, geometry = raw.Region(ids).Inspect() }).ToArray()
        };
        int selected = region ?? (regions.Length == 1 ? 1 : 0);
        Need(selected >= 1 && selected <= regions.Length,
            $"网格包含 {regions.Length} 个独立区域。请先用 file 查看，并通过 region 从 1 开始逐一导入。");
        var mesh = raw.Region(regions[selected - 1]);
        var input = mesh.Inspect();
        Need(input.DegenerateFacets == 0 && input.NonManifoldEdges == 0 && input.AreaMm2 > 0,
            "网格含有退化面或非流形边，请修复后再导入。");
        VerifyCurrentSession();
        return WithCamGuard(() =>
        {
            var plugin = ScanPlugin(true);
            var prior = Items(App.GetDocuments());
            bool indexed = !path.EndsWith(".stl", StringComparison.OrdinalIgnoreCase);
            string file = Path.Combine(Path.GetTempPath(), $"sw-scan-{Guid.NewGuid():N}" + (indexed ? ".obj" : ".stl"));
            Exception? primaryError = null;
            try
            {
                if (indexed) ScanFiles.WriteObj(mesh, file);
                else ScanFiles.WriteStl(mesh, file);
                Dispatch(plugin, "OpenFile", file);
                var model = Required<IModelDoc2>(App.ActiveDoc, "ScanTo3D 导入");
                Need(model is IPartDoc && !prior.Any(x => Same(x, model)) && string.IsNullOrEmpty(model.GetPathName()),
                    "未生成新的 ScanTo3D 工作零件。");
                RequireVisibleDocument(model);
                string id = Ref(model);
                ownedDocuments.Add(id);
                var counts = MeshCounts(model);
                Need(counts.Length == 1, $"未生成单一网格，请检查 {id}。");
                var native = ReadNativeMesh(model, 1).Inspect();
                double deltaMm = input.BoxMm.Zip(native.BoxMm, (a, b) => Math.Abs(a - b)).Max();
                bool verified = input.Vertices == native.Vertices && input.Facets == native.Facets &&
                    input.BoundaryEdges == native.BoundaryEdges && input.NonManifoldEdges == native.NonManifoldEdges &&
                    native.DegenerateFacets == 0 && deltaMm <= 0.001 &&
                    Math.Abs(input.AreaMm2 - native.AreaMm2) <= input.AreaMm2 * 1e-5;
                return new
                {
                    action = "import",
                    document = id,
                    path,
                    mmPerUnit = scale,
                    regions = regions.Length,
                    region = selected,
                    geometryOnly = true,
                    saved = false,
                    input,
                    native,
                    maxBoxDifferenceMm = deltaMm,
                    engine = "ScanTo3D",
                    verified,
                    revisionWarning = RevisionBaselineWarning()
                };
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
        Need(action is "file" or "load" or "import" or "read" or "export" or "mesh" or "fit" or "surface", "不支持的 ScanTo3D 动作。");
        if (action == "surface")
        {
            Need((output is "report" or "surface") && detail == null && path == null && region == null && shape == "plane",
                "surface 自动拟合双三次曲面，output=report/surface。请勿指定向导 detail、文件、region 或其他 shape。");
            Need(toleranceMm == null || toleranceMm is > 0 && double.IsFinite(toleranceMm.Value), "toleranceMm 必须是有限正数。");
            Need(output == "report" || confirm && toleranceMm.HasValue, "写入曲面需要 confirm=true 和 toleranceMm。");
        }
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
        if (action == "read")
            return new { action, document, meshes = MeshCounts(model), wizards = ReadRevengWizardStatus(plugin), revisionWarning };
        if (action == "export")
            return ExportScanMesh(model, document, path, confirm, revisionWarning);
        Need(offset >= 0 && limit is >= 1 and <= 1000, "offset >= 0，limit 为 1..1000。");
        if ((action is "fit" or "surface") && output != "report")
            Need(confirm && !model.IsOpenedReadOnly(), "写入几何需要可写零件与 confirm=true。");
        var data = ReadNativeMesh(model, mesh);
        if (action == "surface") return ScanSurface(model, data.Subset(facetIndices), output, axis, toleranceMm);
        var summary = data.Inspect();
        if (action == "mesh")
        {
            var verticesMm = data.Points.Skip(offset).Take(limit).Select(p => p.Values()).ToArray();
            var facets = Enumerable.Range(0, data.FacetCount).Skip(offset).Take(limit)
                .Select(i => data.Indices[(i * 3)..(i * 3 + 3)]).ToArray();
            return new { action, document, mesh, summary, offset, verticesMm, facets, indexBase = 0, revisionWarning };
        }
        return FitScan(model, data.Subset(facetIndices), shape, output, axis, toleranceMm);
    }
}
