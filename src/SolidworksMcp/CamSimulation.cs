using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // ICWDoc3 is dual. On CAM 2026 the base IDispatch does not reliably return
    // the two counts. Slot 18 after IDispatch in camworks.tlb has two LONG* outputs.
    // Verified aligned with SOLIDWORKS 2026 SP5.2 (34.5.2) camworks.tlb vtable layout;
    // do NOT reorder or alter _VtblGap1_18().
    [ComImport, Guid("EF023226-D383-42DA-84FC-FC9243897FA7"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface ICWDoc3
    {
        void _VtblGap1_18();
        void RunSimulationSilent([MarshalAs(UnmanagedType.VariantBool)] bool difference,
            [MarshalAs(UnmanagedType.VariantBool)] bool stl, [MarshalAs(UnmanagedType.VariantBool)] bool images,
            [In, Out] ref int gouges, [In, Out] ref int undercuts);
    }

    sealed record CamDifference(int Gouges, int Undercuts, bool ComparedToPart = true);
    const string SimulationScope = "原生毛坯与设计件差异仿真。undercuts 是未切区域数。未验证机床碰撞、行程或控制器兼容性，禁止直接上机。";

    static CamDifference CamCompare(object active, bool outputMesh)
    {
        int gouges = -1, undercuts = -1;
        Required<ICWDoc3>(active, "CAM ICWDoc3").RunSimulationSilent(true, outputMesh, false, ref gouges, ref undercuts);
        Need(gouges >= 0 && undercuts >= 0, "未得到有效的原生过切、未切计数。");
        return new(gouges, undercuts);
    }

    static bool CamLocal(string path) => Path.GetPathRoot(path)?.Length == 3 &&
        new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed;

    static string CamFolder(string? output)
    {
        var folder = Absolute(output ?? throw new ArgumentException("需要全新的 outputDirectory。"));
        Need(CamLocal(folder) && !Path.Exists(folder), "仅可输出到本地固定磁盘上的全新目录。");
        return folder;
    }

    static object CamSimulate(string document, IModelDoc2 part, object active, string? output)
    {
        string? folder = null, source = null;
        if (output != null)
        {
            folder = CamFolder(output);
            // CAM's boolean STL flag always emits a sibling of the active part.
            var model = part.GetPathName();
            Need(!string.IsNullOrWhiteSpace(model) && Path.IsPathFullyQualified(model) && File.Exists(model) &&
                CamLocal(model) && Path.GetExtension(model).Equals(".sldprt", StringComparison.OrdinalIgnoreCase),
                "输出仿真网格需要已保存到本地固定磁盘的 SLDPRT。");
            source = Path.ChangeExtension(model, ".stl");
            Need(!Path.Exists(source) && !folder.Equals(source, StringComparison.OrdinalIgnoreCase),
                "CAM 在零件旁输出同名 STL，该路径已经占用。省略 outputDirectory 可只做差异仿真。");
        }
        bool sourceMoved = false;
        bool createdFolder = false;
        var since = DateTime.UtcNow.AddSeconds(-2);
        try
        {
            var difference = CamCompare(active, source != null);
            object? machined = null;
            if (source != null)
            {
                var file = new FileInfo(source);
                Need(file.Exists && file.Length > 84 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    file.LastWriteTimeUtc >= since, "未找到当前仿真生成的毛坯网格。请检查零件所在目录。");
                var mesh = ScanFiles.Read(source, 1).Inspect();
                var bodies = Items(((IPartDoc)part).GetBodies2(0, false)).Cast<IBody2>().ToArray();
                var designVolumeMm3 = bodies.Sum(b => MeasureBody(b).VolumeMm3);
                Need(!Path.Exists(folder), "输出目录已被占用。");
                Directory.CreateDirectory(folder!);
                createdFolder = true;
                var path = Path.Combine(folder!, "machined.stl");
                File.Move(source, path, false);
                sourceMoved = true;
                using var stream = File.OpenRead(path);
                machined = new { path, bytes = stream.Length, sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(),
                    mesh, designVolumeMm3, volumeDeltaMm3 = mesh.EnclosedVolumeMm3 - designVolumeMm3,
                    note = "体积差来自离散 STL 和全部设计实体的体积和，不等同于原生差异计数。" };
            }
            return new { action = "simulate", document, difference, machined, scope = SimulationScope };
        }
        catch
        {
            // Only remove the sibling STL if this run confirmed it did not exist beforehand and did not move it.
            if (!sourceMoved && source != null && File.Exists(source))
            {
                try
                {
                    var info = new FileInfo(source);
                    if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        File.Delete(source);
                }
                catch { }
            }
            if (createdFolder && folder != null && Directory.Exists(folder))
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
    }
}
