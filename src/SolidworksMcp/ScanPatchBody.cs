using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    object ScanSurface(IModelDoc2 doc, ScanMesh data, string output, double[]? axis, double? toleranceMm)
    {
        if (data.FacetCount > ScanPatch.MaxFacets)
            throw new ArgumentException("surface 最多支持 100000 个三角面，请用 facetIndices 限定区域。");
        string document = Ref(doc);
        var summary = data.Inspect();
        var fit = ScanPatch.Fit(data, summary, axis, toleranceMm);
        const string engine = "scan_bicubic_bspline";
        var revisionWarning = RevisionBaselineWarning();
        if (output == "report")
            return new { action = "surface", engine, document, output, fit, summary, revisionWarning };
        Need(fit.MeshErrorBoundMm <= toleranceMm,
            $"全网格拟合误差上界为 {fit.MeshErrorBoundMm:G8} mm，超过 toleranceMm，未写入。");

        // SW packs the two orders, counts (v before u), periodic flags and
        // vertex dimension in four doubles. U runs fastest in the point array.
        int[] values = [4,4,fit.VCount,fit.UCount,0,0,3,0];
        var props = new double[4];
        Buffer.BlockCopy(values, 0, props, 0, 32);
        var modeler = (IModeler)App.GetModeler();
        var points = fit.ControlsMm.SelectMany(p => (p/1000).Values()).ToArray();
        var surface = Required<ISurface>(modeler.CreateBsplineSurface(props,ScanPatch.Knots(fit.UBreaks),ScanPatch.Knots(fit.VBreaks),points), "构造双三次曲面");
        var sheet = Required<IBody2>(modeler.CreateSheetFromSurface(surface, new double[] {0,1,0,1}), "裁剪双三次曲面");
        int samples = Math.Min(data.Points.Length, 96);
        double ReadBack(IFace2 face)
        {
            double max = 0;
            for (int i = 0; i < samples; i++)
            {
                var p = data.Points[i*(data.Points.Length-1)/(samples-1)];
                var nearest = face.GetClosestPointOn(Mm(p.X),Mm(p.Y),Mm(p.Z)) as double[];
                if (nearest is not { Length: >= 3 }) throw new InvalidOperationException("无法读回曲面最近点。");
                double d = (ScanPoint.At(nearest)*1000-p).Norm();
                Need(double.IsFinite(d), "最近点距离无效。");
                max = Math.Max(max,d);
            }
            return max;
        }
        Need(sheet.GetType() == 1 && sheet.GetFaceCount() == 1, "未获得单面曲面体。");
        var tempFace = Required<IFace2>(sheet.GetFirstFace(), "临时曲面");
        Need(ReadBack(tempFace) <= toleranceMm, "临时曲面的原生采样超差，未写入。");
        Need(Same(doc,App.ActiveDoc) && !doc.IsOpenedReadOnly(), "活动文档已变化或只读。");
        var part = (IPartDoc)doc;
        int count = Items(part.GetBodies2(1,false)).Length;
        doc.ClearSelection2(true);
        var feature = Required<IFeature>(part.CreateFeatureFromBody3(sheet,false,0), "插入双三次曲面");
        try
        {
            bool rebuild = doc.ForceRebuild3(false);
            int error = feature.GetErrorCode2(out bool warning);
            Need(rebuild && error == 0 && Items(part.GetBodies2(1,false)).Length == count+1,
                $"重建或曲面体数量核验失败，错误 {error}。");
            var face = Items(feature.GetFaces()).OfType<IFace2>().Single();
            var body = Required<IBody2>(face.GetBody(), "读回曲面体");
            double maxNativeDistanceMm = ReadBack(face);
            double areaMm2 = face.GetArea()*1e6;
            Need(body.GetType() == 1 && body.GetFaceCount() == 1 && maxNativeDistanceMm <= toleranceMm &&
                double.IsFinite(areaMm2) && areaMm2 > 0, "新曲面的类型、面积或原生采样不合格。");
            return new { action = "surface", engine, document, output, fit, summary, feature = feature.Name,
                featureHandle = Ref(feature,document), body = Ref(body,document), face = Ref(face,document),
                boxMm = ExactBox(body), areaMm2, samples, maxNativeDistanceMm, toleranceMm, rebuild, error, warning,
                saved = false, verified = true, revisionWarning };
        }
        catch (Exception failure)
        {
            // Remove only the feature just created. Never undo a user's last edit.
            try
            {
                Need(Same(doc,App.ActiveDoc) && feature.Select2(false,0) && doc.Extension.DeleteSelection2(0) &&
                    doc.ForceRebuild3(false) && Items(part.GetBodies2(1,false)).Length == count, "曲面清理未确认。");
            }
            catch (Exception rollback)
            {
                throw new InvalidOperationException($"曲面验收失败，自动清理未确认，请检查文档。{failure.Message} {rollback.Message}", failure);
            }
            throw new InvalidOperationException($"曲面验收失败，已删除本次新建的曲面。{failure.Message}", failure);
        }
    }
}
