using System.Globalization;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    internal sealed record ToolboxArgs(string? Standard, string? Query, int Offset, int Limit, string? Item,
        string? Size, double? LengthMm, string Display, string[]? Choices, string? Path, string? Document,
        string? Part, string? Component, string? Hole, string? Seat, bool Confirm, string MountMode, string? Shaft);

    internal object Toolbox(string action, ToolboxArgs args)
    {
        if (action is "holes" or "mount") return ToolboxAssembly(action, args);
        using var catalog = new ToolboxCatalog(CurrentRevision ?? throw new InvalidOperationException("请先连接 SOLIDWORKS。"));
        if (action == "search") return catalog.Search(args.Standard, args.Query, args.Offset, args.Limit);
        var item = catalog.Find(args.Item);
        if (action == "options") return catalog.Options(item, args.Size);
        Need(action is "resolve" or "configure", "未知 Toolbox 操作。");
        var plan = catalog.Resolve(item, args.Size, args.LengthMm, args.Display, args.Choices);
        if (action == "resolve") return plan;
        Need(args.Confirm, "configure 需要 confirm=true。");
        var path = Absolute(args.Path ?? throw new ArgumentException("请提供新的零件路径 path。"));
        var root = Path.TrimEndingDirectorySeparator(catalog.Root) + Path.DirectorySeparatorChar;
        Need(path.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) && !Path.Exists(path) &&
            !path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.GetDirectoryName(path)) &&
            !Items(App.GetDocuments()).OfType<IModelDoc2>().Any(d => Path.GetFileName(d.GetPathName())
                 .Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)), "请在库外现有目录指定独立的新 .sldprt 文件。");
        return ConfigureToolbox(plan, path);
    }

    object ConfigureToolbox(ToolboxCatalog.Plan plan, string path)
    {
        // Avoid opening the shared master for editing. Only expose the user-selected output
        // after feature states, exact dimensions and all solid bodies have been checked.
        var local = Path.Combine(Path.GetTempPath(), $"SWToolbox_{Guid.NewGuid():N}.sldprt");
        string? handle = null;
        bool copied = false;
        Exception? primaryError = null;
        try
        {
            File.Copy(plan.Source, local);
            copied = true;
            File.SetAttributes(local, FileAttributes.Normal);
            OpenDocument(local, false);
            var doc = Required<IModelDoc2>(App.ActiveDoc, "Toolbox 模板");
            Need(doc is IPartDoc && string.Equals(doc.GetPathName(), local, StringComparison.OrdinalIgnoreCase) &&
                !doc.IsOpenedReadOnly(), "未打开独立的临时标准件。");
            handle = Ref(doc);
            var part = (IPartDoc)doc;
            doc.Extension.ToolboxPartType = 2; // swToolboxCopiedPart
            var len = plan.LengthMm?.ToString("G", CultureInfo.InvariantCulture);
            var cfg = Regex.Replace($"{plan.Item.Id}_{plan.Size}_{len}_{plan.Display}".TrimEnd('_'), @"[^\w.-]", "_");
            var added = doc.ConfigurationManager.AddConfiguration2(cfg, plan.Item.Title, "", 0, "", plan.Item.Title, false);
            Need(added != null && doc.ConfigurationManager.ActiveConfiguration.Name == cfg &&
                doc.Extension.ToolboxPartType == 2, "无法创建独立 Toolbox 配置。");

            IDimension Get(string name) => Required<IDimension>(doc.Parameter(name), "标准件尺寸 " + name);
            static double Target(IDimension dim, double value) => dim.GetType() switch
            {
                0 => Mm(value), 1 => value * Math.PI / 180, 2 when Math.Abs(value - Math.Round(value)) < 1e-9 => value,
                _ => throw new NotSupportedException("此模板包含尚不支持的尺寸类型。")
            };
            foreach (var entry in plan.Dimensions)
            {
                var dim = Get(entry.Name);
                double target = Target(dim, entry.Value);
                if (Math.Abs(dim.SystemValue - target) <= 1e-10) continue;
                int status = dim.SetSystemValue3(target, 1, null);
                Need(status == 0, $"{entry.Name} 未接受规格值，返回 {status}。");
            }
            void Apply(string[] names, bool suppress)
            {
                foreach (var name in names)
                {
                    var feature = Required<IFeature>(part.FeatureByName(name), "标准件特征 " + name);
                    if (IsFeatureSuppressed(feature) != suppress)
                        Need(feature.SetSuppression2(suppress ? 0 : 1, 1, null), $"无法切换 {name}。");
                }
            }
            Apply(plan.Suppress, true);
            Apply(plan.Enable, false);
            Need(doc.ForceRebuild3(false), "标准件重建失败。");
            var problems = Features(doc).Where(f => f.GetErrorCode2(out bool warning) != 0 && !warning).Select(f => f.Name).ToArray();
            Need(problems.Length == 0, "模板特征有错误。" + string.Join(", ", problems));
            foreach (var name in plan.Suppress.Concat(plan.Enable))
                Need(IsFeatureSuppressed((IFeature)part.FeatureByName(name)) == plan.Suppress.Contains(name),
                    $"特征状态未保持 {name}。");
            var actual = plan.Dimensions.Select(entry =>
            {
                var dim = Get(entry.Name);
                double target = Target(dim, entry.Value), measured = dim.SystemValue;
                Need(Math.Abs(measured - target) < 1e-8, $"重建时 {entry.Name} 被覆盖。");
                return new { entry.Name,
                    value = dim.GetType() switch { 0 => measured*1000, 1 => measured*180/Math.PI, _ => measured },
                    unit = dim.GetType() switch { 0 => "mm", 1 => "deg", _ => "count" } };
            }).ToArray();
            var bodies = Items(part.GetBodies2(0, false)).OfType<IBody2>().Select(MeasureBody).ToArray();
            Need(bodies.Length > 0, "标准件没有有效实体。");
            var box = Enumerable.Range(0,6).Select(i => i < 3 ? bodies.Min(b => b.BoxMm[i])
                : bodies.Max(b => b.BoxMm[i])).ToArray();
            var saved = Save(handle, path, false);
            Need(doc.Extension.ToolboxPartType == 2 && doc.ConfigurationManager.ActiveConfiguration.Name == cfg &&
                string.Equals(path, doc.GetPathName(), StringComparison.OrdinalIgnoreCase), "保存后零件路径或配置未保持。");
            return new { document = handle, configuration = cfg, toolboxPartType = 2, boxMm = box, actual, plan, saved,
                solidCount = bodies.Length, totalBodyVolumeMm3 = bodies.Sum(b => b.VolumeMm3) };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            try
            {
                if (handle != null && objects.ContainsKey(handle) && Resolve(handle) is IModelDoc2 m &&
                    local.Equals(m.GetPathName(), StringComparison.OrdinalIgnoreCase))
                    Close(handle, true);
            }
            catch (Exception closeError)
            {
                var agg = new AggregateException($"Toolbox 配置失败，且关闭临时标准件失败：{closeError.Message}", ex, closeError);
                primaryError = agg;
                throw agg;
            }
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () =>
            {
                if (copied && File.Exists(local) && App.GetOpenDocumentByName(local) == null)
                    File.Delete(local);
            }, "Toolbox 清理临时文件失败");
        }
    }
}
