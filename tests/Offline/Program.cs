using SolidworksMcp;
using System.Text.Json;

static void Check(bool condition, string test)
{
    if (!condition) throw new Exception(test);
    Console.WriteLine($"PASS {test}");
}

foreach (int major in new[] {33, 34})
{
    var profile = SwProfile.For(major);
    Check(profile.Year == 1992 + major && profile.PlasticsProgId.EndsWith($".{major}")
        && profile.WrapperProgId.EndsWith($".{major}") && profile.DataFolder == $"SOLIDWORKS {profile.Year}",
        $"SW {profile.Year} profile");
}
try { SwProfile.For(35); throw new Exception("Unknown version accepted"); }
catch (NotSupportedException) { Check(true, "Unknown version rejected"); }

static JsonElement Run(double inlet, double outlet, double power, bool history = true)
{
    var geometry = new FlowGeometryMetrics("part", 0,0,0, .04,.04,.2, .04,.04,.2,
        .00032,.00025,.035,.02,.2,Math.PI*.0001,.01257,.0016,.01,[0,0,1],null,"fixture");
    var project = new FlowProjectState("test", FlowProjectSettings.CreateDefault()
        with { Fluid = power == 0 ? "Water" : "Air" });
    project.BoundaryConditions.Add(new("in", FlowBcKind.InletMassFlow, inlet, null,null,null,[]));
    project.BoundaryConditions.Add(new("out", FlowBcKind.OutletMassFlow, outlet, null,null,null,[]));
    if (power > 0)
        project.BoundaryConditions.Add(new("power", FlowBcKind.TotalHeatFlow, power, null,null,null,[]));
    return JsonSerializer.SerializeToElement(FlowHydraulicThermalSolver.Solve(
        "fixture", project, geometry, FlowNativeProbeResult.Local, true, history));
}

Check(Run(.1,.1,0).GetProperty("converged").GetBoolean(), "Balanced control");
try { Run(.1,.2,0); throw new Exception("Conflicting flows accepted"); }
catch (ArgumentException ex) { Check(ex.Message.Contains("质量流量冲突"), "Reject conflicting 0.1 / 0.2 kg/s"); }
var balance = Run(.1,.100000001,0).GetProperty("boundaryBalance");
Check(balance.GetProperty("massImbalanceKgS").GetDouble() < 0, "Report signed imbalance below tolerance");
foreach (double power in new[] {800d, 1400d})
{
    var result = Run(.001,.001,power,power == 800);
    double residual = result.GetProperty("bulkTempResidualK").GetDouble();
    Check(!result.GetProperty("converged").GetBoolean() && residual > .001 &&
        result.GetProperty("stopReason").GetString() == "iteration_limit" &&
        result.GetProperty("goals").EnumerateArray().All(g => !g.GetProperty("converged").GetBoolean()),
        $"{power} W residual {residual:G6} K");
}
