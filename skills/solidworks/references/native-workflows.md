# 工程图、原生插件与事件

先用 `sw doc capabilities` 核对 SW 版本、Interop 和 `api.nativeTypeLibraries`。用 `sw doc addins` 查看注册项，连接后用 `sw doc addins --action probe` 检查哪些插件能提供自动化回调。回调状态不能判断许可是否够用。

## 接口与验收

- `sw select api-search --library nikcommonapi2 --query "IModelDoc CloneProject"` 检索 Flow 交互库。其他原生库使用能力清单的完整 `name`，包括 `tlb:` 前缀。按 source、libId、version、lcid 识别同名库。查询结果中的 errors 和 complete 描述解析缺失，nameKnown=false 时参数名是占位符。
- Interop 调用先查 `sw select api-describe`。纯输出可省略，输入输出双向参数须给初值。用 `$ref` 引用当前会话的对象，用 `$enum` 传枚举，用 `$array` 和 items 传有类型的数组。用批处理传递上一步的 value.ref 或 outParameters。原生 TLB 检索不开放任意函数调用。
- `sw doc coverage` 统计当前服务进程中进入工具操作的调用和错误。进程重启后清零。数据不表示原生计算收敛或通过工程验收。
- `sw doc events --action start --track-add-ins true` 开启应用通知（可按需附加 `--track-idle true` 启用 >=1000ms 节流的空闲事件），指定 `--document` 再次 start 可订阅该文档的重建、保存、选择、配置、特征树增删改名、撤销重做、自定义属性、装配配合/上下文编辑、图纸页/视图与销毁事件，并可用 `--track-view true` 订阅活动视图显示模式/选集清除/销毁与 >=500ms 节流视图变换（不订阅每帧重绘）。插件回调变化只在 start/read 采样。用 `sw doc events --action read` 分页，after 取上次末条 sequence，检查 dropped。结束用 `sw doc events --action stop`。
- `sw doc headless`（`sw_docmgr`）提供独立于 `SLDWORKS.exe` 与 COM 队列的 `SwDocumentMgr` 无头读写能力，仅从环境变量 `SW_DM_LICENSE_KEY` 读取用户自带密钥（绝不内置或提取厂商密钥）。`--action status` 查询注册、Interop 与密钥就绪状态；`--action read` 无头读取摘要、文档/配置自定义属性、质量属性、切割清单及可选外部引用/组件/BOM；`--action set_property` / `delete_property` 需 `--confirm true`；`--action thumbnail` 需新 `.png` 路径 `--output-path`（拒绝覆盖）。未配置密钥时 `status`/`read` 返回 `available=false` 与降级提示，写操作明确报错并引导改用 `sw doc open`。
- `sw doc bridge`（`sw_bridge`）驱动 Tier 3 统一常驻轻量进程内桥接器（`SolidworksMcp.BridgeAddin.dll`，经 `%LOCALAPPDATA%\SolidworksMcp\bridge-shadow\<sha8>\` Shadow-Copy 副本隔离，仅允许固定白名单操作码）。`--action status` 默认只读探测（`--load true` 按需加载并返回 `protocolMajor=1`、`capabilities` 与 `trackingCookie`）；`brep_summary` / `assembly_transforms` 单次进程内批量读取零件可见实体摘要或装配体全部组件 16-double 位姿矩阵；`undo_begin` / `undo_finish` / `undo_step`（`1..20`） / `undo_marker`（挂载 `ISwUndoAPIHandler`，需 `--confirm true`）与 `undo_events` 控制事务撤销与回调日志；`track_set` / `track_get` / `track_remove` / `track_find`（`topoType=body/face/edge/vertex/all`）经 `RegisterTrackingDefinition` 实现跨重建内存态拓扑追踪（不随文件保存持久化）。

## 工程图和 Inspection

1. 保存零件或装配体，保留模型句柄。新建 drawing，指定适用的 drwdot 模板。
2. 调用 `sw doc drawing`，用 action=view、document、model 和 viewName 添加视图。英文标准名称如 *Front 会映射为本机名称。xMm、yMm 是相对图纸原点的中心坐标。scale 是实际比值。
3. 用 action=dimensions 导入模型尺寸，读取当前页的 views、outlineMm、dimensionCount 和原生单位的 valueSI。部分模型没有可导入的尺寸。核对遮挡、比例和排布。
4. 如需独立静态编号，使用 action=mark。它在当前页各尺寸旁放置数字气泡，已有同类标注时拒绝重复。改变图纸或尺寸后人工复核位置与编号。正式检验工程使用下述 Inspection 流程。
5. 用 `sw doc save` 分别输出 SLDDRW 和 PDF。重开图纸后核对引用路径、视图、尺寸与标注。
6. **SW 2026 `SWAutoDrawingsAddIn` 同进程自动出图**：严禁跨进程 `CoCreateInstance`。先用 `sw doc drawing --document session --action auto_probe` 通过常驻 `BridgeAddin` 探测插件与本地 ONNX 模型（`layout_model.onnx` / `holeCallout_model.onnx`）状态；就绪后对已保存零件/装配体传 `--action auto_generate --save-folder <已存在目录> --confirm true`（可选 `--drawing-standard` 与 `--template`，拒绝覆盖已有 `.slddrw`），桥接器会在进程内轮询至任务终态并回报真实结果与 `taskErrorDetails`，不可用或失败时请改用上述常规 `sw doc drawing` 流程。

Inspection 优先使用正常启动且已加载 Inspection 的 SW 实例。自动化启动时手工加载可能出现模板路径提示。确认回调后，在已保存且可写的活动工程图上使用 `sw inspect inspection`。先 read，再 create，默认采用本机 default.swidot，可给出自有模板。写入使用随附的 .NET Framework 加载项，在当前用户下临时注册执行，完成后卸载并清理。已有工程不会被替换。自动提取后先检查 characteristicIds，手动模式才使用 add。用 balloons 应用气泡设置，再保存并重开核对编号。不要盲目重试未确认的写入。

## 前台操作和文件边界

这些专项以简体中文 SOLIDWORKS 2026 SP5.2 为实测环境。插件须已安装并有相应许可。先核对 `sw doc status`、文档路径和活动配置。测试时使用工作目录中的新模型。每个专项在独立实例中完成可降低插件相互影响。

- DFMXpress、TolAnalyst、Plastics、FeatureWorks 和 ScanTo3D 曲面向导会访问原厂窗口。保持桌面解锁、目标程序在前台、属性页及图形区可见。TolAnalyst 和 Plastics 部分步骤会暂时移动鼠标，期间不要切换窗口。遇到陌生提示先检查状态和原文。
- 三维草图用 `sw sketch begin --three-d true`。在 `entities` 中用 `{"kind":"point","position":[0,0,2]}` 或 `{"kind":"line","start":[-70,0,18],"end":[70,0,18]}` 指定模型坐标，单位 mm。保存返回的点或线段句柄。三维点线不能混入二维草图。
- 用 `sw schema <组> <命令>` 查看当前参数。以下给出 JSON 字段名，CLI 长选项使用连字符。句柄只在当前守护进程和相应文档中有效。修改前核对对象和名称，失败后重新读取文档状态，避免重复写入。
- Inspection、旧 Motion 和 ScanTo3D 的网格读取默认走常驻 `SolidworksMcp.BridgeAddin.dll`（经 Shadow-Copy 副本在 `HKCU` 注册并清理 `AddInsStartup`，本会话启动的实例退出前自动卸载），仅在统一桥接缺失时平滑回退到单次 `InspectionBridge.dll` / `NativeBridge.dll`。组件仅处理固定白名单请求，不要在执行中强制关闭 SW。

## 工程图补充

1. 用 `sw doc drawing` 的 `read` 回读当前页。对独立视图用 `move` 调整位置，或用 `layout` 按相对行列居中。按左、下、右、上给出 `marginsMm`，用 `gapMm` 控制间距，避开标题栏。
2. 指定 `parentView`、`label` 和目标 `xMm/yMm`。用 `section` 加 `sectionLineMm=[x1,y1,x2,y2]`，或用 `detail` 加 `centerMm=[x,y]`、`radiusMm`、`scale`。以图纸毫米坐标定位。添加派生视图后检查与父视图的关系和轮廓。
3. `sw doc drawing-annotation` 的 `read` 列出尺寸、表格和技术要求。用 `note` 传 `text`、`tag`、`xMm/yMm`。用 `bom` 传装配视图 `view`、位置和 `bomType=parts/top/indented`，可传本机明细表模板。
4. **公差会改变引用模型。** 先核实图纸上的尺寸 `display`、已打开的可写 `model`、名义值及单位。用 `tolerance` 加 `confirm=true` 设置 `bilateral/limits/symmetric/basic/none`。线性偏差用带符号的 `lowerMm/upperMm`。先保存模型再保存图纸，重开确认，并检查 PDF 是否有标注重叠。

## CAM 与后处理

**仅供离线验证。生成 NC 前后均需人工审核工艺、刀具、坐标系、碰撞、行程和后处理器。禁止直接上机。**

1. 从空实例执行 `sw doc addins --action restore_cam`。用 `sw doc new --kind part --keep-cam true` 建模并保存。保持仅有此活动零件，启用 CAM 文档单位，使用毫米。
2. 用 `sw sim cam` 的 `machines/read` 核对机床和装夹。`library` 列可用类别，指定 `dbType` 再按 `query`、`diameterMm` 或 `techDbId` 检索。`tools` 显示文档刀库、已用刀具和当前控制器路径。数据库类别和刀具类型使用不同编号。
3. 以下修改、仿真和后处理须传 `confirm=true`。`add-tool` 使用 `dbType`、`techDbId`、`toolId`（查询结果中的 `id`）和空刀位 `station`。仅操作文档刀库。用 `stock` 核对毛坯，在规划前用 `set-stock` 给包围盒设置六项非负 `offsetsMm`，顺序为 +X、+Y、+Z、−X、−Y、−Z。
4. 依次执行 `features`、`plan`、`toolpath`。从 `operations` 取零基 `setup/operation` 和完整 `operationName`。用 `set-tool` 加 `station/techDbId/toolId` 换同类刀并重算。用 `set-cut` 加 `spindleRpm/feedZMmMin/feedXYMmMin` 修改转速及进给，检查回读。
5. `verify` 检查切削工序的原生刀路、段数、长度、时间和范围。`simulate` 运行差异仿真并返回 `difference.gouges`（过切）和 `undercuts`（未切）。传全新 `outputDirectory` 时，CAM 会先在零件旁写同名 STL，CLI 再移至输出目录并核验几何。路径已存在时拒绝操作。离散体积差只作对照。
6. `post` 要求逐字核对 `controller` 完整路径和新输出目录。过切会阻止后处理。仍有未切时须审查余量和工序。核对 `sha256`、文件和 NC 内容。另存或保存 CAM 数据后再关闭。

## Flow Simulation

使用正常启动的 SW 实例。先保存模型。不要在未加载 Flow 的自动化实例强行加载插件。

1. `sw sim flow-project` 的 `template` 从已有 `.fwp` 模板创建工程，指定 `template` 的绝对路径与新 `projectName`。或用 `clone` 从当前 `source` 复制。通过 `read` 核对 `uuid`、配置、域、边界和参数。必要时用 `rebuild` 更新域，可能重设网格。
2. 用 `sw sim flow-feature` 指定同一文档的 `faces`、`uuid`、唯一 `feature` 和 `confirm=true`。按 `kind` 选择速度、质量流量、体积流量、压力、实际壁面或理想壁面。数值用 SI，压力用绝压。局部网格用 `local-mesh` 和细化等级。面目标用 `goal`、`goalParameter` 和 `aggregation`，例如静压 3、面积平均 `average`。检查边界是否重叠。
3. `flow-project` 的 `set` 受控修改已有边界常量。`set-mesh` 可用 `parameter=7` 改等级或 8 改间隙（m）。提供 `uuid/expected/value` 并确认写入。保存后可单独 `build-mesh`。重划网格可能使已有结果失效。
4. 通过 `sw sim flow-run` 指定 `document/projectName`、`nativeExistingProject=true` 和 `requireAddIn=true` 求解。核对工程标识和目标。收敛信息不足时保留未知状态。
5. `sw sim flow-results` 用绝对路径 `path` 独立加载指定 `.fld`。通过 `includeFieldCatalog=true` 查看场量，按 `markers` 取值。坐标 `pointsMm` 用毫米，结果用 SI。原生判据只采信能与结果匹配的用户目标记录。
6. 指定 `gridPath`、`boundsMm`、`gridCounts` 输出规则采样。例如沿 Z 轴分 51 点，使用 `[0,0,-45,0,0,45]` 和 `[1,1,51]`。用同一坐标表示单层方向。CSV 空值和 VTI 的 NaN 表示无法求值。标记 6、7、8 同时存在时 VTI 另存速度向量。采样网格与求解器的自适应网格不同。`outputPath` 另存 JSON 摘要，所有输出均要求新路径。

## DFMXpress 与 TolAnalyst

- `sw inspect dfmxpress` 选择活动零件，按需 `load`。用 `run` 加 `confirm=true` 执行原生规则（优先经 `IDFMEngine` COM 触发，不可用时自动回退至任务窗格控件点击路径；结果树支持中英文通过/失败/忽略规则分组），`process` 取 `current/milling/turning/injection/sheet-metal`。检查规则总数、通过、失败、忽略及问题实例。命令执行成功的零件仍可能违反规则。临时切换的制造过程应在结束时恢复。`start` 只打开界面，`results` 只读取当前结果树。改件后重新运行，完成后用 `close` 加确认关闭面板。
- `sw inspect tol-study` 在含 DimXpert 定义的毫米装配体中先 `load`、`read`。保存文件并展开属性页。用 `solve` 加 `confirm=true` 创建研究。给出 `fromFeature/toFeature`（特征名@零件实例）、`fromBound/toBound`（`min/max/center`）、`axis`（`x/y/z`）以及从基体开始的 `sequence`。按主次给出 `constraints`，每对先写后装零件的特征，如 `[["Plane1@cover-1","Plane4@housing-1"]]`。名称取本机实际返回值。检查名义、最小、最大间隙、RSS 和贡献列表。成功后另行保存并重开核对研究。
- 内置 `sw inspect dfm` 和 `sw inspect tolanalyst` 可做独立估算。写报告时保留各自的计算依据。

## SOLIDWORKS Plastics

**会生成原厂研究及求解文件。** 使用工作目录内已保存、可写、尚无旧算例的单实体零件。浇口与水道须按实际模型选择。不要在相同目录混用旧结果。

1. 用 `sw sim plastics-study` 指定 `document`，先 `load`、`read`。写操作均加 `confirm=true`。
2. `prepare` 接受 `gate`（草图点、顶点或面）、`polymer`（Generic material 下完整名称）和 `stages`。默认聚合物为 `ABS / Generic ABS`。`fp` 运行填充与保压，`fpw` 增加翘曲，`cfpw` 再加入冷却。`cfpw` 还需同一模型中单段空间直线的 `channel`，默认使用 Water、虚拟模具与 `Steel - P20`，`reverse` 可反向。工艺及网格初始设置取原厂默认。
3. `mesh` 后核对网格、材料和工艺输入，用返回的 `inputSha256` 调用 `run`。启动成功不表示求解完成。轮询 `results`，确认 `verifiedThisRun=true` 后 `finish`。核对结果文件与指标并保存。
4. 独立的 `sw sim plastics` 仍可检索材料、解析 PRC 和估算。不要将估算结果标为原厂求解。

## Routing 与 Toolbox

- 用 `sw asm routing` 的 `load` 和 `read` 查看装配体中的连接点、零件、线段与导线。先保存装配。修改需确认。既有步路按 `route` 名称选择，重新读取 ID 后再编辑。
- `start` 用 `connections` 中的一个连接点和局部 `stepsMm` 增量创建管路，也可用两个连接点布线。它可能在装配目录中创建子装配。`saveNewRoute` 只处理新步路，另存父装配。`add` 接入配件或连接点。`extend` 从一个 `pointIds` 起点按三维增量延长。`connect` 按起点、中间点和终点创建 `orthogonal/flexible` 路径。
- `route-wires` 分配既有线表中的导线。`set-wire` 按 `wire` 名和 `segmentIds` 设置路径，同时核对错误数组与回读的线段顺序。管路用 `export-pcf` 输出到新目录。不要把新建几何当作接线清单。
- 用 `sw asm toolbox` 的 `search` 按 `standard/query` 找到启用系列。`options` 给 `item` 查规格，加 `size` 查候选长度、系列和附加选项。`lengthOptionsMm` 为毫米，原始表值按 `item.units`。多行同名规格按返回的 `rowKey` 或系列选择。
- `resolve` 使用候选规格、`lengthMm` 及 `choices=["Production Grade=A"]` 等明确选项。英寸规格使用目录中的原始标识。螺纹可用 `display=Cosmetic`。轴承可用 `display=Detailed`，按目录指定保持架，如 `choices=["Cage=Add cage"]`。检查全部尺寸与特征开关。冲突或缺表时停止。
- `configure` 加 `confirm=true` 在库外指定新 `.sldprt` 文件，保留独立文档句柄。目录和共享主模型只读。用 `holes` 加装配体 `document`、宿主 `component` 查孔、轴和端面。`mount` 传入 `part` 文档、`seat`、`confirm=true` 和相应圆柱面。`mountMode=fastener` 用 `hole` 对紧固件配合，`outer` 用 `hole` 将等径外圈平齐装入座孔，`inner` 用 `shaft` 将等径内圈装到轴端。自动配合锁定转动。核对配置、位置、朝向和干涉。另行评估实际公差配合及载荷。

## ScanTo3D 与 FeatureWorks

- 用 `sw feature scan` 在空实例 `load`。`file` 检查 STL、三角面 OBJ 或 PLY，`mmPerUnit` 表示每单位的毫米数。多区域时用从 1 开始的 `region` 分别 `import`。导入只处理几何。对新文档用 `read` 核实网格数与 `IReveng` 向导可用性（`wizards`），`export` 需 `--path`（`.stl`/`.obj`/`.xyz`/`.wrl`/`.3ds`，拒绝覆盖）与 `--confirm true` 直接调用原生无 UI 导出，`mesh` 从 1 指定网格，数据分页和三角面顶点索引从 0 开始。
- `surface` 使用原厂自动曲面向导（支持简体中文与英文界面），要求单一闭合网格，`detail` 范围为 0 到 100。`fit` 对全部或 `facetIndices` 指定的网格拟合 `plane/sphere/cylinder/cone`。先 `output=report` 看顶点残差。提供正的 `toleranceMm` 后可创建完整规则曲面或实体。规则拟合采用独立计算与 SW 几何核验，局部拟合不会自动保留原边界。导入、导出或创建几何须显式确认。
- `sw feature recognize` 的 `read` 检查导入节点。`recognize` 加 `confirm=true`，在活动单实体零件 `document` 和 Parasolid 绝对路径 `path` 中任选一个。优先调用原生 `IFeatureWorksApp` COM 自动识别（返回 `engine=featureworks_com`，不要求简中界面）；若 COM 受前置状态（如空 `Tables`）或环境限制阻断，自动记录 `comFallbackDiagnostic` 并无缝回退到简中 UI 自动标准模式（可能清除工作零件中的空表格文件夹）。核对 `verified`、前后体积、中心和包围盒误差、未识别体以及实际特征，再保存新文档。几何一致不能证明恢复了原设计意图。

## Visualize 与运动

在可见零件或装配体上用 `sw doc addins --action load --plugin visualize` 加载。用 `sw view visualize` 读取状态。下列外观、灯光、场景、相机参数放在 `settings` 中，修改需 `confirm=true`。渲染时保持当前模型和配置。输出一律使用新目录。

1. `library` 查询 `kind=material/scene/environment` 和 `query`。用 `material` 的 `file` 指定本机 `.p2m`，`targets` 可选实体、面或装配组件，零件默认可见实体。用返回的外观 `handle` 改色、粗糙度和金属度。核对 `color`、`pbr` 和目标。
2. **替换场景可能重置灯光。** `scene` 接受 `file` 和 `replaceLights=true`，也可设置背景、渐变、环境、旋转和地面。再用 `light` 按 `id` 修改，或新建 `directional/point/spot`。若需在输出中关闭某光源，核对 `intensity=0`。
3. `camera` 给 `positionMm` 与 `targetMm` 创建相机，用 `id` 激活，`active=false` 退出。原厂导出按相机高宽比例适配画幅，检查返回尺寸。
4. `project` 导出 `.svpj` 并检查活动相机、网格和材质引用。`render` 输出 PNG。顶层传 `outputDirectory/width/height/passes`。渐变场景会在作业目录生成独立底图，渲染后复原场景。
5. `animation` 通过逐帧原厂渲染输出 PNG，`settings.video=true` 可用本机 FFmpeg 合成 MP4。它不会向 SVPJ 写入可编辑的时间轴。普通视图用 `mode=turntable`。相机环绕用 `mode=orbit`、`axis`、`angleDeg` 和顶层 `confirm=true`，会临时移动自由相机。可指定 `frames/fps/denoise`。
6. 对运动算例，先设材质和固定相机，再创建并求解算例。暂停播放并激活相机。用 `mode=motion`、`studyName`、`startSec/endSec` 和 `cameraId` 核对视角与时间。检查 `samples`、`restored`、实际画面和文件。未指定相机的 SW 视口可按各帧模型范围自动取景。
7. `sw sim motion-legacy` 仅用于 SW 2026 SP5.2 单实例活动装配。用 `read` 或 `load` 检查旧版 IDDM 注册、宿主、装配、机构与结果可见性。现代 `sw sim motion-run` 可已求解，而旧对象中依然没有对应运动数据。两者单独报告。
