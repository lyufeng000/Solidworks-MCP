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

## 接口和文件边界

这些专项以简体中文 SOLIDWORKS 2026 SP5.2 为实测环境。插件须已安装并有相应许可。先核对 `sw doc status`、文档路径和活动配置。测试时使用工作目录中的新模型。每个专项在独立实例中完成可降低插件相互影响。

- 仅使用程序接口和可验证的文件读写。插件安装、加载成功或向导状态为可用都不能证明相应动作已实现。不要操作窗口补齐缺失步骤。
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

- `sw inspect dfmxpress` 支持 `status` 与 `load`。2.2.0 用 `--action drill --document <零件句柄>` 读取简中或英文配置的孔深径比上限，独立检查孔深径比、标准孔径、平底盲孔、斜孔口和单直边部分孔。报告 `holes`、`issues` 和 `skippedCylinders`。孔深按轴心测量，斜口另核对 `minDepthMm`、`maxDepthMm`。查 `thresholds` 确认标准表和面积规则可用。`nativeExecuted=false`。`start`、`run`、`results`、`close` 未实现。
- `sw inspect tol-study` 在活动装配体中用 `load` 加载插件，`read` 读取组件与 DimXpert 特征。2.2.0 的 `--action map` 传 `sequence`、`constraints`、`fromFeature`、`toFeature`、`axis`。从 `read` 获取特征名，约束对从后装组件指向先装组件。`fromBound`、`toBound` 可选 `min/max`。核对 `features` 的面引用，`signedDistanceMm` 是装配名义投影差。不要把特征列表解读为已存在的研究或求解结果。
- `--action solve` 需先 `load`。从 `read` 的 `components[].planeDimensions` 选取尺寸，传入上述测量和约束以及 `--confirm true`。限 2–32 件串联，每个新组件有一对反向重合面，每件有一个直接连接两面的有效 DimXpert 尺寸公差，所有平面垂直于测量轴。核对 `nativeSolved=true`、`engine=tolanalyst_minmax`、`result.status=Successful` 和两组贡献项。仅计算尺寸公差，不含形位公差、紧固件浮动和孔阵列。原厂引擎在内存中计算，不读写装配体研究。
- 内置 `sw inspect dfm` 和 `sw inspect tolanalyst` 可做独立估算。写报告时保留各自的计算依据。

## SOLIDWORKS Plastics

- `sw sim plastics-study` 的 `document` 必须指向已保存在本地的零件。`load` 加载插件，`read` 查看当前配置的网格、材料和工艺信息。
- 2.2.0 的 `preflight` 可检查已绑定的 200301 版 PG3 体网格、工艺段、材料和边界记录。`cfpw` 需要冷却通道和冷却液入口。再次预检时传 `inputSha256` 核对算例文件是否变化。不能据此断定网格对应最新 CAD 几何或求解器已获许可。
- 2.2.0 的 `read`、`results`、`preflight` 也支持 `--path <零件绝对路径> --configuration <配置名>` 离线读取。不要同时传 `document`。此模式不启动 SOLIDWORKS，要求 `.sync` 绑定当前路径，不能替代求解。
- `results` 只读已有文件。`stages` 可取 `fp`、`fpw` 或 `cfpw`。核对 `bound`、`completed` 和各阶段报告。无法证明历史文件对应当前模型版本，`verifiedThisRun` 始终为 `false`。
- 2.2.0 的 `--action batch --jobs <JSON数组>` 预检 1–32 个普通 PG3 工况。每项传 `path`、`configuration`，可选 `stages` 与 `inputSha256`。保压开关 31007 必须启用，拒绝伴随 PG3H、PG23 的网格。核对 `jobs[].preflight` 后，按 `replay` 原顺序传入工况和批次摘要，获准后加 `--output-directory <新目录> --confirm true`。核对 `batch.json`、各任务 `jobSha256` 和原目录。任务含绝对路径，请勿搬移。`cfpw` 采用实物模板，`fp`、`fpw` 来自静态映射。`staged=true` 仅代表生成文件，`nativeSubmitted=false`。不要覆盖全局队列。
- `prepare`、`mesh`、`run`、`finish` 未实现。不能创建水道、分配材料或提交原厂求解。
- `sw sim plastics` 可检索材料、解析 PRC 和估算。报告须标明计算引擎。

## Routing 与 Toolbox

- 用 `sw asm routing` 的 `load` 和 `read` 查看装配体中的连接点、零件、线段与导线。先保存装配。修改需确认。既有步路按 `route` 名称选择，重新读取 ID 后再编辑。
- `start` 用 `connections` 中的一个连接点和局部 `stepsMm` 增量创建管路，也可用两个连接点布线。它可能在装配目录中创建子装配。`saveNewRoute` 只处理新步路，另存父装配。`add` 接入配件或连接点。`extend` 从一个 `pointIds` 起点按三维增量延长。`connect` 按起点、中间点和终点创建 `orthogonal/flexible` 路径。
- `route-wires` 分配既有线表中的导线。`set-wire` 按 `wire` 名和 `segmentIds` 设置路径，同时核对错误数组与回读的线段顺序。管路用 `export-pcf` 输出到新目录。不要把新建几何当作接线清单。
- 用 `sw asm toolbox` 的 `search` 按 `standard/query` 找到启用系列。`options` 给 `item` 查规格，加 `size` 查候选长度、系列和附加选项。`lengthOptionsMm` 为毫米，原始表值按 `item.units`。多行同名规格按返回的 `rowKey` 或系列选择。
- `resolve` 使用候选规格、`lengthMm` 及 `choices=["Production Grade=A"]` 等明确选项。英寸规格使用目录中的原始标识。螺纹可用 `display=Cosmetic`。轴承可用 `display=Detailed`，按目录指定保持架，如 `choices=["Cage=Add cage"]`。检查全部尺寸与特征开关。冲突或缺表时停止。
- `configure` 加 `confirm=true` 在库外指定新 `.sldprt` 文件，保留独立文档句柄。目录和共享主模型只读。用 `holes` 加装配体 `document`、宿主 `component` 查孔、轴和端面。`mount` 传入 `part` 文档、`seat`、`confirm=true` 和相应圆柱面。`mountMode=fastener` 用 `hole` 对紧固件配合，`outer` 用 `hole` 将等径外圈平齐装入座孔，`inner` 用 `shaft` 将等径内圈装到轴端。自动配合锁定转动。核对配置、位置、朝向和干涉。另行评估实际公差配合及载荷。

## ScanTo3D 与 FeatureWorks

- 用 `sw feature scan` 在空实例 `load`。`file` 检查 STL、三角面 OBJ 或 PLY，`mmPerUnit` 表示每单位的毫米数。多区域时用从 1 开始的 `region` 分别 `import`。导入只处理几何。对新文档用 `read` 核实网格数与 `IReveng` 向导可用性（`wizards`），`export` 需 `--path`（`.stl`/`.obj`/`.xyz`/`.wrl`/`.3ds`，拒绝覆盖）与 `--confirm true` 通过进程内接口读取网格后写文件。WRL 用米，其余格式用毫米，XYZ 只写点，3DS 最多支持 65535 个顶点和 65535 个面，`mesh` 从 1 指定网格，数据分页和三角面顶点索引从 0 开始。
- 用 `action=fit` 拟合平面、球面、柱面或锥面，可通过 `facetIndices` 限定范围。`output=surface` 或 `solid` 需要 `confirm=true` 和 `toleranceMm`。核对最大拟合误差和生成几何。
- 使用 2.2.0 新增的曲面拟合和实体重建前，先用 `sw doc capabilities` 确认以下动作已列入 `implemented`。
- `sw feature scan --action surface --document <句柄>` 对无孔、无折叠且投影为矩形的网格生成双三次 B 样条拟合报告。可给 `axis` 指定投影法向，或用 `facetIndices` 选面。至少 16 个顶点，最多 100000 个三角面。建议预览时也给定目标 `--tolerance-mm`，单片超差时规则网格可自适应分区并拼接，最多 256 片。检查 `fit.patchCount` 及 `fit.meshErrorBoundMm` 后，经授权再传 `--output surface --tolerance-mm <正数> --confirm true`。核对 `verified`、`maxNativeDistanceMm` 和面积。写入当前文档，不启动向导，不传 `detail`。
- `sw feature recognize --action read` 读取现有实体、导入节点和特征。`--action reconstruct --confirm true` 通过实体几何重建 X/Y/Z 直拉伸、贯穿切除、平底盲孔和单轮廓台阶（最多 16 层），使用 `--document <活动零件句柄>` 或 `--path <本地 Parasolid 文件>`。限单实体，轮廓仅含直线、圆和圆弧。单层矩形截面可还原纵向等距 45° 倒角与圆角。核对 `layers` 和 `finishes`。完整同轴的轴、套筒和锥段可重建为回转特征，检查 `revolution.profileMm`。多边形等截面直板可含至多 16 个独立同向孔轴，锥形沉头和台阶沉孔见 `revolvedCuts`。两种新路径均限 256 面。检查 `verified`、`differenceMm3` 和 `boxDeltaMm`。结果位于新零件，使用返回的 `document` 另存。该方法不恢复原设计历史。原厂 FeatureWorks 的 `action=recognize` 仍未实现。

## Visualize 与运动

在可见零件或装配体上用 `sw doc addins --action load --plugin visualize` 加载。用 `sw view visualize` 读取状态。下列外观、灯光、场景、相机参数放在 `settings` 中，修改需 `confirm=true`。渲染时保持当前模型和配置。输出一律使用新目录。

1. `library` 查询 `kind=material/scene/environment` 和 `query`。用 `material` 的 `file` 指定本机 `.p2m`，`targets` 可选实体、面或装配组件，零件默认可见实体。用返回的外观 `handle` 改色、粗糙度和金属度。核对 `color`、`pbr` 和目标。
2. **替换场景可能重置灯光。** `scene` 接受 `file` 和 `replaceLights=true`，也可设置背景、渐变、环境、旋转和地面。再用 `light` 按 `id` 修改，或新建 `directional/point/spot`。若需在输出中关闭某光源，核对 `intensity=0`。
3. `camera` 给 `positionMm` 与 `targetMm` 创建相机，用 `id` 激活，`active=false` 退出。原厂导出按相机高宽比例适配画幅，检查返回尺寸。
4. `project` 导出 `.svpj` 并检查活动相机、网格和材质引用。`render` 输出 PNG。顶层传 `outputDirectory/width/height/passes`。渐变场景会在作业目录生成独立底图，渲染后复原场景。
5. `animation` 通过逐帧原厂渲染输出 PNG，`settings.video=true` 可用本机 FFmpeg 合成 MP4。它不会向 SVPJ 写入可编辑的时间轴。普通视图用 `mode=turntable`。相机环绕用 `mode=orbit`、`axis`、`angleDeg` 和顶层 `confirm=true`，会临时移动自由相机。可指定 `frames/fps/denoise`。
6. 对运动算例，先设材质和固定相机，再创建并求解算例。暂停播放并激活相机。用 `mode=motion`、`studyName`、`startSec/endSec` 和 `cameraId` 核对视角与时间。检查 `samples`、`restored`、实际画面和文件。未指定相机的 SW 视口可按各帧模型范围自动取景。
7. `sw sim motion-legacy` 仅用于 SW 2026 SP5.2 单实例活动装配。用 `read` 或 `load` 检查旧版 IDDM 注册、宿主、装配、机构与结果可见性。现代 `sw sim motion-run` 可已求解，而旧对象中依然没有对应运动数据。两者单独报告。
