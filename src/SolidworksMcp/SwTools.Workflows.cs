using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SolidworksMcp.Cli;

namespace SolidworksMcp;

public sealed partial class SwTools
{
    [McpServerTool(Name = "sw_tolanalyst_study"), Description("活动装配体用 load 加载 TolAnalyst，read 通过 COM 读取顶层零部件、配置与 DimXpert 特征，planeDimensions 列出候选的平面尺寸公差。map 需要 fromFeature、toFeature、sequence 和 constraints，映射特征名@组件名，约束从后装组件指向先装组件，沿 axis=x/y/z 读装配投影极值（fromBound/toBound=min/max）与有符号距离，单位 mm。solve 需先 load、confirm=true。沿测量轴求解 2..32 件串联的平行平面，基准件可在链中间，每个新组件与先装组件有一对重合面，每件两面间有直接 DimXpert 线性尺寸公差。调用本机 TolAnalyst 极值引擎，不含形位公差、浮动或原厂研究读写。独立公差链计算请用 sw_tolanalyst。")]
    public Task<CallToolResult> TolStudy(string document = "", string action = "read", string? fromFeature = null,
        string? toFeature = null, string fromBound = "max", string toBound = "max", string axis = "x",
        string[]? sequence = null, string[][]? constraints = null, bool confirm = false,
        CancellationToken ct = default) => DoAction("sw_tolanalyst_study", action, w =>
            action is "map" or "solve" ? w.MapTolerance(document,fromFeature,toFeature,fromBound,toBound,axis,sequence,constraints,action=="solve",confirm)
                            : w.TolStudy(document, action), ct,
            quietEvents: action == "load");

    [McpServerTool(Name = "sw_routing"), Description("装配体 Routing。load 加载，read 读连接点、步路、三维草图、路线段、电气导线和原生错误。更改需 confirm=true。start 用 connections 中一个连接点和可选 stepsMm 局部增量，或两个连接点自动布线，会在装配目录新建子装配，saveNewRoute 可保存新文件，另存父装配。以下需 route=read 返回的名称。add 指定 component 名或 connections。extend 用 pointIds 中一个起点和 stepsMm 三维增量数组。connect 用 pointIds 从起点经中间点到终点，mode=orthogonal/flexible。route-wires 分配既有电线，set-wire 用 wire 名称和 segmentIds。export-pcf 向新的 outputDirectory 输出 PCF 并回报文档及实际导出单位。")]
    public Task<CallToolResult> Routing(string document, string action = "read", string? route = null,
        string[]? connections = null, string? component = null, string mode = "orthogonal", int[]? pointIds = null,
        double[][]? stepsMm = null, string? wire = null, int[]? segmentIds = null, string? outputDirectory = null,
        bool saveNewRoute = false, bool confirm = false, CancellationToken ct = default) =>
        Do(w => w.Routing(document, action, new(route, connections, component, mode, pointIds, stepsMm, wire,
            segmentIds, outputDirectory, saveNewRoute), confirm), ct, quietEvents: true);

    [McpServerTool(Name = "sw_toolbox"), Description("当前 SW 的本机 Toolbox。search 用 standard、query 分页检索。options 用 item=检索 ID 列尺寸，给 size 可列 lengthOptionsMm 候选长度和其它选项，组合须用 resolve 再校验。resolve 解析尺寸与特征开关，lengthMm 用毫米，display 默认 Simplified，螺纹可选 Cosmetic，轴承可选 Detailed。choices 为名称=选项的数组。configure 需 confirm=true 和库外新 .sldprt 路径 path，创建独立配置并保存，保持打开。holes 使用活动装配 document、宿主 component 句柄找孔、轴及端面。mount 需 confirm=true、宿主及标准件 part 文档句柄。mountMode=fastener 用 hole 与 seat 配对安装紧固件。outer 用 hole 与 seat 将等径外圈平齐装入孔，inner 用 shaft 与 seat 将等径内圈平齐装到轴。插入并同心锁转、重合。另行检查干涉、保存。")]
    public Task<CallToolResult> Toolbox(string action = "search", string? standard = null, string? query = null,
        int offset = 0, int limit = 40, string? item = null, string? size = null, double? lengthMm = null,
        string display = "Simplified", string[]? choices = null, string? path = null, string? document = null,
        string? part = null, string? component = null, string? hole = null, string? seat = null, bool confirm = false,
        string mountMode = "fastener", string? shaft = null, CancellationToken ct = default) => Do(w => w.Toolbox(action, new(standard, query, offset, limit, item, size,
            lengthMm, display, choices, path, document, part, component, hole, seat, confirm, mountMode, shaft)), ct, quietEvents: true);

    [McpServerTool(Name = "sw_featureworks"), Description("read 读取零件 document 的实体指标、导入节点和已有特征。reconstruct 以 SOLIDWORKS B-Rep 独立重建 X/Y/Z 直拉伸、通孔、平底盲孔与连续单轮廓台阶（最多 16 层），单层矩形可还原平行于拉伸方向的等距 45° 倒角与圆角。支持完整同轴阶梯轴、锥轴和套筒回转，以及多边形直板最多 16 个独立同向孔轴的沉头、台阶沉孔和直孔组合。document 或本地 Parasolid path 二选一，需 confirm=true。在新零件生成可编辑特征并核验交集、面积和尺寸，不保存。原厂 FeatureWorks 的 recognize 自动识别未实现，返回 FEATURE_NOT_IMPLEMENTED。")]
    public Task<CallToolResult> FeatureWorks(string action = "read", string? document = null, string? path = null,
        bool confirm = false, int timeoutSeconds = 120, CancellationToken ct = default) =>
        DoAction("sw_featureworks", action, w => w.FeatureWorks(action, document, path, confirm), ct, quietEvents: action == "reconstruct",
            access: string.Equals(action?.Trim(), "read", StringComparison.OrdinalIgnoreCase) ? SessionAccessLevel.ReadOnlyTarget : SessionAccessLevel.Interactive,
            targetDocument: document);

    [McpServerTool(Name = "sw_scanto3d"), Description("SOLIDWORKS 2026 ScanTo3D。空实例 load。file 检查 STL、三角面 PLY 或 OBJ，region 从 1 开始。import 读网格并创建零件，mmPerUnit 默认 1。活动零件用 read 读网格数与插件状态，mesh 读点和三角面（mesh 从 1、offset 和索引从 0）。export 通过进程内接口读取网格，写入新文件（STL/OBJ/XYZ/WRL/3DS，WRL 用米，其余用毫米，XYZ 仅点集）。surface 在矩形投影的单片开口网格上自动拟合双三次 B 样条曲面（可指定 axis 投影法向及 facetIndices，16 个以上顶点，最多 100000 面，不调用向导，不传 detail）。给定 toleranceMm 且单片超差时，规则行列网格可自动分区为最多 256 个连续曲面片，以单个曲面体写入。默认 output=report，写入需 output=surface、confirm=true 和正数 toleranceMm，误差上界须在公差内。fit 用网格或 facetIndices 拟合 plane/sphere/cylinder/cone，可给 axis。output=report 只分析，surface 或 solid 需给 toleranceMm，生成规则曲面或实体。导入、导出及写入需 confirm=true。")]
    public Task<CallToolResult> ScanTo3D(string action = "read", string? document = null, string? path = null,
        double mmPerUnit = 1, int? region = null, int mesh = 1, int offset = 0, int limit = 50, string shape = "plane",
        string output = "report", double[]? axis = null, int[]? facetIndices = null, double? toleranceMm = null,
        int? detail = null, bool confirm = false, CancellationToken ct = default) =>
        DoAction("sw_scanto3d", action, w => w.ScanTo3D(action,document,path,mmPerUnit,region,mesh,offset,limit,shape,output,axis,facetIndices,toleranceMm,
            detail,confirm), ct, quietEvents: action is "load" or "import" or "export" or "fit" || action == "surface" && output == "surface");

    [McpServerTool(Name = "sw_motion_legacy"), Description("旧版 Motion 自动化诊断。需单实例 SOLIDWORKS 2026 和活动装配体。read 查运行对象表，load 可先加载 cmotionsw.dll。临时进程内组件校验所属宿主和模型并读取 IDDM 机构状态、元素数、曲线数与可用的仿真帧。独立于现代 Motion Study，结果不混用。")]
    public Task<CallToolResult> LegacyMotion(string document, string action = "read", CancellationToken ct = default) =>
        Do(w => w.LegacyMotion(document, action), ct, quietEvents: true);

    [McpServerTool(Name = "sw_coverage", ReadOnly = true), Description("当前服务进程的工具发现和调用计数。返回成功不代表原生功能或工程结果已验收。availability 提供 Document Manager 本机就绪状态，experimental 列出实验性范围。未实现动作仍不可执行。")]
    public Task<CallToolResult> Coverage(CancellationToken ct = default) => Do(_ => new {
        scope = "serverProcess", actionSupport = ActionSupport.Actions, experimental = ExperimentalFeatures.Catalog, availability = ToolAvailability(), tools = ToolRegistry.AllTools.Select(t => {
            attempts.TryGetValue(t.Method.Name, out var counts);
            return new { command = t.FullCommand, tool = t.LegacyName, succeeded = counts.Ok, failed = counts.Error,
                lastError = counts.Message, state = counts.Last ?? "discovered", verified = (bool?)null };
        }).ToArray(), note = "仅统计已进入服务操作的请求，重启清零。按实机验收报告确认结果。"
    }, ct, outsideComQueue: true);

    [McpServerTool(Name = "sw_drawing"), Description("工程图 action=read 读取当前页、视图、比例、尺寸和引用。view 用已保存的 model 文档句柄、viewName（*Front 等）及图纸坐标 xMm/yMm 添加视图。section/detail 用 parentView 句柄、label 和目标 xMm/yMm。sectionLineMm 为图纸坐标的两端点 [x1,y1,x2,y2]（支持 reverse 翻转剖视方向），detail 需要 centerMm=[x,y]、radiusMm 和 scale。move 移动独立视图。layout 按当前独立视图的相对行列居中排版，marginsMm 按左下右上留白，gapMm 控制视图间距。dimensions 导入模型尺寸。mark 在当前尺寸旁放置独立的静态编号气泡，需检查排布，不创建 Inspection 工程。auto_probe（document 可传 session）通过常驻 BridgeAddin 同进程探测 SW 2026 SWAutoDrawingsAddIn 与 ONNX 模型状态；auto_generate（需已保存的零件/装配体 document 或 model、saveFolder、confirm=true，可选 drawingStandard 与 template，拒绝覆盖已有 .slddrw）同进程触发 SW 2026 自动出图并轮询终态，不可用或失败时返回诊断并提示改用常规 sw_drawing 工作流。用 sw_document_save 导出 PDF 或 SLDDRW。")]
    public Task<CallToolResult> Drawing(string document, string action = "read", string? model = null,
        string viewName = "*Front", double? xMm = null, double? yMm = null, double scale = 1,
        string? parentView = null, string? label = null, double[]? sectionLineMm = null, bool reverse = false,
        double[]? centerMm = null, double? radiusMm = null, double[]? marginsMm = null, double gapMm = 15,
        string? saveFolder = null, string? drawingStandard = null, string? template = null, bool confirm = false,
        CancellationToken ct = default) => Do(w => w.Drawing(document, action, model, viewName, xMm, yMm, scale,
            parentView, label, sectionLineMm, reverse, centerMm, radiusMm, marginsMm, gapMm,
            saveFolder, drawingStandard, template, confirm, ct), ct,
            quietEvents: !string.Equals(action?.Trim(), "read", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(action?.Trim(), "auto_probe", StringComparison.OrdinalIgnoreCase));

    [McpServerTool(Name = "sw_drawing_annotation"), Description("活动图纸的 BOM、技术要求和尺寸公差。read 回读表格、技术要求与各尺寸公差。bom 对装配视图 view 在 xMm/yMm 插入零件表，可传 .sldbomtbt 模板和 bomType=parts/top/indented。note 用 text、tag、xMm、yMm 添加技术要求。tolerance 对 display 句柄设置模型尺寸公差，必须指定同一已打开的可写 model 句柄及 confirm=true，toleranceType=bilateral/limits/symmetric/basic/none，lowerMm、upperMm 为带符号线性偏差。需另行保存模型和图纸。")]
    public Task<CallToolResult> DrawingAnnotation(string document, string action = "read", string? view = null,
        double? xMm = null, double? yMm = null, string? template = null, string bomType = "parts",
        string? text = null, string tag = "requirements", string? display = null, string? model = null,
        string? toleranceType = null, double? lowerMm = null, double? upperMm = null, bool confirm = false,
        CancellationToken ct = default) => Do(w => w.DrawingAnnotation(document, action, view, xMm, yMm, template,
            bomType, text, tag, display, model, toleranceType, lowerMm, upperMm, confirm), ct,
            quietEvents: !string.Equals(action?.Trim(), "read", StringComparison.OrdinalIgnoreCase));

    [McpServerTool(Name = "sw_inspection_project"), Description("活动工程图的原生 Inspection。read 读项目和特征，使用已保存图纸。create 默认用本机 default.swidot，也可指定 template。写入时短暂注册并加载随附的进程内桥接组件，add 从工程图尺寸提取特征，balloons 按当前设置生成气泡。不删除原工程。")]
    public Task<CallToolResult> InspectionProject(string document, string action = "read", string? template = null,
        CancellationToken ct = default) => Do(w => w.InspectionProject(document, action, template), ct,
            quietEvents: !string.Equals(action?.Trim(), "read", StringComparison.OrdinalIgnoreCase));

    [McpServerTool(Name = "sw_cam"), Description("原生 SOLIDWORKS CAM。machines 统计机床。活动单零件须保留 CAM。read 读装夹，features 识别特征，plan 生成工序，toolpath 计算刀路。毫米零件启用 CAM 文档单位时，library 查刀库分类，指定 dbType 可按 techDbId/diameterMm/query 检索并按 offset/limit 分页。tools 读当前刀库与控制器。add-tool 按 dbType、techDbId、toolId（返回的 id）添加到文档空刀位 station，set-tool 按 setup/operation/operationName 和 station/techDbId/toolId 换同类刀并重算。stock 读毛坯，set-stock 在规划前设置包围盒 offsetsMm=[+X,+Y,+Z,-X,-Y,-Z] 六个非负余量，operations/verify 查零基工序及刀路完整性，set-cut 指定 setup/operation/operationName、spindleRpm、feedZMmMin、feedXYMmMin 修改铣削工序并重算。simulate 执行原生差异仿真，指定全新本地 outputDirectory 时另存毛坯 STL（要求零件旁同名 STL 路径空闲）。post 指定完整 controller 路径和全新本地 outputDirectory，仿真无过切时生成 NC，必须人工复核未切区域。写入与后处理须 confirm=true。仅做数据检查，不控制机床，不保证加工安全。")]
    public Task<CallToolResult> Cam(string action = "machines", string? document = null, bool confirm = false,
        double[]? offsetsMm = null, int? setup = null, int? operation = null, string? operationName = null,
        double? spindleRpm = null, double? feedZMmMin = null, double? feedXYMmMin = null,
        string? outputDirectory = null, string? controller = null, int? dbType = null, int? techDbId = null,
        int? station = null, string? toolId = null, double? diameterMm = null, string? query = null,
        int offset = 0, int limit = 50, CancellationToken ct = default) =>
        Do(w => w.Cam(action, document, confirm, new(offsetsMm, setup, operation, operationName, spindleRpm,
            feedZMmMin, feedXYMmMin, outputDirectory, controller, dbType, techDbId, station, toolId, diameterMm,
            query, offset, limit)), ct,
            quietEvents: action?.Trim().ToLowerInvariant() is not ("machines" or "read" or "library" or "tools" or "stock" or "operations" or "verify"));

    [McpServerTool(Name = "sw_visualize"), Description("活动零件或装配体的 Visualize。read 回读，library 搜本机 kind=material/scene/environment。下列参数均放 settings。写入需 confirm=true。material 用 .p2m file 和 targets 实体/面/零部件句柄数组，零件默认可见实体，或用 handle 改色 color=#RRGGBB、roughness、metallic 等。scene 用 background、top、bottom、rotationDeg 或 file=.p2s 与 replaceLights=true。light 指定 id 编辑，或 name、kind=directional/point/spot 新建，可用 direction、positionMm、targetMm、intensity。camera 用 positionMm 与 targetMm，或用 id 激活，active=false 退出。输出到全新 outputDirectory，width/height/passes 控制渲染分辨率与采样轮数，project 写 .svpj，render 写 PNG，animation 用 mode=turntable 普通视图旋转，orbit 围绕目标移动当前相机（需 confirm，可给 axis），或 motion 加活动 studyName。固定取景请在创建算例前设相机。可给 cameraId 核对活动相机，frames、fps、denoise、video 可选。")]
    public Task<CallToolResult> Visualize(string document, string action = "read", string? outputDirectory = null,
        int width = 640, int height = 480, int passes = 8, System.Text.Json.JsonElement? settings = null,
        bool confirm = false, CancellationToken ct = default) =>
        Do(w => w.Visualize(document, action, outputDirectory, width, height, passes, settings, confirm, ct), ct, quietEvents: true);

    [McpServerTool(Name = "sw_dfmxpress"), Description("DFMXpress。status（默认）检查安装与回调，load 加载插件。drill 给零件 document，读取简中或英文 DFMXpress 配置，按实体几何独立检查深径比、3 mm 孔径建议、已启用的标准孔径、平底盲孔、斜孔口和单直边部分孔。查看 skippedCylinders 和 thresholds 判断覆盖范围，不运行原厂规则引擎。start、run、results、close 未实现，返回 FEATURE_NOT_IMPLEMENTED。独立规则检查请用 sw_dfm_check。")]
    public Task<CallToolResult> DfmXpress(string action = "status", string? document = null, string process = "current",
        bool confirm = false, CancellationToken ct = default) => DoAction("sw_dfmxpress", action, w =>
            action == "drill" ? w.CheckDrilling(document,process) : w.DfmXpress(action), ct,
            quietEvents: action == "load",
            access: string.Equals(action?.Trim(), "status", StringComparison.OrdinalIgnoreCase) ? SessionAccessLevel.Diagnostic : SessionAccessLevel.Interactive,
            targetDocument: document);

    [McpServerTool(Name = "sw_events"), Description("通过 COM 连接点订阅应用、文档及可选活动视图事件。start 可指定 document、trackAddIns=true（查询时采样插件回调变化）、trackIdle=true（>=1000ms 节流空闲事件）和 trackView=true（需指定 document，订阅活动视图显示模式/选集清除/销毁及 >=500ms 节流视图变换，不订阅每帧重绘）。read 读取 after 序号之后的记录（可用 limit 限制单次返回条数），stop 取消全部订阅。最多保留 512 条，重启清空。")]
    public Task<CallToolResult> Events(string action = "read", string? document = null, long after = 0, int limit = 100, bool trackAddIns = false,
        bool trackIdle = false, bool trackView = false, CancellationToken ct = default) =>
        Do(w => w.Events(action, document, after, limit, trackAddIns, trackIdle, trackView), ct,
            access: string.Equals(action?.Trim(), "read", StringComparison.OrdinalIgnoreCase) ? SessionAccessLevel.Diagnostic : SessionAccessLevel.Interactive,
            targetDocument: document);

    [McpServerTool(Name = "sw_docmgr"), Description("SwDocumentMgr 无头文档读写服务（独立于 SwWorker COM 队列，不启动 SLDWORKS.exe）。仅从环境变量 SW_DM_LICENSE_KEY 读取用户自带授权密钥。action=status（默认）查询注册、Interop 与密钥状态；read（需 path，可选 configuration、includeReferences、includeComponents、includeTables）无头读取文件版本/摘要、自定义属性、配置、质量属性、切割清单、外部引用、组件树与 BOM 表格；set_property/delete_property（需 path、propertyName、confirm=true 及可选 configuration、propertyValue、propertyType=text/number/yesno/date/equation）无头修改属性并保存；thumbnail（需 path、outputPath，拒绝覆盖）导出预览 PNG 缩略图。")]
    public Task<CallToolResult> DocMgr(string action = "status", string? path = null, string? configuration = null,
        string? propertyName = null, string? propertyValue = null, string propertyType = "text",
        string? outputPath = null, bool includeReferences = false, bool includeComponents = false,
        bool includeTables = false, bool confirm = false, CancellationToken ct = default) =>
        Do(_ => DocumentManagerService.Execute(action, path, configuration, propertyName, propertyValue,
            propertyType, outputPath, includeReferences, includeComponents, includeTables, confirm),
            ct, outsideComQueue: true);

    [McpServerTool(Name = "sw_bridge"), Description("Tier 3 统一常驻轻量进程内桥接器（SolidworksMcp.BridgeAddin.dll，含 Shadow-Copy 热升级隔离）。action=status（默认）查询桥接部署、影子副本、协议版本、能力清单与 trackingCookie（load=false 纯只读不加载，load=true 按需加载并返回实时协议信息）；brep_summary（需零件 document）单次进程内汇总可见实体包围盒、面/边数、表面积与解析曲面类型统计（自动激活并在 finally 恢复）；assembly_transforms（需装配体 document）单次进程内批量读取组件位姿矩阵；undo_begin/undo_finish/undo_step/undo_marker（写操作需 document 与 confirm=true，可选 name、steps=1..20）控制事务撤销与进程内 ISwUndoAPIHandler 回调标记。undo_step 仅确认命令已提交，实际步数需另行核验。undo_events（可选 after、limit、clear）读取撤销/重置日志，clear 只清到本页末序号。track_set/track_get/track_remove/track_find（需 document、entity 句柄或 trackingId 与 topoType=body/face/edge/vertex/all）经 RegisterTrackingDefinition 执行跨重建内存态实体追踪（不随文件保存持久化）。")]
    public Task<CallToolResult> Bridge(string action = "status", string? document = null, bool load = false,
        string? name = null, int steps = 1, string? entity = null, int? trackingId = null,
        string topoType = "all", long after = 0, int limit = 100, bool clear = false, bool confirm = false,
        CancellationToken ct = default) =>
        Do(w => w.Bridge(action, document, load, name, steps, entity, trackingId, topoType, after, limit, clear, confirm),
            ct,
            quietEvents: action?.Trim().ToLowerInvariant() is not ("status" or "undo_events" or "brep_summary" or "assembly_transforms" or "track_get" or "track_find"),
            access: (action?.Trim().ToLowerInvariant() == "status" && !load) || (action?.Trim().ToLowerInvariant() == "undo_events" && !clear)
                ? SessionAccessLevel.Diagnostic
                : SessionAccessLevel.Interactive,
            targetDocument: document);

    [McpServerTool(Name = "sw_flow_project"), Description("常规启动的 Flow 原生工程。read 列出文件、网格、特征、引用和参数。clone 从活动的 source 工程派生 projectName，template 用绝对路径 template 创建。set 更新边界常量，要求 uuid、feature、parameter、expected、value。set-mesh 需 uuid、confirm、parameter=7（网格等级）或 8（间隙 m）、expected、value。rebuild 以 uuid、confirm 重建工程并允许重置计算域及网格。build-mesh 用 uuid、confirm 给已保存的工程生成网格，可能使现有结果失效。export 用 uuid 和新 outputPath 导出参数 XML。修改后须另行保存并求解。")]
    public Task<CallToolResult> FlowProject(string document, string action = "read", string? projectName = null, string? source = null,
        string? template = null, string? uuid = null, string? feature = null, int? parameter = null, double? expected = null, double? value = null,
        string? outputPath = null, bool confirm = false, CancellationToken ct = default) =>
        Do(w => FlowNativeComBridge.Project(w.App, w.Document(document), action, projectName, source, template,
            uuid, feature, parameter, expected, value, outputPath: outputPath, confirm: confirm, loadAddIn: w.LoadOptionalAddIn), ct,
            quietEvents: !string.Equals(action?.Trim(), "read", StringComparison.OrdinalIgnoreCase));

    [McpServerTool(Name = "sw_flow_feature"), Description("向已打开的 Flow 工程添加原生面特征，需项目 uuid、唯一名称 feature、同文档 faces 句柄及 confirm=true。kind 可选 inlet-mass-flow、outlet-mass-flow（kg/s）、inlet-volume-flow、outlet-volume-flow（m³/s）、inlet-velocity、outlet-velocity（m/s）、total-pressure、static-pressure、environment-pressure（Pa 绝压），用 value 设置数值。real-wall、ideal-wall 无需 value。local-mesh 用 value 设流固边界细化等级。goal 用 goalParameter（例如静压 3、温度 4、总压 18、速度 21）及 aggregation=min/max/average/bulk。创建后需检查边界重叠、另行保存和求解。")]
    public Task<CallToolResult> FlowFeature(string document, string uuid, string feature, string kind, string[] faces,
        double? value = null, int? goalParameter = null, string aggregation = "average", bool confirm = false,
        CancellationToken ct = default) => Do(w => w.FlowFeature(document, uuid, feature, kind, faces,
            value, goalParameter, aggregation, confirm), ct, quietEvents:true);

    [McpServerTool(Name = "sw_flow_results"), Description("用原生 Flow API 独立打开指定 .fld 结果。读取网格、迭代、目标历史（可用 historyLimit 限制条数）及可核验的原生判据。pointsMm=[[x,y,z],...] 提取测点（interpolate 控制是否插值），markers 为场量编号，默认绝压 0、温度 3、速度 5 和速度分量 6/7/8。includeFieldCatalog 可列当前结果的场量。规则网格指定新 gridPath（.csv 或 .vti）、boundsMm=[xmin,ymin,zmin,xmax,ymax,zmax]、gridCounts=[nx,ny,nz]。单层方向两端坐标相等。用 outputPath 另存 JSON 摘要。未进行新求解。")]
    public Task<CallToolResult> FlowResults(string path, double[][]? pointsMm = null, int[]? markers = null,
        bool interpolate = true, int historyLimit = 100, string? outputPath = null, bool includeFieldCatalog = false,
        string? gridPath = null, double[]? boundsMm = null, int[]? gridCounts = null, CancellationToken ct = default) =>
        Do(_ => FlowNativeComBridge.ReadResults(path, pointsMm, markers, interpolate, historyLimit, outputPath,
            includeFieldCatalog, gridPath, boundsMm, gridCounts, ct), ct);
}
