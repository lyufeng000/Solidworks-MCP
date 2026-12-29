using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

internal sealed class CamGougeException(int gouges, int undercuts)
    : InvalidOperationException($"CAM_GOUGE_BLOCKED 过切 {gouges} 处，未切 {undercuts} 处，已中止后处理。")
{
    internal int Gouges => gouges;
    internal int Undercuts => undercuts;
}

public sealed partial class SwWorker
{
    internal sealed record CamOptions(double[]? OffsetsMm, int? Setup, int? Operation, string? OperationName,
        double? SpindleRpm, double? FeedZMmMin, double? FeedXYMmMin, string? OutputDirectory, string? Controller,
        int? DbType, int? TechDbId, int? Station, string? ToolId, double? DiameterMm, string? Query, int Offset, int Limit);

    static IEnumerable<object> CamItems(object? collection)
    {
        if (collection == null) yield break;
        int count = Convert.ToInt32(ReadMember(collection, "Count"));
        Need(count is >= 0 and <= 4096, "CAM 集合计数异常。");
        for (int i = 0; i < count; i++) yield return ReadMember(collection, "Item", i);
    }

    static IEnumerable<(int setup, int index, object operation)> CamOperations(object machine)
    {
        int setup = 0;
        foreach (var group in CamItems(Dispatch(machine, "IGetEnumOpSetups")))
        {
            int index = 0;
            foreach (var operation in CamItems(Dispatch(group, "IGetEnumOperations")))
                yield return (setup, index++, operation);
            setup++;
        }
    }

    static string CamText(object obj, string member) => Convert.ToString(Dispatch(obj, member), CultureInfo.InvariantCulture) ?? "";
    static double CamNumber(object obj, string member) => Convert.ToDouble(ReadMember(obj, member), CultureInfo.InvariantCulture);
    static bool CamFlag(object obj, string member) => Convert.ToBoolean(ReadMember(obj, member), CultureInfo.InvariantCulture);

    static object CamTools(string document, object machine)
    {
        var crib = ReadMember(machine, "IGetToolcrib");
        var tools = CamItems(Dispatch(crib, "GetAllTools")).Select(CamToolInfo).ToArray();
        var used = CamItems(Dispatch(machine, "IGetEnumUsedTools")).Select(CamToolInfo).ToArray();
        return new { action = "tools", document, name = CamText(crib, "GetToolCribName"),
            stations = ReadMember(crib, "NumStations"), tools, used, controller = CamText(machine, "GetController") };
    }

    static object CamStock(string document, IModelDoc2 part, object machine, double[]? requested)
    {
        var stock = ReadMember(machine, "IGetWorkpiece");
        var mill = Required<ICWMillWorkpiece>(stock, "铣削毛坯 ICWMillWorkpiece");
        int type = mill.GetMillWorkpieceType();
        if (requested != null)
        {
            Need(type == 1 && !CamOperations(machine).Any(), "仅允许在生成工序前修改已有包围盒毛坯。");
            Need(requested.Length == 6 && requested.All(x => double.IsFinite(x) && x >= 0),
                "offsetsMm 须为 +X,+Y,+Z,-X,-Y,-Z 六个非负余量。");
            var q = requested;
            Need(mill.DefineWorkpieceAsBoundingBox(q[0], q[1], q[2], q[3], q[4], q[5],
                q[0] == q[3], q[1] == q[4], q[2] == q[5]), "CAM 未接受毛坯余量。");
            type = mill.GetMillWorkpieceType();
        }
        double[]? offsetsMm = null;
        bool[]? uniform = null;
        if (type == 1)
        {
            mill.GetOffset(out var x, out var y, out var z, out var nx, out var ny, out var nz, out var ux, out var uy, out var uz);
            offsetsMm = [x,y,z,nx,ny,nz];
            uniform = [ux,uy,uz];
        }
        if (requested != null)
        {
            Need(offsetsMm != null && offsetsMm.Zip(requested).All(v => Math.Abs(v.First - v.Second) < 1e-6),
                "CAM 毛坯回读不符，请先复核当前设置。");
            part.SetSaveFlag();
        }
        // Despite document-unit offsets the bounding box itself is always returned in metres.
        Need(mill.GetBoundingBoxSize(out var x0, out var y0, out var z0, out var x1, out var y1, out var z1), "毛坯包围盒不可用。");
        return new { action = requested == null ? "stock" : "set-stock", document, type,
            material = CamText(stock, "Material"), offsetsMm, uniform,
            boundsMm = new[] {x0,y0,z0,x1,y1,z1}.Select(x => x * 1000).ToArray(),
            sizeMm = new[] {(x1-x0)*1000,(y1-y0)*1000,(z1-z0)*1000} };
    }

    sealed record CamCut(int Method, double SpindleRpm, double FeedZ, bool ZIsPercent, double FeedXYMmMin, bool Locked);
    static CamCut CamReadCut(ICWNCParam4 nc)
    {
        nc.GetZFeedrate2(out var z, out var percent);
        return new(nc.GetSpeedFeedMethod(), nc.GetSpndlSpeed(), z, percent, nc.ReadXYFeed(), nc.GetIsLockSpindleSpeed());
    }

    static ICWNCParam4? CamNc(object operation) => (operation as ICWMillOperation)?.IGetNCParam() as ICWNCParam4;

    static object CamSetCut(string document, IModelDoc2 part, object cw, object machine, CamOptions args)
    {
        Need(args.SpindleRpm > 0 && args.FeedZMmMin > 0 && args.FeedXYMmMin > 0 &&
            new[] { args.SpindleRpm, args.FeedZMmMin, args.FeedXYMmMin }.All(n => double.IsFinite(n!.Value)),
            "必须提供正的 spindleRpm、feedZMmMin 和 feedXYMmMin。");
        ICWNCParam4 Lookup(object machine) => Required<ICWNCParam4>(
            CamNc(CamTarget(machine, args)), "铣削工序 ICWNCParam4");
        var nc = Lookup(machine);
        var before = CamReadCut(nc);
        Need(!before.Locked, "工序转速已锁定。");
        // CW_FEED_SPEED_BY_OPERATION resets derived feed/tooth. Editing the tool alone can
        // leave the technology database in control of the speeds emitted by PostProcess.
        nc.SetSpeedFeedMethod(0);
        nc.SetSpndlSpeed(args.SpindleRpm!.Value);
        nc.WriteXYFeed(args.FeedXYMmMin!.Value);
        nc.SetZFeedrate(args.FeedZMmMin!.Value, false);
        part.SetSaveFlag();
        Dispatch(cw, "ActiveDocGTP");
        var after = CamReadCut(Lookup(ReadMember(ReadMember(cw, "IGetActiveDoc"), "IGetMachine")));
        Need(after.Method == 0 && !after.ZIsPercent &&
            Math.Abs(after.SpindleRpm - args.SpindleRpm.Value) < 1e-5 &&
            Math.Abs(after.FeedZ - args.FeedZMmMin.Value) < 1e-5 &&
            Math.Abs(after.FeedXYMmMin - args.FeedXYMmMin.Value) < 1e-5,
            "刀路重新生成后参数回读不符。工序可能已有更改，复核 operations 后再继续。");
        part.SetSaveFlag();
        return new { action = "set-cut", document, args.Setup, args.Operation, args.OperationName, before, after };
    }

    static double[] CamExtents(object op)
    {
        var args = Enumerable.Repeat<object>(double.NaN, 6).ToArray();
        var modifier = new ParameterModifier(args.Length);
        for (int i = 0; i < args.Length; i++) modifier[i] = true;
        op.GetType().InvokeMember("GetToolpathExtents", BindingFlags.InvokeMethod, null,
            op, args, [modifier], CultureInfo.InvariantCulture, null);
        double[] ext = args.Select(x => Convert.ToDouble(x, CultureInfo.InvariantCulture)).ToArray();
        // CAM returns the min/max pair of each axis consecutively in setup coordinates.
        return [ext[0],ext[2],ext[4],ext[1],ext[3],ext[5]];
    }

    static object CamPaths(string document, IModelDoc2 part, object active, object machine, string action, CamOptions args)
    {
        var ops = CamOperations(machine).Select(row => {
            var op = row.operation;
            var suppressed = CamFlag(op, "Suppressed");
            var postOnly = CamFlag(op, "IsPostOperation");
            var cutting = !suppressed && !postOnly;
            var generated = cutting && CamFlag(op, "GetIsToolpathGenerated");
            var tool = cutting ? Dispatch(op, "IGetTool") : null;
            var nc = cutting ? CamNc(op) : null;
            var segments = generated ? Convert.ToInt32(ReadMember(op, "NumTotalSegments")) : 0;
            var lengthMm = generated ? CamNumber(op, "ToolpathTotalLength") * 1000 : 0;
            var time = generated ? CamNumber(op, "ToolpathTotalTime") : 0;
            var boundsMm = generated ? CamExtents(op) : null;
            var valid = generated && segments > 0 && tool != null &&
                double.IsFinite(time) && time > 0 && double.IsFinite(lengthMm) && lengthMm > 0 &&
                boundsMm != null && boundsMm.All(double.IsFinite) &&
                Enumerable.Range(0,3).All(i => boundsMm[i] <= boundsMm[i+3]);
            return new { row.setup, operation = row.index, operationName = CamText(op, "GetName"),
                suppressed, postOnly, cutting, generated, segments, lengthMm, time, boundsMm, valid,
                tool = tool == null ? null : CamToolInfo(tool), cut = nc == null ? null : CamReadCut(nc) };
        }).ToArray();
        bool verified = ops.Any(x => x.cutting) && ops.Where(x => x.cutting).All(x => x.valid);
        var controller = CamText(machine, "GetController");
        const string scope = "仅检查原生刀路状态、刀具、段数、长度、时间和装夹坐标范围。未模拟碰撞、行程或控制器兼容性，禁止直接上机。";
        if (action is "operations" or "verify") return new { action, document, ops, verified, controller, scope };

        Need(verified, "存在未生成或无效刀路。请先检查 operations。");
        if (action == "simulate") return CamSimulate(document, part, active, args.OutputDirectory);
        Need(action == "post", "未知 CAM 刀路动作。");
        Need(!string.IsNullOrWhiteSpace(args.Controller) && string.Equals(controller, args.Controller, StringComparison.OrdinalIgnoreCase)
            && Path.IsPathFullyQualified(controller) && File.Exists(controller),
            "controller 必须与已读回的当前后处理器完整路径一致。");
        var folder = CamFolder(args.OutputDirectory);
        var difference = CamCompare(active, false);
        if (difference.Gouges != 0) throw new CamGougeException(difference.Gouges, difference.Undercuts);
        Directory.CreateDirectory(folder);
        string? controllerExt = TryReadControllerNcExtension(controller);
        string requestedPath = Path.Combine(folder, "SW_PROGRAM" + (controllerExt ?? ".nc"));
        string path;
        try
        {
            Dispatch(active, "PostProcess", requestedPath);
            path = ResolvePostProcessedNcFile(folder, requestedPath, controllerExt)
                ?? throw new InvalidOperationException("CAM 未在输出目录生成有效的 NC 文件。请检查后处理器和目录。");
        }
        catch
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder, false);
            }
            catch { }
            throw;
        }
        using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        file.Position = 0;
        var preview = new byte[Math.Min(file.Length, 256 * 1024)];
        file.ReadExactly(preview);
        var words = Regex.Matches(Encoding.ASCII.GetString(preview), @"(?i)(?<![A-Z])[GMSTF][-+]?[0-9]+(?:\.[0-9]*)?",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)).Select(m => m.Value).Distinct().Take(256).ToArray();
        return new { action, document, path, bytes = file.Length, sha256 = hash, controller, ops, verified,
            previewWords = words, previewBytes = preview.Length, files = Directory.GetFiles(folder), difference, scope = SimulationScope };
    }

    static string? TryReadControllerNcExtension(string controllerPath)
    {
        try
        {
            string pinf = Path.ChangeExtension(controllerPath, ".pinf");
            if (File.Exists(pinf))
            {
                string text = File.ReadAllText(pinf);
                var m = Regex.Match(text, @"(?im)(?:default\s+extension|nc\s+extension|file\s+extension)\s*[:=]\s*\.?([A-Za-z0-9]{1,8})\b");
                if (m.Success) return "." + m.Groups[1].Value.ToLowerInvariant();
            }
        }
        catch { }
        return null;
    }

    static string? ResolvePostProcessedNcFile(string folder, string requestedPath, string? controllerExt)
    {
        if (File.Exists(requestedPath) && new FileInfo(requestedPath).Length > 0)
            return requestedPath;

        var nonEmpty = Directory.GetFiles(folder)
            .Select(f => new FileInfo(f))
            .Where(fi => fi.Exists && fi.Length > 0)
            .ToArray();
        if (nonEmpty.Length == 0) return null;
        if (nonEmpty.Length == 1) return nonEmpty[0].FullName;

        static bool IsAuxFile(string ext) => ext is ".set" or ".log" or ".tmp" or ".bak" or ".err" or ".lst";
        var primary = nonEmpty.Where(fi => !IsAuxFile(fi.Extension.ToLowerInvariant())).ToArray();
        if (primary.Length == 1) return primary[0].FullName;

        if (!string.IsNullOrEmpty(controllerExt))
        {
            var byCtl = primary.Where(fi => fi.Extension.Equals(controllerExt, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (byCtl.Length == 1) return byCtl[0].FullName;
        }

        string stem = Path.GetFileNameWithoutExtension(requestedPath);
        var byStem = primary.Where(fi => Path.GetFileNameWithoutExtension(fi.Name).Equals(stem, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (byStem.Length == 1) return byStem[0].FullName;

        string[] knownNcExts = [".nc", ".tap", ".cnc", ".ngc", ".gcode", ".mpf", ".eia", ".prg", ".h", ".txt", ".iso", ".fan", ".min"];
        var byExt = primary.Where(fi => knownNcExts.Contains(fi.Extension.ToLowerInvariant())).ToArray();
        if (byExt.Length == 1) return byExt[0].FullName;

        return primary.Length > 0 ? primary.OrderByDescending(fi => fi.Length).First().FullName : null;
    }

    static object CamExtended(string document, IModelDoc2 part, object cw, object active, object machine,
        string action, bool confirm, CamOptions args)
    {
        Need(part.LengthUnit == 0 && CamFlag(cw, "GetUseDocumentUnit"), "请在毫米零件中启用 CAM 使用文档单位。");
        if (action == "library") return CamLibrary(document, cw, machine, args);
        if (action == "tools") return CamTools(document, machine);
        if (action == "stock") return CamStock(document, part, machine, null);
        if (action is "operations" or "verify") return CamPaths(document, part, active, machine, action, args);
        Need(confirm && !part.IsOpenedReadOnly(), "CAM 写入或后处理需要 confirm=true 和可写零件。");
        var silent = ReadMember(cw, "SilentMode");
        Exception? primaryError = null;
        try
        {
            Assign(cw, "SilentMode", true);
            Need(CamFlag(cw, "SilentMode"), "无法启用 CAM 静默模式。");
            return action switch {
                "add-tool" => CamAddTool(document, part, machine, args),
                "set-tool" => CamSetTool(document, part, cw, machine, args),
                "set-stock" => CamStock(document, part, machine, args.OffsetsMm ?? throw new ArgumentException("须指定 offsetsMm。")),
                "set-cut" => CamSetCut(document, part, cw, machine, args),
                "simulate" or "post" => CamPaths(document, part, active, machine, action, args),
                _ => throw new ArgumentException("未知 CAM 动作。")
            };
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            RunCleanup(primaryError, () => Assign(cw, "SilentMode", silent), "CAM SilentMode 状态恢复失败");
        }
    }
}
