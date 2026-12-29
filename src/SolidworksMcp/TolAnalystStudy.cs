using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swdimxpert;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    const string TaClsid = "{EDC6832A-71BF-41F3-B1C9-38742EC78988}";
    sealed record TolDimXpertFeatureSummary(string Name, int Type, int FaceCount);

    static class TolAnalystDimXpertBridge
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static TolDimXpertFeatureSummary[] AssemblyFeatures(IComponent2 component)
        {
            if (component.GetModelDoc2() is not IModelDoc2 doc) return [];
            var mgr = doc.Extension.get_DimXpertManager(component.ReferencedConfiguration, false);
            if (mgr?.DimXpertPart is not IDimXpertPart dx) return [];
            return Items(dx.GetFeatures())
                .Cast<IDimXpertFeature>()
                .Select(f => new TolDimXpertFeatureSummary(f.Name, (int)f.Type, f.GetFaceCount()))
                .ToArray();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static object[] PlaneDimensions(IComponent2 component)
        {
            if (component.GetModelDoc2() is not IModelDoc2 doc ||
                doc.ConfigurationManager.ActiveConfiguration.Name != component.ReferencedConfiguration ||
                doc.Extension.get_DimXpertManager(component.ReferencedConfiguration,false)?.DimXpertPart is not IDimXpertPart dx ||
                component.Transform2 is not IMathTransform matrix) return [];
            var transform=ReadAffineTransform(matrix);
            var result=new List<object>();
            string suffix="@"+component.Name2;
            foreach (var dimension in Distances(dx))
            {
                if (!dimension.Eligible) continue;
                var vector=transform.TransformVector(dimension.Direction);
                int i=Array.FindIndex(vector,v=>Math.Abs(Math.Abs(v)-1)<1e-9);
                if (i<0) continue;
                result.Add(new { dimension.Annotation, origin=dimension.Origin+suffix, target=dimension.Target+suffix,
                    axis="xyz"[i].ToString(),dimension.NominalMm,dimension.LowerMm,dimension.UpperMm });
            }
            return result.ToArray();
        }
    }

    TolDimXpertFeatureSummary[] ReadAssemblyDimXpertFeatures(IComponent2 component)
    {
        Need(HasDimXpertInterop(),
            "未加载 SolidWorks.Interop.swdimxpert.dll，请确认 SOLIDWORKS 安装目录 api\\redist\\SolidWorks.Interop.swdimxpert.dll 存在且可用。");
        return TolAnalystDimXpertBridge.AssemblyFeatures(component);
    }

    internal object MapTolerance(string document,string? fromFeature,string? toFeature,string fromBound,string toBound,
        string axis,string[]? sequence,string[][]? constraints,bool solve,bool confirm)
    {
        Need(HasDimXpertInterop(), "需要 SolidWorks.Interop.swdimxpert.dll。");
        if (solve)
        {
            Need(confirm,"求解需要 confirm=true。");
            Need(App.GetAddInObject(TaClsid)!=null, "请先在活动装配体执行 load，确认 TolAnalyst 已加载。");
        }
        return MapToleranceStudy(document,fromFeature,toFeature,fromBound,toBound,axis,sequence,constraints,solve);
    }

    internal object TolStudy(string document, string action)
    {
        Need(action is "load" or "read", "支持 load/read。");
        var model = Document(document);
        Need(model is IAssemblyDoc, "TolAnalyst 需要活动装配体。");
        bool Loaded() => App.GetAddInObject(TaClsid) != null;
        if (action == "load")
        {
            if (!Loaded())
            {
                var file = Path.Combine(InspGeo.ResolveSwInstallDirectory(), "SwAddinTolAnalyst.dll");
                Need(File.Exists(file), "未安装 TolAnalyst。");
                var rc = LoadOptionalAddIn(TaClsid, file);
                Need(Loaded(), $"未获取 TolAnalyst，加载结果 {rc}。");
            }
            return new { action, document, loaded = true, version = CurrentRevision };
        }
        var components = Items(((IAssemblyDoc)model).GetComponents(true)).Cast<IComponent2>()
            .ToDictionary(c => c.Name2, StringComparer.Ordinal);
        Need(HasDimXpertInterop(), "需要 SolidWorks.Interop.swdimxpert.dll。");
        return new { action, document, loaded = Loaded(), studyEnumerationImplemented = false,
            components = components.Values.Select(c => new {
                    name = c.Name2, path = c.GetPathName(), configuration = c.ReferencedConfiguration,
                    planeDimensions = TolAnalystDimXpertBridge.PlaneDimensions(c),
                    features = ReadAssemblyDimXpertFeatures(c).Select(f => new { name = f.Name, type = f.Type,
                        feature = $"{f.Name}@{c.Name2}", faces = f.FaceCount }).ToArray()
                }).ToArray() };
    }
}
