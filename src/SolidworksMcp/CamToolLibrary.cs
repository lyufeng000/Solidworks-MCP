using System.Globalization;
using SolidWorks.Interop.sldworks;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    // CWDBToolType_e is a database category, not the ICWTool.ToolType enum.
    // TechDBID is local to a table and may be reused in a different category.
    static readonly Dictionary<int, string> CamCategories = new()
    {
        [1]="bore", [2]="drill", [3]="flat-mill", [4]="ball-mill", [5]="hog-nose-mill", [6]="ream",
        [7]="tap-cutting", [8]="tap-rolling", [9]="corner-rounding", [10]="center-drill",
        [11]="taper-flat", [12]="taper-ball", [13]="taper-hog", [14]="countersink",
        [15]="threadmill-single", [16]="threadmill-multi", [17]="dovetail", [18]="keyway",
        [19]="custom-mill", [20]="insert-holder", [21]="lollipop", [22]="face-mill", [23]="probe",
        [24]="barrel", [26]="assembly"
    };

    sealed record CamToolCard(double Station, int Type, int TechDbId, string Id, string Description, string Material,
        double DiameterMm, double ProtrusionMm);

    static int CamInteger(object obj, string name) => Convert.ToInt32(ReadMember(obj, name), CultureInfo.InvariantCulture);

    static CamToolCard CamToolInfo(object tool) => new(CamNumber(tool, "StnNo"), CamInteger(tool, "ToolType"),
        CamInteger(tool, "TechDBID"), CamText(tool, "ToolIdentifier"), CamText(tool, "GetToolInfoString"),
        CamText(tool, "ToolMaterial"), CamNumber(tool, "CutDiameter"), CamNumber(tool, "Protrusion"));

    static object CamDbTools(object machine, int type)
    {
        Need(CamCategories.ContainsKey(type), "请先用 library 查询可用 dbType。");
        return ReadMember(machine, "GetToolListFromDB", type);
    }

    static object CamLibrary(string document, object cw, object machine, CamOptions args)
    {
        if (args.DbType == null)
        {
            var type = CamInteger(machine, "MachType");
            var cribs = CamItems(Dispatch(cw, "GetToolcribsForActiveMachine", type))
                .Select(crib => new { name = CamText(crib, "GetToolCribName"), stations = CamInteger(crib, "NumStations") }).ToArray();
            var categories = CamCategories.Select(row => new { dbType = row.Key, name = row.Value,
                count = CamInteger(CamDbTools(machine, row.Key), "Count") }).ToArray();
            return new { action = "library", document, machineType = type, cribs, categories };
        }
        Need(args.Offset >= 0 && args.Limit is >= 1 and <= 200 && (args.DiameterMm == null ||
            args.DiameterMm >= 0 && double.IsFinite(args.DiameterMm.Value)), "刀具筛选需要非负直径、非负 offset 与 1..200 的 limit。");
        int code = args.DbType.Value;
        var items = CamItems(CamDbTools(machine, code)).Where(x =>
            (!args.TechDbId.HasValue || CamInteger(x, "TechDBID") == args.TechDbId) &&
            (!args.DiameterMm.HasValue || Math.Abs(CamNumber(x, "CutDiameter")-args.DiameterMm.Value) < 1e-6) &&
            (string.IsNullOrWhiteSpace(args.Query) || new[] {"ToolIdentifier", "ToolMaterial", "GetToolInfoString"}
                .Any(k => CamText(x, k).Contains(args.Query, StringComparison.OrdinalIgnoreCase)))).ToArray();
        var tools = items.Skip(args.Offset).Take(args.Limit).Select(x => {
            var card = CamToolInfo(x);
            return new {
                card.TechDbId, card.Type, card.Id, card.Description, card.Material, card.DiameterMm, card.ProtrusionMm,
                flutes = code is 2 or 3 or 4 or 5 or 10 ? (int?)CamInteger(x, "NoOfFlutes") : null,
                overallLengthMm = code is 3 or 4 or 5 ? CamNumber(x, "OverallLen") :
                    code is 2 or 10 ? (double?)CamNumber(x, "TotalLength") : null,
                cuttingLengthMm = code is 3 or 4 or 5 ? CamNumber(x, "EffCutlength") :
                    code is 2 or 10 ? (double?)CamNumber(x, "EffectiveLength") : null,
                tipAngleDeg = code is 2 or 10 ? (double?)CamNumber(x, "TipAngle") : null,
                endRadiusMm = code is 3 or 4 or 5 ? (double?)CamNumber(x, "EndRadius") : null
            };
        }).ToArray();
        return new { action = "library", document, args.DbType, category = CamCategories[code],
            total = items.Length, args.Offset, tools };
    }


    static object CamByStation(object crib, CamOptions args)
    {
        Need(args.Station >= 1 && args.Station <= CamInteger(crib, "NumStations") && args.TechDbId > 0,
            "需要有效刀位 station 与 techDbId。");
        var candidate = CamItems(Dispatch(crib, "GetAllTools")).SingleOrDefault(x => CamNumber(x, "StnNo") == args.Station);
        Need(candidate != null && CamInteger(candidate, "TechDBID") == args.TechDbId &&
            (args.ToolId == null || CamText(candidate, "ToolIdentifier") == args.ToolId),
            "刀位或刀具标识不一致，请先确认 tools。");
        return candidate!;
    }

    static object CamAddTool(string document, IModelDoc2 part, object machine, CamOptions args)
    {
        Need(args.DbType is >= 1 and <= 24 and not 20 && args.TechDbId > 0 &&
            !string.IsNullOrWhiteSpace(args.ToolId), "请用 library 选取单刀并同时指定 dbType、techDbId、toolId。");
        var crib = ReadMember(machine, "IGetToolcrib");
        var before = CamItems(Dispatch(crib, "GetAllTools")).ToArray();
        Need(args.Station >= 1 && args.Station <= CamInteger(crib, "NumStations") &&
            before.All(x => CamNumber(x, "StnNo") != args.Station), "刀位无效或已经被占用。");
        object Find() => CamItems(CamDbTools(machine, args.DbType!.Value))
            .SingleOrDefault(x => CamInteger(x, "TechDBID") == args.TechDbId && CamText(x, "ToolIdentifier") == args.ToolId)
            ?? throw new ArgumentException("未找到指定刀具，核对 dbType、techDbId 和 toolId。");
        var selected = Find();
        var source = CamToolInfo(selected);
        // Edit only the detached instance. Never call SaveTool or SaveToolCrib on the shared TechDB.
        Assign(selected, "StnNo", (double)args.Station!.Value);
        Dispatch(crib, "AddTool", selected);
        part.SetSaveFlag();
        var check = ReadMember(machine, "IGetToolcrib");
        var added = CamToolInfo(CamByStation(check, args));
        var count = CamItems(Dispatch(check, "GetAllTools")).Count();
        Need(count == before.Length+1 && added.Type == source.Type && added.Material == source.Material &&
            Math.Abs(added.DiameterMm-source.DiameterMm) < 1e-6 && CamToolInfo(Find()) == source,
            "文档刀库或技术数据库回读不一致，请复核 tools 及 library。");
        return new { action = "add-tool", document, args.DbType, added, count, documentOnly = true };
    }

    static object CamTarget(object machine, CamOptions args)
    {
        Need(args.Setup >= 0 && args.Operation >= 0 && !string.IsNullOrWhiteSpace(args.OperationName),
            "请先用 operations 核对 setup、operation 和 operationName。");
        var op = CamOperations(machine).SingleOrDefault(x => x.setup == args.Setup && x.index == args.Operation).operation;
        Need(op != null && CamText(op, "GetName") == args.OperationName && !CamFlag(op, "Suppressed") &&
            !CamFlag(op, "IsPostOperation"), "未匹配到启用的切削工序。请先核对 operations。");
        return op!;
    }

    static object CamSetTool(string document, IModelDoc2 part, object cw, object machine, CamOptions args)
    {
        var op = CamTarget(machine, args);
        var previousTool = ReadMember(op, "IGetTool");
        var before = CamToolInfo(previousTool);
        var selected = CamByStation(ReadMember(machine, "IGetToolcrib"), args);
        var tool = CamToolInfo(selected);
        Need(tool.Type == before.Type && !string.IsNullOrWhiteSpace(args.ToolId) && tool.Id == args.ToolId,
            "请提供相同刀具类型的 station、techDbId 和 toolId。");
        bool toolAssigned = false;
        try
        {
            Dispatch(op, "SetTool", selected);
            toolAssigned = true;
            part.SetSaveFlag();
            Dispatch(cw, "ActiveDocGTP");
            var check = CamTarget(ReadMember(ReadMember(cw, "IGetActiveDoc"), "IGetMachine"), args);
            var after = CamToolInfo(ReadMember(check, "IGetTool"));
            Need(after.Type == tool.Type && after.Id == tool.Id && after.Station == tool.Station &&
                after.TechDbId == tool.TechDbId && Math.Abs(after.DiameterMm-tool.DiameterMm) < 1e-6 &&
                CamFlag(check, "GetIsToolpathGenerated") && CamInteger(check, "NumTotalSegments") > 0,
                "换刀后刀具或刀路回读失败。请复核 operations，检查进给转速并重新仿真。");
            return new { action = "set-tool", document, args.Setup, args.Operation, args.OperationName, before, after,
                segments = CamInteger(check, "NumTotalSegments"), cut = CamNc(check) is { } nc ? CamReadCut(nc) : null };
        }
        catch (Exception ex) when (toolAssigned)
        {
            string rollbackNote = "原刀回滚未确认，请检查 operations。";
            try
            {
                var currentMachine = ReadMember(ReadMember(cw, "IGetActiveDoc"), "IGetMachine");
                var rollbackOp = CamTarget(currentMachine, args);
                var crib = ReadMember(currentMachine, "IGetToolcrib");
                var origTool = CamItems(Dispatch(crib, "GetAllTools")).FirstOrDefault(t =>
                    CamNumber(t, "StnNo") == before.Station &&
                    CamInteger(t, "TechDBID") == before.TechDbId &&
                    CamText(t, "ToolIdentifier") == before.Id) ?? previousTool;
                Dispatch(rollbackOp, "SetTool", origTool);
                Dispatch(cw, "ActiveDocGTP");
                var restoredOp = CamTarget(ReadMember(ReadMember(cw, "IGetActiveDoc"), "IGetMachine"), args);
                var restored = CamToolInfo(ReadMember(restoredOp, "IGetTool"));
                if (restored.Station == before.Station && restored.TechDbId == before.TechDbId && restored.Id == before.Id)
                    rollbackNote = "已自动回滚至原刀具并重算刀路。";
            }
            catch (Exception rbEx)
            {
                rollbackNote = $"原刀回滚失败：{rbEx.Message}。";
            }
            throw new InvalidOperationException($"{ex.Message} {rollbackNote}", ex);
        }
    }
}
