using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using System.Drawing;
using System.Drawing.Imaging;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    public object Fillet(string document, string[] edges, double radiusMm, string? name)
    {
        var d = Document(document); double r = Positive(radiusMm);
        Need(edges.Length > 0, "请指定圆角边。");
        foreach (var edge in edges) Required<IEdge>(Resolve(edge), "圆角边");
        Exception? primaryError = null;
        try
        {
            Select(document, edges, 1, false);
            var filletData = Required<ISimpleFilletFeatureData2>(
                d.FeatureManager.CreateDefinition((int)swFeatureNameID_e.swFmFillet), "圆角定义");
            Need(filletData.Initialize((int)swSimpleFilletType_e.swConstRadiusFillet), "初始化等半径圆角定义失败。");
            filletData.AsymmetricFillet = false;
            filletData.IsMultipleRadius = false;
            filletData.DefaultRadius = r;
            filletData.ConicTypeForCrossSectionProfile = (int)swFeatureFilletProfileType_e.swFeatureFilletCircular;
            filletData.OverflowType = (int)swFilletOverFlowType_e.swFilletOverFlowType_Default;
            filletData.PropagateToTangentFaces = true;
            var f = Required<IFeature>(d.FeatureManager.CreateFeature(filletData), "圆角");
            string? renameWarning = TryRenameFeature(f, name);
            d.ClearSelection2(true);
            return new { feature = Pack(f, document), name = f.Name, renameWarning, validation = Validate(document) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "圆角操作后清除选择失败");
        }
    }

    public object Chamfer(string document, string[] edges, double widthMm, double angleDeg, string? name)
    {
        var d = Document(document); double width = Positive(widthMm);
        Need(angleDeg > 0 && angleDeg < 90, "angleDeg 必须在 0 和 90 之间。"); Need(edges.Length > 0, "请指定倒角边。");
        foreach (var edge in edges) Required<IEdge>(Resolve(edge), "倒角边");
        Exception? primaryError = null;
        try
        {
            Select(document, edges, 0, false);
            var f = Required<IFeature>(d.FeatureManager.InsertFeatureChamfer(0, 1, width, angleDeg * Math.PI / 180, 0, 0, 0, 0), "倒角");
            string? renameWarning = TryRenameFeature(f, name);
            d.ClearSelection2(true);
            return new { feature = Pack(f, document), name = f.Name, renameWarning, validation = Validate(document) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "倒角操作后清除选择失败");
        }
    }

    public object Revolve(string document, string sketch, string axis, double angleDeg, bool cut, string? name)
    {
        var d = Document(document); Need(angleDeg > 0 && angleDeg <= 360, "angleDeg 范围 (0,360]。");
        Need(d.SketchManager.ActiveSketch == null, "请先结束草图。");
        Exception? primaryError = null;
        try
        {
            Select(document, [sketch], 0, false); Select(document, [axis], 4, true);
            var f = Required<IFeature>(d.FeatureManager.FeatureRevolve2(true, true, false, cut, false, false, 0, 0, angleDeg * Math.PI / 180, 0, false, false, 0, 0, 0, 0, 0, true, true, true), "旋转");
            string? renameWarning = TryRenameFeature(f, name);
            d.ClearSelection2(true);
            return new { feature = Pack(f, document), name = f.Name, renameWarning, validation = Validate(document) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => d.ClearSelection2(true), "旋转操作后清除选择失败");
        }
    }

    public object ComponentEntity(string document, string component, string sourceEntity)
    {
        Document(document, false, allowReferencedComponent: true); var c = Required<IComponent2>(Resolve(component), "组件");
        Need(owners[component] == document, "组件属于其他装配。");
        var source = Resolve(sourceEntity); var model = c.GetModelDoc2();
        Need(model != null, "组件未解析，先通过 API 解析轻化组件。");
        Need(owners[sourceEntity] == Ref(model!), "源实体不属于该组件的零件文档。");
        object? corresponding = source is IFeature
            ? c.GetCorresponding(source)
            : (c.GetCorrespondingEntity(source) ?? c.GetCorresponding(source));
        Need(corresponding != null, "无法映射实体到装配上下文；重建可能使旧面/边/特征句柄失效。请从事先保存的持久引用重新解析源实体，再映射到组件。");
        return new { entity = Pack(corresponding, document) };
    }

    public (object Metadata, byte[] Png) Capture(string document, string path, int view, int width, int height)
    {
        var d = Document(document); path = Absolute(path);
        Need(Path.GetExtension(path).Equals(".bmp", StringComparison.OrdinalIgnoreCase), "path 必须以 .bmp 结尾。");
        Need(!File.Exists(path), "视图文件已存在；请指定新路径。");
        Need(Directory.Exists(Path.GetDirectoryName(path)), "输出目录不存在。");
        Need(view is >= 1 and <= 7 && width is >= 256 and <= 2048 && height is >= 256 and <= 2048, "view=1..7，宽高=256..2048。");
        bool isDrawing = d.GetType() == (int)swDocumentTypes_e.swDocDRAWING;
        if (!isDrawing)
        {
            d.ClearSelection2(true);
            d.ShowNamedView2("", view);
        }
        d.ViewZoomtofit2();
        d.GraphicsRedraw2();
        bool saved = d.SaveBMP(path, width, height);
        var fileInfo = File.Exists(path) ? new FileInfo(path) : null;
        if (!saved || fileInfo == null || fileInfo.Length <= 0)
        {
            if (fileInfo is { Exists: true, Length: 0 })
                try { File.Delete(path); } catch { }
            throw new InvalidOperationException("视图输出失败或导出 BMP 文件为空，请确认 SW 图形窗口可用。");
        }
        using var bitmap = new Bitmap(path); using var stream = new MemoryStream(); bitmap.Save(stream, ImageFormat.Png);
        return (new { path, width = bitmap.Width, height = bitmap.Height, view }, stream.ToArray());
    }
}
