using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record BodyMetrics(int Faces, int Edges, double VolumeMm3, double AreaMm2, double[] CenterMm, double[] BoxMm);
    static BodyMetrics MeasureBody(IBody2 body)
    {
        var m = (double[])body.GetMassProperties(1);
        Need(m.Length >= 5 && m.Take(5).All(double.IsFinite) && m[3] > 0 && m[4] > 0, "无法读取有效实体质量属性。");
        return new(body.GetFaceCount(), body.GetEdgeCount(), m[3] * 1e9, m[4] * 1e6,
            m.Take(3).Select(x => x * 1000).ToArray(), ExactBox(body));
    }

    static IFeature[] PartNodes(IModelDoc2 model) =>
        Items(model.FeatureManager.GetFeatures(true)).OfType<IFeature>().ToArray();

    static bool IsImported(IFeature f) => f.GetTypeName2() == "BaseBody";

    static bool IsResultFeature(IFeature f) => f.GetTypeName2() is
        "ICE" or "Boss" or "BossThin" or "Extrusion" or "Cut" or "CutThin" or "Revolution" or
        "RevCut" or "HoleWzd" or "Hole" or "Fillet" or "Chamfer" or "Rib" or "Draft" or
        "LPattern" or "CirPattern" or "MirrorPattern" or "SMBaseFlange" or "SheetMetal" or "EdgeFlange";

    static object[] RecognizedNodes(IModelDoc2 model) =>
        PartNodes(model).Where(IsResultFeature).Select(f =>
        {
            int code = f.GetErrorCode2(out bool warning);
            return new { name = f.Name, type = f.GetTypeName2(), kind = f.GetTypeName(), code, warning };
        }).ToArray();

    internal object FeatureWorks(string action, string? document, string? path, bool confirm)
    {
        if (action == "reconstruct") return ReconstructExtrusion(document,path,confirm);
        Need(action == "read" && document != null && path == null, "read 需要 document。");
        var part = Document(document!, false, allowReferencedComponent: true);
        Need(part is IPartDoc, "需要零件文档。");
        return new
        {
            action,
            document,
            solids = Items(((IPartDoc)part).GetBodies2(0, false)).Cast<IBody2>().Select(MeasureBody).ToArray(),
            imported = PartNodes(part).Where(IsImported).Select(f => f.Name).ToArray(),
            features = RecognizedNodes(part)
        };
    }
}
