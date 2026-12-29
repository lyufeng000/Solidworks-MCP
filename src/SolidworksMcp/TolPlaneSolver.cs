using System.Reflection;
using System.Runtime.CompilerServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swdimxpert;
#if HAS_TA_ENGINE
using PrizMetrik.GdtAnalysis;
using PrizMetrik.GdtAnalysisSupport;
using PrizMetrik.Geometry;
using SolidWorks.ToleranceAnalysisMinMax;
#endif

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    sealed record TaPlaneInput(string Key, string Name, double PositionMm, int Normal);
    sealed record TaDimensionInput(string Component, string Configuration, TaPlaneInput Entry, TaPlaneInput Exit,
        string Annotation, string Origin, string Target, double NominalMm, double LowerMm, double UpperMm);

    sealed record TaDistance(string Annotation, string Origin, string Target, double[] Direction,
        double NominalMm, double LowerMm, double UpperMm, bool Eligible);

    static IEnumerable<TaDistance> Distances(IDimXpertPart dx)
    {
        foreach (var ann in Items(dx.GetAnnotations()).OfType<IDimXpertAnnotation>())
        {
            if (ann is not IDimXpertDistanceBetweenDimTol dist ||
                ann is not IDimXpertDimensionTolerance dim || ann.IsSuppressed()) continue;
            DimXpertFeature origin=null!, target=null!;
            swDimXpertDistanceFosUsage_e f1=0,f2=0;
            if (!dist.GetOriginFeature(ref origin,ref f1) || !dist.GetFeature(ref target,ref f2) ||
                origin is not IDimXpertPlaneFeature || target is not IDimXpertPlaneFeature) continue;
            double u=0,v=0,w=0,lo=0,hi=0,nom=dim.GetNominalValue();
            bool eligible=(dim.DimensionType is swDimXpertDimensionToleranceType_e.swDimXpertDimTolType_PlusMinusNoNominal
                or swDimXpertDimensionToleranceType_e.swDimXpertDimTolType_PlusMinusDimension
                or swDimXpertDimensionToleranceType_e.swDimXpertDimTolType_LimitDimension) &&
                !ann.IsStatistical() && !ann.IsFreeState() &&
                dist.GetDirectionVector(ref u,ref v,ref w) && dim.GetUpperAndLowerLimit(ref hi,ref lo) &&
                double.IsFinite(hi+lo) && 0 < lo && lo<=nom && nom<=hi && hi>lo;
            yield return new(ann.Name,origin.Name,target.Name,[u,v,w],nom,lo,hi,eligible);
        }
    }

    // Each member contributes exactly one measured distance. Do not infer dimensional
    // tolerances from display precision, mates, or unloaded component configurations.
    object SolveTolerance(string document, string[] sequence, string[][] constraints, string fromFeature,
        string toFeature, string axis, int coordinate,
        Dictionary<string,(int Position,IComponent2 Component,IDimXpertFeature Feature)> index,
        Dictionary<string,TolMapping> bindings, double fromMm, double toMm)
    {
        Need(sequence.Length <= 32 && constraints.Length == sequence.Length-1 &&
            index[fromFeature].Position != index[toFeature].Position,
            "solve 要求 2..32 件串联，测量两端位于不同组件，每个新组件有一对重合平面。");
        // The base can be in the middle. Walk the dimension path from the
        // measurement origin, but retain the given assembly order in the kernel.
        var incident = sequence.Select(_ => new List<string>()).ToArray();
        var partner = new Dictionary<string,string>();
        foreach (var pair in constraints)
        {
            Need(partner.TryAdd(pair[0],pair[1]) && partner.TryAdd(pair[1],pair[0]),
                "同一平面不能有多个装配约束。");
            foreach (string key in pair) incident[index[key].Position].Add(key);
        }
        incident[index[fromFeature].Position].Add(fromFeature);
        incident[index[toFeature].Position].Add(toFeature);
        Need(incident.All(x=>x.Count==2 && x[0]!=x[1]),"每件需恰好两个不同的尺寸链平面，不能有旁支。");
        var ends = new (string Entry,string Exit)[sequence.Length];
        string current = fromFeature;
        for (int i=0;i<sequence.Length;i++)
        {
            int position=index[current].Position;
            string other=incident[position].Single(x=>x!=current);
            ends[position]=(current,other);
            if (i+1==sequence.Length) Need(other==toFeature,"尺寸链未到达终点。");
            else current=partner[other];
        }
        var ordered=constraints.OrderBy(p=>index[p[0]].Position).ToArray();

        const double eps = 1e-5;
        var chain = new List<TaDimensionInput>();
        double min = 0, max = 0;
        int direction = Math.Sign(toMm-fromMm);
        Need(direction != 0, "测量面须有非零名义间距。");
        for (int i=0;i<sequence.Length;i++)
        {
            string name=sequence[i];
            var (a,b)=ends[i];
            var component = index[a].Component;
            var tr = ReadAffineTransform((IMathTransform)component.Transform2);
            Need(Math.Abs(tr.Scale-1)<1e-9, $"不支持缩放组件 {name}。");
            TaPlaneInput Plane(string key)
            {
                var feature = index[key].Feature;
                var binding = bindings[key];
                Need(!feature.IsSuppressed() && feature is IDimXpertPlaneFeature &&
                    binding.MaxMm-binding.MinMm <= eps, $"需要垂直于测量轴的有效 DimXpert 平面 {key}。");
                double x=0,y=0,z=0,u=0,v=0,w=0;
                Need(((IDimXpertPlaneFeature)feature).GetNominalPlane(ref x,ref y,ref z,ref u,ref v,ref w),
                    $"无法读取名义面 {key}。");
                var pos = tr.TransformPoint(x/1000,y/1000,z/1000)[coordinate]*1000;
                var normal = tr.TransformVector(u,v,w)[coordinate];
                Need(Math.Abs(pos-binding.MinMm)<=eps && Math.Abs(Math.Abs(normal)-1)<=1e-9,
                    $"DimXpert 平面与装配实体不一致 {key}。");
                return new(key,feature.Name,pos,Math.Sign(normal));
            }
            var entry = Plane(a);
            var exit = Plane(b);
            double delta = exit.PositionMm-entry.PositionMm;
            Need(Math.Abs(delta)>eps, $"每个组件需要两个分离的测量平面 {name}。");
            var doc = (IModelDoc2)component.GetModelDoc2();
            var dx = (IDimXpertPart)doc.Extension.get_DimXpertManager(component.ReferencedConfiguration,false).DimXpertPart;
            TaDimensionInput? link = null;
            foreach (var dim in Distances(dx))
            {
                if (!(dim.Origin == entry.Name && dim.Target == exit.Name ||
                      dim.Origin == exit.Name && dim.Target == entry.Name)) continue;
                Need(link == null, $"两面间存在多条尺寸，无法选择 {name}。");
                Need(dim.Eligible && Math.Abs(Math.Abs(tr.TransformVector(dim.Direction)[coordinate])-1)<=1e-9 &&
                    Math.Abs(dim.NominalMm-Math.Abs(delta))<=eps,
                    $"尺寸必须沿测量轴且有覆盖名义值的有效双向偏差或极限尺寸 {name} / {dim.Annotation}。");
                link = new(name,component.ReferencedConfiguration,entry,exit,dim.Annotation,dim.Origin,dim.Target,
                    dim.NominalMm,dim.LowerMm,dim.UpperMm);
            }
            Need(link != null, $"缺少从 {entry.Name} 到 {exit.Name} 的直接 DimXpert 线性尺寸公差 {name}。");
            chain.Add(link!);
            bool forward = delta*direction > 0;
            min += forward ? link!.LowerMm : -link!.UpperMm;
            max += forward ? link.UpperMm : -link.LowerMm;
        }
        var planes=chain.SelectMany(c=>new[]{c.Entry,c.Exit}).ToDictionary(p=>p.Key);
        foreach (var pair in ordered)
            Need(Math.Abs(planes[pair[0]].PositionMm-planes[pair[1]].PositionMm)<=eps &&
                planes[pair[0]].Normal == -planes[pair[1]].Normal, $"装配接触面须反向且重合 {pair[0]}。");
        Need(min>0,"当前求解范围要求极限状态下测量面不交叉。");
#if HAS_TA_ENGINE
        var engine = LoadToleranceEngine();
        var result = EvaluatePlanes(chain,ordered,coordinate,direction,Math.Abs(toMm-fromMm),min,max);
        return new { action="solve", document, engine="tolanalyst_minmax", nativeSolved=true, nativeStudyCreated=false,
            scope="serial_plane_dimensions", includesGeometricTolerances=false, includesFloat=false,
            engineVersion=engine.GetName().Version!.ToString(), assembly=engine.GetName().Name,
            sequence, constraints, fromFeature, toFeature, axis, fromMm, toMm, direction,
            features=bindings.Values, dimensions=chain, result };
#else
        throw new InvalidOperationException("当前构建缺少 TolAnalyst 求解引擎引用。");
#endif
    }

#if HAS_TA_ENGINE
    // Resolve only the four local assemblies whose types are used by the engine.
    // Keep the optional native dependency outside server startup and tool discovery.
    static Assembly LoadToleranceEngine()
    {
        (string Name,string Token)[] modules = [
            ("gdtanalysis.net","BC23BF7FAA13F62A"),("gdtanalysissupport","705417AA7526A1D9"),
            ("generativetoleranceschemes","8C163195D072A6AD"),("toleranceanalysisminmax","48C7CAE12457272F")
        ];
        var paths = modules.Select(m=>Path.Combine(SwCompatibility.InstallDir,m.Name+".dll")).ToArray();
        var version = AssemblyName.GetAssemblyName(paths[^1]).Version;
        for (int i=0;i<paths.Length;i++)
        {
            var id=AssemblyName.GetAssemblyName(paths[i]);
            Need(id.Name==modules[i].Name && id.Version==version &&
                Convert.ToHexString(id.GetPublicKeyToken() ?? [])==modules[i].Token,
                $"本机 TolAnalyst 引擎组件不匹配 {modules[i].Name}。");
        }
        Assembly? engine=null;
        foreach (string path in paths)
        {
            engine=Assembly.LoadFrom(path);
            Need(string.Equals(engine.Location,path,StringComparison.OrdinalIgnoreCase),"求解引擎加载路径与本机安装目录不符。");
        }
        return engine!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static object EvaluatePlanes(List<TaDimensionInput> chain, string[][] contacts, int axis, int direction,
        double nominal, double minimum, double maximum)
    {
        // The kernel solves linear distances in mm. A plane normal to the axis is
        // unchanged by translating the point within it. Use its axial intercept.
        GeoUnitVector Unit(int index,int sign) =>
            new(index==0?sign:0,index==1?sign:0,index==2?sign:0);
        GdtPlane CreatePlane(TaPlaneInput spec)
        {
            var n=Unit(axis,spec.Normal);
            var position=spec.PositionMm;
            var p=new GeoPoint(axis==0?position:0,axis==1?position:0,axis==2?position:0);
            var plane=new GeoPlane();
            plane.XYZIJK(p.X,p.Y,p.Z,n.I,n.J,n.K);
            var feature=new GdtPlane { Name=spec.Name };
            feature.SetNomPlane(plane);
            feature.SetNomOrigin(p);
            feature.SetNomLongitude(Unit((axis+1)%3,1));
            return feature;
        }
        var assembly = new TaAssembly();
        var parts = new List<TaPart>();
        var faces = new Dictionary<string,(TaPart Part, GdtPlane Plane)>();
        try
        {
            foreach (var item in chain)
            {
                var model=new GdtPart { Name=item.Component };
                var part=new TaPart { Name=item.Component, Part=model, Transform=new GeoTransform() };
                parts.Add(part);
                var a=CreatePlane(item.Entry);
                var b=CreatePlane(item.Exit);
                model.Features.Add(a);
                model.Features.Add(b);
                bool first=item.Origin==item.Entry.Name;
                var dimension=new GdtDistanceBetween {
                    Name=item.Annotation, OriginFeature=first?a:b, Feature=first?b:a,
                    Dimension=GdtDistanceBetween.GdtDistanceDimension.Dimension1D, NormalTo=true,
                    Type=GdtDimensionTolerance.GdtDimensionType.PlusMinusDimension,
                    Nominal=item.NominalMm, PlusTolerance=item.UpperMm-item.NominalMm,
                    MinusTolerance=item.LowerMm-item.NominalMm
                };
                model.Annotations.Add(dimension);
                faces.Add(item.Entry.Key,(part,a));
                faces.Add(item.Exit.Key,(part,b));
                if (parts.Count>1)
                {
                    var pair=contacts[parts.Count-2];
                    var source=faces[pair[0]];
                    var target=faces[pair[1]];
                    var mate=new TaAssemblyMethod { Source=new TaAssemblyPartFeatures(), Target=new TaAssemblyPartFeatures() };
                    mate.Source.PrimaryFeatures.Add(new TaAssemblyPartFeature(source.Part,source.Plane));
                    mate.Target.PrimaryFeatures.Add(new TaAssemblyPartFeature(target.Part,target.Plane));
                    part.AssemblyMethod=mate;
                }
                assembly.AssemblyParts.Add(part);
            }
            var measurement=new TaMeasurement { Direction=Unit(axis,direction) };
            var used=contacts.SelectMany(c=>c).ToHashSet();
            var start=faces[chain.Single(c=>!used.Contains(c.Entry.Key)).Entry.Key];
            var end=faces[chain.Single(c=>!used.Contains(c.Exit.Key)).Exit.Key];
            Need(measurement.SetFromFeature(start.Part,start.Plane,null,null) &&
                measurement.SetToFeature(end.Part,end.Plane,null,null) &&
                assembly.IsValid() && measurement.IsValid(), "TolAnalyst 未接受装配或测量。");
            var solver=new TaToleranceAnalysis { Assembly=assembly };
            Need(solver.IncompleteToleranceChains(measurement).Count==0,"TolAnalyst 检测到不完整公差链。");
            var r=solver.Evaluate(measurement);
            Need(r.Status==TaToleranceAnalysisStatus.Successful, $"TolAnalyst 求解失败 {r.Status}。");
            const double eps=1e-5;
            Need(Math.Abs(r.NominalValue-nominal)<=eps && Math.Abs(r.MinimumValue-minimum)<=eps &&
                Math.Abs(r.MaximumValue-maximum)<=eps &&
                r.RssValueMinimum>=minimum-eps && r.RssValueMinimum<=r.RssValueMaximum &&
                r.RssValueMaximum<=maximum+eps, "TolAnalyst 结果与独立尺寸链边界不一致。");
            if (chain.All(d=>Math.Abs(d.UpperMm+d.LowerMm-2*d.NominalMm)<1e-9))
            {
                double rss=Math.Sqrt(chain.Sum(d=>Math.Pow((d.UpperMm-d.LowerMm)/2,2)));
                Need(Math.Abs(r.RssValueMinimum-(nominal-rss))<=eps &&
                    Math.Abs(r.RssValueMaximum-(nominal+rss))<=eps,"TolAnalyst 对称公差 RSS 复核失败。");
            }
            object[] Contributions(TaContributorCollection contributors)
            {
                var items=contributors.Cast<TaContributor>().Where(c=>c.Contribution!=0).Select(c=>new {
                    component=c.Part.Name, feature=c.Feature.Name, percent=c.Contribution
                }).ToArray();
                Need(items.Length>0 && items.All(c=>double.IsFinite(c.percent) && c.percent>0 &&
                    chain.Any(i=>i.Component==c.component && (i.Entry.Name==c.feature || i.Exit.Name==c.feature))) &&
                    Math.Abs(items.Sum(c=>c.percent)-100)<1e-4,"无法复核 TolAnalyst 贡献项。");
                return items;
            }
            return new { status=r.Status.ToString(), nominalMm=r.NominalValue,
                minimumMm=r.MinimumValue, maximumMm=r.MaximumValue,
                rssMinimumMm=r.RssValueMinimum, rssMaximumMm=r.RssValueMaximum,
                contributorsMinimum=Contributions(r.ContributorsMinimum),
                contributorsMaximum=Contributions(r.ContributorsMaximum) };
        }
        finally { foreach (var p in parts) p.Part.Close(); }
    }
#endif
}
