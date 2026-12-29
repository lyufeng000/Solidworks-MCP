# 实现与扩展

## 工程验收路径

MCP 与 CLI 共用 `SwWorker`。`EngineeringValidation.cs` 读当前配置、单位、草图状态和几何，按显式目标返回逐项结果。`EngineeringMath.cs` 提供有限线段距离、状态聚合及公差计算。`DfmAndMoldAnalysis.cs` 保留分工艺筛查，`Fdm.cs` 按输入的成形坐标和设备空间检查打印候选。软件不自动拆件或覆盖原模型。`BatchEngine.cs` 对步骤返回值执行 `require`，条件失败保留本步证据并停止。详见[建模与工程验收](engineering.md)。

## 数据流

```text
Agent / MCP 客户端
        │ stdio JSON-RPC（官方 MCP C# SDK）
        ▼
SwTools：91 个工具，JSON 参数和结构化结果
        │ 排队
        ▼
SwWorker：专用 STA 线程 + Windows 消息泵 + 跨服务进程互斥锁
        │ .NET COM Interop
        ▼
本机 SOLIDWORKS：文档、草图、特征、实体、装配
```

`SwTools.cs` 只负责协议包装和工具定义；`SwWorker.cs` 负责线程、连接、句柄与通用调用；`Modeling.cs`、`Finishing.cs` 和 `ComplexModeling.cs` 实现建模行为；`ApiCatalog.cs` 从已安装的 Interop 生成检索信息。`NativeApiCatalog.cs` 通过 `LoadTypeLibEx(REGKIND_NONE)` 按需读取指定厂商类型库，无需注册。`NativeCommands.cs` 维护受控 `SwKnownCommand` / `swCommands_e` 命令白名单，禁止任意命令 ID。`AddIns.cs` 管理插件查询、限定的 Simulation 许可命令和 CAM 会话状态。`DocumentManagerService.cs` 提供独立于 `SwWorker` COM 队列的 `SwDocumentMgr` 无头文档读写服务，仅从环境变量 `SW_DM_LICENSE_KEY` 读取用户自带密钥，不启动 `SLDWORKS.exe`。

## COM 线程与生命周期

全部 COM 调用、序列化期间的接口查询都在一个 STA 线程执行。后台循环处理 Windows 消息；OLE 消息过滤器仅在 COM 报“忙、稍后重试”时重试被拒绝的调用，最多约 10 秒，不擅自重复已执行的建模操作。

同一 Windows 会话内的本服务进程使用命名 Mutex 串行操作。此锁不能阻止人手操作 SW，也不能把多个 MCP 调用变成一个原子事务。写操作通过文档句柄校验活动文档，避免用户切换窗口后修改错模型。

MCP 退出只释放自身对象引用，不退出 SW。SW 退出后再次连接会清理失效句柄。读取 API 元数据不要求 SW 已启动。

### 专项工作流边界

- `SwTools.Workflows.cs` 与 `SwTools.Plastics.cs` 注册专项入口。通过 `Cli/ToolRegistry.cs` 解析命令，命令帮助与 MCP 参数来自相同定义。Flow 厂商日志可能写入进程标准输出。stdio 模式保留单独的协议输出句柄，将原生 stdout 转到 stderr。
- `BridgeAddinHost.cs` 与 `src/BridgeAddin/BridgeAddin.cs` 实现 Tier 3 统一常驻轻量 `ISwAddin` 桥接器（`SolidworksMcp.BridgeAddin.dll`，`protocolMajor=1`），仅开放固定白名单操作码（`inspection`、`scan_mesh`、`legacy_motion`、`brep_summary`、`assembly_transforms`、`undo_marker`/`undo_events`、`auto_drawing_probe`/`auto_drawing_enqueue`/`auto_drawing_poll`/`auto_drawing_generate`），严禁任意反射、脚本或程序集路径执行。主机侧通过 `%LOCALAPPDATA%\SolidworksMcp\bridge-shadow\<sha8>\` Shadow-Copy 副本向 `HKCU` 注册并清理过期目录，避免 .NET 4.8 同 AppDomain 锁定安装目录 DLL；同时自动删除 `HKCU\Software\SolidWorks\AddInsStartup\{clsid}` 并在本会话启动的实例退出前优雅卸载。
- `InspectionHost.cs` 保留对历史单次桥接组件 `SolidworksMcp.InspectionBridge.dll` 与 `SolidworksMcp.NativeBridge.dll` 的平滑回退兼容；默认优先走常驻 `BridgeAddinHost`，仅在 `SolidworksMcp.BridgeAddin.dll` 缺失时自动回退。`SWAutoDrawings.AutoDrawingsComBridge` 严格禁止跨进程 `CoCreateInstance`，仅允许在 `SLDWORKS.exe` 同进程 `BridgeAddin` 内激活并轮询真实任务终态。
- `ActionSupport.cs` 定义受限工具的动作清单。MCP 在进入 COM 队列前拦截未实现动作，CLI 在发送请求前检查，批处理在预检阶段拒绝包含已知未实现动作的计划。窗口状态探针只用于诊断。进程内桥接器只向自己的消息窗口调度白名单请求。
- `FlowResults.cs` 使用明确指定的 FLD。收敛判据须核对同次求解的目标记录。`FlowFieldGrid.cs` 以毫米生成规则坐标，按米调用场量求值器。VTI 保留原场量顺序，标记 6、7、8 同时存在时另存速度向量。
- `ToolboxCatalog.cs` 通过 Windows SQLite 只读访问本机启用的目录。有限的配置表达式由 `ToolboxRules.cs` 解析。无法确定的字段或冲突尺寸会阻止创建。模型只在临时工作文件中改变，另存前校验尺寸、压缩状态和实体。
- `CamInterfaces.cs` 和 `CamSimulation.cs` 仅声明所需的双接口成员。运行前核对文档、单位和装夹，写操作需显式确认。后处理会再次调用差异仿真。

## 对象与类型

普通对象返回 `{"ref":"sw:42","interfaces":[...]}`。`interfaces` 仅列常见识别类型；空数组不表示对象没有 COM 接口，管理器类型可按获取它的方法返回类型和官方文档判断。

对象表保留 RCW 并用 IUnknown 身份去重，记录所属文档。关闭文档后清理其句柄。数组较大时保留数组句柄并分页读取。不要跨 MCP 进程保存普通句柄；跨会话采用文档路径加持久引用。

通用调用只反射已加载的 SOLIDWORKS 主 Interop 接口，不提供任意 C#、Shell 或宏执行。使用带名称的参数，可处理属性索引参数和 out/ref 参数。事件连接、原生内存指针、需要手工缓冲区的 `IGet*`/`ISet*` 等接口拒绝执行，应选 Automation/SAFEARRAY 对应成员。

这不是完整的权限隔离机制：正常 CAD API 本身就能更改模型、首选项及配置。应只向有权编辑模型的本机 Agent 提供服务。

## 单位与坐标

专用工具把 mm 和 deg 转成 SW 原生 m 和 rad。通用 API 不猜测单位。尺寸工具同时核对线性/角度类型和写入后的实际数值。

草图几何输入采用草图局部坐标；不同基准面或实体面需要读取 `ISketch.ModelToSketchTransform`。组件变换采用 SW 的 16 项矩阵布局：前 9 项为旋转，9..11 为平移（m），12 为比例 1，其余保留 0。输入旋转验证正交性与行列式 +1，重建后再核对实际变换。

面包围盒是 SW 提供的近似值。实体包围盒用 6 个 `GetExtremePoint` 极值点计算，适合数值验收。曲面法向量的查询与点位有关；`IFace2.Normal` 主要用于平面，复杂曲面需查询 Surface/Evaluate。

原始体积由 `IModelDocExtension.GetMassProperties2(2, out status, false)` 读取，启用隐藏实体后在 finally 恢复原设置，并检查返回状态。`nativeVolumeMm3` 始终保留该读数。`volumeIsNumericalEstimate` 明确说明结果性质，不能把最高精度等级解释为固定绝对误差。

`AxisymmetricVolume.cs` 识别完整同轴圆柱/圆锥与垂直环形端面，从真实圆边界半径、轴向距离和面法向计算有向圆台体积。所有面均匹配才应用，内孔按朝向扣除；不以近似 `GetArea` 积分。含局部孔、斜端面、非同轴或 B-spline 的实体退出此通道。`volumeIntegration` 给出各段证据，`nativeVolumeMm3` 保持原生读数。

`ComplexModeling.cs` 采用 SW 原生特征，明确管理选择 mark 并在 finally 清空选择。扫描关闭高级平滑、切向保持与光滑面合并以保留分段解析几何。逐段放样建立相邻截面的独立特征，返回所有 `features`；中间截面修改会重建相邻两段。它不是整体光滑放样的透明替代，且不是事务，失败后先检查已创建的段。

`Precision.cs` 为含复杂曲线边界的实体调用 `IBody2.GetProcessedBody2`，在临时副本上逐级缩小周期面角度。每级从原实体重新生成，使用 `IBody2.GetMassProperties(1)` 积分；至少三级后检查相邻级变化量，最多 2048 分段角度等级、20000 面。多实体均分 `1e-6 mm³` 变化预算。报告不收敛时，Agent 不应据此宣称精度合格；精细 STEP 导出直接拒绝该情况。

STEP 将收敛后的副本插入临时零件，检查实体数，再调用 SW 原始导出器。finally 关闭临时零件、恢复源文档并释放临时实体 RCW。该路径不修改源特征，不主动设置 SW 全局精度选项；不缓存修改前的实体，也不使用解析预期或偏移补偿。源文件保留参数设计，精细 STEP 只承诺实体几何。独立 Open CASCADE 仅是测试依赖，不参与服务端计算。

装配约束由每个实例的 `IComponent2.GetConstrainedStatus` 查询，固定/抑制状态单独保留；查询失败返回 HRESULT，不默认完全约束。干涉结果另列抑制及未解析组件，避免对缺少解析模型的检测给出完整性承诺。

## 错误与取消

工具错误使用 MCP `isError=true`，包含中文说明、异常类型、HRESULT 和恢复提示。原生方法返回的布尔值/枚举仍需由上层按语义判断；不能统一假设 `0` 为成功。例如 `swAddMateError_NoError=1`。

取消仅保证尚未开始的排队调用不会执行。正在执行的同步 COM 调用无法安全强制中断；它可能继续完成并修改文档。超时后首先读取状态，不重复提交。应用弹窗、长重建和许可证等待需要外部处理。

不提供跨操作自动回滚，也不自动创建模型备份。建模失败时保留错误上下文和已完成特征，Agent 必须检查实际状态。

## 扩展步骤

1. 先用 `sw_api_search` 和 `sw_api_describe` 查本机已有接口。
2. 通过通用入口证明调用前置条件、选择 mark、返回码、单位和几何结果。
3. 高频或易误用能力写成 `SwWorker` 专用方法，明确输入和后置条件。
4. 在 `SwTools` 注册工具，补中文描述，不把实现细节塞进产品操作参数。
5. 使用独立测试文档，验证数值、约束和错误路径，再更新验证矩阵。

目前目录只包含主建模库与 swconst 的发现能力。增加 Simulation、Motion 等插件应另做类型库来源、接口命名冲突、加载与许可证状态、对象生命周期和实机场景验证，不应简单标记为已支持。

## 解析导引构造

`AnalyticGuided.cs` 在模型坐标中识别全部输入的解析几何关系，识别距离阈值为 `1e-10 m`。它生成具有原生源引用的转换草图、端点约束和至面拉伸/完整旋转。`mode=analytic` 是显式选择，返回真实算法，不替换默认插值行为。

文档内持久化全部输入、辅助草图和输出特征的引用。验证重新识别输入、比对辅助轮廓和终止定义，失败加入 `featureIssues` 并阻止保存。同一基准面可能返回不同 COM 包装，引用一致性采用持久引用而非仅比较 IUnknown 地址。保存重开、尺寸变体和负向输入测试见 `tests/analytic.py`。

## 多项式边界与生成实体

`Splines.cs` 校验并读回草图 B-spline；`BoundaryVolume.cs` 从实际曲面及裁剪边界积分，使用局部非零基函数控制计算量；`PolynomialTwist.cs` 生成有误差预算的扭转实体，保留并核对持久源输入。生成实体不是原生 Sweep；输入变化后拒绝保存旧结果。详见 [自由曲面指南](freeform-modeling.md)。
