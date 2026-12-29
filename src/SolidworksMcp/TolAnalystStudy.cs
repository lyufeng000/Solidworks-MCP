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

    }

    TolDimXpertFeatureSummary[] ReadAssemblyDimXpertFeatures(IComponent2 component)
    {
        Need(HasDimXpertInterop(),
            "未加载 SolidWorks.Interop.swdimxpert.dll，请确认 SOLIDWORKS 安装目录 api\\redist\\SolidWorks.Interop.swdimxpert.dll 存在且可用。");
        return TolAnalystDimXpertBridge.AssemblyFeatures(component);
    }

    internal object MapTolerance(string document,string? fromFeature,string? toFeature,string fromBound,string toBound,
        string axis,string[]? sequence,string[][]? constraints)
    {
        Need(HasDimXpertInterop(), "需要 SolidWorks.Interop.swdimxpert.dll。");
        return MapToleranceStudy(document,fromFeature,toFeature,fromBound,toBound,axis,sequence,constraints);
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
                    features = ReadAssemblyDimXpertFeatures(c).Select(f => new { name = f.Name, type = f.Type,
                        feature = $"{f.Name}@{c.Name2}", faces = f.FaceCount }).ToArray()
                }).ToArray() };
    }
}
