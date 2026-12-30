using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
#if !OFFLINE_TESTS
using ModelContextProtocol.Server;
#endif

namespace SolidworksMcp.Cli;

internal sealed record GroupInfo(string Name, string Title, string Description);

internal sealed record ParamDescriptor(
    string Name,
    string Flag,
    string NormalizedKey,
    Type ClrType,
    string TypeDisplay,
    bool Required,
    bool HasDefault,
    object? DefaultValue,
    string Description,
    string[] Aliases)
{
    public bool IsBool => ClrType == typeof(bool) || ClrType == typeof(bool?);
    public bool IsJsonElement => ClrType == typeof(JsonElement) || ClrType == typeof(JsonElement?);
    public bool IsArray => ClrType.IsArray;
}

internal sealed record ToolDescriptor(
    string Group,
    string Action,
    string LegacyName,
    string ShortSummary,
    string Description,
    bool ReadOnly,
    bool Destructive,
    MethodInfo Method,
    ParamDescriptor[] Parameters,
    bool IsCaptureTool = false)
{
    public string FullCommand => $"{Group} {Action}";
}

internal static class ToolRegistry
{
    public static readonly GroupInfo[] Groups =
    [
        new("daemon", "守护进程", "管理热驻留命名管道守护进程（status / orphans / start / stop / restart / serve）"),
        new("doc", "会话与文档", "会话、插件、常驻桥接/撤销/追踪、文档、工程图视图和标注、事件与覆盖统计"),
        new("sketch", "草图", "二维草图与三维点线、样条曲线、几何关系、驱动尺寸与完全定义"),
        new("feature", "三维特征", "特征树、基准面、实体建模、ScanTo3D 网格重建与 FeatureWorks 特征识别"),
        new("asm", "装配体", "组件、定位、配合、干涉检查、Toolbox 标准件与 Routing 管路和线束"),
        new("view", "视图与核验", "视图截图、几何查询、重建验证、曲线偏差和 Visualize 渲染与动画"),
        new("select", "选择与底层 API", "读写选择集、持久引用创建/恢复，以及原生 COM API 检索/描述/调用逃生舱"),
        new("inspect", "工艺与质量分析", "DFM、DFMXpress、Inspection、几何分析、规范、DimXpert 与 TolAnalyst"),
        new("sim", "仿真与工程核算", "Simulation FEA、Motion、Flow、Plastics、CAM、Costing 与 Sustainability"),
        new("batch", "声明式批处理", "单次管道往返连续执行多步建模/核验流程，支持 $stepId.path 返回值插值")
    ];

    public static GroupInfo? GetGroup(string group) =>
        Groups.FirstOrDefault(g => g.Name.Equals(group, StringComparison.OrdinalIgnoreCase));

    internal static readonly Dictionary<string, (string Group, string Action, string Summary)> LegacyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sw_drawing"] = ("doc", "drawing", "工程图视图、剖视、局部放大、自动排版与尺寸"),
        ["sw_drawing_annotation"] = ("doc", "drawing-annotation", "明细表、技术要求与模型尺寸公差"),
        ["sw_events"] = ("doc", "events", "订阅或读取应用、文档及活动视图事件"),
        ["sw_docmgr"] = ("doc", "headless", "SwDocumentMgr 无头文档属性、配置、引用、BOM 与缩略图读写（不启动 SW）"),
        ["sw_bridge"] = ("doc", "bridge", "常驻进程内桥接器状态、B-Rep/装配位姿批读、事务撤销与跨重建拓扑追踪"),
        ["sw_coverage"] = ("doc", "coverage", "查询当前服务的工具调用成功与失败统计"),
        ["sw_inspection_project"] = ("inspect", "inspection", "创建 Inspection 项目、提取特征并生成气泡"),
        ["sw_cam"] = ("sim", "cam", "查 CAM 技术数据库、换刀、设置毛坯和工序、仿真过切与未切、离线后处理"),
        ["sw_visualize"] = ("view", "visualize", "编辑 Visualize 外观/场景/灯光/相机，导出工程、图像和动画"),
        ["sw_dfmxpress"] = ("inspect", "dfmxpress", "按 DFMXpress 配置独立检查孔径、孔口、孔底与部分孔"),
        ["sw_flow_feature"] = ("sim", "flow-feature", "按面句柄添加 Flow 边界、局部网格和面目标"),
        ["sw_flow_results"] = ("sim", "flow-results", "读取 FLD 场量与目标历史、核对判据，提取测点和规则网格"),
        ["sw_flow_project"] = ("sim", "flow-project", "用模板创建或克隆 Flow 工程，调整网格、边界和计算域"),
        // doc
        ["sw_capabilities"] = ("doc", "capabilities", "读取本机接口库覆盖统计、单位约定与协作规范"),
        ["sw_addins"] = ("doc", "addins", "查询和连接插件、请求 Simulation 许可、查询或临时停用与恢复 CAM"),
        ["sw_connect"] = ("doc", "connect", "连接或按需启动 SOLIDWORKS 实例（支持多实例寻址）"),
        ["sw_session_status"] = ("doc", "status", "独立于 COM 队列查看进程、全部实例与可见弹窗"),
        ["sw_documents"] = ("doc", "list", "列出打开文档、活动草图、选中数与会话句柄"),
        ["sw_document_new"] = ("doc", "new", "新建 part / assembly / drawing 文档"),
        ["sw_document_open"] = ("doc", "open", "打开本地 .sldprt / .sldasm / .slddrw 文档"),
        ["sw_document_activate"] = ("doc", "activate", "显式激活目标文档（无重建弹窗）"),
        ["sw_document_save"] = ("doc", "save", "保存原生文件或导出 STEP / STL / IGES / PDF / DXF 等"),
        ["sw_document_close"] = ("doc", "close", "关闭指定文档（可选 release-process 释放空闲进程）"),

        // sketch (8)
        ["sw_sketch_begin"] = ("sketch", "begin", "进入二维草图或模型坐标系三维草图"),
        ["sw_sketch_entities"] = ("sketch", "entities", "按局部 mm 坐标批量创建直线/中心线/矩形/圆/圆弧"),
        ["sw_sketch_spline"] = ("sketch", "spline", "在活动草图创建三次非有理 B-spline 样条曲线"),
        ["sw_sketch_relation"] = ("sketch", "relation", "添加几何约束关系（水平/竖直/重合/相切/同心/对称等）"),
        ["sw_dimension_add"] = ("sketch", "dim-add", "为选择实体添加驱动尺寸并读回校验"),
        ["sw_dimension_set"] = ("sketch", "dim-set", "按尺寸名修改驱动值并重建验证"),
        ["sw_sketch_fully_define"] = ("sketch", "fully-define", "以基准或原点自动补齐尺寸至完全定义（status=3）"),
        ["sw_sketch_end"] = ("sketch", "end", "结束当前草图并返回草图特征句柄及约束状态"),

        // feature (10)
        ["sw_features"] = ("feature", "list", "读取特征树（含子特征、错误码、草图约束与尺寸）"),
        ["sw_reference_plane"] = ("feature", "plane", "相对基准面或平面创建偏置参考基准面"),
        ["sw_extrude"] = ("feature", "extrude", "拉伸凸台或拉伸切除（支持 blind / mid_plane / through_all）"),
        ["sw_revolve"] = ("feature", "revolve", "按草图与中心轴创建旋转凸台或旋转切除"),
        ["sw_fillet"] = ("feature", "fillet", "为指定边句柄创建等半径圆角（切线传播）"),
        ["sw_chamfer"] = ("feature", "chamfer", "为指定边句柄创建距离-角度倒角"),
        ["sw_linear_pattern"] = ("feature", "linear-pattern", "特征一维或二维线性阵列"),
        ["sw_circular_pattern"] = ("feature", "circular-pattern", "特征绕轴圆周阵列"),
        ["sw_sweep"] = ("feature", "sweep", "实体扫描（native / analytic / polynomial 扭转扫描）"),
        ["sw_loft"] = ("feature", "loft", "实体放样（smooth / sectionwise / analytic 解析放样）"),

        // asm (6)
        ["sw_component_add"] = ("asm", "add", "在装配体中插入零件或子装配并定位"),
        ["sw_components"] = ("asm", "list", "列出装配组件句柄、约束状态、变换矩阵与源文档"),
        ["sw_component_transform"] = ("asm", "transform", "设置浮动组件精确平移与 3x3 旋转矩阵"),
        ["sw_component_entity"] = ("asm", "entity", "将零件面/边映射为装配上下文实体句柄"),
        ["sw_mate_add"] = ("asm", "mate", "为两个装配上下文实体添加配合约束"),
        ["sw_interference"] = ("asm", "interference", "整装配干涉、配置、组件清单与指定零件间隙"),

        // view (4)
        ["sw_view_capture"] = ("view", "capture", "输出标准视图 PNG 落盘并返回路径与尺寸（不吐 base64）"),
        ["sw_geometry"] = ("view", "geometry", "分页查询 bodies / faces / edges 几何与包围盒"),
        ["sw_validate"] = ("view", "validate", "重建、草图角色、实体、尺寸与孔位验收"),
        ["sw_curve_check"] = ("view", "curve-check", "采样核验草图曲线到实体边/面的几何偏差"),

        // select (7)
        ["sw_select"] = ("select", "select", "只读读取用户当前选中集，或按句柄精确设置选择集"),
        ["sw_reference_create"] = ("select", "ref-create", "为面/边创建可跨会话保存的 base64 持久引用"),
        ["sw_reference_resolve"] = ("select", "ref-resolve", "在目标文档中将持久引用恢复为当前实体句柄"),
        ["sw_api_search"] = ("select", "api-search", "分页检索本机全部 SOLIDWORKS COM 接口/方法/枚举"),
        ["sw_api_describe"] = ("select", "api-describe", "读取接口或枚举的真实签名、out/ref 与官方帮助链接"),
        ["sw_api_invoke"] = ("select", "api-invoke", "调用受限 COM 方法或读写属性（SI 单位）"),
        ["sw_array_read"] = ("select", "array-read", "分页读取超 200 项的 API 返回数组句柄"),

        // inspect (12)
        ["sw_dfm_check"] = ("inspect", "dfm", "CNC、注塑、钣金与 FDM 分工艺筛查"),
        ["sw_undercut_check"] = ("inspect", "undercut", "双向射线脱模倒扣与候选开模方向检查"),
        ["sw_symmetry_check"] = ("inspect", "symmetry", "零件镜面对称与旋转对称性体积/拓扑核验"),
        ["sw_geometry_analysis"] = ("inspect", "geometry-analysis", "短边、小面、狭长面、刀刃角与内核 Check3 缺陷扫描"),
        ["sw_thickness_analysis"] = ("inspect", "thickness", "零件薄壁/厚壁分布与风险面分析，原生检查每种模式最多调用 8 次（含首次）"),
        ["sw_compare_documents"] = ("inspect", "compare", "双零件特征参数与布尔体积差异对比"),
        ["sw_draft_analysis"] = ("inspect", "draft", "开模拔模角分布与跨立面分类检查"),
        ["sw_hole_alignment"] = ("inspect", "hole-alignment", "装配体跨组件孔轴线同轴偏心与夹角检查"),
        ["sw_curvature_check"] = ("inspect", "curvature", "曲面主曲率与最小加工圆角半径检查"),
        ["sw_design_checker"] = ("inspect", "design-checker", "ISO/GB/ANSI 工程规范与模型合规检查"),
        ["sw_dimxpert"] = ("inspect", "dimxpert", "DimXpert 智能基准、尺寸与形位公差管理"),
        ["sw_routing"] = ("asm", "routing", "管路、线束、连接点、导线自动布设和 PCF 导出"),
        ["sw_toolbox"] = ("asm", "toolbox", "Toolbox 标准与规格查询、独立配置、识别安装孔及自动配合"),
        ["sw_featureworks"] = ("feature", "recognize", "读取特征，独立重建拉伸、台阶、回转件和复合孔"),
        ["sw_scanto3d"] = ("feature", "scan", "ScanTo3D 网格导入导出、规则拟合与自适应双三次曲面重建"),
        ["sw_motion_legacy"] = ("sim", "motion-legacy", "读取旧版 Motion 运行对象、活动装配体和机构状态"),
        ["sw_tolanalyst_study"] = ("inspect", "tol-study", "映射 DimXpert 装配面及调用 TolAnalyst 原厂引擎求解平面尺寸链"),
        ["sw_tolanalyst"] = ("inspect", "tolanalyst", "1D/3D 公差链叠加、最坏偏差与良率估算"),

        // sim (14)
        ["sw_simulation"] = ("sim", "fea", "读取 Simulation FEA 算例、网格、材料与云图状态"),
        ["sw_simulation_setup"] = ("sim", "fea-setup", "创建/配置 FEA 算例、材料、约束与载荷"),
        ["sw_simulation_run"] = ("sim", "fea-run", "生成 FEA 网格并运行静力/模态/屈曲/热求解"),
        ["sw_simulation_results"] = ("sim", "fea-results", "提取 FEA 应力/位移/安全系数/模态/热结果并激活云图"),
        ["sw_simulation_advanced"] = ("sim", "fea-advanced", "7 类高级仿真：跌落/非线性/动力学/疲劳/压力容器/拓扑/优化"),
        ["sw_motion"] = ("sim", "motion", "读取装配体运动算例与马达/弹簧/接触特征"),
        ["sw_motion_setup"] = ("sim", "motion-setup", "创建/配置运动算例及马达、引力、弹簧、阻尼、3D 接触"),
        ["sw_motion_run"] = ("sim", "motion-run", "求解运动算例并提取位移/速度/力矩/反力时间序列"),
        ["sw_flow"] = ("sim", "flow", "管理与配置 Flow Simulation CFD 算例与流体物性"),
        ["sw_flow_setup"] = ("sim", "flow-setup", "配置 CFD 边界条件、工程目标（Goals）与网格"),
        ["sw_flow_run"] = ("sim", "flow-run", "执行 CFD 网格与求解并提取压降/流速/传热结果"),
        ["sw_plastics_study"] = ("sim", "plastics-study", "读取和预检 Plastics 算例，生成 BatchSW 批处理任务"),
        ["sw_plastics"] = ("sim", "plastics", "Plastics 注塑填充/保压/冷却/翘曲仿真与材料库检索"),
        ["sw_costing"] = ("sim", "costing", "Costing 加工/钣金/注塑/3D 打印制造成本核算"),
        ["sw_sustainability"] = ("sim", "sustainability", "Sustainability 生命周期碳足迹与环保 LCA 评估")
    };

#if !OFFLINE_TESTS
    static readonly Lazy<RegistryCache> Cache = new(BuildCache, LazyThreadSafetyMode.ExecutionAndPublication);

    sealed class RegistryCache
    {
        public required ToolDescriptor[] All { get; init; }
        public required Dictionary<string, ToolDescriptor> ByGroupAction { get; init; }
        public required Dictionary<string, ToolDescriptor> ByLegacy { get; init; }
        public required Dictionary<string, ToolDescriptor[]> ByGroup { get; init; }
    }

    public static IReadOnlyList<ToolDescriptor> AllTools => Cache.Value.All;

    public static ToolDescriptor[] GetToolsInGroup(string group) =>
        Cache.Value.ByGroup.TryGetValue(group, out var list) ? list : [];

    public static ToolDescriptor? Resolve(string group, string action) =>
        Cache.Value.ByGroupAction.TryGetValue($"{group} {action}", out var tool) ? tool : null;

    public static ToolDescriptor? ResolveLegacy(string legacyName) =>
        Cache.Value.ByLegacy.TryGetValue(legacyName, out var tool) ? tool : null;

    public static ToolDescriptor? ResolveCommandString(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var trimmed = cmd.Trim();
        if (trimmed.StartsWith("sw ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..].Trim();

        if (Cache.Value.ByLegacy.TryGetValue(trimmed, out var legacy))
            return legacy;

        var parts = trimmed.Split([' ', '\t', '.', '/', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
        {
            if (Cache.Value.ByGroupAction.TryGetValue($"{parts[0]} {parts[1]}", out var found))
                return found;
        }
        else if (parts.Length == 1 && parts[0].Equals("select", StringComparison.OrdinalIgnoreCase))
        {
            return Resolve("select", "select");
        }
        return null;
    }

    public static IReadOnlyList<ToolDescriptor> Search(string keyword)
    {
        var tokens = (keyword ?? "").Split([' ', '\t', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return AllTools;

        return AllTools
            .Select(t => (Tool: t, Score: ScoreTool(t, tokens)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Tool.Group, StringComparer.Ordinal)
            .ThenBy(x => x.Tool.Action, StringComparer.Ordinal)
            .Select(x => x.Tool)
            .ToArray();
    }

    static int ScoreTool(ToolDescriptor t, string[] tokens)
    {
        int total = 0;
        foreach (var tok in tokens)
        {
            int best = 0;
            if (t.FullCommand.Contains(tok, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 10);
            if (t.LegacyName.Contains(tok, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 9);
            if (t.ShortSummary.Contains(tok, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 7);
            if (t.Description.Contains(tok, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 4);
            if (t.Parameters.Any(p => p.Name.Contains(tok, StringComparison.OrdinalIgnoreCase)
                                   || p.Flag.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                best = Math.Max(best, 3);
            if (best == 0) return 0;
            total += best;
        }
        return total;
    }
#else
    static readonly Dictionary<string, ToolDescriptor> OfflineCommands = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ToolDescriptor> AllTools =>
        OfflineCommands.Values.Distinct().ToArray();

    public static ToolDescriptor[] GetToolsInGroup(string group) =>
        AllTools.Where(t => t.Group.Equals(group, StringComparison.OrdinalIgnoreCase)).ToArray();

    public static ToolDescriptor? Resolve(string group, string action) =>
        OfflineCommands.TryGetValue($"{group} {action}", out var tool) ? tool : null;

    public static ToolDescriptor? ResolveLegacy(string legacyName) =>
        OfflineCommands.TryGetValue(legacyName, out var tool) ? tool : null;

    public static IReadOnlyList<ToolDescriptor> Search(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return AllTools;
        return AllTools.Where(t =>
            t.FullCommand.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || t.LegacyName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || t.ShortSummary.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public static void RegisterOfflineTools(IEnumerable<ToolDescriptor> tools)
    {
        OfflineCommands.Clear();
        foreach (var tool in tools)
        {
            OfflineCommands[tool.FullCommand] = tool;
            if (!string.IsNullOrWhiteSpace(tool.LegacyName))
                OfflineCommands[tool.LegacyName] = tool;
        }
    }

    public static ToolDescriptor? ResolveCommandString(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var trimmed = cmd.Trim();
        if (trimmed.StartsWith("sw ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..].Trim();
        if (OfflineCommands.TryGetValue(trimmed, out var exact))
            return exact;
        var parts = trimmed.Split([' ', '\t', '.', '/', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && OfflineCommands.TryGetValue($"{parts[0]} {parts[1]}", out var found))
            return found;
        return null;
    }
#endif

    public static JsonObject BuildSchemaJson(ToolDescriptor tool)
    {
        var paramsArr = new JsonArray();
        var exampleArgs = new JsonObject();
        var cliParts = new List<string> { "sw", tool.Group, tool.Action };

        foreach (var p in tool.Parameters)
        {
            var pObj = new JsonObject
            {
                ["name"] = p.Name,
                ["flag"] = p.Flag,
                ["type"] = p.TypeDisplay,
                ["required"] = p.Required,
                ["description"] = p.Description
            };
            if (p.HasDefault)
                pObj["default"] = p.DefaultValue == null ? null : JsonSerializer.SerializeToNode(p.DefaultValue, CliJson.Compact);
            if (p.Aliases.Length > 0)
                pObj["aliases"] = new JsonArray(p.Aliases.Select(a => JsonValue.Create(a)).ToArray<JsonNode?>());
            paramsArr.Add(pObj);

            if (p.Required)
            {
                exampleArgs[p.Name] = ExampleJsonValue(p);
                cliParts.Add(p.Flag);
                cliParts.Add(ExampleCliValue(p));
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["command"] = tool.FullCommand,
            ["group"] = tool.Group,
            ["action"] = tool.Action,
            ["legacy"] = tool.LegacyName,
            ["readOnly"] = tool.ReadOnly,
            ["destructive"] = tool.Destructive,
            ["summary"] = tool.ShortSummary,
            ["description"] = tool.Description,
            ["parameters"] = paramsArr,
            ["cliExample"] = string.Join(' ', cliParts),
            ["jsonExample"] = exampleArgs
        };
    }

    static JsonNode ExampleJsonValue(ParamDescriptor p)
    {
        if (p.Name.Equals("document", StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith("document", StringComparison.OrdinalIgnoreCase))
            return JsonValue.Create("sw:<session>:1")!;
        if (p.Name.Equals("kind", StringComparison.OrdinalIgnoreCase))
            return JsonValue.Create("part")!;
        if (p.ClrType == typeof(bool) || p.ClrType == typeof(bool?))
            return JsonValue.Create(true)!;
        if (p.ClrType == typeof(int) || p.ClrType == typeof(int?))
            return JsonValue.Create(1)!;
        if (p.ClrType == typeof(long) || p.ClrType == typeof(long?))
            return JsonValue.Create(1L)!;
        if (p.ClrType == typeof(double) || p.ClrType == typeof(double?))
            return JsonValue.Create(10.0)!;
        if (p.ClrType == typeof(double[]))
            return new JsonArray(0, 0, 0);
        if (p.ClrType == typeof(double[][]))
            return new JsonArray(new JsonArray(0, 0), new JsonArray(10, 5), new JsonArray(20, 0));
        if (p.ClrType == typeof(int[]))
            return new JsonArray(2, 4);
        if (p.ClrType == typeof(string[]))
            return new JsonArray("sw:<session>:2");
        if (p.ClrType == typeof(string[][]))
            return new JsonArray(new JsonArray("A", "B"));
        if (p.IsJsonElement)
            return p.Name.Equals("entities", StringComparison.OrdinalIgnoreCase)
                ? new JsonArray(new JsonObject { ["kind"] = "rectangle", ["start"] = new JsonArray(-10, -10), ["end"] = new JsonArray(10, 10) })
                : new JsonObject();
        return JsonValue.Create($"<{p.Name}>")!;
    }

    static string ExampleCliValue(ParamDescriptor p)
    {
        if (p.Name.Equals("document", StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith("document", StringComparison.OrdinalIgnoreCase))
            return "sw:<session>:1";
        if (p.Name.Equals("kind", StringComparison.OrdinalIgnoreCase))
            return "part";
        if (p.ClrType == typeof(bool) || p.ClrType == typeof(bool?))
            return "true";
        if (p.ClrType == typeof(int) || p.ClrType == typeof(int?))
            return "1";
        if (p.ClrType == typeof(long) || p.ClrType == typeof(long?))
            return "1";
        if (p.ClrType == typeof(double) || p.ClrType == typeof(double?))
            return "10";
        if (p.ClrType == typeof(double[]))
            return "0,0,0";
        if (p.ClrType == typeof(double[][]))
            return "\"[[0,0],[10,5],[20,0]]\"";
        if (p.ClrType == typeof(string[]))
            return "sw:<session>:2";
        if (p.ClrType == typeof(string[][]))
            return "\"[[\\\"A\\\",\\\"B\\\"]]\"";
        if (p.IsJsonElement)
            return p.Name.Equals("entities", StringComparison.OrdinalIgnoreCase)
                ? "'[{\"kind\":\"rectangle\",\"start\":[-10,-10],\"end\":[10,10]}]'"
                : "'{}'";
        return $"<{p.Name}>";
    }

#if !OFFLINE_TESTS
    static RegistryCache BuildCache()
    {
        var methods = typeof(SwTools).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var list = new List<ToolDescriptor>(72);
        var byGroupAction = new Dictionary<string, ToolDescriptor>(StringComparer.OrdinalIgnoreCase);
        var byLegacy = new Dictionary<string, ToolDescriptor>(StringComparer.OrdinalIgnoreCase);

        foreach (var method in methods)
        {
            var toolAttr = method.GetCustomAttribute<McpServerToolAttribute>();
            if (toolAttr == null) continue;
            var legacyName = toolAttr.Name ?? method.Name;
            if (!LegacyMap.TryGetValue(legacyName, out var mapped))
                throw new InvalidOperationException($"未映射的工具方法: {legacyName} ({method.Name})");

            var descAttr = method.GetCustomAttribute<DescriptionAttribute>();
            var desc = descAttr?.Description ?? mapped.Summary;
            bool isCapture = legacyName.Equals("sw_view_capture", StringComparison.OrdinalIgnoreCase);

            var parameters = isCapture
                ? BuildCaptureParameters()
                : BuildMethodParameters(method, legacyName);

            var descriptor = new ToolDescriptor(
                Group: mapped.Group,
                Action: mapped.Action,
                LegacyName: legacyName,
                ShortSummary: ExperimentalFeatures.Label(legacyName) + mapped.Summary,
                Description: isCapture
                    ? "通过 SW API 输出模型标准视图并自动将 PNG 落盘到 --out（默认 %TEMP%\\sw-captures\\，可用 SW_CAPTURE_DIR 覆盖），stdout 仅返回精简 JSON（含 path、宽高、视图号与字节数），不输出 base64。view=1前/2后/3左/4右/5上/6下/7等轴测。"
                    : ExperimentalFeatures.StatusLabel(legacyName) + desc,
                ReadOnly: toolAttr.ReadOnly,
                Destructive: toolAttr.Destructive,
                Method: method,
                Parameters: parameters,
                IsCaptureTool: isCapture);

            list.Add(descriptor);
            byGroupAction[descriptor.FullCommand] = descriptor;
            byLegacy[descriptor.LegacyName] = descriptor;
        }

        var missing = LegacyMap.Keys.Where(k => !byLegacy.ContainsKey(k)).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"注册表存在未找到对应 SwTools 方法的映射项: {string.Join(", ", missing)}");

        // Order consistently by LegacyMap declaration order within each group
        var orderLookup = LegacyMap.Keys.Select((k, idx) => (k, idx)).ToDictionary(x => x.k, x => x.idx, StringComparer.OrdinalIgnoreCase);
        var ordered = list.OrderBy(t => orderLookup[t.LegacyName]).ToArray();
        var byGroup = ordered
            .GroupBy(t => t.Group, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);

        return new RegistryCache
        {
            All = ordered,
            ByGroupAction = byGroupAction,
            ByLegacy = byLegacy,
            ByGroup = byGroup
        };
    }

    static ParamDescriptor[] BuildCaptureParameters() =>
    [
        new("document", "--document", NormalizeKey("document"), typeof(string), "string", true, false, null, "目标已激活文档句柄（如 sw:<session>:1）", []),
        new("out", "--out", NormalizeKey("out"), typeof(string), "string?", false, true, null, "输出到新 PNG 文件或目录，拒绝覆盖；省略时自动保存到 %TEMP%\\sw-captures\\（可用 SW_CAPTURE_DIR 或 SW_TEMP_DIR 覆盖）", ["--path"]),
        new("view", "--view", NormalizeKey("view"), typeof(int), "int", false, true, 7, "标准视图编号：1前/2后/3左/4右/5上/6下/7等轴测（默认 7）", []),
        new("width", "--width", NormalizeKey("width"), typeof(int), "int", false, true, 1280, "输出图像宽度像素 256..2048（默认 1280）", []),
        new("height", "--height", NormalizeKey("height"), typeof(int), "int", false, true, 960, "输出图像高度像素 256..2048（默认 960）", [])
    ];
#endif

    internal static ParamDescriptor[] BuildMethodParameters(MethodInfo method, string legacyName)
    {
        var result = new List<ParamDescriptor>();
        foreach (var p in method.GetParameters())
        {
            if (p.ParameterType == typeof(CancellationToken)) continue;
            var name = p.Name!;
            bool hasDefault = p.HasDefaultValue;
            object? defaultVal = hasDefault ? p.DefaultValue : null;

            // sw_api_invoke's `arguments` is optional in CLI (defaults to empty JSON object `{}` for get calls)
            bool forceOptionalEmptyObj = legacyName.Equals("sw_api_invoke", StringComparison.OrdinalIgnoreCase)
                                         && name.Equals("arguments", StringComparison.OrdinalIgnoreCase);
            bool required = !hasDefault && !forceOptionalEmptyObj;
            if (forceOptionalEmptyObj)
            {
                hasDefault = true;
                defaultVal = new JsonObject();
            }

            var pDesc = p.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
            result.Add(new ParamDescriptor(
                Name: name,
                Flag: "--" + ToKebabCase(name),
                NormalizedKey: NormalizeKey(name),
                ClrType: p.ParameterType,
                TypeDisplay: FormatTypeName(p.ParameterType, !required),
                Required: required,
                HasDefault: hasDefault,
                DefaultValue: defaultVal,
                Description: pDesc,
                Aliases: []));
        }
        return result.ToArray();
    }

    public static string NormalizeKey(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch is '-' or '_') continue;
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    public static string ToKebabCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        // Handle common unit suffix MPa cleanly (packPressureMPa -> pack-pressure-mpa)
        string work = name.Replace("MPa", "Mpa", StringComparison.Ordinal);
        var sb = new StringBuilder(work.Length + 6);
        for (int i = 0; i < work.Length; i++)
        {
            char c = work[i];
            if (char.IsUpper(c))
            {
                bool prevLowerOrDigit = i > 0 && (char.IsLower(work[i - 1]) || char.IsDigit(work[i - 1]));
                bool nextLower = i + 1 < work.Length && char.IsLower(work[i + 1]);
                bool prevUpper = i > 0 && char.IsUpper(work[i - 1]);
                if (i > 0 && (prevLowerOrDigit || (prevUpper && nextLower)))
                    sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (c == '_')
            {
                sb.Append('-');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    static string FormatTypeName(Type t, bool nullableHint)
    {
        var underlying = Nullable.GetUnderlyingType(t);
        if (underlying != null) return FormatCoreType(underlying) + "?";
        var core = FormatCoreType(t);
        if (nullableHint && !t.IsValueType && !core.EndsWith('?')) return core + "?";
        return core;
    }

    static string FormatCoreType(Type t)
    {
        if (t == typeof(string)) return "string";
        if (t == typeof(bool)) return "bool";
        if (t == typeof(int)) return "int";
        if (t == typeof(long)) return "long";
        if (t == typeof(double)) return "number";
        if (t == typeof(string[])) return "string[]";
        if (t == typeof(string[][])) return "string[][]";
        if (t == typeof(int[])) return "int[]";
        if (t == typeof(double[])) return "number[]";
        if (t == typeof(double[][])) return "number[][]";
        if (t == typeof(JsonElement)) return "json";
        return t.Name;
    }
}
