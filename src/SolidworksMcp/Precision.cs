using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // 对曲线裁剪的周期面做等几何分割，让 SW 的积分/曲线拟合在较小区间上收敛。
    // 不使用模型尺寸、解析预期、经验偏移或外部 CAD 内核修改返回值。
    const double VolumeDeltaMm3 = 1e-6;
    static readonly int[] RefinementLevels = [128, 256, 512, 1024, 2048];
    sealed record RefinementStep(int Divisions, int Faces, double VolumeMm3, double? ChangeMm3);
    sealed record RefinementInfo(bool Applied, bool Converged, int Divisions, double TargetChangeMm3,
        double? LastChangeMm3, int OriginalFaces, RefinementStep[] Steps);
    sealed record RefinedBody(IBody2 Body, RefinementInfo Info);

    static bool NeedsRefinement(IBody2 body) => Items(body.GetEdges()).Cast<IEdge>()
        .Any(e => ((ICurve)e.GetCurve()).Identity() is not (3001 or 3002 or 3003));

    static void ReleaseCopy(IBody2 original, IBody2? copy)
    {
        if (copy != null && !Same(original, copy) && Marshal.IsComObject(copy)) Marshal.ReleaseComObject(copy);
    }

    static RefinedBody RefineBody(IBody2 original, double targetChangeMm3)
    {
        var steps = new List<RefinementStep>(); IBody2? current = null;
        int originalFaces = original.GetFaceCount(); double? previous = null;
        try
        {
            foreach (int divisions in RefinementLevels)
            {
                var next = Required<IBody2>(original.GetProcessedBody2(2 * Math.PI / divisions, 2 * Math.PI / divisions), "周期面临时分割");
                if (current != null && !Same(current, next)) ReleaseCopy(original, current);
                current = next;
                int faces = current.GetFaceCount();
                Need(faces <= 20000, "精度细分超过 20000 个面；请拆分检查范围或使用 precise=false 读取原始估计。");
                var mass = current.GetMassProperties(1) as double[];
                Need(mass is { Length: >= 4 } && double.IsFinite(mass[3]) && mass[3] > 0, "临时实体体积无效。");
                double volume = mass![3] * 1e9;
                double? change = previous.HasValue ? Math.Abs(volume - previous.Value) : null;
                steps.Add(new(divisions, faces, volume, change));
                // 至少三个级别，防止低细分级别未改变拓扑而出现假收敛。
                if (divisions >= 512 && change <= targetChangeMm3 && faces > originalFaces)
                    return new(current, new(true, true, divisions, targetChangeMm3, change, originalFaces, steps.ToArray()));
                previous = volume;
            }
            return new(current!, new(true, false, RefinementLevels[^1], targetChangeMm3,
                steps[^1].ChangeMm3, originalFaces, steps.ToArray()));
        }
        catch { ReleaseCopy(original, current); throw; }
    }

    (double Volume, bool Converged, double? MaxChangeMm3, object Report) RefinedVolume(IBody2[] bodies)
    {
        var reports = new List<RefinementInfo>(); double total = 0;
        foreach (var body in bodies)
        {
            if (!NeedsRefinement(body)) { total += ((double[])body.GetMassProperties(1))[3] * 1e9; continue; }
            var refined = RefineBody(body, VolumeDeltaMm3 / bodies.Length);
            try { total += refined.Info.Steps[^1].VolumeMm3; reports.Add(refined.Info); }
            finally { ReleaseCopy(body, refined.Body); }
        }
        bool converged = reports.All(r => r.Converged);
        double? maxChangeMm3 = reports.Select(r => r.Steps[^1].ChangeMm3).Max();
        return (total, converged, maxChangeMm3, new { method = "periodic_face_subdivision", converged, maxChangeMm3,
            targetChangeMm3 = VolumeDeltaMm3, bodies = reports,
            note = "收敛变化量是数值诊断，不是任意形状的严格误差上界；高精度交付仍需独立几何验算。原始实体未被分割。" });
    }

    object SaveRefinedStep(IModelDoc2 source, IBody2[] bodies, string path)
    {
        IModelDoc2? temporary = null;
        var copies = new List<(IBody2 Original, IBody2 Copy)>();
        var tempFeatures = new List<object>();
        var tempBodies = new List<object>();
        var reports = new List<RefinementInfo>();
        string title = source.GetTitle(); bool dirty = source.GetSaveFlag();
        int errors = 0, warnings = 0;
        Exception? primaryError = null;
        try
        {
            foreach (var body in bodies)
            {
                if (NeedsRefinement(body))
                {
                    var refined = RefineBody(body, VolumeDeltaMm3 / bodies.Length);
                    copies.Add((body, refined.Body)); reports.Add(refined.Info);
                    Need(refined.Info.Converged, "STEP 精度预处理未收敛；未导出。请检查 volumeRefinement 诊断。");
                }
                else copies.Add((body, Required<IBody2>(body.Copy2(true), "复制导出实体")));
            }
            string template = App.GetDocumentTemplate(1, "", 0, 0, 0);
            Need(!string.IsNullOrEmpty(template) && File.Exists(template), "精细 STEP 导出需要有效零件模板。");
            VerifyCurrentSession();
            temporary = Required<IModelDoc2>(App.NewDocument(template, 0, 0, 0), "临时导出文档");
            RequireVisibleDocument(temporary);
            foreach (var pair in copies)
                tempFeatures.Add(Required<IFeature>(((IPartDoc)temporary).CreateFeatureFromBody3(pair.Copy, false, 0), "插入临时导出实体"));
            var exportedBodies = Items(((IPartDoc)temporary).GetBodies2(0, true));
            tempBodies.AddRange(exportedBodies);
            Need(exportedBodies.Length == bodies.Length, "临时导出实体数量不一致。");
            temporary.ClearSelection2(true);
            bool ok = temporary.Extension.SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            Need(ok && errors == 0 && File.Exists(path) && new FileInfo(path).Length > 0,
                $"精细 STEP 导出失败：ok={ok}, errors={errors}, warnings={warnings}。");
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
                foreach (var b in tempBodies.Distinct(ReferenceEqualityComparer.Instance)) SafeReleaseCom(b);
                foreach (var f in tempFeatures.Distinct(ReferenceEqualityComparer.Instance)) SafeReleaseCom(f);
                RunCleanup(primaryError, () =>
                {
                    VerifyCurrentSession(temporary);
                    if (temporary != null)
                    {
                        string tempTitle = temporary.GetTitle();
                        App.CloseDoc(tempTitle);
                    }
                    int error = 0;
                    App.ActivateDoc3(title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
                }, "精细 STEP 导出后关闭临时文档/恢复源文档失败");
            }
            finally
            {
                SafeReleaseCom(temporary);
                foreach (var pair in copies) ReleaseCopy(pair.Original, pair.Copy);
            }
        }
        return new { path, bytes = new FileInfo(path).Length, errors, warnings,
            precision = new { applied = true, method = "periodic_face_subdivision", sourceBodies = bodies.Length,
                bodies = reports, sourceSaveFlagUnchanged = source.GetSaveFlag() == dirty,
                note = "临时副本细分后导出实体几何；源特征、草图与实体保持。此通道不承诺保留 PMI/配置/材料元数据。" },
            document = DocInfo(source) };
    }
}
