using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swdimxpert;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record TolMappedFace(string Reference, double MinMm, double MaxMm);
    sealed record TolMapping(string Feature,string Component,string Configuration,int Type,TolMappedFace[] Faces)
    {
        public double MinMm => Faces.Min(f=>f.MinMm);
        public double MaxMm => Faces.Max(f=>f.MaxMm);
    }

    // Pair the actual assembly occurrence with the DimXpert feature from
    // its referenced configuration. Never activate another configuration.
    [MethodImpl(MethodImplOptions.NoInlining)]
    object MapToleranceStudy(string document,string? fromFeature,string? toFeature,string fromBound,string toBound,
        string axis,string[]? sequence,string[][]? constraints,bool solve=false)
    {
        int coordinate = axis switch { "x"=>0,"y"=>1,"z"=>2,_=>-1 };
        Need(coordinate>=0 && (fromBound is "min" or "max") && (toBound is "min" or "max"),
            "axis=x/y/z，fromBound、toBound=min/max。");
        Need(sequence is {Length: >=2 and <=64} && sequence.All(s=>!string.IsNullOrWhiteSpace(s)) &&
            sequence.Distinct(StringComparer.Ordinal).Count()==sequence.Length,"sequence 需要 2..64 个不重复的顶层组件名。");
        Need(constraints is {Length: >=1 and <=192} && constraints.All(p=>p is {Length:2} &&
            p.All(s=>!string.IsNullOrWhiteSpace(s))),"constraints 需要 1..192 对特征名。");
        Need(!string.IsNullOrWhiteSpace(fromFeature) && !string.IsNullOrWhiteSpace(toFeature) &&
            fromFeature!=toFeature,"需要不同的 fromFeature 和 toFeature。");
        var model=Document(document);
        Need(model is IAssemblyDoc,"需要活动装配体。");
        var components=Items(((IAssemblyDoc)model).GetComponents(true)).OfType<IComponent2>().ToDictionary(c=>c.Name2);
        var keys=constraints!.SelectMany(p=>p).Append(fromFeature!).Append(toFeature!).Distinct().ToArray();
        var requested=new HashSet<string>(keys);
        var index=new Dictionary<string,(int Position,IComponent2 Component,IDimXpertFeature Feature)>();
        for (int i=0;i<sequence!.Length;i++)
        {
            string name=sequence[i];
            Need(components.TryGetValue(name,out var c) && !c.IsSuppressed(),$"组件未找到或已压缩 {name}。");
            var part=Required<IModelDoc2>(c!.GetModelDoc2(),$"解析组件 {name}");
            string cfg=c.ReferencedConfiguration;
            Need(part is IPartDoc && part.ConfigurationManager.ActiveConfiguration.Name==cfg,
                $"需要已解析零件且活动配置与组件引用一致 {name}。");
            var manager=part.Extension.get_DimXpertManager(cfg,false);
            var dx=Required<IDimXpertPart>(manager?.DimXpertPart,$"读取 DimXpert 特征 {name}");
            foreach (var f in Items(dx.GetFeatures()).Cast<IDimXpertFeature>())
            {
                string key=$"{f.Name}@{name}";
                if (requested.Contains(key))
                    Need(index.TryAdd(key,(i,c,f)), $"特征名不唯一 {key}。");
            }
        }
        foreach (string key in keys) Need(index.ContainsKey(key),$"未找到对应配置中的特征 {key}。");
        var constrained=new HashSet<int>();
        var seen=new HashSet<(string,string)>();
        foreach (var pair in constraints!)
        {
            int source=index[pair[0]].Position, target=index[pair[1]].Position;
            Need(source>target && seen.Add((pair[0],pair[1])),"约束需从新组件指向在先组件，且不能重复。");
            constrained.Add(source);
        }
        Need(constrained.Count==sequence.Length-1,"除基准外，每个组件都必须有约束连接到在先组件。");
        int total=0;
        var bindings=new Dictionary<string,TolMapping>();
        foreach (string key in keys)
        {
            var (_,component,feature)=index[key];
            var faces=Items(feature.GetFaces()).OfType<IFace2>().ToArray();
            total+=faces.Length;
            Need(faces.Length==feature.GetFaceCount() && faces.Length>0 && total<=512,
                $"特征没有完整面引用或总面数超过 512，{key}。");
            var transform=Required<IMathTransform>(component.Transform2,$"组件变换 {key}");
            var localToWorld=ReadAffineTransform(transform);
            var inverse=ReadAffineTransform((IMathTransform)transform.Inverse());
            var direction=new double[3];
            direction[coordinate]=1;
            var d=inverse.TransformVector(direction);
            var mapped=new List<TolMappedFace>();
            foreach (var face in faces)
            {
                var target=Required<IFace2>(component.GetCorrespondingEntity(face) ?? component.GetCorresponding(face),$"装配上下文面 {key}");
                var bytes=(byte[])model.Extension.GetPersistReference3(target);
                var resolved=model.Extension.GetObjectByPersistReference3(bytes,out int rc);
                Need(rc==0 && bytes.Length>0 && resolved is IFace2 && Same(resolved,target),$"装配面引用回读失败 {key}。");
                var sheet=Required<IBody2>(face.CreateSheetBody(),$"临时测量面 {key}");
                try
                {
                    double Extreme(double sign)
                    {
                        Need(sheet.GetExtremePoint(sign*d[0],sign*d[1],sign*d[2],out double x,out double y,out double z),
                            $"无法读取面极值 {key}。");
                        return 1000*localToWorld.TransformPoint(x,y,z)[coordinate];
                    }
                    double lo=Extreme(-1),hi=Extreme(1);
                    Need(double.IsFinite(lo+hi) && lo<=hi+1e-7,"装配投影范围无效。");
                    mapped.Add(new(Convert.ToBase64String(bytes),lo,hi));
                }
                finally { UtilSafeReleaseCom(sheet); }
            }
            bindings.Add(key,new(key,component.Name2,component.ReferencedConfiguration,(int)feature.Type,mapped.ToArray()));
        }
        double Bound(string key,string end)=>end=="min"?bindings[key].MinMm:bindings[key].MaxMm;
        double fromMm=Bound(fromFeature!,fromBound),toMm=Bound(toFeature!,toBound);
        if (solve)
            return SolveTolerance(document,sequence!,constraints!,fromFeature!,toFeature!,axis,coordinate,
                index,bindings,fromMm,toMm);
        return new { action="map",document,sequence,constraints,fromFeature,toFeature,fromBound,toBound,axis,
            features=bindings.Values,faces=total,fromMm,toMm,signedDistanceMm=toMm-fromMm,
            nativeStudyCreated=false,nativeSolved=false,engine="dimxpert_assembly_projection" };
    }
}
