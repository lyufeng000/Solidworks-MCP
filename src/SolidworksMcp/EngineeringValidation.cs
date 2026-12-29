using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    static readonly JsonSerializerOptions EngineeringJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    static T ReadSpec<T>(JsonElement input, string field) where T : class
    {
        static void CheckNumbers(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var prop in value.EnumerateObject()) CheckNumbers(prop.Value);
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) CheckNumbers(item);
            else if (value.ValueKind == JsonValueKind.Number && !double.IsFinite(value.GetDouble()))
                throw new JsonException("数值必须有限。");
        }
        try
        {
            CheckNumbers(input);
            return input.Deserialize<T>(EngineeringJson) ?? throw new ArgumentException($"{field} 不能为空。");
        }
        catch (JsonException ex) { throw new ArgumentException($"{field} 格式错误：{ex.Message}"); }
    }

    internal sealed record SketchCheck(string Name, int? Status, string? StatusName, string Role,
        bool? Suppressed, string? OwnerType, string? QueryError);

    internal static bool IsFeatureSuppressed(IFeature feature)
    {
        object? raw = feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null);
        return raw switch
        {
            bool[] arr when arr.Length > 0 => arr[0],
            bool b => b,
            object[] objs when objs.Length > 0 && objs[0] is bool ob => ob,
            _ => throw new InvalidOperationException($"无法读取特征 \"{feature.Name}\" 的抑制状态。")
        };
    }

    // Only the system-owned children of a flat pattern are exempt, never arbitrary absorbed sketches.
    internal static SketchCheck InspectSketch(IFeature feature)
    {
        int? status = null;
        bool? suppressed = null;
        string? owner = null;
        try
        {
            suppressed = IsFeatureSuppressed(feature);
            owner = (feature.GetOwnerFeature() as IFeature)?.GetTypeName2();
            status = (feature.GetSpecificFeature2() as ISketch)?.GetConstrainedStatus();
        }
        catch (COMException ex)
        {
            return new(feature.Name, status, null, "unknown", suppressed, owner, $"0x{ex.HResult:X8}");
        }
        string role = suppressed == true ? "suppressed" : owner == "FlatPattern" ? "systemDerived" :
            status == null ? "unknown" : "driving";
        return new(feature.Name, status, status is int value ? Enum.GetName(typeof(swConstrainedStatus_e), value) : null,
            role, suppressed, owner, status == null ? "未取得 ISketch 状态" : null);
    }

    static string? ActiveConfig(IModelDoc2 d) => (d.ConfigurationManager?.ActiveConfiguration as IConfiguration)?.Name;

    static string? DocumentUnit(IModelDoc2 d)
    {
        try
        {
            var unit = d.Extension.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitSystem,
                (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
            return Enum.GetName(typeof(swUnitSystem_e), unit)?.Replace("swUnitSystem_", "");
        }
        catch (COMException) { return null; }
    }

    sealed record DimensionSpec(string Name, double Value, string Unit, double Tolerance);
    sealed record HoleSpec(double[] CenterMm, double DiameterMm, double ToleranceMm,
        double? DepthMm = null, double[]? Axis = null, double? AngularToleranceDeg = null);
    sealed record PartSpec(int? SolidBodies = null, double[]? BoxMm = null, double? BoxToleranceMm = null,
        double? VolumeMm3 = null, double? VolumeToleranceMm3 = null, string? Configuration = null,
        DimensionSpec[]? Dimensions = null, HoleSpec[]? Holes = null, int? HoleCount = null);
    sealed record Observation(string Item, string Status, object? Expected, object? Actual);

    object VerifyPart(IModelDoc2 doc, string document, IBody2[] bodies, double? volume, double[]? box,
        bool rebuilt, JsonElement input, bool volumeConverged, double? maxChangeMm3)
    {
        Need(doc is IPartDoc, "expectations 仅用于零件。");
        var spec = ReadSpec<PartSpec>(input, "expectations");
        var results = new List<Observation>();
        void Check(string item, bool ok, object expected, object? actual) =>
            results.Add(new(item, actual == null ? "unknown" : ok ? "pass" : "fail", expected, actual));
        Need(spec.VolumeMm3 is not < 0, "volumeMm3 不可为负。");
        Need(spec.SolidBodies is not < 0 && spec.HoleCount is not < 0, "计数不可为负。");
        if (spec.Configuration != null)
        {
            var current = ActiveConfig(doc);
            Check("configuration", current == spec.Configuration, spec.Configuration, current);
        }
        if (spec.SolidBodies is int count) Check("solidBodies", count == bodies.Length, count, bodies.Length);
        Need((spec.BoxMm == null) == (spec.BoxToleranceMm == null) && spec.BoxToleranceMm is not < 0,
            "boxMm 和非负 boxToleranceMm 必须配套。");
        if (spec.BoxMm is { } target)
        {
            Need(target.Length == 6 && target.All(double.IsFinite) &&
                Enumerable.Range(0,3).All(i => target[i] <= target[i+3]), "boxMm 需要有效的六个极值。");
            Check("boxMm", box != null && box.Zip(target).All(p => Math.Abs(p.First-p.Second) <= spec.BoxToleranceMm),
                new { spec.BoxMm, spec.BoxToleranceMm }, box);
        }
        Need((spec.VolumeMm3 == null) == (spec.VolumeToleranceMm3 == null) && spec.VolumeToleranceMm3 is not < 0,
            "volumeMm3 和非负 volumeToleranceMm3 必须配套。");
        if (spec.VolumeMm3 is double vol)
        {
            var expected = new { spec.VolumeMm3, spec.VolumeToleranceMm3 };
            string status = EngineeringMath.VolumeStatus(volume, vol, spec.VolumeToleranceMm3, volumeConverged);
            object? actual = volumeConverged ? volume : new { volumeMm3 = volume, converged = false, maxChangeMm3 };
            results.Add(new("volumeMm3", status, expected, actual));
        }
        foreach (var dim in spec.Dimensions ?? [])
        {
            if (dim == null || string.IsNullOrWhiteSpace(dim.Name) || dim.Tolerance < 0)
                throw new ArgumentException("dimensions 需要名称和非负容差。");
            double expectedSi = Unit(dim.Value, dim.Unit), tolSi = Unit(dim.Tolerance, dim.Unit);
            var found = doc.Parameter(dim.Name) as IDimension;
            if (found != null) CheckDimensionUnit(found, dim.Unit);
            double? si = found?.SystemValue;
            Check("dimension", si.HasValue && Math.Abs(si.Value-expectedSi) <= tolSi, dim, si / Unit(1, dim.Unit));
        }
        if (spec.Holes != null || spec.HoleCount != null)
        {
            var holes = ExtractPartHoles(document, bodies);
            if (spec.HoleCount is int n)
            {
                int full = holes.Count(h => h.FullCircle);
                if (holes.Count != full && full <= n)
                    results.Add(new("holeCount", "unknown", n, new { confirmed = full, candidates = holes.Count }));
                else Check("holeCount", full == n, n, full);
            }
            var used = new HashSet<string>();
            foreach (var hole in spec.Holes ?? [])
            {
                if (hole == null || hole.CenterMm.Length != 3 || !hole.CenterMm.All(double.IsFinite) ||
                    !(hole.DiameterMm > 0) || hole.ToleranceMm < 0 || hole.DepthMm is <= 0)
                    throw new ArgumentException("孔需要中心三坐标、正直径及非负容差。");
                double[] axis = [];
                Need((hole.Axis == null && hole.AngularToleranceDeg == null) ||
                    (hole.Axis is { Length: 3 } && InspGeo.TryNormalize(hole.Axis, out axis) &&
                    hole.AngularToleranceDeg is >= 0 and <= 90), "axis 需与 angularToleranceDeg 配套。");
                var matches = holes.Where(h => h.HoleType == "cylindrical" && h.FullCircle && h.FaceHandles.Length == 1 &&
                    Math.Abs(h.DiameterMm-hole.DiameterMm) <= hole.ToleranceMm &&
                    InspGeo.VecDist(h.CenterMm, hole.CenterMm) <= hole.ToleranceMm &&
                    (!hole.DepthMm.HasValue || Math.Abs(h.DepthMm-hole.DepthMm.Value) <= hole.ToleranceMm) &&
                    (hole.Axis == null || Math.Abs(InspGeo.VecDot(axis,h.AxisUnit)) + 1e-14 >=
                        Math.Cos(hole.AngularToleranceDeg!.Value*Math.PI/180))).ToArray();
                Check("cylindricalHole", matches.Length == 1 && used.Add(matches[0].PrimaryFaceHandle),
                    hole, matches.Length > 0 ? matches : holes.ToArray());
            }
        }
        Need(results.Count > 0, "expectations 至少包含一项验收目标。");
        if (!rebuilt) results.Add(new("rebuild", "fail", true, false));
        return new { status = EngineeringMath.Status(results.Select(r => r.Status)), checks = results,
            scope = "仅核对显式目标。孔中心为完整直圆孔轴向中点，复杂孔需另查截面。" };
    }

    static bool IsSuppressedComponent(IComponent2 c) =>
        c.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed;

    static bool IsResolvedComponent(IComponent2 c, int state) =>
        (state is (int)swComponentSuppressionState_e.swComponentResolved
            or (int)swComponentSuppressionState_e.swComponentFullyResolved) && c.GetModelDoc2() != null;

    sealed record ClearancePair(string First, string Second, double MinMm);
    sealed record AssemblySpec(string? Configuration = null, string[]? Active = null, string[]? Suppressed = null,
        ClearancePair[]? Pairs = null);
    object VerifyAssembly(IModelDoc2 doc, IComponent2[] active, AssemblySpec spec, string[] suppressed,
        string[] unresolved, string document, Func<string,string,bool> overlaps)
    {
        var results = new List<Observation>();
        var names = active.Select(c => c.Name2).ToArray();
        if (spec.Configuration != null)
        {
            string? actual = ActiveConfig(doc);
            results.Add(new("configuration", actual == null ? "unknown" : actual == spec.Configuration ? "pass" : "fail",
                spec.Configuration, actual));
        }
        void Match(string item, string[]? expected, string[] actual)
        {
            if (expected == null) return;
            Need(expected.All(n => !string.IsNullOrWhiteSpace(n)) && expected.Distinct().Count() == expected.Length,
                $"装配清单 {item} 需要唯一的非空实例名。");
            results.Add(new(item, expected.Order(StringComparer.Ordinal).SequenceEqual(actual.Order(StringComparer.Ordinal))
                ? "pass" : "fail", expected, actual));
        }
        Match("active", spec.Active, names);
        Match("suppressed", spec.Suppressed, suppressed);
        foreach (var pair in spec.Pairs ?? [])
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.First) || string.IsNullOrWhiteSpace(pair.Second) ||
                pair.First == pair.Second || pair.MinMm < 0 || !double.IsFinite(pair.MinMm))
                throw new ArgumentException("间隙对需要两个不同实例和非负 minMm。");
            IComponent2? Find(string id) => active.SingleOrDefault(c => c.Name2 == id || Ref(c, document) == id);
            var a = Find(pair.First);
            var b = Find(pair.Second);
            if (a == null || b == null || Same(a,b) || unresolved.Contains(a.Name2) || unresolved.Contains(b.Name2) ||
                a.GetModelDoc2() is not IPartDoc || b.GetModelDoc2() is not IPartDoc)
            {
                results.Add(new("clearance", "unknown", pair, "需要当前装配两个已解析的独立零件实例。"));
                continue;
            }
            bool overlap = overlaps(a.Name2,b.Name2);
            double? gap = null;
            try
            {
                double mm = 1000 * doc.ClosestDistance(a,b,out _,out _);
                if (double.IsFinite(mm) && mm >= 0) gap = mm;
            }
            catch (COMException) { /* retain unknown */ }
            results.Add(new("clearance", overlap ? "fail" : gap == null ? "unknown" :
                gap.Value + 1e-9 < pair.MinMm ? "fail" : "pass", pair,
                new { first = a.Name2, second = b.Name2, clearanceMm = gap, overlap }));
        }
        Need(results.Count > 0, "expectations 至少包含一项装配验收目标。");
        if (unresolved.Length > 0) results.Add(new("unresolved", "unknown", Array.Empty<string>(), unresolved));
        return new { status = EngineeringMath.Status(results.Select(r => r.Status)), checks = results,
            scope = "当前配置和位姿，间隙仅针对指定组件对。另核对完整干涉清单及运动中间位置。" };
    }
}
