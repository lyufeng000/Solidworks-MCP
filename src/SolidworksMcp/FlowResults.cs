using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SolidworksMcp;

internal static partial class FlowNativeComBridge
{
    sealed record GoalSeries(string Name, int Unit, double? Last, int Samples, double?[] History);
    sealed record GoalStatus(string Name, double Value, double ProgressPercent, double Delta, double Criteria,
        bool Used, bool? CriterionMet);

    // The solver sidecar reports the convergence criteria of user goals. Never infer convergence
    // from a nonempty result, from the min/max of a field, or from a service goal.
    static object SolverStatus(string fld, string model, string config, int iterations, GoalSeries[] goals)
    {
        string info = Path.ChangeExtension(fld, ".info.json");
        var file = new FileInfo(info);
        object Missing(string reason) => new { matched = false, reason, criteriaMet = (bool?)null };
        if (!file.Exists || file.Length is < 1 or > 16 * 1024 * 1024) return Missing("缺少可核对的求解器记录。");
        try
        {
            using var data = JsonDocument.Parse(File.ReadAllBytes(info));
            var root = data.RootElement;
            string? project = root.GetProperty("project_name").GetString();
            if (string.IsNullOrWhiteSpace(project) ||
                !string.Equals(root.GetProperty("model_name").GetString(), model, StringComparison.OrdinalIgnoreCase) ||
                root.GetProperty("config_name").GetString() != config ||
                root.GetProperty("telemetry").GetProperty("iteration").GetInt32() != iterations ||
                !string.Equals(Path.GetFileNameWithoutExtension(root.GetProperty("project_path").GetString()),
                    Path.GetFileNameWithoutExtension(fld), StringComparison.OrdinalIgnoreCase))
                return Missing("求解记录与结果文件的模型、配置、文件名或迭代数不一致。");
            var rows = new List<GoalStatus>();
            foreach (var entry in root.GetProperty("goals").EnumerateArray())
            {
                var g = entry.GetProperty("goal");
                var name = g.GetProperty("name").GetString()!;
                var value = g.GetProperty("value").GetDouble();
                var match = goals.SingleOrDefault(x => x.Name == name);
                if (match?.Last is not double last || !double.IsFinite(value) || Math.Abs(last-value) > 1e-8*Math.Max(1, Math.Abs(last)))
                    return Missing("求解记录与结果文件的目标值不一致。");
                double progress = g.GetProperty("progress").GetDouble();
                double delta = g.GetProperty("delta").GetDouble();
                double criteria = g.GetProperty("criteria").GetDouble();
                if (!double.IsFinite(progress) || !double.IsFinite(delta) || !double.IsFinite(criteria))
                    return Missing("求解记录含有非有限值。");
                bool used = g.GetProperty("use_in_convergence").GetBoolean();
                rows.Add(new(name, value, progress, delta, criteria, used,
                    used ? progress >= 100 && Math.Abs(delta) <= criteria : null));
            }
            bool finished = root.GetProperty("finished").GetBoolean();
            if (rows.Count == 0 || rows.Select(x => x.Name).Distinct().Count() != rows.Count) return Missing("缺少唯一的用户目标。");
            return new { matched = true, project, finished, goals = rows,
                criteriaMet = rows.Any(x => x.Used) ? (bool?)(finished && rows.Where(x => x.Used).All(x => x.CriterionMet == true)) : null };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException
            or FormatException or UnauthorizedAccessException)
        { return Missing("无法核对求解器记录。" + ex.Message); }
    }

    static object? FlowOut(object obj, string method, object[] args, int start)
    {
        var mod = new ParameterModifier(args.Length);
        for (int i = start; i < args.Length; ++i) mod[i] = true;
        return obj.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, obj, args, [mod], CultureInfo.InvariantCulture, null);
    }

    static double[]? LocationMm(object field, string method)
    {
        object[] xyz = [double.NaN, double.NaN, double.NaN];
        try
        {
            FlowOut(field, method, xyz, 0);
            return xyz.All(x => TryToFiniteDouble(x).HasValue) ? xyz.Select(x => Convert.ToDouble(x)*1000).ToArray() : null;
        }
        catch (Exception e) when (e is COMException or TargetInvocationException && !IsFatalRpcException(e.GetBaseException())) { return null; }
    }

    static double? SampleField(object evaluator, int marker)
    {
        object[] args = [marker, double.NaN];
        return FlowOut(evaluator, "Evaluate", args, 1) is true ? TryToFiniteDouble(args[1]) : null;
    }

    public static object ReadResults(string path, double[][]? pointsMm, int[]? markers, bool interpolate,
        int historyLimit, string? outputPath, bool includeFieldCatalog, string? gridPath,
        double[]? boundsMm, int[]? gridCounts, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !Path.GetExtension(path).Equals(".fld", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请指定存在的 .fld 绝对路径。");
        path = Path.GetFullPath(path);
        if (outputPath != null)
        {
            if (!Path.IsPathFullyQualified(outputPath) || !Path.GetExtension(outputPath).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("outputPath 应为新 .json 文件的完整路径。");
            outputPath = Path.GetFullPath(outputPath);
            CheckFlow(!File.Exists(outputPath) && !Directory.Exists(outputPath) && Directory.Exists(Path.GetDirectoryName(outputPath)),
                "JSON 必须为不存在的新文件，父目录需存在。");
        }
        pointsMm ??= [];
        markers ??= [0,3,5,6,7,8];
        CheckFlow(markers.Length is >= 1 and <= 64 && markers.All(n => n >= 0) && markers.Distinct().Count() == markers.Length,
            "需要 1 至 64 个不同的场量编号。");
        CheckFlow(pointsMm.Length <= 512 && pointsMm.Length * markers.Length <= 4096 &&
            pointsMm.All(a => a is { Length: 3 } && a.All(double.IsFinite)), "每点需三个毫米坐标，最多 512 点、共 4096 个标量。");
        CheckFlow(historyLimit is >= 0 and <= 4096, "historyLimit 范围为 0..4096。");

        FlowFieldGrid? grid = null;
        if (gridPath != null || boundsMm != null || gridCounts != null)
        {
            if (gridPath == null || boundsMm == null || gridCounts == null)
                throw new ArgumentException("规则采样需要 gridPath、boundsMm 和 gridCounts。");
            grid = new FlowFieldGrid(gridPath, boundsMm, gridCounts, markers.Length);
        }
        var rcws = new List<object>();
        object? nik = null;
        bool loaded = false;
        object Get(object obj, string method, params object[] args) => InvokeCom(obj, method, rcws, args) ??
            throw new InvalidOperationException($"Flow {method} 未返回结果。");
        try
        {
            var init = TryInitNikBaseApi(rcws, out nik, out loaded);
            if (!init.Ready || nik == null) throw new InvalidOperationException(init.Error);
            var info = FlowMembers(Get(nik, "EnumFDAResultFiles", Path.GetDirectoryName(path)!), rcws)
                .FirstOrDefault(f => string.Equals(Get(f, "GetPathToFDAResultFile") as string, path, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Flow 枚举没有识别指定的 FLD。");
            string model = (string)Get(info, "GetDocumentName");
            string configuration = (string)Get(info, "GetConfigurationName");
            int cells = Convert.ToInt32(Get(info, "GetMeshCellsCount"));
            int iterations = Convert.ToInt32(Get(info, "GetIterationsNumber"));
            CheckFlow(cells > 0 && iterations > 0, "缺少网格或迭代结果，请选择求解完成的文件。");
            // LoadLastResults can yield zeros with success for every evaluated point.
            // Load the explicit FLD with LoadOnlyGoalsInformation=false to include the fields.
            var handler = Get(nik, "LoadFDAResultFile", path, false);
            var variables = Get(handler, "GetVisualizationParameters");
            var fields = markers.Select(marker => {
                var field = Get(variables, "GetParamByMarkerId", marker);
                CheckFlow(TryToInt32(Get(field, "MarkerId")) == marker, $"未找到场量 {marker}。");
                var min = TryToFiniteDouble(Get(field, "Min"));
                var max = TryToFiniteDouble(Get(field, "Max"));
                CheckFlow(min.HasValue && max.HasValue && min <= max, $"场量 {marker} 极值无效。");
                return new { marker, name = Get(field, "EnglishName"), unit = Get(field, "Unit"), min, max,
                    minLocationMm = LocationMm(field, "GetMinLocation"), maxLocationMm = LocationMm(field, "GetMaxLocation") };
            }).ToArray();
            // 若用户请求的场量中不含正下界哨兵（0=静压 或 3=温度），内部额外探测哨兵场量用于剔除固体/域外零值点，
            // 但不改变对外输出的 fields / CSV / VTI / JSON 列集合。
            var extraSentinels = new List<(int Marker, double Min)>();
            if (!fields.Any(f => f.marker is 0 or 3 && f.min is > 0))
            {
                foreach (int sentinelMarker in new[] { 0, 3 })
                {
                    if (fields.Any(f => f.marker == sentinelMarker)) continue;
                    var sentinelField = TryInvoke(variables, "GetParamByMarkerId", rcws, sentinelMarker);
                    if (sentinelField == null || TryToInt32(TryInvoke(sentinelField, "MarkerId", rcws)) != sentinelMarker)
                        continue;
                    var sMin = TryToFiniteDouble(TryInvoke(sentinelField, "Min", rcws));
                    var sMax = TryToFiniteDouble(TryInvoke(sentinelField, "Max", rcws));
                    if (sMin is > 0 && sMax.HasValue && sMin <= sMax)
                        extraSentinels.Add((sentinelMarker, sMin.Value));
                }
            }
            // Use the product's current field list. Marker IDs and localized captions depend on
            // the selected physics. GetParamByMarkerId above also verifies each requested marker.
            var catalog = includeFieldCatalog ? FlowMembers(variables, rcws).Select(f => new {
                marker = TryToInt32(Get(f,"MarkerId")), name = Get(f,"EnglishName"), localName = Get(f,"Name"),
                uuid = Get(f,"UUID"), unit = Get(f,"Unit"), group = Get(f,"GroupId"), hidden = Get(f,"Hidden")
            }).ToArray() : null;
            object[] bounds = Enumerable.Repeat<object>(double.NaN, 6).ToArray();
            FlowOut(info, "GetComputationalDomainBoundaries", bounds, 0);
            var domain = new[] { 0,2,4,1,3,5 }.Select(i => (TryToFiniteDouble(bounds[i]) ?? double.NaN)*1000).ToArray();
            bool hasBounds = domain.All(double.IsFinite) && Enumerable.Range(0,3).All(i => domain[i] < domain[i+3]);
            double?[] Evaluate(double[] p)
            {
                ct.ThrowIfCancellationRequested();
                if (hasBounds && Enumerable.Range(0,3).Any(k => p[k] < domain[k]-1e-8 || p[k] > domain[k+3]+1e-8))
                    return new double?[fields.Length];
                // Do not hold an RCW per point until the end of a dense grid.
                var evaluator = InvokeComRaw(handler, "CreateParametersEvaluatorAtPoint", p[0]/1000, p[1]/1000, p[2]/1000, interpolate);
                if (evaluator == null) return new double?[fields.Length];
                try
                {
                    foreach (var (sMarker, sMin) in extraSentinels)
                    {
                        var sentinelValue = SampleField(evaluator, sMarker);
                        if (sentinelValue == 0 && sMin > 0)
                            return new double?[fields.Length];
                    }
                    // A native evaluator can return S_OK and a zero-filled row when the
                    // pressure/temperature extrema prove that row cannot be valid.
                    var row = new double?[fields.Length];
                    for (int k = 0; k < fields.Length; k++)
                    {
                        var field = fields[k];
                        var value = SampleField(evaluator, field.marker);
                        if (value == 0 && field.min > 0 && field.marker is 0 or 3)
                            return new double?[fields.Length];
                        row[k] = value;
                    }
                    return row;
                }
                finally { if (Marshal.IsComObject(evaluator)) Marshal.ReleaseComObject(evaluator); }
            }
            var samples = pointsMm.Select((p, i) => {
                var values = Evaluate(p);
                CheckFlow(values.Any(x => x != null), $"第 {i} 个测点无法求值。");
                return new { positionMm = p, valuesSI = values };
            }).ToArray();
            var goalCollection = Get(handler, "GetGoalsCalculationResults2");
            int historyCount = 0;
            var goals = FlowMembers(Get(goalCollection, "GetGoalsEnum"), rcws).Select(goal => {
                var values = historyLimit > 0 ? SwWorker.Items(InvokeCom(goal, "GetValues", rcws)) : [];
                var history = values.TakeLast(historyLimit).Select(TryToFiniteDouble).ToArray();
                historyCount += history.Length;
                CheckFlow(historyCount <= 65536, "目标历史过长，请减小 historyLimit。");
                return new GoalSeries((string)Get(goal, "GetGoalName"), Convert.ToInt32(Get(goal, "GetUnit")),
                    TryToFiniteDouble(Get(goal, "GetLastCalculatedValue")), values.Length, history);
            }).ToArray();
            var status = SolverStatus(path, model, configuration, iterations, goals);
            var sampledGrid = grid?.Export(markers, Evaluate, ct);
            var result = new { domainMm = hasBounds ? domain : null, catalog, grid = sampledGrid, engine = "solidworks_flow_simulation", path, model, configuration, cells, iterations,
                cpuSeconds = TryToFiniteDouble(Get(handler, "GetCPUTime")), goals, solver = status, fields, samples, interpolate,
                outputPath, note = "读取指定文件，不重新求解。坐标为 mm，场值为 SI，unit 为 Flow 枚举。测点值顺序同 fields。目标判据仅反映原生记录中的用户目标。" };
            if (outputPath != null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
                using var output = File.Open(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(bytes);
            }
            return result;
        }
        finally { CleanupNativeSession(null, false, null, false, nik, loaded, rcws); }
    }
}
