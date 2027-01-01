using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SolidworksMcp;

[McpServerToolType]
public sealed partial class SwTools(SwWorker worker, ApiCatalog catalog)
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,
        (long Ok, long Error, string? Message, string Last)> attempts = new();

    internal sealed class DirectEnvelopeCapture
    {
        public JsonObject? Envelope { get; set; }
        public bool IsError { get; set; }
    }

    static readonly AsyncLocal<DirectEnvelopeCapture?> DirectCapture = new();
    static readonly CallToolResult DirectOkPlaceholder = new() { Content = [] };
    static readonly CallToolResult DirectErrorPlaceholder = new() { IsError = true, Content = [] };

    internal static DirectEnvelopeCapture? SwapDirectCapture(DirectEnvelopeCapture? next)
    {
        var prev = DirectCapture.Value;
        DirectCapture.Value = next;
        return prev;
    }

    internal static void RecordAttempt(string methodName, bool ok, string? error = null)
    {
        if (ok)
            attempts.AddOrUpdate(methodName, (1, 0, null, "returned"), (_, c) => (c.Ok + 1, c.Error, c.Message, "returned"));
        else
            attempts.AddOrUpdate(methodName, (0, 1, error, "failed"), (_, c) => (c.Ok, c.Error + 1, error, "failed"));
    }
    Task<CallToolResult> DoAction(string tool, string? operation, Func<SwWorker, object?> run, CancellationToken ct,
        bool quietEvents, SessionAccessLevel access = SessionAccessLevel.Interactive, string? targetDocument = null,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        var rejected = ActionSupport.Rejection(tool, operation);
        if (rejected == null) return Do(run, ct, quietEvents: quietEvents, access: access, targetDocument: targetDocument, caller: caller);
        return Reject(rejected, caller);
    }

    static Task<CallToolResult> Reject(JsonObject rejected, string caller)
    {
        RecordAttempt(caller, false, rejected["error"]!.GetValue<string>());
        if (DirectCapture.Value is { } capture)
        {
            capture.Envelope = rejected;
            capture.IsError = true;
            return Task.FromResult(DirectErrorPlaceholder);
        }
        return Task.FromResult(new CallToolResult { IsError = true,
            Content = [new TextContentBlock { Text = rejected.ToJsonString(Json) }],
            StructuredContent = JsonSerializer.SerializeToElement(rejected) });
    }

    async Task<CallToolResult> Do(Func<SwWorker, object?> action, CancellationToken ct, bool outsideComQueue = false, bool quietEvents = false,
        SessionAccessLevel access = SessionAccessLevel.Interactive, string? targetDocument = null,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        try
        {
            var value = outsideComQueue ? action(worker) : await worker.Run(action, ct, quietEvents, connecting: caller == nameof(Connect), access: access, targetDocument: targetDocument);
            var node = JsonSerializer.SerializeToNode(new { ok = true, data = value }, Json)!.AsObject();
            RecordAttempt(caller, ok: true);
            if (DirectCapture.Value is { } directOk)
            {
                directOk.Envelope = node;
                directOk.IsError = false;
                return DirectOkPlaceholder;
            }
            return new CallToolResult { Content = [new TextContentBlock { Text = node.ToJsonString(Json) }], StructuredContent = JsonSerializer.SerializeToElement(node) };
        }
        catch (Exception raw)
        {
            var e = raw;
            while (outsideComQueue && e is System.Reflection.TargetInvocationException { InnerException: { } inner })
                e = inner;
            RecordAttempt(caller, ok: false, e.Message);
            Console.Error.WriteLine(e.ToString());
            var node = JsonSerializer.SerializeToNode(new { ok = false, error = e.Message, type = e.GetType().Name, hresult = $"0x{e.HResult:X8}", recovery = "先读取文档、特征和几何状态；失败操作可能已产生部分更改，不要盲目重复。" }, Json)!.AsObject();
            if (e is SessionSafetyException safety)
            {
                node["errorCode"] = safety.Code;
                node["recovery"] = safety.Code == InteractiveSessionPolicy.Paused
                    ? "可先用 sw_documents 核对文档与焦点状态；对已授权文档的无副作用只读查询不受任务外文档阻断。若当前活动窗口为任务外文档，切回已授权文档即可继续变更或激活操作；如需操作新文档，请指定 processId 和 targetDocument 显式授权。"
                    : "停止自动化并保留现场。检查 sw_session_status，与用户确认可见实例和目标文档后显式重连。";
            }
            if (e is CamGougeException gouge)
            {
                node["errorCode"] = "CAM_GOUGE_BLOCKED";
                node["gouges"] = gouge.Gouges;
                node["undercuts"] = gouge.Undercuts;
            }
            if (e is UtilitiesException utilities)
                node["utilitiesReport"] = JsonSerializer.SerializeToNode(utilities.Report, Json);
            if (DirectCapture.Value is { } directErr)
            {
                directErr.Envelope = node;
                directErr.IsError = true;
                return DirectErrorPlaceholder;
            }
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = node.ToJsonString(Json) }], StructuredContent = JsonSerializer.SerializeToElement(node) };
        }
    }

    static object ToolAvailability()
    {
        var dm = DocumentManagerService.ProbeEnvironment();
        return new { sw_docmgr = new { available = dm.Available, reason = dm.Reason, licenseKeyConfigured = dm.LicenseKeyConfigured } };
    }

    [McpServerTool(Name = "sw_capabilities", ReadOnly = true), Description("读取本机接口库覆盖统计和单位约定；接口覆盖数不等于实测数。availability 提供 Document Manager 本机就绪状态，experimental 列出实验性范围。未实现动作仍不可执行。")]
    public Task<CallToolResult> Capabilities(CancellationToken ct) => Do(w => new { actionSupport = ActionSupport.Actions, experimental = ExperimentalFeatures.Catalog, availability = ToolAvailability(), api = catalog.Statistics(), compatibility = SwCompatibility.Describe(w.CurrentRevision), units = new { modelingTools = "mm/deg（工具参数明确标注）", rawApi = "SOLIDWORKS 原生 SI：m/rad/kg" }, workflow = "读取→规划→建模→尺寸及约束读回→重建→几何核验→装配干涉→保存→交付决策（离线文件关闭文档并释放进程；人机实时协同保持窗口打开）", collaboration = new { multiInstance = "仅使用当前交互式默认桌面上的可见、不透明实例。首次连接多个可用实例时须指定 processId 或 targetDocument。按文档级边界隔离：出现任务外文档时保留进程并放行 sw_documents 与对已授权文档的无副作用只读查询；仅在活动窗口位于任务外文档或试图操作未授权文档时暂停变更与激活。", liveSession = "通过 sw_documents 检查 authorized、external、activeSketch 与 selectionCount，用 sw_select(readOnly=true) 读取用户鼠标选中的面/边/特征/尺寸句柄；协同完成后保持用户窗口打开，不强行关文档或杀进程。", offlineDelivery = "文件任务确认无人接手后，保存截图并调用 sw_document_close(releaseProcess=true) 关闭文档并尝试正常退出本会话启动的空闲实例。" }, automation = new { eventSounds = "建模/验证及原始 API call/set 期间临时关闭 SW 事件音效，操作结束恢复；显式声音偏好读写例外。", dialogs = "通过 sw_session_status 只读观测弹窗，不自动确认。" }, reference = "句柄仅在本 MCP 进程和对象存活期间有效；跨会话保存使用持久引用。" }, ct, outsideComQueue: true);

    [McpServerTool(Name = "sw_addins"), Description("列出本机注册插件以及连接实例的 Simulation 命令和 CAM 状态。action=list 只读。probe 逐项检查注册插件的回调。load 显式加载 plugin=inspection/visualize。action=bind 通过 plugin 指定已注册插件的 CLSID/ProgID，获取已加载对象句柄。action=cam 查询已加载的 CAM 版本。action=simulation 通过原生命令请求 license=standard/professional/premium/designer，可能占用网络许可，不提交求解。action=pause_cam/restore_cam 在 SOLIDWORKS 2026 空实例中临时停用或恢复 CAM。")]
    public Task<CallToolResult> AddIns(string action = "list", string? license = null, string? plugin = null, CancellationToken ct = default) =>
        Do(w => w.AddIns(action, license, plugin), ct,
            access: action?.Trim().ToLowerInvariant() is "list" or "cam" or "probe" ? SessionAccessLevel.Diagnostic : SessionAccessLevel.Interactive);

    [McpServerTool(Name = "sw_api_search", ReadOnly = true), Description("检索已安装版本的全部主 API 接口、方法、属性和枚举。query 支持空格分隔的多个英文关键词。library 可限定 Interop 库或按 sw_capabilities 的 nativeTypeLibraries 检索只读类型库和签名。")]
    public Task<CallToolResult> Search(string query, int offset = 0, int limit = 25, string? library = null, CancellationToken ct = default) => Do(_ => catalog.Search(query, offset, limit, library), ct, outsideComQueue: true);

    [McpServerTool(Name = "sw_api_describe", ReadOnly = true), Description("读取接口/枚举的真实签名，含参数名、类型、out/ref、可读写性和官方帮助链接。调用底层 API 前必须读取。")]
    public Task<CallToolResult> Describe(string type, string? member = null, CancellationToken ct = default) => Do(_ => catalog.Describe(type, member), ct, outsideComQueue: true);

    [McpServerTool(Name = "sw_api_invoke", Destructive = true), Description("高级扩展入口。调用受限 COM 方法或读写属性。禁止模拟输入、控件操作、宏、窗口可见性写入和会话控制。打开、新建、激活文档使用专用工具。受限成员返回 API_MEMBER_BLOCKED。operation=call/get/set；arguments 是签名中的参数名到值的对象，out 参数可省略；COM 对象用 {$ref:'sw:<session>:1'}，句柄必须从本次会话读取，枚举用 {$enum:'swEndConditions_e.swEndCondBlind'}，SAFEARRAY 用 {$array:'Double',items:[...]}。原生单位 m/rad。call/set 必须提供 expectedDocument；无文档应用对象用 session。失败不自动回滚，必须检查状态。")]
    public Task<CallToolResult> Invoke(string handle, string interfaceName, string member, JsonElement arguments, string operation = "call", string? expectedDocument = null, CancellationToken ct = default)
    {
        if (ActionSupport.ApiRejection(interfaceName, member, operation) is { } rejected)
            return Reject(rejected, nameof(Invoke));
        bool safeReadOnly = ApiInvocationPolicy.IsSafeReadOnlyCall(interfaceName, member, operation);
        return Do(w => w.Invoke(handle, interfaceName, member, operation, arguments, expectedDocument), ct,
            quietEvents: operation != "get" && member is not ("GetUserPreferenceToggle" or "SetUserPreferenceToggle"),
            access: safeReadOnly ? SessionAccessLevel.ReadOnlyTarget : SessionAccessLevel.Interactive,
            targetDocument: string.Equals(expectedDocument, "session", StringComparison.OrdinalIgnoreCase) ? null : expectedDocument);
    }

    [McpServerTool(Name = "sw_array_read", ReadOnly = true), Description("分页读取超过 200 项的 API 返回数组，避免大量几何对象截断。")]
    public Task<CallToolResult> ArrayRead(string handle, int offset = 0, int limit = 100, CancellationToken ct = default) => Do(w => w.ArrayPage(handle, offset, limit), ct, access: SessionAccessLevel.Diagnostic);

    [McpServerTool(Name = "sw_connect"), Description("仅连接当前交互式默认桌面上的可见、不透明 SOLIDWORKS 实例。禁止隐藏实例和独立桌面，visible=false 会被拒绝。首次连接多个可用实例时指定 processId 或 targetDocument（路径、文件名、标题子串）。launch=true 仅在没有运行进程时正常可见启动。指定 targetDocument 时仅授权匹配文档，不影响同实例其他文档；需要授权新目标时可再次指定 processId 和 targetDocument。closeEmptyInstances 不关闭其他实例。")]
    public Task<CallToolResult> Connect(bool launch = false, bool visible = true, int? processId = null, string? targetDocument = null, bool closeEmptyInstances = false, CancellationToken ct = default) =>
        ActionSupport.ConnectRejection(visible) is { } rejection ? Reject(rejection, nameof(Connect)) :
        Do(w => w.Connect(launch, visible, processId, targetDocument, closeEmptyInstances), ct);

    [McpServerTool(Name = "sw_documents", ReadOnly = true), Description("只读列出打开文档、可见性 visible、授权状态 authorized/external、当前配置 configuration、活动状态、修改状态、只读状态、当前选中实体数量 selectionCount、正在编辑的活动草图 activeSketch 和会话句柄；存在任务外文档时仍可用于诊断。")]
    public Task<CallToolResult> Documents(CancellationToken ct = default) => Do(w => w.Documents(), ct, access: SessionAccessLevel.Diagnostic);

    [McpServerTool(Name = "sw_session_status", ReadOnly = true), Description("独立于 COM 队列读取已连接 SW 进程、本机所有运行中 SW 实例列表 allProcesses、可见对话框及最近一次会话核验的文档归属与暂停状态（documentOwnershipChecked=false 表示未主动扫描 COM 文档）。COM 等待时仍可查询。只读，不点击、不关闭、不自动重试建模。")]
    public Task<CallToolResult> SessionStatus(CancellationToken ct = default) => Do(w => w.SessionStatus(), ct, true);

    [McpServerTool(Name = "sw_document_new"), Description("使用本机模板创建 part/assembly/drawing 文档。template 可为明确的模板绝对路径。SOLIDWORKS 2026 在空实例中默认临时停用 CAM，最后一个文档关闭后恢复。keepCam=true 保留当前插件状态，创建装配体时有原生退出风险。")]
    public Task<CallToolResult> NewDocument(string kind, string? template = null, bool keepCam = false, CancellationToken ct = default) => Do(w => w.NewDocument(kind, template, keepCam), ct, quietEvents: true);

    [McpServerTool(Name = "sw_document_open"), Description("打开可见的原生零件、装配、工程图，默认只读。SOLIDWORKS 2026 在空实例临时暂停已加载的 CAM，最后一个文档关闭后恢复。新开或复用时实际只读状态必须与 readOnly 一致。文件已在另一可见实例打开时拒绝自动切换。")]
    public Task<CallToolResult> Open(string path, bool readOnly = true, CancellationToken ct = default) => Do(w => w.OpenDocument(path, readOnly), ct, quietEvents: true);

    [McpServerTool(Name = "sw_document_activate"), Description("显式激活文档，避免重建询问弹窗；返回 needsRebuild，实际重建由后续 sw_validate 执行。建模工具拒绝修改未激活文档。")]
    public Task<CallToolResult> Activate(string document, CancellationToken ct = default) => Do(w => w.Activate(document), ct, quietEvents: true, targetDocument: document);

    [McpServerTool(Name = "sw_document_close", Destructive = true), Description("关闭指定文档并释放其文件锁。默认拒绝丢失未保存更改；明确丢弃才传 discardChanges=true。确认无人接手后，releaseProcess=true 仅尝试正常退出本会话启动的空闲实例。曾出现任务外文档时保留进程并拒绝操作未授权文档。")]
    public Task<CallToolResult> Close(string document, bool discardChanges = false, bool releaseProcess = false, CancellationToken ct = default) => Do(w => w.Close(document, discardChanges, releaseProcess), ct, quietEvents: true, targetDocument: document);

    [McpServerTool(Name = "sw_document_save", Destructive = true), Description("保存原生文件或导出 STEP/IGES/Parasolid/STL/PDF/DXF/DWG。原生文件传 path=\"\"（且已保存过）配合 overwrite=true 可通过 Save3 原地保存；导出格式必须传绝对 path。precise=true 默认对含复杂曲线边界的实体零件 STEP 使用临时副本细分，提高曲线拟合精度，保留源模型；仅承诺实体几何。precise=false 使用 SW 原始导出。文件任务保存及截图后，确认无人接手再调用 sw_document_close(releaseProcess=true)。协同模式保持用户窗口打开。")]
    public Task<CallToolResult> Save(string document, string path = "", bool overwrite = false, bool precise = true, CancellationToken ct = default) => Do(w => w.Save(document, path, overwrite, precise), ct, quietEvents: true, targetDocument: document);

    [McpServerTool(Name = "sw_features", ReadOnly = true), Description("读取包含子特征的特征树、错误码、草图约束状态、尺寸名称和原生 SI 数值。")]
    public Task<CallToolResult> Features(string document, CancellationToken ct = default) => Do(w => w.FeatureTree(document), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_select"), Description("读取或设置模型选择集。readOnly=true 时只读获取用户当前在 SW 界面中鼠标选中的实体（面/边/特征/草图段/尺寸等），返回可直接用于后续建模工具的 entity 句柄、点击坐标 clickPointMm 与几何摘要（不要求先清空或重选）；readOnly=false 时使用 entities 精确设置或清空选择，支持 mark 与 append。装配面/边必须使用装配上下文对象。")]
    public Task<CallToolResult> Select(string document, string[]? entities = null, int mark = 0, bool append = false, bool readOnly = false, CancellationToken ct = default) => Do(w => w.Select(document, entities, mark, append, readOnly), ct, quietEvents: !readOnly, access: readOnly ? SessionAccessLevel.ReadOnlyTarget : SessionAccessLevel.Interactive, targetDocument: document);

    [McpServerTool(Name = "sw_reference_create", ReadOnly = true), Description("创建面、边等对象的持久引用，供模型保存后跨会话恢复；拓扑变化可能令其失效。")]
    public Task<CallToolResult> Persistent(string document, string handle, CancellationToken ct = default) => Do(w => w.Persistent(document, handle), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_reference_resolve", ReadOnly = true), Description("在明确的目标文档中恢复 base64 持久引用；检查错误码，不猜测替代实体。")]
    public Task<CallToolResult> ResolvePersistent(string document, string base64, CancellationToken ct = default) => Do(w => w.ResolvePersistent(document, base64), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_sketch_begin"), Description("在基准面或平面面句柄 support 上新建草图；未指定 support 时使用前三个基准面之一 planeIndex=0/1/2。threeD=true 在模型坐标系新建三维草图，此时不传平面。")]
    public Task<CallToolResult> SketchBegin(string document, string? support = null, int planeIndex = 0, bool threeD = false, CancellationToken ct = default) => Do(w => w.SketchBegin(document, support, planeIndex, threeD), ct, quietEvents: true);

    [McpServerTool(Name = "sw_sketch_entities"), Description("三维草图以模型 [x,y,z] 坐标创建 point/line/centerline，点用 {kind:'point',position:[x,y,z]}。二维草图按局部坐标创建几何，单位 mm。entities: [{kind:'rectangle'|'line'|'centerline',start:[x,y],end:[x,y]},{kind:'circle',center:[x,y],radiusMm:5},{kind:'arc',center:[x,y],start:[x,y],end:[x,y],clockwise:false}]。精确批量绘制可用 inferRelations=false 关闭自动捕捉和推理。返回每个实体句柄；错误可能留下已创建元素。")]
    public Task<CallToolResult> SketchEntities(string document, JsonElement entities, bool inferRelations = true, CancellationToken ct = default) => Do(w => w.SketchEntities(document, entities, inferRelations), ct, quietEvents: true);

    [McpServerTool(Name = "sw_sketch_spline"), Description("在活动二维草图创建三次非有理 B-spline；controlPointsMm 是局部 [x,y] 控制点，knots 可省略以生成夹持均匀节点。逐点读回核对形状。fixedShape 默认 false；true 显式固定控制多边形定义的曲线，其他几何仍需设计约束。")]
    public Task<CallToolResult> SketchSpline(string document, double[][] controlPointsMm, double[]? knots = null, bool fixedShape = false, CancellationToken ct = default) => Do(w => w.SketchSpline(document, controlPointsMm, knots, fixedShape), ct, quietEvents: true);

    [McpServerTool(Name = "sw_sketch_relation"), Description("对实体添加明确几何关系。线使用 sgHORIZONTAL2D/sgVERTICAL2D；两点使用 sgHORIZONTALPOINTS2D/sgVERTICALPOINTS2D（旧名 sgVERTPOINTS2D 自动兼容）。另支持 sgCOINCIDENT/sgATPIERCE/sgPARALLEL/sgPERPENDICULAR/sgTANGENT/sgCONCENTRIC/sgSAMELENGTH/sgSYMMETRIC/sgFIXED。需核对关系对象和求解结果，不用全部固定代替设计约束。")]
    public Task<CallToolResult> Relation(string document, string[] entities, string relation, CancellationToken ct = default) => Do(w => w.Relation(document, entities, relation), ct, quietEvents: true);

    [McpServerTool(Name = "sw_dimension_add"), Description("为选择实体添加驱动尺寸并读回。dimensionType=-1 自动，11 水平，12 垂直，5 半径，6 直径。positionMm=[x,y,z]；value 配合 unit=mm/m/deg/rad。返回 name 全名及 localName 文档内名称；后者可在文件保存改名后用于 sw_dimension_set。实际类型以 displayType 为准。")]
    public Task<CallToolResult> DimensionAdd(string document, string[] entities, double[] positionMm, double value, string unit = "mm", int dimensionType = -1, CancellationToken ct = default) => Do(w => w.DimensionAdd(document, entities, dimensionType, positionMm, value, unit), ct, quietEvents: true);

    [McpServerTool(Name = "sw_dimension_set"), Description("按 sw_features 返回的尺寸全名修改驱动值，并重建和验证。方程驱动/参考尺寸可能拒绝写入。")]
    public Task<CallToolResult> DimensionSet(string document, string name, double value, string unit = "mm", CancellationToken ct = default) => Do(w => w.DimensionSet(document, name, value, unit), ct, quietEvents: true);

    [McpServerTool(Name = "sw_sketch_fully_define"), Description("以 datum 实体或模型原点为基准，给草图补齐尺寸。默认保留关系；relationMask 可显式指定 swSketchFullyDefineRelationType_e 位掩码，不使用固定约束。必须以返回的 constrainedStatus=3 确认完全定义。")]
    public Task<CallToolResult> FullyDefine(string document, string? datum = null, int relationMask = 0, CancellationToken ct = default) => Do(w => w.FullyDefine(document, datum, relationMask), ct, quietEvents: true);

    [McpServerTool(Name = "sw_sketch_end"), Description("结束草图，返回用于后续拉伸的特征句柄及约束状态。")]
    public Task<CallToolResult> SketchEnd(string document, CancellationToken ct = default) => Do(w => w.SketchEnd(document), ct, quietEvents: true);

    [McpServerTool(Name = "sw_extrude"), Description("对已结束草图拉伸凸台或切除，depthMm 为 mm（切除且 endCondition=through_all 时可省略或 <=0）；endCondition=blind/mid_plane，切除还支持 through_all；支持 reverse 反向与可选特征名 name。返回特征及重建/几何报告。")]
    public Task<CallToolResult> Extrude(string document, string sketch, double depthMm = 0, bool cut = false, string endCondition = "blind", bool reverse = false, string? name = null, CancellationToken ct = default) => Do(w => w.Extrude(document, sketch, depthMm, cut, endCondition, reverse, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_geometry", ReadOnly = true), Description("分页查询零件 bodies/faces/edges。实体包围盒通过极值点精算，面包围盒为近似；边含顶点位置、面含面积法向量，单位 mm/mm²。")]
    public Task<CallToolResult> Geometry(string document, string kind = "bodies", int offset = 0, int limit = 100, CancellationToken ct = default) => Do(w => w.Geometry(document, kind, offset, limit), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_validate"), Description("强制重建，报告特征/草图错误、实体数、体积 mm³、极值包围盒 mm；检查解析导引和受控扭转的持久输入一致性。precise=true 对完整同轴圆锥/圆柱，或裁剪边界可核实的非有理多项式曲面使用实际边界积分，返回 volumeIntegration；其他复杂边界尝试周期面细分并返回 volumeRefinement。nativeVolumeMm3 始终保留原始读数；precise=false 只读原始估计。报告当前配置、单位和有效驱动草图状态。expectations 可指定零件 solidBodies、configuration、boxMm/boxToleranceMm、volumeMm3/volumeToleranceMm3、dimensions、holeCount、holes，逐项返回 acceptance。装配报告有效组件及约束状态。细分未收敛时体积验收为 unknown。数值收敛不保证任意形状的误差，交付需独立 STEP 和边界验算。")]
    public Task<CallToolResult> Validate(string document, bool precise = true,
        [Description("零件目标。dimensions 项用 name/value/unit/tolerance，holes 项用 centerMm/diameterMm/toleranceMm，可选 depthMm 以及 axis/angularToleranceDeg。未传目标时 acceptance=null。")] JsonElement? expectations = null, CancellationToken ct = default) => Do(w => w.Validate(document, precise, expectations), ct, quietEvents: true, targetDocument: document);

    [McpServerTool(Name = "sw_component_add"), Description("在装配中插入本地零件/子装配，以真实变换矩阵设置位置，translationMm=[x,y,z]。必要时加载源文档并保持打开；fixedComponent 控制固定，rotation 选择 3×3 右手正交旋转矩阵。")]
    public Task<CallToolResult> ComponentAdd(string document, string path, double[] translationMm, bool fixedComponent = false, double[]? rotation = null, CancellationToken ct = default) => Do(w => w.AddComponent(document, path, translationMm, fixedComponent, rotation), ct, quietEvents: true, targetDocument: document);

    [McpServerTool(Name = "sw_components", ReadOnly = true), Description("读取装配组件句柄、路径、固定/抑制状态、实际约束状态及查询错误、变换矩阵和零件文档句柄。constrainedStatus=3 才是完全约束；固定组件单独判定。")]
    public Task<CallToolResult> Components(string document, CancellationToken ct = default) => Do(w => w.Components(document), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_component_transform"), Description("设置浮动组件精确位置并重建读回；translationMm 为 mm，rotation 为 SW 格式的 3×3 右手正交矩阵，默认单位阵。配合覆盖或固定组件会返回错误。")]
    public Task<CallToolResult> Transform(string document, string component, double[] translationMm, double[]? rotation = null, CancellationToken ct = default) => Do(w => w.Transform(document, component, translationMm, rotation), ct, quietEvents: true);

    [McpServerTool(Name = "sw_mate_add"), Description("两个装配上下文实体添加基础配合（重合/同心/垂直/平行/相切/距离/角度/swMateLOCK 锁定）。mateType/alignment 用 swMateType_e/swMateAlign_e 查询；距离 mm，角度 deg。同心配合可 lockRotation=true；距离或角度配合可 flip=true 切换另一解。返回错误码及实际约束报告，必须核对最终变换方向。")]
    public Task<CallToolResult> Mate(string document, string[] entities, int mateType, int alignment = 0, double distanceMm = 0, double angleDeg = 0, bool lockRotation = false, bool flip = false, CancellationToken ct = default) => Do(w => w.Mate(document, entities, mateType, alignment, distanceMm, angleDeg, lockRotation, flip), ct, quietEvents: true);

    [McpServerTool(Name = "sw_interference"), Description("检查整个装配干涉，保存并清空选择以检查整装配，完成后恢复选择和标记，返回组件对及体积 mm³。coincidence 控制接触；complete=false 表示有未解析组件，不能宣称整装配无干涉。抑制组件单独列出。expectations 可指定 configuration、active/suppressed 完整实例名清单、pairs[{first,second,minMm}] 验收当前位姿的零件间隙。")]
    public Task<CallToolResult> Interference(string document, bool coincidence = false,
        [Description("当前装配的 configuration、active 和 suppressed 实例名数组、pairs[{first,second,minMm}]。未指定的清单不核验。")] JsonElement? expectations = null, CancellationToken ct = default) => Do(w => w.Interference(document, coincidence, expectations), ct, quietEvents: true);

    [McpServerTool(Name = "sw_fillet"), Description("为明确边句柄创建统一半径圆角，radiusMm 单位 mm；切线传播开启。返回重建和几何验证。")]
    public Task<CallToolResult> Fillet(string document, string[] edges, double radiusMm, string? name = null, CancellationToken ct = default) => Do(w => w.Fillet(document, edges, radiusMm, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_chamfer"), Description("为明确边句柄创建距离-角度倒角，widthMm 为 mm，angleDeg 为度。")]
    public Task<CallToolResult> Chamfer(string document, string[] edges, double widthMm, double angleDeg = 45, string? name = null, CancellationToken ct = default) => Do(w => w.Chamfer(document, edges, widthMm, angleDeg, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_revolve"), Description("按草图特征和轴实体句柄创建实体旋转/旋转切除，axis 通常是草图中心线，angleDeg 范围 (0,360]。")]
    public Task<CallToolResult> Revolve(string document, string sketch, string axis, double angleDeg = 360, bool cut = false, string? name = null, CancellationToken ct = default) => Do(w => w.Revolve(document, sketch, axis, angleDeg, cut, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_reference_plane"), Description("在零件中相对平面面/基准面创建偏置基准面，offsetMm>0，reverse 翻转偏置方向。返回可用于 sw_sketch_begin.support 的 feature。需要以草图坐标变换或面位置验证实际方向。")]
    public Task<CallToolResult> ReferencePlane(string document, string reference, double offsetMm, bool reverse = false, string? name = null, CancellationToken ct = default) => Do(w => w.ReferencePlane(document, reference, offsetMm, reverse, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_linear_pattern"), Description("零件特征线性阵列；features 为种子特征句柄，direction 为直边/草图线/轴句柄。count 包含种子，spacingMm 为相邻间距。可指定 direction2、count2、spacing2Mm 创建完整二维阵列。geometryPattern 默认 false。返回重建、约束与体积报告；必须核对实际实例位置。")]
    public Task<CallToolResult> LinearPattern(string document, string[] features, string direction, int count, double spacingMm, bool reverse = false, string? direction2 = null, int count2 = 1, double spacing2Mm = 0, bool reverse2 = false, bool geometryPattern = false, string? name = null, CancellationToken ct = default) => Do(w => w.LinearPattern(document, features, direction, count, spacingMm, reverse, direction2, count2, spacing2Mm, reverse2, geometryPattern, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_circular_pattern"), Description("零件特征圆周阵列；axis 为圆柱面/基准轴/直线轴实体句柄，count 包含种子。equalSpacing=true 时 angleDeg 为分布总角度，360 为完整均布圈；false 时为相邻项角度且不得重叠一圈。必须核对实际孔位及数量。")]
    public Task<CallToolResult> CircularPattern(string document, string[] features, string axis, int count, double angleDeg = 360, bool equalSpacing = true, bool reverse = false, bool geometryPattern = false, string? name = null, CancellationToken ct = default) => Do(w => w.CircularPattern(document, features, axis, count, angleDeg, equalSpacing, reverse, geometryPattern, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_sweep"), Description("实体扫描。mode=native 默认原生 Sweep，profile 与 diameterMm 二选一；支持 cut/merge/guides，变截面用 Pierce 驱动。twistAngleDeg 在 [-360,360]，非零原生恒定扭转须显式截面且无 guides；原生转角精度需要独立检查。mode=analytic：首实体、完全定义圆截面+直线路径+单条内侧圆弧，按关联母线旋转。mode=polynomial：首实体、完全定义矩形+从中心出发的垂直直线路径、非零扭转角；按固定误差预算生成多项式 BaseBody，源输入变化后须在新零件重新生成，校验及保存会检查持久输入一致性。两种替代模式均要求 cut=false/merge=true，返回 nativeInterpolation=false；polynomial 不接受 guides。必须检查体积、边界和独立 STEP。")]
    public Task<CallToolResult> Sweep(string document, string path, string? profile = null, double? diameterMm = null, bool cut = false, bool merge = true, string[]? guides = null, string? name = null, string mode = "native", double twistAngleDeg = 0, CancellationToken ct = default) => Do(w => w.Sweep(document, path, profile, diameterMm, cut, merge, guides, name, mode, twistAngleDeg), ct, quietEvents: true);

    [McpServerTool(Name = "sw_loft"), Description("实体放样。mode=smooth 默认原生 Blend；sectionwise 对相邻截面逐段放样，要求 merge=true、closed=false、无 guides。smooth 的 guideInfluence=0下一导引/1下一尖角/2下一边/3全局。mode=analytic 显式解析至面拉伸：仅支持首实体、全部输入完全定义、cut=false/merge=true/guideInfluence=0；开口为两个矩形+四条成对平移圆弧；closed=true 为至少三个径向矩形+上下内外四整圆。全部输入必须几何一致，否则拒绝；保留关联草图和持久输入检查，不冒充原生 Blend。返回实际 algorithm/nativeInterpolation。")]
    public Task<CallToolResult> Loft(string document, string[] profiles, string[]? guides = null, bool cut = false, bool merge = true, bool closed = false, string mode = "smooth", int guideInfluence = 0, string? name = null, CancellationToken ct = default) => Do(w => w.Loft(document, profiles, guides, cut, merge, closed, mode, guideInfluence, name), ct, quietEvents: true);

    [McpServerTool(Name = "sw_curve_check", ReadOnly = true), Description("检查草图直线/圆/圆弧/样条到零件实体边界的采样偏差。sketches 为已结束草图特征，忽略构造线；target=edges 检查实体边，faces 检查裁剪面。默认每段 33 点、toleranceMm=1e-6；返回最大偏差、最差点、最近边界点和 sampledDeviationWithinTolerance。不适用于内部中心路径。使用真实裁剪参数范围，采样通过不是全区间误差证明。")]
    public Task<CallToolResult> CurveCheck(string document, string[] sketches, double toleranceMm = 1e-6, int samplesPerSegment = 33, string target = "edges", CancellationToken ct = default) => Do(w => w.CurveCheck(document, sketches, toleranceMm, samplesPerSegment, target), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_component_entity", ReadOnly = true), Description("将零件中的面/边/特征转换为指定组件的装配上下文实体；用于精确配合，避免坐标或同名实体歧义。")]
    public Task<CallToolResult> ComponentEntity(string document, string component, string sourceEntity, CancellationToken ct = default) => Do(w => w.ComponentEntity(document, component, sourceEntity), ct, access: SessionAccessLevel.ReadOnlyTarget, targetDocument: document);

    [McpServerTool(Name = "sw_view_capture"), Description("通过 SW API 输出模型标准视图并返回 MCP PNG 图像，供 Agent 视觉核验。path 为不存在的 .bmp 绝对路径；view=1前/2后/3左/4右/5上/6下/7等轴测。会改变当前视图。")]
    public async Task<CallToolResult> Capture(string document, string path, int view = 7, int width = 1280, int height = 960, CancellationToken ct = default)
    {
        byte[]? bytes = null;
        var result = await Do(w => { var capture = w.Capture(document, path, view, width, height); bytes = capture.Png; return capture.Metadata; }, ct, quietEvents: true, targetDocument: document);
        if (bytes != null) result.Content = [..result.Content, ImageContentBlock.FromBytes(bytes, "image/png")];
        return result;
    }

    [McpServerTool(Name = "sw_simulation", ReadOnly = true), Description("读取 SOLIDWORKS Simulation 算例、网格、材料、约束、载荷与结果云图状态，并返回可传入 sw_api_invoke 的 ICosmosWorks/ICWStudy 句柄。")]
    public Task<CallToolResult> Simulation(string document, string? studyName = null, CancellationToken ct = default) => Do(w => w.SimulationStatus(document, studyName), ct);

    [McpServerTool(Name = "sw_simulation_setup"), Description("创建、配置、激活或删除 SOLIDWORKS Simulation 算例并设置材料（库材料或各向同性自定义）、约束（fixed/immovable/symmetric/roller/hinge/reference）及载荷（force/torque/pressure/gravity/temperature/convection）。action=create/configure/activate/delete/delete_load_or_restraint；支持 analysisType/meshType/itemName/modeCount/steadyState。")]
    public Task<CallToolResult> SimulationSetup(string document, string studyName, string action = "create", string analysisType = "static", string meshType = "solid", JsonElement? material = null, JsonElement? restraints = null, JsonElement? loads = null, string? itemName = null, int? modeCount = null, bool steadyState = true, CancellationToken ct = default) =>
        Do(w => w.SimulationSetup(document, studyName, action, analysisType, meshType, material ?? default, restraints ?? default, loads ?? default, itemName, modeCount, steadyState), ct,
            quietEvents: action?.Trim().ToLowerInvariant() is not ("read" or "status" or "list"));

    [McpServerTool(Name = "sw_simulation_run"), Description("生成 Simulation 网格并运行算例求解（static/frequency/buckling/thermal 等），返回单元/节点数、最差雅可比比率、求解耗时与可用结果云图名称。")]
    public Task<CallToolResult> SimulationRun(string document, string? studyName = null, double? elementSizeMm = null, double? toleranceMm = null, string quality = "high", bool remesh = false, bool solve = true, CancellationToken ct = default) =>
        Do(w => w.SimulationRun(document, studyName, elementSizeMm, toleranceMm, quality, remesh, solve), ct, quietEvents: true);

    [McpServerTool(Name = "sw_simulation_results", ReadOnly = true), Description("读取 Simulation 算例结果：结构应力/位移/应变/安全系数/指定实体支反力、模态频率与质量参与率、屈曲载荷因子及热稳态温度与热通量；可选 activatePlot 激活云图供 sw_view_capture 截图。")]
    public Task<CallToolResult> SimulationResults(string document, string? studyName = null, int step = 1, string stressComponent = "von_mises", string displacementComponent = "ures", string fosCriterion = "von_mises", string[]? reactionEntities = null, string? activatePlot = null, CancellationToken ct = default) =>
        Do(w => w.SimulationResults(document, studyName, step, stressComponent, displacementComponent, fosCriterion, reactionEntities, activatePlot), ct);
}
